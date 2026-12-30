using ImTools;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

// marten#6003: the slice index (class B). For a multi-stream projection with UseSliceIndex(), every batch records which
// identities each of its events went to, in the batch's own transaction, so the index is exactly what the daemon
// applied. The rows are taken from the page's grouping before anything is taken out of it: the slices of a parked
// identity, and of one being rebuilt, are indexed like every other.
public partial class AggregationRunner<TDoc, TId, TOperations, TQuerySession>
{
    private bool? _writesSliceIndex;
    private long? _sliceIndexStart;
    private DateTimeOffset _lastSliceIndexPrune = DateTimeOffset.MinValue;
    private int _pruningSliceIndex;

    private static Func<TId, object>? _unwrapIdentity;
    private static Type? _simpleIdentityType;

    // The projection's own base class, which knows how to find one identity's events. Null for a wrapper that isn't one.
    private JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession>? identityProjection
        => Projection as JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession>;

    private IdentitySourcePlan? identitySources => identityProjection?.IdentitySources;

    private bool writesSliceIndex => _writesSliceIndex ??= Projection.Scope == AggregationScope.MultiStream &&
                                                           Projection.Options.SliceIndex != null &&
                                                           identitySources is { SliceIndex: true } &&
                                                           _store.SupportsIdentityEventSource(
                                                               IdentityEventSource.SliceIndex);

    /// <summary>For tests: where this runner believes its slice index starts, once it has read the mark.</summary>
    internal long? SliceIndexStart => _sliceIndexStart;

    private static object unwrapIdentity(TId id)
    {
        _unwrapIdentity ??= x => ParkedIdentityText.Unwrap(x!);
        return _unwrapIdentity(id);
    }

    private static Type simpleIdentityType(object sample) => _simpleIdentityType ??= sample.GetType();

    // Before the binding and the parked filter take anything out of the page
    private List<SliceIndexEntry>? collectSliceIndex(EventRange range)
    {
        // jasperfx#1572: a copy of the projection doesn't touch the index, which belongs to the one that is live
        if (!writesSliceIndex || range.ShardName.IsCopy) return null;

        var entries = new List<SliceIndexEntry>();
        foreach (var group in range.Groups.OfType<SliceGroup<TDoc, TId>>())
        {
            foreach (var slice in group.Slices)
            {
                var identity = unwrapIdentity(slice.Id);
                long? previous = null;

                // Fan-out children carry their parent's sequence, and the slice is in sequence order
                foreach (var @event in slice.Events())
                {
                    if (previous == @event.Sequence) continue;

                    // jasperfx#1571: what an earlier stage of a composite, or an enrichment, put into the slice is no
                    // stored event. A replay gets it from the document it is about.
                    if (@event.Sequence <= 0) continue;

                    previous = @event.Sequence;
                    entries.Add(new SliceIndexEntry(group.TenantId, identity, @event.Sequence));
                }
            }
        }

        return entries;
    }

    private void writeSliceIndex(IProjectionBatch batch, ShardName shard, IReadOnlyList<SliceIndexEntry>? entries)
    {
        if (entries is not { Count: > 0 }) return;

        // A slice can only hold an event once, but a page with fan-out across tenants could repeat a row
        var distinct = entries.Distinct().ToList();
        batch.AppendSliceIndex(new SliceIndexRows(shard.Name, shard.Version, simpleIdentityType(distinct[0].Identity),
            distinct));
    }

    private bool _sliceIndexChecked;

