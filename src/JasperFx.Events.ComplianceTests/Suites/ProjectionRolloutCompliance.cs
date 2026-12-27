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
/// <see cref="IEventStore.ProjectionRollouts" /> and the <see cref="IProjectionRolloutStorage" /> behind it.
/// </summary>
/// <remarks>
/// <para>
/// Pins what each store implements: the storage keyed by name, version and scope, a store that hands out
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

    private async Task<IProjectionRolloutStorage> StorageAsync()
    {
        SkipUnlessSupported();

        // The schema has to be there, which is up to the store
        await EventStore.AllDatabases();
        return EventStore.ProjectionRollouts.ShouldNotBeNull().Storage;
    }

    private static ProjectionRolloutRecord aRecord(string name, uint version = 1, string scope = "",
        ProjectionRolloutState state = ProjectionRolloutState.Building) => new(name, version, scope, state.ToString());

    private async Task<ProjectionRolloutRecord?> storedAsync(IProjectionRolloutStorage storage, string name,
        uint version = 1, string scope = "")
        => (await storage.FetchAsync(Cancellation)).Records
            .SingleOrDefault(x => x.ProjectionName == name && x.Version == version && x.Scope == scope);

    [Fact]
    public async Task nothing_is_stored_until_a_state_is_written()
    {
        var storage = await StorageAsync();

        (await storedAsync(storage, AName())).ShouldBeNull();
    }

    [Fact]
    public async Task a_state_is_stored_per_name_version_and_scope()
    {
        var storage = await StorageAsync();
        var name = AName();

        var record = aRecord(name, 53) with { PriorVersion = 52, Behind = 12_000_000_000, Detail = "waiting" };
        (await storage.TryChangeStateAsync(record, null, Cancellation)).ShouldBeTrue();

        var stored = (await storedAsync(storage, name, 53)).ShouldNotBeNull();
        stored.StateSince.ShouldNotBeNull();
        stored.LastUpdated.ShouldNotBeNull();
        (stored with { StateSince = null, LastUpdated = null }).ShouldBe(record);

        (await storedAsync(storage, name, 52)).ShouldBeNull();
        (await storedAsync(storage, name, 53, ProjectionRolloutRecord.DatabaseScope("one"))).ShouldBeNull();

        (await storage.TryChangeStateAsync(aRecord(name, 52), null, Cancellation)).ShouldBeTrue();
    }

    [Fact]
    public async Task a_state_only_changes_from_the_expected_one()
    {
        var storage = await StorageAsync();
        var name = AName();
        await storage.TryChangeStateAsync(aRecord(name), null, Cancellation);
        var first = await storedAsync(storage, name);

        var next = aRecord(name, state: ProjectionRolloutState.CaughtUp);
        (await storage.TryChangeStateAsync(next, null, Cancellation)).ShouldBeFalse();
        (await storage.TryChangeStateAsync(next, "Held", Cancellation)).ShouldBeFalse();
        (await storedAsync(storage, name)).ShouldBe(first);

        (await storage.TryChangeStateAsync(next, "Building", Cancellation)).ShouldBeTrue();
        (await storedAsync(storage, name))!.State.ShouldBe("CaughtUp");
    }

    [Fact]
    public async Task concurrent_changes_have_one_winner()
    {
        var storage = await StorageAsync();
        var name = AName();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => storage.TryChangeStateAsync(aRecord(name), null, Cancellation))));
        results.Count(x => x).ShouldBe(1);

        results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            storage.TryChangeStateAsync(aRecord(name, state: ProjectionRolloutState.CaughtUp), "Building",
                Cancellation))));
        results.Count(x => x).ShouldBe(1);
    }

    [Fact]
    public async Task reports_are_overwritten_and_keep_the_moment_their_state_began()
    {
        var storage = await StorageAsync();
        var name = AName();
        var one = aRecord(name, scope: ProjectionRolloutRecord.DatabaseScope("one")) with { Behind = 100 };
        var two = aRecord(name, scope: ProjectionRolloutRecord.DatabaseScope("two"));

        await storage.WriteAsync([one, two], Cancellation);
        var first = (await storedAsync(storage, name, 1, one.Scope)).ShouldNotBeNull();
        first.Behind.ShouldBe(100);
        first.Database.ShouldBe("one");

        await storage.WriteAsync([one with { Behind = 50 }], Cancellation);
        var second = (await storedAsync(storage, name, 1, one.Scope)).ShouldNotBeNull();
        second.Behind.ShouldBe(50);
        second.StateSince.ShouldBe(first.StateSince);
        second.LastUpdated.ShouldNotBeNull().ShouldBeGreaterThan(first.LastUpdated!.Value);

        await storage.WriteAsync([one with { State = "CaughtUp" }], Cancellation);
        (await storedAsync(storage, name, 1, one.Scope))!.StateSince.ShouldNotBe(first.StateSince);
        (await storedAsync(storage, name, 1, two.Scope))!.State.ShouldBe("Building");
    }

    [Fact]
    public async Task a_report_never_replaces_a_newer_one()
    {
        var storage = await StorageAsync();
        var name = AName();
        var report = aRecord(name, scope: ProjectionRolloutRecord.DatabaseScope("one"));

        var early = (await storage.FetchAsync(Cancellation)).Now;
        await storage.WriteAsync([report with { State = "Promoted" }], Cancellation);
        var newest = (await storedAsync(storage, name, 1, report.Scope)).ShouldNotBeNull();

        // Another node saw this before that, and only gets to say so now. What else it says is stored
        var other = aRecord(name, scope: ProjectionRolloutRecord.DatabaseScope("two")) with { ObservedAt = early };
        await storage.WriteAsync([report with { ObservedAt = early }, other], Cancellation);
        (await storedAsync(storage, name, 1, report.Scope)).ShouldBe(newest);
        (await storedAsync(storage, name, 1, other.Scope)).ShouldNotBeNull().LastUpdated.ShouldBe(early);

        // The clock of a node may be ahead, which must not shut out the others
        await storage.WriteAsync([report with { State = "CaughtUp", ObservedAt = newest.LastUpdated!.Value.AddHours(1) }],
            Cancellation);
        var now = (await storage.FetchAsync(Cancellation)).Now;
        var last = (await storedAsync(storage, name, 1, report.Scope)).ShouldNotBeNull();
        last.State.ShouldBe("CaughtUp");
        last.LastUpdated.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(now);
    }

    [Fact]
    public async Task records_are_deleted_by_their_key()
    {
        var storage = await StorageAsync();
        var name = AName();
        var node = aRecord(name, scope: ProjectionRolloutRecord.NodeScope(Guid.NewGuid()));
        await storage.WriteAsync([aRecord(name), node], Cancellation);

        await storage.DeleteAsync([node], Cancellation);

        (await storedAsync(storage, name, 1, node.Scope)).ShouldBeNull();
        (await storedAsync(storage, name)).ShouldNotBeNull();
    }

    [Fact]
    public async Task the_time_of_the_storage_is_the_time_in_the_records()
    {
        var storage = await StorageAsync();
        var name = AName();

        var before = (await storage.FetchAsync(Cancellation)).Now;
        await storage.WriteAsync([aRecord(name)], Cancellation);
        var after = await storage.FetchAsync(Cancellation);

        var written = after.Records.Single(x => x.ProjectionName == name).LastUpdated!.Value;
        written.ShouldBeInRange(before, after.Now);
    }

    [Fact]
    public async Task a_release_survives_cleaning_the_event_data()
    {
        var storage = await StorageAsync();
        var name = AName();
        await storage.TryChangeStateAsync(aRecord(name), null, Cancellation);

        await theFixture.CleanEventDataAsync();

        (await storedAsync(storage, name)).ShouldNotBeNull();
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
