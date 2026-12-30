using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

// jasperfx#1321: one page of a rebuild by identity. The folds are the ones a per-identity rebuild uses (jasperfx#1201),
// from nothing and with no side effects; what differs is that the page's identities share a batch, and an enrichment.
public partial class AggregationRunner<TDoc, TId, TOperations, TQuerySession>
{
    private const int MaxParallelIdentityFolds = 10;

    // jasperfx#1573: set when this projection is rebuilt as a member of a composite
    internal CompositeMemberContext<TOperations, TQuerySession>? CompositeMember { get; init; }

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

        // jasperfx#1573: what the documents of earlier stages hand to this one. In their place among the candidates once
        // the page has loaded them.
        public IReadOnlyList<RebuildInput> Inputs { get; init; } = [];
        public IReadOnlyList<IEvent> AllCandidates { get; private set; } = candidates;

        private readonly Dictionary<Guid, (int Rank, long Position)> _places = new();

        // In the order in which the later stage is told of them
        public void AddInputs(IReadOnlyList<(long Position, IEvent Event)> inputs)
        {
            for (var i = 0; i < inputs.Count; i++) _places[inputs[i].Event.Id] = (i, inputs[i].Position);
            AllCandidates = withInputs(Candidates, inputs);
        }

        /// <summary>
        /// Where an earlier document stands. What a fan-out makes of one has its id, and its place.
        /// </summary>
        public bool TryFindPlace(IEvent @event, out (int Rank, long Position) place)
        {
            place = default;
            return @event.Sequence == 0 && _places.TryGetValue(@event.Id, out place);
        }

        /// <summary>
        /// Grouping sorts by sequence, and the documents of earlier stages have none, so it puts all of them ahead of the
        /// stored events: a deletion would no longer take what came before it. This puts them back.
        /// </summary>
        public EventSlice<TDoc, TId> InPlace(EventSlice<TDoc, TId> slice)
        {
            if (_places.Count == 0) return slice;

            var stored = new List<IEvent>();
            var inputs = new List<(int Rank, long Position, IEvent Event)>();

            // An event that a grouping made up itself stays behind the one it follows, or in front of everything
            var place = (Rank: -1, Position: 0L);
            foreach (var @event in slice.Events())
            {
                if (@event.Sequence > 0)
                {
                    stored.Add(@event);
                    continue;
                }

                if (TryFindPlace(@event, out var known)) place = known;
                inputs.Add((place.Rank, place.Position, @event));
            }

            // Stable, and a grouping may have gone through them by its rules
            return new EventSlice<TDoc, TId>(slice.Id, slice.TenantId,
                withInputs(stored, inputs.OrderBy(x => x.Rank).Select(x => (x.Position, x.Event)).ToArray()));
        }

