using System.Collections.Concurrent;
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

    // marten#6551: what a database with event-range marks keeps, shared by the daemons of several processes or nodes
    public sealed class Marks
    {
        private readonly ConcurrentDictionary<string, long> _marks = new();

        public long? this[string key] => _marks.TryGetValue(key, out var mark) ? mark : null;

        public void Bind(IEventDatabase database)
        {
            database.FetchEventRangeMarkAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult(this[keyOf(call.ArgAt<string>(0), call.ArgAt<string?>(1))]));
            database.TrySetEventRangeMarkAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long>(),
                    Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult(
                    _marks.GetOrAdd(keyOf(call.ArgAt<string>(0), call.ArgAt<string?>(1)), call.ArgAt<long>(2))));
            database.SetEventRangeMarkAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(),
                    Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var key = keyOf(call.ArgAt<string>(0), call.ArgAt<string?>(1));
                    if (call.ArgAt<long?>(2) is { } mark) _marks[key] = mark;
                    else _marks.TryRemove(key, out _);
                    return Task.CompletedTask;
                });
        }

        public static string KeyOf(string identity, string? tenantId)
            => keyOf(EventRangeMarks.SilentReplayKey(name(identity)), tenantId);

        private static string keyOf(string key, string? tenantId) => $"{key}|{tenantId}";
    }

    // marten#6551: what the first start stored holds for every later one, in this process or another
    [Theory]
    [InlineData(Global)]
    [InlineData(Tenant)]
    public async Task a_shard_that_started_before_the_first_event_is_not_replayed_in_another_process(string identity)
    {
        var marks = new Marks();
        await using (var first = new Harness(identity == Tenant, marks) { Mark = 0 })
        {
            await pauseAsync(await first.Daemon.StartAgentAsync(name(identity), TestContext.Current.CancellationToken));
        }

        marks[Marks.KeyOf(identity, tenantOf(identity))].ShouldBe(0);

        await using var second = new Harness(identity == Tenant, marks) { Mark = 3 };
        (await second.StartAsync(identity)).ShouldBe(Continuous);
        second.Daemon.CurrentAgents().Single().SideEffectsSuppressed.ShouldBeFalse();
    }

    [Theory]
    [InlineData(Global)]
    [InlineData(Tenant)]
    public async Task a_shard_beside_events_replays_once_and_then_keeps_its_side_effects_off_up_to_the_mark(string identity)
    {
        var marks = new Marks();
        await using (var first = new Harness(identity == Tenant, marks) { Mark = 6 })
        {
            (await first.StartAsync(identity)).ShouldBe(Replay);
            await pauseAsync(first.Daemon.CurrentAgents().Single());
        }

        marks[Marks.KeyOf(identity, tenantOf(identity))].ShouldBe(6);

        // The replay got through its first page of three, and more events came since
        await using var second = new Harness(identity == Tenant, marks) { Mark = 9, Progress = 3 };
        (await second.StartAsync(identity)).ShouldBe(Continuous);
        second.Daemon.CurrentAgents().Single().SideEffectsSuppressed.ShouldBeTrue();
    }

    // Another node that took over before the first replay committed a page
    [Fact]
    public async Task a_shard_that_has_not_committed_a_page_of_its_replay_does_not_replay_again()
    {
        var marks = new Marks();
        await using var first = new Harness(false, marks) { Mark = 6 };
        (await first.StartAsync(Global)).ShouldBe(Replay);

        await using var second = new Harness(false, marks) { Mark = 9 };
        (await second.StartAsync(Global)).ShouldBe(Continuous);
        second.Daemon.CurrentAgents().Single().SideEffectsSuppressed.ShouldBeTrue();
        marks[Marks.KeyOf(Global, null)].ShouldBe(6);
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(6, 6)]
    public async Task the_mark_goes_once_the_shard_committed_past_it(long mark, long ceiling)
    {
        var marks = new Marks();
        await using var harness = new Harness(false, marks) { Mark = mark };

        // With no events there is nothing to load, so the start can't be told apart by what the agent does first
        var agent = mark == 0
            ? await harness.Daemon.StartAgentAsync(name(Global), TestContext.Current.CancellationToken)
            : await harness.StartAsync(Global) == Replay ? harness.Daemon.CurrentAgents().Single() : null!;

        if (mark > 0)
        {
            await agent.MarkSuccessAsync(mark - 1);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            marks[Marks.KeyOf(Global, null)].ShouldBe(mark);
        }

        await agent.MarkSuccessAsync(ceiling);
        await waitUntilAsync(() => marks[Marks.KeyOf(Global, null)] == null);
    }

    // A rewind to 0 later replays silently again, as before
    [Fact]
    public async Task a_shard_past_its_mark_clears_it_when_it_starts_and_replays_after_a_rewind()
    {
        var marks = new Marks();
        await using (var first = new Harness(false, marks) { Mark = 0 })
        {
            await first.Daemon.StartAgentAsync(name(Global), TestContext.Current.CancellationToken);
        }

        await using (var second = new Harness(false, marks) { Mark = 5, Progress = 3 })
        {
            (await second.StartAsync(Global)).ShouldBe(Continuous);
            marks[Marks.KeyOf(Global, null)].ShouldBeNull();
        }

        await using var rewound = new Harness(false, marks) { Mark = 3, Progress = 0 };
        (await rewound.StartAsync(Global)).ShouldBe(Replay);
    }

    [Fact]
    public async Task a_tenant_whose_mark_is_unknown_stores_nothing()
    {
        var marks = new Marks();
        await using var harness = new Harness(true, marks) { Mark = null };
        await harness.Daemon.StartAgentAsync(name(Tenant), TestContext.Current.CancellationToken);

        marks[Marks.KeyOf(Tenant, "t1")].ShouldBeNull();
    }

    private static string? tenantOf(string identity) => identity == Tenant ? "t1" : null;

    private static async Task waitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition() && DateTimeOffset.UtcNow < deadline) await Task.Delay(25, TestContext.Current.CancellationToken);
        condition().ShouldBeTrue();
    }

    private sealed class Harness : IAsyncDisposable, IHighWaterDetector, IEventLoader, IReplayExecutor,
        ISubscriptionFactory<FakeOperations, FakeSession>
    {
        private TaskCompletionSource<string> _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Without marks the database is one of a store without event-range marks (marten#6551)
        public Harness(bool perTenant, Marks? marks = null)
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
            database.ProjectionProgressFor(Arg.Any<ShardName>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(Progress));
            if (marks == null)
            {
                database.FetchEventRangeMarkAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                    .Returns<Task<long?>>(_ => throw new NotSupportedException());
            }
            else
            {
                marks.Bind(database);
            }

            Daemon = new JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>>(
                store, database, new NulloLogger(), this, new FakeProjectionGraph());
        }

        public JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>> Daemon { get; }

        // Where the shard resumes from
        public long Progress { get; set; }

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
