using JasperFx.Events;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Tags;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace InMemoryEventStoreTests;

/// <summary>
/// The in-memory prototyping store's implementation of the cross-store event sourcing compliance seam
/// (jasperfx#964), closed over its <see cref="IInMemoryDocumentSession"/> / <see cref="IInMemoryQuerySession"/>
/// pair.
/// </summary>
/// <remarks>
/// The members behind what the store deliberately leaves out -- the async daemon, the explorer, batched
/// queries, flat tables, event masking -- throw rather than answer, and the matching <c>Supports*</c>
/// flags are off, so a suite that reaches one fails loudly instead of passing on a stub. xUnit builds a
/// fixture per test, so every test gets its own store.
/// </remarks>
public class InMemoryComplianceFixture : EventStoreComplianceFixture<IInMemoryDocumentSession, IInMemoryQuerySession>
{
    private InMemoryDocumentStore? _store;

    private InMemoryDocumentStore Store => _store
        ?? throw new InvalidOperationException("The compliance store has not been configured yet.");

    protected override Task BuildStoreAsync(ComplianceStoreConfig config)
    {
        if (config.ConjoinedEventTenancy)
        {
            throw new NotSupportedException("Events are single-tenanted on the in-memory prototyping store.");
        }

        var store = new InMemoryDocumentStore();

        // jasperfx#1478: the shared fast daemon timings, the half-second shard heartbeat above all
        UseComplianceDaemonTimings(store.Projections);

        if (config.StreamIdentity.HasValue)
        {
            store.Events.StreamIdentity = config.StreamIdentity.Value;
        }

        if (config.EnableCorrelationTracking)
        {
            store.Events.CorrelationIdEnabled = true;
            store.Events.CausationIdEnabled = true;
        }

        // jasperfx#1222: a backfill declaration is refused unless a job host manages the store
        store.Events.HasJobHost = config.HasJobHost;

        store.SupportsProjectionSwitchovers = config.ProjectionSwitchovers;

        // marten#6412: the TagValue conflict scope axis
        store.DcbConflictsIgnoreEventTypes = config.DcbConflictScope == ComplianceDcbConflictScope.TagValue;

        store.Events.UserNameEnabled = config.EnableUserNameTracking;
        store.Events.HeadersEnabled = config.EnableHeaders;

        // Not optional: a listener that was never registered never fires, which a fact asserting that
        // nothing was reported would pass vacuously.
        store.Listeners.AddRange(config.CommitListeners);

        config.ApplyTo(new InMemoryComplianceRegistrar(store));

        _store = store;
        return Task.CompletedTask;
    }

    public override IInMemoryDocumentSession OpenSession() => Store.LightweightSession();

    public override Task SaveChangesAsync(IInMemoryDocumentSession session, CancellationToken token)
        => session.SaveChangesAsync(token);

    public override Task<T?> LoadDocumentAsync<T>(IInMemoryQuerySession session, object id, CancellationToken token)
        where T : class
        => session.LoadAsync<T>(id, token);

    public override void StoreDocument<T>(IInMemoryDocumentSession session, T document) => session.Store(document);

    public override IEventStoreOperations EventsFor(IInMemoryDocumentSession session) => session.Events;

    public override string? CorrelationIdFor(IInMemoryDocumentSession session) => concrete(session).CorrelationId;

    public override string? CausationIdFor(IInMemoryDocumentSession session) => concrete(session).CausationId;

    public override void SetCorrelationId(IInMemoryDocumentSession session, string? correlationId)
        => concrete(session).CorrelationId = correlationId;

    public override void SetUserName(IInMemoryDocumentSession session, string? userName)
        => concrete(session).CurrentUserName = userName;

    private static InMemoryDocumentSession concrete(IInMemoryDocumentSession session) => (InMemoryDocumentSession)session;

    // jasperfx#1524: the reference store's ProjectLatestForCommit, so the shared facts run here
    public override bool SupportsProjectLatestForCommit => true;

    public override ValueTask<T?> ProjectLatestForCommitAsync<T>(IInMemoryDocumentSession session, object streamId,
        CancellationToken token) where T : class
        => streamId is Guid id
            ? concrete(session).Events.ProjectLatestForCommit<T>(id, token)
            : concrete(session).Events.ProjectLatestForCommit<T>((string)streamId, token);

    public override void EjectAllPendingChanges(IInMemoryDocumentSession session)
        => concrete(session).EjectAllPendingChanges();

    public override IEventRegistry Registry => Store.Events;

    public override IEnumerable<Type> AllAggregateTypes() => Store.Projections.AllAggregateTypes();

    public override Task CleanEventDataAsync()
    {
        // Called before every test, so it cannot throw the way the unsupported members below do
        _store?.Clear();
        return Task.CompletedTask;
    }

