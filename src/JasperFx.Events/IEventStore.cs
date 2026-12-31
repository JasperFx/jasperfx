using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using JasperFx.Descriptors;
using JasperFx.Events.Daemon;
using JasperFx.Events.Daemon.HighWater;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Switchovers;
using Microsoft.Extensions.Logging;
using Polly;

namespace JasperFx.Events;

public record EventStoreIdentity(string Name, string Type)
{
    public override string ToString()
    {
        return $"{Name}:{Type}";
    }
}

public interface IEventStore
{
    Task<EventStoreUsage?> TryCreateUsage(CancellationToken token);
    Uri Subject { get; }

    ValueTask<IProjectionDaemon> BuildProjectionDaemonAsync(
        string? tenantIdOrDatabaseIdentifier = null,
        ILogger? logger = null);
    
    ValueTask<IProjectionDaemon> BuildProjectionDaemonAsync(DatabaseId id);

    Meter Meter { get; }
    
    ActivitySource ActivitySource { get; }

    string MetricsPrefix { get; }
    
    DatabaseCardinality DatabaseCardinality { get; }
    bool HasMultipleTenants { get; }

    /// <summary>
    /// True when this store provisions event storage: it registers any event type, or any projection or
    /// subscription. False for a document-only store, which never has event tables, progression rows or
    /// dead letters. See jasperfx#914.
    /// </summary>
    /// <remarks>
    /// Lets a caller that enumerates every registered <see cref="IEventStore" /> — a monitoring console
    /// polling progression — leave a document-only store out of the sweep instead of querying it on
    /// every interval and treating "nothing to report" as ambiguous with "could not read". Defaults to
    /// true so a store that has not implemented it keeps today's behavior. <see cref="RegisteredShardNames" />
    /// is NOT a substitute: a store with event types and no projections has an empty shard list and real
    /// event storage.
    /// </remarks>
    bool HasEventStore => true;