        // Where the document came to be, or was deleted, for the stages after this one
        public RebuildOutput? Output { get; set; }
    }

    internal async Task<IReadOnlyList<RebuildIdentityOutcome>> RebuildIdentityPageAsync(
        IRebuildByIdentitySource source, RebuildByIdentityPlan plan, RebuildByIdentityStatus progress,
        IReadOnlyList<RebuildIdentityEvents> page, ErrorHandlingOptions errors, ISubscriptionAgent agent,
        CancellationToken cancellation)
    {
        // Every event of the page once, for a store that reads the range's events (Marten's natural keys)
        var events = page.SelectMany(x => x.Events).DistinctBy(x => (x.TenantId, x.Sequence)).ToList();
        var view = CompositeMember?.NewView();
        var range = new EventRange(plan.Shard, 0, plan.Ceiling, agent)
        {
            Events = events, WritesProgression = false, ReadGuard = view == null ? null : view.AssertFinished
        };

        var inputs = CompositeMember is { ReadsInputs: true }
            ? (await source.LoadInputsAsync(plan, page.Select(x => x.Ticket).ToArray(), cancellation)
                .ConfigureAwait(false)).ToLookup(x => x.Identity)
            : null;

        var identities = Array.Empty<PageIdentity>();
        var batch = (IProjectionBatch<TOperations, TQuerySession>)await ResilientBatchBuild.BuildAsync(
            _store.ResiliencePipeline, range, async token =>
            {
                // A failed build leaves its state on the slices, so every attempt starts from new ones
                identities = page
                    .Select(x => new PageIdentity(x.Ticket, ParkedIdentityText.Parse<TId>(x.Ticket.Identity), x.Events)
                    {
                        Inputs = inputs?[x.Ticket.Identity].ToArray() ?? []
                    })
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

            CompositeMember?.RefusedReads.ThrowIfAny();
            parkFailedIdentities(batch, plan, progress, identities, errors);

            // jasperfx#1573: with the documents, so a later stage is told of each exactly once
            if (CompositeMember is { RecordsOutputs: true })
            {
                await findOutputsAsync(source, plan, batch, identities, cancellation).ConfigureAwait(false);
                CompositeMember.RefusedReads.ThrowIfAny();

                var outputs = identities.Where(x => x.Output != null).Select(x => x.Output!).ToArray();
                if (outputs.Length > 0) source.EnlistOutputs(batch, plan, outputs);
            }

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
        var group = new SliceGroup<TDoc, TId>(tenantId)
        {
            Operations = operations, RebuildView = CompositeMember?.NewView()
        };
        await addInputEventsAsync(batch, identities, group.RebuildView, cancellation).ConfigureAwait(false);

        foreach (var identity in identities)
        {
            if (identity.AllCandidates.Count == 0) continue;

            identity.Slice = await sliceIdentityAsync(operations, identity, identity.AllCandidates)
                .ConfigureAwait(false);
            if (identity.Slice == null) continue;

            identity.EventCount = identity.Slice.Events().Count(x => x.Sequence > 0);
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
            if (identity.Result is not { } result) continue;

            writeRebuilt(result, identity.Id, tenantId, storage);
        }
    }

    // jasperfx#1573: the finished documents of earlier stages, each in front of the event that made it, and a deletion in
    // front of the event that caused it. That is where a running composite puts them, which hands a batch's documents
    // over ahead of the batch's events. The difference is that a document is handed over once and finished, which is what
    // UpstreamStateIsEnough says is fine.
    private async Task addInputEventsAsync(IProjectionBatch<TOperations, TQuerySession> batch, PageIdentity[] identities,
        CompositeRebuildView? view, CancellationToken cancellation)
    {
        var outputs = identities.SelectMany(x => x.Inputs).SelectMany(x => x.Output.Told()).Distinct().ToArray();
        if (outputs.Length == 0) return;

        var events = new Dictionary<RebuildOutput, IEvent>();
        foreach (var documents in outputs.GroupBy(x => (Member: x.Member.Identity, x.TenantId)))
        {
            var own = documents.ToArray();
            var loaded = await CompositeMember!.Earlier[documents.Key.Member].Member
                .OutputEventsAsync(batch.SessionForTenant(documents.Key.TenantId), documents.Key.TenantId, own, view,
                    cancellation).ConfigureAwait(false);
            for (var i = 0; i < own.Length; i++) events[own[i]] = loaded[i];
        }

        foreach (var identity in identities)
        {
            if (identity.Inputs.Count == 0) continue;

            // Later stages come first within a batch
            var inputs = identity.Inputs.SelectMany(x => x.Output.Told()).Distinct()
                .OrderBy(x => x.Position)
                .ThenByDescending(x => CompositeMember!.Earlier[x.Member.Identity].Stage)
                .ThenBy(x => x.Member.Identity, StringComparer.Ordinal)
                .ThenBy(x => x.TenantId, StringComparer.Ordinal)
                .ThenBy(x => x.Identity, StringComparer.Ordinal)
                .ThenByDescending(x => x.Deleted)
                .ToArray();

            identity.AddInputs(inputs.Select(x => (x.Position, events[x])).ToArray());
        }
    }

    // Each in front of the stored event at its position
    private static List<IEvent> withInputs(IReadOnlyList<IEvent> stored,
        IReadOnlyList<(long Position, IEvent Event)> inputs)
    {
        var merged = new List<IEvent>(stored.Count + inputs.Count);
        var next = 0;
        foreach (var @event in stored)
        {
            while (next < inputs.Count && inputs[next].Position <= @event.Sequence) merged.Add(inputs[next++].Event);

            merged.Add(@event);
        }

        while (next < inputs.Count) merged.Add(inputs[next++].Event);
        return merged;
    }

    // What the later stages are told of the page's documents
    private async Task findOutputsAsync(IRebuildByIdentitySource source, RebuildByIdentityPlan plan,
        IProjectionBatch<TOperations, TQuerySession> batch, PageIdentity[] identities, CancellationToken cancellation)
    {
        var member = CompositeMember!;
        var unknown = new List<PageIdentity>();
        foreach (var identity in identities)
        {
            if (identity.Result is not { } result) continue;

            if (member.RecordsDeletions && (existsAfter(result) ? mayHaveBeenDeleted(identity) : wasDeletedBy(result)))
            {
                unknown.Add(identity);
            }
            else if (existsAfter(result))
            {
                identity.Output = outputOf(member.Shard, identity, positionsOf(identity).Min(), false);
            }
        }

        if (unknown.Count == 0) return;

        var lives = await findLivesAsync(source, plan, batch, unknown, cancellation).ConfigureAwait(false);
        foreach (var (identity, life) in lives)
        {
            identity.Output = existsAfter(identity.Result!)
                ? existingOutputOf(member.Shard, identity, life, source)
                : (life.DeletedAt ?? (life.ExistsSince == null ? null : positionsOf(identity).Max())) is { } at
                    ? outputOf(member.Shard, identity, at, true)
                    : null;
        }
    }

    private RebuildOutput existingOutputOf(ShardName member, PageIdentity identity,
        JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession>.DocumentLife life,
        IRebuildByIdentitySource source)
    {
        if (life.DeletedAt is not { } deletedAt)
        {
            return outputOf(member, identity, positionsOf(identity).Min(), false);
        }

        var existsSince = life.ExistsSince ?? deletedAt;
        if (!source.KeepsDeletedBefore)
        {
            throw new InvalidOperationException(
                $"{typeof(TDoc).FullNameInCode()} '{identity.Ticket.Identity}' (tenant '{identity.Ticket.TenantId}') was deleted at sequence {deletedAt} and exists again since sequence {existsSince}. A later stage of the composite takes the deletions of '{member.Identity}', and {source.GetType().FullNameInCode()} can't keep both for it, so its documents would be wrong. Rebuild the composite by sequence: set its {nameof(AsyncOptions)}.{nameof(AsyncOptions.RebuildStrategy)} to {nameof(RebuildStrategy)}.{nameof(RebuildStrategy.BySequence)}.");
        }

        return outputOf(member, identity, existsSince, false) with { DeletedBefore = deletedAt };
    }

    private static RebuildOutput outputOf(ShardName member, PageIdentity identity, long position, bool deleted)
        => new(member, identity.Ticket.TenantId, identity.Ticket.Identity, position, deleted);

    private static bool existsAfter(RefoldResult result)
        => result.Action is ActionType.Store or ActionType.UnDeleteAndStore or ActionType.StoreThenSoftDelete;

    private static bool wasDeletedBy(RefoldResult result)
        => result.Action is ActionType.Delete or ActionType.HardDelete;

    // Created, deleted and created again are three events, unless an earlier document says that it was deleted
    private static bool mayHaveBeenDeleted(PageIdentity identity)
        => positionsOf(identity).Count() > 2 ||
           identity.Inputs.Any(x => x.Output.Deleted || x.Output.DeletedBefore != null);

    // A document that only came from other documents is where those are
    private static IEnumerable<long> positionsOf(PageIdentity identity)
        => identity.Candidates.Select(x => x.Sequence)
            .Concat(identity.Inputs.SelectMany(x => x.Output.Told()).Select(x => x.Position))
            .Distinct();

    // Folding changes what an event or an earlier document carries as soon as the projection takes over a list of it, and
    // the page's documents are not written yet. So this works on events and documents of its own, which are loaded and
    // enriched a second time.
    private async Task<IReadOnlyList<(PageIdentity Identity,
        JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession>.DocumentLife Life)>> findLivesAsync(
        IRebuildByIdentitySource source, RebuildByIdentityPlan plan,
        IProjectionBatch<TOperations, TQuerySession> batch, IReadOnlyList<PageIdentity> identities,
        CancellationToken cancellation)
    {
        var events = new Dictionary<RebuildIdentityTicket, IReadOnlyList<IEvent>>();
        if (plan.Request.ReadsStoredEvents)
        {
            // A source may answer for only the first ones
            while (events.Count < identities.Count)
            {
                var loaded = await source.LoadEventsAsync(plan, identities.Skip(events.Count).Select(x => x.Ticket).ToArray(),
                    cancellation).ConfigureAwait(false);
                if (loaded.Count == 0)
                {
                    throw new InvalidOperationException(
                        $"{source.GetType().FullNameInCode()} returned no events for the rebuild by identity of '{plan.Shard.Identity}' when they were loaded a second time.");
                }

                foreach (var own in loaded) events.Add(own.Ticket, own.Events);
            }
        }

        var copies = identities.Select(x => (Identity: x, Copy: new PageIdentity(x.Ticket, x.Id,
            events.GetValueOrDefault(x.Ticket, [])
                .Where(e => x.Result!.Skipped.All(skipped => skipped.Event.Sequence != e.Sequence)).ToList())
        {
            Inputs = x.Inputs
        })).ToArray();

        var operations = batch.SessionForTenant(plan.TenantId);
        var storage = await operations.FetchProjectionStorageAsync<TDoc, TId>(plan.TenantId, cancellation)
            .ConfigureAwait(false);
        var group = new SliceGroup<TDoc, TId>(plan.TenantId)
        {
            Operations = operations, RebuildView = CompositeMember!.NewView()
        };
        await addInputEventsAsync(batch, copies.Select(x => x.Copy).ToArray(), group.RebuildView, cancellation)
            .ConfigureAwait(false);

        foreach (var (_, copy) in copies)
        {
            copy.Slice = await sliceIdentityAsync(operations, copy, copy.AllCandidates).ConfigureAwait(false);
            if (copy.Slice != null) group.Slices.Fill(copy.Id, copy.Slice);
        }

        await Projection.EnrichEventsAsync(group, operations, cancellation).ConfigureAwait(false);

        var lives = new List<(PageIdentity,
            JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession>.DocumentLife)>();
        foreach (var (identity, copy) in copies)
        {
            if (copy.Slice == null) continue;

            // A compacted stream begins with the document it had then
            copy.Slice.FastForwardForCompacting();
            lives.Add((identity, await identityProjection!.FindLifeAsync(operations, copy.Id, storage,
                copy.Slice.Snapshot, positionsOf(copy).Min(), withPositions(copy),
                CompositeMember!.DeletionsOfItsDocuments, cancellation).ConfigureAwait(false)));
        }

        return lives;
    }

    // The slice's events with where each of them stands: a stored event at its sequence, and a document of an earlier
    // stage where it was made or deleted. What a grouping made up itself is at the event after it.
    private static IEnumerable<(IEvent Event, long Position)> withPositions(PageIdentity identity)
    {
        var events = identity.Slice!.Events();
        var positions = new long[events.Count];
        var next = identity.Inputs.Count == 0 ? 0 : identity.Inputs.Max(x => x.Output.Position);
        for (var i = events.Count - 1; i >= 0; i--)
        {
            if (events[i].Sequence > 0) next = events[i].Sequence;
            else if (identity.TryFindPlace(events[i], out var place)) next = place.Position;
            positions[i] = next;
        }

        for (var i = 0; i < events.Count; i++) yield return (events[i], positions[i]);
    }

    // By the projection's own grouping, which is right for streams, for tags and for a slice index over plain rules:
    // they give an identity the same events every time. "As recorded" is for a slice index over a custom grouping,
    // where the index is the grouping (jasperfx#1571).
    private async ValueTask<EventSlice<TDoc, TId>?> sliceIdentityAsync(TOperations operations, PageIdentity identity,
        IReadOnlyList<IEvent> candidates)
    {
        var slice = await identityProjection!.SliceForIdentityAsync(operations, identity.Ticket.TenantId, identity.Id,
            candidates, identitySources is { SliceIndex: true, AsRecorded: true }).ConfigureAwait(false);
        return slice == null ? null : identity.InPlace(slice);
    }

    // The fold takes the version from the last event. When that is a document of an earlier stage, which has no
    // sequence, it is the last stored event that says how far this document is.
    private RefoldResult withStoredVersion(RefoldResult result)
    {
        if (result.Snapshot == null || result.LastEvent is not { Sequence: 0 }) return result;

        var stored = result.Slice?.Events().LastOrDefault(x => x.Sequence > 0);
        if (stored == null) return result;

        identityProjection!.SetVersion(result.Snapshot, stored);
        return result with { LastEvent = stored };
    }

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
                    var rest = identity.AllCandidates.Where(e => skipped.All(x => x.Event.Sequence != e.Sequence)).ToList();
                    var slice = await sliceIdentityAsync(operations, identity, rest).ConfigureAwait(false);

                    result = await foldAsync(identity.Ticket.TenantId, identity.Id, default, null, false,
                        slice?.Events() ?? [], operations, storage, cancellation).ConfigureAwait(false);
                }

                identity.Result = withStoredVersion(result) with { Skipped = skipped };
                return;
            }
            catch (ApplyEventException e) when (errors.SkipApplyErrors && e.Event.Sequence > 0 &&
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
        => !errors.SkipApplyErrors && CompositeMember == null && projectionCanPark && _store.SupportsParkedIdentities &&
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
