using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using ImTools;
using JasperFx.Blocks;
using JasperFx.Core;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;
using Polly;

namespace JasperFx.Events.Daemon;

public partial class AggregationRunner<TDoc, TId, TOperations, TQuerySession> : IGroupedProjectionRunner, IAggregateCaching<TId, TDoc>, IIdentityRebuilder
    where TOperations : TQuerySession, IStorageOperations where TId : notnull where TDoc : notnull
{
    private readonly Lock _cacheLock = new();
    private readonly IEventDatabase _database;
    private readonly ILogger _logger;
    private readonly IEventStore<TOperations, TQuerySession> _store;
    private ImHashMap<string, IAggregateCache<TId, TDoc>> _caches = ImHashMap<string, IAggregateCache<TId, TDoc>>.Empty;

    // #4730: cache mutations from the current build, applied to the cache only AFTER the batch
    // commits (ApplyPendingCacheUpdates). Reassigned per build, so a failed/uncommitted build
    // leaves no mutations behind for a retry to read. Composite batches bypass this and write the
    // cache during build (see _populateCacheImmediately) because downstream stages read upstream
    // in-flight aggregates from the cache within the same batch (marten#4329).
    private ConcurrentQueue<(IAggregateCache<TId, TDoc> Cache, TId Id, TDoc? Snapshot, bool Remove)> _pendingCacheUpdates = new();
    private bool _populateCacheImmediately;

    // jasperfx#525: the deferred-rebuild write accumulator. Unlike _pendingCacheUpdates (reset per batch),
    // this persists across ranges for the whole rebuild until a flush commits or a stop discards it, so a
    // stream spanning several pages is written exactly once per flush window instead of once per page. Guarded
    // by _bufferLock because slices within a range are applied on a parallel Block. Non-null only while a
    // deferred rebuild is active (RebuildFlushThreshold > 0, Rebuild mode, Individual batch).
    //
    // Deliberately not System.Threading.Lock (jasperfx#1041). This is the one daemon lock that is really
    // contended, by the block's ten workers, and Lock measured no better than Monitor there and up to 30%
    // worse at eight threads. Its gain is on an uncontended acquire, which is 4ns against a slice's work.
    private readonly object _bufferLock = new();
    private RebuildFlushWindow? _flush;
    private bool _deferWrites;

    private int rebuildFlushThreshold => Projection.Options.RebuildFlushThreshold;

    public AggregationRunner(IEventStore<TOperations, TQuerySession> store, IEventDatabase database,
        IAggregationProjection<TDoc, TId, TOperations, TQuerySession> projection,
        SliceBehavior sliceBehavior, IEventSlicer slicer, ILogger logger)
    {
        Projection = projection;
        SliceBehavior = sliceBehavior;
        _store = store;
        _database = database;
        _logger = logger;
        Slicer = slicer;
    }

    public IAggregationProjection<TDoc, TId, TOperations, TQuerySession> Projection { get; }

    public IEventSlicer Slicer { get; }

    public ValueTask DisposeAsync()
    {
        return new ValueTask();
    }

    public SliceBehavior SliceBehavior { get; }

    public async Task<IProjectionBatch> BuildBatchAsync(EventRange range, ShardExecutionMode mode,
        CancellationToken cancellation)
    {
        Projection.StartBatch();

        // #4730: discard any cache mutations from a prior build that did not commit (e.g. a build
        // that threw, or a skip-and-rebuild attempt) before accumulating this build's mutations.
        _pendingCacheUpdates = new();

        // marten#6003: the same for parks and unparks, and the parked set's one load per shard start
        await prepareParkingAsync(range, mode, cancellation).ConfigureAwait(false);

        // Composite member batches must populate the cache during build so a downstream stage can
        // read an upstream stage's in-flight aggregate (marten#4329). Standalone (Individual)
        // batches defer cache population until the batch commits.
        _populateCacheImmediately = range.BatchBehavior == BatchBehavior.Composite;

        // jasperfx#525: for a threshold-enabled Individual rebuild batch, the per-slice writes below are
        // buffered instead of executed, and the (empty) batch built here is used only to load prior snapshots.
        // Open the accumulator once and keep it across ranges until a flush or discard.
        _deferWrites = DefersRebuildWrites(mode, range);
        if (_deferWrites)
        {
            lock (_bufferLock)
            {
                _flush ??= new RebuildFlushWindow();
                // Seed the flush window's floor from the first range so the flush's progression update keys off
                // the projection's current committed progression.
                _flush.EnsureFloor(range.SequenceFloor);
            }
        }

        // jasperfx#598/#610: the blue/green side-effect gate's warm-up now runs as ORDINARY Continuous
        // catch-up on a started agent rather than as a bounded Rebuild replay inside the start path. The
        // mode therefore stays Continuous for everything the execution decides for itself — deferred
        // rebuild writes, error handling, batch semantics — and only the per-slice side-effect decision
        // sees Rebuild, which is the one thing the gate ever meant to suppress. Read once per range: the
        // agent clamps its loading to the gate mark, so no range ever straddles the flip.
        var applyMode = range.Agent.SideEffectsSuppressed ? ShardExecutionMode.Rebuild : mode;

        var batch = range.ActiveBatch as IProjectionBatch<TOperations, TQuerySession> ?? await _store.StartProjectionBatchAsync(range, _database, mode, Projection.Options, cancellation);

        try
        {
            await buildIntoAsync(batch, range, mode, applyMode, cancellation).ConfigureAwait(false);
        }
        catch
        {
            AbandonBuild();

            // jasperfx#1256: a build that fails is built again into a new batch, so this one would never be disposed.
            // A composite member's batch is its parent's to dispose.
            if (!ReferenceEquals(batch, range.ActiveBatch))
            {
                try
                {
                    await batch.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    // Never in place of the failure that got here
                    _logger.LogDebug(e, "Error disposing the batch of a failed build for {Projection}", Projection.Name);
                }
            }

            throw;
        }

        return batch;
    }

    private async Task buildIntoAsync(IProjectionBatch<TOperations, TQuerySession> batch, EventRange range,
        ShardExecutionMode mode, ShardExecutionMode applyMode, CancellationToken cancellation)
    {
        if (SliceBehavior == SliceBehavior.JustInTime)
        {
            // TODO -- instrument this maybe?
            // This will need to pass in the database somehow for slicers that use a Marten database
            await range.SliceAsync(Slicer);
        }

        // marten#6550
        if (range.DeletionPlaces.Count > 0)
        {
            foreach (var slice in range.Groups.OfType<SliceGroup<TDoc, TId>>().SelectMany(x => x.Slices))
            {
                slice.PlaceDeletions(range.DeletionPlaces);
            }
        }

        // marten#6544
        await addBriefDeletionsAsync(range, batch, cancellation).ConfigureAwait(false);

        // Kept for AbandonBuild, whatever leaves the grouping below
        _lastBuild = range.Groups.OfType<SliceGroup<TDoc, TId>>()
            .Select(x => (x.TenantId, (IReadOnlyList<TId>)x.Slices.Select(slice => slice.Id).ToArray())).ToArray();

        // marten#6003: the slice index rows of this page, taken before anything leaves the grouping
        var sliceIndex = collectSliceIndex(range);
        if (_deferWrites && sliceIndex is { Count: > 0 })
        {
            lock (_bufferLock)
            {
                _flush!.SliceIndex.AddRange(sliceIndex);
            }

            sliceIndex = null;
        }

        // Concurrent because it has two writers: the block's OnError, invoked from the block's own
        // threads, and the jasperfx#683 inline path below, invoked from this one. The block runs in the
        // background across groups, so an inline group can be applying while a previous group's posted
        // slices are still completing. (The block side alone was already unguarded here.)
        var exceptions = new ConcurrentQueue<Exception>();
        var builder = new Block<EventSliceExecution>(10, async (execution, _) =>
        {
            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            await ApplyChangesAsync(applyMode, batch, execution.Operations, execution.Slice, execution.Storage,
                execution.Cache, cancellation);
        });

        builder.OnError = (_, e) => exceptions.Enqueue(e);

        // jasperfx#683: a storage that cannot take concurrent slices (an EF Core DbContext-backed one)
        // gets applied inline instead of posted into the block. Both routes run the SAME handler and
        // collect into the SAME exception list, so everything downstream of here -- MarkSliceAction, the
        // single-vs-aggregate throw below, ApplyPendingCacheUpdates -- is unchanged either way. The
        // block's width is fixed at construction and the storage is not known until processBatchAsync,
        // which is why this is a routing decision rather than a width of one.
        async Task applyInlineAsync(EventSliceExecution execution)
        {
            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await ApplyChangesAsync(applyMode, batch, execution.Operations, execution.Slice,
                    execution.Storage, execution.Cache, cancellation);
            }
            catch (Exception e)
            {
                // Mirrors builder.OnError rather than propagating: a slice that throws must not abandon
                // the slices after it, because the range's other slices still have to be marked.
                exceptions.Enqueue(e);
            }
        }

        // jasperfx#1201: a per-identity rebuild waiting for a batch is bound to this one. Null, or zero work,
        // whenever nothing has been requested, which is the whole of the idle cost on this path.
        var identityRebuilds = _identityRebuilds;
        if (identityRebuilds is { Work: > 0 })
        {
            await bindIdentityRebuildsAsync(identityRebuilds, range, batch, mode, cancellation).ConfigureAwait(false);
        }

        // marten#6003: after the binding, so a replay that failed leaves its identity's page to be held again. Turns
        // unreadable events into parks, and drops every slice of a parked identity.
        applyParkedFilter(range);

        // jasperfx#1573: a composite's batch may carry the rebuild of one document
        if (range.Repair is { } repair)
        {
            await repairDocumentsAsync(repair, range, batch, applyMode, cancellation).ConfigureAwait(false);
        }

        var groups = range.Groups.OfType<SliceGroup<TDoc, TId>>().ToArray();
        var identitiesInBatch = _parkingThisBuild ? groups.Sum(x => x.Slices.Count) + _pendingParks.Count : 0;
        foreach (var group in groups)
        {
            await processBatchAsync(cancellation, batch, group, builder, applyInlineAsync);
        }

        await builder.WaitForCompletionAsync().ConfigureAwait(false);

        foreach (var group in groups)
        {
            foreach (var slice in group.Slices)
            {
                range.MarkSliceAction(group.TenantId, slice);
            }
        }

        if (exceptions.Count == 1)
        {
            ExceptionDispatchInfo.Throw(exceptions.Single());
        }
        else if (!exceptions.IsEmpty)
        {
            throw new AggregateException(exceptions);
        }

        // marten#6544, marten#6550
        await findDeletionsAsync(range, groups, batch, cancellation).ConfigureAwait(false);

        // marten#6003: the parked rows and the slice index ride this batch, so they commit with its progression or not
        // at all
        writePendingParks(range, batch, identitiesInBatch);
        if (!_deferWrites) writeSliceIndex(batch, range.ShardName, sliceIndex);

        // #4730: for standalone (Individual) batches, both cache population and compaction are
        // deferred to ApplyPendingCacheUpdates, which the execution calls only after the batch
        // commits. Composite member batches populated the cache during build above and defer
        // compaction until every stage has run (CompositeExecution calls CompactCachesAsync after
        // all stages complete) so a downstream stage can read the upstream stage's in-flight
        // entities without them being evicted out from under it. See JasperFx/marten#4329.

        await Projection.EndBatchAsync();

        lock (_bufferLock)
        {
            if (_deferWrites) _flush!.HoldsEarlierRanges = true;
        }
    }

    // The identities the last build folded, by tenant
    private (string TenantId, IReadOnlyList<TId> Identities)[] _lastBuild = [];

    public void AbandonBuild()
    {
        foreach (var (tenantId, identities) in _lastBuild)
        {
            var cache = CacheFor(tenantId);
            foreach (var identity in identities) cache.TryRemove(identity);
        }

        _lastBuild = [];

        lock (_bufferLock)
        {
            if (_deferWrites) _flush?.AbandonRange();
        }
    }

    // False once a failed build has folded onto what earlier pages buffered: those pages would have to be read again
    public bool CanBuildAgain
    {
        get
        {
            lock (_bufferLock)
            {
                return !_deferWrites || _flush is not { IsBroken: true };
            }
        }
    }

    public Task CompactCachesAsync()
    {
        try
        {
            foreach (var pair in _caches.Enumerate())
            {
                pair.Value.CompactIfNecessary();
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to compact aggregate caches for {ProjectionName}", Projection.Name);
        }

        return Task.CompletedTask;
    }

    // #4730: flush the cache mutations built up during the just-committed batch. Only called by the
    // execution AFTER the batch commits, so the cache reflects committed state only — a failed or
    // retried build never reaches here and its mutations are discarded at the next BuildBatchAsync.
    // (No-op for composite member batches, which wrote the cache during build and left this empty.)
    public void ApplyPendingCacheUpdates()
    {
        while (_pendingCacheUpdates.TryDequeue(out var update))
        {
            if (update.Remove)
            {
                update.Cache.TryRemove(update.Id);
            }
            else
            {
                update.Cache.Store(update.Id, update.Snapshot!);
            }
        }

        // marten#6003: the parks and unparks this batch wrote are now real. Before the rebuilds bound to it complete,
        // so a caller awaiting a replay sees the identity unparked.
        promoteParkingChanges();

        // jasperfx#1201: the batch committed, so the per-identity rebuilds bound to it are done. After the cache
        // took their re-folds, before the next batch is built.
        completeBoundIdentityRebuilds();

        try
        {
            foreach (var pair in _caches.Enumerate())
            {
                pair.Value.CompactIfNecessary();
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to compact aggregate caches for {ProjectionName}", Projection.Name);
        }
    }

    private void storeInCache(IAggregateCache<TId, TDoc> cache, TId id, TDoc snapshot)
    {
        if (_populateCacheImmediately)
        {
            cache.Store(id, snapshot);
        }
        else
        {
            _pendingCacheUpdates.Enqueue((cache, id, snapshot, false));
        }
    }

    private void removeFromCache(IAggregateCache<TId, TDoc> cache, TId id)
    {
        if (_populateCacheImmediately)
        {
            cache.TryRemove(id);
        }
        else
        {
            _pendingCacheUpdates.Enqueue((cache, id, default, true));
        }
    }

    private async Task processBatchAsync(CancellationToken cancellation, IProjectionBatch<TOperations, TQuerySession> batch, SliceGroup<TDoc, TId> group,
        Block<EventSliceExecution> builder, Func<EventSliceExecution, Task> applyInlineAsync)
    {
        var operations = batch.SessionForTenant(group.TenantId);
        var cache = CacheFor(group.TenantId);

        var needToBeFetched = new List<EventSlice<TDoc, TId>>();
        var storage = await operations.FetchProjectionStorageAsync<TDoc, TId>(group.TenantId, cancellation);

        // jasperfx#683: resolved per tenant group, so a store is free to answer differently per tenant.
        Func<EventSliceExecution, Task> submitAsync = storage.IsThreadSafe
            ? execution => builder.PostAsync(execution).AsTask()
            : applyInlineAsync;

        group.Operations = operations;
        await Projection.EnrichEventsAsync(group, operations, cancellation);

        foreach (var slice in group.Slices)
        {
            // jasperfx#525: during a deferred rebuild the authoritative in-flight aggregate lives in the flush
            // accumulator (its write was buffered, never sent to the database), so a later range for the same
            // stream must read it back from there — otherwise it would reload null and lose the earlier pages.
            // Ids already flushed in an earlier window are absent here and fall through to the database load
            // below, which is correct because they were written there.
            if (_deferWrites && tryFindPendingSnapshot(group.TenantId, slice.Id, out var pending))
            {
                slice.Snapshot = pending;
                await submitAsync(new EventSliceExecution(slice, operations, storage, cache));
            }
            // If you can find the snapshot in the cache, use that
            else if (cache.TryFind(slice.Id, out var snapshot))
            {
                slice.Snapshot = snapshot;

                await submitAsync(new EventSliceExecution(slice, operations, storage, cache));
            }
            else
            {
                // Otherwise, this will need to be fetched
                needToBeFetched.Add(slice);
            }
        }

        var snapshots = await storage.LoadManyAsync(needToBeFetched.Select(x => x.Id).ToArray(), cancellation);
        foreach (var slice in needToBeFetched)
        {
            if (snapshots.TryGetValue(slice.Id, out var snapshot))
            {
                slice.Snapshot = snapshot;
            }

            await submitAsync(new EventSliceExecution(slice, operations, storage, cache));
        }
    }

    // jasperfx#1321: the projection decides, so an override of its hook is honored
    public bool TryBuildReplayExecutor(out IReplayExecutor executor)
    {
        executor = default!;
        if (Projection is not IProjectionSource<TOperations, TQuerySession> source ||
            !source.TryBuildReplayExecutor(_store, _database, out var built))
        {
            return false;
        }

        if (built is IUsesLogger uses) uses.Logger = _logger;
        executor = built;
        return true;
    }

    ErrorHandlingOptions IGroupedProjectionRunner.ErrorHandlingOptions(ShardExecutionMode mode)
    {
        return _store.ErrorHandlingOptions(mode);
    }

    // jasperfx#1256. Null from a store test double that doesn't answer it.
    ResiliencePipeline IGroupedProjectionRunner.ResiliencePipeline => _store.ResiliencePipeline ?? ResiliencePipeline.Empty;

    // Assume this is pointed at the correct tenant id from the get go
    // THIS IS ONLY USED FOR ASYNC!!!
    public async Task ApplyChangesAsync(ShardExecutionMode mode,
        IProjectionBatch batch,
        TOperations operations,
        EventSlice<TDoc, TId> slice,
        IProjectionStorage<TDoc, TId> storage,
        IAggregateCache<TId, TDoc> cache,
        CancellationToken cancellation)
    {
        if (slice.TenantId != storage.TenantId)
        {
            throw new InvalidOperationException(
                $"TenantId does not match from the slice '{slice.TenantId}' and storage '{storage.TenantId}'");
        }

        var compactedMarker = slice.FastForwardForCompacting();

        TDoc? snapshot = default;
        ActionType action = default;
        var determined = false;
        var holdsDeleteEvent = Projection.MatchesAnyDeleteType(slice.Events());

        if (holdsDeleteEvent)
        {
            // jasperfx#1536: a DeleteEvent<T>() event drops the document at that event, and a later event in the
            // same slice can create it again, as the inline path folds it. When an event that could do that follows
            // the last delete, the projection decides; only if it really ends with a document does the slice go
            // down the ordinary write path below. Otherwise, and whenever the delete is last, this short-circuit
            // runs exactly as before, so its archive, cache and ProjectionDeleted handling are unchanged.
            if (deleteIsFollowedByRecreatingEvents(slice.Events()))
            {
                var decision = await decideAsync(operations, slice, storage, cache, cancellation)
                    .ConfigureAwait(false);
                if (decision.Parked) return;

                if (recreatesTheDocument(decision.Snapshot, decision.Action))
                {
                    (snapshot, action) = (decision.Snapshot, decision.Action);
                    determined = true;
                }
            }
        }

        if (holdsDeleteEvent && !determined)
        {
            if (mode == ShardExecutionMode.Continuous)
            {
                await processPossibleSideEffects(batch, operations, slice).ConfigureAwait(false);
            }

            // A DeleteEvent<T> registration deletes through this short-circuit rather than
            // through DetermineActionAsync/buildActionAsync. A pre-existing snapshot is what
            // makes this a real deletion and signals stream ownership; with no prior snapshot
            // buildActionAsync maps to ActionType.Nothing, so this stays a no-op.
            // See issue JasperFx/marten#4093.
            var ownsStream = slice.Snapshot != null;

            // jasperfx#525: buffer the delete tombstone (idempotent when replayed at flush) instead of writing
            // it now; the stream-archive rides the flush batch too. Cache is untouched because the accumulator
            // is the authoritative in-flight source during a deferred rebuild.
            if (_deferWrites)
            {
                if (ownsStream)
                {
                    slice.RecordAction(ActionType.Delete);
                    slice.Snapshot = default;
                }

                recordDeferredWrite(storage.TenantId, slice.Id, ActionType.Delete, default, null,
                    wouldArchiveStream(slice, ownsStream));
                return;
            }

            maybeArchiveStream(storage, slice, ownsStream);

            if (ownsStream)
            {
                // Record the delete and clear the snapshot so MarkSliceAction fans the synthetic
                // ProjectionDeleted<TDoc,TId> event to downstream composite stages. Without this,
                // ResultingAction stayed at Nothing (and slice.Snapshot non-null), so later stages
                // saw a stale Updated<TDoc> instead of the deletion — or nothing at all. This
                // mirrors the DetermineActionAsync delete path below. See issue JasperFx/jasperfx#483.
                slice.RecordAction(ActionType.Delete);
                slice.Snapshot = default;
                removeFromCache(cache, slice.Id);
            }

            storage.Delete(slice.Id);
            return;
        }

        if (!determined)
        {
            var decision = await decideAsync(operations, slice, storage, cache, cancellation).ConfigureAwait(false);
            if (decision.Parked) return;

            (snapshot, action) = (decision.Snapshot, decision.Action);
        }

        slice.RecordAction(action);

        if (action == ActionType.Nothing)
        {
            // ⚠️ jasperfx#778, the async half of what jasperfx#780 closed inline. Archival is decided
            // by the slice's events and by ownership, never by whether the aggregate changed —
            // Archived carries no state, so an aggregate has no reason to declare an Apply for it and
            // a slice carrying it alone leaves the action at Nothing, which used to return here and
            // never archive. Ownership is the pre-loaded snapshot alone, since Nothing means no new
            // one was produced.
            maybeArchiveUnchangedStream(storage, slice);

            return;
        }

        (var lastEvent, snapshot) = Projection.TryApplyMetadata(slice.EventsForMetadata(), snapshot, slice.Id, storage);

        // jasperfx#1214: a slice that ends with its Compacted<T> marker (a stream compacted with nothing appended
        // since) has no event left after the fast-forward. The marker is still the slice's last event, so a store
        // takes the revision from it instead of getting a null last event.
        lastEvent ??= compactedMarker;

        // Ownership: either there was a pre-loaded snapshot or the slice's events
        // materialized one. Siblings that did neither skip the archive.
        // See issue JasperFx/marten#4093.
        var ownsResultingStream = slice.Snapshot != null || snapshot != null;

        // Set the resulting aggregate on the slice in EVERY mode. A composite stage fans an
        // Updated<TDoc> event to its downstream stages via MarkSliceAction, which only emits when
        // slice.Snapshot is non-null. Gating this on Continuous (as the side effects below are)
        // meant a composite rebuild/catch-up produced no upstream snapshot, so downstream stages
        // lost the synthetic Updated<TDoc>/References<T> events and threw NREs. The side effects
        // themselves (RaiseSideEffects -> raised events / published messages) stay Continuous-only
        // so a rebuild does not re-emit them. See marten#4729.
        slice.Snapshot = snapshot;

        // jasperfx#525: buffer the resulting write keyed by aggregate id (a later range overwrites this entry,
        // which is the dedup) rather than sending it to the database now. Side effects never run in a rebuild,
        // so nothing else here needs the batch. The buffered snapshot becomes the in-flight read for later
        // ranges (see processBatchAsync) and is materialized into a single op at flush.
        if (_deferWrites)
        {
            recordDeferredWrite(storage.TenantId, slice.Id, action, snapshot, lastEvent,
                wouldArchiveStream(slice, ownsResultingStream));
            return;
        }

        maybeArchiveStream(storage, slice, ownsStream: ownsResultingStream);

        if (mode == ShardExecutionMode.Continuous)
        {
            await processPossibleSideEffects(batch, operations, slice).ConfigureAwait(false);
        }

        // #4730: cache mutations route through storeInCache/removeFromCache so that for standalone
        // (Individual) batches they are deferred until ApplyPendingCacheUpdates runs after commit.
        switch (action)
        {
            case ActionType.Delete:
                removeFromCache(cache, slice.Id);
                storage.Delete(slice.Id);
                break;
            case ActionType.Store:
                storeInCache(cache, slice.Id, snapshot!);
                storage.StoreProjection(snapshot!, lastEvent, Projection.Scope);
                break;
            case ActionType.HardDelete:
                removeFromCache(cache, slice.Id);
                storage.HardDelete(snapshot!);
                break;
            case ActionType.UnDeleteAndStore:
                storage.UnDelete(snapshot!);
                storeInCache(cache, slice.Id, snapshot!);
                storage.StoreProjection(snapshot!, lastEvent, Projection.Scope);
                break;
            case ActionType.StoreThenSoftDelete:
                storage.StoreProjection(snapshot!, lastEvent, Projection.Scope);
                removeFromCache(cache, slice.Id);
                storage.Delete(slice.Id);
                break;
        }
    }

    private readonly record struct SliceDecision(bool Parked, TDoc? Snapshot, ActionType Action);

    // The projection's verdict for one slice. In a build that parks failing identities, a failure to apply an event
    // parks the slice instead of failing the batch, and the caller writes nothing for it.
    private async ValueTask<SliceDecision> decideAsync(TOperations operations, EventSlice<TDoc, TId> slice,
        IProjectionStorage<TDoc, TId> storage, IAggregateCache<TId, TDoc> cache, CancellationToken cancellation)
    {
        if (!_parkingThisBuild)
        {
            var (snapshot, action) = await Projection.DetermineActionAsync(operations, slice.Snapshot, slice.Id,
                storage, slice.Events(), cancellation).ConfigureAwait(false);
            return new SliceDecision(false, snapshot, action);
        }

        try
        {
            var (snapshot, action) = await Projection.DetermineActionAsync(operations, slice.Snapshot, slice.Id,
                storage, slice.Events(), cancellation).ConfigureAwait(false);
            return new SliceDecision(false, snapshot, action);
        }
        // marten#6003: park the identity instead of failing the batch. A systemic database failure is nobody's
        // slice, so it still fails the batch and pauses the shard (jasperfx#1029).
        catch (ApplyEventException e) when (!ProjectionExceptions.IsSystemicDatabaseFailure(e))
        {
            parkFailedSlice(slice, cache, e);
            return new SliceDecision(true, default, ActionType.Nothing);
        }
    }

    /// <summary>
    /// jasperfx#1536: whether a slice that holds a <c>DeleteEvent&lt;T&gt;()</c> event has an event after the last
    /// one that could create the document again. An <see cref="Archived" /> marker cannot: "delete, then archive
    /// the stream" in one save is idiomatic, and the inline path ignores it the same way. Only called once
    /// <see cref="IAggregationProjection{TDoc,TId,TOperations,TQuerySession}.MatchesAnyDeleteType" /> answered true
    /// for the whole slice, so a delete event is somewhere in it.
    /// </summary>
    private bool deleteIsFollowedByRecreatingEvents(IReadOnlyList<IEvent> events)
    {
        for (var i = events.Count - 1; i >= 0; i--)
        {
            var e = events[i];

            // The delete-type test is the projection's own, asked one event at a time
            if (Projection.MatchesAnyDeleteType(new[] { e })) return false;

            if (e is IEvent<Archived>) continue;

            return true;
        }

        return false;
    }

    // jasperfx#1536: only a verdict that ends with a document takes a slice holding a delete event off the delete
    // short-circuit.
    private static bool recreatesTheDocument(TDoc? snapshot, ActionType action) =>
        snapshot != null && action is ActionType.Store or ActionType.UnDeleteAndStore;

    public IAggregateCache<TId, TDoc> CacheFor(string tenantId)
    {
        if (_caches.TryFind(tenantId, out var cache))
        {
            return cache;
        }

        lock (_cacheLock)
        {
            if (_caches.TryFind(tenantId, out cache))
            {
                return cache;
            }

            cache = Projection.Options.CacheLimitPerTenant == 0
                ? new NulloAggregateCache<TId, TDoc>()
                : new RecentlyUsedCache<TId, TDoc> { Limit = Projection.Options.CacheLimitPerTenant };

            _caches = _caches.AddOrUpdate(tenantId, cache);

            return cache;
        }
    }

    /// <summary>
    /// Archive the stream of a slice that produced no aggregate change — jasperfx#778.
    /// </summary>
    /// <remarks>
    /// Split out rather than inlined because the deferred rebuild window (jasperfx#525) cannot simply
    /// take a <c>recordDeferredWrite(..., ActionType.Nothing, ...)</c> here: the window keys one
    /// pending write per aggregate id and a later record overwrites the earlier one, so a bare Nothing
    /// write would discard a <c>Store</c> already buffered for the same id in this window and lose its
    /// snapshot. The archive intent is merged onto whatever is already pending instead, and only
    /// becomes a write of its own when there is nothing to merge with.
    /// </remarks>
    private void maybeArchiveUnchangedStream(IProjectionStorage<TDoc, TId> storage, EventSlice<TDoc, TId> slice)
    {
        // Nothing means no new snapshot was produced, so a pre-loaded one is the only ownership signal
        // there is — the same rule the delete path above applies. marten#4093.
        var ownsStream = slice.Snapshot != null;

        if (!wouldArchiveStream(slice, ownsStream))
        {
            return;
        }

        if (!_deferWrites)
        {
            storage.ArchiveStream(slice.Id, slice.TenantId);

            return;
        }

        lock (_bufferLock)
        {
            var pending = _flush!.TryGetPending(storage.TenantId, slice.Id, out var existing)
                ? existing with { ArchiveStream = true }
                : new PendingWrite(ActionType.Nothing, default, null, true);

            _flush.Record(storage.TenantId, slice.Id, pending);
        }
    }

    private void maybeArchiveStream(IProjectionStorage<TDoc, TId> storage, EventSlice<TDoc, TId> slice, bool ownsStream)
    {
        if (Projection.Scope != AggregationScope.SingleStream) return;

        // Only the single-stream projection that actually owns the stream — as signalled
        // by a snapshot being present either before or after the slice is applied —
        // should archive the stream. In a composite projection with multiple single
        // stream children, sibling projections otherwise fire redundant (or phantom)
        // stream-archival operations. See issue JasperFx/marten#4093.
        if (!ownsStream) return;

        if (slice.Events().OfType<IEvent<Archived>>().Any())
        {
            storage.ArchiveStream(slice.Id, slice.TenantId);
        }
    }

    // jasperfx#525: would maybeArchiveStream have archived this stream? Used to record the archive intent onto
    // a buffered write so the archive rides the flush batch instead of being emitted per range.
    private bool wouldArchiveStream(EventSlice<TDoc, TId> slice, bool ownsStream)
        => Projection.Scope == AggregationScope.SingleStream
           && ownsStream
           && slice.Events().OfType<IEvent<Archived>>().Any();

    // jasperfx#525
    public bool DefersRebuildWrites(ShardExecutionMode mode, EventRange range)
        => mode == ShardExecutionMode.Rebuild
           && range.BatchBehavior == BatchBehavior.Individual
           && rebuildFlushThreshold > 0
           // Skipping a failing event builds the page again, and what the pages before it buffered is only in memory,
           // where the failed build has folded onto it
           && _store.ErrorHandlingOptions(mode) is not { SkipApplyErrors: true };

    // jasperfx#525
    public int DeferredWriteCount
    {
        get
        {
            lock (_bufferLock)
            {
                return _flush?.DirtyCount ?? 0;
            }
        }
    }

    // jasperfx#525: flush at the threshold, and always at the rebuild's target ceiling (the final range) so
    // progress reaches the ceiling and the rebuild completes even when the last window is already empty.
    public bool DeferredFlushDue(EventRange range)
    {
        if (!_deferWrites)
        {
            return false;
        }

        var reachedCeiling = range.Agent.HighWaterMark > 0 && range.SequenceCeiling >= range.Agent.HighWaterMark;

        lock (_bufferLock)
        {
            return reachedCeiling || (_flush?.DirtyCount ?? 0) >= rebuildFlushThreshold;
        }
    }

    private void recordDeferredWrite(string tenantId, TId id, ActionType action, TDoc? snapshot, IEvent? lastEvent,
        bool archiveStream)
    {
        lock (_bufferLock)
        {
            _flush!.Record(tenantId, id, new PendingWrite(action, snapshot, lastEvent, archiveStream));
        }
    }

    private bool tryFindPendingSnapshot(string tenantId, TId id, out TDoc? snapshot)
    {
        lock (_bufferLock)
        {
            if (_flush != null && _flush.TryGetPending(tenantId, id, out var write))
            {
                // #525: a buffered delete is a tombstone — a later range for the same stream must see the
                // aggregate as gone (null) rather than resurrecting the pre-delete snapshot from the buffer.
                snapshot = isRemoval(write.Action) ? default : write.Snapshot;
                return true;
            }
        }

        snapshot = default;
        return false;
    }

    // #525: actions that leave no live row behind, so the aggregate is "gone" for read-through and must be
    // dropped from the flushed-id set (a later re-create is then a fresh INSERT, not a reflush/UPSERT).
    private static bool isRemoval(ActionType action)
        => action is ActionType.Delete or ActionType.HardDelete;

    // jasperfx#525: emit exactly one operation per pending aggregate into a fresh batch, execute it, and only
    // then advance progress to the ceiling and promote this window's ids to the flushed set. If the flush
    // itself fails the accumulator is left intact, so a retry (or a fresh rebuild) rewrites the same state.
    public async Task FlushDeferredRebuildWritesAsync(EventRange range, long ceiling, CancellationToken cancellation)
    {
        List<(string TenantId, TId Id, PendingWrite Write, bool PreviouslyFlushed)> entries;
        List<SliceIndexEntry> sliceIndex;
        long windowFloor;
        lock (_bufferLock)
        {
            entries = _flush?.Drain().ToList() ?? new();
            sliceIndex = _flush?.SliceIndex.ToList() ?? new();
            windowFloor = _flush?.WindowFloor ?? range.SequenceFloor;
        }

        // Always build and execute a batch — even when there are no pending writes (e.g. the final range after a
        // threshold flush drained the window) — because the batch is what advances the projection's *committed*
        // progression in the database. MarkSuccessAsync only advances the agent's in-memory mark.
        //
        // The flush batch carries no events of its own — it only re-emits the accumulated snapshots — but a
        // store's StartProjectionBatchAsync may enumerate range.Events (e.g. Marten's natural-key hook), so give
        // it an empty (non-null) list. Its floor is the window floor (the current committed progression) so the
        // store's optimistic progression update `set last_seq_id = ceiling where last_seq_id = floor` matches.
        var flushRange = new EventRange(range.Agent, windowFloor, ceiling)
        {
            Events = new List<IEvent>()
        };
        var batch = await _store
            .StartProjectionBatchAsync(flushRange, _database, ShardExecutionMode.Rebuild, Projection.Options,
                cancellation).ConfigureAwait(false);

        var writeThrottle = range.Agent.BatchWriteThrottle;
        if (writeThrottle != null)
        {
            await writeThrottle.WaitAsync(cancellation).ConfigureAwait(false);
        }

        try
        {
            foreach (var group in entries.GroupBy(x => x.TenantId))
            {
                var operations = batch.SessionForTenant(group.Key);
                var storage = await operations.FetchProjectionStorageAsync<TDoc, TId>(group.Key, cancellation)
                    .ConfigureAwait(false);

                foreach (var entry in group)
                {
                    applyPendingWrite(storage, entry.Id, entry.Write, entry.PreviouslyFlushed);
                }
            }

            // marten#6003: a rebuild rewrites the slice index from its start, flush by flush
            writeSliceIndex(batch, range.ShardName, sliceIndex);

            await batch.ExecuteAsync(cancellation).ConfigureAwait(false);
            await range.Agent.MarkSuccessAsync(ceiling).ConfigureAwait(false);

            lock (_bufferLock)
            {
                _flush?.Commit(ceiling);
                _flush?.SliceIndex.RemoveRange(0, Math.Min(sliceIndex.Count, _flush.SliceIndex.Count));
            }
        }
        finally
        {
            writeThrottle.SafeRelease();
            await batch.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void applyPendingWrite(IProjectionStorage<TDoc, TId> storage, TId id, PendingWrite write,
        bool previouslyFlushed)
    {
        if (write.ArchiveStream)
        {
            storage.ArchiveStream(id, storage.TenantId);
        }

        switch (write.Action)
        {
            case ActionType.Delete:
                storage.Delete(id);
                break;
            case ActionType.Store:
                storage.StoreProjectionForRebuildFlush(write.Snapshot!, write.LastEvent, Projection.Scope,
                    previouslyFlushed);
                break;
            case ActionType.HardDelete:
                storage.HardDelete(write.Snapshot!);
                break;
            case ActionType.UnDeleteAndStore:
                storage.UnDelete(write.Snapshot!);
                storage.StoreProjectionForRebuildFlush(write.Snapshot!, write.LastEvent, Projection.Scope,
                    previouslyFlushed);
                break;
            case ActionType.StoreThenSoftDelete:
                storage.StoreProjectionForRebuildFlush(write.Snapshot!, write.LastEvent, Projection.Scope,
                    previouslyFlushed);
                storage.Delete(id);
                break;
        }
    }

    // jasperfx#525
    public void DiscardDeferredRebuildWrites()
    {
        lock (_bufferLock)
        {
            _flush = null;
            _deferWrites = false;
        }
    }

    // jasperfx#525: test seam mirroring what BuildBatchAsync does when a deferred rebuild is active, so unit
    // tests can drive ApplyChangesAsync/flush directly without standing up a full batch build.
    internal void BeginDeferredRebuildWindowForTesting()
    {
        _deferWrites = true;
        lock (_bufferLock)
        {
            _flush ??= new RebuildFlushWindow();
        }
    }

    internal readonly record struct PendingWrite(
        ActionType Action,
        TDoc? Snapshot,
        IEvent? LastEvent,
        bool ArchiveStream);

    // jasperfx#525: one flush window's worth of pending writes plus the set of ids already flushed earlier in
    // this rebuild. Not thread-safe on its own — always accessed under AggregationRunner._bufferLock.
    private sealed class RebuildFlushWindow
    {
        // Per tenant: the single latest pending write per aggregate id in the CURRENT window. A repeat write to
        // the same id overwrites the entry, which is the dedup that yields one op per aggregate per flush.
        private readonly Dictionary<string, Dictionary<TId, PendingWrite>> _pending = new();

        // Per tenant: ids already written in an EARLIER window this rebuild. A reflush of one of these routes as
        // an UPSERT rather than an INSERT.
        private readonly Dictionary<string, HashSet<TId>> _flushed = new();

        private bool _floorSet;

        // marten#6003: the slice index rows of the ranges buffered since the last flush
        public List<SliceIndexEntry> SliceIndex { get; } = new();

        public int DirtyCount { get; private set; }

        // Does the window hold the writes of a range that was built completely?
        public bool HoldsEarlierRanges { get; set; }

        // The build of a range failed after earlier ones were buffered, so the window can't be trusted or restored
        public bool IsBroken { get; private set; }

        // The build of a range failed
        public void AbandonRange()
        {
            if (HoldsEarlierRanges)
            {
                IsBroken = true;
                return;
            }

            _pending.Clear();
            SliceIndex.Clear();
            DirtyCount = 0;
        }

        // The event-sequence floor of the CURRENT (un-flushed) window == the projection's committed progression
        // right now. The flush batch must key its optimistic progression update on this value (Marten does
        // `set last_seq_id = ceiling where last_seq_id = floor`), so it tracks the last flushed ceiling — seeded
        // from the first buffered range's floor, then advanced to each flushed ceiling.
        public long WindowFloor { get; private set; }

        public void EnsureFloor(long rangeFloor)
        {
            if (!_floorSet)
            {
                WindowFloor = rangeFloor;
                _floorSet = true;
            }
        }

        public void Record(string tenantId, TId id, PendingWrite write)
        {
            if (!_pending.TryGetValue(tenantId, out var map))
            {
                map = new Dictionary<TId, PendingWrite>();
                _pending[tenantId] = map;
            }

            if (!map.ContainsKey(id))
            {
                DirtyCount++;
            }

            map[id] = write;
        }

        public bool TryGetPending(string tenantId, TId id, out PendingWrite write)
        {
            if (_pending.TryGetValue(tenantId, out var map))
            {
                return map.TryGetValue(id, out write);
            }

            write = default;
            return false;
        }

        public IEnumerable<(string TenantId, TId Id, PendingWrite Write, bool PreviouslyFlushed)> Drain()
        {
            foreach (var (tenantId, map) in _pending)
            {
                var alreadyFlushed = _flushed.TryGetValue(tenantId, out var set) ? set : null;
                foreach (var (id, write) in map)
                {
                    yield return (tenantId, id, write, alreadyFlushed?.Contains(id) == true);
                }
            }
        }

        public void Commit(long ceiling)
        {
            // The just-flushed ceiling becomes the committed progression, so it is the next window's floor.
            WindowFloor = ceiling;
            _floorSet = true;

            foreach (var (tenantId, map) in _pending)
            {
                if (!_flushed.TryGetValue(tenantId, out var set))
                {
                    set = new HashSet<TId>();
                    _flushed[tenantId] = set;
                }

                foreach (var (id, write) in map)
                {
                    // #525: a store leaves a live row (a later window's write for it must UPSERT); a delete
                    // removes the row, so drop it from the flushed set — a re-create is then a fresh INSERT.
                    if (isRemoval(write.Action))
                    {
                        set.Remove(id);
                    }
                    else
                    {
                        set.Add(id);
                    }
                }
            }

            _pending.Clear();
            DirtyCount = 0;
            HoldsEarlierRanges = false;
        }
    }

    // Look at AggregateApplicationRuntime processPossibleSideEffects
    private async Task processPossibleSideEffects(IProjectionBatch batch, TOperations operations,
        EventSlice<TDoc, TId> slice)
    {
        await Projection.RaiseSideEffects(operations, slice.Id, slice);
        await writeSideEffectsAsync(batch, slice).ConfigureAwait(false);
    }

    // The events and messages a slice's side effects raised, into the batch
    private async Task writeSideEffectsAsync(IProjectionBatch batch, EventSlice<TDoc, TId> slice)
    {
        if (slice.RaisedEvents != null)
        {
            slice.BuildOperations(_store.Registry, batch, Projection.Scope);
        }

        if (slice.PublishedMessages != null)
        {
            await slice.PublishMessagesAsync(batch).ConfigureAwait(false);
        }

        // Independent path for messages enqueued with per-message metadata via
        // slice.PublishMessage(message, metadata). Metadata carries through to the
        // IMessageSink implementation (e.g. Wolverine), which maps it onto its
        // native delivery options.
        if (slice.PublishedMessagesWithMetadata != null)
        {
            foreach (var (message, metadata) in slice.PublishedMessagesWithMetadata)
                await batch.PublishMessageAsync(message, metadata).ConfigureAwait(false);
        }
    }

    private record EventSliceExecution(
        EventSlice<TDoc, TId> Slice,
        TOperations Operations,
        IProjectionStorage<TDoc, TId> Storage,
        IAggregateCache<TId, TDoc> Cache);
}