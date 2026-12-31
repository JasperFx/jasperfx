using System;
using System.Collections.Generic;
using JasperFx.Events.Fetching;
using JasperFx.Events.Projections;

using JasperFx.Events.Tags;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// Store-neutral description of the event store configuration a compliance suite needs.
/// A suite fills one of these in; the fixture replays it against its store through
/// <see cref="IComplianceStoreRegistrar"/>.
/// </summary>
/// <remarks>
/// The public lists exist so a fixture can inspect what was asked for (for example, to decide
/// whether the schema needs event tag tables). The actual registration runs through the recorded
/// generic closures in <see cref="ApplyTo"/>, in declaration order.
/// </remarks>
public sealed class ComplianceStoreConfig
{
    private readonly List<Action<IComplianceStoreRegistrar>> _registrations = new();

    /// <summary>
    /// Optional schema/namespace override. When null the fixture picks its own.
    /// </summary>
    public string? SchemaName { get; set; }

    /// <summary>
    /// Optional explicit value for the per-database rebuild concurrency cap. Null leaves the store
    /// on its derived default; zero or negative disables the cap.
    /// </summary>
    /// <remarks>
    /// Not routed through <see cref="IComplianceStoreRegistrar"/> because the products hang the knob
    /// off different option objects (Marten <c>Projections</c>, Polecat <c>DaemonSettings</c>) and
    /// the fixture is already the place that knows which.
    /// </remarks>
    public int? MaxConcurrentRebuildsPerDatabase { get; set; }

    /// <summary>
    /// Optional connection pool ceiling, folded into the connection string by the fixture. Exists so
    /// the rebuild-cap suite can exercise the pool-size-derived default without caring whether the
    /// store speaks Npgsql or SqlClient.
    /// </summary>
    public int? MaxPoolSize { get; set; }

    /// <summary>
    /// Optional stream identity style. Null leaves the store on its own default, which is
    /// <see cref="Events.StreamIdentity.AsGuid"/> in both products.
    /// </summary>
    /// <remarks>
    /// A plain property rather than an <see cref="IComplianceStoreRegistrar"/> call for the same
    /// reason as <see cref="MaxConcurrentRebuildsPerDatabase"/>: the value is the shared
    /// <see cref="Events.StreamIdentity"/> enum, but the options object it hangs off is the product's
    /// own event graph, and the fixture is already the place that knows which.
    /// </remarks>
    public StreamIdentity? StreamIdentity { get; set; }

    /// <summary>
    /// The append mode to build the store with (jasperfx#1467). Null leaves the store on its own default: Rich in
    /// Marten, Quick in Polecat and Fisher.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Normally set by the fixture's <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.AppendModeAxis" />
    /// rather than by a suite, so that every suite enrolled over an axis fixture runs under the other mode. A plain
    /// property for the same reason as <see cref="StreamIdentity" />: the value is the shared
    /// <see cref="EventAppendMode" />, the options object it hangs off is the product's own event graph.
    /// </para>
    /// <para>
    /// A fixture that ignores it does not fail anything. It runs the suite twice under one mode, which is why the
    /// axis refuses to run unless the fixture declares the mode with
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsRichAppendMode" /> or
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsQuickAppendMode" />.
    /// </para>
    /// </remarks>
    public EventAppendMode? AppendMode { get; set; }

    /// <summary>
    /// Where the store keeps DCB tags (jasperfx#1467). Null leaves the store on its own default, which is
    /// <see cref="ComplianceTagStorage.TagTables" /> in every product today.
    /// </summary>
    /// <remarks>
    /// Normally set by <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.TagStorageAxis" />; see
    /// <see cref="AppendMode" />.
    /// </remarks>
    public ComplianceTagStorage? TagStorage { get; set; }

    /// <summary>
    /// What a DCB boundary's save is checked against (marten#6412). Null leaves the store on its own default, which is
    /// <see cref="ComplianceDcbConflictScope.TagValueAndEventType" /> in every store today.
    /// </summary>
    /// <remarks>
    /// Normally set by <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.DcbConflictScopeAxis" />; see
    /// <see cref="AppendMode" />. A plain property for the same reason: the store's setting (Marten's and Polecat's
    /// <c>Events.DcbConflictScope</c>) hangs off its own options. Suites read the scope in effect through
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.DcbConflictScopeInEffect" />.
    /// </remarks>
    public ComplianceDcbConflictScope? DcbConflictScope { get; set; }

