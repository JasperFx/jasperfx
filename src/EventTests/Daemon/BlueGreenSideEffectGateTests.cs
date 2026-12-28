using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Threading.Channels;
using EventTests.Projections;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Daemon.HighWater;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

// jasperfx#480 acceptance, as reshaped by jasperfx#598/#610: the opt-in blue/green side-effect gate.
// When a NEW version of a projection (ShardName.Version > 1) starts continuous execution behind the
// highest PRIOR version's persisted progression mark N, it catches up over [current..N] with side
// effects SUPPRESSED and only emits them past N — so RaiseSideEffects fires only for events the
// previous version never processed.
//
// The #598 change is where that suppression lives. It used to be a bounded replay run to completion
// INSIDE the agent start path, which meant a start that normally costs milliseconds cost tens of
// seconds to minutes and — because a host does not consider an agent assigned until its start returns
// — turned a whole cluster's assignment table into a progress bar for the catch-up. Now the agent
// starts immediately and carries the suppressed catch-up itself as ordinary continuous work.
//
// These tests drive the REAL JasperFxAsyncDaemon (real SubscriptionAgents, substituted store/database)
// with a recording execution: every page the daemon enqueues is captured along with whether the agent
// had side effects suppressed while it ran, so the [0..N] suppressed / (N..HWM] live boundary is
// asserted directly.
public class BlueGreenSideEffectGateTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    private const long HighWater = 1500;

    // Recorded page: was the agent suppressing side effects while this page ran, and what did it span?
    private record Page(bool Suppressed, long Floor, long Ceiling);

    [Fact]
    public async Task a_gated_start_returns_immediately_with_the_agent_running_and_visibly_suppressed()
    {
        // THE issue (#598/#610). The warm-up has not run — the loader is held shut, so not one page has
        // been processed — and the start has nevertheless returned with a Running, registered, assignable
        // agent. Before #598 this call would not have returned until the entire replay to 1,000 finished.
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3),
            options => options.GateSideEffectsBehindPriorVersion = true);
        harness.SetProgress("Trips:V2:All", 1000);
        harness.Loader.HoldPages();

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        harness.Daemon.StatusFor("Trips:V3:All").ShouldBe(AgentStatus.Running);
        harness.Execution.RecordedPages.ShouldBeEmpty();

        // ...and an operator can tell this apart from a shard running normally, which before #598 was
        // impossible without reading pod logs: the shard simply did not exist yet.
        var started = await harness.NextStateAsync("Trips:V3:All", x => x.Action == ShardAction.Started);
        started.SideEffectsSuppressed.ShouldBeTrue();
        started.SideEffectGateMark.ShouldBe(1000);
    }

    [Fact]
    public async Task fresh_deploy_suppresses_side_effects_to_the_prior_version_mark_then_enables_them()
    {
        // V3 is freshly deployed (no progression of its own), V2 left off at 1,000. Everything up to
        // 1,000 runs suppressed; everything past it runs live.
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3),
            options => options.GateSideEffectsBehindPriorVersion = true);
        harness.SetProgress("Trips:V2:All", 1000);

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(true, 0L, 1000L));
        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(false, 1000L, HighWater));

        harness.Daemon.StatusFor("Trips:V3:All").ShouldBe(AgentStatus.Running);
        harness.ProgressFor("Trips:V3:All").ShouldBe(HighWater);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_version_behind_a_kept_prior_version_stays_silent_past_the_mark(bool gated)
    {
        // marten#6420: V2 still runs and performs the side effects, so V3 performs none, and never gets past V2. That
        // holds without the opt-in gate too
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3),
            options => options.GateSideEffectsBehindPriorVersion = gated, behindKeptPriorVersion: true);
        harness.SetProgress("Trips:V2:All", 1000);

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        while (harness.ProgressFor("Trips:V3:All") < 1000)
        {
            (await harness.Execution.NextPageAsync()).Suppressed.ShouldBeTrue();
        }

        // There are more events, and V3 waits until V2 has done them
        await Task.Delay(300, TestContext.Current.CancellationToken);
        harness.ProgressFor("Trips:V3:All").ShouldBe(1000);

        harness.SetProgress("Trips:V2:All", 1500);
        while (harness.ProgressFor("Trips:V3:All") < 1500)
        {
            (await harness.Execution.NextPageAsync()).Suppressed.ShouldBeTrue();
        }

        harness.ProgressFor("Trips:V3:All").ShouldBe(1500);

        var started = await harness.NextStateAsync("Trips:V3:All", x => x.Action == ShardAction.Started);
        started.SideEffectsSuppressed.ShouldBeTrue();
    }

    // marten#6420: a version without the side effects may not get past the one that has them, and readers may be served
    // from it. When the other one runs on another node its progress row is all there is to go by, so looking at it only
    // once in a while makes this version stand still for as long.
    private static readonly TimeSpan OnceInAWhile = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task a_version_that_is_behind_keeps_following_one_on_another_node()
    {
        await using var harness = harnessWhereTheNewVersionHasTheSideEffects();
        harness.SetProgress("Trips:V3:All", 1000);

        // Still busy when the versions are compared
        harness.Loader.HoldPages();
        await harness.Daemon.StartAgentAsync(ShardName.Compose("Trips", version: 2), TestContext.Current.CancellationToken);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        harness.Loader.ReleasePages();
        await harness.WaitForProgressAsync("Trips:V2:All", 1000);

        harness.SetProgress("Trips:V3:All", HighWater);
        await harness.WaitForProgressAsync("Trips:V2:All", HighWater);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_version_keeps_following_one_that_moves_to_another_node(bool afterFailure)
    {
        await using var harness = harnessWhereTheNewVersionHasTheSideEffects();
        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        await harness.WaitForProgressAsync("Trips:V3:All", HighWater);
        await harness.WaitForProgressAsync("Trips:V2:All", HighWater);
        await Task.Delay(500, TestContext.Current.CancellationToken);

        if (afterFailure)
        {
            var agent = harness.Daemon.CurrentAgents().Single(x => x.Name.Version == 3).ShouldBeOfType<SubscriptionAgent>();
            await agent.ReportCriticalFailureAsync(new DivideByZeroException());
            await harness.Daemon.EjectPausedShardAsync("Trips:V3:All");
        }
        else
        {
            await harness.Daemon.StopAgentAsync(ShardName.Compose("Trips", version: 3));
        }

        harness.Daemon.CurrentAgents().Single().Name.Version.ShouldBe(2u);
        await harness.MarkHighWaterAsync(2000);
        harness.SetProgress("Trips:V3:All", 2000);

        await harness.WaitForProgressAsync("Trips:V2:All", 2000);
    }

    private static GateHarness harnessWhereTheNewVersionHasTheSideEffects()
    {
        var harness = new GateHarness(ShardName.Compose("Trips", version: 3), behindKeptPriorVersion: true,
            comparison: OnceInAWhile, runsPriorVersion: true);
        harness.SetProgress("Trips:V2:All", 500, new SideEffectRight(1, null));
        harness.SetProgress("Trips:V3:All", 500, new SideEffectRight(1, 500));

        return harness;
    }

    [Fact]
    public async Task no_page_ever_straddles_the_prior_version_mark()
    {
        // The correctness constraint that makes an in-flight suppression window work at all. With a mark
        // that is NOT on a batch boundary, a page spanning it would force a choice between re-emitting
        // side effects the prior version already emitted and dropping the ones only this version owes.
        // The agent clamps its loading ceiling to the mark instead, so the flip lands exactly on it.
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3),
            options =>
            {
                options.GateSideEffectsBehindPriorVersion = true;
                options.BatchSize = 500;
            });
        harness.SetProgress("Trips:V2:All", 1234);

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(true, 0L, 500L));
        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(true, 500L, 1000L));
        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(true, 1000L, 1234L));
        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(false, 1234L, 1500L));
    }

    [Fact]
    public async Task the_warm_up_never_routes_through_the_optimized_replay_executor()
    {
        // Store-implemented replay executors (Marten/Polecat) replay to their OWN detected high-water,
        // not to a custom ceiling. A freshly deployed gated version starts Continuous at 0, which is
        // exactly the trigger for the optimized-rebuild shortcut — so without a guard the shortcut would
        // run straight past the prior version's mark and hand off with nothing left to suppress. Before
        // jasperfx#598 this could not happen, because the warm-up had already pushed progression to the
        // mark before Continuous ever started; on the new shape it has to be guarded explicitly.
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3),
            options => options.GateSideEffectsBehindPriorVersion = true, withReplayExecutor: true);
        harness.SetProgress("Trips:V2:All", 1000);

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(true, 0L, 1000L));
        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(false, 1000L, HighWater));

        harness.Execution.ReplayExecutorInvocations.ShouldBe(0);
    }

    [Fact]
    public async Task the_gate_applies_when_starting_a_single_agent_by_identity()
    {
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3),
            options => options.GateSideEffectsBehindPriorVersion = true);
        harness.SetProgress("Trips:V2:All", 1000);

        await harness.Daemon.StartAgentAsync("Trips:V3:All", TestContext.Current.CancellationToken)
            .WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(true, 0L, 1000L));
        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(false, 1000L, HighWater));

        harness.Daemon.StatusFor("Trips:V3:All").ShouldBe(AgentStatus.Running);
    }

    [Fact]
    public async Task an_interrupted_warm_up_resumes_the_suppressed_catch_up_from_its_own_progress()
    {
        // A crash mid-warm-up leaves the new version's progression at 400 < N (1,000). The gate triggers
        // on "behind the prior mark", not only on zero progress, so the restart suppresses side effects
        // for the remaining (400..1000] instead of re-emitting them. Crash safety is why the flip keys
        // off COMMITTED progression: it is exactly what this restart re-reads.
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3),
            options => options.GateSideEffectsBehindPriorVersion = true);
        harness.SetProgress("Trips:V2:All", 1000);
        harness.SetProgress("Trips:V3:All", 400);

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(true, 400L, 1000L));
        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(false, 1000L, HighWater));
    }

    [Fact]
    public async Task the_gate_is_on_by_default()
    {
        // jasperfx#1075: the projection says nothing, and still gets the fresh-deploy behavior.
        new AsyncOptions().GateSideEffectsBehindPriorVersion.ShouldBeTrue();

        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3));
        harness.SetProgress("Trips:V2:All", 1000);

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(true, 0L, 1000L));
        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(false, 1000L, HighWater));
    }

    [Fact]
    public async Task no_gate_when_turned_off()
    {
        // Same fresh-deploy state, but the projection turned the gate off: the pre-3.0 behavior, one
        // continuous catch-up over the whole history with side effects firing throughout.
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3),
            options => options.GateSideEffectsBehindPriorVersion = false);
        harness.SetProgress("Trips:V2:All", 1000);

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(false, 0L, HighWater));
    }

    [Fact]
    public async Task no_gate_for_version_1()
    {
        await using var harness = new GateHarness(ShardName.Compose("Trips"),
            options => options.GateSideEffectsBehindPriorVersion = true);

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(false, 0L, HighWater));
    }

    [Fact]
    public async Task no_gate_when_the_new_version_is_already_past_the_prior_mark()
    {
        // Not a fresh deploy — V3 has its own progression ahead of V2's final mark, so this is a plain
        // resume and nothing may be suppressed.
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3),
            options => options.GateSideEffectsBehindPriorVersion = true);
        harness.SetProgress("Trips:V2:All", 1000);
        harness.SetProgress("Trips:V3:All", 1200);

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(false, 1200L, HighWater));
    }

    [Fact]
    public async Task no_gate_when_no_prior_version_progression_exists()
    {
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3),
            options => options.GateSideEffectsBehindPriorVersion = true);

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(false, 0L, HighWater));
    }

    [Fact]
    public async Task the_gate_resolves_the_highest_prior_version_and_ignores_other_shards()
    {
        // V5 must warm up to V4's mark (the highest prior), not V2's — and rows for other tenants or
        // other projections must not leak into the resolution.
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 5),
            options => options.GateSideEffectsBehindPriorVersion = true);
        harness.SetProgress("Trips:V2:All", 800);
        harness.SetProgress("Trips:V4:All", 1200);
        harness.SetProgress("Trips:V4:All:tenant1", 5000);
        harness.SetProgress("Others:V4:All", 999);

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(true, 0L, 1200L));
        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(false, 1200L, HighWater));
    }

    [Fact]
    public async Task the_gate_is_skipped_for_from_present_subscriptions()
    {
        // FromPresent ignores persisted progression entirely and jumps to the live high-water, which is
        // incompatible with suppressing up to a persisted mark — the daemon skips the gate (warning) and
        // the shard starts exactly as it does today.
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3),
            options =>
            {
                options.GateSideEffectsBehindPriorVersion = true;
                options.SubscribeFromPresent();
            });
        harness.SetProgress("Trips:V2:All", 1000);

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        harness.Daemon.StatusFor("Trips:V3:All").ShouldBe(AgentStatus.Running);

        // Give the command loop a beat: a wrongly-triggered gate would surface as a suppressed page.
        await Task.Delay(100, TestContext.Current.CancellationToken);
        harness.Execution.RecordedPages.ShouldNotContain(x => x.Suppressed);
    }

    [Fact]
    public async Task a_failed_gate_resolution_leaves_the_shard_stopped_instead_of_emitting_side_effects()
    {
        // Without the prior version's mark there is no way to tell which events it already covered, and
        // starting continuous execution anyway would fire side effects over all of them — the exact bug
        // the opt-in exists to prevent. Nothing starts; the next start resolves the mark again.
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3),
            options => options.GateSideEffectsBehindPriorVersion = true);
        harness.SetProgress("Trips:V2:All", 1000);
        harness.FailPriorVersionLookup();

        await harness.Daemon.StartAllAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        harness.Daemon.StatusFor("Trips:V3:All").ShouldBe(AgentStatus.Stopped);
        harness.Execution.RecordedPages.ShouldBeEmpty();
        harness.ProgressFor("Trips:V3:All").ShouldBe(0);
    }

    [Fact]
    public async Task a_failed_gate_resolution_surfaces_its_cause_from_the_ShardName_start_overload()
    {
        await using var harness = new GateHarness(ShardName.Compose("Trips", version: 3),
            options => options.GateSideEffectsBehindPriorVersion = true);
        harness.FailPriorVersionLookup();

        var ex = await Should.ThrowAsync<ShardStartException>(() =>
            harness.Daemon.StartAgentAsync(ShardName.Compose("Trips", version: 3),
                TestContext.Current.CancellationToken));

        ex.InnerException.ShouldBeOfType<DivideByZeroException>();

        // jasperfx#912: the same exception now says WHICH of the start-failure cases this is, and this is
        // the one path a real daemon reaches with a recorded cause. Faulted is deliberately not reported
        // as transient -- whether a retry helps is the inner exception's business.
        ex.Reason.ShouldBe(ShardStartFailureReason.Faulted);
        ex.IsTransient.ShouldBeFalse();
    }

    // ---------------------------------------------------------------------------------------------
    // Harness: a REAL JasperFxAsyncDaemon over a substituted store + database with a single registered
    // shard. Progression is a mutable dictionary — the recording execution writes each acknowledged
    // page's ceiling back to it, so a restart reads the mark the suppressed catch-up just persisted,
    // exactly as a real store would behave.
    // ---------------------------------------------------------------------------------------------

    // wolverine#4569: a blue/green warm-up node runs a new projection version in Rebuild mode -- no side effects --
    // that keeps following the store. Every position strategy answers Rebuild with a floor to replay from and a
    // rewind of the progress row to it, so starting such a shard through the ordinary Rebuild path would delete its
    // progress and replay its whole history over the documents it already built on every restart of the node.
    [Fact]
    public async Task a_rebuild_mode_start_resumes_from_the_shards_own_progress_without_rewinding_it()
    {
        await using var harness = new GateHarness(ShardName.Compose("Trips"));
        harness.SetProgress("Trips:All", 1000);

        var agent = await harness.Daemon.StartAgentInRebuildModeAsync(ShardName.Compose("Trips"),
            TestContext.Current.CancellationToken).WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        agent.Mode.ShouldBe(ShardExecutionMode.Rebuild);
        harness.Execution.Mode.ShouldBe(ShardExecutionMode.Rebuild);

        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(false, 1000L, HighWater));

        await harness.Store.DidNotReceiveWithAnyArgs()
            .RewindSubscriptionProgressAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task a_rebuild_mode_start_of_a_shard_that_never_ran_starts_from_the_beginning()
    {
        await using var harness = new GateHarness(ShardName.Compose("Trips"));

        await harness.Daemon.StartAgentInRebuildModeAsync(ShardName.Compose("Trips"),
            TestContext.Current.CancellationToken).WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        (await harness.Execution.NextPageAsync()).ShouldBe(new Page(false, 0L, HighWater));
    }

    [Fact]
    public async Task a_rebuild_mode_shard_keeps_running_at_the_high_water_mark()
    {
        // A bounded rebuild completes and disposes its agent at the high-water mark; this one has to stay up and
        // keep following
        await using var harness = new GateHarness(ShardName.Compose("Trips"));

        await harness.Daemon.StartAgentInRebuildModeAsync(ShardName.Compose("Trips"),
            TestContext.Current.CancellationToken).WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        (await harness.Execution.NextPageAsync()).Ceiling.ShouldBe(HighWater);
        await Task.Delay(250, TestContext.Current.CancellationToken);

        harness.Daemon.StatusFor("Trips:All").ShouldBe(AgentStatus.Running);
    }

    [Fact]
    public async Task starting_the_shard_again_in_continuous_mode_continues_from_the_rebuild_mode_progress()
    {
        // The cut over: the node restarts as a serving node and starts the same shard the ordinary way
        await using var harness = new GateHarness(ShardName.Compose("Trips"));

        var token = TestContext.Current.CancellationToken;
        await harness.Daemon.StartAgentInRebuildModeAsync(ShardName.Compose("Trips"), token).WaitAsync(TestTimeout, token);
        (await harness.Execution.NextPageAsync()).Ceiling.ShouldBe(HighWater);

        await harness.Daemon.StopAgentAsync(ShardName.Compose("Trips"));

        var agent = await harness.Daemon.StartAgentAsync(ShardName.Compose("Trips"), token).WaitAsync(TestTimeout, token);

        agent.Mode.ShouldBe(ShardExecutionMode.Continuous);

        // The agent takes its starting position from a command on its own queue, which can still be
        // pending when StartAgentAsync returns, so wait for it rather than read it straight away
        using (var timeout = new CancellationTokenSource(TestTimeout))
        {
            while (agent.Position != HighWater && !timeout.IsCancellationRequested)
            {
                await Task.Delay(20, CancellationToken.None);
            }
        }

        agent.Position.ShouldBe(HighWater);
        harness.ProgressFor("Trips:All").ShouldBe(HighWater);
    }

    private sealed class GateHarness : IAsyncDisposable
    {
        private readonly ConcurrentDictionary<string, long> _progress = new();
        private readonly ConcurrentDictionary<string, SideEffectRight> _rights = new();
        private readonly StubDetector _detector = new() { Mark = HighWater };
        private readonly ShardStateTracker _tracker = new(new NulloLogger());
        private readonly ConcurrentBag<ShardState> _states = new();
        private volatile bool _failPriorVersionLookup;

        public GateHarness(ShardName shardName, Action<AsyncOptions>? configureOptions = null,
            bool withReplayExecutor = false, bool behindKeptPriorVersion = false, TimeSpan? comparison = null,
            bool runsPriorVersion = false)
        {
            Loader = new StubPageLoader();

            var store = Substitute.For<IEventStore<FakeOperations, FakeSession>>();
            Store = store;
            store.Meter.Returns(new Meter("tests"));
            store.TimeProvider.Returns(TimeProvider.System);
            store.AutoCreateSchemaObjects.Returns(AutoCreate.None);
            store.ContinuousErrors.Returns(new ErrorHandlingOptions());
            store.RebuildErrors.Returns(new ErrorHandlingOptions());
            store.BuildEventLoader(Arg.Any<IEventDatabase>(), Arg.Any<ILogger>(), Arg.Any<EventFilterable>(),
                Arg.Any<AsyncOptions>(), Arg.Any<ShardName>()).Returns(Loader);

            var options = new AsyncOptions { BatchSize = 10_000 };
            configureOptions?.Invoke(options);

            Execution = new RecordingExecution(this, shardName, withReplayExecutor);
            var shard = new AsyncShard<FakeOperations, FakeSession>(options, ShardRole.Projection, shardName,
                new SingleExecutionFactory(Execution), new EventFilterable())
            {
                PriorVersion = behindKeptPriorVersion ? shardName.Version - 1 : null
            };
            var shards = new List<AsyncShard<FakeOperations, FakeSession>> { shard };
            if (runsPriorVersion)
            {
                var prior = ShardName.Compose(shardName.Name, version: shardName.Version - 1);
                shards.Add(new AsyncShard<FakeOperations, FakeSession>(options, ShardRole.Projection, prior,
                    new SingleExecutionFactory(new RecordingExecution(this, prior, false)), new EventFilterable()));
            }

            store.AllShards().Returns(shards);
            store.ProjectionBuildSlots.Returns((IProjectionBuildSlotStorage?)null);

            var database = Substitute.For<IEventDatabase>();
            database.Identifier.Returns("db1");
            database.DatabaseUri.Returns(new Uri("fake://db1"));

            _tracker.Subscribe(new RecordingObserver(_states));
            database.Tracker.Returns(_tracker);

            database.ProjectionProgressFor(Arg.Any<ShardName>(), Arg.Any<CancellationToken>())
                .Returns(info => Task.FromResult(_progress.GetValueOrDefault(info.Arg<ShardName>().Identity)));
            database.AllProjectionProgress(Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    if (_failPriorVersionLookup)
                    {
                        throw new DivideByZeroException("Configured progression lookup failure");
                    }

                    return Task.FromResult<IReadOnlyList<ShardState>>(
                        _progress.Select(pair => new ShardState(pair.Key, pair.Value)).ToList());
                });

            var projections = new FakeProjectionGraph
            {
                MaxConcurrentEventLoadsPerDatabase = 0, VersionComparisonTime = comparison ?? TimeSpan.FromMilliseconds(50)
            };

            if (behindKeptPriorVersion)
            {
                database.FetchProjectionPositionsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(_ => Task.FromResult<IReadOnlyList<ProjectionPosition>>(_progress
                        .Select(x => ShardName.TryParse(x.Key, out var name)
                            ? new ProjectionPosition(name!, x.Value) { SideEffects = _rights.GetValueOrDefault(x.Key) }
                            : null)
                        .OfType<ProjectionPosition>().ToArray()));
                store.AllDatabases().Returns(ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([database]));
                var rollouts = ProjectionRollouts.For(store, new InMemoryProjectionRolloutStorage(), new NulloLogger());
                store.ProjectionRollouts.Returns(rollouts);
            }

            Daemon = new JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>>(
                store, database, new NulloLogger(), _detector, projections);
        }

        public IEventStore<FakeOperations, FakeSession> Store { get; }

        public StubPageLoader Loader { get; }
        public RecordingExecution Execution { get; }
        public JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>> Daemon { get; }

        public void SetProgress(string shardIdentity, long sequence) => _progress[shardIdentity] = sequence;

        public void SetProgress(string shardIdentity, long sequence, SideEffectRight right)
        {
            _rights[shardIdentity] = right;
            SetProgress(shardIdentity, sequence);
        }

        public async Task MarkHighWaterAsync(long sequence)
        {
            _detector.Mark = sequence;
            await _tracker.MarkHighWaterAsync(sequence);
        }

        public async Task WaitForProgressAsync(string shardIdentity, long sequence)
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            while (ProgressFor(shardIdentity) < sequence)
            {
                if (timeout.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"'{shardIdentity}' is at {ProgressFor(shardIdentity)} and should be at {sequence}");
                }

                await Task.Delay(20, CancellationToken.None);
            }
        }

        public long ProgressFor(string shardIdentity) => _progress.GetValueOrDefault(shardIdentity);

        public void FailPriorVersionLookup() => _failPriorVersionLookup = true;

        // jasperfx#609: ShardStateTracker publishes through a Block<ShardState>, so a subscribed observer
        // runs on the block's consumer thread and is NOT guaranteed to have run by the time the start
        // call returns. Reading the collected states straight after the call is a race — one CI run lost
        // it on the retired timeout suite — so wait for the state instead of snapshotting.
        public async Task<ShardState> NextStateAsync(string shardIdentity, Func<ShardState, bool> match)
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            while (true)
            {
                var hit = _states.FirstOrDefault(x => x.ShardName == shardIdentity && match(x));
                if (hit != null) return hit;

                if (timeout.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"Timed out waiting for a matching ShardState for '{shardIdentity}'");
                }

                await Task.Delay(20, CancellationToken.None);
            }
        }

        public async ValueTask DisposeAsync()
        {
            Loader.ReleasePages();
            await Daemon.StopAllAsync();
            Daemon.Dispose();
        }
    }

    private sealed class RecordingObserver : IObserver<ShardState>
    {
        private readonly ConcurrentBag<ShardState> _states;

        public RecordingObserver(ConcurrentBag<ShardState> states) => _states = states;

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(ShardState value) => _states.Add(value);
    }

    private sealed class FakeProjectionGraph :
        ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession>
    {
        public FakeProjectionGraph() : base(Substitute.For<IEventRegistry>(), "tests")
        {
        }

        protected override void onAddProjection(object projection)
        {
            // Nothing
        }
    }

    // Serves densely-numbered pages spanning (request.Floor, request.HighWater] capped at the batch size,
    // so the recorded page boundaries ARE the assertion surface. The events are real (rather than empty
    // pages) so that CalculateCeiling actually honors the batch size — which is what lets a test place the
    // gate mark OFF a batch boundary and prove no page straddles it. HoldPages parks every load so a test
    // can observe the started-but-not-yet-warmed-up state.
    private sealed class StubPageLoader : IEventLoader
    {
        private volatile TaskCompletionSource? _hold;

        public void HoldPages() => _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleasePages() => _hold?.TrySetResult();

        public async Task<EventPage> LoadAsync(EventRequest request, CancellationToken token)
        {
            var hold = _hold;
            if (hold != null)
            {
                await hold.Task.WaitAsync(token);
            }

            var page = new EventPage(request.Floor);
            var target = Math.Min(request.Floor + request.BatchSize, request.HighWater);
            for (var sequence = request.Floor + 1; sequence <= target; sequence++)
            {
                page.Add(new Event<AEvent>(new AEvent()) { Sequence = sequence });
            }

            page.CalculateCeiling(request.BatchSize, request.HighWater);
            return page;
        }
    }

    private sealed class SingleExecutionFactory : ISubscriptionFactory<FakeOperations, FakeSession>
    {
        private readonly RecordingExecution _execution;

        public SingleExecutionFactory(RecordingExecution execution)
        {
            _execution = execution;
        }

        public ISubscriptionExecution BuildExecution(IEventStore<FakeOperations, FakeSession> store,
            IEventDatabase database, ILoggerFactory loggerFactory, ShardName shardName) => _execution;

        public ISubscriptionExecution BuildExecution(IEventStore<FakeOperations, FakeSession> store,
            IEventDatabase database, ILogger logger, ShardName shardName) => _execution;
    }

    // Acknowledges every page immediately (posting RangeCompleted back to the agent), records whether the
    // agent had side effects suppressed while the page ran, and persists the ceiling as the shard's
    // progression — the store-side behavior a restart depends on.
    private sealed class RecordingExecution : ISubscriptionExecution
    {
        private readonly GateHarness _harness;
        private readonly bool _withReplayExecutor;
        private readonly Channel<Page> _pages = Channel.CreateUnbounded<Page>();
        private int _replayExecutorInvocations;

        public RecordingExecution(GateHarness harness, ShardName shardName, bool withReplayExecutor)
        {
            _harness = harness;
            ShardName = shardName;
            _withReplayExecutor = withReplayExecutor;
        }

        public ShardName ShardName { get; }

        public ShardExecutionMode Mode { get; set; } = ShardExecutionMode.Continuous;

        public ConcurrentBag<Page> RecordedPages { get; } = new();

        public int ReplayExecutorInvocations => Volatile.Read(ref _replayExecutorInvocations);

        public async Task<Page> NextPageAsync()
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            return await _pages.Reader.ReadAsync(timeout.Token);
        }

        public ValueTask EnqueueAsync(EventPage page, ISubscriptionAgent subscriptionAgent)
        {
            var entry = new Page(subscriptionAgent.SideEffectsSuppressed, page.Floor, page.Ceiling);
            RecordedPages.Add(entry);

            // Persist the progression before announcing the page, so a test that awaits the page
            // and then asserts on progress can't read the previous value.
            _harness.SetProgress(subscriptionAgent.Name.Identity, page.Ceiling);
            _pages.Writer.TryWrite(entry);
            return subscriptionAgent.MarkSuccessAsync(page.Ceiling);
        }

        public Task StopAndDrainAsync(CancellationToken token) => Task.CompletedTask;

        public Task HardStopAsync() => Task.CompletedTask;

        public bool TryBuildReplayExecutor([NotNullWhen(true)] out IReplayExecutor? executor)
        {
            if (!_withReplayExecutor)
            {
                executor = null;
                return false;
            }

            executor = new CountingReplayExecutor(this);
            return true;
        }

        public Task ProcessImmediatelyAsync(SubscriptionAgent subscriptionAgent, EventPage events,
            CancellationToken cancellation) => Task.CompletedTask;

        public Task ProcessRangeAsync(EventRange range) => Task.CompletedTask;

        public bool TryGetAggregateCache<TId, TDoc>([NotNullWhen(true)] out IAggregateCaching<TId, TDoc>? caching)
        {
            caching = null;
            return false;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class CountingReplayExecutor : IReplayExecutor
        {
            private readonly RecordingExecution _parent;

            public CountingReplayExecutor(RecordingExecution parent)
            {
                _parent = parent;
            }

            public Task StartAsync(SubscriptionExecutionRequest request, ISubscriptionController controller,
                CancellationToken cancellation)
            {
                Interlocked.Increment(ref _parent._replayExecutorInvocations);
                return Task.CompletedTask;
            }
        }
    }

    // A plain, non-partitioned detector pinned at Mark: the initial StartAsync detection publishes it,
    // deterministically seeding Tracker.HighWaterMark before any agent starts.
    private sealed class StubDetector : IHighWaterDetector
    {
        public long Mark { get; set; }

        public Uri DatabaseUri { get; } = new("fake://db1");

        public bool SupportsTenantPartitioning => false;

        public Task<HighWaterStatistics> Detect(CancellationToken token)
            => Task.FromResult(new HighWaterStatistics
            {
                CurrentMark = Mark, LastMark = Mark, HighestSequence = Mark
            });

        public Task<HighWaterStatistics> DetectInSafeZone(CancellationToken token) => Detect(token);

        public Task<HighWaterVector> DetectForTenantsAsync(IReadOnlyCollection<string> tenantIds,
            CancellationToken token) => throw new NotSupportedException();

        public Task<HighWaterVector> DetectInSafeZoneForTenantsAsync(IReadOnlyCollection<string> tenantIds,
            CancellationToken token) => throw new NotSupportedException();
    }
}