    // Inline projections are written in the commit; async ones are waited for on the store's one database
    public override async Task WaitForNonStaleProjectionDataAsync(TimeSpan timeout)
        => await (await Store.AllDatabases()).Single().WaitForNonStaleProjectionDataAsync(timeout);

    public override bool SupportsConjoinedEventTenancy => false;

    public override bool SupportsAsyncDaemon => false;

    public override bool SupportsProjectionFloors => true;

    public override bool SupportsSliceIndexOnCompositeMembers => true;

    public override bool SupportsPendingEventAges => true;

    public override bool SupportsEventRangeCounts => true;

    // jasperfx#1359: the reference store for the shared projection-lag health check. It has no Add*AsyncDaemonHealthCheck
    // of its own, so its registration is the one a store's would build.
    public override bool SupportsProjectionLagHealthCheck => true;

    public override HealthCheckRegistration ProjectionLagHealthCheckRegistration(
        ProjectionLagHealthCheckSettings settings)
        => ProjectionLagHealthCheck.CreateRegistration<InMemoryDocumentStore>(ProjectionLagHealthCheck.DefaultName,
            settings, store => store.Projections.All, (store, _) => store.AllDatabases(), ["InMemory", "AsyncDaemon"]);

    // jasperfx#1532: the reference store for the shared parked-identities and high-water checks. Its progression
    // carries no shard failure, so the parked check reads the running daemon's agents for a shard paused at the cap.
    public override bool SupportsParkedIdentityHealthCheck => true;

    public override HealthCheckRegistration ParkedIdentityHealthCheckRegistration()
        => ParkedIdentityHealthCheck.CreateRegistration<InMemoryDocumentStore>(ParkedIdentityHealthCheck.DefaultName,
            (store, _) => store.AllDatabases(),
            (services, _, _) => new ValueTask<IReadOnlyList<IProjectionDaemon>>(
                services.GetService(typeof(IProjectionDaemon)) is IProjectionDaemon daemon
                    ? [daemon]
                    : Array.Empty<IProjectionDaemon>()),
            ["InMemory", "AsyncDaemon", "Parked"]);

    public override bool SupportsHighWaterMarkHealthCheck => true;

    public override HealthCheckRegistration HighWaterMarkHealthCheckRegistration(HighWaterMarkHealthSettings settings)
        => HighWaterMarkHealthCheck.CreateRegistration<InMemoryDocumentStore>(HighWaterMarkHealthCheck.DefaultName,
            settings,
            store => HighWaterMarkHealth.ScopeFor(store.Projections.HasAnyAsyncProjections(), DaemonMode.Solo, false),
            (_, store, _) => store.AllDatabases(),
            observe: null,
            coordinator: null,
            ["InMemory", "AsyncDaemon", "HighWater"]);

    // jasperfx#1317: the reference implementation of the tag value listing
    public override bool SupportsTagValueListing => true;

    // jasperfx#1472: the registrar forwards RegisterTagType<TTag, TInner> to the store's EventRegistry
    public override bool SupportsExplicitTagTypeRegistration => true;

    // jasperfx#1526: the store's registry is the shared EventRegistry's check, unchanged
    public override bool SupportsTagValueTypeValidation => true;

    public override EventRegistry CreateUnconfiguredEventRegistry() => new InMemoryEventRegistry();

    // jasperfx#1472: no CompactStreamAsync, which is why StreamCompactingCompliance is not enrolled here either
    public override bool SupportsStreamCompacting => false;

    // jasperfx#1342 / #1343: the reference store for tag rules, [DcbTag] and the DCB queries. It has no batched queries.
    public override bool SupportsTagRules => true;

    public override bool SupportsSharedTagSources => true;

    public override bool SupportsDcbConflictDetails => true;

    // marten#6412: InMemoryTagValueScopeComplianceFixture runs the DCB suites over it
    public override bool SupportsTagValueConflictScope => true;

    // jasperfx#1349 / #1350: the reference store for tag type discovery and for the tag queries through a query session
    public override bool SupportsTagTypeDiscovery => true;

    // jasperfx#1451 / #1453: [DcbTag] member types are discovered, and DateOnly tag values are stored
    public override bool SupportsDcbTagMemberDiscovery => true;

    public override bool SupportsDateOnlyTags => true;

    public override bool SupportsTagQueriesThroughQuerySession => true;

    public override bool SupportsBatchedQueries => false;

    public override bool SupportsAggregateStreamStats => true;

    // jasperfx#1215 / #1222: the reference implementation of the marks, the rewrite and the backfill
    public override bool SupportsEventRangeMarks => true;

