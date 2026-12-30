using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

// jasperfx#1321: one page of a rebuild by identity. The folds are the ones a per-identity rebuild uses (jasperfx#1201),
// from nothing and with no side effects; what differs is that the page's identities share a batch, and an enrichment.
public partial class AggregationRunner<TDoc, TId, TOperations, TQuerySession>
{
    private const int MaxParallelIdentityFolds = 10;

    // One identity of the page. Its slice is null when none of the loaded events belong to it after all.
    private sealed class PageIdentity(RebuildIdentityTicket ticket, TId id, IReadOnlyList<IEvent> candidates)
    {
        public RebuildIdentityTicket Ticket { get; } = ticket;
        public TId Id { get; } = id;
        public IReadOnlyList<IEvent> Candidates { get; } = candidates;

        public EventSlice<TDoc, TId>? Slice { get; set; }
        public RefoldResult? Result { get; set; }
        public ApplyEventException? Failure { get; set; }

        // The events that went into the slice, counted before compacting or a delete drops any
        public int EventCount { get; set; }
    }

    internal async Task<IReadOnlyList<RebuildIdentityOutcome>> RebuildIdentityPageAsync(
        IRebuildByIdentitySource source, RebuildByIdentityPlan plan, RebuildByIdentityStatus progress,
        IReadOnlyList<RebuildIdentityEvents> page, ErrorHandlingOptions errors, ISubscriptionAgent agent,
        CancellationToken cancellation)
    {
        // Every event of the page once, for a store that reads the range's events (Marten's natural keys)
        var events = page.SelectMany(x => x.Events).DistinctBy(x => (x.TenantId, x.Sequence)).ToList();
        var range = new EventRange(agent, 0, plan.Ceiling) { Events = events, WritesProgression = false };

        var identities = Array.Empty<PageIdentity>();
        var batch = (IProjectionBatch<TOperations, TQuerySession>)await ResilientBatchBuild.BuildAsync(
            _store.ResiliencePipeline, range, async token =>
            {
                // A failed build leaves its state on the slices, so every attempt starts from new ones
                identities = page
                    .Select(x => new PageIdentity(x.Ticket, ParkedIdentityText.Parse<TId>(x.Ticket.Identity), x.Events))
                    .ToArray();

                return await buildIdentityPageAsync(source, plan, progress, identities, range, errors, token)
                    .ConfigureAwait(false);
            }, cancellation).ConfigureAwait(false);

        var writeThrottle = agent.BatchWriteThrottle;
        try
        {
            if (writeThrottle != null) await writeThrottle.WaitAsync(cancellation).ConfigureAwait(false);

            try
            {
                await batch.ExecuteAsync(cancellation).ConfigureAwait(false);
            }
            finally
            {
                writeThrottle.SafeRelease();
            }
        }
        finally
        {
            await batch.DisposeAsync().ConfigureAwait(false);
        }

        // After the commit, so a page that is done again doesn't record them twice. An event that carries several tag
        // values may have failed for more than one identity of the page, and has one dead letter all the same.
        foreach (var skipped in identities.SelectMany(x => x.Result?.Skipped ?? [])
                     .DistinctBy(x => (x.Event.TenantId, x.Event.Sequence)))
        {
            agent.MarkSkipped(skipped.Event.Sequence);
            await agent.RecordDeadLetterEventAsync(new DeadLetterEvent(skipped.Event, plan.Shard, skipped))
                .ConfigureAwait(false);
        }

        // The same for the events the source could not read and left out. One event may be reported for several
        // identities of the page.
        foreach (var unreadable in page.SelectMany(x => x.Unreadable).DistinctBy(x => (x.TenantId, x.Sequence)))
        {
            agent.MarkSkipped(unreadable.Sequence);
            await agent.RecordDeadLetterEventAsync(deadLetterFor(unreadable, plan.Shard)).ConfigureAwait(false);
        }

        return outcomesOf(identities);
    }

    private static DeadLetterEvent deadLetterFor(UnreadableEvent unreadable, ShardName shard)
    {
        var failure = unreadable.Exception as EventDeserializationFailureException ??
                      new EventDeserializationFailureException(unreadable.Sequence, unreadable.EventTypeName,
                          unreadable.Exception);

        var letter = failure.ToDeadLetterEvent(shard);
        letter.TenantId ??= unreadable.TenantId;
        return letter;
    }

    private static RebuildIdentityOutcome[] outcomesOf(IEnumerable<PageIdentity> identities)
        => identities.Select(x => x.Failure != null
                ? new RebuildIdentityOutcome(x.Ticket, 0, true)
                : new RebuildIdentityOutcome(x.Ticket, x.EventCount - (x.Result?.Skipped.Count ?? 0)))
            .ToArray();