    /// <summary>
    /// Keep archived streams and their events in partitions of their own (marten#6412): Marten's and Polecat's
    /// <c>Events.UseArchivedStreamPartitioning</c>. False leaves the store on its own default, which is unpartitioned
    /// in every store today.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Normally set by <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.ArchivedStreamPartitioningAxis" />,
    /// so the archiving, tag and progression suites run again over a partitioned store, and by the facts of
    /// <see cref="StreamArchivingCompliance{TFixture,TOperations,TQuerySession}" /> that only mean something on one. A
    /// fixture honours it only when it declares
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsArchivedStreamPartitioning" />.
    /// </para>
    /// <para>
    /// The partitioning is storage, not behaviour: nothing a suite asserts may differ because of it. That is the point
    /// of the axis. Archiving moves rows between partitions, and every bug the setting has had (tag rows left behind,
    /// stream statistics and range counts that missed the archived partition) was a read or a write that forgot one of
    /// them.
    /// </para>
    /// </remarks>
    public bool UseArchivedStreamPartitioning { get; set; }

    /// <summary>
    /// Partition the event storage by tenant, each tenant with its own event sequence (jasperfx#1468): Marten's and
    /// Polecat's <c>Events.UseTenantPartitionedEvents</c>, which the shared contract reports through
    /// <see cref="IEventStore.DistributesAgentsPerTenant" />.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Implies <see cref="ConjoinedEventTenancy" />: a partition per tenant needs a tenant on every event. A store
    /// that also needs a particular append mode for it (Marten refuses Rich) picks it in its own fixture when this is
    /// set and <see cref="AppendMode" /> is null.
    /// </para>
    /// <para>
    /// A tenant's partition has to exist before its first append, so a fixture building a partitioned store
    /// registers every tenant in <see cref="ComplianceTenants.All" /> once the store exists, through
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.RegisterTenantsAsync" />. The shared base
    /// does that itself in <c>ConfigureAsync</c>.
    /// </para>
    /// </remarks>
    public bool TenantPartitionedEvents { get; set; }

    /// <summary>
    /// Persist correlation and causation metadata onto appended events. Off by default in both
    /// products, and spelled differently in each — Marten's <c>Events.MetadataConfig</c>, Polecat's
    /// <c>Events.EnableCorrelationId</c>/<c>EnableCausationId</c>.
    /// </summary>
    /// <remarks>
    /// One flag rather than two because no suite needs correlation without causation, and the pair
    /// is what distributed tracing actually populates.
    /// </remarks>
    public bool EnableCorrelationTracking { get; set; }

    /// <summary>
    /// Persist the session's user name (last-modified-by) metadata onto appended events. Off by
    /// default in both products and spelled differently in each — Marten's
    /// <c>Events.MetadataConfig.UserNameEnabled</c>, Polecat's <c>Events.EnableUserName</c> — so the
    /// fixture resolves it, exactly like <see cref="EnableCorrelationTracking"/>. Added for the
    /// jasperfx#737 event query suite.
    /// </summary>
    public bool EnableUserNameTracking { get; set; }

    /// <summary>
    /// Persist per-event header dictionaries. Off by default in both products and spelled
    /// differently in each — Marten's <c>Events.MetadataConfig.HeadersEnabled</c>, Polecat's
    /// <c>Events.EnableHeaders</c> — so the fixture resolves it, exactly like
    /// <see cref="EnableCorrelationTracking"/>.
    /// </summary>
    /// <remarks>
    /// Setting the headers themselves needs nothing from the fixture: <see cref="IEvent.SetHeader"/>
    /// and <see cref="IEvent.GetHeader"/> are on the shared event interface, so a suite builds an
    /// envelope with <c>BuildEvent</c>, stamps it and appends it.
    /// </remarks>
    public bool EnableHeaders { get; set; }

    /// <summary>
    /// Keep the aggregate <c>FetchForWriting</c> loaded for the session and hand it back to the session's next read
    /// (jasperfx#1525). Off by default, and spelled differently in each store: Marten's
    /// <c>Events.UseIdentityMapForAggregates</c>, Polecat's <c>Projections.UseIdentityMapForAggregates</c>. A fixture
    /// honours it only when it declares
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsIdentityMapForAggregates" />; the
    /// usual way to set it is
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.UseIdentityMapForAggregatesAxis" />.
    /// </summary>
    public bool UseIdentityMapForAggregates { get; set; }

