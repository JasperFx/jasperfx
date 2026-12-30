using System.Diagnostics.Metrics;
using EventTests.Projections;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Daemon.HighWater;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using static EventTests.Daemon.CrossProductRebuildCapTests;

namespace EventTests.Daemon;

// marten#6538: a composite at 0 beside events goes through them in a replay, which raises no side effects. One that was
// running before the first event arrived, and paused or stopped before it finished a page, owes them.
public class starting_again_on_the_first_page
{
    private const string Continuous = "continuous";
    private const string Replay = "replay";
    private const string Global = "Composite1:All";
    private const string Tenant = "Composite1:All:t1";

    [Theory]
    [InlineData(Global)]
    [InlineData(Tenant)]
    public async Task a_shard_that_started_before_the_first_event_is_not_replayed(string identity)
    {
        await using var harness = new Harness(identity == Tenant) { Mark = 0 };
        await pauseAsync(await harness.Daemon.StartAgentAsync(name(identity), TestContext.Current.CancellationToken));

        // More than once, as when the reason for the pause is still there
        harness.Mark = 3;
        (await harness.StartAsync(identity)).ShouldBe(Continuous);
        await pauseAsync(harness.Daemon.CurrentAgents().Single());

        harness.Mark = 5;
        (await harness.StartAsync(identity)).ShouldBe(Continuous);
    }

    [Fact]
    public async Task also_when_the_whole_daemon_was_stopped()
    {
        await using var harness = new Harness(false) { Mark = 0 };
        await harness.Daemon.StartAgentAsync(name(Global), TestContext.Current.CancellationToken);
        await harness.Daemon.StopAllAsync();

        harness.Mark = 3;
        (await harness.StartAsync(Global)).ShouldBe(Continuous);
    }

    [Theory]
    [InlineData(Global)]
    [InlineData(Tenant)]
    public async Task a_shard_that_starts_beside_events_is_replayed_every_time(string identity)
    {
        await using var harness = new Harness(identity == Tenant) { Mark = 3 };
        (await harness.StartAsync(identity)).ShouldBe(Replay);
        await pauseAsync(harness.Daemon.CurrentAgents().Single());

        (await harness.StartAsync(identity)).ShouldBe(Replay);
    }

    // At 0 again after it finished a page: somebody rewound it, and its side effects were raised the first time
    [Fact]
    public async Task a_shard_that_finished_a_page_and_was_rewound_is_replayed()
    {
        await using var harness = new Harness(false) { Mark = 0 };
        var agent = await harness.Daemon.StartAgentAsync(name(Global), TestContext.Current.CancellationToken);
        await agent.MarkSuccessAsync(3);
        await pauseAsync(agent);

        harness.Mark = 3;
        (await harness.StartAsync(Global)).ShouldBe(Replay);
    }

    // A tenant's mark can be unknown when its shard starts, and is then taken as 0. That says nothing about its events.
    [Fact]
    public async Task a_tenant_whose_mark_was_unknown_at_the_first_start_is_replayed()
    {
        await using var harness = new Harness(true) { Mark = null };
        await pauseAsync(await harness.Daemon.StartAgentAsync(name(Tenant), TestContext.Current.CancellationToken));

        harness.Mark = 3;
        (await harness.StartAsync(Tenant)).ShouldBe(Replay);
    }

    private static ShardName name(string identity)
    {
        ShardName.TryParse(identity, out var name).ShouldBeTrue();
        return name!;
    }

    private static async Task pauseAsync(ISubscriptionAgent agent)
    {
        await agent.ReportCriticalFailureAsync(new InvalidOperationException("boom"));
        agent.Status.ShouldBe(AgentStatus.Paused);
    }