    /// <summary>
    /// The aggregate types this store knows about right now (jasperfx#1282): the aggregates of its registered
    /// projections and snapshots, its registered live aggregations, the self-aggregating types whose
    /// source-generated evolvers it discovered, and any other type it has built a live aggregator for so far.
    /// Each type once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The list a store-agnostic consumer enumerates types from, where <see cref="IEventRegistry.AggregateTypeFor" />
    /// only resolves one alias at a time. Stores answer it from <c>ProjectionGraph.AllAggregateTypes()</c>.
    /// </para>
    /// <para>
    /// Not the types found on stored streams: a stream can be tagged with a type this deployment never
    /// registers, or with one written by another service. <see cref="IEventDatabase.FetchAggregateStreamStatsAsync" />
    /// reports what is stored, unresolved aliases included. A type only aggregated live can also join this list
    /// later, the first time it is aggregated.
    /// </para>
    /// <para>
    /// The default throws <see cref="NotSupportedException" /> naming the implementing type, rather than
    /// answering an empty list that reads as "no aggregates".
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">From the default implementation, on a store that has not implemented this.</exception>
    IReadOnlyList<Type> RegisteredAggregateTypes()
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventStore)}.{nameof(RegisteredAggregateTypes)} (jasperfx#1282).");

    /// <summary>
    ///     jasperfx#1575 / marten#6006: the definition of every projection registered with this store, as this
    ///     build of the application has it: structure read from types and signatures, code from the hashes the
    ///     source generator emitted. By name and version. Subscriptions and live aggregations have none.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     It touches no database, and nothing is computed until it is called, so a store that does not track
    ///     definitions pays nothing. The check that runs in CI (<c>projections definitions</c>) is built on it.
    ///     </para>
    ///     <para>
    ///     A store built on <see cref="IEventStore{TOperations,TQuerySession}" /> answers from its async shards
    ///     without changing anything. A store that also has inline projections overrides this with
    ///     <see cref="ProjectionGraph{TProjection,TOperations,TQuerySession}.ProjectionDefinitions" />, which
    ///     lists every registered projection.
    ///     </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">From the default implementation, on a store that implements only this interface.</exception>
    IReadOnlyList<Projections.Definitions.ProjectionDefinition> ProjectionDefinitions()
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventStore)}.{nameof(ProjectionDefinitions)} (jasperfx#1575).");

    /// <summary>
    ///     marten#5247: for every composite projection registered with this store, which of its members could keep their
    ///     documents under a new version of it, and why the others couldn't. The build is compared with
    ///     <paramref name="earlier" />, the definitions of a lock file for example, so it can be read before the build is
    ///     deployed. A composite without an earlier definition has no report.
    /// </summary>
    /// <remarks>
    ///     It only reports, and touches no database: a new version of a composite still rebuilds every member. A store
    ///     built on <see cref="IEventStore{TOperations,TQuerySession}" /> answers without changing anything. One that keeps
    ///     the documents of some members anywhere but in tables of its own overrides this, to say so.
    /// </remarks>
    /// <param name="earlier">Definitions of this store's projections at earlier versions.</param>
    /// <exception cref="NotSupportedException">From the default implementation, on a store that implements only this interface.</exception>
    IReadOnlyList<Projections.Definitions.CompositeKeepReport> CompositeKeepReports(
        IEnumerable<Projections.Definitions.ProjectionDefinition> earlier)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventStore)}.{nameof(CompositeKeepReports)} (marten#5247).");

    /// <summary>
    ///     marten#5247: the same reports as <see cref="CompositeKeepReports" />, against what each database of the store has
    ///     recorded for the versions it ran before.
    /// </summary>
    /// <param name="databaseIdentifier">
    ///     One database, as <see cref="IEventDatabase.Identifier" />, or null for every database of the store.
    /// </param>
    /// <param name="token">Cancels the reads.</param>
    /// <remarks>It reads the recorded definitions and writes nothing.</remarks>
    /// <exception cref="NotSupportedException">
    ///     From the default implementation, on a store that does not track projection definitions, or has the
    ///     tracking turned off.
    /// </exception>
    Task<IReadOnlyList<Projections.Definitions.CompositeKeepReport>> CompositeKeepReportsAsync(string? databaseIdentifier,
        CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not track projection definitions, so there is no earlier definition to compare with. Compare with a lock file instead (marten#5247).");

    /// <summary>
    ///     marten#6006: for a store that tracks projection definitions, take the definition a projection runs
    ///     under now as the one its documents were built under. It ends the "mixed" state that a change without
    ///     a version bump leaves, without a rebuild: the caller says that the documents are right as they are.
    ///     <c>projections definitions --accept</c> calls it.
    /// </summary>
    /// <param name="projectionName">The projection, by its registered name.</param>
    /// <param name="databaseIdentifier">
    ///     The database to accept it in, as <see cref="IEventDatabase.Identifier" />, or null for every database
    ///     of the store.
    /// </param>
    /// <param name="token">Cancels the write.</param>
    /// <remarks>
    ///     Unlike <see cref="ProjectionDefinitions" /> this writes to a database. A finished rebuild does the
    ///     same by itself, through <see cref="IEventStore{TOperations,TQuerySession}.AfterProjectionRebuiltAsync" />.
    /// </remarks>
    /// <exception cref="NotSupportedException">
    ///     From the default implementation, on a store that does not track projection definitions, or has the
    ///     tracking turned off.
    /// </exception>
    Task AcceptProjectionDefinitionAsync(string projectionName, string? databaseIdentifier, CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not track projection definitions, so there is nothing to accept for projection '{projectionName}' (marten#6006).");

    /// <summary>
    ///     jasperfx#1569: does this store record the definitions of its projections in its databases, so that
    ///     <see cref="FetchRecordedProjectionDefinitionsAsync" /> has something to read? Cheap, and touches no database:
    ///     a monitoring tool asks it first, and shows a store that answers false as "not tracked".
    /// </summary>
    bool TracksProjectionDefinitions => false;

    /// <summary>
    ///     jasperfx#1569: does this store let the members of the named composite projection that didn't change keep their
    ///     documents when the composite gets a new version? False for a store that rebuilds every member with its
    ///     composite. Decides <see cref="Projections.Definitions.MemberDocuments.Kept" />.
    /// </summary>
    /// <param name="compositeName">The composite projection, by its registered name.</param>
    bool KeepsUnchangedMembersOf(string compositeName) => false;

    /// <summary>
    ///     jasperfx#1569: what each database of the store has recorded about the definitions of its projections, with the
    ///     mixed state of each and, for a composite, what became of each member's documents. For a monitoring tool that
    ///     doesn't know the store. It reads and writes nothing else.
    /// </summary>
    /// <param name="databaseIdentifier">
    ///     One database, as <see cref="IEventDatabase.Identifier" />, or null for every database of the store.
    /// </param>
    /// <param name="token">Cancels the reads.</param>
    /// <remarks>Ask <see cref="TracksProjectionDefinitions" /> first.</remarks>
    /// <exception cref="NotSupportedException">On a store whose <see cref="TracksProjectionDefinitions" /> is false.</exception>
    /// <exception cref="ArgumentException">No database of the store has that identifier.</exception>
    async Task<IReadOnlyList<Projections.Definitions.DatabaseProjectionDefinitions>> FetchRecordedProjectionDefinitionsAsync(
        string? databaseIdentifier, CancellationToken token)
    {
        if (!TracksProjectionDefinitions)
        {
            throw new NotSupportedException(
                $"{GetType().FullName} does not track projection definitions. Ask {nameof(TracksProjectionDefinitions)} first (jasperfx#1569).");
        }

        var registered = ProjectionDefinitions()
            .Select(x => new Projections.Definitions.ProjectionDefinitionKey(x.Name, x.Version)).Distinct().ToArray();

        var results = new List<Projections.Definitions.DatabaseProjectionDefinitions>();
        foreach (var database in await databasesNamedAsync(databaseIdentifier).ConfigureAwait(false))
        {
            var rows = Projections.Definitions.RecordedProjectionDefinition.WithMembers(
                await database.ReadRecordedProjectionDefinitionsAsync(token).ConfigureAwait(false), KeepsUnchangedMembersOf);

            var notRecorded = registered.Where(key => !rows.Any(x => x.Name == key.Name && x.Version == key.Version))
                .ToArray();
            results.Add(new Projections.Definitions.DatabaseProjectionDefinitions(database.Identifier, rows, notRecorded));
        }

        return results;
    }

    /// <summary>
    ///     jasperfx#1569: every rebuild by identity in the store's databases that started and did not finish, abandoned
    ///     ones included: projection, version, tenant, how it finds identities, and how far it is. For a monitoring tool
    ///     that doesn't know the store. It only reads.
    /// </summary>
    /// <param name="databaseIdentifier">
    ///     One database, as <see cref="IEventDatabase.Identifier" />, or null for every database of the store.
    /// </param>
    /// <param name="token">Cancels the reads.</param>
    /// <remarks>Ask <see cref="SupportsRebuildByIdentity" /> first.</remarks>
    /// <exception cref="NotSupportedException">On a store whose <see cref="SupportsRebuildByIdentity" /> is false.</exception>
    /// <exception cref="ArgumentException">No database of the store has that identifier.</exception>
    async Task<IReadOnlyList<Daemon.UnfinishedRebuildByIdentity>> FetchUnfinishedRebuildsByIdentityAsync(
        string? databaseIdentifier, CancellationToken token)
    {
        if (!SupportsRebuildByIdentity)
        {
            throw new NotSupportedException(
                $"{GetType().FullName} does not rebuild projections by identity. Ask {nameof(SupportsRebuildByIdentity)} first (jasperfx#1569).");
        }

        var results = new List<Daemon.UnfinishedRebuildByIdentity>();
        foreach (var database in await databasesNamedAsync(databaseIdentifier).ConfigureAwait(false))
        {
            foreach (var status in await database.ReadUnfinishedRebuildsByIdentityAsync(token).ConfigureAwait(false))
            {
                var (identitySource, composite) = DescribeRebuiltProjection(status.Shard.Name);
                results.Add(new Daemon.UnfinishedRebuildByIdentity(database.Identifier, status.Shard.Name,
                    status.Shard.Version, status.Shard.TenantId, composite, identitySource, status));
            }
        }

        return results;
    }

    /// <summary>
    ///     jasperfx#1569: for <see cref="FetchUnfinishedRebuildsByIdentityAsync" />, how the registered projection of that
    ///     name finds its identities, and the composite it is a member of. Nulls when the store can't tell.
    /// </summary>
    (IdentityAccessClass? IdentitySource, string? CompositeName) DescribeRebuiltProjection(string projectionName)
        => (null, null);

    private async Task<IReadOnlyList<IEventDatabase>> databasesNamedAsync(string? databaseIdentifier)
    {
        var databases = await AllDatabases().ConfigureAwait(false);
        if (databaseIdentifier == null) return databases;

        var named = databases.Where(x => x.Identifier == databaseIdentifier).ToArray();
        return named.Length > 0
            ? named
            : throw new ArgumentException(
                $"No database of this store is named '{databaseIdentifier}'. Its databases are {string.Join(", ", databases.Select(x => x.Identifier))}.",
                nameof(databaseIdentifier));
    }

    /// <summary>
    ///     jasperfx#420 — the configured default cap on how many projection rebuild cells may run
    ///     concurrently within a single database during a rebuild operation. <c>null</c> means
    ///     "unbounded" to JasperFx.Events, which is store-agnostic and has no notion of a connection
    ///     pool. Concrete stores SHOULD override this to consult the
    ///     <see cref="Daemon.DaemonSettings.MaxConcurrentRebuildsPerDatabase" /> knob and fall back to
    ///     a derived default (Marten/Polecat derive it from the Npgsql connection pool size —
    ///     <c>max(1, poolSize / 8)</c>). The <c>projections rebuild --max-concurrent</c> CLI flag
    ///     overrides this per operation; see
    ///     <see cref="CommandLine.ProjectionInput.ResolveMaxDegreeOfParallelism" />.
    /// </summary>
    int? MaxConcurrentRebuildsPerDatabase => null;

    /// <summary>
    ///     jasperfx#1321: can this store rebuild a projection one identity at a time
    ///     (<see cref="Projections.RebuildStrategy.ByIdentity" />)? A store that answers true implements
    ///     <see cref="RebuildByIdentitySourceFor" />, <see cref="IEventDatabase.ReadRebuildByIdentityStatusAsync" /> and
    ///     <see cref="DefaultRebuildStrategy" />, writes no progression for an <see cref="EventRange" /> whose
    ///     <see cref="EventRange.WritesProgression" /> is false, and its projection storage implements
    ///     <see cref="IProjectionStorage{TDoc,TId}.HardDeleteById" />.
    /// </summary>
    bool SupportsRebuildByIdentity => false;

    /// <summary>
    ///     jasperfx#1570: can this store rebuild by identity a projection that finds one identity's events this way?
    ///     The default is <see cref="SupportsRebuildByIdentity" /> for identities that are streams
    ///     (<see cref="Projections.IdentityAccessClass.SingleStream" /> and
    ///     <see cref="Projections.IdentityAccessClass.Stream" />), and false for everything else. A store whose
    ///     <see cref="RebuildByIdentitySourceFor" /> also queues tag values answers true for
    ///     <see cref="Projections.IdentityAccessClass.Tag" />. A projection whose class the store doesn't support is
    ///     rebuilt by sequence, with the reason on <see cref="Projections.RebuildStrategyDecision.Reason" />. A store that
    ///     answers true for <see cref="Projections.IdentityAccessClass.SliceIndex" /> (jasperfx#1571) queues the
    ///     identities its slice index lists, reads <see cref="Projections.IdentityEventSource.MissingFromSliceIndex" />,
    ///     and implements <c>TeardownKeepingSliceIndexAsync</c>.
    /// </summary>
    bool SupportsRebuildByIdentityFor(IdentityAccessClass access)
        => SupportsRebuildByIdentity && access is IdentityAccessClass.SingleStream or IdentityAccessClass.Stream;

    /// <summary>
    ///     jasperfx#1573: can this store rebuild a whole composite projection by identity? Its
    ///     <see cref="RebuildByIdentitySourceFor" /> then implements the composite part of
    ///     <see cref="Daemon.IRebuildByIdentitySource" />. False by default, which rebuilds every composite by sequence.
    /// </summary>
    bool SupportsRebuildByIdentityOfComposites => false;

    /// <summary>
    ///     jasperfx#1321: the strategy of a projection that sets none. A store that supports rebuilding by identity
    ///     returns its <see cref="Daemon.DaemonSettings.DefaultRebuildStrategy" />.
    /// </summary>
    RebuildStrategy DefaultRebuildStrategy => RebuildStrategy.BySequence;

    /// <summary>
    ///     jasperfx#1321: the plan and queue storage of rebuilds by identity in <paramref name="database" />, and the
    ///     reads behind it. One source for every class of <see cref="SupportsRebuildByIdentityFor" />: the plans and
    ///     queues are the same for all, and <see cref="IRebuildByIdentitySource.PrepareAsync" /> and
    ///     <see cref="IRebuildByIdentitySource.LoadEventsAsync" /> are told the class by
    ///     <see cref="RebuildByIdentityRequest.IdentityAccess" />.
    /// </summary>
    IRebuildByIdentitySource RebuildByIdentitySourceFor(IEventDatabase database)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not rebuild projections by identity (jasperfx#1321).");

    /// <summary>
    ///     When true, a node-distributed async daemon (e.g. Wolverine-managed event-subscription
    ///     distribution) must fan out one subscription agent per (shard, tenant) rather than a single
    ///     store-global agent per (shard, database). Required for stores where multiple tenants are
    ///     co-located in one database and each tenant draws its own event sequence (sharded databases +
    ///     per-tenant event partitioning): a single store-global high-water cannot track tenants whose
    ///     independent sequences overlap, so a lagging tenant's later appends would fall below it and be
    ///     skipped. Default false (one agent per shard×database) — correct for store-global, single-database
    ///     per-tenant partitioning, and database-per-tenant stores. See jasperfx/wolverine#3280.
    /// </summary>
    bool DistributesAgentsPerTenant => false;

    /// <summary>
    ///     Whether extended progression tracking is enabled for this store — the store-level opt-in that
    ///     creates the extended progression columns (heartbeat, agent_status, pause_reason,
    ///     running_on_node) and, as of jasperfx#537, gates the daemon's write path onto them: when true,
    ///     the async daemon subscribes an <see cref="Daemon.ExtendedProgressionWriter" /> publication of
    ///     agent status transitions and heartbeat ticks through
    ///     <see cref="IEventDatabase.WriteExtendedProgressionAsync" />. Concrete stores override this to
    ///     reflect their own opt-in flag (Marten's <c>EnableExtendedProgressionTracking</c> /
    ///     <see cref="IEventStoreInstrumentation.ExtendedProgressionEnabled" />); the default is false so
    ///     nothing changes for stores that have not opted in. Read live per publication, so a runtime
    ///     flip is honored.
    /// </summary>
    bool ExtendedProgressionEnabled => false;

    /// <summary>
    ///     Resolve every <see cref="IEventDatabase" /> backing this event store, store-agnostically.
    ///     This is the store-neutral counterpart to Marten's <c>IMartenStorage.AllDatabases()</c> — it lets
    ///     monitoring/tooling code (e.g. CritterWatch) obtain an <see cref="IEventDatabase" /> to call the read
    ///     abstractions (<c>AllProjectionProgress</c>, <c>FetchDeadLetterCountsAsync</c>, <c>CountDeadLetterEventsAsync</c>)
    ///     without referencing concrete store types. The default implementation returns an empty array as a
    ///     stand-in; event stores should override this to return their real databases. See jasperfx#387.
    /// </summary>
    ValueTask<IReadOnlyList<IEventDatabase>> AllDatabases()
        => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([]);

    /// <summary>
    ///     JasperFx/wolverine#5002 — just the database half of <see cref="TryCreateUsage" />: the databases this
    ///     store uses, with each one's server, database name and tenant ids, and nothing else.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     <see cref="TryCreateUsage" /> also reads the event store's highest sequence and describes every
    ///     projection, subscription, event type and tag type. Wolverine's agent assignment needs only the
    ///     database topology, and it asks for it on every leader heartbeat for every store, so the rest is a
    ///     database round trip per store per heartbeat for data that is thrown away.
    ///     </para>
    ///     <para>
    ///     The default falls back to <see cref="TryCreateUsage" /> and returns its <see cref="EventStoreUsage.Database" />,
    ///     so every existing store answers correctly with no change. Marten, Polecat and Fisher should override it to
    ///     describe their tenancy directly (their tenancies already implement
    ///     <see cref="IDatabaseUser.DescribeDatabasesAsync" />). Returns null when <see cref="TryCreateUsage" />
    ///     would.
    ///     </para>
    /// </remarks>
    /// <param name="token">Cancellation token.</param>
    async Task<DatabaseUsage?> TryDescribeDatabasesAsync(CancellationToken token)
    {
        var usage = await TryCreateUsage(token).ConfigureAwait(false);
        return usage?.Database;
    }

    /// <summary>
    ///     jasperfx#1005 — the event database holding <paramref name="tenantId" />'s events, store-agnostically:
    ///     the counterpart to Marten's <c>Storage.FindOrCreateDatabase(tenantId)</c>, which Polecat and Fisher have
    ///     no equivalent of. Lets tooling (Bobcat waiting on one tenant's async daemons, the correlation query
    ///     behind JasperFx/wolverine#4939) reach one tenant's database instead of every database.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     Returns null when the store cannot say, and callers fall back to <see cref="AllDatabases" />. The
    ///     default answers only the case it can answer safely: a store whose <see cref="DatabaseCardinality" /> is
    ///     <see cref="DatabaseCardinality.Single" /> keeps every tenant in its one database, so the
    ///     default returns that database when <see cref="AllDatabases" /> reports exactly one. Everything else gets
    ///     null.
    ///     </para>
    ///     <para>
    ///     Marten, Polecat and Fisher should override this to resolve the tenant through their own tenancy,
    ///     including database-per-tenant stores. A lookup, not a provisioning call: an override should not create
    ///     a database for an unknown tenant, and should return null for one rather than throw.
    ///     </para>
    /// </remarks>
    /// <param name="tenantId">The tenant whose database to find.</param>
    /// <param name="token">Cancellation token.</param>
    async ValueTask<IEventDatabase?> FindDatabaseForTenantAsync(string tenantId, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(tenantId);

        if (DatabaseCardinality != DatabaseCardinality.Single) return null;

        var databases = await AllDatabases().ConfigureAwait(false);
        return databases.Count == 1 ? databases[0] : null;
    }

    /// <summary>
    ///     jasperfx#815 — the names of every projection/subscription shard registered with this store,
    ///     store-agnostically. This is the non-generic counterpart to
    ///     <see cref="IEventStore{TOperations,TQuerySession}.AllShards" />, which can only be reached by
    ///     naming a closed generic (<c>IEventStore&lt;IDocumentOperations, IQuerySession&gt;</c> for Marten,
    ///     the Polecat/Fisher equivalents otherwise) and is therefore unreachable from a consumer that ships
    ///     one assembly against all three stores — CritterWatch's <c>Wolverine.CritterWatch</c>, for one.
    ///     It supplies the "expected" side of the expected-versus-observed correlation that
    ///     <see cref="IEventDatabase.FetchProjectionLagAsync(IReadOnlyList{ShardName},CancellationToken)" />
    ///     performs against one database's progression rows, which is what distinguishes "registered here,
    ///     never started here" (<see cref="ProjectionLag.HasProgressionRow" /> false) from "at zero".
    ///     <para>
    ///     This is a registry read, not a tenancy-resolving one, so unlike
    ///     <see cref="GetProjectionStatusesAsync(CancellationToken)" /> it answers on a database-per-tenant
    ///     store. The generic interface implements it from <c>AllShards()</c>, so every existing store
    ///     satisfies it with no change; the default here throws rather than returning an empty list, because
    ///     an empty registry is a meaningful answer that would latch a readiness probe green.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     These are the shards a daemon can <em>start</em>, and consumers build agents from them — Wolverine's
    ///     event-subscription agents among them (GH-5002). A composite projection is one shard here: its members
    ///     run inside it and cannot be started on their own, so they are not listed, although each writes a
    ///     progression row of its own. <see cref="RegisteredShardNames(bool)" /> lists them too. (JasperFx
    ///     2.95.0 listed them here, which made Wolverine create an agent per member that the daemon refused as
    ///     an unknown shard; 2.95.1 restored this answer and moved the members behind the overload.)
    ///     <para>
    ///     marten#6420: a version registered with <see cref="AsyncOptions.StartWhenReleased" /> is left out until it
    ///     is released, because a daemon does not start it. Call <see cref="Projections.ProjectionRollouts.RefreshAsync" />
    ///     on <see cref="ProjectionRollouts" /> first to see releases made by another process.
    ///     <see cref="RegisteredShardNames(bool)" /> with true lists held versions as well.
    ///     </para>
    /// </remarks>
    IReadOnlyList<ShardName> RegisteredShardNames()
        => throw new NotSupportedException(
            "RegisteredShardNames is not implemented on this IEventStore. Use an event store (Marten, Polecat, or Fisher) that registers projection shards.");

    /// <summary>
    ///     jasperfx#1080 — <see cref="RegisteredShardNames()" />, optionally followed by each composite
    ///     projection's constituent shards: the names its members' progression rows carry, tagged with
    ///     <see cref="ShardName.CompositeParentName" /> and <see cref="ShardName.StageNumber" />. This is the
    ///     list a monitor needs to account for every progression row; it is NOT a list of startable shards.
    /// </summary>
    /// <param name="includeCompositeMembers">
    ///     True to list everything that is registered: each composite's members after it, and the versions that are
    ///     held (marten#6420). False is exactly <see cref="RegisteredShardNames()" />.
    /// </param>
    /// <exception cref="NotSupportedException">
    ///     From the default implementation, for <paramref name="includeCompositeMembers" /> true on a store that
    ///     implements only the non-generic interface.
    /// </exception>
    IReadOnlyList<ShardName> RegisteredShardNames(bool includeCompositeMembers)
        => includeCompositeMembers
            ? throw new NotSupportedException(
                $"{GetType().FullName} does not implement {nameof(IEventStore)}.{nameof(RegisteredShardNames)}(includeCompositeMembers: true), which was added in JasperFx 2.95.1.")
            : RegisteredShardNames();

    /// <summary>
    ///     marten#6420: release the projection versions that were registered with
    ///     <see cref="AsyncOptions.StartWhenReleased" />, and see which are still held. Null on an event store that
    ///     cannot store rollouts; its projection graph refuses such a version at startup.
    /// </summary>
    ProjectionRollouts? ProjectionRollouts => null;

    /// <summary>
    ///     jasperfx#1572: can this store build a second set of a projection's tables beside the live ones and switch to
    ///     it? False unless the store implements it and the application turned it on. Then a daemon asks
    ///     <see cref="ProjectionCopyStorageFor" /> on a timer (<see cref="SwitchoverPolling" />).
    /// </summary>
    bool SupportsProjectionSwitchovers => false;

    /// <summary>
    ///     jasperfx#1572: what the switchovers of one database are stored with. Only with <see cref="SupportsProjectionSwitchovers" />. Applications use
    ///     <see cref="ProjectionSwitchoversExtensions.ProjectionSwitchovers" />.
    /// </summary>
    IProjectionCopyStorage ProjectionCopyStorageFor(IEventDatabase database)
        => throw new NotSupportedException(
            $"{GetType().FullName} has no projection switchovers (jasperfx#1572).");

    /// <summary>
    ///     jasperfx#1572: what a switchover gets when whoever starts it says nothing else.
    /// </summary>
    SwitchoverOptions DefaultSwitchoverOptions => new();

    /// <summary>
    ///     How far behind every registered projection/subscription cell is, on every database of this store:
    ///     <see cref="IEventDatabase.FetchProjectionLagAsync(IReadOnlyList{ShardName},CancellationToken)" /> run
    ///     against each of <see cref="AllDatabases" /> with the registry of
    ///     <see cref="RegisteredShardNames(bool)" />, concatenated in database order. Each cell carries its
    ///     <see cref="ProjectionLag.DatabaseIdentifier" />, and under per-tenant event partitioning its tenant
    ///     and that tenant's own high-water mark, so the answer stays attributable on a sharded store.
    ///     <para>
    ///     Databases are read one after the other, one <c>AllProjectionProgress</c> round trip per database, so
    ///     a store with 512 databases makes 512 round trips. One unreachable database fails the whole call. For
    ///     parallel reads or a partial answer, loop over <see cref="AllDatabases" /> and call
    ///     <see cref="IEventDatabase.FetchProjectionLagAsync(IReadOnlyList{ShardName},CancellationToken)" />
    ///     yourself.
    ///     </para>
    ///     <para>
    ///     Marten's, Polecat's and Fisher's document stores do not derive from <see cref="IEventStore" />, so
    ///     reach this through <see cref="IEventStore" /> from the container or a cast:
    ///     <c>var lags = await ((IEventStore)store).FetchProjectionLagAsync(token);</c>
    ///     </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     The store reports no databases. An empty list would read as "nothing is behind". A dynamic
    ///     database-per-tenant store with no tenants added yet reports none too, so this throws on a brand-new
    ///     environment.
    /// </exception>
    async Task<IReadOnlyList<ProjectionLag>> FetchProjectionLagAsync(CancellationToken token = default)
    {
        var registered = RegisteredShardNames(includeCompositeMembers: true);
        var databases = await AllDatabases().ConfigureAwait(false);
        if (databases.Count == 0)
        {
            throw new InvalidOperationException(
                $"{GetType().FullName} reports no databases, so the lag of its projections cannot be read.");
        }

        var lags = new List<ProjectionLag>();
        foreach (var database in databases)
        {
            lags.AddRange(await database.FetchProjectionLagAsync(registered, token).ConfigureAwait(false));
        }

        return lags;
    }

    /// <summary>
    ///     <see cref="FetchProjectionLagAsync(CancellationToken)" />, narrowed to the cells addressed by
    ///     <paramref name="name" /> as
    ///     <see cref="IEventDatabase.FetchProjectionLagAsync(IReadOnlyList{ShardName},ShardName,CancellationToken)" />
    ///     narrows them. A tenant-qualified name reads only that tenant's database when
    ///     <see cref="FindDatabaseForTenantAsync" /> can say which one it is, and every database otherwise.
    ///     <para>
    ///     When the tenant's database keeps the projection's cells without a tenant (database per tenant
    ///     without per-tenant event partitioning), those untenanted cells are the tenant's answer. The reads
    ///     are sequential and fail the same way as <see cref="FetchProjectionLagAsync(CancellationToken)" />.
    ///     </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     The store reports no databases, including a dynamic database-per-tenant store with no tenants added
    ///     yet. An empty list would read as "nothing is behind".
    /// </exception>
    async Task<IReadOnlyList<ProjectionLag>> FetchProjectionLagAsync(ShardName name, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (name.TenantId != null)
        {
            var database = await FindDatabaseForTenantAsync(name.TenantId, token).ConfigureAwait(false);
            if (database != null)
            {
                var lags = await database
                    .FetchProjectionLagAsync(RegisteredShardNames(includeCompositeMembers: true), token)
                    .ConfigureAwait(false);

                // Database per tenant without per-tenant event partitioning: the tenant's database holds the
                // projection's cells untenanted, so a tenant filter would drop every one of them
                var untenanted = ShardName.Compose(name.Name, name.ShardKey, tenantId: null);
                var projectionCells = ProjectionLagCalculator.Filter(lags, untenanted);
                return projectionCells.Any(x => x.Shard.TenantId != null)
                    ? ProjectionLagCalculator.Filter(projectionCells, name)
                    : projectionCells;
            }
        }

        var all = await FetchProjectionLagAsync(token).ConfigureAwait(false);
        return ProjectionLagCalculator.Filter(all, name);
    }

    /// <summary>
    ///     marten#6004: the registered asynchronous shards of every projection or subscription that is, or
    ///     publishes, <paramref name="projectionOrPublishedType" />. Pass the projection class or the document
    ///     it writes. Empty when nothing asynchronous matches.
    /// </summary>
    /// <remarks>
    ///     The generic interface implements this from <c>AllShards()</c>. A composite projection matches when
    ///     any of its members does, because the composite's progression row speaks for them.
    /// </remarks>
    IReadOnlyList<ShardName> AsyncShardNamesFor(Type projectionOrPublishedType)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventStore)}.{nameof(AsyncShardNamesFor)} (marten#6004).");

    /// <summary>
    ///     marten#6004: wait until the asynchronous projections in <paramref name="projections" /> have processed
    ///     <paramref name="position" />, so the caller can read its own writes. Pass the projection classes or the
    ///     documents they write.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The wait polls the progression table of the position's database, so it works on any node. It waits
    ///         only for the caller's position, never for other writers' events past it.
    ///     </para>
    ///     <para>
    ///         Never throws on timeout: the result is <see cref="ProjectionWaitStatus.TimedOut" /> with how far each
    ///         shard got. A shard that is paused or being rebuilt returns at once with that status. A shard
    ///         paused on another node only shows as paused when extended progression is on
    ///         (<see cref="IEventStoreInstrumentation.ExtendedProgressionEnabled" />); without it the wait runs to
    ///         its timeout. See <see cref="ProjectionPositionWait" /> for the rules.
    ///     </para>
    /// </remarks>
    /// <param name="position">Where the caller's events are, normally the session's <see cref="IStorageOperations.LastAppendedPosition" />.</param>
    /// <param name="projections">The projection classes, or the documents they write.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="token">The caller's cancellation, which throws rather than returning a result.</param>
    /// <exception cref="ArgumentException">A type matches no asynchronous projection or subscription.</exception>
    async Task<ProjectionWaitResult> WaitForProjectionsAsync(EventStorePosition position,
        IReadOnlyList<Type> projections, TimeSpan timeout, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(position);

        var shards = ProjectionPositionWait.ShardsFor(this, projections);
        var database = await ProjectionPositionWait.FindDatabaseAsync(this, position, token).ConfigureAwait(false);
        return await ProjectionPositionWait.WaitAsync(database, position, shards, timeout, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     marten#6004: <see cref="WaitForProjectionsAsync(EventStorePosition, IReadOnlyList{Type}, TimeSpan, CancellationToken)" />
    ///     by projection or subscription name.
    /// </summary>
    /// <exception cref="ArgumentException">A name matches no registered asynchronous projection or subscription.</exception>
    async Task<ProjectionWaitResult> WaitForProjectionsAsync(EventStorePosition position,
        IReadOnlyList<string> projectionNames, TimeSpan timeout, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(position);

        var shards = ProjectionPositionWait.ShardsNamed(this, projectionNames);
        var database = await ProjectionPositionWait.FindDatabaseAsync(this, position, token).ConfigureAwait(false);
        return await ProjectionPositionWait.WaitAsync(database, position, shards, timeout, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Build a standalone, display-only high-water monitor for a single database — just the high-water agent,
    ///     with no projection shards attached, so a monitoring tool can show a live event-store "ceiling" for a
    ///     store whose projections are all Inline/Live and therefore run no async daemon. This is the abstraction
    ///     CritterWatch reaches for instead of <see cref="BuildProjectionDaemonAsync(string?, ILogger?)" /> when it
    ///     only wants the store's head sequence to progress, not any projection to run. The caller owns the
    ///     lifecycle: start the returned monitor on exactly one node (reuse the host's leader/agent election) and
    ///     stop it when the node stands down. The default implementation throws <see cref="NotSupportedException" />;
    ///     event stores (Marten, Polecat) override this to construct a <see cref="HighWaterMonitor" /> from their own
    ///     <see cref="IHighWaterDetector" /> and <see cref="DaemonSettings" />.
    ///     See <see href="https://github.com/JasperFx/CritterWatch/issues/675" />.
    /// </summary>
    /// <param name="tenantIdOrDatabaseIdentifier">
    ///     Resolves which database to monitor, matching <see cref="BuildProjectionDaemonAsync(string?, ILogger?)" />.
    ///     Null selects the default/main database.
    /// </param>
    /// <param name="logger">Optional logger for the monitor's diagnostic output.</param>
    ValueTask<IHighWaterMonitor> BuildHighWaterMonitorAsync(
        string? tenantIdOrDatabaseIdentifier = null,
        ILogger? logger = null)
        => throw new NotSupportedException(
            "BuildHighWaterMonitorAsync is not implemented on this IEventStore. Use an event store (Marten or Polecat) that supports standing up a standalone display-only high-water detector.");

    /// <summary>
    ///     jasperfx#1031 — read-only preview of advancing high water marks on <paramref name="database" /> to the
    ///     latest committed event sequence: each mark's stored value, its committed ceiling, and how many sequence
    ///     numbers in between have no committed event. Writes nothing. Pair it with
    ///     <see cref="AdvanceHighWaterMarkToLatestAsync" />, passing a previewed
    ///     <see cref="HighWaterMarkPreview.CurrentMark" /> as the expected mark so the advance refuses if the mark
    ///     has moved since.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Which marks.</b> <paramref name="tenantId" /> names the mark, and the answer depends on how the
    ///         database tracks progress:
    ///     </para>
    ///     <list type="bullet">
    ///         <item>
    ///             A database that keeps ONE store-global mark (the common case, including conjoined tenancy without
    ///             per-tenant event partitioning, and every database of a database-per-tenant store): a null tenant
    ///             means that mark. A non-null tenant is refused with <see cref="ArgumentException" />, because the
    ///             one mark is every tenant's, and advancing all of them when one was named is the surprise this
    ///             contract exists to rule out.
    ///         </item>
    ///         <item>
    ///             A database that keeps one mark PER TENANT (per-tenant event partitioning, where each tenant draws
    ///             its own sequence and a store-global mark means nothing): a non-null tenant means that tenant's
    ///             mark, and a null tenant means EVERY tenant's mark, one entry each.
    ///         </item>
    ///     </list>
    ///     <para>
    ///         The default throws <see cref="NotSupportedException" />; Marten, Polecat and Fisher override it.
    ///     </para>
    /// </remarks>
    /// <param name="database">The database whose marks to preview. Never null.</param>
    /// <param name="tenantId">The tenant whose own mark to preview; see the remarks for what null means.</param>
    /// <param name="token">Cancellation token.</param>
    Task<IReadOnlyList<HighWaterMarkPreview>> PreviewHighWaterAdvanceAsync(IEventDatabase database, string? tenantId,
        CancellationToken token)
        => throw highWaterAdvanceNotSupported(nameof(PreviewHighWaterAdvanceAsync));

    /// <summary>
    ///     jasperfx#1031 — advance high water marks on <paramref name="database" /> to the latest COMMITTED event
    ///     sequence, the store-agnostic form of Marten's, Polecat's and Fisher's
    ///     <c>Advanced.AdvanceHighWaterMarkToLatestAsync</c>. For an operator jump-starting an async daemon whose
    ///     mark is held behind a gap that will never fill.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <b>Dangerous by design.</b> Every sequence number below the new mark that has no committed event is
    ///         skipped for good by every async projection and subscription on that mark — including an append
    ///         still in flight that commits afterwards. <see cref="PreviewHighWaterAdvanceAsync" /> reports how
    ///         many there are; show it before calling this.
    ///     </para>
    ///     <para>
    ///         Implementations MUST target the highest committed sequence, never a reserved sequence or identity
    ///         value (marten#4953); MUST NOT move a mark backwards; and MUST make the comparison against
    ///         <paramref name="expectedCurrentMark" /> and the write one atomic step, because every running
    ///         detector writes the same mark. A running daemon picks the new mark up on its next detection cycle.
    ///     </para>
    ///     <para>
    ///         Which marks <paramref name="tenantId" /> selects is described on
    ///         <see cref="PreviewHighWaterAdvanceAsync" />. <paramref name="expectedCurrentMark" /> is a
    ///         compare-and-set guard on ONE mark, so it is refused with <see cref="ArgumentException" /> when the
    ///         call selects several (a null tenant on a database that keeps one mark per tenant); name the tenant.
    ///         When the stored mark no longer equals it, nothing is written and the entry reports
    ///         <see cref="HighWaterAdvanceOutcome.RefusedStaleExpectation" />. A mark that has never been stored
    ///         counts as zero.
    ///     </para>
    /// </remarks>
    /// <param name="database">The database whose marks to advance. Never null.</param>
    /// <param name="tenantId">The tenant whose own mark to advance; see <see cref="PreviewHighWaterAdvanceAsync" />.</param>
    /// <param name="expectedCurrentMark">
    ///     The mark the caller saw, typically <see cref="HighWaterMarkPreview.CurrentMark" />. Null skips the check.
    /// </param>
    /// <param name="token">Cancellation token.</param>
    Task<IReadOnlyList<HighWaterMarkAdvance>> AdvanceHighWaterMarkToLatestAsync(IEventDatabase database,
        string? tenantId, long? expectedCurrentMark, CancellationToken token)
        => throw highWaterAdvanceNotSupported(nameof(AdvanceHighWaterMarkToLatestAsync));

    private NotSupportedException highWaterAdvanceNotSupported(string member)
        => new(
            $"{member} is not implemented on this IEventStore. Use an event store version (Marten, Polecat or Fisher) " +
            "that implements the store-agnostic high water advance (jasperfx#1031).");

    /// <summary>
    /// Identifies the event store within an application
    /// </summary>
    EventStoreIdentity Identity { get; }

    /// <summary>
    /// Whether this store identifies streams by <see cref="Guid" /> or by string key.
    /// </summary>
    /// <remarks>
    /// <para>
    /// On the non-generic interface so that a consumer holding the store a chain writes to can ask it,
    /// which is the fact that made Wolverine read a store's concrete options, and read the default
    /// store's at that: an ancillary store with a different identity got the wrong code. See
    /// <see href="https://github.com/JasperFx/jasperfx/issues/1052" />.
    /// </para>
    /// <para>
    /// <see cref="IEventStore{TOperations,TQuerySession}" /> answers this from its
    /// <c>Registry</c>, so every store implementing that interface has it already. This default is
    /// for the rare implementer that stops at the non-generic one.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// From the default implementation only, on a store with no event registry to read.
    /// </exception>
    StreamIdentity StreamIdentity
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventStore)}.{nameof(StreamIdentity)}.");

    /// <summary>
    /// The CLR type this store identifies an aggregate or document of <paramref name="aggregateType" /> by.
    /// A strong-typed identifier comes back as itself, never as its primitive, and never as a
    /// <see cref="Nullable{T}" />.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠️ <strong>Not <see cref="IEventStore{TOperations,TQuerySession}.IdentityTypeForProjectedType" />,
    /// and it cannot forward to it.</strong> Despite the name, that member has four answers: Marten
    /// returns the document type itself, Polecat and Fisher return the stream identity primitive ("what
    /// does a shard slice by"), and the in-memory store returns the aggregate's id type. What a consumer
    /// generating code needs is the last of those, which Marten spells
    /// <c>EventGraph.IdentityTypeFor</c>.
    /// </para>
    /// <para>
    /// A fact about the store and not the type: a store can name a different member as the identity, so
    /// asking the default store about an aggregate keyed differently on an ancillary one answers
    /// confidently and wrongly. That is wolverine GH-4441, and it is why the default throws rather than
    /// reflecting over <c>Id</c> the way Wolverine does for Polecat and Fisher today. That reflection is
    /// also where GH-3942's nullable unwrap went missing on Fisher.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// From the default implementation only, when the store has not implemented this member.
    /// </exception>
    Type IdentityTypeFor(Type aggregateType)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventStore)}.{nameof(IdentityTypeFor)}, so it cannot say how it identifies {aggregateType.FullName}. This member deliberately does not guess from an Id member, because a store can configure a different one.");

    /// <summary>
    /// The natural key registered for an aggregate on this store, or null when it has none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠️ <strong>The default throws instead of returning null, because null is a real answer.</strong> It
    /// means "this aggregate has no natural key", and a consumer takes the identity branch on it. Wolverine's
    /// Fisher integration inherited exactly that null, which left its natural-key branch unreachable and
    /// reported "unable to determine an aggregate id" for a well-formed handler (GH-4439).
    /// </para>
    /// <para>
    /// Marten and Polecat declare this on their projection options, and Fisher has it internally as
    /// <c>NaturalKeyFor</c>. A store forwards. Scoped to this store, because a natural key is registered per
    /// store: see <see href="https://github.com/JasperFx/jasperfx/issues/1052" />.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// From the default implementation only, when the store has not implemented this member.
    /// </exception>
    NaturalKeyDefinition? FindNaturalKeyDefinition(Type aggregateType)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventStore)}.{nameof(FindNaturalKeyDefinition)}. This member deliberately throws rather than returning null, which would mean {aggregateType.FullName} has no natural key.");

    /// <summary>
    /// Open a read-only event store session for querying
    /// </summary>
    IReadOnlyEventStore OpenReadOnlyEventStore();

    /// <summary>
    /// Open a read-only event store session scoped to a single tenant partition. A null
    /// <paramref name="tenantId" /> is store-global and delegates to the tenant-less overload
    /// (today's behavior). Event stores that implement multi-tenancy override this to open a
    /// tenant-scoped session; the default throws for a non-null tenant. See jasperfx#885.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without this overload the entire <see cref="IReadOnlyEventStore" /> surface is unreachable on
    /// a store whose default tenant is disabled — the automatic state once database-per-tenant
    /// tenancy is configured (see <see cref="DefaultTenantUsageDisabledException" />). The refusal
    /// happens when the session is opened, before any tenant scope is applied, so no caller-side
    /// filtering can work around it: <see cref="IReadOnlyEventStore.QueryStreamStates" /> takes a
    /// tenant id but the only thing that can produce the object it hangs off did not, which is why
    /// the stream-compaction policy selector (jasperfx#740) could not select streams at all there.
    /// </para>
    /// <para>
    /// The tenant id is the same two-valued argument
    /// <see cref="BuildProjectionDaemonAsync(string?, ILogger?)" /> takes: a tenant <em>within</em> a
    /// database on a conjoined store, and a <em>database</em> on a database-per-tenant store.
    /// </para>
    /// <para>
    /// A store that implements this MUST scope the returned reader's tenant-less members
    /// (<see cref="IReadOnlyEventStore.FetchStreamAsync(Guid, long, DateTimeOffset?, long, CancellationToken)" />
    /// and friends) to that tenant. Callers that pass the tenant a second time on the query itself —
    /// <see cref="IReadOnlyEventStore.QueryStreamStates" />,
    /// <see cref="EventQuery.TenantId" /> — are filtering within that same scope, not widening it.
    /// </para>
    /// </remarks>
    /// <param name="tenantId">Tenant partition to open the reader against. Null means store-global.</param>
    IReadOnlyEventStore OpenReadOnlyEventStore(string? tenantId)
        => tenantId == null
            ? OpenReadOnlyEventStore()
            : throw new NotSupportedException(
                "Per-tenant OpenReadOnlyEventStore is not implemented on this IEventStore. Use an event store that implements multi-tenancy.");

    /// <summary>
    /// Every tenant's streams as one composable <see cref="IQueryable{T}"/> of <see cref="StreamState"/> — the
    /// store-wide form of <see cref="IReadOnlyEventStore.QueryStreamStates"/> (jasperfx#1079), and the stream
    /// counterpart of <c>DocumentQueryOptions.AllTenants</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="OpenReadOnlyEventStore()"/> opens a default-tenant session, which a conjoined store with its
    /// default tenant disabled refuses, and fanning out per tenant needs a tenant list that hash-partitioned
    /// conjoined tenancy does not report. This member opens no default-tenant session: it reads the streams
    /// table with no tenant predicate.
    /// </para>
    /// <list type="bullet">
    /// <item><description><b>Conjoined:</b> every tenant's streams, each carrying its
    /// <see cref="StreamState.TenantId"/>. The same id or key in two tenants is two rows.</description></item>
    /// <item><description><b>Single-tenanted events:</b> exactly the streams the tenant-less
    /// <see cref="IReadOnlyEventStore.QueryStreamStates"/> returns.</description></item>
    /// <item><description><b>More than one database</b> (database-per-tenant): a store may fan out, or refuse
    /// with <see cref="NotSupportedException"/> naming the reason — never answer from one database as though
    /// it were all of them. A caller there opens <see cref="OpenReadOnlyEventStore(string?)"/> per tenant.</description></item>
    /// </list>
    /// <para>
    /// Translation and execution follow <see cref="IReadOnlyEventStore.QueryStreamStates"/>: <c>Where()</c>,
    /// <c>OrderBy</c>/<c>ThenBy</c>, <c>Skip</c> and <c>Take</c> over every member including
    /// <see cref="StreamState.TenantId"/>, a member the provider cannot translate fails naming it, and the
    /// shared async terminators in <see cref="Documents.DocumentQueryableExtensions"/> execute it. An
    /// <see cref="IQueryable{T}"/> cannot be disposed, so the store must not hold a connection open between
    /// executions: each terminator opens and releases its own.
    /// </para>
    /// <para>
    /// Added in JasperFx 2.95 and default-implemented so that a store built against an older JasperFx still
    /// loads (jasperfx#933). The default throws <see cref="NotSupportedException"/> naming the implementing type.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// From the default implementation, on a store built against a JasperFx older than 2.95; or from a
    /// multi-database store that does not fan out.
    /// </exception>
    IQueryable<StreamState> QueryStreamStatesForAllTenants()
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventStore)}.{nameof(QueryStreamStatesForAllTenants)}, which was added in JasperFx 2.95. The store was built against an older JasperFx; upgrade the store package to a version built against JasperFx 2.95 or later.");

    /// <summary>
    /// Compact a stream by aggregating events into a snapshot.
    /// Resolves aggregate type from stream state.
    /// </summary>
    /// <remarks>
    /// This untyped overload is the one a caller holding a runtime <see cref="Type"/> needs — a
    /// monitoring console or a compaction policy driven by configuration rather than by a compile-time
    /// aggregate. Support is per-overload: a store can implement the typed
    /// <c>IEventStoreOperations.CompactStreamAsync&lt;T&gt;</c> and still refuse this one, so ask the
    /// store you are actually calling rather than assuming compacting is one capability. See
    /// jasperfx#800, polecat#572.
    /// </remarks>
    Task CompactStreamAsync(Guid streamId, CancellationToken token = default);

    /// <inheritdoc cref="CompactStreamAsync(Guid, CancellationToken)"/>
    Task CompactStreamAsync(string streamKey, CancellationToken token = default);

    /// <summary>
    /// Compact a stream that belongs to a single tenant partition, resolving the aggregate type from
    /// that tenant's stream state. A null <paramref name="tenantId" /> is store-global and delegates to
    /// the tenant-less overload (today's behavior). Event stores that implement multi-tenancy override
    /// this to compact within a tenant-scoped session; the default throws for a non-null tenant. See
    /// jasperfx#910.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The action-side twin of <see cref="OpenReadOnlyEventStore(string?)" /> (jasperfx#885/#888).
    /// That overload made a stream-compaction policy able to SELECT a tenant's streams on a store whose
    /// default tenant is disabled — the automatic state under database-per-tenant tenancy — and the
    /// tenant-less compaction call then opened the store's default session and was refused for every
    /// stream it had just selected.
    /// </para>
    /// <para>
    /// Where the default tenant IS enabled, the tenant-less call is not a substitute either: it can only
    /// address the default tenant's partition or database, so a tenant's stream is not the stream it
    /// finds. Refusing a non-null tenant by default, rather than quietly running store-global, is what
    /// keeps a store that has not implemented this from compacting the wrong stream or reporting a
    /// stream it could not see as missing.
    /// </para>
    /// </remarks>
    /// <param name="streamId">The stream to compact.</param>
    /// <param name="tenantId">Tenant partition the stream belongs to. Null means store-global.</param>
    /// <param name="token">Cancellation.</param>
    Task CompactStreamAsync(Guid streamId, string? tenantId, CancellationToken token = default)
        => tenantId == null
            ? CompactStreamAsync(streamId, token)
            : throw new NotSupportedException(
                "Per-tenant CompactStreamAsync is not implemented on this IEventStore. Use an event store that implements multi-tenancy.");

    /// <inheritdoc cref="CompactStreamAsync(Guid, string?, CancellationToken)"/>
    Task CompactStreamAsync(string streamKey, string? tenantId, CancellationToken token = default)
        => tenantId == null
            ? CompactStreamAsync(streamKey, token)
            : throw new NotSupportedException(
                "Per-tenant CompactStreamAsync is not implemented on this IEventStore. Use an event store that implements multi-tenancy.");

    /// <summary>
    /// Return a lightweight summary of the most recently updated streams,
    /// ordered newest first. Powers the event store explorer's stream list
    /// view. The default implementation throws <see cref="NotImplementedException"/>;
    /// concrete event stores (Marten, Polecat) override it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A store-global explorer read on a multi-database store must not silently answer from one
    /// database</b> (jasperfx#810). This overload and its tenant-less siblings mean "everything this
    /// store has", and on a store whose <see cref="DatabaseCardinality" /> is not
    /// <see cref="DatabaseCardinality.Single" /> the obvious implementation opens the default session
    /// — one session, one database — and returns a result indistinguishable from a complete answer.
    /// Either fan out across <see cref="AllDatabases" /> and merge, or throw pointing at the
    /// database-scoped overload. Both are fine; the current behavior is the one wrong option, because
    /// a caller cannot tell a complete answer from one database out of 512.
    /// </para>
    /// <para>
    /// The tenant-scoped overloads have a second, independent rule.
    /// <b>Whether to filter on <c>tenant_id</c> is decided by tenancy style, not by cardinality</b>:
    /// filter whenever events are conjoined, <em>and</em> open the tenant's database whenever there is
    /// more than one. Deciding from cardinality alone rests on the premise that every stream in a
    /// tenant's database belongs to that tenant, which holds for database-per-tenant and does not hold
    /// for sharded tenancy, where many tenants share each database. Those are two axes, and sharded
    /// tenancy is the case that needs both.
    /// </para>
    /// </remarks>
    /// <param name="count">Maximum number of streams to return.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<StreamSummary>> GetRecentStreamsAsync(int count, CancellationToken ct)
        => throw new NotImplementedException(
            "GetRecentStreamsAsync is not implemented on this IEventStore. Use Marten or Polecat 6+ for the event store explorer.");

    /// <summary>
    /// Return the most recently updated streams within a single tenant partition. A null
    /// <paramref name="tenantId"/> is store-global and delegates to the tenant-less overload
    /// (today's behavior). Event stores that implement multi-tenancy override this to open a
    /// tenant-scoped session; the default throws for a non-null tenant. See jasperfx#503.
    /// </summary>
    /// <param name="count">Maximum number of streams to return.</param>
    /// <param name="tenantId">Tenant partition to scope the listing to. Null means store-global.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<StreamSummary>> GetRecentStreamsAsync(int count, string? tenantId, CancellationToken ct)
        => tenantId == null
            ? GetRecentStreamsAsync(count, ct)
            : throw new NotSupportedException(
                "Per-tenant GetRecentStreamsAsync is not implemented on this IEventStore. Use an event store that implements multi-tenancy.");

    /// <summary>
    /// Return the most recently updated streams from a single <paramref name="database" />, optionally
    /// scoped to one tenant within it. This is the database dimension the tenant-only overloads do not
    /// have: on a store whose <see cref="DatabaseCardinality" /> is not <see cref="DatabaseCardinality.Single" />,
    /// a store-global read answers from whichever database the store's default session resolves, and the
    /// result is indistinguishable from a complete answer. A tool enumerates <see cref="AllDatabases" />
    /// and calls this per database, attributing each answer to the database it came from. See jasperfx#810,
    /// CritterWatch#1231.
    /// </summary>
    /// <param name="database">The database to read from. Never null.</param>
    /// <param name="count">Maximum number of streams to return from this database.</param>
    /// <param name="tenantId">Tenant partition to scope the listing to within that database. Null means database-global.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<StreamSummary>> GetRecentStreamsAsync(IEventDatabase database, int count, string? tenantId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(database);
        return DatabaseCardinality == DatabaseCardinality.Single
            ? GetRecentStreamsAsync(count, tenantId, ct)
            : throw databaseScopedExplorerReadNotSupported(nameof(GetRecentStreamsAsync), database);
    }

    /// <summary>
    /// Stream the events of a single stream from oldest to newest. Powers
    /// the explorer's stream-detail timeline. The default implementation
    /// throws <see cref="NotImplementedException"/>.
    /// </summary>
    /// <param name="streamId">String form of the stream identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<EventRecord> ReadStreamAsync(string streamId, CancellationToken ct)
        => throw new NotImplementedException(
            "ReadStreamAsync is not implemented on this IEventStore. Use Marten or Polecat 6+ for the event store explorer.");

    /// <summary>
    /// Stream the events of a single stream within a single tenant partition. A null
    /// <paramref name="tenantId"/> is store-global and delegates to the tenant-less overload
    /// (today's behavior). This overload exists because on a conjoined multi-tenant store the same
    /// stream id can exist under two tenants, so the tenant-less read resolves whichever tenant the
    /// default session happens to carry. Event stores that implement multi-tenancy override this to
    /// open a tenant-scoped session; the default throws for a non-null tenant rather than silently
    /// returning another tenant's events. See jasperfx#503.
    /// </summary>
    /// <param name="streamId">String form of the stream identifier.</param>
    /// <param name="tenantId">Tenant partition to read the stream from. Null means store-global.</param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<EventRecord> ReadStreamAsync(string streamId, string? tenantId, CancellationToken ct)
        => tenantId == null
            ? ReadStreamAsync(streamId, ct)
            : throw new NotSupportedException(
                "Per-tenant ReadStreamAsync is not implemented on this IEventStore. Use an event store that implements multi-tenancy.");

    /// <summary>
    /// Stream the events of a single stream from one <paramref name="database" />, optionally scoped to one
    /// tenant within it. The database dimension matters more here than for a listing: on a multi-database
    /// store the same stream id can exist in several databases, so a store-global read answers from whichever
    /// one the default session resolves and says nothing about the rest. See jasperfx#810.
    /// </summary>
    /// <param name="database">The database to read the stream from. Never null.</param>
    /// <param name="streamId">String form of the stream identifier.</param>
    /// <param name="tenantId">Tenant partition to read the stream from within that database. Null means database-global.</param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<EventRecord> ReadStreamAsync(IEventDatabase database, string streamId, string? tenantId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(database);
        return DatabaseCardinality == DatabaseCardinality.Single
            ? ReadStreamAsync(streamId, tenantId, ct)
            : throw databaseScopedExplorerReadNotSupported(nameof(ReadStreamAsync), database);
    }

    /// <summary>
    /// Return full diagnostic metadata for a single stream — version,
    /// timestamps, snapshot info, archive flag, tags. The default
    /// implementation throws <see cref="NotImplementedException"/>.
    /// </summary>
    /// <param name="streamId">String form of the stream identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Stream metadata, or <see langword="null"/> when no stream exists with that id.</returns>
    Task<StreamMetadata?> GetStreamMetadataAsync(string streamId, CancellationToken ct)
        => throw new NotImplementedException(
            "GetStreamMetadataAsync is not implemented on this IEventStore. Use Marten or Polecat 6+ for the event store explorer.");

    /// <summary>
    /// Return full diagnostic metadata for a single stream within a single tenant partition. A null
    /// <paramref name="tenantId"/> is store-global and delegates to the tenant-less overload
    /// (today's behavior). Event stores that implement multi-tenancy override this to open a
    /// tenant-scoped session; the default throws for a non-null tenant. See jasperfx#503.
    /// </summary>
    /// <param name="streamId">String form of the stream identifier.</param>
    /// <param name="tenantId">Tenant partition to resolve the stream in. Null means store-global.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Stream metadata, or <see langword="null"/> when no stream exists with that id in that tenant.</returns>
    Task<StreamMetadata?> GetStreamMetadataAsync(string streamId, string? tenantId, CancellationToken ct)
        => tenantId == null
            ? GetStreamMetadataAsync(streamId, ct)
            : throw new NotSupportedException(
                "Per-tenant GetStreamMetadataAsync is not implemented on this IEventStore. Use an event store that implements multi-tenancy.");

    /// <summary>
    /// Return full diagnostic metadata for a single stream from one <paramref name="database" />, optionally
    /// scoped to one tenant within it. A null answer means "no such stream in THIS database" rather than
    /// "no such stream", which is the distinction a store-global read cannot make on a multi-database store.
    /// See jasperfx#810.
    /// </summary>
    /// <param name="database">The database to resolve the stream in. Never null.</param>
    /// <param name="streamId">String form of the stream identifier.</param>
    /// <param name="tenantId">Tenant partition to resolve the stream in within that database. Null means database-global.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Stream metadata, or <see langword="null"/> when no stream exists with that id in that database.</returns>
    Task<StreamMetadata?> GetStreamMetadataAsync(IEventDatabase database, string streamId, string? tenantId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(database);
        return DatabaseCardinality == DatabaseCardinality.Single
            ? GetStreamMetadataAsync(streamId, tenantId, ct)
            : throw databaseScopedExplorerReadNotSupported(nameof(GetStreamMetadataAsync), database);
    }

    /// <summary>
    /// Stream events that match all of the supplied DCB tag values.
    /// Powers the explorer's tag-query view. The default implementation
    /// throws <see cref="NotImplementedException"/>.
    /// </summary>
    /// <param name="tags">Tag-name -> tag-value pairs to match.</param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<EventRecord> QueryByTagsAsync(
        IReadOnlyDictionary<string, string> tags, CancellationToken ct)
        => throw new NotImplementedException(
            "QueryByTagsAsync is not implemented on this IEventStore. Use Marten or Polecat 6+ for DCB tag queries.");

    /// <summary>
    /// Stream events that match all of the supplied DCB tag values within a single tenant partition. A
    /// null <paramref name="tenantId"/> is store-global and delegates to the tenant-less overload (today's
    /// behavior). This overload exists because on a conjoined multi-tenant store the same tag can exist
    /// under two tenants, so the tenant-less query resolves whichever tenant the default session happens
    /// to carry. Event stores that implement multi-tenancy override this to open a tenant-scoped session;
    /// the default throws for a non-null tenant rather than silently returning another tenant's events.
    /// See jasperfx#555 (companion to the jasperfx#503 stream-read overloads).
    /// </summary>
    /// <param name="tags">Tag-name -> tag-value pairs to match.</param>
    /// <param name="tenantId">Tenant partition to scope the query to. Null means store-global.</param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<EventRecord> QueryByTagsAsync(
        IReadOnlyDictionary<string, string> tags, string? tenantId, CancellationToken ct)
        => tenantId == null
            ? QueryByTagsAsync(tags, ct)
            : throw new NotSupportedException(
                "Per-tenant QueryByTagsAsync is not implemented on this IEventStore. Use an event store that implements multi-tenancy.");

    /// <summary>
    /// Stream events matching all of the supplied DCB tag values from one <paramref name="database" />,
    /// optionally scoped to one tenant within it. Tag values are not unique across databases, so on a
    /// multi-database store a store-global query answers from one database and shows no sign of it.
    /// See jasperfx#810.
    /// </summary>
    /// <param name="database">The database to query. Never null.</param>
    /// <param name="tags">Tag-name -> tag-value pairs to match.</param>
    /// <param name="tenantId">Tenant partition to scope the query to within that database. Null means database-global.</param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<EventRecord> QueryByTagsAsync(IEventDatabase database,
        IReadOnlyDictionary<string, string> tags, string? tenantId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(database);
        return DatabaseCardinality == DatabaseCardinality.Single
            ? QueryByTagsAsync(tags, tenantId, ct)
            : throw databaseScopedExplorerReadNotSupported(nameof(QueryByTagsAsync), database);
    }

    /// <summary>
    /// Rehydrate a DCB-projected entity by tag set, returning the
    /// projected state at its current version. The default implementation
    /// throws <see cref="NotImplementedException"/>.
    /// </summary>
    /// <param name="projectionName">Configured name of the projection.</param>
    /// <param name="tags">Tag-name -> tag-value pairs that scope the projection.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Projected state, or <see langword="null"/> when no events match the tag set.</returns>
    Task<DcbProjectedState?> GetProjectedStateForTagsAsync(
        string projectionName,
        IReadOnlyDictionary<string, string> tags,
        CancellationToken ct)
        => throw new NotImplementedException(
            "GetProjectedStateForTagsAsync is not implemented on this IEventStore. Use Marten or Polecat 6+ for DCB tag queries.");

    /// <summary>
    /// Rehydrate an aggregate to a specific stream version using a
    /// strong-typed aggregate. The default implementation throws
    /// <see cref="NotImplementedException"/>.
    /// </summary>
    /// <typeparam name="TAggregate">CLR aggregate type.</typeparam>
    /// <param name="identity">Aggregate identity.</param>
    /// <param name="version">Stream version to rehydrate at.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<AggregateAtVersion<TAggregate>> RehydrateAtVersionAsync<TAggregate>(
        object identity, long version, CancellationToken ct) where TAggregate : class
        => throw new NotImplementedException(
            "RehydrateAtVersionAsync is not implemented on this IEventStore. Use Marten or Polecat 6+ for aggregate rewind.");

    /// <summary>
    /// Rehydrate an aggregate referenced by name to a specific stream
    /// version, returning the projected state as JSON. The default
    /// implementation throws <see cref="NotImplementedException"/>.
    /// </summary>
    /// <param name="aggregateTypeName">FullName of the aggregate's CLR type.</param>
    /// <param name="identity">Aggregate identity.</param>
    /// <param name="version">Stream version to rehydrate at.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Aggregate state at the requested version, or <see langword="null"/> when no aggregate exists for that identity.</returns>
    Task<AggregateAtVersion?> RehydrateAtVersionByNameAsync(
        string aggregateTypeName, object identity, long version, CancellationToken ct)
        => throw new NotImplementedException(
            "RehydrateAtVersionByNameAsync is not implemented on this IEventStore. Use Marten or Polecat 6+ for aggregate rewind.");

    /// <summary>
    /// jasperfx#1322: can this store rebuild one stream's single-stream projection document through
    /// <see cref="RebuildSingleStreamAsync(Type, object, string?, CancellationToken)" />? A console offers the
    /// action only where this is true.
    /// </summary>
    bool SupportsSingleStreamRebuild => false;

    /// <summary>
    /// jasperfx#1322: rebuild one stream's document of a single-stream projection, as the store's own generic
    /// <c>Advanced.RebuildSingleStreamAsync&lt;T&gt;</c> does, from code that knows the document type only as a
    /// <see cref="Type" />: a store-agnostic tool such as a monitoring console or its agent.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The store takes the same path its generic method takes (marten#6071): through this process's daemon when it
    /// runs the projection's shard (the re-fold is bound to the shard's next batch, as
    /// <see cref="IProjectionDaemon.RebuildIdentityAsync(string, string?, object, CancellationToken)" /> does);
    /// refused with <see cref="Daemon.IdentityRebuildRefusedException" /> when the shard is live on another node;
    /// otherwise aggregated and stored right here, which is the only path for an inline projection and for a store
    /// with no daemon running. A stream that folds to nothing, or to a delete, leaves no document.
    /// </para>
    /// <para>
    /// <b>Refusals.</b> A document type no registered projection produces is an <see cref="ArgumentException" />. A
    /// type produced by a projection that is not a single-stream aggregation is an
    /// <see cref="InvalidOperationException" /> naming it. An identity of the wrong type for the store's stream
    /// identity is an <see cref="ArgumentOutOfRangeException" />.
    /// </para>
    /// <para>
    /// The default throws <see cref="NotSupportedException" /> naming the implementing type. Stores implement it by
    /// forwarding to their generic method.
    /// </para>
    /// </remarks>
    /// <param name="documentType">The projected document type, as the generic method's <c>T</c>.</param>
    /// <param name="streamIdentity">
    /// The stream's identity, which is the document's: a <see cref="Guid" /> or a <see cref="string" />, as the store's
    /// stream identity is configured.
    /// </param>
    /// <param name="tenantId">The tenant whose stream to rebuild. Null means the default tenant.</param>
    /// <param name="token"></param>
    Task RebuildSingleStreamAsync(Type documentType, object streamIdentity, string? tenantId,
        CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventStore)}.{nameof(RebuildSingleStreamAsync)} (jasperfx#1322), so it cannot rebuild one stream's projection document from a document type.");

    /// <summary>
    /// jasperfx#1322: <see cref="RebuildSingleStreamAsync(Type, object, string?, CancellationToken)" /> for the
    /// single-stream projection registered under <paramref name="projectionName" />, for a caller holding only a
    /// shard's projection name (<see cref="ShardName.Name" />).
    /// </summary>
    /// <remarks>
    /// A name no registered projection has is an <see cref="ArgumentException" />; a projection that is not a
    /// single-stream aggregation is an <see cref="InvalidOperationException" />. Otherwise the same as the
    /// document-type overload. The default throws <see cref="NotSupportedException" />.
    /// </remarks>
    /// <param name="projectionName">The projection's name, without a version suffix.</param>
    /// <param name="streamIdentity">The stream's identity, a <see cref="Guid" /> or a <see cref="string" />.</param>
    /// <param name="tenantId">The tenant whose stream to rebuild. Null means the default tenant.</param>
    /// <param name="token"></param>
    Task RebuildSingleStreamAsync(string projectionName, object streamIdentity, string? tenantId,
        CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventStore)}.{nameof(RebuildSingleStreamAsync)} by projection name (jasperfx#1322).");

    /// <summary>
    /// jasperfx#1420: can this store rebuild one tag value's document of a single-tag projection through
    /// <see cref="RebuildSingleTagAsync(Type, object, string?, CancellationToken)" />? A console offers the action only
    /// where this is true.
    /// </summary>
    bool SupportsSingleTagRebuild => false;

    /// <summary>
    /// jasperfx#1420: rebuild the document one DCB tag value keys in a single-tag projection
    /// (<c>SingleTagProjection&lt;TDoc, TTag&gt;</c> or an <see cref="Aggregation.AggregateByTagAttribute" /> document),
    /// the tag-keyed sibling of <see cref="RebuildSingleStreamAsync(Type, object, string?, CancellationToken)" />, from
    /// code that knows the document type only as a <see cref="Type" />. Stores implement it by forwarding to their
    /// generic <c>RebuildSingleTagAsync&lt;TDoc&gt;</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The document is folded from nothing over every event in the tenant carrying the tag value
    /// (<see cref="Aggregation.ISingleTagProjection{TOperations}.RebuildIdentityAsync" />). The store routes the rebuild
    /// as it routes a single-stream one: through this process's daemon when it runs the projection's shard
    /// (<see cref="IProjectionDaemon.RebuildIdentityAsync(string, string?, object, CancellationToken)" />, which reads one
    /// identity's events by tag); refused with <see cref="Daemon.IdentityRebuildRefusedException" /> when the shard is
    /// live on another node; otherwise folded and stored right here. A tag value whose events fold to nothing, or to a
    /// delete, leaves no document.
    /// </para>
    /// <para>
    /// <b>Refusals.</b> A document type no single-tag projection produces is an <see cref="ArgumentException" />. A tag
    /// value that is neither the tag, the simple value it wraps, nor the document's identity is an
    /// <see cref="ArgumentOutOfRangeException" />. The default throws <see cref="NotSupportedException" />.
    /// </para>
    /// </remarks>
    /// <param name="documentType">The projected document type.</param>
    /// <param name="tagValue">The tag (<c>new RoomNumber(101)</c>), or the simple value it wraps (<c>101</c>).</param>
    /// <param name="tenantId">The tenant whose document to rebuild. Null means the default tenant.</param>
    /// <param name="token"></param>
    Task RebuildSingleTagAsync(Type documentType, object tagValue, string? tenantId,
        CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventStore)}.{nameof(RebuildSingleTagAsync)} (jasperfx#1420), so it cannot rebuild one tag value's projection document.");

    /// <summary>
    /// Return a snapshot of every projection's status. Live updates flow
    /// over the existing <c>ShardStatesChanged</c> event so monitoring
    /// tools can render an initial table from this snapshot and then
    /// subscribe for changes. The default implementation throws
    /// <see cref="NotImplementedException"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What the five fields of a <see cref="ShardStatus" /> mean is contract, not implementer's
    /// choice — see the remarks on <see cref="ShardStatus" /> and <see cref="ProjectionStatus" />,
    /// which jasperfx#818 pinned after three stores inferred three different answers.
    /// </para>
    /// <para>
    /// <b>This is a diagnostics read and must not change what is running.</b> A store that resolves
    /// a daemon to fill in <see cref="ShardStatus.State" /> does so through
    /// <see cref="IProjectionCoordinator.AllDaemonsAsync" />, which only observes, and never through
    /// <c>DaemonForDatabase</c>, which is contractually allowed to go looking and start one.
    /// </para>
    /// </remarks>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ProjectionStatus>> GetProjectionStatusesAsync(CancellationToken ct)
        => throw new NotImplementedException(
            "GetProjectionStatusesAsync is not implemented on this IEventStore. Use Marten or Polecat 6+ for the projections page.");

    /// <summary>
    /// Return a snapshot of every projection's status scoped to a single tenant partition.
    /// A null <paramref name="tenantId"/> is store-global and delegates to the tenant-less
    /// overload (today's behavior). Event stores that implement per-tenant partitioning
    /// override this; the default throws for a non-null tenant. See jasperfx#407.
    /// </summary>
    /// <remarks>
    /// <paramref name="tenantId" /> is two-valued, and the same two values
    /// <see cref="BuildProjectionDaemonAsync(string?, ILogger?)" /> already takes: a tenant
    /// <em>within</em> a database on a conjoined single-database store, and a <em>database</em> on a
    /// database-per-tenant store. Worth stating because it is genuinely surprising — progression rows
    /// are per database, so on the second shape the argument selects which set of rows is being
    /// described rather than filtering within one set.
    /// </remarks>
    /// <param name="tenantId">Tenant partition to scope statuses to. Null means store-global.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ProjectionStatus>> GetProjectionStatusesAsync(string? tenantId, CancellationToken ct)
        => tenantId == null
            ? GetProjectionStatusesAsync(ct)
            : throw new NotSupportedException(
                "Per-tenant GetProjectionStatusesAsync is not implemented on this IEventStore. Use an event store that implements per-tenant partitioning.");

    /// <summary>
    /// Return a snapshot of every projection's status on one <paramref name="database" />, optionally scoped
    /// to one tenant within it. Progression rows are per database, so on a multi-database store the
    /// store-global snapshot describes one database's rows and reads as the whole store's. This is the same
    /// database dimension as the explorer reads (jasperfx#810), and the counterpart to the per-cell lag that
    /// <see cref="IEventDatabase.FetchProjectionLagAsync(IReadOnlyList{ShardName},CancellationToken)" />
    /// already reports one database at a time.
    /// </summary>
    /// <param name="database">The database whose projection statuses to report. Never null.</param>
    /// <param name="tenantId">Tenant partition to scope statuses to within that database. Null means database-global.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ProjectionStatus>> GetProjectionStatusesAsync(IEventDatabase database, string? tenantId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(database);
        return DatabaseCardinality == DatabaseCardinality.Single
            ? GetProjectionStatusesAsync(tenantId, ct)
            : throw databaseScopedExplorerReadNotSupported(nameof(GetProjectionStatusesAsync), database);
    }

    /// <summary>
    /// The refusal every database-scoped explorer read shares. Named rather than inlined so the message
    /// stays identical across the family, and so a store that implements some of them and not others
    /// produces a diagnosable answer rather than a silently partial one.
    /// </summary>
    private NotSupportedException databaseScopedExplorerReadNotSupported(string member, IEventDatabase database)
        => new(
            $"Database-scoped {member} is not implemented on this IEventStore, whose DatabaseCardinality is " +
            $"{DatabaseCardinality}. Only a store with exactly one database can answer it from the store-global " +
            $"overload, so '{database.Identifier}' cannot be read without a real implementation. Use an event store " +
            "version that implements the database-scoped explorer reads (jasperfx#810).");

    /// <summary>
    /// Replay a projection over a fixed in-memory event list, returning
    /// the per-step before/after state. Stateless — nothing is persisted
    /// and no server-side session is created. Powers the explorer's
    /// projection-stepper view. The default implementation throws
    /// <see cref="NotImplementedException"/>.
    /// </summary>
    /// <typeparam name="TState">CLR type of the projection's state.</typeparam>
    /// <param name="projectionName">Name of the projection to replay.</param>
    /// <param name="identity">Aggregate / scope identity used by the projection.</param>
    /// <param name="events">Events to feed into the projection in apply order.</param>
    /// <param name="startingState">Optional initial state; <see langword="null"/> starts from the projection's default.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ProjectionTimeline<TState>> RunProjectionAsync<TState>(
        string projectionName,
        object identity,
        IReadOnlyList<EventRecord> events,
        TState? startingState,
        CancellationToken ct)
        => throw new NotImplementedException(
            "RunProjectionAsync is not implemented on this IEventStore. Use Marten or Polecat 6+ for projection step-through.");

    /// <summary>
    /// Replay a projection referenced by name over a fixed in-memory
    /// event list, returning the per-step before/after state as JSON.
    /// Stateless — nothing is persisted. The default implementation throws
    /// <see cref="NotImplementedException"/>.
    /// </summary>
    /// <param name="projectionName">Name of the projection to replay.</param>
    /// <param name="identity">Aggregate / scope identity used by the projection.</param>
    /// <param name="events">Events to feed into the projection in apply order.</param>
    /// <param name="startingState">Optional initial state expressed as JSON; <see langword="null"/> starts from the projection's default.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ProjectionTimelineRaw> RunProjectionByNameAsync(
        string projectionName,
        object identity,
        IReadOnlyList<EventRecord> events,
        JsonElement? startingState,
        CancellationToken ct)
        => throw new NotImplementedException(
            "RunProjectionByNameAsync is not implemented on this IEventStore. Use Marten or Polecat 6+ for projection step-through.");

    /// <summary>
    /// Replay a projection referenced by name over a fixed in-memory event list,
    /// fanning the events out across every aggregate identity the projection touches
    /// and returning one <see cref="ProjectionTimelineRaw"/> per identity. Unlike
    /// <see cref="RunProjectionByNameAsync"/> this drives the projection's full
    /// slice → group → enrich → fold path against a live query session, so multi-stream
    /// projections produce a timeline per resulting identity and single-stream
    /// projections produce exactly one. Stateless — nothing is persisted. The default
    /// implementation throws <see cref="NotImplementedException"/>.
    /// </summary>
    /// <remarks>
    /// Enrichment reads present-day reference data even when replaying historical events;
    /// enriched values reflect the current state of that reference data, not its state at
    /// the time the events were originally recorded.
    /// </remarks>
    /// <param name="projectionName">Name of the projection to replay.</param>
    /// <param name="events">Events to feed into the projection in global apply order.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<MultiAggregateProjectionResult> RunMultiStreamProjectionAsync(
        string projectionName,
        IReadOnlyList<EventRecord> events,
        CancellationToken ct)
        => throw new NotImplementedException(
            "RunMultiStreamProjectionAsync is not implemented on this IEventStore. Use Marten or Polecat 6+ for projection step-through.");

    /// <summary>
    /// marten#6003: step one identity of a projection through <paramref name="events" />, starting from
    /// <paramref name="startingState" /> instead of from nothing, and return that identity's timeline. The events are
    /// sliced the way the daemon slices them (or taken as the identity's, for a slice index replayed as recorded), so
    /// fan-out and enrichment behave as they do in the daemon, and only the identity's own steps come back. Read the
    /// events with <see cref="IEventStore{TOperations,TQuerySession}.LoadIdentityEventsAsync" />; for a parked identity,
    /// start from its stored document and the events after its resume point. Stateless. The default implementation
    /// throws <see cref="NotImplementedException" />; a store forwards to
    /// <see cref="ProjectionStepThrough{TQuerySession}.RunMultiStreamProjectionForIdentityAsync" />.
    /// </summary>
    Task<ProjectionTimelineRaw> RunMultiStreamProjectionForIdentityAsync(
        string projectionName,
        object identity,
        IReadOnlyList<EventRecord> events,
        JsonElement? startingState,
        CancellationToken ct)
        => throw new NotImplementedException(
            "RunMultiStreamProjectionForIdentityAsync is not implemented on this IEventStore (marten#6003).");

    /// <summary>
    /// jasperfx#1215: can this store rewrite stored events through <see cref="RewriteStoredEventsAsync" />? A store
    /// that answers true also implements the event-range marks on its <see cref="IEventDatabase" />.
    /// </summary>
    bool SupportsEventRewrites => false;

    /// <summary>
    /// jasperfx#1215: rewrite the stored events <see cref="EventRewriteRun.Definition" /> selects in one database, for
    /// each tenant from its cursor up to and including its ceiling, one page at a time. A Wolverine job calls this.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The store refuses the whole request up front when the definition names a transform that is not registered
    /// (<see cref="EventRegistry.FindRewriteTransforms" />). It writes each page and that page's cursor under
    /// <see cref="EventRewriteRun.CursorKey" /> in one transaction, calls <see cref="EventRewriteRun.OnPage" />
    /// after the commit, and never reads past a tenant's <see cref="EventRangeCursor.StopAfter" />. On a tenant's
    /// last page it stores the ceiling as the cursor.
    /// </para>
    /// <para>
    /// Cancelling stops after the page in flight. Building a new run from the marks resumes after the stored cursor.
    /// </para>
    /// </remarks>
    /// <returns>The totals of each tenant for this call, in the order of <see cref="EventRewriteRun.Cursors" />.</returns>
    Task<IReadOnlyList<EventRewriteProgress>> RewriteStoredEventsAsync(EventRewriteRun run, CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not rewrite stored events (jasperfx#1215).");

    /// <summary>
    /// jasperfx#1222: can this store run a projection backfill through <see cref="RunBackfillAsync" />? A store that
    /// answers true also implements the event-range marks on its <see cref="IEventDatabase" />, which
    /// <see cref="AsyncOptions.SubscribeFromPriorVersionMark" /> needs too.
    /// </summary>
    bool SupportsBackfills => false;

    /// <summary>
    /// jasperfx#1222: run the backfill <see cref="BackfillRun.BackfillName" /> declared on the projection
    /// <see cref="BackfillRun.ProjectionName" /> in one database, for each tenant from its cursor up to and including
    /// its ceiling, one page at a time. A Wolverine job calls this.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Reads only the backfill's own event types and the projection's delete events, not through the daemon's
    /// subscription pipeline and not as a replay. Applies each event to the document that exists and is not deleted,
    /// and writes the page's cursor under <see cref="BackfillRun.CursorKey" /> in the same transaction. Calls
    /// <see cref="BackfillRun.OnPage" /> after the commit, never reads past a tenant's
    /// <see cref="EventRangeCursor.StopAfter" />, and stores the ceiling as the cursor on a tenant's last page.
    /// </para>
    /// <para>
    /// Cancelling stops after the page in flight. Building a new run from the marks resumes after the stored cursor.
    /// </para>
    /// </remarks>
    /// <returns>The totals of each tenant for this call, in the order of <see cref="BackfillRun.Cursors" />.</returns>
    Task<IReadOnlyList<BackfillProgress>> RunBackfillAsync(BackfillRun run, CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not run projection backfills (jasperfx#1222).");
}

public interface IEventStore<TOperations, TQuerySession> : IEventStore where TOperations : TQuerySession, IStorageOperations
{
    IEventRegistry Registry { get; }

    /// <summary>
    /// Answered from <see cref="Registry" />, which every store already has, so none of them has to write
    /// this (jasperfx#1052).
    /// </summary>
    StreamIdentity IEventStore.StreamIdentity => Registry.StreamIdentity;

    /// <summary>
    /// What this store's daemon addresses a projected type by. The stores do not agree on what that is,
    /// so a consumer wanting an identity type wants <see cref="IEventStore.IdentityTypeFor" />.
    /// </summary>
    Type IdentityTypeForProjectedType(Type aggregateType);
    
    string DefaultDatabaseName { get; }
    ErrorHandlingOptions ContinuousErrors { get; }
    ErrorHandlingOptions RebuildErrors { get; }

    IReadOnlyList<AsyncShard<TOperations, TQuerySession>> AllShards();

    /// <summary>
    ///     marten#6420: <see cref="AllShards" /> without the versions that are held, see
    ///     <see cref="AsyncOptions.StartWhenReleased" />. Whatever decides which agents should run, or which shards
    ///     to wait for, uses this list. It reads no database; call
    ///     <see cref="Projections.ProjectionRollouts.RefreshAsync" /> first to see releases made by another process.
    /// </summary>
    IReadOnlyList<AsyncShard<TOperations, TQuerySession>> StartableShards()
        => AllShards().Where(x => !x.Options.WaitsForRelease || ProjectionRollouts?.IsReleased(x.Name) == true)
            .ToList();

    /// <summary>
    ///     jasperfx#619: how far behind each registered projection/subscription cell is on
    ///     <paramref name="database" />, at the version registered right now. Supplies
    ///     <see cref="AllShards" /> — "registered sources at their current version" — to
    ///     <see cref="IEventDatabase.FetchProjectionLagAsync(IReadOnlyList{ShardName},CancellationToken)" />,
    ///     which is where the correlation and its caveats are documented.
    /// </summary>
    Task<IReadOnlyList<ProjectionLag>> FetchProjectionLagAsync(IEventDatabase database, CancellationToken token = default)
        => database.FetchProjectionLagAsync(registeredShardNames(includeCompositeMembers: true), token);

    /// <summary>
    ///     jasperfx#619: the lag of the cells addressed by <paramref name="name" /> on
    ///     <paramref name="database" />. A tenant-scoped read is a tenant-qualified shard name.
    /// </summary>
    Task<IReadOnlyList<ProjectionLag>> FetchProjectionLagAsync(IEventDatabase database, ShardName name,
        CancellationToken token = default)
        => database.FetchProjectionLagAsync(registeredShardNames(includeCompositeMembers: true), name, token);

    /// <summary>
    ///     jasperfx#815 — satisfies the non-generic <see cref="IEventStore.RegisteredShardNames" /> from the
    ///     registry every store already exposes here, so a store-agnostic consumer can ask what is registered
    ///     without naming a closed generic. Implemented on the interface rather than on each store so no
    ///     store has to change.
    /// </summary>
    IReadOnlyList<ShardName> IEventStore.RegisteredShardNames() => registeredShardNames(includeCompositeMembers: false);

    /// <summary>
    ///     jasperfx#1080 — the registry, with each composite's constituents after it when asked for.
    /// </summary>
    IReadOnlyList<ShardName> IEventStore.RegisteredShardNames(bool includeCompositeMembers)
        => registeredShardNames(includeCompositeMembers);

    /// <summary>
    ///     marten#6006: called by the daemon when it is about to start a shard on a database, before it reads
    ///     where the shard starts. A store that tracks projection definitions compares the running definition
    ///     with the stored one here. The default does nothing.
    /// </summary>
    /// <param name="database">The database the shard starts on.</param>
    /// <param name="name">The shard, with its version and, under per-tenant partitioning, its tenant.</param>
    /// <param name="mode">
    ///     <see cref="ShardExecutionMode.Continuous" />, or <see cref="ShardExecutionMode.Rebuild" /> for an agent
    ///     that follows the store in rebuild mode. The replay of a projection rebuild does not come through here,
    ///     and neither does the restart of a subscription that was rewound.
    /// </param>
    /// <param name="token">Cancelled when the daemon stops.</param>
    /// <remarks>
    ///     <para>
    ///     An exception thrown here is a failed start of this one shard, and the other shards start as usual. It
    ///     is logged and kept, and a start of the shard by name throws a <see cref="ShardStartException" /> with
    ///     the reason <see cref="ShardStartFailureReason.Faulted" /> and this exception as its
    ///     <see cref="Exception.InnerException" />. The next start asks again.
    ///     </para>
    ///     <para>
    ///     To refuse a shard on purpose, throw a
    ///     <see cref="Projections.Definitions.ProjectionDefinitionChangedException" />. The reason is then
    ///     <see cref="ShardStartFailureReason.DefinitionChanged" />, with that exception inside, so a caller can tell
    ///     it from a fault. It is logged as a warning once for each description and not as an error on every
    ///     attempt.
    ///     </para>
    ///     <para>
    ///     It runs after the checks that refuse a start outright: a version that waits for its release, and an
    ///     unfinished rebuild by identity (<see cref="ShardStartFailureReason.RebuildIncomplete" />). A shard
    ///     refused there never reaches this step. It is called once for every start that gets this far, also a
    ///     restart, and for a subscription's shard as well as a projection's
    ///     (<see cref="ShardName.Name" /> is the registered name either way). It is awaited under the daemon's
    ///     agent registry lock, so it should be one small read or write.
    ///     </para>
    /// </remarks>
    Task BeforeShardStartAsync(IEventDatabase database, ShardName name, ShardExecutionMode mode,
        CancellationToken token)
        => Task.CompletedTask;

    /// <summary>
    ///     marten#6006: called by the daemon once when a rebuild of a projection has finished on a database:
    ///     every document of the projection there was built again from its events. A store that tracks
    ///     projection definitions records the running definition as the one the documents were built under.
    ///     The default does nothing.
    /// </summary>
    /// <param name="database">The database the projection was rebuilt on.</param>
    /// <param name="projectionName">The projection's registered name. For a composite, the composite's.</param>
    /// <param name="tenantId">
    ///     The tenant when the rebuild was for one tenant, and then only that tenant's documents were built
    ///     again. Null when the rebuild covered the projection in the whole database.
    /// </param>
    /// <param name="token">The token the rebuild was given.</param>
    /// <remarks>
    ///     <para>
    ///     Called for a rebuild by sequence and for a rebuild by identity, and for
    ///     <see cref="IProjectionDaemon.ResumeRebuildAsync(string,string,CancellationToken)" /> when it finishes
    ///     what an interrupted rebuild by identity left. Not called for a rebuild that failed, timed out, was
    ///     cancelled or abandoned, and not for one that did nothing because the store holds no events.
    ///     </para>
    ///     <para>
    ///     Under per-tenant event partitioning a rebuild of the whole store rebuilds tenant by tenant. It is
    ///     reported once at the end, with a null tenant. A resumed rebuild is reported per tenant it finished,
    ///     because it cannot know that the tenants it never reached were rebuilt.
    ///     </para>
    ///     <para>
    ///     The rebuild is done when this runs. An exception thrown here is logged as an error and does not fail
    ///     the rebuild.
    ///     </para>
    /// </remarks>
    Task AfterProjectionRebuiltAsync(IEventDatabase database, string projectionName, string? tenantId,
        CancellationToken token)
        => Task.CompletedTask;

    /// <summary>
    ///     jasperfx#1572: the store that the agents of a copy are built with. Whatever a projection reads or writes
    ///     through it goes to the tables that are not live; everything else is this store's. Its
    ///     <see cref="ErrorHandlingOptions(ShardExecutionMode)" /> answers
    ///     <see cref="Daemon.ErrorHandlingOptions.ForCopy" /> of the continuous settings for every mode.
    /// </summary>
    /// <remarks>
    ///     The shards it is asked to run have the copy's name (<see cref="ShardName.IsCopy" />), and
    ///     <see cref="ShardName.ForLive" /> is the registered one. Their batches are always
    ///     <see cref="ShardExecutionMode.Rebuild" />, so they raise no side effects. They must not write anything that
    ///     the live shard shares.
    /// </remarks>
    IEventStore<TOperations, TQuerySession> StoreForCopy(IEventDatabase database, ProjectionCopyRecord copy)
        => throw new NotSupportedException(
            $"{GetType().FullName} has no projection switchovers (jasperfx#1572).");

    /// <summary>
    ///     jasperfx#1575: satisfies the non-generic <see cref="IEventStore.ProjectionDefinitions" /> from
    ///     <see cref="AllShards" />, which holds every async projection. Inline projections are not in it: a
    ///     store that has them overrides the member from its projection graph.
    /// </summary>
    /// <summary>
    ///     jasperfx#1569: satisfies <see cref="IEventStore.DescribeRebuiltProjection" /> from <see cref="AllShards" />,
    ///     members of composites included.
    /// </summary>
    (IdentityAccessClass? IdentitySource, string? CompositeName) IEventStore.DescribeRebuiltProjection(string projectionName)
    {
        foreach (var source in AllShards().Select(x => x.Factory).Distinct())
        {
            if (source is Subscriptions.ISubscriptionSource { Name: var name } && name == projectionName)
            {
                return ((source as IHasIdentityAccess)?.IdentityAccess.Class, null);
            }

            if (source is CompositeProjection<TOperations, TQuerySession> composite)
            {
                foreach (var member in composite.AllProjections())
                {
                    if (member.Name == projectionName)
                    {
                        return ((member as IHasIdentityAccess)?.IdentityAccess.Class, composite.Name);
                    }
                }
            }
        }

        return (null, null);
    }

    IReadOnlyList<Projections.Definitions.ProjectionDefinition> IEventStore.ProjectionDefinitions()
    {
        return Projections.Definitions.ProjectionDefinition.ForAll(AllShards()
            .Select(shard => shard.Factory)
            .OfType<Subscriptions.ISubscriptionSource>());
    }

    /// <summary>
    ///     marten#5247: satisfies the non-generic <see cref="IEventStore.CompositeKeepReports" /> from
    ///     <see cref="AllShards" />. A composite projection is always async, so none is missing there.
    /// </summary>
    IReadOnlyList<Projections.Definitions.CompositeKeepReport> IEventStore.CompositeKeepReports(
        IEnumerable<Projections.Definitions.ProjectionDefinition> earlier)
    {
        var store = Subject.ToString();
        return Projections.Definitions.CompositeKeepReport.ForAll(AllShards().Select(shard => shard.Factory)
                .OfType<Subscriptions.ISubscriptionSource>(), earlier)
            .Select(x => x with { Store = store }).ToArray();
    }

    /// <summary>
    ///     marten#6004: satisfies the non-generic <see cref="IEventStore.AsyncShardNamesFor" /> from
    ///     <see cref="AllShards" />, matching the source's implementation type or any type it publishes.
    /// </summary>
    IReadOnlyList<ShardName> IEventStore.AsyncShardNamesFor(Type projectionOrPublishedType)
    {
        ArgumentNullException.ThrowIfNull(projectionOrPublishedType);

        return AllShards()
            .Where(shard => shard.Factory is Subscriptions.ISubscriptionSource source && source.ImplementationType == projectionOrPublishedType
                            || shard.Factory is IPublishesTypes publisher && publisher.PublishedTypes().Contains(projectionOrPublishedType))
            .Select(x => x.Name)
            .ToList();
    }

    /// <remarks>
    ///     jasperfx#1080: a composite registers one shard under its own name, but each of its members writes
    ///     its own progression row, named by <see cref="CompositeProjection{TOperations,TQuerySession}.ConstituentShardNames" />.
    ///     With <paramref name="includeCompositeMembers" /> they are listed after their composite, carrying
    ///     <see cref="ShardName.CompositeParentName" /> and <see cref="ShardName.StageNumber" />; without them a
    ///     consumer reads every constituent's row as belonging to nothing registered. The projection lag read
    ///     includes them for that reason. The plain registry does not: a member is not a startable shard, and
    ///     neither is a held version (marten#6420).
    /// </remarks>
    private IReadOnlyList<ShardName> registeredShardNames(bool includeCompositeMembers)
    {
        var names = new List<ShardName>();
        foreach (var shard in includeCompositeMembers ? AllShards() : StartableShards())
        {
            names.Add(shard.Name);
            if (includeCompositeMembers && shard.Factory is CompositeProjection<TOperations, TQuerySession> composite)
            {
                names.AddRange(composite.ConstituentShardNames(shard.Name));
            }
        }

        return names;
    }


    /// <summary>
    /// TimeProvider used for event timestamping metadata. Replace for controlling the timestamps
    /// in testing
    /// </summary>
    public TimeProvider TimeProvider { get; }
    
    AutoCreate AutoCreateSchemaObjects { get; }

    Task RewindSubscriptionProgressAsync(IEventDatabase database, string subscriptionName, CancellationToken token, long? sequenceFloor);

    Task RewindAgentProgressAsync(IEventDatabase database, string shardName, CancellationToken token, long sequenceFloor);

    /// <summary>
    /// Tear down all stored projection data and the projection progression
    /// </summary>
    /// <param name="database"></param>
    /// <param name="subscriptionName"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task TeardownExistingProjectionStateAsync(IEventDatabase database, string subscriptionName,
        CancellationToken token);
    
    /// <summary>
    /// jasperfx#1571: what happens before a rebuild, <see cref="TeardownExistingProjectionStateAsync" /> or for one
    /// tenant <see cref="DeleteProjectionProgressAsync(IEventDatabase,string,string?,CancellationToken)" />, except that
    /// the projection's slice index stays: the rebuild that follows reads the identities and their events from it.
    /// Called only for a store that answers true to <see cref="IEventStore.SupportsRebuildByIdentityFor" /> for
    /// <see cref="IdentityAccessClass.SliceIndex" />.
    /// </summary>
    /// <param name="database"></param>
    /// <param name="subscriptionName"></param>
    /// <param name="tenantId">The tenant whose shards are rebuilt, or null for all of the projection</param>
    /// <param name="token"></param>
    Task TeardownKeepingSliceIndexAsync(IEventDatabase database, string subscriptionName, string? tenantId,
        CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not rebuild a projection from its slice index (jasperfx#1571).");

    /// <summary>
    /// Delete *only* any persisted projection progress data
    /// </summary>
    /// <param name="database"></param>
    /// <param name="subscriptionName"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task DeleteProjectionProgressAsync(IEventDatabase database, string subscriptionName,
        CancellationToken token);

    /// <summary>
    /// Delete *only* any persisted projection progress data for a single tenant partition.
    /// A null <paramref name="tenantId"/> is store-global and delegates to the tenant-less
    /// overload (today's behavior). Event stores that implement per-tenant partitioning
    /// override this; the default throws for a non-null tenant. See jasperfx#407.
    /// </summary>
    Task DeleteProjectionProgressAsync(IEventDatabase database, string subscriptionName, string? tenantId,
        CancellationToken token)
        => tenantId == null
            ? DeleteProjectionProgressAsync(database, subscriptionName, token)
            : throw new NotSupportedException(
                "Per-tenant DeleteProjectionProgressAsync is not implemented on this IEventStore. Use an event store that implements per-tenant partitioning.");

    ValueTask<IProjectionBatch<TOperations, TQuerySession>> StartProjectionBatchAsync(EventRange range,
        IEventDatabase database, ShardExecutionMode mode, AsyncOptions projectionOptions, CancellationToken token);
    
    IEventLoader BuildEventLoader(IEventDatabase database, ILogger loggerFactory, EventFilterable filtering,
        AsyncOptions shardOptions);

    /// <summary>
    /// Build an event loader for a specific shard. Stores that opt into per-tenant partitioning should
    /// consume <paramref name="shardName" />.TenantId to scope event loading to a single tenant's
    /// partition when non-null. Default behavior stays partition-agnostic and ignores it, delegating to
    /// the shard-less overload — so out-of-tree stores keep compiling. jasperfx#407 Phase 2c.
    /// </summary>
    IEventLoader BuildEventLoader(IEventDatabase database, ILogger loggerFactory, EventFilterable filtering,
        AsyncOptions shardOptions, ShardName shardName)
        => BuildEventLoader(database, loggerFactory, filtering, shardOptions);

    TOperations OpenSession(IEventDatabase database);
    TOperations OpenSession(IEventDatabase database, string tenantId);
    ErrorHandlingOptions ErrorHandlingOptions(ShardExecutionMode mode);

    /// <summary>
    /// jasperfx#1256: the store's Polly pipeline, which the async daemon builds each projection batch through. When
    /// building a batch fails transiently -- a connection pool timeout, a deadlock, a dropped connection, in one slice,
    /// in several, or outside the slices while starting the batch, loading snapshots or enriching events -- the daemon
    /// builds it again for as long as this pipeline retries, under every <see cref="Daemon.ErrorHandlingOptions.ApplyErrors" />
    /// policy. When the pipeline gives up, the shard pauses with <see cref="Daemon.ShardFailure.IsTransient" /> true, so a
    /// supervisor can restart it later.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The daemon only hands the pipeline a failure that <see cref="ProjectionExceptions.IsExceptionTransient" /> calls
    /// transient and that is not a <see cref="ProjectionExceptions.IsSystemicDatabaseFailure">systemic database failure</see>.
    /// Anything else goes straight to the error policy (park, pause or skip). The pipeline's own <c>ShouldHandle</c>
    /// still decides whether a failure it is handed is retried. Several slices failing at once are handed over as the
    /// first slice's exception, so a predicate keyed on the driver's exception type sees the driver's exception rather
    /// than an <see cref="AggregateException" />.
    /// </para>
    /// <para>
    /// Only a standalone batch is built again. A member of a composite projection writes into its parent's batch, which
    /// a second build of the member would write into twice.
    /// </para>
    /// <para>
    /// The default is <see cref="ResiliencePipeline.Empty" />, which never retries: a transient failure pauses the shard
    /// at once, as it did before.
    /// </para>
    /// </remarks>
    ResiliencePipeline ResiliencePipeline => ResiliencePipeline.Empty;

    /// <summary>
    /// jasperfx#1201: can this store re-fold one identity of a single-stream projection inside the daemon
    /// (<see cref="IProjectionDaemon.RebuildIdentityAsync(string, string?, object, CancellationToken)" />)? A store
    /// that answers true implements <see cref="LoadEventsForIdentityRebuildAsync" />, its projection storage
    /// implements <see cref="IProjectionStorage{TDoc,TId}.HardDeleteById" />, and its projection batch records
    /// progression for an empty range <c>(C, C]</c>, which is how an idle shard carries a rebuild.
    /// </summary>
    bool SupportsIdentityRebuild => false;

    /// <summary>
    /// jasperfx#1573: can this store rebuild one document of a composite's member while the composite runs? It then
    /// implements everything <see cref="SupportsIdentityRebuild" /> asks for in the batch of a composite too, and reads a
    /// member's events with <see cref="LoadEventsForIdentityAsync" />. False by default, which refuses the request.
    /// </summary>
    bool SupportsIdentityRebuildInComposites => false;

    /// <summary>
    /// marten#6003: can this store park a failing identity of an async projection? A store that answers true
    /// implements <see cref="IProjectionBatch.ParkIdentity" /> and <see cref="IProjectionBatch.UnparkIdentity" /> on
    /// its projection batch, and the parked-identity reads on <see cref="IEventDatabase" />
    /// (<see cref="IEventDatabase.LoadParkedIdentitiesAsync" /> and its siblings), and
    /// <see cref="SupportsIdentityRebuild" />, because replaying a parked identity is a per-identity rebuild. A store
    /// that answers false treats <see cref="ProjectionErrorAction.Park" /> as <see cref="ProjectionErrorAction.Pause" />.
    /// </summary>
    bool SupportsParkedIdentities => false;

    /// <summary>
    /// jasperfx#1201: one stream's events for a per-identity re-fold, in sequence order, read with the same rules
    /// the store's daemon event loader applies to the projection. See <see cref="IdentityRebuildEventRequest" />.
    /// </summary>
    Task<IReadOnlyList<IEvent>> LoadEventsForIdentityRebuildAsync(IEventDatabase database,
        IdentityRebuildEventRequest request, CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not load events for a per-identity projection rebuild (jasperfx#1201).");

    /// <summary>
    /// marten#6003: can this store read one identity's events from <paramref name="source" />
    /// (<see cref="LoadEventsForIdentityAsync" />)? <see cref="IdentityEventSource.Stream" /> comes with
    /// <see cref="SupportsIdentityRebuild" />. A store that answers true for <see cref="IdentityEventSource.SliceIndex" />
    /// also writes the index (<see cref="IProjectionBatch.AppendSliceIndex" />), prunes it
    /// (<see cref="IEventDatabase.PruneSliceIndexAsync" />), clears it with the projection's rebuild teardown, a rewind
    /// (rows above the new floor), a tenant's removal and a retired version's eject, and implements the event-range marks.
    /// A multi-stream projection whose source the store can't read does not park: it falls back to pausing.
    /// </summary>
    bool SupportsIdentityEventSource(IdentityEventSource source)
        => source == IdentityEventSource.Stream && SupportsIdentityRebuild;

    /// <summary>
    /// marten#6003: the events one source holds for one identity, for parking, replaying and rebuilding one identity of
    /// a multi-stream projection and for the single-identity stepper. See <see cref="IdentityEventLoadRequest" /> for
    /// what each source reads. The default reads <see cref="IdentityEventSource.Stream" /> through
    /// <see cref="LoadEventsForIdentityRebuildAsync" /> and refuses the rest.
    /// </summary>
    Task<IReadOnlyList<IEvent>> LoadEventsForIdentityAsync(IEventDatabase database, IdentityEventLoadRequest request,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Source == IdentityEventSource.Stream && request.Identity != null && request.TenantId != null)
        {
            return LoadEventsForIdentityRebuildAsync(database,
                new IdentityRebuildEventRequest(request.TenantId, request.Identity, request.AfterSequence,
                    request.Ceiling, request.Limit)
                {
                    EventTypes = request.EventTypes,
                    IncludeArchivedEvents = request.IncludeArchivedEvents,
                    SkipSerializationErrors = request.SkipSerializationErrors
                }, token);
        }

        throw new NotSupportedException(
            $"{GetType().FullName} does not read one identity's events from the {request.Source} source (marten#6003).");
    }

    /// <summary>
    /// marten#6003: one page of the events a projection gave one identity, in sequence order, read from wherever that
    /// projection's identities can be found (<see cref="IdentityAccess" />): its stream, its DCB tag, its slice index,
    /// or, for a projection that can only be scanned, a scan of <see cref="IdentityEventsRequest.ScanWindow" /> events.
    /// The contract behind the single-identity stepper (CritterWatch). Works from any process; reads only.
    /// </summary>
    /// <exception cref="InvalidOperationException">The projection's identities can only be found by scanning and the
    /// request gives no <see cref="IdentityEventsRequest.ScanWindow" />, or its slice index does not reach back to
    /// <see cref="IdentityEventsRequest.AfterSequence" />.</exception>
    Task<IdentityEventPage> LoadIdentityEventsAsync(IEventDatabase database, IdentityEventsRequest request,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(request);

        var shard = AllShards().FirstOrDefault(x => x.Name.Name == request.ProjectionName)
                    ?? throw new ArgumentOutOfRangeException(nameof(request),
                        $"Unknown projection '{request.ProjectionName}'.");

        if (shard.Factory is not Aggregation.IIdentityEventReader<TOperations, TQuerySession> reader)
        {
            throw new NotSupportedException(
                $"Projection '{request.ProjectionName}' is not an aggregation projection, so it has no identities to read events for.");
        }

        return reader.LoadIdentityEventsAsync(this, database, request, token);
    }
}