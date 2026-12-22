using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Multi-database daemon fixtures

public record TenantLedgerCredited;

public record TenantLedgerDebited;

/// <summary>Counts each kind of event it folds, so each tenant's document shows which database's events it saw.</summary>
public partial class TenantLedger
{
    public Guid Id { get; set; }
    public int Credits { get; set; }
    public int Debits { get; set; }

    public void Apply(TenantLedgerCredited e) => Credits++;

    public void Apply(TenantLedgerDebited e) => Debits++;
}

#endregion

/// <summary>
/// jasperfx#1482: the async daemon over a store with a database per tenant. A daemon built for a tenant runs against
/// that tenant's database: it projects that database's events into that database, and its progress lands there and
/// nowhere else. With the default tenant disabled, a daemon asked for without a tenant is refused.
/// </summary>
/// <remarks>
/// <para>
/// Ported from the copies each store keeps: Marten's <c>DaemonTests.MultiTenancy.multi_tenancy_by_database</c>
/// (<c>run_projections_end_to_end</c>, <c>build_daemon_for_database</c>, <c>fail_when_trying_to_create_daemon_with_no_tenant</c>),
/// Polecat's <c>daemon_agent_startup_multi_tenancy_tests</c> (<c>running_agents_process_events_on_their_own_tenant_database</c>,
/// <c>master_table_tenancy_requires_a_tenant_for_a_daemon</c>) and Fisher's <c>database_per_tenant</c>
/// (<c>each_tenants_events_are_projected_into_its_own_database</c>, <c>progress_is_recorded_per_tenant_database</c>,
/// <c>a_named_tenants_daemon_is_built_against_that_tenants_database</c>).
/// </para>
/// <para>
/// The daemons here are built with <see cref="IEventStore.BuildProjectionDaemonAsync(string?, Microsoft.Extensions.Logging.ILogger?)" />,
/// one per tenant, rather than through a hosted coordinator: the per-database daemon is the contract, and which
/// daemons a coordinator starts for which databases (master-table tenancy, tenants added at runtime) needs seams the
/// fixtures do not have yet. Marten's check of the physical connection's database name stays in Marten; the
/// portable form of it is where the progress lands.
/// </para>
/// <para>
/// Gated by <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsMultipleDatabases" />, the
/// same gate as the multi-database explorer arms, which also means each fact checks the store really has two
/// databases before asserting isolation between them.
/// </para>
/// </remarks>
public abstract class MultiDatabaseDaemonCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private const string TenantA = "northwind";
    private const string TenantB = "contoso";

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_multi_db_daemon";
        config.AddEventType<TenantLedgerCredited>();
        config.AddEventType<TenantLedgerDebited>();
        config.Snapshot<TenantLedger>(SnapshotLifecycle.Async);

        config.AssignTenantToDatabase(TenantA, "compliance_daemon_tenant_a");
        config.AssignTenantToDatabase(TenantB, "compliance_daemon_tenant_b");
    };

    private static readonly Action<ComplianceStoreConfig> _noDefaultTenantConfiguration = config =>
    {
        _configuration(config);
        config.DisableDefaultTenantUsage = true;
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private IEventStore<TOperations, TQuerySession> TheStore
        => (IEventStore<TOperations, TQuerySession>)theFixture.EventStore;

    private readonly List<IProjectionDaemon> _daemons = new();

    public override async ValueTask DisposeAsync()
    {
        foreach (var daemon in _daemons)
        {
            try
            {
                await daemon.StopAllAsync();
            }
            catch
            {
                // Teardown noise must not mask a fact's assertion, as in StopDaemonAsync
            }

            daemon.Dispose();
        }

        await base.DisposeAsync();
    }

    private async Task skipUnlessSupportedAsync()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");
        Assert.SkipUnless(theFixture.SupportsMultipleDatabases,
            "This event store fixture cannot build a store backed by more than one database.");

        (await EventStore.AllDatabases()).Count.ShouldBeGreaterThanOrEqualTo(2,
            "The fixture declared SupportsMultipleDatabases but AllDatabases() reports fewer than two, so every isolation fact here would pass vacuously.");
    }

    private ShardName theShard => EventStore.RegisteredShardNames().Single();

    private async Task appendAsync(string tenantId, Guid streamId, params object[] events)
    {
        var database = await theFixture.DatabaseForTenantAsync(tenantId);

        await using var session = TheStore.OpenSession(database, tenantId);
        EventsFor(session).StartStream(streamId, events);
        await SaveChangesAsync(session);
    }

    private async Task<TenantLedger?> ledgerAsync(string tenantId, Guid id)
    {
        var database = await theFixture.DatabaseForTenantAsync(tenantId);

        await using var session = TheStore.OpenSession(database, tenantId);
        return await LoadDocumentAsync<TenantLedger>(session, id);
    }

    private async Task<IProjectionDaemon> startDaemonForAsync(string tenantId)
    {
        var daemon = await EventStore.BuildProjectionDaemonAsync(tenantId);
        _daemons.Add(daemon);
        await daemon.StartAllAsync();
        return daemon;
    }

    private async Task<long?> progressAsync(string tenantId)
    {
        var database = await theFixture.DatabaseForTenantAsync(tenantId);
        var progress = await database.AllProjectionProgress(Cancellation);
        return progress.FirstOrDefault(x => x.ShardName == theShard.Identity)?.Sequence;
    }

    /// <summary>
    /// The same stream id, appended to in each tenant's database, is projected by each tenant's daemon into that
    /// tenant's database only: each tenant's document counts its own database's events.
    /// </summary>
    [Fact]
    public async Task each_tenants_events_are_projected_into_its_own_database()
    {
        await skipUnlessSupportedAsync();

        var id = Guid.NewGuid();
        await appendAsync(TenantA, id, new TenantLedgerCredited(), new TenantLedgerDebited(), new TenantLedgerDebited());
        await appendAsync(TenantB, id, new TenantLedgerCredited(), new TenantLedgerCredited(), new TenantLedgerDebited(),
            new TenantLedgerDebited(), new TenantLedgerDebited());

        await startDaemonForAsync(TenantA);
        await startDaemonForAsync(TenantB);

        await (await theFixture.DatabaseForTenantAsync(TenantA)).WaitForNonStaleProjectionDataAsync(_timeout);
        await (await theFixture.DatabaseForTenantAsync(TenantB)).WaitForNonStaleProjectionDataAsync(_timeout);

        var a = (await ledgerAsync(TenantA, id)).ShouldNotBeNull();
        a.Credits.ShouldBe(1);
        a.Debits.ShouldBe(2);

        var b = (await ledgerAsync(TenantB, id)).ShouldNotBeNull();
        b.Credits.ShouldBe(2);
        b.Debits.ShouldBe(3);
    }

    /// <summary>
    /// A daemon built for one tenant projects that tenant's database and records its progress there. The other
    /// tenant's database is untouched: its events are not projected and its progress does not move.
    /// </summary>
    /// <remarks>
    /// Compared with the other database's progress before the daemon ran rather than asserted absent, so a row an
    /// earlier fact left behind cannot fail it.
    /// </remarks>
    [Fact]
    public async Task a_tenants_daemon_runs_against_that_tenants_database_only()
    {
        await skipUnlessSupportedAsync();

        var inA = Guid.NewGuid();
        var inB = Guid.NewGuid();
        await appendAsync(TenantA, inA, new TenantLedgerCredited(), new TenantLedgerCredited());
        await appendAsync(TenantB, inB, new TenantLedgerDebited());

        var progressOfBBefore = await progressAsync(TenantB);

        await startDaemonForAsync(TenantA);
        await (await theFixture.DatabaseForTenantAsync(TenantA)).WaitForNonStaleProjectionDataAsync(_timeout);

        (await ledgerAsync(TenantA, inA)).ShouldNotBeNull().Credits.ShouldBe(2);
        (await progressAsync(TenantA)).ShouldNotBeNull().ShouldBeGreaterThan(0);

        (await ledgerAsync(TenantB, inB)).ShouldBeNull();
        (await progressAsync(TenantB)).ShouldBe(progressOfBBefore);
    }

    /// <summary>
    /// With the default tenant disabled, a daemon asked for with no tenant is refused with the store's
    /// <see cref="ComplianceExceptionKind.DefaultTenantUsageDisabled" /> exception rather than built against
    /// whichever database the store happened to hand back.
    /// </summary>
    [Fact]
    public async Task a_daemon_with_no_tenant_is_refused_when_the_default_tenant_is_disabled()
    {
        await skipUnlessSupportedAsync();
        Assert.SkipUnless(theFixture.SupportsDisablingDefaultTenant,
            "This event store cannot disable the default tenant.");

        await theFixture.ConfigureAsync(_noDefaultTenantConfiguration);

        await ShouldFailWithAsync(ComplianceExceptionKind.DefaultTenantUsageDisabled, async () =>
        {
            var daemon = await EventStore.BuildProjectionDaemonAsync();
            _daemons.Add(daemon);
        });
    }
}