    /// <summary>
    /// Slice the event store by tenant within one database — "conjoined" tenancy, where every
    /// stream and event carries a tenant id and reads are scoped to one tenant.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The only seam this needs. Both products spell the setting identically —
    /// <c>Events.TenancyStyle = TenancyStyle.Conjoined</c>, over the <em>shared</em>
    /// <c>JasperFx.MultiTenancy.TenancyStyle</c> enum — but on their own event options rather than
    /// on any shared interface, so it has to come through the registrar.
    /// </para>
    /// <para>
    /// Opening a tenant-scoped session needs nothing: <c>IEventStore&lt;TOperations,
    /// TQuerySession&gt;.OpenSession(IEventDatabase, string tenantId)</c> is already on the shared
    /// generic interface and implemented by both stores.
    /// </para>
    /// </remarks>
    public bool ConjoinedEventTenancy { get; set; }

    /// <summary>
    /// Store every document conjoined, with a tenant id on each row — Marten's, Polecat's and Fisher's
    /// <c>Policies.AllDocumentsAreMultiTenanted()</c> (jasperfx#1534).
    /// </summary>
    /// <remarks>
    /// A plain property the fixture resolves, for the same reason as <see cref="ConjoinedEventTenancy" />: every store
    /// spells it the same way, on its own options. Only the conjoined facts of
    /// <c>MultiDatabaseTenancyCompliance</c> set it, gated by
    /// <c>EventStoreComplianceFixture.SupportsQueryAcrossConjoinedTenants</c>, so a fixture that has not turned that
    /// flag on can ignore it.
    /// </remarks>
    public bool AllDocumentsConjoined { get; set; }

    /// <summary>
    /// Refuse the default tenant, so that every session and every reader has to name a tenant
    /// explicitly (jasperfx#898).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A plain property the fixture resolves, for the same reason as
    /// <see cref="ConjoinedEventTenancy" />: every store has the switch — Marten's
    /// <c>Advanced.DefaultTenantUsageEnabled = false</c> and its siblings — but on its own options
    /// object rather than on anything shared.
    /// </para>
    /// <para>
    /// It is not a niche setting. On a database-per-tenant store it is the <em>automatic</em> state
    /// once tenancy is configured, which is what made jasperfx#885 a real outage rather than an
    /// inconvenience: the refusal happens when a session is opened, before any tenant scope could be
    /// applied, so a surface reachable only through a tenant-less opener is not reachable at all.
    /// That is a whole class of bug no other suite here can see, because every other suite's store
    /// leaves the default tenant on.
    /// </para>
    /// <para>
    /// Only the one fact that needs it sets it, and it does so through a second configuration
    /// delegate: a store built this way refuses the tenant-less <c>OpenSession()</c> that most facts
    /// in the suite open with.
    /// </para>
    /// </remarks>
    public bool DisableDefaultTenantUsage { get; set; }

    /// <summary>
    /// Turn off the store's own retry of failed writes, so a save that fails is reported as failed
    /// rather than quietly run again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Needed by the concurrency facts of
    /// <see cref="DcbAppendConditionCompliance{TFixture,TOperations,TQuerySession}" />, and the reason
    /// is specific. A store retries a deadlock as a transient failure, and the retry usually commits,
    /// so with retries on, two DCB saves that deadlocked look exactly like two that queued for a lock
    /// and went one after the other. marten#5887 shipped that way: crossed boundaries deadlocked on
    /// every race, the default write retry committed the victim about a second later, and every test
    /// stayed green.
    /// </para>
    /// <para>
    /// Every store has the switch, on its own options rather than on anything shared: Marten's
    /// <c>ConfigureWritePolly(_ =&gt; { })</c>, Polecat's and Fisher's <c>ConfigurePolly(_ =&gt; { })</c>.
    /// A fixture that ignores this property does not fail anything. It turns the deadlock facts into
    /// facts that pass on a store that deadlocks, so it has to be honoured.
    /// </para>
    /// </remarks>
    public bool DisableWriteRetries { get; set; }

