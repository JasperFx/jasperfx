using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Descriptors;
using JasperFx.Events.Daemon;
using JasperFx.Events.Documents;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Multi-database tenancy types

public record MdtParcelShipped(string Port);

/// <summary>An asynchronous snapshot, so a daemon has something to project in each tenant's database.</summary>
public partial class MdtShipmentTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(MdtParcelShipped e) => Count++;
}

/// <summary>A plain document, written under one tenant and read back from each database.</summary>
public class MdtParcel
{
    public Guid Id { get; set; }
    public string Label { get; set; } = string.Empty;
}

#endregion

/// <summary>
/// Database-per-tenant tenancy as a store presents it (jasperfx#1488, part 3): which database a tenant
/// resolves to, that a tenant's documents and events land in that database and no other, read-your-writes
/// positions that name their database, and a query run across every database.
/// </summary>
/// <remarks>
/// <para>
/// Ported from tests all three stores kept by hand: <c>find_database_for_tenant</c> and
/// <c>query_across_all_databases</c> (Marten's <c>MultiTenancyTests</c>, Polecat's
/// <c>Polecat.MultiTenancyTests</c>, Fisher's <c>query_across_all_databases</c>), plus the store-agnostic
/// halves of Marten's <c>read_your_writes_per_database</c>, <c>using_per_database_multitenancy</c> and
/// <c>using_database_per_tenant</c>.
/// </para>
/// <para>
/// Three tenants, three databases, through <see cref="ComplianceStoreConfig.TenantDatabases" />: the fixture owns
/// the physical databases. The names are this suite's own, so it never shares a database with the explorer
/// arms (<see cref="DatabasePerTenantExplorerCompliance{TFixture,TOperations,TQuerySession}" />), and a consumer
/// that wants them dropped after a run finds them in <see cref="DatabaseNames" />.
/// </para>
/// <para>
/// Master-table tenancy is an axis (jasperfx#1562): a fixture that declares
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsMasterTableTenancy" /> and turns on
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.MasterTableTenancyAxis" /> runs every fact here
/// again against a store that reads the tenant-to-database map from its master table. That is the only coverage of
/// Marten's <c>read_your_writes_per_database</c>, which ran its three facts under master-table tenancy.
/// </para>
/// <para>
/// Left with the stores: how a store provisions a tenant's database (single-server tenancy creating databases
/// on demand, a custom tenancy), and whether a tenant may be moved onto a session for another database. Those are
/// configuration shapes the store-neutral config cannot describe, not behaviour of an already-built store.
/// </para>
/// </remarks>
[RequiresCapability("SupportsMultipleDatabases")]
public abstract class MultiDatabaseTenancyCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    public const string Red = "mdt_red";
    public const string Green = "mdt_green";
    public const string Blue = "mdt_blue";

    /// <summary>
    /// The logical database names this suite asks for: one per tenant, then the two the conjoined facts share their
    /// tenants across (jasperfx#1534).
    /// </summary>
    public static readonly IReadOnlyList<string> DatabaseNames =
    [
        "compliance_mdt_red", "compliance_mdt_green", "compliance_mdt_blue",
        "compliance_mdt_conjoined_one", "compliance_mdt_conjoined_two"
    ];

    /// <summary>jasperfx#1534: co-located with <see cref="Beta" /> in the first conjoined database.</summary>
    public const string Alpha = "mdt_alpha";

    /// <summary>jasperfx#1534: co-located with <see cref="Alpha" /> in the first conjoined database.</summary>
    public const string Beta = "mdt_beta";

    /// <summary>jasperfx#1534: alone in the second conjoined database.</summary>
    public const string Gamma = "mdt_gamma";

    private static readonly string[] ConjoinedTenants = [Alpha, Beta, Gamma];

    private static readonly string[] Tenants = [Red, Green, Blue];

    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_multi_database";
        config.EnableExtendedProgressionTracking = true;

        config.AddEventType<MdtParcelShipped>();
        config.Snapshot<MdtShipmentTally>(SnapshotLifecycle.Async);

        for (var i = 0; i < Tenants.Length; i++)
        {
            config.AssignTenantToDatabase(Tenants[i], DatabaseNames[i]);
        }
    };

    /// <summary>
    /// jasperfx#1534: several tenants per database, every document and event conjoined — what Marten, Polecat and Fisher
    /// each set up by hand for their own <c>query_across_all_databases</c> conjoined and sharded classes.
    /// </summary>
    private static readonly Action<ComplianceStoreConfig> _conjoinedConfiguration = config =>
    {
        config.SchemaName = "compliance_multi_database_conjoined";
        config.ConjoinedEventTenancy = true;
        config.AllDocumentsConjoined = true;

        config.AddEventType<MdtParcelShipped>();

        config.AssignTenantToDatabase(Alpha, DatabaseNames[3]);
        config.AssignTenantToDatabase(Beta, DatabaseNames[3]);
        config.AssignTenantToDatabase(Gamma, DatabaseNames[4]);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private void skipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsMultipleDatabases,
            "This event store fixture cannot build a store backed by more than one database.");

    private void skipUnlessQueryAcross()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsQueryAcrossAllDatabases,
            "This event store cannot run one query across every database.");
    }

    private void skipUnlessReadYourWrites(bool daemon)
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsReadYourWrites,
            "This event store does not record the position of a session's appends.");
        if (daemon)
        {
            Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
                "This event store has no asynchronous projection daemon.");
        }
    }

    private IEventStore<TOperations, TQuerySession> TheStore
        => (IEventStore<TOperations, TQuerySession>)theFixture.EventStore;

    private ValueTask<IEventDatabase> databaseForAsync(string tenantId) => theFixture.DatabaseForTenantAsync(tenantId);

    private async Task<TOperations> openSessionAsync(string tenantId)
        => TheStore.OpenSession(await databaseForAsync(tenantId), tenantId);

    private async Task<EventStorePosition> appendAsync(string tenantId, int count)
    {
        await using var session = await openSessionAsync(tenantId);
        for (var i = 0; i < count; i++)
        {
            EventsFor(session).StartStream<MdtShipmentTally>(Guid.NewGuid(), new MdtParcelShipped($"{tenantId}-{i}"));
        }

        await SaveChangesAsync(session);
        return session.LastAppendedPosition.ShouldNotBeNull();
    }

    /// <summary>One parcel for the first tenant, two for the second, three for the third.</summary>
    private async Task storeParcelsAsync()
    {
        for (var i = 0; i < Tenants.Length; i++)
        {
            await using var session = await openSessionAsync(Tenants[i]);
            for (var n = 0; n <= i; n++)
            {
                StoreDocument(session, new MdtParcel { Id = Guid.NewGuid(), Label = $"{Tenants[i]}-{n}" });
            }

            await SaveChangesAsync(session);
        }
    }

    private Task<IReadOnlyList<T>> queryAcrossAsync<T>(
        Func<IDocumentReadOperations, string, CancellationToken, Task<IReadOnlyList<T>>> query,
        int maxParallelism = 8)
        => theFixture.QueryAcrossAllDatabasesAsync(query, maxParallelism, null, Cancellation);

    private Task<IReadOnlyList<T>> queryTenantsAsync<T>(
        Func<IDocumentReadOperations, string, CancellationToken, Task<IReadOnlyList<T>>> query,
        params string[] tenantIds)
        => theFixture.QueryAcrossAllDatabasesAsync(query, 8, tenantIds, Cancellation);

    private static Task<IReadOnlyList<MdtParcel>> allParcelsAsync(IDocumentReadOperations session,
        CancellationToken token)
        => session.Query<MdtParcel>().ToListAsync(token);

    private static async Task stopAsync(IProjectionDaemon daemon)
    {
        await daemon.StopAllAsync().ConfigureAwait(false);
        (daemon as IDisposable)?.Dispose();
    }

    /// <summary>
    /// A precondition, so that the isolation facts below cannot pass vacuously against one database.
    /// </summary>
    [Fact]
    public async Task the_store_has_a_database_per_tenant()
    {
        skipUnlessSupported();

        var databases = await EventStore.AllDatabases();
        databases.Select(x => x.Identifier).Distinct().Count().ShouldBe(Tenants.Length);
        EventStore.DatabaseCardinality.ShouldNotBe(DatabaseCardinality.Single);

        var resolved = new List<string>();
        foreach (var tenant in Tenants)
        {
            resolved.Add((await databaseForAsync(tenant)).Identifier);
        }

        resolved.Distinct().Count().ShouldBe(Tenants.Length);
    }

    /// <summary>Marten's, Polecat's and Fisher's <c>find_database_for_tenant</c>.</summary>
    [Fact]
    public async Task find_database_for_tenant_resolves_each_tenant_to_its_own_database()
    {
        skipUnlessSupported();

        foreach (var tenant in Tenants)
        {
            var found = await EventStore.FindDatabaseForTenantAsync(tenant, Cancellation);
            found.ShouldNotBeNull().Identifier.ShouldBe((await databaseForAsync(tenant)).Identifier);
        }
    }

    [Fact]
    public async Task find_database_for_tenant_answers_null_for_an_unknown_tenant_and_provisions_nothing()
    {
        skipUnlessSupported();

        var before = (await EventStore.AllDatabases()).Select(x => x.Identifier).OrderBy(x => x).ToList();

        (await EventStore.FindDatabaseForTenantAsync("mdt_never_seen", Cancellation)).ShouldBeNull();

        var after = (await EventStore.AllDatabases()).Select(x => x.Identifier).OrderBy(x => x).ToList();
        after.ShouldBe(before, "a lookup must not provision a database for a tenant it does not know");
    }

    /// <summary>The store-neutral half of Marten's <c>using_per_database_multitenancy</c>.</summary>
    [Fact]
    public async Task a_tenants_documents_live_only_in_its_database()
    {
        skipUnlessSupported();

        var parcel = new MdtParcel { Id = Guid.NewGuid(), Label = "red only" };
        await using (var session = await openSessionAsync(Red))
        {
            StoreDocument(session, parcel);
            await SaveChangesAsync(session);
        }

        await using (var red = await openSessionAsync(Red))
        {
            (await LoadDocumentAsync<MdtParcel>(red, parcel.Id)).ShouldNotBeNull().Label.ShouldBe("red only");
        }

        await using (var green = await openSessionAsync(Green))
        {
            (await LoadDocumentAsync<MdtParcel>(green, parcel.Id)).ShouldBeNull();
        }
    }

    /// <summary>
    /// Marten's <c>using_database_per_tenant</c>: with no tenant named there is no database to use, and the
    /// store says so rather than picking one.
    /// </summary>
    [Fact]
    public async Task a_session_that_names_no_tenant_is_refused()
    {
        skipUnlessSupported();

        await ShouldFailWithAsync(ComplianceExceptionKind.DefaultTenantUsageDisabled, async () =>
        {
            await using var session = theFixture.OpenSession();
            StoreDocument(session, new MdtParcel { Id = Guid.NewGuid(), Label = "nowhere" });
            await SaveChangesAsync(session);
        });
    }

    /// <summary>Marten's <c>read_your_writes_per_database.the_position_names_the_tenants_database</c>.</summary>
    [Fact]
    public async Task an_appended_position_names_the_tenants_database()
    {
        skipUnlessReadYourWrites(daemon: false);

        var red = await appendAsync(Red, 3);
        var green = await appendAsync(Green, 1);

        var redDatabase = await databaseForAsync(Red);
        var greenDatabase = await databaseForAsync(Green);

        red.DatabaseIdentifier.ShouldBe(redDatabase.Identifier);
        red.TenantId.ShouldBe(Red);
        red.Sequence.ShouldBe(await redDatabase.FetchHighestEventSequenceNumber(Cancellation));

        green.DatabaseIdentifier.ShouldBe(greenDatabase.Identifier);
        green.TenantId.ShouldBe(Green);
        green.Sequence.ShouldBe(await greenDatabase.FetchHighestEventSequenceNumber(Cancellation));
    }

    /// <summary>
    /// Marten's <c>read_your_writes_per_database.each_database_is_waited_on_by_its_own_progression</c>: one
    /// database being past a sequence says nothing about another's.
    /// </summary>
    [Fact]
    public async Task each_database_is_waited_on_by_its_own_progression()
    {
        skipUnlessReadYourWrites(daemon: true);

        var red = await appendAsync(Red, 3);
        var green = await appendAsync(Green, 1);

        var redDaemon = await EventStore.BuildProjectionDaemonAsync((await databaseForAsync(Red)).Identifier);
        try
        {
            await redDaemon.StartAllAsync();

            var forRed = await EventStore.WaitForProjectionsAsync(red, [typeof(MdtShipmentTally)], Generous,
                Cancellation);
            forRed.Reached.ShouldBeTrue(forRed.ToString());
        }
        finally
        {
            await stopAsync(redDaemon);
        }

        // Red's database is past green's sequence, which must not count for green
        var forGreen = await EventStore.WaitForProjectionsAsync(green, [typeof(MdtShipmentTally)],
            TimeSpan.FromMilliseconds(300), Cancellation);
        forGreen.TimedOut.ShouldBeTrue(forGreen.ToString());
        forGreen.Shards.Single().Sequence.ShouldBeNull();

        var greenDaemon = await EventStore.BuildProjectionDaemonAsync((await databaseForAsync(Green)).Identifier);
        try
        {
            await greenDaemon.StartAllAsync();

            (await EventStore.WaitForProjectionsAsync(green, [typeof(MdtShipmentTally)], Generous, Cancellation))
                .Reached.ShouldBeTrue();
        }
        finally
        {
            await stopAsync(greenDaemon);
        }
    }

    /// <summary>Marten's <c>read_your_writes_per_database.a_position_read_back_from_a_header_finds_its_database</c>.</summary>
    [Fact]
    public async Task a_position_read_back_from_its_text_finds_its_database()
    {
        skipUnlessReadYourWrites(daemon: true);

        var blue = await appendAsync(Blue, 2);
        var fromText = EventStorePosition.Parse(blue.ToString());

        var daemon = await EventStore.BuildProjectionDaemonAsync((await databaseForAsync(Blue)).Identifier);
        try
        {
            await daemon.StartAllAsync();

            var result = await EventStore.WaitForProjectionsAsync(fromText, [typeof(MdtShipmentTally)], Generous,
                Cancellation);
            result.Reached.ShouldBeTrue(result.ToString());
        }
        finally
        {
            await stopAsync(daemon);
        }
    }

    [Fact]
    public async Task query_across_all_databases_flattens_every_databases_results()
    {
        skipUnlessQueryAcross();
        await storeParcelsAsync();

        var parcels = await queryAcrossAsync<MdtParcel>((session, _, ct) => allParcelsAsync(session, ct), 2);

        parcels.Select(x => x.Label).OrderBy(x => x).ShouldBe(
        [
            "mdt_blue-0", "mdt_blue-1", "mdt_blue-2", "mdt_green-0", "mdt_green-1", "mdt_red-0"
        ]);
    }

    [Fact]
    public async Task query_across_all_databases_keeps_each_databases_results_together()
    {
        skipUnlessQueryAcross();
        await storeParcelsAsync();

        var parcels = await queryAcrossAsync<MdtParcel>((session, _, ct) => allParcelsAsync(session, ct), 3);

        // The labels are "<tenant>-<n>": once a tenant's run ends, it must not come back
        var tenants = parcels.Select(x => x.Label[..x.Label.LastIndexOf('-')]).ToList();
        var runs = tenants.Where((tenant, i) => i == 0 || tenants[i - 1] != tenant).ToList();
        runs.ShouldBe(runs.Distinct().ToList());
        runs.Count.ShouldBe(Tenants.Length);
    }

    [Fact]
    public async Task query_across_all_databases_hands_each_database_to_the_query_once()
    {
        skipUnlessQueryAcross();

        var seen = await queryAcrossAsync<string>((_, database, _) =>
            Task.FromResult<IReadOnlyList<string>>([database]));

        var all = await EventStore.AllDatabases();
        seen.ShouldBe(all.Select(x => x.Identifier), ignoreOrder: true);
        seen.Count.ShouldBe(Tenants.Length);
    }

    [Fact]
    public async Task query_across_named_tenants_visits_only_their_databases()
    {
        skipUnlessQueryAcross();
        await storeParcelsAsync();

        var seen = await queryTenantsAsync<string>((_, database, _) =>
            Task.FromResult<IReadOnlyList<string>>([database]), Green);
        seen.ShouldBe([(await databaseForAsync(Green)).Identifier]);

        var parcels = await queryTenantsAsync<MdtParcel>((session, _, ct) => allParcelsAsync(session, ct),
            Green, Blue);
        parcels.Select(x => x.Label).OrderBy(x => x)
            .ShouldBe(["mdt_blue-0", "mdt_blue-1", "mdt_blue-2", "mdt_green-0", "mdt_green-1"]);
    }

    [Fact]
    public async Task query_across_no_named_tenants_is_an_empty_result()
    {
        skipUnlessQueryAcross();

        var parcels = await queryTenantsAsync<MdtParcel>(
            (_, _, _) => throw new InvalidOperationException("never runs"));

        parcels.ShouldBeEmpty();
    }

    [Fact]
    public async Task query_across_an_unknown_tenant_is_refused_before_any_database_is_queried()
    {
        skipUnlessQueryAcross();

        var queried = 0;
        var ex = await Should.ThrowAsync<UnknownTenantIdException>(async () =>
            await queryTenantsAsync<MdtParcel>((_, _, _) =>
            {
                Interlocked.Increment(ref queried);
                return Task.FromResult<IReadOnlyList<MdtParcel>>([]);
            }, Red, "mdt_nobody"));

        ex.Message.ShouldContain("mdt_nobody");
        queried.ShouldBe(0);
    }

    [Fact]
    public async Task query_across_all_databases_never_runs_more_queries_at_once_than_the_limit()
    {
        skipUnlessQueryAcross();

        var running = 0;
        var peak = 0;

        await queryAcrossAsync<int>(async (_, _, ct) =>
        {
            var now = Interlocked.Increment(ref running);
            int current;
            while (now > (current = Volatile.Read(ref peak)))
            {
                if (Interlocked.CompareExchange(ref peak, now, current) == current) break;
            }

            await Task.Delay(100, ct);
            Interlocked.Decrement(ref running);
            return [];
        }, 2);

        // Three databases, two at a time: the limit is reached and never passed, as all three stores assert
        peak.ShouldBe(2);
    }

    [Fact]
    public async Task query_across_all_databases_fails_when_one_database_fails()
    {
        skipUnlessQueryAcross();

        var green = (await databaseForAsync(Green)).Identifier;

        // Only one database fails; the others answer
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await queryAcrossAsync<int>((_, database, _) =>
                database == green
                    ? throw new InvalidOperationException("boom")
                    : Task.FromResult<IReadOnlyList<int>>([1])));
    }

    [Fact]
    public async Task query_across_all_databases_refuses_a_parallelism_below_one()
    {
        skipUnlessQueryAcross();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () =>
            await queryAcrossAsync<int>((_, _, _) => Task.FromResult<IReadOnlyList<int>>([]), 0));
    }

    // ---------- jasperfx#1534: one query over every tenant in every database, under conjoined tenancy ----------
    //
    // The facts above hand the query one tenant per database, which cannot tell "reads the database" from "reads
    // every tenant in it". These put two tenants in one database, as the stores' own conjoined and sharded classes do.
    // That a tenant the store does not know is refused, and that naming no tenant is an empty result, are pinned
    // above and do not depend on the layout.

    private sealed record ConjoinedTenant(string TenantId, Guid ParcelId, Guid StreamId);

    private async Task<IReadOnlyDictionary<string, ConjoinedTenant>> conjoinedTenantsAsync()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsQueryAcrossAllDatabases && theFixture.SupportsQueryAcrossConjoinedTenants,
            "This event store cannot run one query across every tenant of every database.");

        await theFixture.ConfigureAsync(_conjoinedConfiguration);
        await theFixture.CleanEventDataAsync();

        var tenants = new Dictionary<string, ConjoinedTenant>();
        foreach (var tenantId in ConjoinedTenants)
        {
            var tenant = new ConjoinedTenant(tenantId, Guid.NewGuid(), Guid.NewGuid());

            await using var session = await openSessionAsync(tenantId);
            StoreDocument(session, new MdtParcel { Id = tenant.ParcelId, Label = tenantId });
            EventsFor(session).StartStream<MdtShipmentTally>(tenant.StreamId, new MdtParcelShipped(tenantId));
            await SaveChangesAsync(session);

            tenants[tenantId] = tenant;
        }

        return tenants;
    }

    private static IEnumerable<string> labels(IEnumerable<MdtParcel> parcels) => parcels.Select(x => x.Label).OrderBy(x => x);

    /// <summary>
    /// Marten's <c>a_plain_query_reads_every_tenant_in_every_database</c>, Polecat's
    /// <c>a_plain_query_reads_every_tenant_in_every_database_once</c>, Fisher's
    /// <c>a_plain_query_reads_every_tenant_in_every_file_once</c>.
    /// </summary>
    [Fact]
    public async Task query_across_all_databases_reads_every_co_located_tenant_once()
    {
        await conjoinedTenantsAsync();

        var visited = new List<string>();
        var parcels = await queryAcrossAsync<MdtParcel>((session, database, ct) =>
        {
            lock (visited) visited.Add(database);
            return allParcelsAsync(session, ct);
        });

        visited.Count.ShouldBe(2, "two databases, so two visits: once each");
        visited.Distinct().Count().ShouldBe(2);
        labels(parcels).ShouldBe([Alpha, Beta, Gamma]);
    }

    /// <summary>
    /// Marten's, Polecat's and Fisher's <c>tenant_ids_read_only_those_tenants_in_only_their_databases</c> and
    /// <c>tenant_ids_read_only_those_tenants</c>: a named tenant's database is visited, and the tenant it shares that
    /// database with is still left out, through LINQ, load and the event store alike.
    /// </summary>
    [Fact]
    public async Task query_across_named_tenants_reads_only_those_tenants_in_only_their_databases()
    {
        var tenants = await conjoinedTenantsAsync();

        var visited = new List<string>();
        var beta = await queryTenantsAsync<MdtParcel>((session, database, ct) =>
        {
            lock (visited) visited.Add(database);
            return allParcelsAsync(session, ct);
        }, Beta);

        visited.ShouldBe([(await databaseForAsync(Beta)).Identifier]);
        labels(beta).ShouldBe([Beta]);

        // Alpha shares Beta's database, and is left out of a query that names only Beta and Gamma
        var named = await queryTenantsAsync<MdtParcel>((session, _, ct) => allParcelsAsync(session, ct), Beta, Gamma);
        labels(named).ShouldBe([Beta, Gamma]);

        var loaded = await queryTenantsAsync<MdtParcel>((session, _, ct) =>
            session.LoadManyAsync<MdtParcel>(tenants.Values.Select(x => x.ParcelId), ct), Beta, Gamma);
        labels(loaded).ShouldBe([Beta, Gamma]);

        var alpha = await queryTenantsAsync<MdtParcel>(async (session, _, ct) =>
            await session.LoadAsync<MdtParcel>(tenants[Alpha].ParcelId, ct) is { } found ? [found] : [], Beta, Gamma);
        alpha.ShouldBeEmpty();

        var alphaStream = await queryTenantsAsync<IEvent>((session, _, ct) =>
            session.Events.FetchStreamAsync(tenants[Alpha].StreamId, token: ct), Beta, Gamma);
        alphaStream.ShouldBeEmpty();
    }

    /// <summary>
    /// Marten's <c>any_tenant_finds_every_tenants_rows_on_every_shard</c> and
    /// <c>tenant_is_one_of_in_the_query_still_applies</c>, Polecat's pair of the same, Fisher's
    /// <c>any_tenant_and_tenant_is_one_of_in_the_query_still_apply</c>.
    /// </summary>
    [Fact]
    public async Task any_tenant_and_tenant_is_one_of_still_apply_inside_a_query_across_databases()
    {
        await conjoinedTenantsAsync();

        var any = await queryAcrossAsync<MdtParcel>((session, _, ct) =>
            theFixture.QueryAllTenantsAcrossDatabasesAsync<MdtParcel>(session, ct));
        labels(any).ShouldBe([Alpha, Beta, Gamma]);

        var some = await queryAcrossAsync<MdtParcel>((session, _, ct) =>
            theFixture.QueryTenantsAcrossDatabasesAsync<MdtParcel>(session, [Beta, Gamma], ct));
        labels(some).ShouldBe([Beta, Gamma]);
    }

    /// <summary>Marten's, Polecat's and Fisher's <c>load_by_id_reads_every_tenant</c>.</summary>
    [Fact]
    public async Task load_by_id_reads_every_tenant_inside_a_query_across_databases()
    {
        var tenants = await conjoinedTenantsAsync();

        var one = await queryAcrossAsync<MdtParcel>(async (session, _, ct) =>
            await session.LoadAsync<MdtParcel>(tenants[Beta].ParcelId, ct) is { } found ? [found] : []);
        labels(one).ShouldBe([Beta]);

        var many = await queryAcrossAsync<MdtParcel>((session, _, ct) =>
            session.LoadManyAsync<MdtParcel>(tenants.Values.Select(x => x.ParcelId), ct));
        labels(many).ShouldBe([Alpha, Beta, Gamma]);

        var exists = await queryAcrossAsync<bool>(async (session, _, ct) =>
            [await session.CheckExistsAsync<MdtParcel>(tenants[Gamma].ParcelId, ct)]);
        exists.Count(x => x).ShouldBe(1, "the document exists in exactly one database");
    }

    /// <summary>
    /// Marten's and Polecat's <c>event_queries_read_every_tenant</c>, Fisher's
    /// <c>event_reads_cover_every_tenant_and_keep_each_events_own_tenant</c>, through the shared event store reads.
    /// </summary>
    [Fact]
    public async Task event_reads_inside_a_query_across_databases_cover_every_tenant_and_keep_each_events_tenant()
    {
        var tenants = await conjoinedTenantsAsync();

        foreach (var tenant in tenants.Values)
        {
            var events = await queryAcrossAsync<IEvent>((session, _, ct) =>
                session.Events.FetchStreamAsync(tenant.StreamId, token: ct));

            var single = events.ShouldHaveSingleItem();
            single.TenantId.ShouldBe(tenant.TenantId);
            single.Data.ShouldBe(new MdtParcelShipped(tenant.TenantId));
        }

        var tally = await queryAcrossAsync<MdtShipmentTally>(async (session, _, ct) =>
            await session.Events.AggregateStreamAsync<MdtShipmentTally>(tenants[Gamma].StreamId, token: ct) is { } found
                ? [found]
                : []);
        tally.ShouldHaveSingleItem().Count.ShouldBe(1);
    }

    /// <summary>
    /// Polecat's and Fisher's <c>ordinary_sessions_still_read_their_own_tenant</c>: whatever the query across databases
    /// did to read every tenant, a session opened for one tenant afterwards still reads only its own.
    /// </summary>
    [Fact]
    public async Task ordinary_sessions_still_read_only_their_own_tenant_after_a_query_across_databases()
    {
        var tenants = await conjoinedTenantsAsync();

        await queryAcrossAsync<MdtParcel>((session, _, ct) => allParcelsAsync(session, ct));

        await using var alpha = await openSessionAsync(Alpha);
        (await LoadDocumentAsync<MdtParcel>(alpha, tenants[Alpha].ParcelId)).ShouldNotBeNull().Label.ShouldBe(Alpha);
        (await LoadDocumentAsync<MdtParcel>(alpha, tenants[Beta].ParcelId)).ShouldBeNull(
            "Beta shares Alpha's database, and a session for Alpha must not read Beta's document");
        (await EventsFor(alpha).FetchStreamAsync(tenants[Beta].StreamId, token: Cancellation)).ShouldBeEmpty();
        (await EventsFor(alpha).FetchStreamAsync(tenants[Alpha].StreamId, token: Cancellation)).ShouldHaveSingleItem();
    }
}
