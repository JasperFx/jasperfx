using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// Projection versions that wait for a release (marten#6420): <see cref="AsyncOptions.StartWhenReleased" />,
/// <see cref="IEventStore.ProjectionRollouts" /> and the two rollout members of <see cref="IEventDatabase" />.
/// </summary>
/// <remarks>
/// <para>
/// Pins what each store implements: the insert-if-absent storage keyed by name and version, a store that hands out
/// one <see cref="ProjectionRollouts" />, and that a held version is neither listed as startable, started, rebuilt
/// nor waited for. The rules themselves are JasperFx's and are tested there.
/// </para>
/// <para>
/// Every fact uses its own projection name. A release outlives data cleaning on purpose, so facts cannot share one.
/// </para>
/// </remarks>
[RequiresCapability("SupportsProjectionRollouts")]
public abstract class ProjectionRolloutCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _configuration = config => configure(config, null);

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private static void configure(ComplianceStoreConfig config, string? heldProjection)
    {
        config.SchemaName = "compliance_rollouts";
        config.AddEventType<EmployeeHired>();

        if (heldProjection == null) return;

        var projection = new ComplianceDepartmentProjection { Name = heldProjection };
        projection.Options.StartWhenReleased();
        config.AddProjection(projection, ProjectionLifecycle.Async);
    }

    private static string AName() => "rollout" + Guid.NewGuid().ToString("N")[..12];

    private void SkipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsProjectionRollouts,
            "This event store does not implement projection rollouts (marten#6420).");

    private async Task<IEventDatabase> DatabaseAsync()
    {
        SkipUnlessSupported();
        return (await EventStore.AllDatabases()).First();
    }

    private async Task<ProjectionRollout?> storedAsync(IEventDatabase database, string name, uint version)
        => (await database.FetchProjectionRolloutsAsync(Cancellation))
            .SingleOrDefault(x => x.ProjectionName == name && x.Version == version);

    [Fact]
    public async Task nothing_is_stored_until_a_state_is_added()
    {
        var database = await DatabaseAsync();

        (await storedAsync(database, AName(), 1)).ShouldBeNull();
    }

    [Fact]
    public async Task a_state_is_stored_per_name_and_version()
    {
        var database = await DatabaseAsync();
        var name = AName();

        (await database.TryAddProjectionRolloutAsync(name, 53, ProjectionRolloutState.Building, Cancellation))
            .ShouldBeTrue();

        var stored = (await storedAsync(database, name, 53)).ShouldNotBeNull();
        stored.State.ShouldBe(ProjectionRolloutState.Building);
        stored.LastUpdated.ShouldNotBeNull();
        (await storedAsync(database, name, 52)).ShouldBeNull();

        (await database.TryAddProjectionRolloutAsync(name, 52, ProjectionRolloutState.Building, Cancellation))
            .ShouldBeTrue();
    }

    [Fact]
    public async Task a_later_add_stores_nothing()
    {
        var database = await DatabaseAsync();
        var name = AName();
        await database.TryAddProjectionRolloutAsync(name, 1, ProjectionRolloutState.Building, Cancellation);
        var first = await storedAsync(database, name, 1);

        (await database.TryAddProjectionRolloutAsync(name, 1, ProjectionRolloutState.Held, Cancellation))
            .ShouldBeFalse();
        (await storedAsync(database, name, 1)).ShouldBe(first);
    }

    [Fact]
    public async Task concurrent_adds_have_one_winner()
    {
        var database = await DatabaseAsync();
        var name = AName();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => database.TryAddProjectionRolloutAsync(name, 1, ProjectionRolloutState.Building, Cancellation))));

        results.Count(x => x).ShouldBe(1);
    }

    [Fact]
    public async Task a_release_survives_cleaning_the_event_data()
    {
        var database = await DatabaseAsync();
        var name = AName();
        await database.TryAddProjectionRolloutAsync(name, 1, ProjectionRolloutState.Building, Cancellation);

        await theFixture.CleanEventDataAsync();

        (await storedAsync(database, name, 1)).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_held_version_runs_only_after_its_release()
    {
        SkipUnlessSupported();

        var name = AName();
        await theFixture.ConfigureAsync(config => configure(config, name));

        var department = "engineering-" + Guid.NewGuid().ToString("N");
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new EmployeeHired(department, "Ada"));
            await SaveChangesAsync(session);
        }

        var rollouts = EventStore.ProjectionRollouts.ShouldNotBeNull();
        EventStore.ProjectionRollouts.ShouldBeSameAs(rollouts);

        EventStore.RegisteredShardNames().ShouldBeEmpty();
        EventStore.RegisteredShardNames(includeCompositeMembers: true).ShouldHaveSingleItem().Name.ShouldBe(name);

        using var daemon = await EventStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        daemon.CurrentAgents().ShouldBeEmpty();

        (await Should.ThrowAsync<ShardStartException>(() => daemon.StartAgentAsync(name, Cancellation)))
            .Reason.ShouldBe(ShardStartFailureReason.Held);
        (await Should.ThrowAsync<ShardStartException>(() => daemon.RebuildProjectionAsync(name, Cancellation)))
            .Reason.ShouldBe(ShardStartFailureReason.Held);

        // Nothing runs, so there is nothing to wait for either
        await theFixture.WaitForNonStaleProjectionDataAsync(_timeout);
        (await departmentAsync(department)).ShouldBeNull();

        (await rollouts.ReleaseAsync(name, token: Cancellation)).ShouldBeTrue();
        (await rollouts.ReleaseAsync(name, token: Cancellation)).ShouldBeFalse();
        EventStore.RegisteredShardNames().ShouldHaveSingleItem().Name.ShouldBe(name);

        await daemon.StartAllAsync();
        await theFixture.WaitForNonStaleProjectionDataAsync(_timeout);
        await daemon.StopAllAsync();

        (await departmentAsync(department)).ShouldNotBeNull().Names.ShouldBe(["Ada"]);
    }

    private async Task<ComplianceDepartment?> departmentAsync(string id)
    {
        await using var query = OpenSession();
        return await LoadDocumentAsync<ComplianceDepartment>(query, id);
    }
}
