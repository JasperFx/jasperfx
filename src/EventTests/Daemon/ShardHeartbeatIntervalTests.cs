using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading.Tasks;
using EventTests.Projections;
using JasperFx;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Daemon.HighWater;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

/// <summary>
/// jasperfx#1478: the shard heartbeat used to be a hard-coded ten-second <see cref="System.Threading.Timer" />. It is
/// now <see cref="DaemonSettings.ShardHeartbeatInterval" />, reaches the agent through
/// <see cref="IDaemonRuntime.ShardHeartbeatInterval" />, and runs on the agent's <see cref="TimeProvider" />, which is
/// what lets these tests advance a fake clock past a beat instead of waiting for one.
/// </summary>
public class ShardHeartbeatIntervalTests : IAsyncDisposable
{
    private readonly FakeTimeProvider theTime = new();
    private readonly ShardStateTracker theTracker = new(NullLogger.Instance);
    private readonly BeatRecorder theBeats = new();
    private readonly List<SubscriptionAgent> theAgents = [];

    public ShardHeartbeatIntervalTests()
    {
        theTracker.Subscribe(theBeats);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var agent in theAgents) await agent.DisposeAsync();
        theTracker.As<IDisposable>().Dispose();
    }

    private async Task<SubscriptionAgent> startedAgent(IDaemonRuntime runtime)
    {
        var agent = new SubscriptionAgent(new ShardName("Trips"), new AsyncOptions(), theTime,
            Substitute.For<IEventLoader>(), Substitute.For<ISubscriptionExecution>(), theTracker,
            Substitute.For<ISubscriptionMetrics>(), NullLogger.Instance);
        theAgents.Add(agent);

        await agent.StartAsync(new SubscriptionExecutionRequest(0, ShardExecutionMode.Continuous,
            new ErrorHandlingOptions(), runtime));

        return agent;
    }

    private async Task<int> beatsAfterAdvancing(TimeSpan by)
    {
        theTime.Advance(by);

        // The tracker hands states to observers on its own block, so give the beat a moment to land
        for (var i = 0; i < 50; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        return theBeats.Count;
    }

    [Fact]
    public void the_default_is_ten_seconds()
    {
        new DaemonSettings().ShardHeartbeatInterval.ShouldBe(TimeSpan.FromSeconds(10));
        DaemonSettings.DefaultShardHeartbeatInterval.ShouldBe(TimeSpan.FromSeconds(10));

        new NulloDaemonRuntime().As<IDaemonRuntime>().ShardHeartbeatInterval.ShouldBe(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void a_short_interval_is_accepted()
    {
        var settings = new DaemonSettings { ShardHeartbeatInterval = TimeSpan.FromMilliseconds(500) };
        settings.ShardHeartbeatInterval.ShouldBe(TimeSpan.FromMilliseconds(500));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void zero_and_negative_intervals_are_refused(int milliseconds)
    {
        var settings = new DaemonSettings();

        Should.Throw<ArgumentOutOfRangeException>(() =>
            settings.ShardHeartbeatInterval = TimeSpan.FromMilliseconds(milliseconds));

        settings.ShardHeartbeatInterval.ShouldBe(DaemonSettings.DefaultShardHeartbeatInterval);
    }

    [Fact]
    public void the_live_window_stays_at_least_three_beats_above_the_longest_interval()
    {
        DaemonSettings.MaximumShardHeartbeatInterval.ShouldBe(TimeSpan.FromSeconds(10));
        (IdentityRebuildGuard.DefaultLiveWindow.Ticks / DaemonSettings.MaximumShardHeartbeatInterval.Ticks)
            .ShouldBeGreaterThanOrEqualTo(3);

        var settings = new DaemonSettings { ShardHeartbeatInterval = DaemonSettings.MaximumShardHeartbeatInterval };
        settings.ShardHeartbeatInterval.ShouldBe(TimeSpan.FromSeconds(10));

        // Any longer and a running shard could go a whole live window without a beat and look stopped
        Should.Throw<ArgumentOutOfRangeException>(() =>
            settings.ShardHeartbeatInterval = DaemonSettings.MaximumShardHeartbeatInterval + TimeSpan.FromTicks(1));
    }

    [Fact]
    public async Task the_agent_beats_at_the_runtimes_interval()
    {
        var runtime = Substitute.For<IDaemonRuntime>();
        runtime.ShardHeartbeatInterval.Returns(TimeSpan.FromSeconds(2));

        var agent = await startedAgent(runtime);
        agent.HeartbeatInterval.ShouldBe(TimeSpan.FromSeconds(2));

        (await beatsAfterAdvancing(TimeSpan.FromSeconds(1))).ShouldBe(0);
        (await beatsAfterAdvancing(TimeSpan.FromSeconds(1))).ShouldBe(1);
        (await beatsAfterAdvancing(TimeSpan.FromSeconds(2))).ShouldBe(2);
    }

    [Fact]
    public async Task the_agent_beats_every_ten_seconds_by_default()
    {
        var agent = await startedAgent(new NulloDaemonRuntime());
        agent.HeartbeatInterval.ShouldBe(TimeSpan.FromSeconds(10));

        (await beatsAfterAdvancing(TimeSpan.FromSeconds(9))).ShouldBe(0);
        (await beatsAfterAdvancing(TimeSpan.FromSeconds(1))).ShouldBe(1);
    }

    [Fact]
    public async Task a_runtime_answering_a_non_positive_interval_gets_the_default()
    {
        // A substitute's default interface member answers zero, and a zero period would beat once and never again
        var agent = await startedAgent(Substitute.For<IDaemonRuntime>());
        agent.HeartbeatInterval.ShouldBe(DaemonSettings.DefaultShardHeartbeatInterval);

        (await beatsAfterAdvancing(TimeSpan.FromSeconds(10))).ShouldBe(1);
        (await beatsAfterAdvancing(TimeSpan.FromSeconds(10))).ShouldBe(2);
    }

    [Fact]
    public async Task a_stopped_agent_stops_beating()
    {
        var runtime = Substitute.For<IDaemonRuntime>();
        runtime.ShardHeartbeatInterval.Returns(TimeSpan.FromSeconds(1));

        var agent = await startedAgent(runtime);
        (await beatsAfterAdvancing(TimeSpan.FromSeconds(1))).ShouldBe(1);

        await agent.StopAndDrainAsync(TestContext.Current.CancellationToken);

        (await beatsAfterAdvancing(TimeSpan.FromSeconds(5))).ShouldBe(1);
    }

    [Fact]
    public void the_daemon_hands_its_settings_interval_to_its_agents()
    {
        var store = Substitute.For<IEventStore<FakeOperations, FakeSession>>();
        store.Meter.Returns(new Meter("tests"));
        store.TimeProvider.Returns(TimeProvider.System);
        store.AutoCreateSchemaObjects.Returns(AutoCreate.None);

        var database = Substitute.For<IEventDatabase>();
        database.Tracker.Returns(new ShardStateTracker(NullLogger.Instance));

        var graph = new FakeGraph { ShardHeartbeatInterval = TimeSpan.FromMilliseconds(500) };

        var daemon = new JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>>(
            store, database, NullLogger.Instance, Substitute.For<IHighWaterDetector>(), graph);

        try
        {
            daemon.As<IDaemonRuntime>().ShardHeartbeatInterval.ShouldBe(TimeSpan.FromMilliseconds(500));
        }
        finally
        {
            daemon.Dispose();
        }
    }

    private sealed class BeatRecorder : IObserver<ShardState>
    {
        private readonly List<ShardState> _beats = [];

        public int Count
        {
            get
            {
                lock (_beats) return _beats.Count;
            }
        }

        public void OnNext(ShardState value)
        {
            // The start publishes Started; only the beat publishes Updated with a heartbeat and nothing loaded
            if (value.Action != ShardAction.Updated || value.LastHeartbeat == null) return;
            lock (_beats) _beats.Add(value);
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }

    private sealed class FakeGraph : ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession>
    {
        public FakeGraph() : base(Substitute.For<IEventRegistry>(), "tests")
        {
        }

        protected override void onAddProjection(object projection)
        {
            // Nothing
        }
    }
}
