using System.Net.Sockets;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

// jasperfx#1339: a failure that is the shard's own stop must never read as a transient failure a supervisor restarts,
// and a stop that interrupts the continuous-startup optimized rebuild must not be reported as a failure at all.
public class StoppedShardFailureTests
{
    private static SubscriptionAgent buildAgent(ISubscriptionExecution execution) =>
        new(new ShardName("Composite1"), new AsyncOptions(), TimeProvider.System, Substitute.For<IEventLoader>(),
            execution, new ShardStateTracker(NullLogger.Instance), Substitute.For<ISubscriptionMetrics>(),
            NullLogger.Instance);

    [Fact]
    public async Task a_cancelled_statement_on_a_running_shard_is_a_transient_failure()
    {
        var agent = buildAgent(Substitute.For<ISubscriptionExecution>());

        await agent.ReportCriticalFailureAsync(new FakeDbException("57014"));

        agent.Status.ShouldBe(AgentStatus.Paused);
        agent.Failure.ShouldNotBeNull().IsTransient.ShouldBeTrue();
    }

    [Fact]
    public async Task a_cancelled_statement_after_the_shard_was_stopped_is_not_transient()
    {
        var agent = buildAgent(Substitute.For<ISubscriptionExecution>());

        await agent.StopAndDrainAsync(TestContext.Current.CancellationToken);
        await agent.ReportCriticalFailureAsync(new FakeDbException("57014"));

        agent.Failure.ShouldNotBeNull().IsTransient.ShouldBeFalse();
    }

    [Fact]
    public async Task a_stop_that_interrupts_the_optimized_rebuild_is_not_reported_as_a_failure()
    {
        var replay = new LoadInterruptedByTheStop();
        var execution = Substitute.For<ISubscriptionExecution>();
        execution.TryBuildReplayExecutor(out Arg.Any<IReplayExecutor?>())
            .Returns(call =>
            {
                call[0] = replay;
                return true;
            });

        var agent = buildAgent(execution);

        // Floor 0 and a high water mark: the start runs the optimized rebuild off the command loop
        await agent.StartAsync(new SubscriptionExecutionRequest(0, ShardExecutionMode.Continuous,
            new ErrorHandlingOptions(), new NulloDaemonRuntime()) { StartingHighWater = 100 });

        await replay.Loading.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await agent.StopAndDrainAsync(TestContext.Current.CancellationToken);
        await agent.ReplayTask.ShouldNotBeNull().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        replay.Threw.ShouldBeTrue();
        agent.Failure.ShouldBeNull();
        agent.Status.ShouldBe(AgentStatus.Stopped);

        await agent.DisposeAsync();
    }

    // A page load the stop interrupts, coming back the way ResilientEventLoader wraps it: not a bare
    // OperationCanceledException, but an EventLoaderException around the broken connection
    private sealed class LoadInterruptedByTheStop : IReplayExecutor
    {
        public TaskCompletionSource Loading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Threw { get; private set; }

        public async Task StartAsync(SubscriptionExecutionRequest request, ISubscriptionController controller,
            CancellationToken cancellation)
        {
            Loading.SetResult();

            try
            {
                await Task.Delay(Timeout.Infinite, cancellation);
            }
            catch (OperationCanceledException)
            {
                Threw = true;
                var database = Substitute.For<IEventDatabase>();
                database.Identifier.Returns("tenant1");

                throw new EventLoaderException(new ShardName("Composite1"), database,
                    new ObjectDisposedException(typeof(Socket).FullName));
            }
        }
    }
}