    private sealed class Harness : IAsyncDisposable, IHighWaterDetector, IEventLoader, IReplayExecutor,
        ISubscriptionFactory<FakeOperations, FakeSession>
    {
        private TaskCompletionSource<string> _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Harness(bool perTenant)
        {
            SupportsTenantPartitioning = perTenant;

            var store = Substitute.For<IEventStore<FakeOperations, FakeSession>>();
            store.Meter.Returns(new Meter("tests"));
            store.TimeProvider.Returns(TimeProvider.System);
            store.AutoCreateSchemaObjects.Returns(AutoCreate.None);
            store.ContinuousErrors.Returns(new ErrorHandlingOptions());
            store.RebuildErrors.Returns(new ErrorHandlingOptions());
            store.BuildEventLoader(Arg.Any<IEventDatabase>(), Arg.Any<ILogger>(), Arg.Any<EventFilterable>(),
                Arg.Any<AsyncOptions>()).Returns(this);
            store.BuildEventLoader(Arg.Any<IEventDatabase>(), Arg.Any<ILogger>(), Arg.Any<EventFilterable>(),
                Arg.Any<AsyncOptions>(), Arg.Any<ShardName>()).Returns(this);
            store.AllShards().Returns([
                new AsyncShard<FakeOperations, FakeSession>(new AsyncOptions(), ShardRole.Projection,
                    new ShardName("Composite1"), this, new EventFilterable())
            ]);

            var database = Substitute.For<IEventDatabase>();
            database.Identifier.Returns("db1");
            database.DatabaseUri.Returns(DatabaseUri);
            database.Tracker.Returns(new ShardStateTracker(new NulloLogger()));

            Daemon = new JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>>(
                store, database, new NulloLogger(), this, new FakeProjectionGraph());
        }

        public JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>> Daemon { get; }

        // The store's, or that of the tenant
        public long? Mark { get; set; }

        // Whether the agent replays the events or loads its next page
        public async Task<string> StartAsync(string identity)
        {
            _next = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!SupportsTenantPartitioning) await Daemon.RestartHighWaterAgentAsync(TestContext.Current.CancellationToken);
            await Daemon.StartAgentAsync(name(identity), TestContext.Current.CancellationToken);
            return await _next.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }

        Task IReplayExecutor.StartAsync(SubscriptionExecutionRequest request, ISubscriptionController controller,
            CancellationToken cancellation)
        {
            _next.TrySetResult(Replay);
            return Task.Delay(Timeout.Infinite, cancellation);
        }

        public async Task<EventPage> LoadAsync(EventRequest request, CancellationToken token)
        {
            _next.TrySetResult(Continuous);
            await Task.Delay(Timeout.Infinite, token);
            return new EventPage(request.Floor);
        }

        public ISubscriptionExecution BuildExecution(IEventStore<FakeOperations, FakeSession> store,
            IEventDatabase database, ILoggerFactory loggerFactory, ShardName shardName) => buildExecution();

        public ISubscriptionExecution BuildExecution(IEventStore<FakeOperations, FakeSession> store,
            IEventDatabase database, ILogger logger, ShardName shardName) => buildExecution();

        private ISubscriptionExecution buildExecution()
        {
            var execution = Substitute.For<ISubscriptionExecution>();
            execution.TryBuildReplayExecutor(out Arg.Any<IReplayExecutor?>()).Returns(call =>
            {
                call[0] = this;
                return true;
            });

            return execution;
        }

        public Uri DatabaseUri { get; } = new("fake://db1");

        public bool SupportsTenantPartitioning { get; }

        public Task<HighWaterStatistics> Detect(CancellationToken token)
            => Task.FromResult(SupportsTenantPartitioning ? new HighWaterStatistics() : statistics(Mark ?? 0));

        public Task<HighWaterStatistics> DetectInSafeZone(CancellationToken token) => Detect(token);

        public Task<HighWaterVector> DetectForTenantsAsync(IReadOnlyCollection<string> tenantIds, CancellationToken token)
            => Task.FromResult(new HighWaterVector(Mark == null
                ? []
                : tenantIds.Select(x =>
                {
                    var reading = statistics(Mark.Value);
                    reading.TenantId = x;
                    return reading;
                }).ToList()));

        public Task<HighWaterVector> DetectInSafeZoneForTenantsAsync(IReadOnlyCollection<string> tenantIds,
            CancellationToken token) => DetectForTenantsAsync(tenantIds, token);

        private static HighWaterStatistics statistics(long mark)
            => new() { CurrentMark = mark, HighestSequence = mark, LastMark = mark, Timestamp = DateTimeOffset.UtcNow };

        public async ValueTask DisposeAsync()
        {
            await Daemon.StopAllAsync();
            Daemon.Dispose();
        }
    }
}