    // At the first continuous build: where the index starts. A projection that turns the index on for existing data
    // starts it at the shard's position, so every identity parked from now on finds its rows. One that starts from
    // nothing writes every row again, so what an earlier run left goes. A composite with a new version does that to the
    // members whose own version is the same.
    private async Task ensureSliceIndexStartAsync(ShardName shard, long position, CancellationToken token)
    {
        if (_sliceIndexChecked) return;

        if (Projection.Scope != AggregationScope.MultiStream || identityProjection == null ||
            !_store.SupportsIdentityEventSource(IdentityEventSource.SliceIndex))
        {
            _sliceIndexChecked = true;
            return;
        }

        if (shard.IsCopy) return;

        if (!writesSliceIndex)
        {
            await interruptSliceIndexAsync(shard, token).ConfigureAwait(false);
            _sliceIndexChecked = true;
            return;
        }

        var key = SliceIndexMarks.KeyFor(shard);
        var start = await _database.FetchEventRangeMarkAsync(key, shard.TenantId, token).ConfigureAwait(false);
        var groupingKey = SliceIndexMarks.GroupingKeyFor(shard);
        var grouping = identityProjection.TryGetGroupingCode(out var hash, out _) ? hash : 0;

        if (position <= 0 || start is null or SliceIndexMarks.Interrupted)
        {
            if (position <= 0 && start != null)
            {
                await _database.PruneSliceIndexAsync(new SliceIndexPruneRequest
                {
                    ProjectionName = shard.Name,
                    ProjectionVersion = shard.Version,
                    TenantId = shard.TenantId,
                    DeleteThrough = long.MaxValue,
                    OlderThan = DateTimeOffset.MaxValue
                }, token).ConfigureAwait(false);
            }

            // After an interruption the rows from before it are still there, so the index only counts as written by
            // today's grouping if those were too
            if (position > 0 && start != null &&
                await _database.FetchEventRangeMarkAsync(groupingKey, shard.TenantId, token).ConfigureAwait(false) !=
                grouping)
            {
                grouping = 0;
            }

            await _database.SetEventRangeMarkAsync(groupingKey, shard.TenantId, grouping, token).ConfigureAwait(false);

            start = Math.Max(position, 0);
            await _database.SetEventRangeMarkAsync(key, shard.TenantId, start, token).ConfigureAwait(false);
        }
        else
        {
            // Rows of another grouping, or of one from before this was recorded, stay next to the new ones. Only a
            // rebuild that writes the whole index again changes that.
            var writtenBy = await _database.FetchEventRangeMarkAsync(groupingKey, shard.TenantId, token)
                .ConfigureAwait(false);
            if (writtenBy != grouping && writtenBy != 0)
            {
                await _database.SetEventRangeMarkAsync(groupingKey, shard.TenantId, 0, token).ConfigureAwait(false);
            }
        }

        _sliceIndexStart = start;
        _sliceIndexChecked = true;

        if (_sliceIndexStart > 0)
        {
            _logger.LogInformation(
                "The slice index of {Projection} starts at sequence {Start}: replaying a parked identity works now, rebuilding one identity from nothing needs a rebuild of the projection first",
                Projection.Name, _sliceIndexStart);
        }
    }

    // jasperfx#1571: a projection that runs without an index. If it had one before, there are events without rows from here
    // on, whatever the index holds.
    private async Task interruptSliceIndexAsync(ShardName shard, CancellationToken token)
    {
        var key = SliceIndexMarks.KeyFor(shard);
        try
        {
            var start = await _database.FetchEventRangeMarkAsync(key, shard.TenantId, token).ConfigureAwait(false);
            if (start is null or SliceIndexMarks.Interrupted) return;
        }
        catch (NotSupportedException)
        {
            // A store without event-range marks can't have started one, and this projection never asked for it
            return;
        }

        await _database.SetEventRangeMarkAsync(key, shard.TenantId, SliceIndexMarks.Interrupted, token)
            .ConfigureAwait(false);
    }

    private async Task<long?> sliceIndexStartAsync(ShardName shard, CancellationToken token)
    {
        // One that starts later may have been filled since (jasperfx#1571)
        if (_sliceIndexStart is 0) return 0;

        return _sliceIndexStart = await _database
            .FetchEventRangeMarkAsync(SliceIndexMarks.KeyFor(shard), shard.TenantId, token)
            .ConfigureAwait(false);
    }

