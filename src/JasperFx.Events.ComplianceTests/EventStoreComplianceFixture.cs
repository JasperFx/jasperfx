using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// The seam between the shared event sourcing compliance suites and a concrete event store.
/// Every portable operation in the suites flows through the shared JasperFx surfaces
/// (<see cref="IEventStoreOperations"/>, <see cref="IEventRegistry"/>, <see cref="IProjectionDaemon"/>);
/// this type only exists to absorb the handful of things no shared interface declares —
/// store construction, session acquisition, SaveChanges, document load-back, batched DCB queries,
/// and teardown.
/// </summary>
/// <typeparam name="TOperations">
/// The store's writable session type — Marten <c>IDocumentOperations</c>, Polecat <c>IDocumentSession</c>.
/// </typeparam>
/// <typeparam name="TQuerySession">The store's read-only session type.</typeparam>
/// <remarks>
/// The generic closure mirrors JasperFx's own <c>IEventStore&lt;TOperations, TQuerySession&gt;</c>.
/// The products deliberately close it differently and convergence is a non-goal, so the compliance
/// library is generic over the same pair rather than trying to unify them.
/// </remarks>
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession> : IAsyncLifetime
    where TOperations : TQuerySession, IStorageOperations
{
    private Action<ComplianceStoreConfig>? _lastConfiguration;

    /// <summary>
    /// The most recently built store-neutral configuration — what
    /// <see cref="StartCoordinatorHostAsync(bool)"/> replays into a hosted store so the suite's
    /// projections are registered there as well as on the fixture's own store.
    /// </summary>
    protected ComplianceStoreConfig? CurrentConfig { get; private set; }

    /// <summary>
    /// Cancellation token handed to every store call the suites make. Overridable rather than
    /// hard-coded so a consumer can swap in its own budget.
    /// </summary>
    public virtual CancellationToken Cancellation => TestContext.Current.CancellationToken;

    /// <summary>
    /// Build (or rebuild) the store for the supplied configuration.
    /// </summary>
    /// <remarks>
    /// Deliberately keyed on the identity of the <paramref name="configure"/> delegate: suites hold
    /// their standard configuration in a static field, so repeated calls across the test methods of
    /// one class are free, while a test that deliberately passes a different delegate gets a real
    /// rebuild. Async because some stores (Polecat) must apply schema changes explicitly.
    /// </remarks>
    public async Task ConfigureAsync(Action<ComplianceStoreConfig> configure)
    {
        if (ReferenceEquals(_lastConfiguration, configure))
        {
            return;
        }

        // jasperfx#1526: forgotten until the new store is built, so a configuration a store refuses (a fact that
        // expects the build to fail) is followed by a real rebuild, never by the half-replaced store it left behind
        _lastConfiguration = null;

        var config = new ComplianceStoreConfig();
        configure(config);

        // jasperfx#1467/#1468: the fixture's axis, on top of the suite's own configuration
        applyAxes(config);

        await BuildStoreAsync(config).ConfigureAwait(false);

        // jasperfx#1468: a partitioned store refuses a tenant's first append until the tenant is registered
        if (config.TenantPartitionedEvents)
        {
            await RegisterTenantsAsync(ComplianceTenants.All).ConfigureAwait(false);
        }

        CurrentConfig = config;
        _lastConfiguration = configure;
    }

    /// <summary>
    /// Construct the store from the store-neutral configuration, replaying it through an
    /// <see cref="IComplianceStoreRegistrar"/>, and make sure its schema exists.
    /// </summary>
    protected abstract Task BuildStoreAsync(ComplianceStoreConfig config);

    /// <summary>
    /// Open a writable session. Callers dispose it — <see cref="IStorageOperations"/> is
    /// <see cref="IAsyncDisposable"/> on both stores.
    /// </summary>
    public abstract TOperations OpenSession();

    public abstract Task SaveChangesAsync(TOperations session, CancellationToken token);

    /// <summary>
    /// Load a persisted document by id. Distinct from re-folding a stream: this is what proves an
    /// inline snapshot projection actually wrote something.
    /// </summary>
    public abstract Task<T?> LoadDocumentAsync<T>(TQuerySession session, object id, CancellationToken token)
        where T : class;

    /// <summary>
    /// Store a plain document — not an event. Only needed where a suite has to seed state the event
    /// store itself did not produce, such as the lookup document an enrichment projection reads.
    /// </summary>
    public abstract void StoreDocument<T>(TOperations session, T document) where T : notnull;

    /// <summary>
    /// The payoff member — everything portable in the suites runs off the shared JasperFx surface.
    /// </summary>
    public abstract IEventStoreOperations EventsFor(TOperations session);

    /// <summary>
    /// The session's correlation id, which both products seed from <c>Activity.Current.RootId</c>
    /// when the session opens.
    /// </summary>
    /// <remarks>
    /// Session-scoped correlation/causation is one of the few genuinely shared behaviors that no
    /// shared interface declares: both products hang the pair off their own query session type, and
    /// <see cref="IStorageOperations"/> deliberately stays narrow. Three fixture members are cheaper
    /// than widening that contract. The <em>event</em> side of the same behavior needs nothing here,
    /// because <see cref="IEvent.CorrelationId"/> is already shared.
    /// </remarks>
    public abstract string? CorrelationIdFor(TOperations session);

    public abstract string? CausationIdFor(TOperations session);

    /// <summary>
    /// Assign the correlation id explicitly, which must beat whatever the ambient activity seeded.
    /// </summary>
    public abstract void SetCorrelationId(TOperations session, string? correlationId);

    /// <summary>
    /// Assign the session's user name (last-modified-by) metadata, which the store stamps onto
    /// appended events when user name metadata is enabled.
    /// </summary>
    /// <remarks>
    /// Exists for the same reason as <see cref="SetCorrelationId"/>: both products hang the member
    /// off their own session type and <see cref="IStorageOperations"/> deliberately stays narrow.
    /// Added for the jasperfx#737 event query suite, which filters on the user name column.
    /// </remarks>
    public abstract void SetUserName(TOperations session, string? userName);

    /// <summary>
    /// The store itself, as the shared <see cref="IEventStore"/> surface. Suites reach for this on
    /// store-level contracts — the rebuild concurrency cap, usage descriptors — never for anything
    /// session-scoped.
    /// </summary>
    public abstract IEventStore EventStore { get; }

    /// <summary>
    /// Aggregate types the store knows about, including ones discovered from source-generated
    /// evolvers rather than explicit registration.
    /// </summary>
    /// <remarks>
    /// <c>ProjectionGraph.AllAggregateTypes()</c> is shared, but the graph hangs off each product's
    /// own options type, so reaching it costs one line of fixture code.
    /// </remarks>
    public abstract IEnumerable<Type> AllAggregateTypes();

    public abstract IComplianceBatch CreateBatch(TQuerySession session);

    /// <summary>
    /// The store's event registry, reached through the shared interface so assertions can use
    /// <c>EventMappingFor(Type)</c> → <see cref="IEventType"/> with no InternalsVisibleTo.
    /// </summary>
    public abstract IEventRegistry Registry { get; }

    /// <summary>
    /// Per-test isolation: remove all event (and projected document) data without dropping schema.
    /// </summary>
    public abstract Task CleanEventDataAsync();

    public abstract Task<IProjectionDaemon> StartDaemonAsync();

    /// <summary>
    /// jasperfx#1478: call from <see cref="BuildStoreAsync"/> with the store's <see cref="DaemonSettings"/> (Marten's
    /// and Polecat's <c>StoreOptions.Projections</c>) to give the store the shared fast daemon timings of
    /// <see cref="ComplianceDaemonTimings"/>, and to let the suites read the heartbeat the store runs with.
    /// </summary>
    protected void UseComplianceDaemonTimings(DaemonSettings settings)
    {
        ComplianceDaemonTimings.Apply(settings);
        DaemonSettings = settings;
    }

    /// <summary>
    /// jasperfx#1478: the daemon settings the fixture handed to <see cref="UseComplianceDaemonTimings"/>, or null
    /// when it never did and its store runs the default timings.
    /// </summary>
    public IReadOnlyDaemonSettings? DaemonSettings { get; private set; }

    /// <summary>
    /// jasperfx#1478: the shard heartbeat interval the store's daemon runs with, which the facts that wait on a
    /// heartbeat (durable parked requests, slice-index pruning) size their waits from. The default ten seconds
    /// unless the fixture called <see cref="UseComplianceDaemonTimings"/>.
    /// </summary>
    public virtual TimeSpan ShardHeartbeatInterval
        => DaemonSettings?.ShardHeartbeatInterval ?? Daemon.DaemonSettings.DefaultShardHeartbeatInterval;

    /// <summary>
    /// Block until every registered async projection and subscription has caught up to the event
    /// store's head, so a read taken immediately afterwards sees fully projected data.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The contract is "every configured shard", not "every shard that has reported".</b> A shard
    /// has no progression row at all until it commits its first batch, so an implementation that
    /// gates on the rows it finds — "at least one row exists and every row present is caught up" —
    /// is satisfied by a store where one projection has reached the head and another has never run.
    /// The wait returns, and the suite's very next read sees a document that was never written.
    /// </para>
    /// <para>
    /// Derive the expected set from the store's own configuration and require a row for each. On a
    /// store with a single async projection the two readings are indistinguishable, which is why
    /// this is worth stating: the gap only opens with two, and only while their commits are far
    /// enough apart to notice — milliseconds on an idle box, long enough to fail a suite under
    /// parallel CI load. polecat#602 shipped that defect and it surfaced as an intermittent failure
    /// in <see cref="RebuildAndCatchUpCompliance{TFixture,TOperations,TQuerySession}" />, whose store
    /// registers two async snapshots over the same events.
    /// </para>
    /// <para>
    /// Two things an implementation is likely to get wrong on the way to satisfying that, both found
    /// while fixing the above:
    /// </para>
    /// <list type="number">
    /// <item>
    /// <b>Match rows by identity string, not by a parsed triple.</b> A composite projection can
    /// carry <c>Version = 0</c> on its shard while persisting the unversioned identity
    /// <c>Name:All</c>, which parses back as version 1 — so matching on
    /// <c>(name, shard key, version)</c> never matches its own row and the wait hangs its full
    /// timeout over a projection that is caught up. A bare <c>count &gt;= expected</c> comparison
    /// fails differently and worse: under per-tenant partitioning one configured shard writes a row
    /// per tenant, so two rows for one shard stand in for a second shard that never ran, which is
    /// the original defect again.
    /// </item>
    /// <item>
    /// <b>Include subscriptions.</b> They write progression rows and the suites wait on them. If a
    /// registered subscription appears never to report, suspect a broken agent before concluding it
    /// is silent by design — jasperfx#827 meant a subscription could not start under a projection
    /// coordinator at all, which read exactly like "subscriptions do not record progress".
    /// </item>
    /// </list>
    /// <para>
    /// A timeout should name which shards are behind and which never reported. Both traps above were
    /// each diagnosed in a single run once the message did.
    /// </para>
    /// </remarks>
    public abstract Task WaitForNonStaleProjectionDataAsync(TimeSpan timeout);

    /// <summary>
    /// Read every row of a flat-table projection's table, as case-insensitive column/value maps.
    /// </summary>
    /// <param name="tableName">Unqualified table name. The fixture resolves the schema.</param>
    /// <remarks>
    /// <para>
    /// The only raw data-access member on this seam, and deliberately the narrowest one that works:
    /// a table name in, every row out. No predicates, no ordering, no SQL from the suite. A flat
    /// table is by definition not a document, so there is no supported read path for its rows on
    /// either product — asserting the result of a flat-table projection means reading the table, and
    /// that is dialect-specific in a way nothing shared can absorb (schema resolution, identifier
    /// quoting, parameter syntax).
    /// </para>
    /// <para>
    /// Keeping it predicate-free is the point. Suites filter in memory on the identity they appended
    /// under, so this never becomes a general query escape hatch — the moment it grows a where
    /// clause it starts encoding one dialect's expression syntax and stops being portable.
    /// </para>
    /// <para>
    /// Column keys must compare case-insensitively: PostgreSQL folds undelimited identifiers to
    /// lower case while SQL Server preserves the declared casing, so a suite that asked for
    /// <c>row["member_count"]</c> would otherwise pass on one store and fail on the other for
    /// reasons that have nothing to do with the projection.
    /// </para>
    /// </remarks>
    public abstract Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryTableAsync(
        string tableName, CancellationToken token);

    /// <summary>
    /// Execute the store's raw-event LINQ query — <c>QueryAllRawEvents()</c> on both products —
    /// with <paramref name="filter"/> applied in a single <c>Where()</c> call, and return the
    /// matched events.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A seam member because the LINQ-returning methods are deliberately off
    /// <see cref="IQueryEventStore"/> — they return product-specific queryable types. The shape is
    /// the narrowest that works, on the same reasoning as <see cref="QueryTableAsync"/>: one
    /// predicate over the shared <see cref="IEvent"/>, one <c>Where()</c>, executed. No ordering, no
    /// paging, no queryable handed back — the moment this grows operators it starts pinning one
    /// provider's LINQ surface, which the library keeps out of scope permanently. The single-Where
    /// contract is itself load-bearing for the HasTag suite: its facts assert that a tag predicate
    /// composes with ordinary event predicates <em>inside one predicate tree</em>, which two chained
    /// <c>Where()</c> calls would not exercise.
    /// </para>
    /// <para>
    /// Carries a throwing default because HasTag-in-LINQ is an opt-in capability; the suite gates on
    /// <see cref="SupportsHasTagLinqPredicates"/> and skips until a store implements this pair and
    /// flips the flag.
    /// </para>
    /// </remarks>
    public virtual Task<IReadOnlyList<IEvent>> QueryRawEventsAsync(TQuerySession session,
        Expression<Func<IEvent, bool>> filter, CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement QueryRawEventsAsync, so it cannot run the DCB HasTag LINQ compliance suite.");

    /// <summary>
    /// Build the store's own <c>HasTag&lt;TTag&gt;(value)</c> marker predicate, for composing into
    /// the filter handed to <see cref="QueryRawEventsAsync"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The one part of a HasTag query a shared suite cannot write: both products translate the
    /// marker by matching the method's <em>declaring type</em> in their LINQ parsers, so the
    /// expression must invoke the product's own extension (Marten's
    /// <c>Marten.Events.LinqExtensions.HasTag</c>, Polecat's <c>Polecat.Linq</c> equivalent) — a
    /// lambda written here would carry the wrong <c>MethodInfo</c> and never be recognized. An
    /// implementation is one line: <c>e =&gt; e.HasTag(value)</c>.
    /// </para>
    /// <para>
    /// Building the expression must not itself validate the tag type: for an unregistered tag the
    /// products throw <see cref="InvalidOperationException"/> at query translation, which is the
    /// behavior the suite pins.
    /// </para>
    /// </remarks>
    public virtual Expression<Func<IEvent, bool>> HasTagFilter<TTag>(TTag value) where TTag : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement HasTagFilter, so it cannot run the DCB HasTag LINQ compliance suite.");

    /// <summary>
    /// Execute a batch data-masking operation against already-stored events.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Protected.IEventDataMasking"/> itself is shared — it was lifted into
    /// <c>JasperFx.Events.Protected</c> in jasperfx#635 — but the entry point that hands one out is
    /// not. Both products spell it <c>Advanced.ApplyEventDataMasking(Action&lt;IEventDataMasking&gt;,
    /// CancellationToken)</c>, and both <c>Advanced</c> surfaces are store-specific types that share
    /// no interface, so the lift alone did not make masking reachable from a shared suite. This is
    /// the one member that closes that gap.
    /// </para>
    /// <para>
    /// Deliberately not typed as "give me the store's advanced operations" — that would drag an
    /// unbounded product surface into the seam. The suite asks for the one operation it needs.
    /// </para>
    /// </remarks>
    public abstract Task ApplyEventDataMaskingAsync(
        Action<Protected.IEventDataMasking> configure, CancellationToken token);

    /// <summary>
    /// Fold every event matched by the store's raw-event LINQ query into a single
    /// <typeparamref name="T"/> — the product's <c>AggregateToAsync&lt;T&gt;</c> operator over
    /// <c>QueryAllRawEvents()</c> — optionally seeded with <paramref name="initialState"/>.
    /// Must return null when the query matches no events.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A seam member because nothing shared can reach the operator: the LINQ-returning members are
    /// deliberately off <see cref="IQueryEventStore"/> (they return product-specific queryable
    /// types), and <c>AggregateToAsync</c> itself is an extension in each product's own namespace.
    /// The seam is deliberately the narrowest shape every fact needs — one optional predicate over
    /// the shared <see cref="IEvent"/>, applied in a single <c>Where()</c>, then the product's own
    /// terminator — for the same reason <see cref="QueryTableAsync"/> is predicate-free: the moment
    /// this grows ordering or paging it starts pinning one provider's operator set, which the
    /// library keeps out of scope permanently.
    /// </para>
    /// <para>
    /// Carries a throwing default because the operators are an opt-in capability rather than part of
    /// the baseline event contract; the affected suites gate on
    /// <see cref="SupportsAggregateToLinqOperators"/> and skip until a store implements the pair and
    /// flips the flag.
    /// </para>
    /// </remarks>
    public virtual Task<T?> AggregateEventsToAsync<T>(TQuerySession session,
        Expression<Func<IEvent, bool>>? filter, T? initialState, CancellationToken token) where T : class
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement AggregateEventsToAsync, so it cannot run the AggregateTo LINQ operator compliance suite.");

    /// <summary>
    /// Run the events matched by the store's raw-event LINQ query through the multi-stream
    /// projection registered for <typeparamref name="T"/> and return one aggregate per resulting
    /// identity — the product's <c>AggregateToManyAsync&lt;T&gt;</c> operator over
    /// <c>QueryAllRawEvents()</c>. Must throw <see cref="ArgumentException"/> when no registered
    /// projection produces <typeparamref name="T"/>, even for an empty result set.
    /// </summary>
    /// <inheritdoc cref="AggregateEventsToAsync{T}" path="/remarks"/>
    public virtual Task<IReadOnlyList<T>> AggregateEventsToManyAsync<T>(TQuerySession session,
        Expression<Func<IEvent, bool>>? filter, CancellationToken token) where T : class
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement AggregateEventsToManyAsync, so it cannot run the aggregate-to-many compliance suite.");

    /// <summary>
    /// False in stores that build live aggregators automatically and reject explicit registration.
    /// </summary>
    public virtual bool SupportsLiveAggregationRegistration => true;

    /// <summary>
    /// False where the store cannot slice one database by tenant.
    /// </summary>
    public virtual bool SupportsConjoinedEventTenancy => true;

    /// <summary>
    /// True in a store that can be built with the default tenant refused — Marten's
    /// <c>Advanced.DefaultTenantUsageEnabled = false</c> and its siblings — and whose fixture replays
    /// <see cref="ComplianceStoreConfig.DisableDefaultTenantUsage" />. Gates the one fact of
    /// <see cref="ConjoinedEventTenancyCompliance{TFixture,TOperations,TQuerySession}" /> that builds
    /// a store that way (jasperfx#898).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Default <b>false</b>, and the gate has to short-circuit the fact's <em>configuration</em> as
    /// well as its assertions: the fact builds a second store from its own delegate, and on a store
    /// that ignores the flag every assertion in it is vacuous — the tenant-less routes it expects to
    /// be refused simply work.
    /// </para>
    /// <para>
    /// Worth flipping rather than living with. On a database-per-tenant store this is the automatic
    /// state once tenancy is configured, so the surface this fact walks is the surface those
    /// deployments have, and jasperfx#885 is what a hole in it looks like from the outside.
    /// </para>
    /// </remarks>
    public virtual bool SupportsDisablingDefaultTenant => false;

    /// <summary>
    /// True in a store that implements <see cref="IEventStore.QueryStreamStatesForAllTenants" /> and
    /// populates <see cref="StreamState.TenantId" /> (jasperfx#1079). Defaults to false because the member's
    /// default throws: implement it, then flip this.
    /// </summary>
    public virtual bool SupportsAllTenantStreamStates => false;

    /// <summary>
    /// True in a store that has implemented the <c>IEvent.HasTag&lt;TTag&gt;</c> LINQ marker over
    /// its raw-event query and the <see cref="QueryRawEventsAsync"/> / <see cref="HasTagFilter{TTag}"/>
    /// seam members that reach it.
    /// </summary>
    /// <remarks>
    /// Defaults to false, unlike the older gates, because the seam members it guards carry throwing
    /// defaults: a store that enrolls <c>DcbHasTagLinqCompliance</c> before implementing the seam
    /// should skip cleanly rather than fail on the default. Implement the two members, flip this to
    /// true.
    /// </remarks>
    public virtual bool SupportsHasTagLinqPredicates => false;

    /// <summary>
    /// False where the store cannot run the async projection daemon in the test environment.
    /// </summary>
    public virtual bool SupportsAsyncDaemon => true;

    /// <summary>
    /// False in a store that has not implemented the event store explorer default-interface methods
    /// (<c>GetRecentStreamsAsync</c>, <c>GetStreamMetadataAsync</c>) at all.
    /// </summary>
    public virtual bool SupportsExplorerSurface => true;

    /// <summary>
    /// Can this fixture build a store backed by more than one database, from
    /// <see cref="ComplianceStoreConfig.TenantDatabases" />? Gates the multi-database explorer arms
    /// (jasperfx#810).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Default <b>false</b>, unlike most gates here, because this one is about the <em>fixture</em>
    /// rather than the store: replaying a tenant-to-database map means creating and dropping real
    /// databases, and a fixture that has never had to do it keeps compiling and skipping rather than
    /// failing on a bump. A store with no database-per-tenant tenancy is legitimately false.
    /// </para>
    /// <para>
    /// <b>"Creating a database" is not equally expensive everywhere</b>, and it is worth not assuming
    /// which store this is cheapest on. A Fisher tenant is a <em>file</em>, so provisioning one is a
    /// file plus a migration where the siblings need a <c>CREATE DATABASE</c> — which makes this the
    /// one suite in the set whose precondition is expensive on the other two stores and nearly free
    /// there. Both arms run against throwaway SQLite files with no infrastructure at all
    /// (jasperfx#831, fisher#252).
    /// </para>
    /// <para>
    /// Saying true is a commitment to both halves: replay
    /// <see cref="ComplianceStoreConfig.TenantDatabases" />, and implement
    /// <see cref="DatabaseForTenantAsync" />. A fixture that says true and replays nothing does not
    /// skip — the isolation facts pass <em>vacuously</em> against a single-database store, which is
    /// the failure mode the arms exist to catch.
    /// </para>
    /// </remarks>
    public virtual bool SupportsMultipleDatabases => false;

    /// <summary>
    /// The <see cref="IEventDatabase" /> a tenant's data lives in, per
    /// <see cref="ComplianceStoreConfig.TenantDatabases" />. Needed because
    /// <see cref="IEventStore{TOperations,TQuerySession}.OpenSession(IEventDatabase,string)" /> takes
    /// a database, and nothing store-neutral resolves one from a tenant id.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately a fixture member and not a suite one. Every store spells this — Marten's
    /// <c>Tenancy.FindOrCreateDatabase(tenantId)</c> — but on its own tenancy object, and matching
    /// <see cref="IEventDatabase.Identifier" /> against a logical name from the config would only
    /// work for a fixture that happened to name its physical databases the same way.
    /// </para>
    /// <para>
    /// Throwing rather than returning the first of <see cref="IEventStore.AllDatabases" />: on a
    /// multi-database store the wrong database is not a degraded answer but a different one, and a
    /// fallback here would make the isolation facts assert about whichever database the store
    /// happened to hand back.
    /// </para>
    /// </remarks>
    public virtual ValueTask<IEventDatabase> DatabaseForTenantAsync(string tenantId)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DatabaseForTenantAsync, so it cannot run the multi-database explorer compliance arms (jasperfx#810).");

    /// <summary>
    /// False in a store that has no flat-table event projection — an <c>EventProjection</c> writing
    /// into a plain relational table rather than a document.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unlike the other gates this one exists for a store that is still being built: a new consumer
    /// can enroll <c>FlatTableProjectionCompliance</c> from day one, leave this false, and flip it
    /// when the behavior lands, using the suite as the specification it is implementing against.
    /// Both current consumers leave it true.
    /// </para>
    /// <para>
    /// It gates <em>behavior</em>, not compilation. These suites compile inside the consumer, and
    /// the shared projection's constructor shim has to name a real flat-table base class, so a store
    /// still needs the type and its mapping API to exist before it can enroll at all. That ordering
    /// is deliberate: declare the surface, gate off, then make the assertions pass one at a time.
    /// </para>
    /// </remarks>
    public virtual bool SupportsFlatTableProjections => true;

    /// <summary>
    /// True in a store that has implemented the <c>AggregateToAsync</c> /
    /// <c>AggregateToManyAsync</c> operators over its raw-event LINQ query and the
    /// <see cref="AggregateEventsToAsync{T}"/> / <see cref="AggregateEventsToManyAsync{T}"/> seam
    /// members that reach them.
    /// </summary>
    /// <remarks>
    /// Defaults to false, unlike the older gates, because the seam members it guards carry throwing
    /// defaults: a store that enrolls
    /// <c>AggregateToManyCompliance</c> / <c>AggregateToLinqOperatorCompliance</c> before
    /// implementing the seam should skip cleanly rather than fail on the default. Implement the two
    /// members, flip this to true.
    /// </remarks>
    public virtual bool SupportsAggregateToLinqOperators => false;

    /// <summary>
    /// True in a store that has implemented the shared event upcasting contract
    /// (<c>JasperFx.Events.Upcasting</c>) — routing its read paths through
    /// <c>EventRegistry.Upcasters</c> and implementing <c>IUpcastPayload</c> over its own reader
    /// and serializer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defaults to false, unlike the other gates, because the contract is being defined ahead of
    /// any store implementing it (jasperfx#752): a consumer that enrolls
    /// <c>UpcastingCompliance</c> today skips it wholesale and stays green, then flips this when
    /// the store's read path honors the registry. Like
    /// <see cref="SupportsFlatTableProjections" />, the suite is the specification a store
    /// implements against, and the gate is meant to be flipped rather than lived with.
    /// </para>
    /// <para>
    /// The gate also short-circuits configuration, not just facts: the suite never replays its
    /// upcast registrations through <see cref="IComplianceStoreRegistrar.Upcast" /> (which has a
    /// throwing default) while this is false.
    /// </para>
    /// </remarks>
    public virtual bool SupportsUpcasting => false;

    /// <summary>
    /// True in a store that maintains a natural key lookup for aggregates carrying a
    /// <c>[NaturalKey]</c> property, and resolves the shared
    /// <see cref="IEventStoreOperations.FetchForWriting{T,TId}" /> /
    /// <see cref="IEventStoreOperations.FetchForExclusiveWriting{T,TId}" /> /
    /// <see cref="IEventStoreOperations.FetchLatest{T,TId}" /> triple through it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unusually for a capability gate, this one guards <em>no seam member at all</em>. The whole
    /// natural key surface is already shared: the <c>[NaturalKey]</c> / <c>[NaturalKeySource]</c>
    /// attributes and <c>NaturalKeyDefinition</c> live in <c>JasperFx.Events.Aggregation</c>,
    /// discovery runs in the shared <c>JasperFxAggregationProjectionBase</c>, the fetch triple is on
    /// <see cref="IEventStoreOperations"/>, and registration is the existing
    /// <see cref="ComplianceStoreConfig.Snapshot{TDoc}"/> plus
    /// <see cref="ComplianceStoreConfig.RegisterValueType{TValue}"/>. What varies is only whether a
    /// store has built the storage half — the lookup table and the read paths into it — which is
    /// exactly what <see cref="NaturalKeyCompliance{TFixture,TOperations,TQuerySession}"/> asserts.
    /// </para>
    /// <para>
    /// Defaults to false like the other recent gates, so a consumer can enroll the suite across the
    /// bump and flip it when the storage half lands. The gate short-circuits configuration as well
    /// as the facts, because a store with no natural key support may fail while <em>building</em> a
    /// store whose aggregates declare one.
    /// </para>
    /// </remarks>
    public virtual bool SupportsNaturalKeys => false;

    /// <summary>
    /// True in a store that resolves <i>mapped</i> natural keys (<c>[MappedNaturalKey&lt;T&gt;]</c> /
    /// <c>[NaturalKey(SourceProjection = ...)]</c>) through the source projection's lookup, which is
    /// what <see cref="MappedNaturalKeyCompliance{TFixture,TOperations,TQuerySession}"/> asserts.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="SupportsNaturalKeys"/>, and only consulted when that is also true, so a
    /// store with owned keys can take this package before it implements mapped ones. Like that gate, it
    /// guards no seam member and short-circuits configuration as well as the facts.
    /// </remarks>
    public virtual bool SupportsMappedNaturalKeys => false;


    /// <summary>
    /// Build and START an application host whose container registers this store the way the
    /// product documents it — the product's own <c>AddXxx(...)</c> service registration plus its
    /// documented async daemon registration — replaying <paramref name="config"/> so the suite's
    /// projections are registered on the hosted store. Point the hosted store at the same database
    /// (and the config's schema) as the fixture's own store, so the per-test
    /// <see cref="CleanEventDataAsync"/> isolation covers it. Disposing the returned wrapper must
    /// stop the host.
    /// </summary>
    /// <param name="config">The suite's store-neutral configuration, to replay onto the hosted store.</param>
    /// <param name="includeAncillaryStore">
    /// True only when <see cref="SupportsAncillaryCoordinators"/> is true and the ancillary fact is
    /// running: additionally register one ancillary store (Marten's <c>AddMartenStore&lt;T&gt;</c>
    /// and its siblings) with its documented daemon registration, whose coordinator
    /// <see cref="AncillaryCoordinatorFrom"/> resolves. False for every other fact, and load-bearing
    /// there: the suite asserts the hosted-service walk finds EXACTLY one coordinator, so the
    /// default host must register only the primary store.
    /// </param>
    /// <remarks>
    /// <para>
    /// The seam jasperfx#732 names. Every other daemon suite drives a daemon the fixture built by
    /// hand (<see cref="StartDaemonAsync"/>), which can never observe whether the documented DI
    /// registration produces a reachable <see cref="IProjectionCoordinator"/> — fisher#138 shipped
    /// exactly that gap, and passed all 37 suites while it did.
    /// </para>
    /// <para>
    /// Carries a throwing default so consumers keep compiling across the bump, but unlike the
    /// opt-in capability members there is deliberately NO <c>Supports</c> flag and no skip. A store
    /// that enrolls <see cref="ProjectionCoordinatorCompliance{TFixture,TOperations,TQuerySession}"/>
    /// without implementing this member fails every fact rather than skipping, because a skippable
    /// registration check recreates the silent gap the suite exists to close — the third instance
    /// of the jasperfx#700 / jasperfx#718 pattern, and the reason the suite exists at all.
    /// </para>
    /// </remarks>
    protected virtual Task<IComplianceCoordinatorHost<TOperations>> StartCoordinatorHostAsync(
        ComplianceStoreConfig config, bool includeAncillaryStore)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement StartCoordinatorHostAsync, so it cannot run the projection coordinator compliance suite (jasperfx#732).");

    /// <summary>
    /// Start the coordinator host for the suite's current configuration — the one the last
    /// <see cref="ConfigureAsync"/> built.
    /// </summary>
    public Task<IComplianceCoordinatorHost<TOperations>> StartCoordinatorHostAsync(
        bool includeAncillaryStore = false)
    {
        if (CurrentConfig == null)
        {
            throw new InvalidOperationException(
                "ConfigureAsync must run before a coordinator host can be started.");
        }

        // jasperfx#1493: through the options seam, whose default hands this shape back to the two-argument seam, so a
        // store that implements either one serves this call.
        return StartCoordinatorHostAsync(CurrentConfig,
            new ComplianceCoordinatorHostOptions { IncludeAncillaryStore = includeAncillaryStore });
    }

    /// <summary>
    /// True in a store that supports ancillary store registration (Marten's
    /// <c>AddMartenStore&lt;T&gt;</c> and its siblings) whose hosted daemon registers a
    /// marker-typed <see cref="IProjectionCoordinator{T}"/>. Gates only the ancillary fact of
    /// <see cref="ProjectionCoordinatorCompliance{TFixture,TOperations,TQuerySession}"/> — the
    /// core coordinator facts deliberately have no gate.
    /// </summary>
    public virtual bool SupportsAncillaryCoordinators => false;

    /// <summary>
    /// Resolve the ancillary store's marker-typed coordinator from a host started with
    /// <c>includeAncillaryStore: true</c> — typically
    /// <c>services.GetRequiredService&lt;IProjectionCoordinator&lt;TMarker&gt;&gt;()</c> over the
    /// fixture's own marker type. A fixture member because the marker type cannot be shared: every
    /// product constrains ancillary markers to its own store interface, so only the fixture can
    /// name one.
    /// </summary>
    public virtual IProjectionCoordinator AncillaryCoordinatorFrom(IServiceProvider services)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement AncillaryCoordinatorFrom, so it cannot run the ancillary coordinator compliance fact.");

    /// <summary>
    /// True in a store that ships the two stream-fetch query plans — a <c>FetchStreamStatePlan</c>
    /// and a <c>FetchStreamPlan</c> usable both standalone and inside a batched query — and has
    /// implemented the two seam members that reach them.
    /// </summary>
    /// <remarks>
    /// Defaults to false: the plan types and the <c>QueryByPlan</c> entry points are per-product
    /// (each store declares its own <c>IQueryPlan&lt;T&gt;</c> / <c>IBatchQueryPlan&lt;T&gt;</c>), so
    /// a store without them enrolls
    /// <see cref="StreamQueryPlanCompliance{TFixture,TOperations,TQuerySession}"/> and skips.
    /// </remarks>
    public virtual bool SupportsStreamQueryPlans => false;

    /// <summary>
    /// Run the store's stream-state query plan for <paramref name="streamIdentity"/> — a
    /// <see cref="Guid"/> or a <see cref="string"/>, matching the store's stream identity.
    /// </summary>
    /// <param name="batched">
    /// When true the plan must be executed through the store's batched query surface rather than
    /// standalone. Load-bearing rather than convenience: the two paths compose their SQL separately
    /// on both products, so a plan that is correct standalone and wrong in a batch is the failure
    /// this suite is looking for.
    /// </param>
    /// <remarks>
    /// The result type is the shared <see cref="StreamState"/>, and the assertions are all about the
    /// stream — so only the *route* to the plan is per-product, which is why this is a forwarding
    /// member rather than an abstraction over query plans in general.
    /// </remarks>
    public virtual Task<StreamState?> FetchStreamStateByPlanAsync(
        TQuerySession session, object streamIdentity, bool batched, CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement FetchStreamStateByPlanAsync, so it cannot run the stream query plan compliance suite.");

    /// <summary>
    /// Run the store's raw-event stream query plan for <paramref name="streamIdentity"/>.
    /// </summary>
    /// <param name="version">
    /// Inclusive version cap, or zero for no cap — the same meaning the shared
    /// <c>FetchStreamAsync</c> overloads give it.
    /// </param>
    /// <param name="batched">See <see cref="FetchStreamStateByPlanAsync"/>.</param>
    public virtual Task<IReadOnlyList<IEvent>> FetchStreamByPlanAsync(
        TQuerySession session, object streamIdentity, long version, bool batched, CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement FetchStreamByPlanAsync, so it cannot run the stream query plan compliance suite.");

    /// <summary>
    /// True in a store whose session implements <see cref="IEventStoreOperations.UnArchiveStream(Guid)"/>
    /// and its string twin — reversing an archive so the stream's events are readable and appendable
    /// again. Gates the unarchive facts of
    /// <see cref="StreamArchivingCompliance{TFixture,TOperations,TQuerySession}"/>.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>, the same declare-then-implement ordering as
    /// <see cref="SupportsTombstoneStream"/>: the members are on the shared contract with a throwing
    /// default (JasperFx/marten#5476), so a store implements them, then flips this. The suite's
    /// unarchive facts skip rather than fail on a store without it; the archiving facts around them do
    /// not.
    /// </remarks>
    public virtual bool SupportsUnarchiveStream => false;

    /// <summary>
    /// True in a store whose session implements <see cref="IEventStoreOperations.TombstoneStream(Guid)"/>
    /// and its string twin — a hard delete of a stream and its events. Gates every fact of
    /// <see cref="StreamTombstoningCompliance{TFixture,TOperations,TQuerySession}"/>.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>, the same declare-the-surface-then-implement ordering as
    /// <see cref="SupportsUpcasting"/>: the members carry a throwing default on the shared contract
    /// (jasperfx#1014), so a store enrolls the suite, implements them, then flips this.
    /// </remarks>
    public virtual bool SupportsTombstoneStream => false;

    /// <summary>
    /// True in a store that can switch one open session between tenants — the
    /// <c>session.ForTenant("red").Events.Append(...)</c> shape — so a single save carries events for
    /// several tenants. Gates the in-one-save fact of
    /// <see cref="ConjoinedEventTenancyCompliance{TFixture,TOperations,TQuerySession}"/>.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: declare-then-implement, like
    /// <see cref="SupportsTombstoneStream"/>. A store flips it and overrides
    /// <see cref="ForTenant"/> if its session is not an <c>ITenantedQuerySession&lt;TOperations&gt;</c>.
    /// </remarks>
    public virtual bool SupportsSessionTenantSwitching => false;

    /// <summary>
    /// The same unit of work, scoped to <paramref name="tenantId"/>: whatever is appended through the
    /// returned session is saved by the original session's <c>SaveChangesAsync</c>.
    /// </summary>
    public virtual TOperations ForTenant(TOperations session, string tenantId)
    {
        if (session is Projections.ITenantedQuerySession<TOperations> tenanted)
        {
            return tenanted.ForTenant(tenantId);
        }

        throw new NotSupportedException(
            $"{GetType().FullName} does not implement ForTenant, so it cannot run the in-one-save tenant compliance facts.");
    }

    /// <summary>
    /// True in a store whose fixture implements <see cref="HoldAppendOpenAsync"/>. Gates the in-flight
    /// append facts of <see cref="AsyncDaemonCompliance{TFixture,TOperations,TQuerySession}"/> and
    /// <see cref="DcbAppendConditionCompliance{TFixture,TOperations,TQuerySession}"/>.
    /// </summary>
    /// <remarks>
    /// A store that serializes its writers, so that no append can be in flight while another commits,
    /// leaves this false. Its skip is then the true answer, not a gap.
    /// </remarks>
    public virtual bool SupportsHoldingAnAppendOpen => false;

    /// <summary>
    /// Start appending <paramref name="event"/> to the stream and leave it <em>in flight</em>: the
    /// event's sequence number is allocated and its row written, but the transaction is open, so the
    /// event is not visible to other connections. Disposing the returned handle commits it.
    /// </summary>
    /// <remarks>
    /// The seam exists because no shared surface can hold a transaction open. A typical
    /// implementation opens its own connection, begins a transaction, inserts the row through the
    /// store's own append SQL, and commits in <c>DisposeAsync</c>. The returned task completes only
    /// once the row is written, so a caller may immediately commit later events behind it.
    /// <para>
    /// <paramref name="event"/> may be an <see cref="IEvent"/> built with <c>BuildEvent</c> and
    /// carrying DCB tags, as the DCB in-flight fact passes. Append it the way a session appends any
    /// event, so the tags are written and the DCB conflict machinery sees the append.
    /// </para>
    /// </remarks>
    public virtual Task<IAsyncDisposable> HoldAppendOpenAsync(Guid streamId, object @event, CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement HoldAppendOpenAsync, so it cannot run the in-flight append compliance fact.");

    /// <summary>
    /// True in a store whose masking pass reaches archived events, which is a read of its own because the
    /// plain stream read leaves them out. See <c>EventDataMaskingBase&lt;TSession&gt;</c>.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong> so that a store implements the read first and flips this after,
    /// rather than going red on the JasperFx upgrade that added the fact (#1048).
    /// </remarks>
    public virtual bool SupportsMaskingArchivedEvents => false;

    /// <summary>
    /// Queue an unarchive of the given stream on the session — <paramref name="streamIdentity"/> is
    /// a <see cref="Guid"/> or a <see cref="string"/>. Like <c>ArchiveStream</c>, this takes effect
    /// on SaveChanges rather than immediately.
    /// </summary>
    /// <remarks>
    /// The seam that existed while <c>UnArchiveStream</c> was declared per store. It is now
    /// <see cref="IEventStoreOperations.UnArchiveStream(Guid)"/>, which the suite calls through
    /// <see cref="EventsFor"/>, so nothing in the suite calls this any more and an override of it is
    /// dead code. The default forwards to the shared member; it will be removed in the next major.
    /// </remarks>
    [Obsolete("The suite calls IEventStoreOperations.UnArchiveStream through EventsFor(session) now (JasperFx/marten#5476). Delete the override; SupportsUnarchiveStream is still the gate.")]
    public virtual void UnArchiveStream(TOperations session, object streamIdentity)
    {
        switch (streamIdentity)
        {
            case Guid streamId:
                EventsFor(session).UnArchiveStream(streamId);
                break;
            case string streamKey:
                EventsFor(session).UnArchiveStream(streamKey);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(streamIdentity),
                    $"Streams are identified by Guid or string, not {streamIdentity.GetType().FullName}");
        }
    }

    /// <summary>
    /// True in a store that has a message outbox — an <c>Events.MessageOutbox</c> a bus integration
    /// replaces — and routes a projection's published side effects through it. Gates the outbox
    /// facts of
    /// <see cref="ProjectionSideEffectCompliance{TFixture,TOperations,TQuerySession}"/>; the
    /// raised-event and rebuild-suppression facts need no outbox and are not gated on it.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>, the same declare-the-surface-then-implement ordering as
    /// <see cref="SupportsUpcasting"/>: a store enrolls the suite, implements
    /// <see cref="IComplianceStoreRegistrar.UseMessageOutbox"/> and the two consumer partials on
    /// <see cref="RecordingMessageOutbox"/> / <see cref="RecordingMessageBatch"/>, then flips this.
    /// Gated rather than always-on because the outbox facts also drive store <em>construction</em>
    /// through the registrar member, so an ungated suite would reach its throwing default rather
    /// than skipping.
    /// </remarks>
    public virtual bool SupportsMessageOutbox => false;

    /// <summary>
    /// True where the outbox's commit hooks may safely read committed state over a second session
    /// while the first session's write transaction is still open.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Gates the one fact that proves the commit <em>boundary</em> rather than merely the hook
    /// order — before-commit inside the transaction, after-commit outside it. It is separate from
    /// <see cref="SupportsMessageOutbox"/> because the risk is the engine's, not the outbox's: the
    /// before-commit probe reads a row the open transaction is in the middle of writing, which a
    /// snapshot/WAL reader answers immediately but a lock-based reader can block on — and a probe
    /// that blocks until the commit deadlocks against the hook that is holding the commit open.
    /// </para>
    /// <para>
    /// Default <strong>false</strong> for that reason: a store flips it once it knows its readers
    /// do not block behind an uncommitted write. Skipping costs one fact; guessing wrong hangs the
    /// suite.
    /// </para>
    /// </remarks>
    public virtual bool SupportsCommitVisibilityProbe => false;

    /// <summary>
    /// True in a store whose <see cref="IComplianceCompositeBuilder"/> implements
    /// <see cref="IComplianceCompositeBuilder.Add"/>, so a fact can put a custom projection in a
    /// composite stage rather than only a snapshot. Gates the async-daemon half of the jasperfx#886
    /// phantom-deletion facts (jasperfx#917).
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>, the same declare-the-surface-then-implement ordering as
    /// <see cref="SupportsMessageOutbox"/>: the builder member carries a throwing default and is reached
    /// during store <em>construction</em>, so an ungated fact would fail on the default rather than
    /// skip. Implement <c>Add</c> on the fixture's composite builder — one cast down to the product's
    /// own projection type and one call to its composite's <c>Add(projection, stage)</c> — then flip
    /// this.
    /// </remarks>
    public virtual bool SupportsAddingProjectionsToComposites => false;

    /// <summary>
    /// True in a store whose <see cref="IComplianceCompositeBuilder"/> implements
    /// <see cref="IComplianceCompositeBuilder.KeepUnchangedMembers"/>, and whose rebuild teardown of a composite tears
    /// down only <c>CompositeProjection.MembersToTearDownAsync</c>, leaving a kept member's documents and progression row
    /// as they are (jasperfx#684). Gates <see cref="CompositeKeepUnchangedMembersCompliance{TFixture,TOperations,TQuerySession}"/>.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong> for the same reason as <see cref="SupportsAddingProjectionsToComposites"/>: the
    /// builder member carries a throwing default and is reached during store construction.
    /// </remarks>
    public virtual bool SupportsKeepingUnchangedCompositeMembers => false;

    /// <summary>
    /// True in a store that keeps a slice index for each member of a composite that turns one on: it creates their
    /// storage, and a teardown or rewind of the composite takes their rows along (jasperfx#1571). Also needs
    /// <see cref="IComplianceCompositeBuilder.Add"/>. Gates
    /// <see cref="CompositeSliceIndexCompliance{TFixture,TOperations,TQuerySession}"/>.
    /// </summary>
    public virtual bool SupportsSliceIndexOnCompositeMembers => false;

    /// True in a store whose <see cref="IEventDatabase.AllProjectionProgress(System.Threading.CancellationToken)" />
    /// populates <see cref="Projections.ShardState.LastUpdated" /> from the progression row's own
    /// <c>last_updated</c> column. Gates the two liveness facts of
    /// <see cref="AsyncDaemonCompliance{TFixture,TOperations,TQuerySession}" /> (jasperfx#924).
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>, the same declare-the-surface-then-implement ordering as
    /// <see cref="SupportsUpcasting"/>: the facts were written ahead of any store selecting the column.
    /// Select <c>last_updated</c> in every form of the progress query, populate the property, then flip
    /// this.
    /// </remarks>
    public virtual bool SupportsProgressionLastUpdated => false;

    /// <summary>
    /// True in a store whose <see cref="IEventDatabase" /> implements the projection start-floor seam —
    /// <see cref="IEventDatabase.FetchProjectionFloorAsync" />, <see cref="IEventDatabase.TrySetProjectionFloorAsync" />
    /// and <see cref="IEventDatabase.SetProjectionFloorAsync" /> (jasperfx#809). Gates
    /// <see cref="ProjectionFloorCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: the seam ships with throwing defaults, so a store that has not
    /// implemented it keeps a green suite. Implement the three members over storage that survives rebuild
    /// teardown, then flip this.
    /// </remarks>
    public virtual bool SupportsProjectionFloors => false;

    /// <summary>
    /// True in a store whose <see cref="IEventDatabase" /> implements
    /// <see cref="IEventDatabase.FetchFirstEventTimestampsAfterAsync" /> (jasperfx#1150), the age of the oldest
    /// event a shard has not processed yet. Gates
    /// <see cref="PendingEventAgeCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: the member ships with a throwing default, so a store that has not
    /// implemented it keeps a green suite. Implement it as one round trip of sequence seeks, then flip this.
    /// </remarks>
    public virtual bool SupportsPendingEventAges => false;

    /// <summary>
    /// True in a store whose projection-lag health check, its <c>Add*AsyncDaemonHealthCheck</c>, is the shared
    /// <see cref="ProjectionLagHealthCheck" /> (jasperfx#1359), and whose fixture implements
    /// <see cref="ProjectionLagHealthCheckRegistration" />. Gates
    /// <see cref="ProjectionLagHealthCheckCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: the member ships with a throwing default, so a store that has not
    /// moved its check onto the shared one keeps a green suite.
    /// </remarks>
    public virtual bool SupportsProjectionLagHealthCheck => false;

    /// <summary>
    /// The health check registration the store's own <c>Add*AsyncDaemonHealthCheck</c> adds for the store under
    /// test, with <paramref name="settings" /> (jasperfx#1359). Build it the way the store's registration does,
    /// normally by calling the same <see cref="ProjectionLagHealthCheck.CreateRegistration{TStore}" />.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each call is one registration, so it must carry a tracker of its own: the suite proves it by timing two
    /// registrations over the same store.
    /// </para>
    /// <para>
    /// The suite runs the registration's factory over a service provider that answers
    /// <see cref="TimeProvider" /> with the suite's clock and any type <see cref="EventStore" /> implements with
    /// <see cref="EventStore" />, so a registration that resolves the store by its own interface, such as
    /// <c>IDocumentStore</c>, works unchanged. It answers nothing else.
    /// </para>
    /// </remarks>
    public virtual HealthCheckRegistration ProjectionLagHealthCheckRegistration(
        ProjectionLagHealthCheckSettings settings)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement ProjectionLagHealthCheckRegistration, so it cannot run the projection-lag health check compliance suite (jasperfx#1359).");

    /// <summary>
    /// True in a store whose <see cref="IEventDatabase" /> implements
    /// <see cref="IEventDatabase.CountEventsInRangesAsync" /> (jasperfx#1312), the number of events in each
    /// sequence range. Gates <see cref="EventRangeCountCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: the member ships with a throwing default, so a store that has not
    /// implemented it keeps a green suite. Implement it as one round trip of sequence range counts, then flip
    /// this.
    /// </remarks>
    public virtual bool SupportsEventRangeCounts => false;

    /// <summary>
    /// True in a store whose DCB check fills in <see cref="DcbConcurrencyException.ConflictingSequence" />,
    /// <see cref="DcbConcurrencyException.ConflictingTags" /> and <see cref="DcbConcurrencyException.ConflictingEventType" />
    /// (jasperfx#1316): where the boundary moved, not only that it did. Gates those facts of
    /// <see cref="DcbTagQueryAndConsistencyCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: the properties default to null and empty, which is what a store that
    /// predates them reports. Fill them in where the store detects the violation, then flip this.
    /// </remarks>
    public virtual bool SupportsDcbConflictDetails => false;

    /// <summary>
    /// True in a store that honors <see cref="EventQuery.IncludeTags" /> and the <c>includeTags</c> overload of
    /// <see cref="IEventStoreOperations.QueryByTagsAsync(Tags.EventTagQuery, bool, System.Threading.CancellationToken)" />
    /// (jasperfx#1318): events read back carry every tag they hold. Gates
    /// <see cref="EventTagReadCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: a store built against an older JasperFx leaves <see cref="IEvent.Tags" />
    /// null, and the overload ships with a throwing default. Hydrate each page's tags in one extra query, then
    /// flip this.
    /// </remarks>
    public virtual bool SupportsReadingEventTags => false;

    /// <summary>
    /// True in a store that applies tag rules -- <c>TagWith&lt;TEvent&gt;</c> and <c>TagEventsBy</c> -- wherever an
    /// event is built, and implements <see cref="IComplianceStoreRegistrar.TagWith{TEvent}" /> and
    /// <see cref="IComplianceStoreRegistrar.TagEventsBy" /> (jasperfx#1343). Gates
    /// <see cref="DcbTagRuleCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: the registrar members ship with throwing defaults. The rules live on
    /// <see cref="EventRegistry" />, so a store gets them by calling <see cref="EventRegistry.ApplyEventTags" />
    /// from its <c>BuildEvent</c> and forwarding the two registrar members, then flips this.
    /// </remarks>
    public virtual bool SupportsTagRules => false;

    /// <summary>
    /// True in a store whose <c>BuildEvent</c> calls the shared <see cref="EventRegistry.ApplyEventTags" />
    /// (jasperfx#1342, jasperfx#1343): an event's <see cref="DcbTagAttribute" /> members become its tags, and a tag
    /// of a type the store never registered is refused rather than dropped on write (marten#6226). Gates
    /// <see cref="DcbTagAttributeCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: a store that overrides <c>BuildEvent</c> without ending in the base does
    /// not apply them. Call <see cref="EventRegistry.ApplyEventTags" /> on the event your <c>BuildEvent</c> built --
    /// for new data and for an already built <see cref="IEvent" /> alike -- then flip this.
    /// </remarks>
    public virtual bool SupportsSharedTagSources => false;

    /// <summary>
    /// True in a store that registers the strong-typed identity of each aggregate projection as a tag type by calling
    /// the shared <see cref="EventRegistry.DiscoverTagTypesFrom" /> when it starts, and implements
    /// <see cref="IComplianceStoreRegistrar.AutoDiscoverTagTypes" /> (jasperfx#1349). Gates the discovery facts of
    /// <see cref="DcbTagQueryAndConsistencyCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: the registrar member ships with a throwing default. Call
    /// <see cref="EventRegistry.DiscoverTagTypesFrom" /> with the store's projections before the schema is built, have
    /// the registrar member set <see cref="EventRegistry.AutoDiscoverTagTypes" />, then flip this.
    /// </remarks>
    public virtual bool SupportsTagTypeDiscovery => false;

    /// <summary>
    /// True in a store whose <see cref="EventRegistry.DiscoverTagTypesFrom" /> also sees the event types registered with
    /// <c>AddEventType</c>, so the type of each <see cref="DcbTagAttribute" /> member is registered as a tag type without
    /// <c>RegisterTagType</c> (jasperfx#1451). Gates the discovery facts of
    /// <see cref="DcbTagAttributeCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>. A store whose event type mappings live in the base <see cref="EventRegistry" />
    /// has this already; one that keeps its own overrides <c>EventRegistry.KnownEventTypes()</c> to return them. Then
    /// flip this.
    /// </remarks>
    public virtual bool SupportsDcbTagMemberDiscovery => false;

    /// <summary>
    /// True in a store that stores <see cref="DateOnly" /> tag values (jasperfx#1453): a native date column, and
    /// <see cref="Tags.TagValueCodec" /> wherever the value is text. Gates
    /// <see cref="DcbDateOnlyTagCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>. Accept <see cref="DateOnly" /> in the store's tag type check
    /// (<see cref="Tags.TagValueCodec.IsSupportedValueType" />), give it a date column, format every tag value with
    /// <see cref="Tags.TagValueCodec.Format" /> and parse stored text with <see cref="Tags.TagValueCodec.Parse" />, then
    /// flip this.
    /// </remarks>
    public virtual bool SupportsDateOnlyTags => false;

    /// <summary>
    /// True in a store whose query session answers the read-only DCB tag queries -- <c>EventsExistAsync</c>,
    /// <c>QueryByTagsAsync</c> (both overloads) and <c>AggregateByTagsAsync</c> -- through the shared
    /// <see cref="IQueryEventStore" /> that <see cref="QueryEventsFor" /> returns (jasperfx#1350). Gates the
    /// query-session facts of <see cref="DcbTagQueryAndConsistencyCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: the members ship on <see cref="IQueryEventStore" /> with defaults that forward
    /// to <see cref="IEventStoreOperations" /> and otherwise throw. A store whose query session's event store is its
    /// full operations answers already; one with a read tier of its own implements them there. Then flip this.
    /// </remarks>
    public virtual bool SupportsTagQueriesThroughQuerySession => false;

    /// <summary>
    /// Open a read-only session (jasperfx#1350). Callers dispose it.
    /// </summary>
    /// <remarks>
    /// The default asks <see cref="EventStore" /> for one through the shared
    /// <see cref="Documents.IDocumentSessionFactory" />, which Marten, Polecat, Fisher and the in-memory store all
    /// implement, so a store normally has nothing to override.
    /// </remarks>
    public virtual TQuerySession OpenQuerySession()
        => EventStore is Documents.IDocumentSessionFactory factory && factory.QuerySession() is TQuerySession session
            ? session
            : throw new NotSupportedException(
                $"{GetType().FullName} does not implement OpenQuerySession, and its event store is not an IDocumentSessionFactory whose query session is a {typeof(TQuerySession).FullName}.");

    /// <summary>
    /// The query session's event store, as the shared <see cref="IQueryEventStore" /> (jasperfx#1350).
    /// </summary>
    /// <remarks>
    /// The default is <see cref="Documents.IDocumentReadOperations.Events" />, so a store whose query session
    /// implements it has nothing to override.
    /// </remarks>
    public virtual IQueryEventStore QueryEventsFor(TQuerySession session)
        => session is Documents.IDocumentReadOperations reads
            ? reads.Events
            : throw new NotSupportedException(
                $"{GetType().FullName} does not implement QueryEventsFor, and its query session is not an IDocumentReadOperations.");

    /// <summary>
    /// False in a store with no batched queries (<see cref="CreateBatch" /> throws). Gates the batched facts of
    /// <see cref="DcbTagQueryAndConsistencyCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsBatchedQueries => true;

    /// <summary>
    /// True in a store whose <see cref="CreateBatch" /> adapter implements the batched aggregate fetches on
    /// <see cref="IComplianceBatch" />: <c>FetchForWriting</c>, <c>FetchForExclusiveWriting</c> and
    /// <c>FetchLatest</c> (jasperfx#1466). Gates the <see cref="FetchStyle.Batched" /> rows of the fetch suites
    /// across the lifecycle matrix (<see cref="FetchForWritingComplianceBase{TFixture,TOperations,TQuerySession,TAccount}" />
    /// and <see cref="FetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}" />).
    /// </summary>
    /// <remarks>
    /// Defaults to false, unlike <see cref="SupportsBatchedQueries" />, because the members it guards are
    /// default interface members that throw: implement them in the adapter, then flip this.
    /// </remarks>
    public virtual bool SupportsBatchedAggregateFetching => false;

    /// <summary>
    /// True in a store whose <see cref="IEventDatabase" /> implements
    /// <see cref="IEventDatabase.FetchTagValuesAsync" /> (jasperfx#1317), a tag type's values paged by value with
    /// their event counts. Gates <see cref="TagValueListingCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: the member ships with a throwing default. Implement it as a keyset
    /// range scan over the tag's storage, then flip this.
    /// </remarks>
    public virtual bool SupportsTagValueListing => false;

    /// <summary>
    /// True in a store that implements <see cref="IEventStore.SupportsSingleStreamRebuild" /> and both overloads of
    /// <see cref="IEventStore.RebuildSingleStreamAsync(System.Type, object, string?, System.Threading.CancellationToken)" />
    /// (jasperfx#1322), the store-agnostic way to rebuild one stream's single-stream projection document. Gates
    /// <see cref="SingleStreamRebuildCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: the members ship with throwing defaults. Forward them to the store's
    /// generic <c>Advanced.RebuildSingleStreamAsync&lt;T&gt;</c>, then flip this.
    /// </remarks>
    public virtual bool SupportsSingleStreamRebuild => false;

    /// <summary>
    /// jasperfx#1419: true in a store whose DCB boundary routes by stream-identity tags
    /// (<c>RegisterTagType&lt;TTag&gt;().AsStreamIdentity()</c>) and whose startup validation refuses a string one on a
    /// Guid-identity store. Gates <see cref="DcbStreamIdentityTagCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>. A store building its boundary with the shared <c>EventBoundary&lt;T&gt;</c> and
    /// validating through <c>ProjectionGraph.AssertValidity</c> has it with the JasperFx bump; flip this.
    /// </remarks>
    public virtual bool SupportsStreamIdentityTags => false;

    /// <summary>
    /// jasperfx#1454: true in a store that decides the identity of a DCB fetch's projection through
    /// <c>BoundaryAggregates.IsBoundaryAggregate(type)</c> rather than by <c>[BoundaryAggregate]</c> alone, so a boundary
    /// aggregate the source generator inferred from its use (no attribute, a <c>string</c>-keyed evolver) is fetched by
    /// <c>string</c>. Gates the inferred-boundary fact of the DCB tag query suite.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>. Swap the store's <c>[BoundaryAggregate]</c> check for
    /// <c>BoundaryAggregates.IsBoundaryAggregate</c>, then flip this.
    /// </remarks>
    public virtual bool SupportsInferredBoundaryAggregates => false;

    /// <summary>
    /// jasperfx#1420: true in a store with its own <c>SingleTagProjection&lt;TDoc, TTag&gt;</c> /
    /// <c>&lt;TDoc, TTag, TId&gt;</c> (registered through
    /// <see cref="IComplianceStoreRegistrar.AddSingleTagProjection{TDoc,TTag,TId}" />) and a <c>Snapshot&lt;T&gt;()</c> that
    /// takes an <c>[AggregateByTag]</c> document. Gates
    /// <see cref="SingleTagProjectionCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsSingleTagProjections => false;

    /// <summary>
    /// jasperfx#1420: true when an <c>[AggregateByTag]</c> document with no identity member of its own can be stored,
    /// keyed by its tag. A store whose documents need an identity member leaves it false and the identity-less facts
    /// of <see cref="SingleTagProjectionCompliance{TFixture,TOperations,TQuerySession}" /> are skipped.
    /// </summary>
    public virtual bool SupportsIdentityLessTagDocuments => false;

    /// <summary>
    /// jasperfx#1420: true in a store that implements <see cref="IEventStore.RebuildSingleTagAsync" />. Gates the rebuild
    /// facts of <see cref="SingleTagProjectionCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsSingleTagRebuild => false;

    /// <summary>
    /// True in a store that implements <see cref="IEventStore.RegisteredAggregateTypes" /> and
    /// <see cref="IEventDatabase.FetchAggregateStreamStatsAsync" /> (jasperfx#1282), the aggregate types it knows
    /// and its streams counted by aggregate type. Gates
    /// <see cref="AggregateStreamStatsCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: both members ship with throwing defaults. Answer the list from
    /// <c>ProjectionGraph.AllAggregateTypes()</c> and the stats in one grouped read of the streams table, then
    /// flip this.
    /// </remarks>
    public virtual bool SupportsAggregateStreamStats => false;

    /// <summary>
    /// True in a store whose <see cref="IEventDatabase" /> implements the event-range marks —
    /// <see cref="IEventDatabase.FetchEventRangeMarkAsync" />, <see cref="IEventDatabase.TrySetEventRangeMarkAsync" />
    /// and <see cref="IEventDatabase.SetEventRangeMarkAsync" /> (jasperfx#1215 / #1222). Gates
    /// <see cref="EventRangeMarkCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: the seam ships with throwing defaults. Implement the three members over
    /// storage that survives rebuild teardown, like the projection floors, then flip this.
    /// </remarks>
    public virtual bool SupportsEventRangeMarks => false;

    /// <summary>
    /// True in a store that returns one <see cref="ProjectionRollouts" /> from
    /// <see cref="IEventStore.ProjectionRollouts" />, over an <see cref="IProjectionRolloutStorage" /> of its own
    /// (marten#6420). Gates
    /// <see cref="ProjectionRolloutCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: without the seam the projection graph refuses a version registered with
    /// <see cref="AsyncOptions.StartWhenReleased" /> at startup. Store the states like the projection floors, build
    /// the daemon's distribution over <c>StartableShards()</c>, override <c>ProjectionGraph.CanStoreRollouts</c>, then
    /// flip this.
    /// </remarks>
    public virtual bool SupportsProjectionRollouts => false;

    /// <summary>
    /// True in a store that implements <see cref="IEventStore.RewriteStoredEventsAsync" /> and answers true for
    /// <see cref="IEventStore.SupportsEventRewrites" /> (jasperfx#1215), and whose registrar implements
    /// <see cref="IComplianceStoreRegistrar.AddRewriteTransform{TEvent}" />. Gates
    /// <see cref="EventRewriteCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsEventRewrites => false;

    /// <summary>
    /// True in a store that implements <see cref="IEventStore.RunBackfillAsync" />, answers true for
    /// <see cref="IEventStore.SupportsBackfills" /> and honours <see cref="ComplianceStoreConfig.HasJobHost" />
    /// (jasperfx#1222), and whose compliance assembly implements the partial method
    /// <c>ComplianceBackfillProjection.declareBackfill()</c> with its own <c>Backfill(...)</c> syntax. Gates
    /// <see cref="BackfillCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsBackfills => false;

    /// <summary>
    /// True in a store that implements the per-identity rebuild seams (jasperfx#1201):
    /// <c>IEventStore&lt;,&gt;.SupportsIdentityRebuild</c> and <c>LoadEventsForIdentityRebuildAsync</c>,
    /// <c>IProjectionStorage&lt;,&gt;.HardDeleteById</c>, and a projection batch that records progression for an
    /// empty range. Gates <see cref="IdentityRebuildCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsIdentityRebuild => false;

    /// <summary>
    /// True in a store that can rebuild a projection one identity at a time (jasperfx#1321):
    /// <see cref="IEventStore.SupportsRebuildByIdentity" /> and <see cref="IEventStore.RebuildByIdentitySourceFor" />,
    /// <see cref="IEventDatabase.ReadRebuildByIdentityStatusAsync" />, and a projection batch that writes no
    /// progression for a range whose <see cref="EventRange.WritesProgression" /> is false. Gates
    /// <see cref="RebuildByIdentityCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsRebuildByIdentity => false;

    /// <summary>
    /// True in a store that also rebuilds an <c>IdentityFromTag&lt;TTag&gt;()</c> projection one tag value at a time
    /// (jasperfx#1570): it answers true for <see cref="IdentityAccessClass.Tag" /> in
    /// <see cref="IEventStore.SupportsRebuildByIdentityFor" />, and its source queues the values of
    /// <see cref="RebuildByIdentityRequest.TagTypes" /> and loads the events that carry them, with their tags. Needs
    /// <see cref="SupportsRebuildByIdentity" />. Gates
    /// <see cref="RebuildByIdentityFromTagCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsRebuildByIdentityFromTags => false;

    /// <summary>
    /// True in a store that also rebuilds a projection with <c>UseSliceIndex(SliceIndexRetention.Full)</c> one identity
    /// at a time from that index (jasperfx#1571): it answers true for
    /// <see cref="IdentityAccessClass.SliceIndex" /> in <see cref="IEventStore.SupportsRebuildByIdentityFor" />, reads
    /// <see cref="IdentityEventSource.MissingFromSliceIndex" /> and implements <c>TeardownKeepingSliceIndexAsync</c>.
    /// Needs <see cref="SupportsRebuildByIdentity" />. Gates
    /// <see cref="RebuildByIdentityFromSliceIndexCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsRebuildByIdentityFromSliceIndex => false;

    /// <summary>
    /// True in a store where a new version of a projection can take the slice index of the version before it along
    /// (jasperfx#1571): <see cref="IEventDatabase.SupportsCopyingSliceIndex" /> and
    /// <see cref="IEventDatabase.CopySliceIndexAsync" />. Its data outlives the store object, because the suite deploys
    /// the new version as a second store configuration. Needs <see cref="SupportsRebuildByIdentityFromSliceIndex" />.
    /// Gates <see cref="SliceIndexCarryOverCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsCarryingOverSliceIndexes => false;

    /// <summary>
    /// True in a store that rebuilds a whole composite projection by identity (jasperfx#1573): it answers true for
    /// <see cref="IEventStore.SupportsRebuildByIdentityOfComposites" /> and calls <c>EventRange.ReadGuard</c>. Its
    /// <see cref="IComplianceCompositeBuilder" /> implements <c>Options</c> and <c>Add</c>. Needs
    /// <see cref="SupportsRebuildByIdentityFromSliceIndex" />. Gates
    /// <see cref="CompositeRebuildByIdentityCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsRebuildByIdentityOfComposites => false;

    /// <summary>
    /// True in a store that rebuilds one document of a composite's member while the composite runs (jasperfx#1573): it
    /// answers true for <c>IEventStore&lt;,&gt;.SupportsIdentityRebuildInComposites</c>. Its
    /// <see cref="IComplianceCompositeBuilder" /> implements <c>Add</c>. Needs <see cref="SupportsIdentityRebuild" />
    /// and <see cref="SupportsSliceIndexOnCompositeMembers" />. Gates
    /// <see cref="CompositeIdentityRebuildCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsIdentityRebuildInComposites => false;

    /// <summary>
    /// True in a store that can run one projection as several shards, each with a range of the streams
    /// (<see cref="AsyncOptions.ShardCount" />, marten#6005): its loader reads only the streams of a shard whose key is
    /// a <see cref="SliceRange" />, its projection registry has no <c>ShardCountRefusal</c>, and the teardown of a
    /// rebuild removes the progress of every number of shards the projection version had. Gates
    /// <see cref="ShardCountCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsShardCount => false;

    /// <summary>
    /// True in a store that can build a projection a second time beside its live tables and switch to them
    /// (jasperfx#1572): <see cref="IEventStore.SupportsProjectionSwitchovers" /> once
    /// <see cref="ComplianceStoreConfig.ProjectionSwitchovers" /> turned it on, <see cref="IEventStore.ProjectionCopyStorageFor" />,
    /// <c>StoreForCopy</c>, and progression reads without the rows of a copy. Its fixture runs the async daemon. Gates
    /// <see cref="ProjectionSwitchoverCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsProjectionSwitchovers => false;

    /// <summary>
    /// jasperfx#1321: how many rows the queues of a shard's rebuild by identity hold, over the plan of every tenant
    /// and whatever state a row is in, finished ones included if the store keeps them. Only called when
    /// <see cref="SupportsRebuildByIdentity" /> is true.
    /// </summary>
    /// <remarks>
    /// A data seam like <see cref="MakeEventUnreadableAsync" />: the contract has no read for it, because nothing
    /// but a test asks. <see cref="RebuildByIdentityCompliance{TFixture,TOperations,TQuerySession}" /> uses it to
    /// check that abandoning a rebuild leaves no queue behind. Count by the shard's name alone, not by tenant: under
    /// conjoined tenancy one shard has a queue for each tenant.
    /// </remarks>
    public virtual Task<long> CountRebuildQueueRowsAsync(ShardName shard, CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement CountRebuildQueueRowsAsync, so the rebuild by identity compliance facts cannot check that an abandoned rebuild leaves no queue rows.");

    /// <summary>
    /// False in a store whose <c>ArchiveStream()</c> throws. Every product store archives; the in-memory prototyping
    /// store doesn't.
    /// </summary>
    public virtual bool SupportsArchivingStreams => true;

    /// <summary>
    /// True in a store that parks a failing identity of an async projection (marten#6003):
    /// <c>IEventStore&lt;,&gt;.SupportsParkedIdentities</c>, a projection batch that writes and deletes parked rows in its
    /// transaction, the parked-identity reads on <see cref="IEventDatabase" />, dead letters, and everything
    /// <see cref="SupportsIdentityRebuild" /> needs. Gates
    /// <see cref="ParkedIdentityCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsParkedIdentities => false;

    /// <summary>
    /// True when <see cref="MakeEventUnreadableAsync" /> can make a stored event fail to deserialize, so the parked
    /// identity suite can check that an unreadable event parks its stream (marten#6003).
    /// </summary>
    public virtual bool SupportsUnreadableEvents => false;

    /// <summary>
    /// Make the stored event with this sequence fail to deserialize from now on, in the daemon's loader, in the
    /// per-identity rebuild's loader and, since jasperfx#1469, in <c>FetchStreamAsync</c>. Only called when
    /// <see cref="SupportsUnreadableEvents" /> is true.
    /// </summary>
    public virtual Task MakeEventUnreadableAsync(long sequence)
        => throw new NotSupportedException($"{GetType().Name} cannot make a stored event unreadable.");

    /// <summary>
    /// jasperfx#1469: true when <see cref="MakeEventTypeUnknownAsync" /> can rewrite a stored event's type name to one
    /// the store cannot resolve, so <see cref="EventFailureCategoryCompliance{TFixture,TOperations,TQuerySession}" />
    /// can assert <see cref="ComplianceExceptionKind.UnknownEventType" />. Default false, like every seam that
    /// writes underneath the store.
    /// </summary>
    public virtual bool SupportsUnknownEventTypes => false;

    /// <summary>
    /// jasperfx#1469: rewrite the stored event with this sequence so that its event type name (and any CLR type name
    /// the store keeps beside it) names a type the store cannot resolve, as an event appended by a newer deployment
    /// would. Only called when <see cref="SupportsUnknownEventTypes" /> is true.
    /// </summary>
    public virtual Task MakeEventTypeUnknownAsync(long sequence)
        => throw new NotSupportedException($"{GetType().Name} cannot make a stored event's type unknown.");

    /// <summary>
    /// jasperfx#1469: true when the store takes an exclusive lock for <c>FetchForExclusiveWriting</c> and
    /// <c>AppendExclusive</c> that a second session can run into, and
    /// <see cref="OpenSessionThatGivesUpOnLocksQuickly" /> can open that second session, so
    /// <see cref="EventFailureCategoryCompliance{TFixture,TOperations,TQuerySession}" /> can assert
    /// <see cref="ComplianceExceptionKind.StreamLocked" />. Default false.
    /// </summary>
    public virtual bool SupportsStreamLocking => false;

    /// <summary>
    /// jasperfx#1469: a writable session that gives up within a second or so when a stream it asks to lock is
    /// already locked by another session, and reports it as <see cref="ComplianceExceptionKind.StreamLocked" />.
    /// Marten's is a session with a one-second command timeout. Only called when
    /// <see cref="SupportsStreamLocking" /> is true.
    /// </summary>
    public virtual TOperations OpenSessionThatGivesUpOnLocksQuickly()
        => throw new NotSupportedException($"{GetType().Name} cannot open a session that gives up on locks quickly.");

    /// <summary>
    /// True in a store whose registrar implements <see cref="IComplianceStoreRegistrar.SoftDeleted{TDoc}" />, so a
    /// projected document type can be stored soft-deleted (jasperfx#1201).
    /// </summary>
    public virtual bool SupportsSoftDeletedProjectionDocuments => false;

    /// <summary>
    /// Does <see cref="LoadDocumentAsync{T}" /> answer null for a soft-deleted document, as a query does? Default
    /// <b>true</b>. The event store twin of <see cref="DocumentStorageComplianceFixture.LoadExcludesSoftDeletedDocuments" />
    /// (jasperfx#1227).
    /// </summary>
    /// <remarks>
    /// Marten's load by id returns a soft-deleted row. A store like that answers false here and implements
    /// <see cref="IsSoftDeletedAsync{T}" />, so a suite asserts the document came back flagged deleted instead of
    /// asserting null.
    /// </remarks>
    public virtual bool LoadExcludesSoftDeletedDocuments => true;

    /// <summary>
    /// Whether the store's own soft-delete metadata marks the document with this id deleted. Only called when
    /// <see cref="LoadExcludesSoftDeletedDocuments" /> is false (jasperfx#1227), and only for a document the load
    /// returned: a document that loads as null already counts as not live (jasperfx#1232).
    /// </summary>
    public virtual Task<bool> IsSoftDeletedAsync<T>(TQuerySession session, object id, CancellationToken token)
        where T : class
        => throw new NotSupportedException(
            $"{GetType().FullName} answers false for LoadExcludesSoftDeletedDocuments, so it has to implement IsSoftDeletedAsync.");

    /// <summary>
    /// True in a store that implements <see cref="IEventStoreOperations.ArchiveStream(System.Guid)" />, so a
    /// suite other than <see cref="StreamArchivingCompliance{TFixture,TOperations,TQuerySession}" /> can archive a
    /// stream to prove its own reads leave archived events out.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>true</strong>, because every production store archives. Only a store that
    /// throws from <c>ArchiveStream</c>, like the in-memory prototyping store, turns it off.
    /// </remarks>
    public virtual bool SupportsStreamArchiving => true;

    /// <summary>
    /// True in a store whose registrar replays <see cref="ComplianceSubscription.IncludedEventTypes"/>
    /// onto its own subscription registration, so a declared allow list actually reaches the daemon.
    /// Gates the one event-filter fact of
    /// <see cref="SubscriptionCompliance{TFixture,TOperations,TQuerySession}"/>.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong> because the filter has to survive a hop no shared code can
    /// make for it: every product's bare-<c>ISubscription</c> registration wraps the subscription in
    /// its own <c>SubscriptionBase</c>, and the daemon reads filters from the <em>wrapper</em>, which
    /// copies none across. Implementing it is one loop inside the registrar's <c>Subscribe</c> —
    /// replay each type onto the store's own <c>IncludeType</c> — and then this flips.
    /// </remarks>
    public virtual bool SupportsSubscriptionEventFilters => false;

    /// <summary>
    /// jasperfx#1493: true in a store whose registrar replays <see cref="ComplianceSubscription.StartsFromPresent" />
    /// onto its own subscription registration (<c>Options.SubscribeFromPresent()</c>). Gates the from-present facts of
    /// <see cref="ExtendedProgressionCompliance{TFixture,TOperations,TQuerySession}" />, which are also gated on
    /// <see cref="SupportsExtendedProgression" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong> for the same reason as <see cref="SupportsSubscriptionEventFilters" />: the
    /// start position lives on the store's own wrapper, so only the registrar can carry it across.
    /// </remarks>
    public virtual bool SupportsSubscriptionStartFromPresent => false;

    /// <summary>
    /// True in a store that subclasses the shared
    /// <see cref="TestSupport.ProjectionScenario{TOperations,TQuerySession}"/> harness, exposes a
    /// scenario entry point on its own advanced operations, and has implemented the two seam members
    /// below.
    /// </summary>
    /// <remarks>
    /// Defaults to false so a store can enroll
    /// <see cref="ProjectionScenarioCompliance{TFixture,TOperations,TQuerySession}"/> and skip until
    /// the harness is wired up.
    /// </remarks>
    public virtual bool SupportsProjectionScenario => false;

    /// <summary>
    /// Run a projection scenario through the store's <em>own documented entry point</em> — Marten's
    /// and Polecat's <c>Advanced.EventProjectionScenario(configure, token)</c>, Fisher's
    /// <c>Advanced.EventProjectionScenarioAsync</c> — forwarding <paramref name="configure"/> to it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Implement this as a forward, never as a re-implementation. All three products spell the entry
    /// point as construct-the-scenario, invoke the configuration, <c>ExecuteAsync</c>; a fixture that
    /// inlined those three lines would pass the whole suite while the store's advertised entry point
    /// was missing or wired to the wrong store. That route is the thing under test as much as the
    /// harness behind it.
    /// </para>
    /// <para>
    /// The parameter is typed to the shared base rather than the product's subclass, which needs no
    /// adaptation: the product's <c>Action&lt;TheirScenario&gt;</c> is satisfied by a lambda that
    /// hands its argument to this delegate.
    /// </para>
    /// </remarks>
    public virtual Task RunProjectionScenarioAsync(
        Action<TestSupport.ProjectionScenario<TOperations, TQuerySession>> configure, CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement RunProjectionScenarioAsync, so it cannot run the projection scenario compliance suite.");

    /// <summary>
    /// Construct a scenario against the store without running it.
    /// </summary>
    /// <remarks>
    /// Exists for the one fact the run entry point structurally cannot reach: a scenario's steps are
    /// consumed by its first run, so proving a second run fails loudly rather than passing as a
    /// silent no-op needs a handle on the instance, and every product's entry point constructs one
    /// and throws it away. Both Marten's and Polecat's own tests reach for
    /// <c>new ProjectionScenario(theStore)</c> for exactly this.
    /// </remarks>
    public virtual TestSupport.ProjectionScenario<TOperations, TQuerySession> CreateProjectionScenario()
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement CreateProjectionScenario, so it cannot run the projection scenario compliance suite.");


    /// <summary>
    /// The exception type this store throws for a given failure category. Defaults to the matching
    /// exception lifted into <c>JasperFx.Events</c>, so a store that adopted the lifted types — by
    /// throwing them or by subclassing them — needs no override at all.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Virtual with a total default rather than abstract, deliberately: an abstract member would
    /// break every consuming store on the next package bump for the sake of a seam most of them do
    /// not need. Polecat and Fisher subclass the lifted types, so the default answers correctly for
    /// both.
    /// </para>
    /// <para>
    /// The seam exists because a store may legitimately own its exception hierarchy and therefore
    /// be unable to subclass a lifted type. Marten is the concrete case: its
    /// <c>all_exceptions_should_derive_from_MartenException</c> convention test requires every
    /// exception Marten throws to derive from <c>MartenException</c>, and C# has single
    /// inheritance, so a Marten type cannot derive from both that base and the lifted JasperFx
    /// type. Marten keeps its own declarations in <c>Marten.Exceptions</c> and names them here.
    /// That is a store design decision the compliance library has no business overruling.
    /// </para>
    /// <para>
    /// Note what this does <strong>not</strong> loosen. The suites still demand an exception of the
    /// nominated type — the store picks the name, not whether the assertion has teeth. Nor does it
    /// touch the categories that are genuinely shared already: <c>JasperFx.ConcurrencyException</c>
    /// and <see cref="EventStreamUnexpectedMaxEventIdException"/> live in JasperFx, every store
    /// throws them directly, and the suites keep asserting those types outright.
    /// </para>
    /// <para>
    /// Resist the urge to "tidy" a <see cref="ComplianceExceptionKind"/> assertion back to a hard
    /// type. Doing so silently re-imposes a shared hierarchy on stores that have declined it, and
    /// the failure lands on the store rather than here.
    /// </para>
    /// </remarks>
    public virtual Type ExceptionTypeFor(ComplianceExceptionKind kind) =>
        kind switch
        {
            ComplianceExceptionKind.UnknownEventType => typeof(UnknownEventTypeException),
            ComplianceExceptionKind.NonExistentStream => typeof(NonExistentStreamException),
            ComplianceExceptionKind.ExistingStreamIdCollision => typeof(ExistingStreamIdCollisionException),
            ComplianceExceptionKind.EventDeserializationFailure => typeof(EventDeserializationFailureException),
            ComplianceExceptionKind.StreamLocked => typeof(StreamLockedException),
            ComplianceExceptionKind.DefaultTenantUsageDisabled => typeof(DefaultTenantUsageDisabledException),
            ComplianceExceptionKind.ArchivedStream => typeof(ArchivedStreamException),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind,
                $"{GetType().FullName} was asked for an unknown compliance exception category.")
        };

    /// <summary>
    /// True in a store with extended progression tracking (jasperfx#537): <see cref="IEventDatabase" />'s
    /// <c>WriteExtendedProgressionAsync</c> persists a shard's telemetry and failure onto its progression row,
    /// <see cref="IEventDatabase.AllProjectionProgress(System.Threading.CancellationToken)" /> reads them back, the
    /// daemon's tracker feeds the writer, and the fixture implements <see cref="CommitProjectionProgressAsync" />.
    /// Gates <see cref="ExtendedProgressionCompliance{TFixture,TOperations,TQuerySession}" /> (jasperfx#1470).
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>, so a store that has not implemented the seam keeps a green suite. The
    /// suite asks for the feature through <see cref="ComplianceStoreConfig.EnableExtendedProgressionTracking" />,
    /// which a store whose tracking is off by default has to replay.
    /// </remarks>
    public virtual bool SupportsExtendedProgression => false;

    /// <summary>
    /// Commit a projection batch's progression for <paramref name="shard" /> from <paramref name="floor" /> to
    /// <paramref name="ceiling" />, exactly as the daemon's own projection batch writes it: a floor of 0 is the
    /// shard's first commit, and any other floor moves a row that must already be at that floor.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The seam exists because no shared surface commits progression outside a projection batch, and the facts
    /// that use it need a committed position without running a daemon. Use the store's own progression operation,
    /// never a hand-written upsert: the facts check how that operation treats a row the extended progression write
    /// created (marten#6127), and that a first commit over a row another daemon committed still fails.
    /// </para>
    /// <para>
    /// Throw the store's own exception when the row is not at <paramref name="floor" />.
    /// </para>
    /// </remarks>
    public virtual Task CommitProjectionProgressAsync(ShardName shard, long floor, long ceiling,
        CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement CommitProjectionProgressAsync, so it cannot run the progression compliance facts (jasperfx#1470).");

    /// <summary>
    /// True in a store that implements <see cref="IEventStore.PreviewHighWaterAdvanceAsync" /> and
    /// <see cref="IEventStore.AdvanceHighWaterMarkToLatestAsync" /> (jasperfx#1031) over one store-global mark per
    /// database, and whose fixture implements <see cref="DeleteStreamEventRowsAsync" /> and
    /// <see cref="WriteHighWaterMarkAsync" />. Gates
    /// <see cref="HighWaterAdvanceCompliance{TFixture,TOperations,TQuerySession}" /> (jasperfx#1470).
    /// </summary>
    /// <remarks>Defaults to <strong>false</strong>; the two <see cref="IEventStore" /> members throw by default.</remarks>
    public virtual bool SupportsHighWaterAdvance => false;

    /// <summary>
    /// Delete every committed event row of a stream behind the store's back, leaving the sequence numbers those
    /// events took unused, as a rolled back append does. Only called when <see cref="SupportsHighWaterAdvance" />
    /// or <see cref="SupportsReadYourWrites" /> is true.
    /// </summary>
    /// <remarks>
    /// A data seam like <see cref="MakeEventUnreadableAsync" />: no shared surface can make a hole in the event
    /// sequence. Delete the event rows only; whether the stream row stays does not matter to the facts.
    /// </remarks>
    public virtual Task DeleteStreamEventRowsAsync(Guid streamId, CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteStreamEventRowsAsync, so it cannot leave a hole in the event sequence.");

    /// <summary>
    /// Write the database's stored high water mark (the <see cref="Projections.ShardState.HighWaterMark" />
    /// progression row) as <paramref name="mark" />, inserting the row if it is missing. Only called when
    /// <see cref="SupportsHighWaterAdvance" /> is true.
    /// </summary>
    /// <remarks>
    /// The facts set the mark below the committed ceiling, and also above it, without running a high water
    /// detector, so this is a plain data write.
    /// </remarks>
    public virtual Task WriteHighWaterMarkAsync(long mark, CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement WriteHighWaterMarkAsync, so it cannot run the high water advance compliance facts.");

    /// <summary>
    /// True in a store whose sessions report <see cref="IStorageOperations.LastAppendedPosition" /> after a
    /// commit (marten#6004), and whose fixture implements <see cref="CommitProjectionProgressAsync" /> and
    /// <see cref="DeleteStreamEventRowsAsync" />. Gates
    /// <see cref="ReadYourWritesCompliance{TFixture,TOperations,TQuerySession}" /> (jasperfx#1470).
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>. <see cref="IEventStore.WaitForProjectionsAsync(EventStorePosition, System.Collections.Generic.IReadOnlyList{Type}, TimeSpan, CancellationToken)" />
    /// is shared code, so what the suite checks is what a store feeds it: the position, the progression rows,
    /// the pause recorded on them, and the database tracker.
    /// </remarks>
    public virtual bool SupportsReadYourWrites => false;

    /// <summary>
    /// True in a store whose async daemon builds a projection batch again through the store's daemon batch pipeline
    /// after a transient failure (jasperfx#1256), and whose fixture implements
    /// <see cref="CreateTransientBatchBuildException" /> and <see cref="DaemonBatchRetryAttempts" />. Gates
    /// <see cref="TransientBatchBuildCompliance{TFixture,TOperations,TQuerySession}" /> (jasperfx#1482).
    /// </summary>
    /// <remarks>Defaults to <strong>false</strong>.</remarks>
    public virtual bool SupportsTransientBatchRetry => false;

    /// <summary>
    /// A new instance of the exception the store's driver throws for a fault expected to clear on its own: an
    /// exhausted connection pool on Marten (<c>NpgsqlException</c> over a <see cref="TimeoutException" />), a busy
    /// database on Fisher (<c>SqliteException</c>, SQLITE_BUSY). The suite throws it from a projection's
    /// <c>Apply()</c>, so it must be one the store's projection code rethrows to the daemon unwrapped, and one the
    /// store's default daemon batch pipeline retries. Only called when <see cref="SupportsTransientBatchRetry" /> is
    /// true.
    /// </summary>
    public virtual Exception CreateTransientBatchBuildException()
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement CreateTransientBatchBuildException, so it cannot run the transient batch build compliance facts (jasperfx#1482).");

    /// <summary>
    /// How many times the store's <em>default</em> daemon batch pipeline builds a batch again before the shard pauses:
    /// 3 on Marten, 5 on Fisher. A batch that keeps failing is built <c>1 + DaemonBatchRetryAttempts</c> times. Only
    /// read when <see cref="SupportsTransientBatchRetry" /> is true.
    /// </summary>
    public virtual int DaemonBatchRetryAttempts
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DaemonBatchRetryAttempts, so it cannot run the transient batch build compliance facts (jasperfx#1482).");

    /// <summary>
    /// jasperfx#1493: true in a store whose fixture implements <see cref="CreatePermanentDatabaseException" />, and
    /// whose daemon treats that native database error from projection code as the event's apply failure: not
    /// transient, not built again, and never dead-lettered (jasperfx#1064), because a broken statement is not the
    /// event's fault. Gates the permanent database error facts of
    /// <see cref="TransientBatchBuildCompliance{TFixture,TOperations,TQuerySession}" />, which are also gated on
    /// <see cref="SupportsTransientBatchRetry" />.
    /// </summary>
    /// <remarks>Defaults to <strong>false</strong>.</remarks>
    public virtual bool SupportsPermanentDatabaseErrors => false;

    /// <summary>
    /// jasperfx#1493: a new instance of the exception the store's driver throws for a fault that will not clear on its
    /// own, such as a statement naming a column that does not exist: a <c>PostgresException</c> with SQLSTATE 42703 on
    /// Marten, a <c>SqlException</c> on Polecat (which has no public constructor, so a fixture may run a failing
    /// statement and return what it caught), a <c>SqliteException</c> on Fisher. The suite throws it from a projection's
    /// <c>Apply()</c>. Only called when <see cref="SupportsPermanentDatabaseErrors" /> is true.
    /// </summary>
    public virtual Exception CreatePermanentDatabaseException()
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement CreatePermanentDatabaseException, so it cannot run the permanent database error compliance facts (jasperfx#1493).");

    public virtual ValueTask InitializeAsync() => default;

    public virtual ValueTask DisposeAsync() => default;
}