    private async Task<IProjectionBatch> buildIdentityPageAsync(IRebuildByIdentitySource source,
        RebuildByIdentityPlan plan, RebuildByIdentityStatus progress, PageIdentity[] identities, EventRange range,
        ErrorHandlingOptions errors, CancellationToken cancellation)
    {
        var batch = await _store.StartProjectionBatchAsync(range, _database, ShardExecutionMode.Rebuild,
            Projection.Options, cancellation).ConfigureAwait(false);

        try
        {
            foreach (var tenant in identities.GroupBy(x => x.Ticket.TenantId))
            {
                await foldTenantAsync(batch, tenant.Key, tenant.ToArray(), errors, cancellation).ConfigureAwait(false);
            }

            parkFailedIdentities(batch, plan, progress, identities, errors);

            source.EnlistCompletion(batch, plan, outcomesOf(identities));
            return batch;
        }
        catch
        {
            await batch.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task foldTenantAsync(IProjectionBatch<TOperations, TQuerySession> batch, string tenantId,
        PageIdentity[] identities, ErrorHandlingOptions errors, CancellationToken cancellation)
    {
        var operations = batch.SessionForTenant(tenantId);
        var storage = await operations.FetchProjectionStorageAsync<TDoc, TId>(tenantId, cancellation)
            .ConfigureAwait(false);

        // The projection's own grouping decides what an identity gets of the events the source found for it, and one
        // group for all of them lets EnrichEventsAsync() batch its lookups the way it does for an ordinary page
        var group = new SliceGroup<TDoc, TId>(tenantId) { Operations = operations };
        foreach (var identity in identities)
        {
            if (identity.Candidates.Count == 0) continue;

            identity.Slice = await sliceIdentityAsync(operations, tenantId, identity.Id, identity.Candidates)
                .ConfigureAwait(false);
            if (identity.Slice == null) continue;

            identity.EventCount = identity.Slice.Events().Count;
            group.Slices.Fill(identity.Id, identity.Slice);
        }

        await Projection.EnrichEventsAsync(group, operations, cancellation).ConfigureAwait(false);

        // Folding only: the writes below are made one at a time, whatever the storage allows
        await Parallel.ForEachAsync(identities.Where(x => x.Slice != null),
            new ParallelOptions
            {
                CancellationToken = cancellation,
                MaxDegreeOfParallelism = storage.IsThreadSafe ? MaxParallelIdentityFolds : 1
            },
            async (identity, token) => await foldPageIdentityAsync(identity, operations, storage, errors, token)
                .ConfigureAwait(false)).ConfigureAwait(false);

        foreach (var identity in identities)
        {
            if (identity.Result is { } result) writeRebuilt(result, identity.Id, tenantId, storage);
        }
    }

    // By the projection's own grouping, which is right for streams, for tags and for a slice index over plain rules:
    // they give an identity the same events every time. "As recorded" is for a slice index over a custom grouping,
    // where the index is the grouping (jasperfx#1571).
    private ValueTask<EventSlice<TDoc, TId>?> sliceIdentityAsync(TOperations operations, string tenantId, TId id,
        IReadOnlyList<IEvent> candidates)
        => identityProjection!.SliceForIdentityAsync(operations, tenantId, id, candidates,
            identitySources is { SliceIndex: true, AsRecorded: true });

    private async Task foldPageIdentityAsync(PageIdentity identity, TOperations operations,
        IProjectionStorage<TDoc, TId> storage, ErrorHandlingOptions errors, CancellationToken cancellation)
    {
        var skipped = new List<ApplyEventException>();
        while (true)
        {
            try
            {
                RefoldResult result;
                if (skipped.Count == 0)
                {
                    result = await foldSliceAsync(identity.Slice!, null, false, operations, storage, cancellation)
                        .ConfigureAwait(false);
                }
                else
                {
                    // Start over without the events that fail: the failed fold may have changed the aggregate
                    var rest = identity.Candidates.Where(e => skipped.All(x => x.Event.Sequence != e.Sequence)).ToList();
                    var slice = await sliceIdentityAsync(operations, identity.Ticket.TenantId, identity.Id, rest)
                        .ConfigureAwait(false);

                    result = await foldAsync(identity.Ticket.TenantId, identity.Id, default, null, false,
                        slice?.Events() ?? [], operations, storage, cancellation).ConfigureAwait(false);
                }

                identity.Result = result with { Skipped = skipped };
                return;
            }
            catch (ApplyEventException e) when (errors.SkipApplyErrors &&
                                               !ProjectionExceptions.IsSystemicDatabaseFailure(e) &&
                                               skipped.All(x => x.Event.Sequence != e.Event.Sequence))
            {
                skipped.Add(e);
            }
            catch (ApplyEventException e) when (parksDuringRebuild(errors) &&
                                               !ProjectionExceptions.IsSystemicDatabaseFailure(e))
            {
                identity.Failure = e;
                return;
            }
            catch (ApplyEventException e)
            {
                throw new RebuildIdentityFailedException(identity.Ticket, e);
            }
        }
    }

    // Skipping is asked for by the rebuild's own error options. Parking is what the shard will do with a failing
    // identity as soon as it runs again, so the rebuild does the same rather than stop on it.
    private bool parksDuringRebuild(ErrorHandlingOptions errors)
        => !errors.SkipApplyErrors && projectionCanPark && _store.SupportsParkedIdentities &&
           (errors.ApplyErrors == ProjectionErrorAction.Park ||
            _store.ErrorHandlingOptions(ShardExecutionMode.Continuous).ApplyErrors == ProjectionErrorAction.Park);

    private void parkFailedIdentities(IProjectionBatch batch, RebuildByIdentityPlan plan,
        RebuildByIdentityStatus progress, PageIdentity[] identities, ErrorHandlingOptions errors)
    {
        var failed = identities.Where(x => x.Failure != null).ToArray();
        if (failed.Length == 0) return;

        // The limits a running shard has, per page. A fault in the projection must not park a whole store.
        var limits = errors.ApplyErrors == ProjectionErrorAction.Park
            ? errors
            : _store.ErrorHandlingOptions(ShardExecutionMode.Continuous);
        var first = failed[0];

        if (failed.Length >= limits.ParkedTripMinimum && failed.Length > identities.Length * limits.ParkedTripFraction)
        {
            throw new RebuildIdentityFailedException(first.Ticket, new ParkedLimitReachedException(plan.Shard,
                $"{failed.Length} of the {identities.Length} identities in a page of its rebuild failed, which looks like a fault in the projection rather than in the data",
                first.Failure));
        }

        if (progress.Failed + failed.Length > limits.MaxParkedIdentitiesPerShard)
        {
            throw new RebuildIdentityFailedException(first.Ticket, new ParkedLimitReachedException(plan.Shard,
                $"parking {failed.Length} more identities would pass the limit of {limits.MaxParkedIdentitiesPerShard} (its rebuild parked {progress.Failed})",
                first.Failure));
        }

        var now = _store.TimeProvider.GetUtcNow();
        foreach (var identity in failed)
        {
            var failure = identity.Failure!;
            var @event = failure.Event;
            var exception = failure.InnerException ?? failure;

            batch.ParkIdentity(new ParkedIdentity
            {
                ProjectionName = plan.Shard.Name,
                ProjectionVersion = plan.Shard.Version,
                ShardKey = plan.Shard.ShardKey,
                TenantId = identity.Ticket.TenantId,
                Identity = identity.Id,
                IdentityText = identity.Ticket.Identity,
                IdentityType = ParkedIdentityText.TypeNameOf(identity.Id),
                FirstFailingSequence = @event.Sequence,

                // Unlike an identity parked by a running shard this one has no document. The resume point still says
                // which events owe no side effects: all of the rebuild's. A replay folds from nothing, silently up to
                // here, and fires side effects for what came later.
                ResumeAfter = plan.Ceiling,
                Category = ShardFailureCategory.ApplyEvent,
                ExceptionType = exception.GetType().FullNameInCode(),
                ExceptionMessage = exception.Message,
                EventTypeName = @event.EventTypeName,
                EventId = @event.Id,
                FailingStream = @event.StreamId != Guid.Empty ? @event.StreamId.ToString("D") : @event.StreamKey,
                ParkedAt = now
            });

            _logger.LogWarning(exception,
                "The rebuild of {Shard} parked {Identity} (tenant {TenantId}) after event #{Sequence} failed; it has no document until it is replayed or discarded",
                plan.Shard.Identity, identity.Ticket.Identity, identity.Ticket.TenantId, @event.Sequence);
        }
    }

    // The teardown removed every document, so there is nothing to clear first, and a store that can may use its
    // insert-only path. With TeardownDataOnRebuild off the old documents are still there.
    private void writeRebuilt(RefoldResult result, TId id, string tenantId, IProjectionStorage<TDoc, TId> storage)
    {
        if (!Projection.Options.TeardownDataOnRebuild)
        {
            applyRefold(result, id, tenantId, storage);
            return;
        }

        if (result.ArchiveStream) storage.ArchiveStream(id, tenantId);

        switch (result.Action)
        {
            case ActionType.Delete:
                storage.Delete(id);
                break;

            case ActionType.Store:
            case ActionType.UnDeleteAndStore:
                store();
                break;

            case ActionType.StoreThenSoftDelete:
                store();
                storage.Delete(id);
                break;
        }

        void store()
        {
            if (rebuildFlushThreshold > 0)
            {
                storage.StoreProjectionForRebuildFlush(result.Snapshot!, result.LastEvent, Projection.Scope, false);
            }
            else
            {
                storage.StoreProjection(result.Snapshot!, result.LastEvent, Projection.Scope);
            }
        }
    }
}
