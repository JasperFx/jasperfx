using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

// marten#6270: a continuous shard with no progress over existing events runs the optimized (composite) replay at
// startup in CatchUp mode. CompositeReplayExecutor.StartAsync sets the execution's Mode to CatchUp, which keeps
// RaiseSideEffects quiet during the replay, and nothing put it back afterwards, so side effects stayed off for
// every later event until the shard restarted.
public class SubscriptionAgent_mode_after_startup_replay
{
    [Fact]
    public async Task the_execution_goes_back_to_continuous_when_the_startup_replay_finishes()
    {
        const int ceiling = 5;

        var execution = Substitute.For<ISubscriptionExecution>();
        var replay = new CatchUpReplayExecutor(execution, ceiling);

        execution.TryBuildReplayExecutor(out Arg.Any<IReplayExecutor?>())
            .Returns(call =>
            {
                call[0] = replay;
                return true;
            });

        var agent = new SubscriptionAgent(new ShardName("Composite1"), new AsyncOptions(), TimeProvider.System,
            Substitute.For<IEventLoader>(), execution, new ShardStateTracker(NullLogger.Instance),
            Substitute.For<ISubscriptionMetrics>(), NullLogger.Instance);

        var request = new SubscriptionExecutionRequest(0, ShardExecutionMode.Continuous, new ErrorHandlingOptions(),
            new NulloDaemonRuntime()) { StartingHighWater = ceiling };

        await agent.StartAsync(request);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while ((!replay.Completed || execution.Mode != ShardExecutionMode.Continuous) &&
               DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        replay.Completed.ShouldBeTrue();
        replay.ModeDuringReplay.ShouldBe(ShardExecutionMode.CatchUp);
        agent.LastCommitted.ShouldBe(ceiling);
        execution.Mode.ShouldBe(ShardExecutionMode.Continuous);

        await agent.DisposeAsync();
    }

    private sealed class CatchUpReplayExecutor : IReplayExecutor
    {
        private readonly ISubscriptionExecution _execution;
        private readonly int _ceiling;

        public CatchUpReplayExecutor(ISubscriptionExecution execution, int ceiling)
        {
            _execution = execution;
            _ceiling = ceiling;
        }

        public bool Completed { get; private set; }
        public ShardExecutionMode? ModeDuringReplay { get; private set; }

        public async Task StartAsync(SubscriptionExecutionRequest request, ISubscriptionController controller,
            CancellationToken cancellation)
        {
            // What CompositeReplayExecutor.StartAsync does first
            _execution.Mode = request.Mode;
            ModeDuringReplay = _execution.Mode;

            for (var seq = 1; seq <= _ceiling; seq++)
            {
                await controller.MarkSuccessAsync(seq).ConfigureAwait(false);
            }

            Completed = true;
        }
    }
}
