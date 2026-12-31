#nullable enable

using JasperFx.Core;
using JasperFx.Events.Daemon;

namespace JasperFx.Events.Projections;

public interface IProjectionCleanupActions;

public record DeleteDocuments(Type DocumentType): IProjectionCleanupActions;

public record DeleteTableData(string TableIdentifier): IProjectionCleanupActions;

/// <summary>
///     Governs the advanced behavior of a projection shard running
///     in the projection daemon
/// </summary>
public class AsyncOptions
{
    private readonly List<IProjectionCleanupActions> _cleanups = new();
    private int? _maximumHopperSize;

    public IReadOnlyList<IProjectionCleanupActions> CleanUps => _cleanups;

    /// <summary>
    ///     The maximum range of events fetched at one time.
    ///     On a member of a composite projection this has no effect: set it on the composite.
    /// </summary>
    public int BatchSize { get; set; } = 500;

    /// <summary>
    ///     The maximum number of events to be held in memory in preparation
    ///     for determining projection updates. Defaults to two pages, 2 x <see cref="BatchSize"/>, unless
    ///     set explicitly. A shard that is behind holds this many events while it waits for a write slot,
    ///     so memory follows behind shards x hopper depth, and a deeper hopper does not buy throughput
    ///     when the writes are what is slow (jasperfx#1076).
    ///     On a member of a composite projection this has no effect: set it on the composite.
    /// </summary>
    public int MaximumHopperSize
    {
        get => _maximumHopperSize ?? 2 * BatchSize;
        set => _maximumHopperSize = value;
    }

    /// <summary>
    ///     Optional list of stored document or feature types that this projection
    ///     writes. This is used to help build out schema objects if the
    ///     async daemon is started before the rest of the application.
    /// </summary>
    public List<Type> StorageTypes { get; } = new();

    /// <summary>
    /// Enable the identity map mechanics to reuse documents within the session by their identity
    /// if a projection needs to make subsequent changes to the same document at one time. Default is no tracking
    /// On a member of a composite projection this has no effect: set it on the composite.
    /// </summary>
    public bool EnableDocumentTrackingByIdentity { get; set; }

    public bool TeardownDataOnRebuild { get; set; } = true;

    /// <summary>
    /// jasperfx#1046: the home of <see cref="JasperFxEventProjectionBase{TOperations,TQuerySession}.DeletePublishedTypesOnTeardown" />.
    /// False means <see cref="CleanUps" /> is the whole of this projection's document teardown.
    /// </summary>
    internal bool DeletePublishedTypesOnTeardown { get; set; } = true;

    /// <summary>
    /// jasperfx#480, for blue/green projection deploys. When a NEW version of this projection
    /// (ShardName.Version > 1) starts continuous execution and a PRIOR version's progression row is
    /// ahead of this version's own progress, the new version catches up to the prior version's mark
    /// with side effects suppressed and only emits them past that mark — so RaiseSideEffects (raised
    /// events / published messages) only fires for events the previous version never processed.
    /// Default is true as of JasperFx 3.0 (jasperfx#1075). Set it to false to have the new version emit
    /// side effects over the whole replay, as earlier releases did.
    /// On a member of a composite projection this has no effect: set it on the composite.
    ///
    /// <para>
    /// jasperfx#598/#610: the suppressed catch-up runs on a normally started, normally assignable
    /// agent rather than as a replay inside the start path. A gated shard therefore starts in
    /// milliseconds like any other and reports its warm-up through the usual channels —
    /// <see cref="ShardState.SideEffectsSuppressed"/> and <see cref="ShardState.SideEffectGateMark"/>
    /// say "running, but not emitting side effects yet". Use
    /// <c>DaemonSettings.MaxConcurrentSideEffectGateWarmupsPerDatabase</c> to pace how many shards
    /// warm up at once.
    /// </para>
    /// </summary>
    public bool GateSideEffectsBehindPriorVersion { get; set; } = true;

    /// <summary>
    /// The maximum number of aggregates that will be cached per tenant in a 2nd level,
    /// most recently used cache during async projection. Defaults to 0 (the aggregate cache
    /// is disabled) so async projection behavior matches re-fetching committed state from the
    /// database on every batch. Set to a positive number to opt into the cache for
    /// cache-friendly/rebuild-heavy workloads; with the cache on, entries are only populated
    /// after the owning batch commits, and what a failed build folded is dropped, so a
    /// failed/retried batch cannot double-apply (see marten#4730 and jasperfx#1579).
    /// Unlike the shard settings, this one is read from each member of a composite projection, not from
    /// the composite.
    /// </summary>
    public int CacheLimitPerTenant { get; set; } = 0;

