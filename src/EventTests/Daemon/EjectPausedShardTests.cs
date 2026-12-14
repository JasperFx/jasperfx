using System.Diagnostics.Metrics;
using EventTests.Projections;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Daemon.HighWater;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using static EventTests.Daemon.CrossProductRebuildCapTests;

namespace EventTests.Daemon;

// jasperfx#1414: EjectPausedShard wrote the daemon's agent registry outside the registry lock, and its caller checked
// the shard's status before the call. When a restart had replaced the paused agent with a running one in between, the
// eject dropped the running agent from the registry while it kept running: an orphan nothing could stop.
public class EjectPausedShardTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);
    private const string Identity = "ProjA:All";

    [Fact]
    public async Task a_paused_agent_is_ejected()
    {
        await using var harness = new Harness();
        var paused = await harness.StartPausedAgentAsync();

        await harness.Daemon.EjectPausedShardAsync(Identity);

        harness.Daemon.CurrentAgents().ShouldBeEmpty();
        paused.Status.ShouldBe(AgentStatus.Paused);
    }

    [Fact]
    public async Task an_eject_decided_before_a_restart_leaves_the_restarted_agent_registered()
    {
        await using var harness = new Harness();
        await harness.StartPausedAgentAsync();

        // The coordinator saw the shard paused, and a restart then replaced the paused agent with a running one
        harness.Daemon.StatusFor(Identity).ShouldBe(AgentStatus.Paused);
        var restarted = await harness.Daemon.StartAgentAsync(new ShardName("ProjA"), TestContext.Current.CancellationToken);
        restarted.Status.ShouldBe(AgentStatus.Running);

        // ...and only now gets to the eject it decided on
#pragma warning disable CS0618
        harness.Daemon.EjectPausedShard(Identity);
#pragma warning restore CS0618

        harness.Daemon.CurrentAgents().ShouldHaveSingleItem().ShouldBeSameAs(restarted);
    }

    [Fact]
    public async Task an_eject_while_a_restart_holds_the_registry_waits_for_it_and_leaves_the_restarted_agent()
    {
        await using var harness = new Harness();
        await harness.StartPausedAgentAsync();
        var start = new HeldStart(harness.Database);

        // The restart holds the registry lock, between its checks and registering its agent
        var restarting = harness.Daemon.StartAgentAsync(new ShardName("ProjA"), TestContext.Current.CancellationToken);
        await start.HeldAsync();

        Task eject;
        try
        {
            eject = harness.Daemon.EjectPausedShardAsync(Identity);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            eject.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            // Never left held, or the harness's StopAllAsync waits on the registry lock forever
            start.Release();
        }

        var restarted = await restarting.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        await eject.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        restarted.Status.ShouldBe(AgentStatus.Running);
        harness.Daemon.CurrentAgents().ShouldHaveSingleItem().ShouldBeSameAs(restarted);
    }

    [Fact]
    public async Task an_eject_racing_a_stop_leaves_nothing_behind()
    {
        await using var harness = new Harness();
        await harness.StartPausedAgentAsync();

        await Task.WhenAll(harness.Daemon.EjectPausedShardAsync(Identity), harness.Daemon.StopAgentAsync(Identity))
            .WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        harness.Daemon.CurrentAgents().ShouldBeEmpty();
    }

    // The continuous start reads the shard's progression to find where it resumes, while it holds the registry lock.
    // The first read after Arm is held until the test lets it go.
    private sealed class HeldStart
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public HeldStart(IEventDatabase database)
        {
            database.ProjectionProgressFor(Arg.Any<ShardName>(), Arg.Any<CancellationToken>())
                .Returns(_ => readAsync());
        }

        private async Task<long> readAsync()
        {
            if (Interlocked.Increment(ref _reads) > 1) return 0;

            _held.TrySetResult();
            await _release.Task;
            return 0;
        }

        public Task HeldAsync() => _held.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        public void Release() => _release.TrySetResult();
    }

    private sealed class Harness : IAsyncDisposable
    {
        public Harness()
        {
            Store = Substitute.For<IEventStore<FakeOperations, FakeSession>>();
            Store.Meter.Returns(new Meter("tests"));
            Store.TimeProvider.Returns(TimeProvider.System);
            Store.AutoCreateSchemaObjects.Returns(AutoCreate.None);
            Store.ContinuousErrors.Returns(new ErrorHandlingOptions());
            Store.RebuildErrors.Returns(new ErrorHandlingOptions());

            var loader = new GatedInstrumentedLoader(gated: false);
            Store.BuildEventLoader(Arg.Any<IEventDatabase>(), Arg.Any<ILogger>(), Arg.Any<EventFilterable>(),
                Arg.Any<AsyncOptions>()).Returns(loader);
            Store.BuildEventLoader(Arg.Any<IEventDatabase>(), Arg.Any<ILogger>(), Arg.Any<EventFilterable>(),
                Arg.Any<AsyncOptions>(), Arg.Any<ShardName>()).Returns(loader);

            Database = Substitute.For<IEventDatabase>();
            Database.Identifier.Returns("db1");
            Database.DatabaseUri.Returns(new Uri("fake://db1"));
            Database.Tracker.Returns(new ShardStateTracker(new NulloLogger()));

            var projections = new FakeProjectionGraph { MaxConcurrentEventLoadsPerDatabase = 0 };

            var shard = new AsyncShard<FakeOperations, FakeSession>(new AsyncOptions(), ShardRole.Projection,
                new ShardName("ProjA"), new CompletingSubscriptionFactory(), new EventFilterable());
            Store.AllShards().Returns([shard]);

            var source = Substitute.For<IProjectionSource<FakeOperations, FakeSession>>();
            source.Name.Returns("ProjA");
            source.Shards().Returns([shard]);
            projections.All.Add(source);

            Daemon = new JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>>(
                Store, Database, new NulloLogger(), new Detector(), projections);
        }

        public IEventStore<FakeOperations, FakeSession> Store { get; }
        public IEventDatabase Database { get; }
        public JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>> Daemon { get; }

        // A running agent that then pauses on a critical failure, the way a shard pauses on an apply error
        public async Task<ISubscriptionAgent> StartPausedAgentAsync()
        {
            var agent = await Daemon.StartAgentAsync(new ShardName("ProjA"), TestContext.Current.CancellationToken);
            await agent.ReportCriticalFailureAsync(new InvalidOperationException("boom"));

            agent.Status.ShouldBe(AgentStatus.Paused);
            Daemon.CurrentAgents().ShouldHaveSingleItem().ShouldBeSameAs(agent);

            return agent;
        }

        public async ValueTask DisposeAsync()
        {
            await Daemon.StopAllAsync();
            Daemon.Dispose();
        }
    }

    private sealed class Detector : IHighWaterDetector
    {
        public Uri DatabaseUri { get; } = new("fake://db1");
        public bool SupportsTenantPartitioning => false;

        public Task<HighWaterStatistics> Detect(CancellationToken token)
            => Task.FromResult(new HighWaterStatistics { CurrentMark = 10, HighestSequence = 10, LastMark = 0 });

        public Task<HighWaterStatistics> DetectInSafeZone(CancellationToken token) => Detect(token);

        public Task<HighWaterVector> DetectForTenantsAsync(IReadOnlyCollection<string> tenantIds,
            CancellationToken token) => throw new NotSupportedException();

        public Task<HighWaterVector> DetectInSafeZoneForTenantsAsync(IReadOnlyCollection<string> tenantIds,
            CancellationToken token) => throw new NotSupportedException();
    }
}
