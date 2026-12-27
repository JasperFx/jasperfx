using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

/// <summary>
/// jasperfx#1532: the high-water decision lifted out of Marten, Polecat and Fisher, as the pure
/// <see cref="HighWaterMarkHealth.Judge" />, the tracker around it, the auto-restart window and the shared check. The
/// same behaviour against a real store and daemon is in <c>ProjectionLagHealthCheckCompliance</c>.
/// </summary>
public class HighWaterMarkHealthTests
{
    private static readonly TimeSpan Threshold = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Noon = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly HighWaterMarkHealthSettings Settings = new(Threshold);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static HighWaterMarkObservation global(long sequence, string database = "main")
        => new(database, ShardState.HighWaterMark, sequence);

    private static HighWaterMarkObservation polled(DateTimeOffset? at, string shard = "HighWaterMark:t1")
        => new("main", shard, 5, HighWaterMarkSignal.PollCycle, at);

    #region the pure decision

    [Fact]
    public void a_gap_within_the_minimum_is_healthy_and_keeps_no_reading()
    {
        var verdict = HighWaterMarkHealth.Judge(global(9), 10, new HighWaterMarkReading(Noon.AddHours(-1), 9), Settings,
            Noon);

        verdict.Status.ShouldBe(HealthStatus.Healthy);
        verdict.Description.ShouldBe(HighWaterMarkHealth.Healthy);
        verdict.Reading.ShouldBeNull();
    }

    [Fact]
    public void the_first_reading_behind_starts_the_clock()
    {
        var verdict = HighWaterMarkHealth.Judge(global(5), 10, null, Settings, Noon);

        verdict.Status.ShouldBe(HealthStatus.Healthy);
        verdict.Reading.ShouldBe(new HighWaterMarkReading(Noon, 5));
    }

    [Fact]
    public void a_mark_stuck_for_less_than_the_threshold_is_healthy_and_keeps_its_first_sighting()
    {
        var first = new HighWaterMarkReading(Noon, 5);
        var verdict = HighWaterMarkHealth.Judge(global(5), 10, first, Settings, Noon.Add(Threshold).AddTicks(-1));

        verdict.Status.ShouldBe(HealthStatus.Healthy);
        verdict.Reading.ShouldBe(first);
    }

    [Fact]
    public void a_mark_stuck_for_the_threshold_is_unhealthy()
    {
        var verdict = HighWaterMarkHealth.Judge(global(5), 12, new HighWaterMarkReading(Noon, 5), Settings,
            Noon.Add(Threshold));

        verdict.Status.ShouldBe(HealthStatus.Unhealthy);
        verdict.Description.ShouldBe(
            "Unhealthy: the high-water mark for database 'main' has been stuck at 5 with 7 later event(s) unprocessed (highest sequence 12) for at least 00:00:30. The high-water agent may have stopped.");
        verdict.Reading.ShouldBe(new HighWaterMarkReading(Noon, 5));
    }

    [Fact]
    public void a_mark_that_moved_starts_the_clock_again()
    {
        var verdict = HighWaterMarkHealth.Judge(global(6), 12, new HighWaterMarkReading(Noon, 5), Settings,
            Noon.AddMinutes(5));

        verdict.Status.ShouldBe(HealthStatus.Healthy);
        verdict.Reading.ShouldBe(new HighWaterMarkReading(Noon.AddMinutes(5), 6));
    }

    [Fact]
    public void a_zero_threshold_is_unhealthy_on_the_first_reading_behind_as_every_store_was()
    {
        var verdict = HighWaterMarkHealth.Judge(global(5), 10, null, new HighWaterMarkHealthSettings(TimeSpan.Zero),
            Noon);
        verdict.Status.ShouldBe(HealthStatus.Unhealthy);
    }

    [Fact]
    public void the_sequence_gap_needs_the_highest_sequence()
    {
        Should.Throw<ArgumentException>(() => HighWaterMarkHealth.Judge(global(5), null, null, Settings, Noon));
    }

    [Fact]
    public void a_poll_time_inside_the_threshold_is_healthy_whatever_the_gap()
    {
        var verdict = HighWaterMarkHealth.Judge(polled(Noon.AddSeconds(-29)), null, null, Settings, Noon);

        verdict.Status.ShouldBe(HealthStatus.Healthy);
        verdict.Reading.ShouldBeNull();
    }