    /// <summary>
    /// jasperfx#525, rebuild-mode only. When greater than 0, the async daemon defers projected-document
    /// writes during a rebuild, accumulating only the latest snapshot (or a tombstone) per aggregate id in
    /// memory and flushing to the database when the number of dirty aggregates reaches this threshold or the
    /// rebuild reaches its target ceiling. This guarantees exactly one write per aggregate per flush window,
    /// which is the prerequisite for INSERT-only (binary COPY) rebuild batches. 0 (the default) keeps the
    /// flush-per-page behavior and is a complete no-op. Applies to Individual (non-composite) aggregation
    /// batches only; composite projections are excluded in v1. A rebuild that skips failing events
    /// (<c>RebuildErrors.SkipApplyErrors</c>) also writes per page: skipping an event builds its page again, which it
    /// can't do on top of what is only in memory (jasperfx#1579).
    /// </summary>
    public int RebuildFlushThreshold { get; set; } = 0;

    /// <summary>
    /// jasperfx#1321: rebuild this projection in event order, or one identity after the other. Null (the default)
    /// takes the store's <see cref="IEventStore.DefaultRebuildStrategy" />. A projection that can't be rebuilt by
    /// identity is rebuilt by sequence, and the daemon reports why; see <see cref="RebuildStrategyDecision" />. Belongs
    /// to the shard, so on a member of a composite projection it has no effect.
    /// </summary>
    public RebuildStrategy? RebuildStrategy { get; set; }

    /// <summary>
    /// jasperfx#1573: a promise about a member of a composite projection that uses the documents of earlier stages. It
    /// is enough for this projection to see each of those documents once, in its final state
    /// (<see cref="Updated{T}" />), and for one that was deleted it is enough to know that it was deleted
    /// (<see cref="ProjectionDeleted{TDoc,TId}" />). Nothing can check this promise. The default is false, which means
    /// that the composite is rebuilt by sequence, and that is always right. It is for the developer who knows the data to
    /// decide: an AI assistant asks, and never sets it by itself.
    /// </summary>
    /// <remarks>
    /// A rebuild of the composite by identity finishes one stage before it begins the next, so a later stage never sees
    /// how an earlier document got to where it is, nor what a deleted one said. That is fine for a projection that copies
    /// from the documents it is given or adds them up, and removes its own data when one of them goes away. It is wrong
    /// for one that counts the changes, keeps a history of them, or keeps what it was told about a document after that
    /// document is gone, such as a customer that keeps an order's total after the order was deleted: in a rebuild by
    /// identity that total was never there. Of a document that was deleted more than once, or that exists again, only the
    /// last deletion is known, so it is wrong as well for one that counts deletions or keeps something across one. It is
    /// also wrong for one that reads documents of its own stage or a later one, whether in <c>EnrichEventsAsync()</c>, in a handler or in a custom grouping. Without the statement a
    /// composite with such a member is rebuilt by sequence, and the reason names the member. It is part of the
    /// projection's definition (jasperfx#1575).
    /// </remarks>
    public bool UpstreamStateIsEnough { get; set; }

    /// <summary>
    /// jasperfx#1573: a promise about a member of a composite projection that takes documents of an earlier stage. Each
    /// of its documents comes from exactly one of those, such as one invoice for one order. Nothing can check this
    /// promise in full. The default is false. It is for the developer who knows the data to decide: an AI assistant asks, and
    /// never sets it by itself.
    /// </summary>
    /// <remarks>
    /// It is only used by <see cref="IProjectionDaemon.RebuildIdentityAsync(string, string?, object, CancellationToken)" />.
    /// After one document of the earlier stage was rebuilt, this member's document is made again from its own events and
    /// that one document. If others went into it as well, as with a customer that adds up all of its orders, they would be
    /// missing from it afterwards. Without the promise the request is refused, and the reason names this member. The member
    /// needs <see cref="UpstreamStateIsEnough" /> too. A rebuild of the whole composite doesn't look at it, and it isn't part of the projection's
    /// definition, because it changes no document.
    /// </remarks>
    public bool HasOneUpstreamDocument { get; set; }

    private readonly List<Type> _documentsRead = new();
    private bool _readsNoOtherMember;

