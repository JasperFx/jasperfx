using EventTests.Projections;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Polly;
using Shouldly;

namespace EventTests.Daemon;

public class ProjectionCoordinatorBaseTests
{
    private static readonly ShardName TheShard = new("Trip", "All", 1);

    private static TestCoordinator BuildCoordinator(FakeDistributor distributor, FakeDaemon daemon,
        TimeSpan? leadershipPollingTime = null, ILogger? logger = null)
    {
        return new TestCoordinator(
            distributor,
            daemon,
            leadershipPollingTime: leadershipPollingTime ?? TimeSpan.FromSeconds(30),
            agentPauseTime: TimeSpan.FromSeconds(30),
            healthCheckPollingTime: TimeSpan.FromSeconds(30),
            logger: logger);
    }

    [Fact]
    public async Task starts_agents_for_a_set_we_already_hold_the_lock_for()
    {
        var set = new FakeProjectionSet("db1", [TheShard], 100);
        var daemon = new FakeDaemon();
        var distributor = new FakeDistributor([set]) { LockHeld = true };

        var coordinator = BuildCoordinator(distributor, daemon);
        await coordinator.StartAsync(CancellationToken.None);

        await WaitFor(() => daemon.Started.Contains(TheShard.Identity));

        await coordinator.StopAsync(CancellationToken.None);

        daemon.Started.ShouldContain(TheShard.Identity);
    }

    // The behavioral fix from #326: Polecat called StartAgentAsync raw — no
    // resilience, no lock-release-on-failure. The shared loop adopts Marten's
    // resilient tryStartAgent, so a failed agent start now releases the set's lock
    // (and ejects a paused shard) so another node can pick the set up.
    [Fact]
    public async Task releases_lock_when_agent_start_fails()
    {
        var set = new FakeProjectionSet("db1", [TheShard], 100);
        var daemon = new FakeDaemon { ThrowOnStart = true, StatusAfterFailure = AgentStatus.Paused };
        var distributor = new FakeDistributor([set]) { LockHeld = true };

        var coordinator = BuildCoordinator(distributor, daemon);
        await coordinator.StartAsync(CancellationToken.None);

        await WaitFor(() => distributor.ReleasedLocks.Contains(set));

        await coordinator.StopAsync(CancellationToken.None);

        distributor.ReleasedLocks.ShouldContain(set);
        daemon.Ejected.ShouldContain(TheShard.Identity);
    }

    // jasperfx#1321: such a shard is asked for on every pass, for as long as the rebuild is unfinished. The daemon
    // warns once for each state of the rebuild, so an error here on every pass would undo that, and giving the lock
    // away would only have the next node refuse it.
    [Fact]
    public async Task a_shard_with_an_unfinished_rebuild_is_neither_an_error_nor_a_reason_to_give_up_the_lock()
    {
        var set = new FakeProjectionSet("db1", [TheShard], 100);
        var daemon = new FakeDaemon
        {
            FailsStartsWith = new ShardStartException(TheShard.Identity, "It has an unfinished rebuild.",
                ShardStartFailureReason.RebuildIncomplete)
        };
        var distributor = new FakeDistributor([set]) { LockHeld = true };
        var logger = new CapturingLogger();

        var coordinator = BuildCoordinator(distributor, daemon, TimeSpan.FromMilliseconds(25), logger);
        await coordinator.StartAsync(CancellationToken.None);
        await WaitFor(() => daemon.StartAttempts > 2);
        await coordinator.StopAsync(CancellationToken.None);

        daemon.StartAttempts.ShouldBeGreaterThan(2);
        logger.Errors.ShouldBeEmpty();
        distributor.ReleasedLocks.ShouldBeEmpty();
    }

    [Fact]
    public async Task stops_agents_for_a_set_whose_lock_we_could_not_attain()
    {
        var set = new FakeProjectionSet("db1", [TheShard], 100);
        // We don't hold the lock and can't attain it — a set we used to run must be stopped.
        var daemon = new FakeDaemon { Status = AgentStatus.Running };
        var distributor = new FakeDistributor([set]) { LockHeld = false, CanAttain = false };

        var coordinator = BuildCoordinator(distributor, daemon);
        await coordinator.StartAsync(CancellationToken.None);

        await WaitFor(() => daemon.Stopped.Contains(TheShard.Identity));

        await coordinator.StopAsync(CancellationToken.None);

        daemon.Stopped.ShouldContain(TheShard.Identity);
    }

    [Fact]
    public async Task looks_for_new_releases_before_every_distribution()
    {
        // marten#6420: the released shard has to be in the very next distribution
        var database = new RolloutDatabase("db1");
        var storage = new RolloutStorage();
        var rollouts = new ProjectionRollouts(() => [new(TheShard.Name, TheShard.Version, true)],
            () => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([database.Database]), storage,
            NullLogger.Instance);

        var distributor = new FakeDistributor([]) { LockHeld = true };
        var coordinator = new TestCoordinator(distributor, new FakeDaemon(),
            TimeSpan.FromMilliseconds(25), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)) { TheRollouts = rollouts };

        await coordinator.StartAsync(CancellationToken.None);
        await WaitFor(() => storage.Reads > 1);
        rollouts.IsHeld(TheShard).ShouldBeTrue();

        // As another process releases it
        await storage.TryChangeStateAsync(new ProjectionRolloutRecord(TheShard.Name, TheShard.Version,
            ProjectionRolloutRecord.StoreScope, nameof(ProjectionRolloutState.Building)), null, default);
        await WaitFor(() => !rollouts.IsHeld(TheShard));