    /// <summary>
    /// Build the store as Wolverine would, with <see cref="EventRegistry.HasJobHost" /> set on its event registry
    /// (jasperfx#1222). A store refuses a projection that declares a backfill without it.
    /// </summary>
    /// <remarks>
    /// A plain property for the same reason as <see cref="StreamIdentity" />: the flag is shared, the options object
    /// it hangs off is the product's own event graph. A fixture that ignores it fails the backfill suite at startup.
    /// </remarks>
    public bool HasJobHost { get; set; }

    /// <summary>
    /// jasperfx#1572: let a projection be built a second time beside its live tables and switched to. A plain property the
    /// fixture resolves, for the same reason as <see cref="StreamIdentity" />: every store has its own option for it, off
    /// by default. Only <see cref="ProjectionSwitchoverCompliance{TFixture,TOperations,TQuerySession}" /> sets it, gated by
    /// <c>SupportsProjectionSwitchovers</c>.
    /// </summary>
    public bool ProjectionSwitchovers { get; set; }

    /// <summary>
    /// jasperfx#1472: let events be marked as skipped, so reads leave them out — Marten's
    /// <c>Events.EnableEventSkippingInProjectionsOrSubscriptions</c>. A plain property the fixture resolves, for the
    /// same reason as <see cref="StreamIdentity" />. Only <c>EventSkippingCompliance</c> sets it, gated by
    /// <c>SupportsEventSkipping</c>.
    /// </summary>
    public bool EnableEventSkipping { get; set; }

    /// <summary>
    /// Turn on extended progression tracking (jasperfx#537): heartbeat, agent status, pause reason, running node
    /// and the classified failure written onto each shard's progression row and read back by
    /// <c>AllProjectionProgress</c>. Set by the progression suites (jasperfx#1470).
    /// </summary>
    /// <remarks>
    /// A fixture whose store already tracks it by default (Marten 10) needs to do nothing. One whose store is off
    /// by default turns it on when this is true, and should leave its default alone when it is false, so the
    /// other suites keep running on the store's own default.
    /// </remarks>
    public bool EnableExtendedProgressionTracking { get; set; }

    /// <summary>
    /// Tenant id → logical database name, for the suites that need a store backed by more than one
    /// database (jasperfx#810). Empty leaves the store single-database, which is every other suite.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two distinct values is database-per-tenant. Two tenants sharing a value, alongside
    /// <see cref="ConjoinedEventTenancy" />, is sharded tenancy — a pool of databases with many
    /// tenants co-located in each. Those are genuinely independent axes, which is the whole of
    /// jasperfx#810's gap 2: Marten decides whether to apply a <c>tenant_id</c> predicate from
    /// <em>cardinality</em>, on the premise that every stream in a tenant's database belongs to that
    /// tenant — true for database-per-tenant, false for sharding.
    /// </para>
    /// <para>
    /// Logical names, not connection strings. The fixture owns the physical databases and maps each
    /// name onto one it creates; nothing in a suite ever reads a name back, because
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.DatabaseForTenantAsync" />
    /// resolves the <see cref="IEventDatabase" /> a suite actually needs. Distinct names must map to
    /// distinct databases and equal names to the same one — that is the only thing a suite assumes.
    /// </para>
    /// <para>
    /// A fixture that cannot build a multi-database store declares
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsMultipleDatabases" />
    /// false and the affected suites skip. A fixture that says it can and then ignores this does not
    /// skip — the suites fail, because a single-database store passes the isolation facts vacuously.
    /// </para>
    /// </remarks>
    public Dictionary<string, string> TenantDatabases { get; } = new();

    /// <inheritdoc cref="TenantDatabases" />
    public ComplianceStoreConfig AssignTenantToDatabase(string tenantId, string databaseName)
    {
        TenantDatabases[tenantId] = databaseName;
        return this;
    }

    /// <summary>
    /// True to register <see cref="TenantDatabases" /> in the store's master tenant table rather than statically
    /// (jasperfx#1562): Marten's <c>MultiTenantedDatabasesWithMasterDatabaseTable</c>, where the store finds a tenant's
    /// database by reading that table. False by default. Set by
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.MasterTableTenancyAxis" />, and only when the
    /// suite assigned tenants to databases; a fixture replays it only when it declares
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsMasterTableTenancy" />.
    /// </summary>
    /// <remarks>
    /// The logical database names and what a suite may assume about them are unchanged: the fixture still owns the
    /// physical databases, and only how the store learns the tenant-to-database map differs.
    /// </remarks>
    public bool TenantDatabasesThroughAMasterTable { get; set; }