    /// <summary>
    /// jasperfx#1573, marten#5247: a statement about a member of a composite projection. It reads the documents of type
    /// <typeparamref name="T" />, which another member writes, however it does that: <c>EnrichWith&lt;T&gt;()</c>, a load
    /// or a query in <c>EnrichEventsAsync()</c>, in a handler, in a custom grouping, or in a helper that one of them
    /// calls. Say it once for each type. A type that a grouping rule names, such as in
    /// <c>Identity&lt;Updated&lt;T&gt;&gt;()</c>, is known without it.
    /// </summary>
    /// <remarks>
    /// The library can't see what a projection does with a session it is given. A member that is given one and says
    /// neither this nor <see cref="ReadsNoOtherMember" /> could read any other member, so its composite is rebuilt by
    /// sequence, and the reason names the member. Part of the projection's definition (jasperfx#1575).
    /// </remarks>
    public AsyncOptions ReadsDocumentsOf<T>()
    {
        if (_readsNoOtherMember)
        {
            throw new InvalidOperationException(
                $"{nameof(ReadsDocumentsOf)}<{typeof(T).Name}>() contradicts {nameof(ReadsNoOtherMember)}(), which was called before.");
        }

        if (!_documentsRead.Contains(typeof(T))) _documentsRead.Add(typeof(T));
        return this;
    }

    /// <summary>
    /// jasperfx#1573, marten#5247: a statement about a member of a composite projection that is given a session, for its
    /// enrichment or a custom grouping. Whatever it reads with it, no member of the composite writes, itself included.
    /// See <see cref="ReadsDocumentsOf{T}" />.
    /// </summary>
    public AsyncOptions ReadsNoOtherMember()
    {
        if (_documentsRead.Count > 0)
        {
            throw new InvalidOperationException(
                $"{nameof(ReadsNoOtherMember)}() contradicts {nameof(ReadsDocumentsOf)}<{_documentsRead[0].Name}>(), which was called before.");
        }

        _readsNoOtherMember = true;
        return this;
    }

    /// <summary>The document types of <see cref="ReadsDocumentsOf{T}" />.</summary>
    public IReadOnlyList<Type> DocumentsRead => _documentsRead;

    /// <summary>
    /// Did the projection say what it reads of other members, with <see cref="ReadsDocumentsOf{T}" /> or
    /// <see cref="ReadsNoOtherMember" />?
    /// </summary>
    public bool SaysWhatItReads => _readsNoOtherMember || _documentsRead.Count > 0;

