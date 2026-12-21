using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Tenant-partitioned events and projection

public record PartitionedTowerRaised(string Name);

public record PartitionedTowerTicked;

/// <summary>
/// An async single-stream projection with a name the facts can rebuild by, over the
/// <c>ComplianceWatchtowerProjectionBase</c> alias every consumer already declares.
/// </summary>
public partial class PartitionedWatchtowerProjection : ComplianceWatchtowerProjectionBase
{
    public const string ProjectionName = "PartitionedWatchtower";

    public PartitionedWatchtowerProjection()
    {
        Name = ProjectionName;
    }

    public ComplianceWatchtower Create(IEvent<PartitionedTowerRaised> e) => new() { Id = e.StreamId, Name = e.Data.Name };

    public void Apply(PartitionedTowerTicked e, ComplianceWatchtower tower) => tower.Ticks++;
}

#endregion

/// <summary>
/// Tenant-partitioned events (jasperfx#1468): <c>UseTenantPartitionedEvents</c> in Marten and Polecat, which gives
/// every tenant its own event sequence and its own projection progress, and which the shared contract reports
/// through <see cref="IEventStore.DistributesAgentsPerTenant" />.
/// </summary>
/// <remarks>
/// <para>
/// Gated on <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsTenantPartitionedEvents" />,
/// so Fisher is excused. The facts come from Marten's <c>TenantPartitionedEventsTests</c> (named on each fact), kept
/// to what the shared contract reaches: a tenant's events read back through its session, its head through
/// <see cref="IEventDatabase.FetchHighestEventSequenceNumber(string, System.Threading.CancellationToken)" />, and its
/// projection progress through <see cref="IEventDatabase.AllProjectionProgress(string, System.Threading.CancellationToken)" />
/// and the tenant overloads of <see cref="IProjectionDaemon.RebuildProjectionAsync(string, string, System.Threading.CancellationToken)" />
/// and <c>DeleteProjectionProgressAsync</c>. The products' sequence and partition DDL, the SQLSTATE of the refusal
/// and the high-water internals stay with the products.
/// </para>
/// <para>
/// Every fact registers fresh tenants through
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.RegisterTenantsAsync" />, so a per-tenant
/// sequence starts at 1 and no fact sees another's progress. The rest of the event suites run partitioned through
/// the fixture's <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.TenantPartitionedAxis" />; this
/// suite is what only a partitioned store has.
/// </para>
/// </remarks>
[RequiresCapability("SupportsTenantPartitionedEvents")]
public abstract class TenantPartitionedEventsCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_partitioned_events";
        config.TenantPartitionedEvents = true;
        config.ConjoinedEventTenancy = true;
        config.AddEventType<PartitionedTowerRaised>();
        config.AddEventType<PartitionedTowerTicked>();
        config.AddProjection(new PartitionedWatchtowerProjection(), ProjectionLifecycle.Async);
    };

    // The control: the same tenancy without the partitioning
    private static readonly Action<ComplianceStoreConfig> _conjoinedOnly = config =>
    {
        config.SchemaName = "compliance_partitioned_events_off";
        config.ConjoinedEventTenancy = true;
        config.AddEventType<PartitionedTowerRaised>();
        config.AddEventType<PartitionedTowerTicked>();
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    public override async ValueTask InitializeAsync()
    {
        // A store without partitioning must not be asked to build one: the facts skip from their own bodies
        if (theFixture.SupportsTenantPartitionedEvents)
        {
            await base.InitializeAsync().ConfigureAwait(false);
        }
        else
        {
            await theFixture.InitializeAsync().ConfigureAwait(false);
        }
    }

    private void skipUnlessSupported() => Assert.SkipUnless(theFixture.SupportsTenantPartitionedEvents,
        "This event store does not implement tenant-partitioned events.");

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).First();

    /// <summary>Lowercase, hyphen-free and short, so it is a legal partition suffix in any database.</summary>
    private static string newTenant() => "tp_" + Guid.NewGuid().ToString("N")[..12];

    private async Task<string[]> registeredTenantsAsync(int count)
    {
        var tenants = Enumerable.Range(0, count).Select(_ => newTenant()).ToArray();
        await theFixture.RegisterTenantsAsync(tenants).ConfigureAwait(false);
        return tenants;
    }

    private async Task<TOperations> openForTenantAsync(string tenantId)
        => Store.OpenSession(await theDatabaseAsync().ConfigureAwait(false), tenantId);

    /// <summary>Raise a tower and tick it <paramref name="ticks" /> times, as one stream in one save.</summary>
    private async Task<Guid> raiseAsync(string tenantId, int ticks)
    {
        var streamId = Guid.NewGuid();
        await using var session = await openForTenantAsync(tenantId);

        var events = new List<object> { new PartitionedTowerRaised(tenantId) };
        events.AddRange(Enumerable.Range(0, ticks).Select(_ => (object)new PartitionedTowerTicked()));
        EventsFor(session).StartStream(streamId, events.ToArray());

        await SaveChangesAsync(session);
        return streamId;
    }

    private async Task<ComplianceWatchtower?> loadTowerAsync(string tenantId, Guid streamId)
    {
        await using var session = await openForTenantAsync(tenantId);
        return await LoadDocumentAsync<ComplianceWatchtower>(session, streamId);
    }

    private async Task<IReadOnlyList<ShardState>> progressForAsync(string tenantId)
    {
        var database = await theDatabaseAsync();
        return (await database.AllProjectionProgress(tenantId, Cancellation))
            .Where(x => x.ShardName.StartsWith(PartitionedWatchtowerProjection.ProjectionName + ":"))
            .ToList();
    }

    // Marten: distributes_agents_per_tenant_gating.single_database_per_tenant_partitioning_distributes
    [Fact]
    public void a_partitioned_store_distributes_its_agents_per_tenant()
    {
        skipUnlessSupported();

        EventStore.DistributesAgentsPerTenant.ShouldBeTrue(
            "a tenant-partitioned store has one sequence per tenant, so it runs its agents per tenant");
    }

    // Marten: distributes_agents_per_tenant_gating, the unpartitioned half
    [Fact]
    public async Task conjoined_tenancy_alone_does_not_distribute_agents_per_tenant()
    {
        skipUnlessSupported();

        await theFixture.ConfigureAsync(_conjoinedOnly);

        EventStore.DistributesAgentsPerTenant.ShouldBeFalse(
            "without partitioning there is one store-global sequence, so the agents are store-global too");
    }

    // Marten: per_tenant_sequence_independence.two_tenants_draw_independent_monotonic_sequences
    [Fact]
    public async Task each_tenant_draws_its_own_sequence()
    {
        skipUnlessSupported();

        var tenants = await registeredTenantsAsync(2);
        var alphaStream = await raiseAsync(tenants[0], 4);
        var betaStream = await raiseAsync(tenants[1], 2);

        await using var alpha = await openForTenantAsync(tenants[0]);
        var alphaEvents = await EventsFor(alpha).FetchStreamAsync(alphaStream, token: Cancellation);

        await using var beta = await openForTenantAsync(tenants[1]);
        var betaEvents = await EventsFor(beta).FetchStreamAsync(betaStream, token: Cancellation);

        // If the tenants shared a sequence, beta's would start where alpha's stopped
        alphaEvents.Select(x => x.Sequence).ShouldBe(new long[] { 1, 2, 3, 4, 5 });
        betaEvents.Select(x => x.Sequence).ShouldBe(new long[] { 1, 2, 3 });
    }

    // Marten: per_tenant_sequence_independence.two_tenants_draw_independent_monotonic_sequences (the second save)
    [Fact]
    public async Task a_tenants_sequence_continues_across_saves_and_streams()
    {
        skipUnlessSupported();

        var tenants = await registeredTenantsAsync(2);
        await raiseAsync(tenants[0], 2);
        await raiseAsync(tenants[1], 5);
        var second = await raiseAsync(tenants[0], 1);

        await using var alpha = await openForTenantAsync(tenants[0]);
        var events = await EventsFor(alpha).FetchStreamAsync(second, token: Cancellation);

        events.Select(x => x.Sequence).ShouldBe(new long[] { 4, 5 },
            "the other tenant's five events must not move this tenant's sequence");
    }

    // Marten: per_tenant_sequence_independence.append_for_unregistered_tenant_raises_clear_error
    [Fact]
    public async Task an_append_for_an_unregistered_tenant_is_refused()
    {
        skipUnlessSupported();

        var unregistered = newTenant();
        var streamId = Guid.NewGuid();

        await using (var session = await openForTenantAsync(unregistered))
        {
            EventsFor(session).StartStream(streamId, new PartitionedTowerRaised(unregistered));

            // The failure type is each store's own (Marten raises SQLSTATE MT002); that it fails is shared
            await Should.ThrowAsync<Exception>(() => SaveChangesAsync(session));
        }

        // And it left nothing behind for the tenant once the tenant does exist
        await theFixture.RegisterTenantsAsync([unregistered]);
        await using var query = await openForTenantAsync(unregistered);
        (await EventsFor(query).FetchStreamStateAsync(streamId, Cancellation)).ShouldBeNull();
    }

    // jasperfx#503, Marten: event_store_statistics_under_partitioning
    [Fact]
    public async Task the_head_sequence_is_read_per_tenant()
    {
        skipUnlessSupported();

        var tenants = await registeredTenantsAsync(2);
        await raiseAsync(tenants[0], 6);
        await raiseAsync(tenants[1], 1);

        var database = await theDatabaseAsync();

        (await database.FetchHighestEventSequenceNumber(tenants[0], Cancellation)).ShouldBe(7);
        (await database.FetchHighestEventSequenceNumber(tenants[1], Cancellation)).ShouldBe(2);
    }

    // Marten: daemon_in_depth_under_partitioning.RebuildProjectionAsync_for_tenant_materializes_docs_for_that_tenant_only
    [Fact]
    public async Task rebuilding_a_projection_for_one_tenant_projects_only_that_tenant()
    {
        skipUnlessSupported();

        var tenants = await registeredTenantsAsync(2);
        var alphaStream = await raiseAsync(tenants[0], 3);
        var betaStream = await raiseAsync(tenants[1], 2);

        var daemon = await StartDaemonAsync();
        await daemon.StopAllAsync();
        await daemon.RebuildProjectionAsync(PartitionedWatchtowerProjection.ProjectionName, tenants[0], _timeout,
            Cancellation);

        var alpha = await loadTowerAsync(tenants[0], alphaStream);
        alpha.ShouldNotBeNull();
        alpha.Name.ShouldBe(tenants[0]);
        alpha.Ticks.ShouldBe(3);

        (await loadTowerAsync(tenants[1], betaStream)).ShouldBeNull(
            "the rebuild was for the other tenant, and the daemon never ran for this one");
    }

    // Marten: daemon_in_depth_under_partitioning.RebuildProjectionAsync_for_tenant_with_zero_events_is_noop_no_exception
    [Fact]
    public async Task rebuilding_for_a_tenant_with_no_events_does_nothing()
    {
        skipUnlessSupported();

        var tenants = await registeredTenantsAsync(1);

        var daemon = await StartDaemonAsync();
        await daemon.StopAllAsync();
        await daemon.RebuildProjectionAsync(PartitionedWatchtowerProjection.ProjectionName, tenants[0], _timeout,
            Cancellation);

        (await progressForAsync(tenants[0])).Where(x => x.Sequence > 0).ShouldBeEmpty();
    }

    // Marten: daemon_in_depth_under_partitioning.RebuildProjectionAsync_for_tenant_writes_per_tenant_progression_row
    [Fact]
    public async Task a_tenant_rebuild_records_that_tenants_own_progress()
    {
        skipUnlessSupported();

        var tenants = await registeredTenantsAsync(2);
        await raiseAsync(tenants[0], 4);
        await raiseAsync(tenants[1], 8);

        var daemon = await StartDaemonAsync();
        await daemon.StopAllAsync();
        await daemon.RebuildProjectionAsync(PartitionedWatchtowerProjection.ProjectionName, tenants[0], _timeout,
            Cancellation);

        var progress = (await progressForAsync(tenants[0])).ShouldHaveSingleItem();
        progress.ShardName.ShouldBe(
            ShardName.Compose(PartitionedWatchtowerProjection.ProjectionName, tenantId: tenants[0]).Identity);
        progress.Sequence.ShouldBe(5, "the tenant's progress is a position in its own sequence");

        (await progressForAsync(tenants[1])).ShouldBeEmpty("the other tenant was never rebuilt");
    }

    // Marten: per_tenant_rebuild_isolation.delete_projection_progress_with_tenant_id_wipes_only_that_tenants_docs_and_progression,
    // admin_api_tenant_overloads.delete_projection_progress_with_tenant_id_drops_only_that_tenants_rows
    [Fact]
    public async Task deleting_one_tenants_projection_progress_leaves_the_other_tenant_alone()
    {
        skipUnlessSupported();

        var tenants = await registeredTenantsAsync(2);
        var alphaStream = await raiseAsync(tenants[0], 2);
        var betaStream = await raiseAsync(tenants[1], 3);

        var daemon = await StartDaemonAsync();
        await daemon.StopAllAsync();
        await daemon.RebuildProjectionAsync(PartitionedWatchtowerProjection.ProjectionName, tenants[0], _timeout,
            Cancellation);
        await daemon.RebuildProjectionAsync(PartitionedWatchtowerProjection.ProjectionName, tenants[1], _timeout,
            Cancellation);

        var betaBefore = await loadTowerAsync(tenants[1], betaStream);
        betaBefore.ShouldNotBeNull();
        (await loadTowerAsync(tenants[0], alphaStream)).ShouldNotBeNull();

        await Store.DeleteProjectionProgressAsync(await theDatabaseAsync(),
            PartitionedWatchtowerProjection.ProjectionName, tenants[0], Cancellation);

        (await loadTowerAsync(tenants[0], alphaStream)).ShouldBeNull(
            "deleting a tenant's progress tears down that tenant's projected documents");
        (await progressForAsync(tenants[0])).ShouldBeEmpty();

        var betaAfter = await loadTowerAsync(tenants[1], betaStream);
        betaAfter.ShouldNotBeNull("the other tenant was never named");
        betaAfter.Ticks.ShouldBe(betaBefore.Ticks);
        (await progressForAsync(tenants[1])).ShouldHaveSingleItem().Sequence.ShouldBe(4);
    }

    // Marten: read_your_writes_under_partitioning.reached_for_each_tenant_once_the_daemon_runs,
    // Bug_4717_per_tenant_progression
    [Fact]
    public async Task the_running_daemon_catches_every_tenant_up_on_its_own_progress()
    {
        skipUnlessSupported();

        var tenants = await registeredTenantsAsync(2);
        var alphaStream = await raiseAsync(tenants[0], 3);
        var betaStream = await raiseAsync(tenants[1], 1);

        await StartDaemonAsync();

        var alpha = await waitForTowerAsync(tenants[0], alphaStream, 3);
        var beta = await waitForTowerAsync(tenants[1], betaStream, 1);
        alpha.Name.ShouldBe(tenants[0]);
        beta.Name.ShouldBe(tenants[1]);

        await waitForProgressAsync(tenants[0], 4);
        await waitForProgressAsync(tenants[1], 2);
    }

    private async Task<ComplianceWatchtower> waitForTowerAsync(string tenantId, Guid streamId, int ticks)
    {
        var deadline = DateTimeOffset.UtcNow.Add(_timeout);
        ComplianceWatchtower? tower = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            tower = await loadTowerAsync(tenantId, streamId);
            if (tower?.Ticks == ticks) return tower;

            await Task.Delay(100, Cancellation);
        }

        throw new ShouldAssertException(
            $"Tenant {tenantId}'s tower {streamId} never reached {ticks} ticks; last seen {tower?.Ticks.ToString() ?? "nothing"}");
    }

    private async Task waitForProgressAsync(string tenantId, long sequence)
    {
        var deadline = DateTimeOffset.UtcNow.Add(_timeout);
        IReadOnlyList<ShardState> progress = [];
        while (DateTimeOffset.UtcNow < deadline)
        {
            progress = await progressForAsync(tenantId);
            if (progress.Count == 1 && progress[0].Sequence == sequence) return;

            await Task.Delay(100, Cancellation);
        }

        throw new ShouldAssertException(
            $"Tenant {tenantId}'s progress never reached {sequence}; it reads {string.Join(", ", progress.Select(x => $"{x.ShardName}={x.Sequence}"))}");
    }
}