    public List<Type> EventTypes { get; } = new();

    public List<(Type Tag, string Suffix, Type? Aggregate)> TagTypes { get; } = new();

    public List<(Type Doc, SnapshotLifecycle Lifecycle)> Snapshots { get; } = new();

    public List<Type> LiveAggregations { get; } = new();

    /// <summary>
    /// Strong-typed identifier wrappers the suite asked the store to register.
    /// </summary>
    public List<Type> ValueTypes { get; } = new();

    public List<(ProjectionBase Projection, ProjectionLifecycle Lifecycle)> Projections { get; } = new();

    public ComplianceStoreConfig AddEventType<T>()
    {
        EventTypes.Add(typeof(T));
        _registrations.Add(registrar => registrar.AddEventType(typeof(T)));
        return this;
    }

    /// <summary>
    /// jasperfx#1472: store events of <typeparamref name="T" /> under <paramref name="eventTypeName" />. See
    /// <see cref="IComplianceStoreRegistrar.MapEventType" />.
    /// </summary>
    public ComplianceStoreConfig MapEventType<T>(string eventTypeName)
    {
        EventTypes.Add(typeof(T));
        _registrations.Add(registrar => registrar.MapEventType(typeof(T), eventTypeName));
        return this;
    }

    /// <summary>
    /// Event types the suite asked to be stored through a binary serializer, with the serializer.
    /// </summary>
    public List<(Type Event, IEventBinarySerializer Serializer)> BinarySerializers { get; } = new();

    /// <summary>
    /// The store-wide fallback serializer, when the suite set one.
    /// </summary>
    public IEventBinarySerializer? DefaultBinarySerializer { get; private set; }

    public ComplianceStoreConfig UseBinarySerializer<TEvent>(IEventBinarySerializer serializer)
        where TEvent : notnull
    {
        BinarySerializers.Add((typeof(TEvent), serializer));
        _registrations.Add(registrar => registrar.UseBinarySerializer<TEvent>(serializer));
        return this;
    }

    public ComplianceStoreConfig SetDefaultBinarySerializer(IEventBinarySerializer serializer)
    {
        DefaultBinarySerializer = serializer;
        _registrations.Add(registrar => registrar.SetDefaultBinarySerializer(serializer));
        return this;
    }

    public ComplianceStoreConfig RegisterTagType<TTag>(string tableSuffix, Type? aggregateType = null)
        where TTag : notnull
    {
        TagTypes.Add((typeof(TTag), tableSuffix, aggregateType));
        _registrations.Add(registrar =>
        {
            var registration = registrar.RegisterTagType<TTag>(tableSuffix);
            if (aggregateType != null)
            {
                registration.ForAggregate(aggregateType);
            }
        });

        return this;
    }

    /// <summary>
    /// jasperfx#1472: register a tag type through the explicit, trim and AOT safe overload. Listed in
    /// <see cref="TagTypes" /> like any tag type. See <see cref="IComplianceStoreRegistrar.RegisterTagType{TTag,TInner}" />.
    /// </summary>
    public ComplianceStoreConfig RegisterTagType<TTag, TInner>(Func<TTag, TInner> unwrapper, string tableSuffix,
        Type? aggregateType = null) where TTag : notnull where TInner : notnull
    {
        TagTypes.Add((typeof(TTag), tableSuffix, aggregateType));
        _registrations.Add(registrar =>
        {
            var registration = registrar.RegisterTagType(unwrapper, tableSuffix);
            if (aggregateType != null)
            {
                registration.ForAggregate(aggregateType);
            }
        });

        return this;
    }

    /// <summary>
    /// jasperfx#1419: register a tag type and declare it a stream identity
    /// (<see cref="ITagTypeRegistration.AsStreamIdentity" />), so a DCB boundary appends its events to the stream its
    /// value keys. Listed in <see cref="TagTypes" /> like any tag type, and in <see cref="StreamIdentityTagTypes" />.
    /// </summary>
    public ComplianceStoreConfig RegisterStreamIdentityTagType<TTag>(string tableSuffix, bool primary = false,
        Type? aggregateType = null) where TTag : notnull
    {
        TagTypes.Add((typeof(TTag), tableSuffix, aggregateType));
        StreamIdentityTagTypes.Add(typeof(TTag));
        _registrations.Add(registrar =>
        {
            var registration = registrar.RegisterTagType<TTag>(tableSuffix);
            if (aggregateType != null)
            {
                registration.ForAggregate(aggregateType);
            }

            registration.AsStreamIdentity(primary);
        });

        return this;
    }