    /// <summary>
    /// jasperfx#1321: how many identities a <see cref="Projections.RebuildStrategy.ByIdentity" /> rebuild loads, folds
    /// and commits together. The default is 100.
    /// </summary>
    public int RebuildByIdentityPageSize
    {
        get => _rebuildByIdentityPageSize;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _rebuildByIdentityPageSize = value;
        }
    }

    private int _rebuildByIdentityPageSize = 100;

    /// <summary>
    /// marten#6005: run this projection as this many shards, each with the events of its own range of the streams. The
    /// shards have their own agents, loaders, write batches and progress, so they can run on different nodes, and one
    /// that is slow or paused doesn't hold up the others. A power of two from 1 to <see cref="StreamSlices.Count" />.
    /// The default is 1: one shard, with the shard key <see cref="ShardName.All" />.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only for an asynchronous aggregation projection whose identity is the stream
    /// (<see cref="IdentityAccessClass.SingleStream" /> or <see cref="IdentityAccessClass.Stream" />), registered on
    /// its own and not in a composite projection, on an event store that supports it. Anything else is refused when the
    /// store is built.
    /// </para>
    /// <para>
    /// The shard keys are ranges of the <see cref="StreamSlices.Count" /> slices every stream is hashed into, for
    /// example <c>0000-0255</c> for the first of four; see <see cref="SliceRange" />. Changing the number for a
    /// projection that has data needs a new version of the projection or a rebuild. Until then its shards don't start,
    /// with the reason <see cref="Daemon.ShardStartFailureReason.ShardCountChanged" />.
    /// </para>
    /// <para>
    /// Every shard reads the whole sequence range and leaves out the streams of the others, so N shards read it N
    /// times. Settings such as <see cref="BatchSize" /> and
    /// <see cref="Daemon.ErrorHandlingOptions.MaxParkedIdentitiesPerShard" /> hold for each shard.
    /// </para>
    /// </remarks>
    public int ShardCount
    {
        get => _shardCount;
        set
        {
            if (!SliceRange.IsValidShardCount(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value,
                    $"{nameof(ShardCount)} has to be a power of two from 1 to {StreamSlices.Count}.");
            }

            _shardCount = value;
        }
    }

    private int _shardCount = 1;

    /// <summary>
    /// marten#6003: the projection's slice index, or null when it has none (the default). See
    /// <see cref="UseSliceIndex()" />.
    /// </summary>
    public SliceIndexOptions? SliceIndex { get; private set; }

    /// <summary>
    /// marten#6003: keep a slice index for this multi-stream projection. The async daemon records, in the batch that
    /// applies each event, which identities it went to. That makes one identity's events findable whatever the
    /// grouping rules are, so a failing identity can be parked and replayed, and (with
    /// <see cref="SliceIndexRetention.Full" />) one identity can be rebuilt from the start. Rows are kept for
    /// <see cref="SliceIndexRetention.ForParking" /> 7 days by default. Costs one more write per batch and a row per
    /// (event, identity) pair. Has no effect on a single-stream projection, or on an event store that does not support
    /// it.
    /// </summary>
    public SliceIndexOptions UseSliceIndex() => SliceIndex ??= new SliceIndexOptions();

    /// <summary>
    /// marten#6003: keep a slice index for this multi-stream projection, with this retention. See
    /// <see cref="UseSliceIndex()" />.
    /// </summary>
    public SliceIndexOptions UseSliceIndex(SliceIndexRetention retention)
    {
        ArgumentNullException.ThrowIfNull(retention);

        var options = UseSliceIndex();
        options.Retention = retention;
        return options;
    }

    /// <summary>
    /// marten#6003: keep a slice index for this multi-stream projection, with these settings. See
    /// <see cref="UseSliceIndex()" />.
    /// </summary>
    public SliceIndexOptions UseSliceIndex(Action<SliceIndexOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = UseSliceIndex();
        configure(options);
        return options;
    }

    /// <summary>
    /// marten#6420: whether this version waits for a release before it starts. See <see cref="StartWhenReleased" />.
    /// </summary>
    public bool WaitsForRelease { get; private set; }

    /// <summary>
    /// marten#6420: register and deploy this version of the projection or subscription, but don't start it until it is
    /// released with <see cref="ProjectionRollouts.ReleaseAsync" /> or <c>projections release</c> on the command line.
    /// Until then it costs nothing: no agents, no event loading, no writes. A release belongs to the projection's name
    /// and version, is stored in the database and holds for every tenant, including tenants added later. A held
    /// version that is replaced by a newer one is simply gone.
    /// </summary>
    /// <remarks>
    /// Only for an asynchronous projection or a subscription. On a composite projection set it on the composite: its
    /// members run inside it. A version that already has progress when this is added is not held.
    /// </remarks>
    public AsyncOptions StartWhenReleased()
    {
        WaitsForRelease = true;
        return this;
    }

    /// <summary>
    ///     Add explicit teardown rule to delete all documents of type T
    ///     when this projection shard is rebuilt
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public void DeleteViewTypeOnTeardown<T>()
    {
        DeleteViewTypeOnTeardown(typeof(T));
    }

    /// <summary>
    ///     Add explicit teardown rule to delete all documents of type T
    ///     when this projection shard is rebuilt
    /// </summary>
    /// <param name="type"></param>
    public void DeleteViewTypeOnTeardown(Type type)
    {
        _cleanups.Add(new DeleteDocuments(type));
        StorageTypes.Add(type);
    }

    /// <summary>
    ///     Add an explicit teardown rule to wipe data in the named table
    ///     when this projection shard is rebuilt
    /// </summary>
    /// <param name="name"></param>
    public void DeleteDataInTableOnTeardown(string tableIdentifier)
    {
        _cleanups.Add(new DeleteTableData(tableIdentifier));
    }

    /// <summary>
    /// jasperfx#1046: a wrapper is not its inner projection's type, so <see cref="ProjectionTeardownPlan" />
    /// cannot see <see cref="IPublishesTables" /> through one, and a wrapped flat table would be left out of
    /// the rebuild. Options are what every wrapper does adopt, so a wrapper records the tables here.
    /// </summary>
    internal void DeleteTablesPublishedBy(object projection)
    {
        if (projection is not IPublishesTables publisher) return;

        foreach (var table in publisher.PublishedTableNames())
        {
            var cleanUp = new DeleteTableData(table);
            if (!_cleanups.Contains(cleanUp)) _cleanups.Add(cleanUp);
        }
    }

    /// <summary>
    /// wolverine#6713: a bare projection -- an <c>IProjection</c> that writes its documents in its own code and is not a
    /// <see cref="ProjectionBase" /> -- says what it writes by implementing <see cref="IPublishesTypes" />. A wrapper
    /// records each of those types here as it would one named with <see cref="DeleteViewTypeOnTeardown(Type)" />: a
    /// teardown target of a rebuild, and one of the wrapper's published types, which the projection's
    /// <c>SubscriptionDescriptor.PublishedTypes</c>, and so its Event Model View slices, are read from. A
    /// <see cref="ProjectionBase" /> is left alone, because a wrapper adopts its published types and options already.
    /// </summary>
    internal void DeleteTypesPublishedBy(object projection)
    {
        if (projection is ProjectionBase || projection is not IPublishesTypes publisher) return;

        foreach (var type in publisher.PublishedTypes() ?? [])
        {
            if (type is null || StorageTypes.Contains(type)) continue;
            DeleteViewTypeOnTeardown(type);
        }
    }

    internal async Task<Position> DetermineStartingPositionAsync(long highWaterMark, ShardName name, ShardExecutionMode mode,
        IEventDatabase database,
        CancellationToken token)
    {
        var strategy = matchStrategy(database);

        // jasperfx#809: a stored floor wins over whatever the code configured for this database
        if (await storedFloorAsync(strategy, name, database, token).ConfigureAwait(false) is { } floor)
        {
            // jasperfx#1222: a floor below the backfill's mark would replay events the backfill also covers
            if (strategy is FromPriorVersionMark priorVersionMark && mode == ShardExecutionMode.Continuous)
            {
                floor = Math.Max(floor, await priorVersionMark.CaptureAsync(name, database, token).ConfigureAwait(false));
            }

            return await FromSequence.StartAtAsync(floor, name, database, token).ConfigureAwait(false);
        }

        return await strategy.DetermineStartingPositionAsync(highWaterMark, name, mode, database, token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// jasperfx#809: the sequence a rebuild replays from, after teardown. A stored floor first, then the
    /// configured strategy's own floor (<see cref="SubscribeFromSequence" />, <see cref="SubscribeFromTime" />),
    /// else 0. Before this, every rebuild replayed from 0 and ignored a configured floor.
    /// </summary>
    internal async Task<long> DetermineRebuildFloorAsync(ShardName name, IEventDatabase database,
        CancellationToken token)
    {
        var strategy = matchStrategy(database);

        if (await storedFloorAsync(strategy, name, database, token).ConfigureAwait(false) is { } floor)
        {
            return floor;
        }

        return await strategy.RebuildFloorAsync(name, database, token).ConfigureAwait(false);
    }

    private static async Task<long?> storedFloorAsync(IPositionStrategy strategy, ShardName name,
        IEventDatabase database, CancellationToken token)
    {
        // FromPresent ignores persisted state by design: it always jumps to the live high water
        if (strategy is FromPresent) return null;

        // FromFirstRun cannot work without the seam, so let its NotSupportedException surface as a failed start
        if (strategy is FromFirstRun)
        {
            return await database.FetchProjectionFloorAsync(name.Name, name.TenantId, token).ConfigureAwait(false);
        }

        try
        {
            return await database.FetchProjectionFloorAsync(name.Name, name.TenantId, token).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            // A store that predates the seam has no stored floors: the configured strategy decides alone
            return null;
        }
    }

    // jasperfx#480: the side-effect version gate replays to the PERSISTED prior-version mark, but a
    // FromPresent subscription ignores persisted rows entirely and jumps to the live high-water —
    // the two are incompatible, so the daemon skips the gate (with a warning) for these databases.
    internal bool UsesFromPresent(IEventDatabase database) => matchStrategy(database) is FromPresent;

    private IPositionStrategy matchStrategy(IEventDatabase database)
    {
        return _strategies.Where(x => x.DatabaseIdentifier.IsNotEmpty()).FirstOrDefault(x => x.DatabaseIdentifier!.EqualsIgnoreCase(database.Identifier))
                       ?? _strategies.FirstOrDefault(x => x.DatabaseIdentifier.IsEmpty()) ?? CatchUp.Instance;
    }

    private readonly List<IPositionStrategy> _strategies = new();

    /// <summary>
    /// The settings that belong to the shard rather than to the projection, where they differ from the default.
    /// A composite runs its members in its own shard, so on a member's options these are never read.
    /// </summary>
    internal IReadOnlyList<string> ChangedShardSettings()
    {
        var settings = new List<string>();
        var defaults = new AsyncOptions();

        if (BatchSize != defaults.BatchSize) settings.Add(nameof(BatchSize));
        if (_maximumHopperSize.HasValue) settings.Add(nameof(MaximumHopperSize));
        if (EnableDocumentTrackingByIdentity != defaults.EnableDocumentTrackingByIdentity)
            settings.Add(nameof(EnableDocumentTrackingByIdentity));
        if (GateSideEffectsBehindPriorVersion != defaults.GateSideEffectsBehindPriorVersion)
            settings.Add(nameof(GateSideEffectsBehindPriorVersion));
        if (WaitsForRelease) settings.Add(nameof(StartWhenReleased));
        if (RebuildStrategy.HasValue) settings.Add(nameof(RebuildStrategy));
        if (RebuildByIdentityPageSize != defaults.RebuildByIdentityPageSize)
            settings.Add(nameof(RebuildByIdentityPageSize));
        if (_strategies.Count > 0) settings.Add("its starting position (SubscribeFrom*/SubscribeAsInlineToAsync)");

        return settings;
    }

    /// <summary>
    /// Direct that this subscription or projection should only start from events that are appended
    /// after the subscription is started
    /// </summary>
    /// <param name="databaseIdentifier">Optionally applies this rule to *only* the named database in the case of
    /// using a multi-tenancy per multiple databases strategy</param>
    /// <returns></returns>
    public AsyncOptions SubscribeFromPresent(string? databaseIdentifier = null)
    {
        _strategies.Add(new FromPresent(databaseIdentifier));
        return this;
    }

    /// <summary>
    /// Direct that this subscription or projection should only start from events that have a timestamp
    /// greater than the supplied eventTimestampFloor
    /// </summary>
    /// <param name="eventTimestampFloor">The floor time of the events where this subscription should be started</param>
    /// <param name="databaseIdentifier">Optionally applies this rule to *only* the named database in the case of
    /// using a multi-tenancy per multiple databases strategy</param>
    /// <returns></returns>
    public AsyncOptions SubscribeFromTime(DateTimeOffset eventTimestampFloor, string? databaseIdentifier = null)
    {
        _strategies.Add(new FromTime(databaseIdentifier, eventTimestampFloor));
        return this;
    }

    /// <summary>
    /// Direct that this subscription or projection should only start from events that have a sequence
    /// greater than the supplied sequenceFloor
    /// </summary>
    /// <param name="sequenceFloor"></param>
    /// <param name="databaseIdentifier">Optionally applies this rule to *only* the named database in the case of
    /// using a multi-tenancy per multiple databases strategy</param>
    /// <returns></returns>
    public AsyncOptions SubscribeFromSequence(long sequenceFloor, string? databaseIdentifier = null)
    {
        _strategies.Add(new FromSequence(databaseIdentifier, sequenceFloor));
        return this;
    }

    /// <summary>
    /// jasperfx#809: on the projection's first continuous start in a database, pin its start floor at that
    /// database's current high water and persist it there, so the projection never walks history it has no use
    /// for. Every later start begins at <c>max(progress, floor)</c>, and a rebuild replays from the floor
    /// instead of 0, because the floor outlives rebuild teardown.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Pinning intentionally drops history.</b> It is lossless only when no events the projection handles
    /// exist below the floor, which is true for a projection over event types that are new. For a projection
    /// over existing types it is a business decision.
    /// </para>
    /// <para>
    /// Concurrent first starts on several nodes agree: the floor is inserted only if absent, and every node
    /// uses the stored winner. The floor is keyed by projection name without its version, so a version bump
    /// inherits it, plus the tenant under per-tenant partitioning. An operator can set or clear it through
    /// <see cref="IEventDatabase.SetProjectionFloorAsync" />.
    /// </para>
    /// <para>
    /// Requires a store that implements the floor seam on <see cref="IEventDatabase" />. On one that does not,
    /// the shard fails to start with a <see cref="NotSupportedException" /> rather than silently walking from 0.
    /// </para>
    /// </remarks>
    /// <param name="databaseIdentifier">Optionally applies this rule to *only* the named database in the case of
    /// using a multi-tenancy per multiple databases strategy</param>
    public AsyncOptions SubscribeFromFirstRun(string? databaseIdentifier = null)
    {
        _strategies.Add(new FromFirstRun(databaseIdentifier));
        return this;
    }

    /// <summary>
    /// jasperfx#1222: start this version of the projection where its prior version left off, at the mark stored
    /// for the backfill named <paramref name="backfillName" />. The backfill job stops at the same stored mark, so
    /// the live version and the backfill split history at exactly one sequence: the backfill covers every event up
    /// to and including the mark, and the live version every event after it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The mark is captured once per database and tenant by
    /// <see cref="EventRangeMarks.CaptureBackfillCeilingAsync" /> and stored as an event-range mark under
    /// <see cref="EventRangeMarks.BackfillKey" />: the highest prior version's persisted progression, or this
    /// version's own progression when no prior version has one. Whichever of the live start and the backfill job
    /// gets there first stores it. Every later start begins at <c>max(progress, mark)</c>.
    /// </para>
    /// <para>
    /// A rebuild still replays from 0 (or a stored or configured floor). Requires a store that implements the
    /// event-range marks on <see cref="IEventDatabase" />; on one that does not, the shard fails to start with a
    /// <see cref="NotSupportedException" /> rather than replaying history the backfill also covers.
    /// </para>
    /// </remarks>
    /// <param name="backfillName">The name of the backfill declared on this projection.</param>
    /// <param name="databaseIdentifier">Optionally applies this rule to *only* the named database in the case of
    /// using a multi-tenancy per multiple databases strategy</param>
    public AsyncOptions SubscribeFromPriorVersionMark(string backfillName, string? databaseIdentifier = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(backfillName);
        _strategies.Add(new FromPriorVersionMark(databaseIdentifier, backfillName));
        return this;
    }

    /// <summary>
    /// True when <see cref="SubscribeFromPriorVersionMark" /> was called for any database. A store that can't run
    /// the named backfill can use this to refuse a projection that would otherwise start from the mark and build its
    /// documents without their history (jasperfx#1293).
    /// </summary>
    public bool StartsFromPriorVersionMark => _strategies.OfType<FromPriorVersionMark>().Any();

    /// <summary>
    /// The backfill name passed to <see cref="SubscribeFromPriorVersionMark" /> that decides where this projection
    /// starts, or null when it starts some other way. With a <paramref name="databaseIdentifier" />, this resolves
    /// the starting position the way the daemon does: a rule for that database wins over a rule for every database.
    /// Without one, only a rule for every database counts.
    /// </summary>
    /// <param name="databaseIdentifier">The database's identifier, or null for the rule that applies to every database</param>
    public string? PriorVersionMarkBackfillName(string? databaseIdentifier = null)
    {
        var strategy = databaseIdentifier.IsEmpty()
            ? _strategies.FirstOrDefault(x => x.DatabaseIdentifier.IsEmpty())
            : _strategies.Where(x => x.DatabaseIdentifier.IsNotEmpty())
                  .FirstOrDefault(x => x.DatabaseIdentifier!.EqualsIgnoreCase(databaseIdentifier!))
              ?? _strategies.FirstOrDefault(x => x.DatabaseIdentifier.IsEmpty());

        return (strategy as FromPriorVersionMark)?.BackfillName;
    }

    /// <summary>
    /// Use this option to prevent having to rebuild a projection when you are
    /// simply changing the projection lifecycle from "Inline" to "Async" but are
    /// making no other changes that would force a rebuild
    ///
    /// Direct that this projection had previously been running with an "Inline"
    /// lifecycle now run as "Async". This will cause the system to first check if there
    /// is any previous async progress, and if not, start the projection from the highest
    /// event sequence for the system.
    /// </summary>
    /// <returns></returns>
    public AsyncOptions SubscribeAsInlineToAsync()
    {
        _strategies.Add(new InlineToAsync());
        return this;
    }
}

/// <param name="Floor">Where the shard starts.</param>
/// <param name="ShouldUpdateProgressFirst">Seed the progression row at <paramref name="Floor" /> before starting.</param>
/// <param name="PinnedFloor">jasperfx#809: set when this start pinned a new persisted floor, so the daemon logs it.</param>
internal record Position(long Floor, bool ShouldUpdateProgressFirst, long? PinnedFloor = null);

internal interface IPositionStrategy
{
    string? DatabaseIdentifier { get;}

    Task<Position> DetermineStartingPositionAsync(long highWaterMark, ShardName name, ShardExecutionMode mode,
        IEventDatabase database,
        CancellationToken token);

    /// <summary>jasperfx#809: the floor a rebuild replays from when no floor is stored.</summary>
    Task<long> RebuildFloorAsync(ShardName name, IEventDatabase database, CancellationToken token)
        => Task.FromResult(0L);
}

internal class InlineToAsync(): IPositionStrategy
{
    public string? DatabaseIdentifier => null;

    public async Task<Position> DetermineStartingPositionAsync(long highWaterMark, ShardName name, ShardExecutionMode mode,
        IEventDatabase database, CancellationToken token)
    {
        var current = await database.ProjectionProgressFor(name, token).ConfigureAwait(false);
        if (current > 0)
        {
            return new Position(current, false);
        }

        var highest = await database.FetchHighestEventSequenceNumber(token).ConfigureAwait(false);
        return new Position(highest, true);
    }
}

internal class FromSequence(string? databaseName, long sequence): IPositionStrategy
{
    public string? DatabaseIdentifier { get; } = databaseName;
    public long Sequence { get; } = sequence;

    public async Task<Position> DetermineStartingPositionAsync(long highWaterMark, ShardName name,
        ShardExecutionMode mode,
        IEventDatabase database, CancellationToken token)
    {
        if (mode == ShardExecutionMode.Rebuild)
        {
            return new Position(Sequence, true);
        }

        return await StartAtAsync(Sequence, name, database, token).ConfigureAwait(false);
    }

    public Task<long> RebuildFloorAsync(ShardName name, IEventDatabase database, CancellationToken token)
        => Task.FromResult(Sequence);

    /// <summary>
    /// A continuous start against a floor: <c>max(progress, floor)</c>, seeding the progression row when the
    /// floor is ahead of it.
    /// </summary>
    internal static async Task<Position> StartAtAsync(long floor, ShardName name, IEventDatabase database,
        CancellationToken token)
    {
        var current = await database.ProjectionProgressFor(name, token).ConfigureAwait(false);

        return current >= floor
            ? new Position(current, false)
            : new Position(floor, true);
    }
}

/// <summary>
/// jasperfx#809: <see cref="AsyncOptions.SubscribeFromFirstRun" />. Only reached when no floor is stored yet
/// (<see cref="AsyncOptions.DetermineStartingPositionAsync" /> answers from a stored one first), so this is the
/// first run: pin the high water, insert-if-absent, and start from whichever floor won.
/// </summary>
internal class FromFirstRun(string? databaseName): IPositionStrategy
{
    public string? DatabaseIdentifier { get; } = databaseName;

    public async Task<Position> DetermineStartingPositionAsync(long highWaterMark, ShardName name,
        ShardExecutionMode mode, IEventDatabase database, CancellationToken token)
    {
        var floor = await database.TrySetProjectionFloorAsync(name.Name, name.TenantId, highWaterMark, token)
            .ConfigureAwait(false);

        var position = await FromSequence.StartAtAsync(floor, name, database, token).ConfigureAwait(false);
        return position with { PinnedFloor = floor };
    }
}

/// <summary>
/// jasperfx#1222: <see cref="AsyncOptions.SubscribeFromPriorVersionMark" />. Starts at the backfill's stored ceiling,
/// capturing it first when neither the backfill job nor an earlier start has.
/// </summary>
internal class FromPriorVersionMark(string? databaseName, string backfillName): IPositionStrategy
{
    public string? DatabaseIdentifier { get; } = databaseName;
    public string BackfillName { get; } = backfillName;

    public async Task<Position> DetermineStartingPositionAsync(long highWaterMark, ShardName name,
        ShardExecutionMode mode, IEventDatabase database, CancellationToken token)
    {
        // A rebuild replays the whole history, which the projection's own Apply now covers
        if (mode == ShardExecutionMode.Rebuild) return new Position(0, true);

        var mark = await CaptureAsync(name, database, token).ConfigureAwait(false);
        return await FromSequence.StartAtAsync(mark, name, database, token).ConfigureAwait(false);
    }

    internal Task<long> CaptureAsync(ShardName name, IEventDatabase database, CancellationToken token)
        => EventRangeMarks.CaptureBackfillCeilingAsync(database, name, BackfillName, token);
}

internal class FromTime(string? databaseName, DateTimeOffset time): IPositionStrategy
{
    public string? DatabaseIdentifier { get; } = databaseName;
    public DateTimeOffset EventFloorTime { get; } = time;

    public async Task<Position> DetermineStartingPositionAsync(long highWaterMark, ShardName name,
        ShardExecutionMode mode,
        IEventDatabase database, CancellationToken token)
    {
        var floor = await database.FindEventStoreFloorAtTimeAsync(EventFloorTime, token).ConfigureAwait(false) ?? 0;

        if (mode == ShardExecutionMode.Rebuild)
        {
            return new Position(floor, true);
        }

        var current = await database.ProjectionProgressFor(name, token).ConfigureAwait(false);

        return current >= floor ? new Position(current, false) : new Position(floor, true);
    }

    public async Task<long> RebuildFloorAsync(ShardName name, IEventDatabase database, CancellationToken token)
        => await database.FindEventStoreFloorAtTimeAsync(EventFloorTime, token).ConfigureAwait(false) ?? 0;
}

internal class FromPresent(string? databaseName): IPositionStrategy
{
    public string? DatabaseIdentifier { get; } = databaseName;

    public Task<Position> DetermineStartingPositionAsync(long highWaterMark, ShardName name, ShardExecutionMode mode,
        IEventDatabase database, CancellationToken token)
    {
        return Task.FromResult(new Position(highWaterMark, true));
    }
}

internal class CatchUp: IPositionStrategy
{
    internal static CatchUp Instance = new();

    private CatchUp(){}

    public string? DatabaseIdentifier { get; set; } = null;

    public async Task<Position> DetermineStartingPositionAsync(long highWaterMark, ShardName name,
        ShardExecutionMode mode,
        IEventDatabase database,
        CancellationToken token)
    {
        return mode == ShardExecutionMode.Continuous
            ? new Position(await database.ProjectionProgressFor(name, token).ConfigureAwait(false), false)

            // No point in doing the extra database hop
            : new Position(0, true);
    }
}