    [Fact]
    public void a_stale_poll_time_is_unhealthy_naming_the_tenant_shard()
    {
        var at = Noon.AddSeconds(-45);
        var verdict = HighWaterMarkHealth.Judge(polled(at), null, null, Settings, Noon);

        verdict.Status.ShouldBe(HealthStatus.Unhealthy);
        verdict.Description.ShouldBe(
            $"Unhealthy: the high-water agent for database 'main', shard 'HighWaterMark:t1' last completed a poll cycle 45s ago (at {at:O}), exceeding the 00:00:30 staleness threshold. Its poll loop has stopped cycling.");
    }

    [Fact]
    public void a_poll_row_without_a_time_is_not_judged()
    {
        HighWaterMarkHealth.Judge(polled(null), null, null, Settings, Noon).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Theory]
    [InlineData(false, DaemonMode.Solo, false, false, false)]
    [InlineData(true, DaemonMode.Solo, false, true, true)]
    [InlineData(true, DaemonMode.HotCold, false, true, true)]
    [InlineData(true, DaemonMode.Disabled, true, false, false)]
    [InlineData(true, DaemonMode.ExternallyManaged, false, false, false)]
    [InlineData(true, DaemonMode.ExternallyManaged, true, true, false)]
    public void the_scope(bool hasAsync, DaemonMode mode, bool includeExternallyManaged, bool judge, bool judgeGap)
    {
        var scope = HighWaterMarkHealth.ScopeFor(hasAsync, mode, includeExternallyManaged);

        scope.Judge.ShouldBe(judge);
        scope.JudgeSequenceGap.ShouldBe(judgeGap);
        if (!judge) scope.Reason.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public void the_scope_reasons_match_the_stores()
    {
        HighWaterMarkHealth.ScopeFor(false, DaemonMode.Solo, false).Reason
            .ShouldBe("No async projections or subscriptions are registered");
        HighWaterMarkHealth.ScopeFor(true, DaemonMode.Disabled, false).Reason
            .ShouldBe("Async daemon mode is Disabled; high-water is not advanced by this store");
    }

    #endregion

    #region the tracker and the restart window

    [Fact]
    public void the_tracker_keeps_each_rows_reading_and_forgets_a_caught_up_one()
    {
        var tracker = new HighWaterMarkTracker();

        tracker.Judge(global(5), 10, Settings, Noon);
        tracker.Readings[HighWaterMarkTracker.KeyFor("main", ShardState.HighWaterMark)]
            .ShouldBe(new HighWaterMarkReading(Noon, 5));

        tracker.Judge(global(5), 10, Settings, Noon.Add(Threshold)).Status.ShouldBe(HealthStatus.Unhealthy);

        tracker.Judge(global(10), 10, Settings, Noon.Add(Threshold));
        tracker.Readings.ShouldBeEmpty();
    }

    [Fact]
    public void forgetting_a_database_leaves_the_others()
    {
        var tracker = new HighWaterMarkTracker();
        tracker.Judge(global(5, "one"), 10, Settings, Noon);
        tracker.Judge(global(5, "two"), 10, Settings, Noon);
        tracker.Restarts["one"] = Noon;

        tracker.Forget("one");

        tracker.Readings.Keys.ShouldBe(new[] { HighWaterMarkTracker.KeyFor("two", ShardState.HighWaterMark) });
        tracker.Restarts.ShouldBeEmpty();
    }

    [Fact]
    public async Task without_auto_restart_nothing_is_restarted()
    {
        var coordinator = Substitute.For<IProjectionCoordinator>();

        (await new HighWaterMarkTracker().TryRestartAsync(coordinator, "main", Settings, Noon, Token)).ShouldBeEmpty();
        await coordinator.DidNotReceive().DaemonForDatabase(Arg.Any<string>());
    }

    [Fact]
    public async Task auto_restart_restarts_once_per_window()
    {
        var settings = Settings with { AutoRestart = true };
        var daemon = Substitute.For<IProjectionDaemon>();
        var coordinator = Substitute.For<IProjectionCoordinator>();
        coordinator.DaemonForDatabase("main").Returns(new ValueTask<IProjectionDaemon>(daemon));
        var tracker = new HighWaterMarkTracker();

        (await tracker.TryRestartAsync(coordinator, "main", settings, Noon, Token))
            .ShouldContain("was triggered (the mark was NOT advanced)");
        (await tracker.TryRestartAsync(coordinator, "main", settings, Noon.AddSeconds(10), Token))
            .ShouldBe(HighWaterMarkTracker.AlreadyRestarted);
        (await tracker.TryRestartAsync(coordinator, "main", settings, Noon.Add(Threshold), Token))
            .ShouldContain("was triggered");

        await daemon.Received(2).RestartHighWaterAgentAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task concurrent_probes_restart_once()
    {
        var settings = Settings with { AutoRestart = true };
        var daemon = Substitute.For<IProjectionDaemon>();
        var coordinator = Substitute.For<IProjectionCoordinator>();
        coordinator.DaemonForDatabase("main").Returns(new ValueTask<IProjectionDaemon>(daemon));
        var tracker = new HighWaterMarkTracker();

        await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => tracker.TryRestartAsync(coordinator, "main", settings, Noon, Token), Token)));