    /// <summary>jasperfx#1419: the tag types the suite declared stream identities.</summary>
    public List<Type> StreamIdentityTagTypes { get; } = new();

    /// <summary>
    /// jasperfx#1420: the store's own single-tag projection over <typeparamref name="TDoc" />, keyed by
    /// <typeparamref name="TId" />: the tag <typeparamref name="TTag" /> itself or the value it wraps. See
    /// <see cref="IComplianceStoreRegistrar.AddSingleTagProjection{TDoc,TTag,TId}" />.
    /// </summary>
    public ComplianceStoreConfig AddSingleTagProjection<TDoc, TTag, TId>(ProjectionLifecycle lifecycle)
        where TDoc : notnull where TTag : notnull where TId : notnull
    {
        SingleTagProjections.Add((typeof(TDoc), typeof(TTag), typeof(TId), lifecycle));
        _registrations.Add(registrar => registrar.AddSingleTagProjection<TDoc, TTag, TId>(lifecycle));
        return this;
    }

    /// <summary>jasperfx#1420: the single-tag projections the suite asked for, so a fixture can map their documents.</summary>
    public List<(Type Doc, Type Tag, Type Id, ProjectionLifecycle Lifecycle)> SingleTagProjections { get; } = new();

    /// <summary>
    /// Document types the suite wants stored soft-deleted (jasperfx#1201).
    /// </summary>
    public List<Type> SoftDeletedDocuments { get; } = new();

    /// <summary>
    /// Store <typeparamref name="TDoc" /> soft-deleted, so a projection's delete marks the row deleted rather than
    /// removing it. Gated by <c>SupportsSoftDeletedProjectionDocuments</c> on the fixture.
    /// </summary>
    public ComplianceStoreConfig SoftDeleted<TDoc>() where TDoc : notnull
    {
        SoftDeletedDocuments.Add(typeof(TDoc));
        _registrations.Add(registrar => registrar.SoftDeleted<TDoc>());
        return this;
    }

    public ComplianceStoreConfig Snapshot<TDoc>(SnapshotLifecycle lifecycle) where TDoc : notnull
    {
        Snapshots.Add((typeof(TDoc), lifecycle));
        _registrations.Add(registrar => registrar.Snapshot<TDoc>(lifecycle));
        return this;
    }

    /// <summary>
    /// Aggregate types the suite enrolled in the <c>FetchForWriting</c> snapshot cache, with the
    /// cache instance it wants the store to use.
    /// </summary>
    public List<(Type Doc, IAggregateWriteCache Cache)> CachedAggregates { get; } = new();

    /// <summary>
    /// Enroll an aggregate type in the second-level <c>FetchForWriting</c> snapshot cache. Off for
    /// every type unless asked for, which is the behavior
    /// <see cref="AggregateWriteCacheCompliance{TFixture,TOperations,TQuerySession}" /> asserts.
    /// </summary>
    /// <remarks>
    /// The cache instance is supplied by the suite rather than left to the store so the suite can
    /// see what the store actually did with it — a store that quietly ignored the opt-in would
    /// otherwise pass every behavioral fact, since an uncached fetch is correct by construction.
    /// </remarks>
    public ComplianceStoreConfig CacheAggregatesForWriting<TDoc>(IAggregateWriteCache cache)
        where TDoc : class
    {
        CachedAggregates.Add((typeof(TDoc), cache));
        _registrations.Add(registrar => registrar.CacheAggregatesForWriting<TDoc>(cache));
        return this;
    }

    /// <summary>
    /// Register a strong-typed identifier wrapper with the store.
    /// </summary>
    /// <remarks>
    /// A no-op on stores that resolve value types automatically. Marten requires explicit
    /// registration through <c>StoreOptions.RegisterValueType&lt;T&gt;()</c>; Polecat discovers the
    /// same shape via <c>ValueTypeInfo</c> when the document mapping is built and exposes no
    /// equivalent call. Same shape as <see cref="LiveAggregation{TDoc}"/>, which exists for the
    /// mirror-image reason.
    /// </remarks>
    public ComplianceStoreConfig RegisterValueType<TValue>() where TValue : notnull
    {
        ValueTypes.Add(typeof(TValue));
        _registrations.Add(registrar => registrar.RegisterValueType<TValue>());
        return this;
    }