    // On the shard's heartbeat: drop rows that fell out of a ForParking window, keeping every row a parked identity
    // still needs, and move the index's start up to what was deleted
    async Task IParkedIdentityHost.MaintainSliceIndexAsync(long committed, CancellationToken token)
    {
        if (!writesSliceIndex) return;

        var options = Projection.Options.SliceIndex!;
        if (options.Retention.Window is not { } window) return;

        var shard = _parkingShard;
        if (shard == null || shard.IsCopy || committed <= 0) return;

        var now = _store.TimeProvider.GetUtcNow();
        if (now - _lastSliceIndexPrune < options.PruneInterval) return;
        if (Interlocked.CompareExchange(ref _pruningSliceIndex, 1, 0) != 0) return;

        try
        {
            _lastSliceIndexPrune = now;

            // A park still in a batch has its resume point at that batch's floor, which is at or above the committed
            // position read here
            var keepAfter = committed;
            var parked = _parked;
            if (parked != null)
            {
                foreach (var row in parked.Enumerate())
                {
                    keepAfter = Math.Min(keepAfter, row.Value.ResumeAfter);
                }
            }

            var deleted = await _database.PruneSliceIndexAsync(new SliceIndexPruneRequest
            {
                ProjectionName = shard.Name,
                ProjectionVersion = shard.Version,
                TenantId = shard.TenantId,
                DeleteThrough = keepAfter,
                OlderThan = now - window
            }, token).ConfigureAwait(false);

            // Read again, because another process may have filled the index since (jasperfx#1571)
            if (deleted is { } through && through > (await _database
                    .FetchEventRangeMarkAsync(SliceIndexMarks.KeyFor(shard), shard.TenantId, token)
                    .ConfigureAwait(false) ?? 0))
            {
                await _database.SetEventRangeMarkAsync(SliceIndexMarks.KeyFor(shard), shard.TenantId, through, token)
                    .ConfigureAwait(false);
                _sliceIndexStart = through;

                _logger.LogDebug("Pruned the slice index of {Projection} through sequence {Sequence}", shard.Name,
                    through);
            }
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning(e, "Could not prune the slice index of {Projection}", shard.Name);
        }
        finally
        {
            Interlocked.Exchange(ref _pruningSliceIndex, 0);
        }
    }

    // jasperfx#1571: the rows of the events up to the ceiling that have none, before a rebuild reads the index. There are
    // the events the shard had not got to yet, one that was skipped because it failed, and one that was committed after
    // the shard had gone past it. A rebuild by sequence applies all of those, so this one has to know about them. An
    // event the grouping gives to nobody never has a row, and is grouped again each time.
    internal async Task<long> FillSliceIndexAsync(ISubscriptionAgent agent, ShardName shard, EventFilterable filter,
        long ceiling, ErrorHandlingOptions errors, CancellationToken token, Func<Task>? beforeWriting = null)
    {
        var limit = Math.Max(Projection.Options.BatchSize, 1);
        var filled = 0L;
        var after = 0L;

        while (true)
        {
            token.ThrowIfCancellationRequested();

            var events = await _store.LoadEventsForIdentityAsync(_database,
                new IdentityEventLoadRequest(IdentityEventSource.MissingFromSliceIndex, shard.TenantId, null, after,
                    ceiling, limit)
                {
                    ProjectionName = shard.Name,
                    ProjectionVersion = shard.Version,
                    EventTypes = filter.IncludedEventTypes.ToArray(),
                    StreamType = filter.StreamType,
                    IncludeArchivedEvents = filter.IncludeArchivedEvents,
                    IncludeTags = filter.IncludeEventTags || identityProjection!.IncludeEventTags,
                    SkipSerializationErrors = errors.SkipSerializationErrors
                }, token).ConfigureAwait(false);
            if (events.Count == 0) return filled;

            after = events[^1].Sequence;

            var range = new EventRange(shard, 0, ceiling, agent)
            {
                // jasperfx#1573: a grouping that looks something up in a document that isn't finished is stopped
                Events = events.ToList(), WritesProgression = false,
                ReadGuard = CompositeMember == null ? null : CompositeMember.NewView().AssertFinished
            };
            await using var batch = await _store.StartProjectionBatchAsync(range, _database, ShardExecutionMode.Rebuild,
                Projection.Options, token).ConfigureAwait(false);

            await range.SliceAsync(identityProjection!.BuildSlicer(
                batch.SessionForTenant(shard.TenantId ?? StorageConstants.DefaultTenantId))).ConfigureAwait(false);
            CompositeMember?.RefusedReads.ThrowIfAny();

            var entries = collectSliceIndex(range);
            if (entries is not { Count: > 0 }) continue;

            if (beforeWriting != null) await beforeWriting().ConfigureAwait(false);
            writeSliceIndex(batch, shard, entries);
            await batch.ExecuteAsync(token).ConfigureAwait(false);

            filled += entries.Select(x => x.Sequence).Distinct().Count();
        }
    }
}