        await daemon.Received(1).RestartHighWaterAgentAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task a_failed_restart_gives_the_window_back()
    {
        var settings = Settings with { AutoRestart = true };
        var daemon = Substitute.For<IProjectionDaemon>();
        daemon.RestartHighWaterAgentAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("nope")), Task.CompletedTask);
        var coordinator = Substitute.For<IProjectionCoordinator>();
        coordinator.DaemonForDatabase("main").Returns(new ValueTask<IProjectionDaemon>(daemon));
        var tracker = new HighWaterMarkTracker();

        (await tracker.TryRestartAsync(coordinator, "main", settings, Noon, Token)).ShouldContain("failed: nope");
        (await tracker.TryRestartAsync(coordinator, "main", settings, Noon.AddSeconds(1), Token))
            .ShouldContain("was triggered");
    }

    [Fact]
    public async Task auto_restart_without_a_coordinator_says_so()
    {
        (await new HighWaterMarkTracker().TryRestartAsync(null, "main", Settings with { AutoRestart = true }, Noon,
            Token)).ShouldContain("no IProjectionCoordinator is registered");
    }

    #endregion

    #region the shared check

    private sealed class Database
    {
        public long? Mark { get; set; }
        public long Highest { get; set; }

        public Database(string identifier = "main")
        {
            Instance = Substitute.For<IEventDatabase>();
            Instance.Identifier.Returns(identifier);
            Instance.AllProjectionProgress(Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<ShardState>>(Mark == null
                    ? [new ShardState("Trip:All", 3)]
                    : [new ShardState("Trip:All", 3), new ShardState(ShardState.HighWaterMark, Mark.Value)]));
            Instance.FetchHighestEventSequenceNumber(Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(Highest));
        }

        public IEventDatabase Instance { get; }
    }

    private readonly FakeTimeProvider _time = new(Noon);

    private HighWaterMarkHealthCheck checkFor(HighWaterMarkScope scope, HighWaterMarkTracker tracker,
        params Database[] databases)
        => new(() => scope,
            _ => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>(databases.Select(x => x.Instance).ToList()),
            HighWaterMarkHealthCheck.ObserveFromProgressionAsync, Settings, _time, tracker);

    private static Task<HealthCheckResult> probe(IHealthCheck check)
        => check.CheckHealthAsync(new HealthCheckContext(), Token);

    [Fact]
    public async Task out_of_scope_is_healthy_with_the_reason()
    {
        var database = new Database { Mark = 1, Highest = 100 };
        var result = await probe(checkFor(HighWaterMarkHealth.ScopeFor(false, DaemonMode.Solo, false),
            new HighWaterMarkTracker(), database));

        result.Status.ShouldBe(HealthStatus.Healthy);
        result.Description.ShouldBe(HighWaterMarkHealth.NoAsyncProjections);
    }

    [Fact]
    public async Task a_database_with_no_mark_is_healthy_and_forgotten()
    {
        var tracker = new HighWaterMarkTracker();
        tracker.Readings[HighWaterMarkTracker.KeyFor("main", ShardState.HighWaterMark)] = new(Noon, 1);

        var result = await probe(checkFor(HighWaterMarkScope.Everything, tracker, new Database { Highest = 10 }));

        result.Status.ShouldBe(HealthStatus.Healthy);
        tracker.Readings.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_stuck_mark_in_any_database_is_reported()
    {
        var tracker = new HighWaterMarkTracker();
        var fine = new Database("fine") { Mark = 10, Highest = 10 };
        var stuck = new Database("stuck") { Mark = 4, Highest = 10 };

        (await probe(checkFor(HighWaterMarkScope.Everything, tracker, fine, stuck))).Status
            .ShouldBe(HealthStatus.Healthy);

        _time.Advance(Threshold);
        var result = await probe(checkFor(HighWaterMarkScope.Everything, tracker, fine, stuck));
        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldNotBeNull().ShouldContain("database 'stuck' has been stuck at 4 with 6 later event(s)");
    }

    [Fact]
    public async Task the_gap_is_not_judged_when_the_scope_says_poll_cycles_only()
    {
        var tracker = new HighWaterMarkTracker();
        var stuck = new Database { Mark = 4, Highest = 10 };
        var scope = HighWaterMarkHealth.ScopeFor(true, DaemonMode.ExternallyManaged, true);

        await probe(checkFor(scope, tracker, stuck));
        _time.Advance(Threshold * 2);

        (await probe(checkFor(scope, tracker, stuck))).Status.ShouldBe(HealthStatus.Healthy);
        tracker.Readings.ShouldBeEmpty();
        await stuck.Instance.DidNotReceive().FetchHighestEventSequenceNumber(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task a_failure_is_unhealthy_with_the_exception()
    {
        var database = new Database { Mark = 4 };
        database.Instance.FetchHighestEventSequenceNumber(Arg.Any<CancellationToken>())
            .Returns<Task<long>>(_ => throw new InvalidOperationException("down"));

        var result = await probe(checkFor(HighWaterMarkScope.Everything, new HighWaterMarkTracker(), database));

        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldBe("Unhealthy: down");
        result.Exception.ShouldBeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task an_unhealthy_probe_with_auto_restart_restarts_through_the_coordinator_and_says_so()
    {
        var daemon = Substitute.For<IProjectionDaemon>();
        var coordinator = Substitute.For<IProjectionCoordinator>();
        coordinator.DaemonForDatabase("main").Returns(new ValueTask<IProjectionDaemon>(daemon));
        var stuck = new Database { Mark = 4, Highest = 10 };
        var tracker = new HighWaterMarkTracker();

        HighWaterMarkHealthCheck check() => new(() => HighWaterMarkScope.Everything,
            _ => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([stuck.Instance]),
            HighWaterMarkHealthCheck.ObserveFromProgressionAsync, Settings with { AutoRestart = true }, _time, tracker,
            () => coordinator);

        await probe(check());
        _time.Advance(Threshold);

        var first = await probe(check());
        first.Status.ShouldBe(HealthStatus.Unhealthy);
        first.Description.ShouldNotBeNull().ShouldEndWith("(the mark was NOT advanced).");

        (await probe(check())).Description.ShouldNotBeNull().ShouldEndWith(HighWaterMarkTracker.AlreadyRestarted);
        await daemon.Received(1).RestartHighWaterAgentAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task each_registration_keeps_its_own_tracker_and_reads_the_containers_clock()
    {
        var stuck = new Database { Mark = 4, Highest = 10 };
        var services = new ServiceCollection().AddSingleton(stuck).AddSingleton<TimeProvider>(_time)
            .BuildServiceProvider();

        HealthCheckRegistration register() => HighWaterMarkHealthCheck.CreateRegistration<Database>(
            HighWaterMarkHealthCheck.NameFor(typeof(Database)), Settings, _ => HighWaterMarkScope.Everything,
            (_, store, _) => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([store.Instance]), null, null,
            ["HighWater"]);

        var first = register();
        var second = register();
        first.Name.ShouldBe("HighWaterHealthCheck:Database");

        (await probe(first.Factory(services))).Status.ShouldBe(HealthStatus.Healthy);
        _time.Advance(Threshold);
        (await probe(second.Factory(services))).Status.ShouldBe(HealthStatus.Healthy);
        (await probe(first.Factory(services))).Status.ShouldBe(HealthStatus.Unhealthy);
    }

    #endregion
}