    /// <summary>
    /// Register a mutating masking rule for an event type.
    /// </summary>
    /// <remarks>
    /// Both products spell this <c>Events.AddMaskingRuleForProtectedInformation&lt;T&gt;</c> with
    /// identical signatures, but on their own event options rather than on any shared interface,
    /// which is the whole reason this seam member exists.
    /// </remarks>
    public ComplianceStoreConfig AddMaskingRule<TEvent>(Action<TEvent> rule) where TEvent : notnull
    {
        _registrations.Add(registrar => registrar.AddMaskingRule(rule));
        return this;
    }

    /// <summary>
    /// Register a replacing masking rule for an event type — the form a <c>record</c> needs.
    /// </summary>
    /// <inheritdoc cref="AddMaskingRule{TEvent}(Action{TEvent})" path="/remarks"/>
    public ComplianceStoreConfig AddMaskingRule<TEvent>(Func<TEvent, TEvent> rule) where TEvent : notnull
    {
        _registrations.Add(registrar => registrar.AddMaskingRule(rule));
        return this;
    }

    /// <summary>
    /// Composite projections the suite asked the store to build, by name.
    /// </summary>
    public List<string> CompositeProjections { get; } = new();

    /// <summary>
    /// Build a composite projection with the given name and populate its stages.
    /// </summary>
    /// <inheritdoc cref="IComplianceStoreRegistrar.AddCompositeProjection" path="/remarks"/>
    public ComplianceStoreConfig AddCompositeProjection(string name, Action<IComplianceCompositeBuilder> configure)
    {
        CompositeProjections.Add(name);
        _registrations.Add(registrar => registrar.AddCompositeProjection(name, configure));
        return this;
    }

    /// <summary>
    /// Event upcast transformations the suite asked the store to register.
    /// </summary>
    public List<JasperFx.Events.Upcasting.UpcastTransformation> Upcasts { get; } = new();

    /// <summary>
    /// Register an event upcast transformation.
    /// </summary>
    /// <inheritdoc cref="IComplianceStoreRegistrar.Upcast" path="/remarks"/>
    public ComplianceStoreConfig Upcast(JasperFx.Events.Upcasting.UpcastTransformation transformation)
    {
        Upcasts.Add(transformation);
        _registrations.Add(registrar => registrar.Upcast(transformation));
        return this;
    }

    /// <summary>
    /// The recording message outbox the suite asked the store to publish side effects through,
    /// when it asked for one.
    /// </summary>
    public RecordingMessageOutbox? MessageOutbox { get; private set; }

    /// <summary>
    /// Install the shared recording message outbox.
    /// </summary>
    /// <inheritdoc cref="IComplianceStoreRegistrar.UseMessageOutbox" path="/remarks"/>
    public ComplianceStoreConfig UseMessageOutbox(RecordingMessageOutbox outbox)
    {
        MessageOutbox = outbox;
        _registrations.Add(registrar => registrar.UseMessageOutbox(outbox));
        return this;
    }

    /// <summary>
    /// Register the shared compliance subscription with the store's async daemon.
    /// </summary>
    /// <inheritdoc cref="IComplianceStoreRegistrar.Subscribe" path="/remarks"/>
    public ComplianceStoreConfig Subscribe(ComplianceSubscription subscription)
    {
        _registrations.Add(registrar => registrar.Subscribe(subscription));
        return this;
    }

    /// <summary>
    /// Post-commit listeners the store must invoke — the <em>event</em>-store twin of
    /// <see cref="DocumentComplianceConfig.CommitListeners" /> (jasperfx#893).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The same slot already existed on the document config, and it had to be duplicated here rather
    /// than shared because the two configs build different stores: a listener is registered when the
    /// store is <em>built</em>, and an event-store fixture had no way to install one at all. That gap
    /// is the whole reason jasperfx#893's discriminating assertion could not be written.
    /// </para>
    /// <para>
    /// What it buys is the ability to assert what a commit <em>reported</em> rather than only what it
    /// stored — which is the difference between a fact that discriminates and one that documents
    /// intent. jasperfx#886's phantom delete is the case: inline, a created-and-deleted-in-one-batch
    /// stream queues a delete for a row that does not exist, and in SQL that does nothing, so
    /// "the document is not there afterwards" is true whether the bug is present or not. The deletion
    /// still shows up in <see cref="Documents.IDocumentChangeSet.Deleted" />, and that is observable.
    /// </para>
    /// <para>
    /// A fixture replays this onto its own listener collection — <c>StoreOptions.Listeners</c> on all
    /// three products, exactly as the document fixtures already do. Ignoring it does not make the
    /// affected facts skip: a listener that was never registered never fires, which is
    /// indistinguishable from a store that reports nothing.
    /// </para>
    /// </remarks>
    public List<Documents.IDocumentCommitListener> CommitListeners { get; } = new();

