using EventTests.Projections;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

/// <summary>
///     marten#6420: a node that is replaced while it builds a new version has to let go of the version that is served at
///     once. Shards stop one after the other, so a build that first finishes its page keeps all the others waiting.
/// </summary>
public class StoppingABuildTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly Member _first = new("First");
    private readonly Member _second = new("Second");
    private readonly RecordingLogger _logger = new();
    private readonly IProjectionBatch<FakeOperations, FakeSession> _batch =
        Substitute.For<IProjectionBatch<FakeOperations, FakeSession>>();

    // A composite of two stages, where the first one works on its page until the test says so
    private BuildingBesideThePriorVersionTests.Harness composite(uint heldVersion) => new("A")
    {
        Executions = name =>
        {
            var store = Substitute.For<IEventStore<FakeOperations, FakeSession>>();
            store.ErrorHandlingOptions(Arg.Any<ShardExecutionMode>()).Returns(new ErrorHandlingOptions());
            store.StartProjectionBatchAsync(Arg.Any<EventRange>(), Arg.Any<IEventDatabase>(), Arg.Any<ShardExecutionMode>(),
                Arg.Any<AsyncOptions>(), Arg.Any<CancellationToken>()).Returns(_batch);

            ExecutionStage[] stages = name.Version == heldVersion
                ? [new ExecutionStage([_first]), new ExecutionStage([_second])]
                : [];
            return new CompositeExecution<FakeOperations, FakeSession>(name, new AsyncOptions(), store,
                Substitute.For<IEventDatabase>(), Substitute.For<IJasperFxProjection<FakeOperations>>(), _logger, stages,
                replayEligible: false);
        }
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_build_drops_the_page_it_is_working_on(bool everything)
    {
        await using var harness = composite(heldVersion: 2);
        harness.ReleaseAllPages();
        await harness.StartAsync();
        await started();

        // Nobody ever finishes this page, and the daemon would wait five seconds for it
        var stop = everything ? harness.Daemon.StopAllAsync() : harness.Daemon.StopAgentAsync("A:V2:All");
        await stop.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        // The first stage gave up without a word, so nothing may go on as if it had done its work
        _second.Started.IsCompleted.ShouldBeFalse();
        await _batch.DidNotReceive().ExecuteAsync(Arg.Any<CancellationToken>());
        _logger.Errors.ShouldBeEmpty();
    }

    [Fact]
    public async Task what_is_served_finishes_its_page()
    {
        await using var harness = composite(heldVersion: 1);
        await harness.StartAsync();
        harness.Database.HighWater(BuildingBesideThePriorVersionTests.Harness.HighWater + 10);
        await started();

        var stop = harness.Daemon.StopAgentAsync("A:All");
        await Task.Delay(250, TestContext.Current.CancellationToken);
        stop.IsCompleted.ShouldBeFalse();

        _first.Finish();
        await stop.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await _batch.Received(1).ExecuteAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_page_that_is_dropped_is_not_an_error(bool aggregation)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // As a query of a page does: the stop of the shard ends it
        async Task<IProjectionBatch> work(CancellationToken token)
        {
            started.TrySetResult();
            await Task.Delay(Timeout, token);
            return _batch;
        }

        await using var execution = aggregation ? (ISubscriptionExecution)aggregating(work) : applying(work);
        var page = execution.ProcessRangeAsync(new EventRange(Substitute.For<ISubscriptionAgent>(), 0, 10)
        {
            Events = [new Event<string>("one") { TenantId = "t1" }]
        });

        await started.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await execution.HardStopAsync();
        await page.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        _logger.Errors.ShouldBeEmpty();
    }

    private GroupedProjectionExecution aggregating(Func<CancellationToken, Task<IProjectionBatch>> work)
    {
        var runner = Substitute.For<IGroupedProjectionRunner>();
        runner.SliceBehavior.Returns(SliceBehavior.None);
        runner.ErrorHandlingOptions(Arg.Any<ShardExecutionMode>()).Returns(new ErrorHandlingOptions());
        runner.BuildBatchAsync(Arg.Any<EventRange>(), Arg.Any<ShardExecutionMode>(), Arg.Any<CancellationToken>())
            .Returns(call => work(call.Arg<CancellationToken>()));

        return new GroupedProjectionExecution(new ShardName("A"), runner, _logger);
    }

    private ProjectionExecution<FakeOperations, FakeSession> applying(Func<CancellationToken, Task<IProjectionBatch>> work)
    {
        var store = Substitute.For<IEventStore<FakeOperations, FakeSession>>();
        store.ErrorHandlingOptions(Arg.Any<ShardExecutionMode>()).Returns(new ErrorHandlingOptions());
        store.StartProjectionBatchAsync(Arg.Any<EventRange>(), Arg.Any<IEventDatabase>(), Arg.Any<ShardExecutionMode>(),
            Arg.Any<AsyncOptions>(), Arg.Any<CancellationToken>()).Returns(_batch);
        var projection = Substitute.For<IJasperFxProjection<FakeOperations>>();
        projection.ApplyAsync(Arg.Any<FakeOperations>(), Arg.Any<IReadOnlyList<IEvent>>(), Arg.Any<CancellationToken>())
            .Returns(call => work(call.Arg<CancellationToken>()));

        return new ProjectionExecution<FakeOperations, FakeSession>(new ShardName("A"), new AsyncOptions(), store,
            Substitute.For<IEventDatabase>(), projection, _logger);
    }

    private async Task started()
    {
        await Task.WhenAny(_first.Started, Task.Delay(Timeout, TestContext.Current.CancellationToken));
        _first.Started.IsCompleted.ShouldBeTrue(string.Join('\n', _logger.Errors));
    }

    // Like the member of a real composite: a hard stop ends its page, and it doesn't throw for that
    private sealed class Member(string name) : ISubscriptionExecution
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;
        public void Finish() => _finished.TrySetResult();

        public ShardName ShardName { get; } = new(name);
        public ShardExecutionMode Mode { get; set; }

        public Task ProcessRangeAsync(EventRange range)
        {
            _started.TrySetResult();
            return name == "First" ? _finished.Task : Task.CompletedTask;
        }

        public Task HardStopAsync()
        {
            _finished.TrySetResult();
            return Task.CompletedTask;
        }

        public ValueTask EnqueueAsync(EventPage page, ISubscriptionAgent agent) => ValueTask.CompletedTask;
        public Task StopAndDrainAsync(CancellationToken token) => Task.CompletedTask;
        public Task CompactCachesAsync() => Task.CompletedTask;

        public Task ProcessImmediatelyAsync(SubscriptionAgent agent, EventPage events, CancellationToken cancellation) =>
            Task.CompletedTask;

        public bool TryBuildReplayExecutor([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IReplayExecutor? executor)
        {
            executor = null;
            return false;
        }

        public bool TryGetAggregateCache<TId, TDoc>(
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out JasperFx.Events.Aggregation.IAggregateCaching<TId, TDoc>? caching)
        {
            caching = null;
            return false;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<string> _errors = [];

        public string[] Errors
        {
            get { lock (_errors) return _errors.ToArray(); }
        }

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (level < LogLevel.Error) return;
            lock (_errors) _errors.Add($"{formatter(state, exception)} {exception}");
        }

        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }
}