    // marten#6420: the reference store for projection versions that wait for a release
    public override bool SupportsProjectionRollouts => true;

    public override bool SupportsEventRewrites => true;

    public override bool SupportsBackfills => true;

    public override bool SupportsStreamArchiving => false;

    public override bool SupportsExplorerSurface => false;

    public override bool SupportsFlatTableProjections => false;

    // jasperfx#1201: the store runs JasperFx's daemon for async projections, and implements the re-fold seams
    public override bool SupportsIdentityRebuild => true;

    // jasperfx#1321: the reference source for rebuilding by identity
    public override bool SupportsRebuildByIdentity => true;

    // jasperfx#1570: and for tag values
    public override bool SupportsRebuildByIdentityFromTags => true;

    public override bool SupportsRebuildByIdentityFromSliceIndex => true;

    public override bool SupportsRebuildByIdentityOfComposites => true;

    // marten#6005: and for a projection in several shards
    public override bool SupportsShardCount => true;

    // jasperfx#1572: and for a projection's copy, with the messages it publishes and with composites
    public override bool SupportsProjectionSwitchovers => true;

    public override bool SupportsMessageOutbox => true;

    public override bool SupportsAddingProjectionsToComposites => true;

    // This store keeps a plan's queue as the tickets still pending, and takes a finished one out
    public override Task<long> CountRebuildQueueRowsAsync(ShardName shard, CancellationToken token)
        => Task.FromResult(Store.RebuildPlansFor(shard).Sum(x => (long)x.Pending.Count));

    public override bool SupportsArchivingStreams => false;

    // marten#6003: the reference implementation of the parked-identity storage
    public override bool SupportsParkedIdentities => true;

    public override bool SupportsUnreadableEvents => true;

    public override Task MakeEventUnreadableAsync(long sequence)
    {
        Store.MarkEventUnreadable(sequence);
        return Task.CompletedTask;
    }

    public override bool SupportsSoftDeletedProjectionDocuments => true;

    // jasperfx#1419 / #1420: the reference store for stream-identity tags and single-tag projections
    public override bool SupportsStreamIdentityTags => true;

    // jasperfx#1454: the identity of a boundary fetch comes from BoundaryAggregates.IsBoundaryAggregate
    public override bool SupportsInferredBoundaryAggregates => true;

    public override bool SupportsSingleTagProjections => true;

    // Documents are keyed by whatever identity the projection hands the store, so none needs an identity member
    public override bool SupportsIdentityLessTagDocuments => true;

    public override bool SupportsSingleTagRebuild => true;

    // jasperfx#1527: an async projection is folded up to its shard's committed position, inside one commit. No
    // composites, so SupportsSingleTagProjectionsInComposites stays false.
    public override bool SupportsSingleTagRebuildOfAsyncProjections => true;

    // jasperfx#1529: BuildEvent ends in EventRegistry's, which appends a union as its active case, and AddEventType
    // registers a union's cases. The facts exist only on net11.0.
    public override bool SupportsUnionTypes => true;

    // jasperfx#985: the store is an IEventStore
    public override IEventStore EventStore => Store;

    public override async Task<IProjectionDaemon> StartDaemonAsync()
    {
        var daemon = await Store.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        return daemon;
    }

    // ---- out of scope for a prototyping store ----

    public override IComplianceBatch CreateBatch(IInMemoryQuerySession session) => throw notSupported("Batched queries");


    public override Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryTableAsync(string tableName,
        CancellationToken token)
        => throw notSupported("Flat table projections");

    public override Task ApplyEventDataMaskingAsync(Action<JasperFx.Events.Protected.IEventDataMasking> configure,
        CancellationToken token)
        => throw notSupported("Event data masking");

    private static NotSupportedException notSupported(string what)
        => new($"{what} is not supported by the in-memory prototyping store.");

    private sealed class InMemoryComplianceRegistrar(InMemoryDocumentStore store) : IComplianceStoreRegistrar
    {
        public void AddEventType(Type eventType) => store.Events.AddEventType(eventType);

        // marten#6003 / jasperfx#1343: events keep their tags in memory, which is what IdentityFromTag and the tag
        // queries read
        public ITagTypeRegistration RegisterTagType<TTag>(string tableSuffix) where TTag : notnull
            => store.Events.RegisterTagType<TTag>(tableSuffix);

        // jasperfx#1472: the explicit, AOT safe overload on the shared EventRegistry
        public ITagTypeRegistration RegisterTagType<TTag, TInner>(Func<TTag, TInner> unwrapper, string tableSuffix)
            where TTag : notnull where TInner : notnull
            => store.Events.RegisterTagType(unwrapper, tableSuffix);

