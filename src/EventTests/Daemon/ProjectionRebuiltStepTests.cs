using JasperFx.Events;
using JasperFx.Events.Daemon;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

// marten#6006: IEventStore.AfterProjectionRebuiltAsync under per-tenant event partitioning, where a rebuild of the
// whole store replays tenant by tenant. The in-memory store's suite covers a store with one sequence.
public class ProjectionRebuiltStepTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static CrossProductRebuildCapTests.RebuildHarness harnessFor(params string[] tenants)
        => new(tenants, ["ProjA", "ProjB"], gated: false);

    private static string?[] rebuiltTenants(CrossProductRebuildCapTests.RebuildHarness harness, string projection)
    {
        return harness.Store.ReceivedCalls()
            .Where(x => x.GetMethodInfo().Name == "AfterProjectionRebuiltAsync")
            .Where(x => (string)x.GetArguments()[1]! == projection)
            .Select(x =>
            {
                x.GetArguments()[0].ShouldBeSameAs(harness.Database);
                return (string?)x.GetArguments()[2];
            })
            .ToArray();
    }

    [Fact]
    public async Task a_rebuild_of_the_whole_store_is_reported_once_with_no_tenant()
    {
        await using var harness = harnessFor("t1", "t2", "t3");

        await harness.Daemon.RebuildProjectionAsync("ProjA", TestTimeout, Cancellation)
            .WaitAsync(TestTimeout, Cancellation);

        // Three tenants were replayed, and it is one rebuild of the projection
        harness.Loader.CellsLoaded.Count.ShouldBe(3);
        rebuiltTenants(harness, "ProjA").ShouldBe([null]);
        rebuiltTenants(harness, "ProjB").ShouldBeEmpty();
    }

    [Fact]
    public async Task with_a_rebuild_budget_the_tenants_replay_in_parallel_and_it_is_still_one_report()
    {
        await using var harness = new CrossProductRebuildCapTests.RebuildHarness(["t1", "t2", "t3", "t4"], ["ProjA"],
            settings => settings.MaxConcurrentRebuildsPerDatabase = 2, gated: false);

        await harness.Daemon.RebuildProjectionAsync("ProjA", TestTimeout, Cancellation)
            .WaitAsync(TestTimeout, Cancellation);

        rebuiltTenants(harness, "ProjA").ShouldBe([null]);
    }

    [Fact]
    public async Task a_rebuild_of_one_tenant_is_reported_with_that_tenant()
    {
        await using var harness = harnessFor("t1", "t2", "t3");

        await harness.Daemon.RebuildProjectionAsync("ProjA", "t2", TestTimeout, Cancellation)
            .WaitAsync(TestTimeout, Cancellation);

        rebuiltTenants(harness, "ProjA").ShouldBe(["t2"]);
    }

    [Fact]
    public async Task a_tenant_without_events_was_not_rebuilt_and_is_not_reported()
    {
        await using var harness = harnessFor("t1");
        harness.Detector.SetTenantMark("t1", 0);

        await harness.Daemon.RebuildProjectionAsync("ProjA", "t1", TestTimeout, Cancellation)
            .WaitAsync(TestTimeout, Cancellation);

        rebuiltTenants(harness, "ProjA").ShouldBeEmpty();
    }

    [Fact]
    public async Task a_store_whose_step_fails_does_not_fail_the_rebuild()
    {
        await using var harness = harnessFor("t1", "t2");
        harness.Store.AfterProjectionRebuiltAsync(Arg.Any<IEventDatabase>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("the definitions table is gone")));

        await harness.Daemon.RebuildProjectionAsync("ProjA", TestTimeout, Cancellation)
            .WaitAsync(TestTimeout, Cancellation);

        rebuiltTenants(harness, "ProjA").ShouldBe([null]);
    }
}
