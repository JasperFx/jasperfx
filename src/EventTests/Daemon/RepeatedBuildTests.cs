using System.Data.Common;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

// Where failing events are skipped, a page in which several documents failed at once, none of them on an event, is built
// again. Up to 2.102.0 that went on until it worked or the shard was stopped.
public class RepeatedBuildTests
{
    private sealed class PermanentDbException() : DbException("column \"missing\" does not exist")
    {
        public override bool IsTransient => false;
    }

    private readonly IGroupedProjectionRunner theRunner = Substitute.For<IGroupedProjectionRunner>();
    private readonly ISubscriptionAgent theAgent = Substitute.For<ISubscriptionAgent>();
    private readonly IEventSlicer theSlicer = Substitute.For<IEventSlicer>();
    private readonly EventRange theRange;
    private int _builds;

    public RepeatedBuildTests()
    {
        theAgent.Metrics.Returns(Substitute.For<ISubscriptionMetrics>());
        theSlicer.SliceAsync(Arg.Any<EventRange>()).Returns(_ => new ValueTask<IReadOnlyList<object>>([]));
        theRunner.Slicer.Returns(theSlicer);
        theRunner.SliceBehavior.Returns(SliceBehavior.Preprocess);
        theRunner.ErrorHandlingOptions(Arg.Any<ShardExecutionMode>())
            .Returns(new ErrorHandlingOptions { SkipApplyErrors = true });

        theRange = new EventRange(ShardName.Compose("probe"), 0, 2, theAgent)
        {
            Events = [anEvent(1), anEvent(2)]
        };
    }

    private static IEvent anEvent(long sequence)
        => new Event<AEvent>(new AEvent()) { Id = Guid.NewGuid(), Sequence = sequence, StreamId = Guid.NewGuid() };

    private static AggregateException several(params Exception[] failures) => new(failures);
    private static AggregateException transient() => several(new TimeoutException(), new TimeoutException());

    private GroupedProjectionExecution failing(int times, Func<Exception> failure)
    {
        theRunner.BuildBatchAsync(Arg.Any<EventRange>(), Arg.Any<ShardExecutionMode>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++_builds <= times
                ? Task.FromException<IProjectionBatch>(failure())
                : Task.FromResult(Substitute.For<IProjectionBatch>()));

        return new GroupedProjectionExecution(theRange.ShardName, theRunner, NullLogger.Instance);
    }

    [Fact]
    public async Task builds_again_from_fresh_slices_until_it_works()
    {
        await using var execution = failing(2, transient);
        await execution.ProcessRangeAsync(theRange);

        _builds.ShouldBe(3);
        await theSlicer.Received(3).SliceAsync(theRange);
        await theAgent.Received(1).MarkSuccessAsync(2);
        await theAgent.DidNotReceive().ReportCriticalFailureAsync(Arg.Any<Exception>());
        theAgent.DidNotReceive().MarkSkipped(Arg.Any<long>());
    }

    [Fact]
    public async Task a_failure_that_stays_ends_in_a_paused_shard()
    {
        await using var execution = failing(int.MaxValue, transient);
        await execution.ProcessRangeAsync(theRange);

        _builds.ShouldBe(1 + RepeatedBuild.Limit);
        await theAgent.Received(1).ReportCriticalFailureAsync(Arg.Is<Exception>(x => x is AggregateException));
        await theAgent.DidNotReceive().MarkSuccessAsync(Arg.Any<long>());
        await theAgent.DidNotReceive().RecordDeadLetterEventAsync(Arg.Any<DeadLetterEvent>());
    }

    [Fact]
    public async Task a_permanent_database_error_pauses_at_once()
    {
        await using var execution = failing(int.MaxValue, () => several(new TimeoutException(), new PermanentDbException()));
        await execution.ProcessRangeAsync(theRange);

        _builds.ShouldBe(1);
        await theAgent.Received(1).ReportCriticalFailureAsync(Arg.Any<Exception>());
    }

    [Fact]
    public async Task an_event_at_fault_is_skipped_once_and_does_not_use_up_the_limit()
    {
        var poisoned = theRange.Events[0];
        await using var execution = failing(1 + RepeatedBuild.Limit, () => _builds == 1
            ? several(new ApplyEventException(poisoned, new InvalidOperationException()), new TimeoutException())
            : transient());
        await execution.ProcessRangeAsync(theRange);

        _builds.ShouldBe(2 + RepeatedBuild.Limit);
        theAgent.Received(1).MarkSkipped(1);
        await theAgent.Received(1).RecordDeadLetterEventAsync(Arg.Is<DeadLetterEvent>(x => x.EventSequence == 1));
        await theAgent.Received(1).MarkSuccessAsync(2);
    }

    [Fact]
    public async Task stopping_the_shard_ends_it()
    {
        GroupedProjectionExecution execution = null!;
        execution = failing(int.MaxValue, () =>
        {
            execution.HardStopAsync().GetAwaiter().GetResult();
            return transient();
        });
        await execution.ProcessRangeAsync(theRange);

        _builds.ShouldBe(1);
        await theAgent.DidNotReceive().ReportCriticalFailureAsync(Arg.Any<Exception>());
        await execution.DisposeAsync();
    }
}