        // jasperfx#1343: the shared rules on EventRegistry
        public void TagWith<TEvent>(Func<TEvent, object?> rule) where TEvent : notnull
            => store.Events.TagWith(rule);

        // jasperfx#1356: the typed rule, which records its tag type
        public void TagWith<TEvent, TTag>(Func<TEvent, TTag?> rule) where TEvent : notnull where TTag : class
            => store.Events.TagWith<TEvent, TTag>(rule);

        public void TagEventsBy(Func<object, IEnumerable<object>?> tagger) => store.Events.TagEventsBy(tagger);

        // jasperfx#1349: already the store's default, set anyway so the facts do not lean on it
        public void AutoDiscoverTagTypes() => store.Events.AutoDiscoverTagTypes = true;

        public void Snapshot<TDoc>(SnapshotLifecycle lifecycle) where TDoc : notnull
            => store.Projections.Snapshot<TDoc>(lifecycle);

        // jasperfx#1571. The store has no composite class of its own, so the shared one is all there is
        public void AddCompositeProjection(string name, Action<IComplianceCompositeBuilder> configure)
        {
            var composite = new InMemoryComposite(name);
            configure(new CompositeBuilder(composite));
            store.Projections.Add(composite, ProjectionLifecycle.Async);
        }

        private sealed class CompositeBuilder(InMemoryComposite composite) : IComplianceCompositeBuilder
        {
            // jasperfx#1572's switchover suite: lost in the merge of both sides at 62f8d1ec
            public void Snapshot<TDoc>(int stageNumber) where TDoc : notnull
                => composite.With((ProjectionBase)InMemoryAggregateIdentity.CreateLiveProjection<TDoc>(
                    InMemoryAggregateIdentity.ResolveIdType(typeof(TDoc), StreamIdentity.AsGuid)), stageNumber);

            public void Add(ProjectionBase projection, int stageNumber) => composite.With(projection, stageNumber);

            public AsyncOptions Options => composite.Options;

            public void KeepUnchangedMembers() => composite.KeepUnchangedMembers = true;
        }

        // jasperfx#1420: the store's own class, bare, so the document folds itself
        public void AddSingleTagProjection<TDoc, TTag, TId>(ProjectionLifecycle lifecycle)
            where TDoc : notnull where TTag : notnull where TId : notnull
            => store.Projections.Add(new SingleTagProjection<TDoc, TTag, TId>(), lifecycle);

        // Live aggregators are also built on first use, so registering one only builds it early. Closed by
        // reflection because the store's method needs a class, which the seam does not promise.
        public void LiveAggregation<TDoc>() where TDoc : notnull
            => typeof(InMemoryProjectionGraph).GetMethod(nameof(InMemoryProjectionGraph.LiveStreamAggregation))!
                .MakeGenericMethod(typeof(TDoc))
                .Invoke(store.Projections, null);

        // Strong-typed identities are recognised by shape, with nothing to register
        public void RegisterValueType<TValue>() where TValue : notnull
        {
        }

        public void AddMaskingRule<TEvent>(Action<TEvent> rule) where TEvent : notnull
            => throw notSupported("Event data masking");

        public void AddMaskingRule<TEvent>(Func<TEvent, TEvent> rule) where TEvent : notnull
            => throw notSupported("Event data masking");

        public void AddProjection(ProjectionBase projection, ProjectionLifecycle lifecycle)
            => store.Projections.Add(projection, lifecycle);

        public void UseMessageOutbox(RecordingMessageOutbox outbox) => store.MessageOutbox = outbox;

        public void Subscribe(ComplianceSubscription subscription) => throw notSupported("Subscriptions");

        public void AddRewriteTransform<TEvent>(string name, Func<TEvent, TEvent> transform) where TEvent : class
            => store.Events.AddRewriteTransform(name, transform);

        public void SoftDeleted<TDoc>() where TDoc : notnull => store.SoftDeletedTypes.Add(typeof(TDoc));
    }

    private sealed class CompositeBuilder(CompositeProjection<IInMemoryDocumentSession, IInMemoryQuerySession> composite)
        : IComplianceCompositeBuilder
    {
        public void Snapshot<TDoc>(int stageNumber) where TDoc : notnull
            => Add((ProjectionBase)InMemoryAggregateIdentity.CreateLiveProjection<TDoc>(
                InMemoryAggregateIdentity.ResolveIdType(typeof(TDoc), StreamIdentity.AsGuid)), stageNumber);

        public void Add(ProjectionBase projection, int stageNumber)
        {
            projection.Lifecycle = ProjectionLifecycle.Async;
            composite.StageFor(stageNumber)
                .Add((IProjectionSource<IInMemoryDocumentSession, IInMemoryQuerySession>)projection);
        }
    }
}