    /// <inheritdoc cref="CommitListeners" />
    public ComplianceStoreConfig AddCommitListener(Documents.IDocumentCommitListener listener)
    {
        CommitListeners.Add(listener);
        return this;
    }

    public ComplianceStoreConfig LiveAggregation<TDoc>() where TDoc : notnull
    {
        LiveAggregations.Add(typeof(TDoc));
        _registrations.Add(registrar => registrar.LiveAggregation<TDoc>());
        return this;
    }

    /// <summary>
    /// Register an already-constructed projection instance. Used where the projection carries test
    /// state (the enrichment suite's call-order recorder) or where the point of the test is what the
    /// source generator emitted onto a concrete projection type.
    /// </summary>
    public ComplianceStoreConfig AddProjection(ProjectionBase projection, ProjectionLifecycle lifecycle)
    {
        Projections.Add((projection, lifecycle));
        _registrations.Add(registrar => registrar.AddProjection(projection, lifecycle));
        return this;
    }

    /// <summary>
    /// Register a named rewrite transform (jasperfx#1215), through <see cref="EventRegistry.AddRewriteTransform{T}" />
    /// on the store's own event registry.
    /// </summary>
    public ComplianceStoreConfig AddRewriteTransform<TEvent>(string name, Func<TEvent, TEvent> transform)
        where TEvent : class
    {
        _registrations.Add(registrar => registrar.AddRewriteTransform(name, transform));
        return this;
    }

    /// <summary>
    /// Register a tag rule deriving a DCB tag from events of <typeparamref name="TEvent" /> (jasperfx#1343).
    /// </summary>
    /// <inheritdoc cref="IComplianceStoreRegistrar.TagWith{TEvent}" path="/remarks" />
    public ComplianceStoreConfig TagWith<TEvent>(Func<TEvent, object?> rule) where TEvent : notnull
    {
        _registrations.Add(registrar => registrar.TagWith(rule));
        return this;
    }

    /// <summary>
    /// Register a tag rule deriving a DCB tag of type <typeparamref name="TTag" /> from events of
    /// <typeparamref name="TEvent" />, declaring the tag type (jasperfx#1356).
    /// </summary>
    /// <inheritdoc cref="IComplianceStoreRegistrar.TagWith{TEvent,TTag}" path="/remarks" />
    public ComplianceStoreConfig TagWith<TEvent, TTag>(Func<TEvent, TTag?> rule)
        where TEvent : notnull where TTag : class
    {
        _registrations.Add(registrar => registrar.TagWith(rule));
        return this;
    }

    /// <summary>
    /// Register the store-wide tag rule deriving every DCB tag an event carries (jasperfx#1343).
    /// </summary>
    /// <inheritdoc cref="IComplianceStoreRegistrar.TagWith{TEvent}" path="/remarks" />
    public ComplianceStoreConfig TagEventsBy(Func<object, IEnumerable<object>?> tagger)
    {
        _registrations.Add(registrar => registrar.TagEventsBy(tagger));
        return this;
    }

    /// <summary>
    /// Register the strong-typed identity of each aggregate projection as a tag type (jasperfx#1349). Applied before
    /// anything else, so the flag is set whichever order the suite's configuration is written in.
    /// </summary>
    /// <inheritdoc cref="IComplianceStoreRegistrar.AutoDiscoverTagTypes" path="/remarks" />
    public ComplianceStoreConfig AutoDiscoverTagTypes()
    {
        _registrations.Insert(0, registrar => registrar.AutoDiscoverTagTypes());
        return this;
    }

    public void ApplyTo(IComplianceStoreRegistrar registrar)
    {
        foreach (var registration in _registrations)
        {
            registration(registrar);
        }
    }
}