        await coordinator.StopAsync(CancellationToken.None);
        rollouts.IsHeld(TheShard).ShouldBeFalse();
    }

    // ---- jasperfx#489: per-tenant reconciliation in the start-agents pass ----
    //
    // Under per-tenant agent distribution the distributor re-expands each set's Names
    // from the current tenant list on every leadership cycle. The coordinator's owned
    // pass must converge the running agents onto those Names: tenants added on another
    // node get agents started (through the existing #487 tenant-bearing StartAgentAsync
    // branch), removed tenants get their agents reaped, and the store-global agent left
    // over from a pre-expansion cycle is retired once per-tenant names appear (same
    // shape as Wolverine's #3328 stale-agent retirement).

    [Fact]
    public async Task starts_an_agent_for_a_tenant_added_between_leadership_cycles()
    {
        var t1 = TheShard.ForTenant("t1");
        var daemon = new FakeDaemon();
        var distributor = new FakeDistributor([new FakeProjectionSet("db1", [t1], 100)]) { LockHeld = true };

        var coordinator = BuildCoordinator(distributor, daemon, TimeSpan.FromMilliseconds(25));
        await coordinator.StartAsync(CancellationToken.None);
        await WaitFor(() => daemon.Started.Contains("Trip:All:t1"));

        // A tenant registered on another node shows up in the next cycle's expansion.
        distributor.Sets = [new FakeProjectionSet("db1", [t1, TheShard.ForTenant("t2")], 100)];
        await WaitFor(() => daemon.Started.Contains("Trip:All:t2"));

        await coordinator.StopAsync(CancellationToken.None);

        daemon.Started.ShouldContain("Trip:All:t2");
        // The tenant that was already running is untouched.
        daemon.Stopped.ShouldNotContain("Trip:All:t1");
    }

    [Fact]
    public async Task reaps_the_agent_for_a_tenant_removed_between_leadership_cycles()
    {
        var t1 = TheShard.ForTenant("t1");
        var t2 = TheShard.ForTenant("t2");
        var daemon = new FakeDaemon();
        var distributor = new FakeDistributor([new FakeProjectionSet("db1", [t1, t2], 100)]) { LockHeld = true };

        var coordinator = BuildCoordinator(distributor, daemon, TimeSpan.FromMilliseconds(25));
        await coordinator.StartAsync(CancellationToken.None);
        await WaitFor(() => daemon.Started.Contains("Trip:All:t1") && daemon.Started.Contains("Trip:All:t2"));

        // Tenant t2 was removed — the next expansion no longer carries its name.
        distributor.Sets = [new FakeProjectionSet("db1", [t1], 100)];
        await WaitFor(() => daemon.Stopped.Contains("Trip:All:t2"));

        await coordinator.StopAsync(CancellationToken.None);

        daemon.Stopped.ShouldContain("Trip:All:t2");
        daemon.Stopped.ShouldNotContain("Trip:All:t1");
        daemon.CurrentAgents().Select(x => x.Name.Identity).ShouldBe(["Trip:All:t1"]);
    }

    [Fact]
    public async Task retires_a_store_global_agent_when_per_tenant_names_first_appear()
    {
        var daemon = new FakeDaemon();
        // Store-global agent left over from a cycle before the store's tenant list
        // could be enumerated (the transition edge).
        daemon.SeedRunningAgent(TheShard);

        var distributor = new FakeDistributor([new FakeProjectionSet("db1", [TheShard.ForTenant("t1")], 100)])
        {
            LockHeld = true
        };

        var coordinator = BuildCoordinator(distributor, daemon);
        await coordinator.StartAsync(CancellationToken.None);
        await WaitFor(() => daemon.Started.Contains("Trip:All:t1"));

        await coordinator.StopAsync(CancellationToken.None);

        daemon.Stopped.ShouldContain("Trip:All");
        // The stale store-global agent stops BEFORE its per-tenant replacement starts,
        // so the two never process the same events concurrently.
        daemon.Log.IndexOf("stop:Trip:All").ShouldBeLessThan(daemon.Log.IndexOf("start:Trip:All:t1"));
    }

    [Fact]
    public async Task reaping_matches_on_the_tenant_neutral_base_and_never_touches_other_projections()
    {
        var daemon = new FakeDaemon();
        // Agents for a DIFFERENT projection on the same daemon — one store-global, one
        // tenant-bearing — must never be reaped by the Trip set's reconciliation.
        var day = new ShardName("Day", "All", 1);
        daemon.SeedRunningAgent(day);
        daemon.SeedRunningAgent(day.ForTenant("t9"));

        var distributor = new FakeDistributor([new FakeProjectionSet("db1", [TheShard.ForTenant("t1")], 100)])
        {
            LockHeld = true
        };

        var coordinator = BuildCoordinator(distributor, daemon);
        await coordinator.StartAsync(CancellationToken.None);
        await WaitFor(() => daemon.Started.Contains("Trip:All:t1"));

        await coordinator.StopAsync(CancellationToken.None);

        daemon.Stopped.ShouldBeEmpty();
    }

    [Fact]
    public async Task reconciliation_is_inert_for_a_non_partitioned_set()
    {
        // A store that does not distribute agents per tenant keeps store-global Names,
        // so the reconciliation pass finds nothing to reap across leadership cycles.
        var daemon = new FakeDaemon();
        var distributor = new FakeDistributor([new FakeProjectionSet("db1", [TheShard], 100)]) { LockHeld = true };

        var coordinator = BuildCoordinator(distributor, daemon, TimeSpan.FromMilliseconds(25));
        await coordinator.StartAsync(CancellationToken.None);
        await WaitFor(() => daemon.Started.Contains(TheShard.Identity));

        // Let several more leadership cycles run.
        await Task.Delay(250, TestContext.Current.CancellationToken);

        await coordinator.StopAsync(CancellationToken.None);

        daemon.Stopped.ShouldBeEmpty();
        // And the running agent was never churned — exactly one start.
        daemon.Started.Count(x => x == TheShard.Identity).ShouldBe(1);
    }

    // ---- jasperfx#499: shutdown drain race in the lock-attempt catch ----
    //
    // The per-set error handler used to treat ANY exception from TryAttainLockAsync as a
    // transient "will retry later" and loop again after a Task.Delay. During host shutdown
    // that amplified one racing OpenAsync against a disposing NpgsqlDataSource into a burst
    // of ObjectDisposedException aborts (marten#4874 case B). The loop must now terminate.

    [Fact]
    public async Task terminates_the_loop_when_the_data_source_is_disposed_mid_lock_attempt()
    {
        var set = new FakeProjectionSet("db1", [TheShard], 100);
        var daemon = new FakeDaemon();
        // Every lock attempt faults the way a disposed pool does. A re-polling loop would
        // keep incrementing AttainAttempts forever; the fix returns out of executeAsync.
        var distributor = new FakeDistributor([set])
        {
            AttainFault = _ => new ObjectDisposedException("Npgsql.PoolingDataSource")
        };

        var coordinator = BuildCoordinator(distributor, daemon, TimeSpan.FromMilliseconds(10));
        await coordinator.StartAsync(CancellationToken.None);

        await WaitFor(() => distributor.AttainAttempts >= 1);

        // Give a re-polling loop ample opportunity to fire again (poll time is 10ms).
        await Task.Delay(250, TestContext.Current.CancellationToken);
        distributor.AttainAttempts.ShouldBe(1);

        // No agents were started against the dead data source.
        daemon.Started.ShouldBeEmpty();

        await coordinator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task terminates_on_a_wrapped_cancellation_during_a_lock_attempt_without_logging_a_lock_error()
    {
        var set = new FakeProjectionSet("db1", [TheShard], 100);
        var daemon = new FakeDaemon();
        var logger = new CapturingLogger();

        // The lock attempt is in-flight (blocked on the loop's own token) when the coordinator
        // is stopped; its cancellation surfaces WRAPPED. The loop must return on the
        // stoppingToken check rather than logging a "will retry later" lock error.
        var distributor = new FakeDistributor([set]) { BlockThenWrapCancellation = true };

        var coordinator = BuildCoordinator(distributor, daemon, TimeSpan.FromMilliseconds(10), logger);
        await coordinator.StartAsync(CancellationToken.None);

        // Wait until the loop is parked inside the in-flight lock attempt.
        await WaitFor(() => distributor.AttainAttempts >= 1);

        // Stopping cancels the loop token, faulting the in-flight attempt with the wrapped
        // OperationCanceledException. StopAsync completes cleanly (no drain deadlock) once the
        // loop returns.
        await coordinator.StopAsync(CancellationToken.None);

        distributor.AttainAttempts.ShouldBe(1);
        daemon.Started.ShouldBeEmpty();
        logger.Errors.ShouldNotContain(x => x.Contains("Error trying to attain a lock"));
    }

    [Fact]
    public async Task stop_releases_all_locks_and_disposes_daemons()
    {
        var daemon = new FakeDaemon();
        var distributor = new FakeDistributor([]);

        var coordinator = BuildCoordinator(distributor, daemon);
        await coordinator.StartAsync(CancellationToken.None);
        // Touch the cache so there is a daemon to dispose / stop.
        coordinator.ForceResolve();

        await coordinator.StopAsync(CancellationToken.None);

        distributor.ReleaseAllLocksCount.ShouldBeGreaterThanOrEqualTo(1);
        daemon.DisposeCount.ShouldBeGreaterThanOrEqualTo(1);
        daemon.StopAllCount.ShouldBeGreaterThanOrEqualTo(1);
    }

    // ---- marten#5055: shutdown over already-disposed daemons ----
    //
    // StopAsync disposes every resolved daemon, but the subclass cache used to keep handing them
    // back. Any second Pause/Stop (double AddAsyncDaemon hosted-service registration, user pause +
    // host stop, Wolverine quiesce + host stop) then fanned StopAllAsync out over disposed daemons,
    // logging "Error while trying to stop daemon agents" with an ObjectDisposedException per daemon
    // on every pod shutdown.

    [Fact]
    public async Task stop_purges_the_resolved_daemon_cache()
    {
        var daemon = new FakeDaemon();
        var distributor = new FakeDistributor([]);

        var coordinator = BuildCoordinator(distributor, daemon);
        await coordinator.StartAsync(CancellationToken.None);
        coordinator.ForceResolve();

        await coordinator.StopAsync(CancellationToken.None);

        // The disposed daemons are gone, so a later ResumeAsync (or daemon accessor path) has to
        // resolve fresh ones instead of handing back a dead instance.
        coordinator.VisibleResolvedDaemons.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_second_stop_neither_throws_nor_logs_an_error_over_the_disposed_daemons()
    {
        var logger = new CapturingLogger();
        // Behaves like the pre-fix real daemon: StopAllAsync throws ObjectDisposedException once the
        // daemon has been disposed, so this test fails if the cache purge ever regresses.
        var daemon = new FakeDaemon { ThrowObjectDisposedOnStopAllWhenDisposed = true };
        var distributor = new FakeDistributor([]);

        var coordinator = BuildCoordinator(distributor, daemon, logger: logger);
        await coordinator.StartAsync(CancellationToken.None);
        coordinator.ForceResolve();

        await coordinator.StopAsync(CancellationToken.None);
        await Should.NotThrowAsync(() => coordinator.StopAsync(CancellationToken.None));

        // The first stop did the real work; the second had nothing to fan out over.
        daemon.StopAllCount.ShouldBe(1);
        daemon.DisposeCount.ShouldBe(1);
        logger.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task pausing_over_an_already_disposed_daemon_logs_debug_not_error()
    {
        // A daemon disposed out from under the coordinator (e.g. a store shutdown racing a pause)
        // still surfaces ObjectDisposedException from StopAllAsync. That is benign — there is
        // nothing left to stop — so it must land at Debug, not as the issue's Error log.
        var logger = new CapturingLogger();
        var daemon = new FakeDaemon { ThrowObjectDisposedOnStopAllWhenDisposed = true };
        var distributor = new FakeDistributor([]);

        var coordinator = BuildCoordinator(distributor, daemon, logger: logger);
        await coordinator.StartAsync(CancellationToken.None);
        coordinator.ForceResolve();
        daemon.Dispose();

        await Should.NotThrowAsync(() => coordinator.PauseAsync());

        logger.Errors.ShouldBeEmpty();
        logger.Debugs.ShouldContain(x => x.Contains("already disposed"));
    }

    // ---- #592: a second StartAsync must not orphan the previous leadership loop ----
    //
    // StartAsync used to do `_cancellation?.SafeDispose()` and build a fresh source + runner.
    // Disposing a CancellationTokenSource does NOT cancel it, and _runner was overwritten, so the
    // previous executeAsync kept polling forever over a task no drainRunner would ever await.
    // ResumeAsync is StartAsync, so any resume that was not preceded by PauseAsync leaked a loop
    // that outlived StopAsync — re-attaining leadership after ReleaseAllLocks, and stranding the
    // advisory-lock handle it won after that lock had been disposed (JasperFx/weasel#396,
    // JasperFx/marten#5090).

    [Fact]
    public async Task a_second_start_does_not_leave_an_orphaned_leadership_loop()
    {
        var set = new FakeProjectionSet("db1", [TheShard], 100);
        var daemon = new FakeDaemon();
        // Never "already held", always attainable => every poll calls TryAttainLockAsync, so
        // AttainAttempts is a direct liveness counter for the loop.
        var distributor = new FakeDistributor([set]);

        var coordinator = BuildCoordinator(distributor, daemon, TimeSpan.FromMilliseconds(10));
        await coordinator.StartAsync(CancellationToken.None);
        await WaitFor(() => distributor.AttainAttempts >= 1);

        // The orphaning call: resume with no PauseAsync in between.
        await coordinator.ResumeAsync();
        var afterResume = distributor.AttainAttempts;
        await WaitFor(() => distributor.AttainAttempts > afterResume);

        await coordinator.StopAsync(CancellationToken.None);

        // Nothing may poll after the coordinator has stopped and released its locks.
        var afterStop = distributor.AttainAttempts;
        await Task.Delay(250, TestContext.Current.CancellationToken);
        distributor.AttainAttempts.ShouldBe(afterStop);
    }

    [Fact]
    public async Task pause_then_resume_still_restarts_the_leadership_loop()
    {
        var set = new FakeProjectionSet("db1", [TheShard], 100);
        var daemon = new FakeDaemon();
        var distributor = new FakeDistributor([set]);

        var coordinator = BuildCoordinator(distributor, daemon, TimeSpan.FromMilliseconds(10));
        await coordinator.StartAsync(CancellationToken.None);
        await WaitFor(() => distributor.AttainAttempts >= 1);

        await coordinator.PauseAsync();

        // Paused means paused: the loop is drained, so the counter stops moving.
        var afterPause = distributor.AttainAttempts;
        await Task.Delay(150, TestContext.Current.CancellationToken);
        distributor.AttainAttempts.ShouldBe(afterPause);

        await coordinator.ResumeAsync();
        await WaitFor(() => distributor.AttainAttempts > afterPause);
        distributor.AttainAttempts.ShouldBeGreaterThan(afterPause);

        await coordinator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task repeated_start_stop_cycles_never_throw_on_a_spent_cancellation_source()
    {
        var daemon = new FakeDaemon();
        var distributor = new FakeDistributor([]);

        var coordinator = BuildCoordinator(distributor, daemon, TimeSpan.FromMilliseconds(10));

        for (var i = 0; i < 3; i++)
        {
            await Should.NotThrowAsync(() => coordinator.StartAsync(CancellationToken.None));
            await Should.NotThrowAsync(() => coordinator.StopAsync(CancellationToken.None));
        }

        // And a pause over an already-stopped coordinator is inert rather than cancelling a
        // disposed source.
        await Should.NotThrowAsync(() => coordinator.PauseAsync());
    }

    // #352: a coordinator can be legitimately constructed but never started when the async
    // daemon is Disabled — the store's BuildDistributor returns null because there is nothing
    // to coordinate. The ctor must not reject that; the lifecycle methods must no-op cleanly.
    [Fact]
    public void can_be_constructed_with_a_null_distributor()
    {
        var coordinator = new TestCoordinator(
            distributor: null,
            new FakeDaemon(),
            leadershipPollingTime: TimeSpan.FromSeconds(30),
            agentPauseTime: TimeSpan.FromSeconds(30),
            healthCheckPollingTime: TimeSpan.FromSeconds(30));

        coordinator.Distributor.ShouldBeNull();
    }

    [Fact]
    public async Task start_and_stop_no_op_when_the_distributor_is_null()
    {
        var daemon = new FakeDaemon();
        var coordinator = new TestCoordinator(
            distributor: null,
            daemon,
            leadershipPollingTime: TimeSpan.FromSeconds(30),
            agentPauseTime: TimeSpan.FromSeconds(30),
            healthCheckPollingTime: TimeSpan.FromSeconds(30));

        // No runner spins up, and neither lifecycle call throws on the absent distributor.
        await Should.NotThrowAsync(() => coordinator.StartAsync(CancellationToken.None));
        await Should.NotThrowAsync(() => coordinator.StopAsync(CancellationToken.None));

        // The loop never ran, so no agents were touched.
        daemon.Started.ShouldBeEmpty();
    }

    // ---- jasperfx#1409: a failed lock attempt is retried, so it is a Warning, not an Error ----

    [Fact]
    public async Task a_failed_lock_attempt_is_logged_as_a_warning_and_retried()
    {
        var set = new FakeProjectionSet("db1", [TheShard], 100);
        var daemon = new FakeDaemon();
        var logger = new CapturingLogger();

        // The first attempt fails the way a transient Npgsql connection failure does; later ones succeed.
        var transient = new System.Net.Sockets.SocketException(11);
        var distributor = new FakeDistributor([set])
        {
            AttainFault = attempt => attempt == 1 ? transient : null
        };

        var coordinator = BuildCoordinator(distributor, daemon, TimeSpan.FromMilliseconds(10), logger);
        await coordinator.StartAsync(CancellationToken.None);

        // The loop keeps retrying and recovers by itself
        await WaitFor(() => daemon.Started.Contains(TheShard.Identity));
        await coordinator.StopAsync(CancellationToken.None);

        distributor.AttainAttempts.ShouldBeGreaterThanOrEqualTo(2);
        daemon.Started.ShouldContain(TheShard.Identity);

        logger.Errors.ShouldBeEmpty();
        var warning = logger.Warnings.ShouldHaveSingleItem();
        warning.Message.ShouldContain($"Error trying to attain a lock for set {TheShard.Identity} and lock id 100. Will retry later");
        warning.Exception.ShouldBeSameAs(transient);
    }

    // ---- jasperfx#1425: a pause that cancels a starting shard is not a failed start ----

    [Fact]
    public async Task a_pause_cancelling_a_shard_start_logs_debug_and_still_releases_the_lock()
    {
        var set = new FakeProjectionSet("db1", [TheShard], 100);
        var daemon = new FakeDaemon { BlockStartUntilCancelled = true, StatusAfterFailure = AgentStatus.Paused };
        var distributor = new FakeDistributor([set]) { LockHeld = true };
        var logger = new CapturingLogger();

        var coordinator = BuildCoordinator(distributor, daemon, logger: logger);
        await coordinator.StartAsync(CancellationToken.None);

        // Wait until the shard start is in flight, then pause, which cancels it
        await WaitFor(() => daemon.StartAttempts >= 1);
        daemon.StartAttempts.ShouldBe(1);
        await coordinator.PauseAsync();

        logger.Errors.ShouldBeEmpty();
        logger.Debugs.ShouldContain(x => x.Contains($"Start of subscription {TheShard.Identity} on database db1 was cancelled"));

        // Cleaned up exactly as a failed start would be
        distributor.ReleasedLocks.ShouldContain(set);
        daemon.Ejected.ShouldContain(TheShard.Identity);
    }

    [Fact]
    public async Task a_shard_start_cancelled_by_something_other_than_a_pause_is_still_an_error()
    {
        var set = new FakeProjectionSet("db1", [TheShard], 100);
        var daemon = new FakeDaemon { ThrowCancelledOnStart = true };
        var distributor = new FakeDistributor([set]) { LockHeld = true };
        var logger = new CapturingLogger();

        var coordinator = BuildCoordinator(distributor, daemon, logger: logger);
        await coordinator.StartAsync(CancellationToken.None);

        await WaitFor(() => distributor.ReleasedLocks.Contains(set));
        await coordinator.StopAsync(CancellationToken.None);

        logger.Errors.ShouldContain(x => x.Contains($"Error trying to start subscription {TheShard.Identity}"));
        distributor.ReleasedLocks.ShouldContain(set);
    }

    [Fact]
    public async Task pausing_over_daemon_agents_that_report_cancellation_logs_debug_not_error()
    {
        var logger = new CapturingLogger();
        var daemon = new FakeDaemon { ThrowCancelledOnStopAll = true };
        var distributor = new FakeDistributor([]);

        var coordinator = BuildCoordinator(distributor, daemon, logger: logger);
        await coordinator.StartAsync(CancellationToken.None);
        coordinator.ForceResolve();

        await Should.NotThrowAsync(() => coordinator.PauseAsync());

        logger.Errors.ShouldBeEmpty();
        logger.Debugs.ShouldContain(x => x.Contains("cancelled while pausing"));
    }

    // marten#6348: a tenant database that is evicted (it leaves the distribution) and enabled again (a new database
    // instance under the same identifier) must get a new daemon and a new lock, never the evicted database's

    [Fact]
    public async Task an_evicted_database_has_its_daemon_retired_and_its_lock_forgotten()
    {
        var tenantA = new FakeDatabase("tenant_a");
        var tenantB = new FakeDatabase("tenant_b");
        var distributor = new FakeDistributor([
            new FakeProjectionSet(tenantA, [TheShard], 100), new FakeProjectionSet(tenantB, [TheShard], 100)
        ]) { LockHeld = true };

        var coordinator = new PerDatabaseCoordinator(distributor, canRemoveOneDaemon: true);
        await coordinator.StartAsync(CancellationToken.None);
        await WaitFor(() => coordinator.DaemonsBuilt.Count == 2 && coordinator.DaemonsBuilt.All(x => x.Daemon.Started.Count == 1));

        var evicted = coordinator.DaemonsBuilt.Single(x => x.Database == tenantA).Daemon;
        var untouched = coordinator.DaemonsBuilt.Single(x => x.Database == tenantB).Daemon;

        // tenant_a is disabled and evicted
        distributor.Sets = [new FakeProjectionSet(tenantB, [TheShard], 100)];
        await WaitFor(() => evicted.DisposeCount > 0);

        await coordinator.StopAsync(CancellationToken.None);

        evicted.StopAllCount.ShouldBeGreaterThan(0);
        evicted.DisposeCount.ShouldBeGreaterThan(0);
        distributor.ForgottenDatabases.ShouldContain("tenant_a");
        distributor.ForgottenDatabases.ShouldNotContain("tenant_b");

        // Retiring one database never touches the others
        untouched.Stopped.ShouldBeEmpty();
        distributor.ReleaseAllLocksCount.ShouldBe(1); // only the StopAsync above
    }

    [Fact]
    public async Task a_database_enabled_again_gets_a_new_daemon_rather_than_the_evicted_one()
    {
        var evictedInstance = new FakeDatabase("tenant_a");
        var distributor = new FakeDistributor([new FakeProjectionSet(evictedInstance, [TheShard], 100)]) { LockHeld = true };

        var coordinator = new PerDatabaseCoordinator(distributor, canRemoveOneDaemon: true);
        await coordinator.StartAsync(CancellationToken.None);
        await WaitFor(() => coordinator.DaemonsBuilt.Count == 1 && coordinator.DaemonsBuilt[0].Daemon.Started.Count == 1);

        // Enabled again within one leadership cycle: the same identifier, a new database instance
        var reenabledInstance = new FakeDatabase("tenant_a");
        distributor.Sets = [new FakeProjectionSet(reenabledInstance, [TheShard], 100)];
        await WaitFor(() => coordinator.DaemonsBuilt.Count == 2 && coordinator.DaemonsBuilt[1].Daemon.Started.Count == 1);

        await coordinator.StopAsync(CancellationToken.None);

        coordinator.DaemonsBuilt.Select(x => x.Database).ShouldBe([evictedInstance, reenabledInstance]);
        coordinator.DaemonsBuilt[0].Daemon.DisposeCount.ShouldBeGreaterThan(0);
        coordinator.DaemonsBuilt[1].Daemon.Started.ShouldBe([TheShard.Identity]);
        distributor.ForgottenDatabases.ShouldContain("tenant_a");
    }

    [Fact]
    public async Task a_store_that_cannot_drop_one_daemon_has_every_daemon_started_over()
    {
        var tenantA = new FakeDatabase("tenant_a");
        var tenantB = new FakeDatabase("tenant_b");
        var distributor = new FakeDistributor([
            new FakeProjectionSet(tenantA, [TheShard], 100), new FakeProjectionSet(tenantB, [TheShard], 100)
        ]) { LockHeld = true };

        var coordinator = new PerDatabaseCoordinator(distributor, canRemoveOneDaemon: false);
        await coordinator.StartAsync(CancellationToken.None);
        await WaitFor(() => coordinator.DaemonsBuilt.Count == 2 && coordinator.DaemonsBuilt.All(x => x.Daemon.Started.Count == 1));

        // tenant_a is replaced by a new instance
        var reenabled = new FakeDatabase("tenant_a");
        distributor.Sets = [new FakeProjectionSet(reenabled, [TheShard], 100), new FakeProjectionSet(tenantB, [TheShard], 100)];
        await WaitFor(() => coordinator.DaemonsBuilt.Count == 4 && coordinator.DaemonsBuilt.Skip(2).All(x => x.Daemon.Started.Count == 1));

        await coordinator.StopAsync(CancellationToken.None);

        // Both original daemons were stopped and disposed, every lock released, and both databases started over on
        // new daemons, the re-enabled one over its new instance
        coordinator.DaemonsBuilt.Take(2).ShouldAllBe(x => x.Daemon.DisposeCount > 0);
        coordinator.DaemonsBuilt.Skip(2).Select(x => x.Database).ShouldBe([reenabled, tenantB], ignoreOrder: true);
        distributor.ReleaseAllLocksCount.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task a_database_that_stays_keeps_its_daemon_across_leadership_cycles()
    {
        var distributor = new FakeDistributor([new FakeProjectionSet("db1", [TheShard], 100)]) { LockHeld = true };

        var coordinator = new PerDatabaseCoordinator(distributor, canRemoveOneDaemon: false);
        await coordinator.StartAsync(CancellationToken.None);
        await WaitFor(() => coordinator.DaemonsBuilt.Count == 1 && coordinator.DaemonsBuilt[0].Daemon.Started.Count == 1);

        // Several more passes, each with a freshly built set over the same database instance
        for (var i = 0; i < 4; i++)
        {
            distributor.Sets = [new FakeProjectionSet("db1", [TheShard], 100)];
            await Task.Delay(40);
        }

        await coordinator.StopAsync(CancellationToken.None);

        coordinator.DaemonsBuilt.Count.ShouldBe(1);
        distributor.ForgottenDatabases.ShouldBeEmpty();
        distributor.ReleaseAllLocksCount.ShouldBe(1);
    }

    private static async Task WaitFor(Func<bool> condition, int timeoutMs = 3000)
    {
        var elapsed = 0;
        while (!condition() && elapsed < timeoutMs)
        {
            await Task.Delay(25);
            elapsed += 25;
        }
    }

    // Minimal ILogger that records the formatted message of every Error-, Warning- and Debug-level entry so a
    // test can assert which catch branch fired (e.g. marten#5055's benign-disposal Debug vs. the
    // "Error while trying to stop daemon agents" Error).
    private sealed class CapturingLogger : ILogger
    {
        public List<string> Errors { get; } = [];
        public List<string> Debugs { get; } = [];
        public List<(string Message, Exception? Exception)> Warnings { get; } = [];

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                lock (Warnings)
                {
                    Warnings.Add((formatter(state, exception), exception));
                }
            }
            else if (logLevel == LogLevel.Error)
            {
                lock (Errors)
                {
                    Errors.Add(formatter(state, exception));
                }
            }
            else if (logLevel == LogLevel.Debug)
            {
                lock (Debugs)
                {
                    Debugs.Add(formatter(state, exception));
                }
            }
        }

        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    // marten#6348: a daemon per database, cached by identifier the way Marten's and Polecat's coordinators cache them
    private sealed class PerDatabaseCoordinator(FakeDistributor distributor, bool canRemoveOneDaemon)
        : ProjectionCoordinatorBase(distributor, NullLogger.Instance, ResiliencePipeline.Empty, TimeProvider.System,
            TimeSpan.FromMilliseconds(25), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30))
    {
        private readonly Dictionary<string, FakeDaemon> _daemons = new();

        public List<(IProjectionDatabase Database, FakeDaemon Daemon)> DaemonsBuilt { get; } = [];

        protected override IProjectionDaemon ResolveDaemon(IProjectionSet set)
        {
            lock (_daemons)
            {
                if (_daemons.TryGetValue(set.Database.Identifier, out var daemon)) return daemon;

                daemon = new FakeDaemon();
                _daemons[set.Database.Identifier] = daemon;
                DaemonsBuilt.Add((set.Database, daemon));
                return daemon;
            }
        }

        protected override IReadOnlyList<IProjectionDaemon> ResolvedDaemons()
        {
            lock (_daemons) return _daemons.Values.ToArray();
        }

        protected override void ClearResolvedDaemons()
        {
            lock (_daemons) _daemons.Clear();
        }

        protected override bool TryRemoveResolvedDaemon(string databaseIdentifier, out IProjectionDaemon? daemon)
        {
            daemon = null;
            if (!canRemoveOneDaemon) return false;

            lock (_daemons)
            {
                if (_daemons.Remove(databaseIdentifier, out var removed)) daemon = removed;
            }

            return true;
        }

        public override IProjectionDaemon DaemonForMainDatabase() => throw new NotSupportedException();

        public override ValueTask<IProjectionDaemon> DaemonForDatabase(string databaseIdentifier)
            => throw new NotSupportedException();

        public override ValueTask<IReadOnlyList<IProjectionDaemon>> AllDaemonsAsync()
            => new(ResolvedDaemons());
    }

    private sealed class TestCoordinator : ProjectionCoordinatorBase
    {
        private readonly FakeDaemon _daemon;

        public TestCoordinator(IProjectionDistributor? distributor, FakeDaemon daemon,
            TimeSpan leadershipPollingTime, TimeSpan agentPauseTime, TimeSpan healthCheckPollingTime,
            ILogger? logger = null)
            : base(distributor, logger ?? NullLogger.Instance, ResiliencePipeline.Empty, TimeProvider.System,
                leadershipPollingTime, agentPauseTime, healthCheckPollingTime)
        {
            _daemon = daemon;
        }

        private bool _resolved;

        public void ForceResolve() => _resolved = true;

        public ProjectionRollouts? TheRollouts { get; init; }

        protected override ProjectionRollouts? Rollouts => TheRollouts;

        protected override IProjectionDaemon ResolveDaemon(IProjectionSet set)
        {
            _resolved = true;
            return _daemon;
        }

        protected override IReadOnlyList<IProjectionDaemon> ResolvedDaemons()
            => _resolved ? [_daemon] : [];

        protected override void ClearResolvedDaemons() => _resolved = false;

        // Exposes the protected snapshot so marten#5055 tests can assert the cache is purged.
        public IReadOnlyList<IProjectionDaemon> VisibleResolvedDaemons => ResolvedDaemons();

        public override IProjectionDaemon DaemonForMainDatabase() => _daemon;

        public override ValueTask<IProjectionDaemon> DaemonForDatabase(string databaseIdentifier)
            => new(_daemon);

        public override ValueTask<IReadOnlyList<IProjectionDaemon>> AllDaemonsAsync()
            => new(new IProjectionDaemon[] { _daemon });
    }

    private sealed class FakeProjectionSet(IProjectionDatabase database, IReadOnlyList<ShardName> names, int lockId) : IProjectionSet
    {
        // marten#6348: a real store hands back the same database instance for an identifier on every distribution
        // pass, and the coordinator reads a new instance as a replaced database, so the fakes do the same
        public FakeProjectionSet(string id, IReadOnlyList<ShardName> names, int lockId)
            : this(FakeDatabase.Named(id), names, lockId)
        {
        }

        public int LockId { get; } = lockId;
        public IProjectionDatabase Database { get; } = database;
        public IReadOnlyList<ShardName> Names { get; } = names;
    }

    private sealed class FakeDatabase(string id) : IProjectionDatabase
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, FakeDatabase> _named = new();

        public static FakeDatabase Named(string id) => _named.GetOrAdd(id, static x => new FakeDatabase(x));

        public string Identifier { get; } = id;
        public Uri DatabaseUri { get; } = new($"fake://{id}");
    }

    private sealed class FakeDistributor(IReadOnlyList<IProjectionSet> sets) : IProjectionDistributor
    {
        // Mutable so jasperfx#489 reconciliation tests can change the distribution
        // between leadership cycles, the way a real distributor re-expands tenant
        // lists on every BuildDistributionAsync call.
        private volatile IReadOnlyList<IProjectionSet> _sets = sets;

        public IReadOnlyList<IProjectionSet> Sets
        {
            set => _sets = value;
        }

        public bool LockHeld { get; init; }
        public bool CanAttain { get; init; } = true;

        // jasperfx#499: lets a test model the shutdown drain race where TryAttainLockAsync
        // faults because the underlying data source is being disposed. Returns the exception
        // to throw for a given attempt (null = attain normally); the counter records how many
        // attempts the loop made, so a test can prove it did not re-poll a dead pool.
        public Func<int, Exception?>? AttainFault { get; init; }
        public int AttainAttempts;

        // jasperfx#499: models a lock attempt that is in-flight when the loop is cancelled and
        // whose cancellation surfaces WRAPPED (not a bare OperationCanceledException) — the case
        // the inner catch must terminate on rather than logging as a lock error and re-polling.
        public bool BlockThenWrapCancellation { get; init; }

        public List<IProjectionSet> ReleasedLocks { get; } = [];
        public int ReleaseAllLocksCount { get; private set; }

        public ValueTask<IReadOnlyList<IProjectionSet>> BuildDistributionAsync() => new(_sets);
        public Task RandomWait(CancellationToken token) => Task.CompletedTask;
        public bool HasLock(IProjectionSet set) => LockHeld;

        public async Task<bool> TryAttainLockAsync(IProjectionSet set, CancellationToken token)
        {
            var attempt = Interlocked.Increment(ref AttainAttempts);

            if (BlockThenWrapCancellation)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException oce)
                {
                    // e.g. Medallion's TryAcquireAsync surfacing a cancelled OpenAsync wrapped.
                    throw new InvalidOperationException("wrapped shutdown cancellation", oce);
                }
            }

            var fault = AttainFault?.Invoke(attempt);
            if (fault != null)
            {
                throw fault;
            }

            return CanAttain;
        }

        public Task ReleaseLockAsync(IProjectionSet set)
        {
            ReleasedLocks.Add(set);
            return Task.CompletedTask;
        }

        public Task ReleaseAllLocks()
        {
            ReleaseAllLocksCount++;
            return Task.CompletedTask;
        }

        public List<string> ForgottenDatabases { get; } = [];

        public ValueTask ForgetDatabaseAsync(string databaseIdentifier)
        {
            lock (ForgottenDatabases)
            {
                ForgottenDatabases.Add(databaseIdentifier);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // IProjectionDaemon is large; the coordinator loop only touches the members
    // implemented here. The rest throw so an accidental new dependency surfaces loudly.
    private sealed class FakeDaemon : IProjectionDaemon
    {
        public bool ThrowOnStart { get; init; }

        // jasperfx#1321: a start the daemon refuses
        public Exception? FailsStartsWith { get; init; }

        // jasperfx#1425: a start that is still in flight when the coordinator pauses, and so is cancelled
        public bool BlockStartUntilCancelled { get; init; }

        // jasperfx#1425: a start that fails with a cancellation the coordinator did not ask for
        public bool ThrowCancelledOnStart { get; init; }

        // jasperfx#1425: stopping the agents while pausing surfaces their cancellation
        public bool ThrowCancelledOnStopAll { get; init; }

        public int StartAttempts;
        public AgentStatus Status { get; init; } = AgentStatus.Stopped;
        public AgentStatus StatusAfterFailure { get; init; } = AgentStatus.Stopped;

        public List<string> Started { get; } = [];
        public List<string> Stopped { get; } = [];
        public List<string> Ejected { get; } = [];

        // Interleaved start:/stop: record so tests can assert ordering — e.g. the
        // jasperfx#489 transition edge where the stale store-global agent must stop
        // BEFORE its per-tenant replacements start.
        public List<string> Log { get; } = [];

        public int DisposeCount { get; private set; }
        public int StopAllCount { get; private set; }

        // marten#5055: mimics the real JasperFxAsyncDaemon BEFORE the fix — StopAllAsync on a disposed
        // daemon read _cancellation.Token off a disposed CancellationTokenSource and threw.
        public bool ThrowObjectDisposedOnStopAllWhenDisposed { get; init; }

        private readonly List<ISubscriptionAgent> _agents = [];
        private bool _failed;

        // Pre-load a running agent, e.g. a store-global agent left over from a
        // pre-expansion leadership cycle.
        public void SeedRunningAgent(ShardName name) => addAgent(name);

        private void addAgent(ShardName name)
        {
            lock (_agents)
            {
                _agents.RemoveAll(x => x.Name.Identity == name.Identity);
                var agent = Substitute.For<ISubscriptionAgent>();
                agent.Name.Returns(name);
                agent.Status.Returns(AgentStatus.Running);
                _agents.Add(agent);
            }
        }

        public async Task StartAgentAsync(string shardName, CancellationToken token)
        {
            Interlocked.Increment(ref StartAttempts);

            // Refused before anything of the shard exists, so there is nothing to eject afterwards
            if (FailsStartsWith != null) throw FailsStartsWith;

            if (ThrowOnStart)
            {
                _failed = true;
                throw new InvalidOperationException("boom");
            }

            if (ThrowCancelledOnStart)
            {
                _failed = true;
                throw new OperationCanceledException("cancelled by something other than the coordinator");
            }

            if (BlockStartUntilCancelled)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                finally
                {
                    _failed = true;
                }
            }

            lock (Log)
            {
                Started.Add(shardName);
                Log.Add($"start:{shardName}");
            }

            ShardName.TryParse(shardName, out var parsed);
            addAgent(parsed ?? new ShardName(shardName));
        }

        public Task StopAgentAsync(string shardName, Exception? ex = null)
        {
            lock (Log)
            {
                Stopped.Add(shardName);
                Log.Add($"stop:{shardName}");
            }

            lock (_agents)
            {
                _agents.RemoveAll(x => x.Name.Identity == shardName);
            }

            return Task.CompletedTask;
        }

        public AgentStatus StatusFor(string shardName)
        {
            if (_failed) return StatusAfterFailure;
            return Status;
        }

        public IReadOnlyList<ISubscriptionAgent> CurrentAgents()
        {
            lock (_agents)
            {
                return _agents.ToArray();
            }
        }

        public bool HasAnyPaused() => false;

        public void EjectPausedShard(string shardName) => Ejected.Add(shardName);

        public Task StopAllAsync()
        {
            if (ThrowCancelledOnStopAll)
            {
                throw new OperationCanceledException("agents cancelled while stopping");
            }

            if (ThrowObjectDisposedOnStopAllWhenDisposed && DisposeCount > 0)
            {
                throw new ObjectDisposedException(nameof(CancellationTokenSource));
            }

            StopAllCount++;
            return Task.CompletedTask;
        }

        public void Dispose() => DisposeCount++;

        // ---- Unused by the coordinator loop ----
        public Task PrepareForRebuildsAsync() => throw new NotSupportedException();
        public ShardStateTracker Tracker => throw new NotSupportedException();
        public bool IsRunning => throw new NotSupportedException();
        public Task RebuildProjectionAsync(string projectionName, CancellationToken token) => throw new NotSupportedException();
        public Task RebuildProjectionAsync<TView>(CancellationToken token) => throw new NotSupportedException();
        public Task RebuildProjectionAsync(Type projectionType, CancellationToken token) => throw new NotSupportedException();
        public Task RebuildProjectionAsync(Type projectionType, TimeSpan shardTimeout, CancellationToken token) => throw new NotSupportedException();
        public Task RebuildProjectionAsync(string projectionName, TimeSpan shardTimeout, CancellationToken token) => throw new NotSupportedException();
        public Task RebuildProjectionAsync<TView>(TimeSpan shardTimeout, CancellationToken token) => throw new NotSupportedException();
        public Task<ISubscriptionAgent> StartAgentAsync(ShardName name, CancellationToken token) => throw new NotSupportedException();
        public Task StopAgentAsync(ShardName shardName, Exception? ex = null) => throw new NotSupportedException();
        public Task StartAllAsync() => throw new NotSupportedException();
        public Task CatchUpAsync(CancellationToken cancellation) => throw new NotSupportedException();
        public Task CatchUpAsync(TimeSpan timeout, CancellationToken cancellation) => throw new NotSupportedException();
        public Task WaitForNonStaleData(TimeSpan timeout) => throw new NotSupportedException();
        public long HighWaterMark() => throw new NotSupportedException();
        public DateTimeOffset? HighWaterLastPolledAt => throw new NotSupportedException();
        public bool IsHighWaterStale => throw new NotSupportedException();
        public Task RestartHighWaterAgentAsync(CancellationToken token) => throw new NotSupportedException();
        public Task WaitForShardToBeRunning(string shardName, TimeSpan timeout) => throw new NotSupportedException();
        public Task RewindSubscriptionAsync(string subscriptionName, CancellationToken token, long? sequenceFloor = 0, DateTimeOffset? timestamp = null) => throw new NotSupportedException();
    }
}
