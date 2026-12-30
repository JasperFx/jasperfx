using EventTests.Daemon.Parking;
using EventTests.Projections;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;

namespace EventTests.Daemon;

/// <summary>
/// jasperfx#1571: a multi-stream projection that never asked for a slice index runs on every event store, whatever that
/// store can do.
/// </summary>
public class AggregationRunnerWithoutSliceIndexTests
{
    private readonly IEventStore<FakeOperations, FakeSession> theStore =
        Substitute.For<IEventStore<FakeOperations, FakeSession>>();

    private readonly IEventDatabase theDatabase = Substitute.For<IEventDatabase>();
    private readonly ShardName theShard = new("TaggedOrders");

    private async Task runAsync(ShardExecutionMode mode = ShardExecutionMode.Continuous)
    {
        var batch = Substitute.For<IProjectionBatch<FakeOperations, FakeSession>>();
        batch.SessionForTenant(Arg.Any<string>()).Returns(new FakeOperations());
        theStore
            .StartProjectionBatchAsync(Arg.Any<EventRange>(), Arg.Any<IEventDatabase>(), Arg.Any<ShardExecutionMode>(),
                Arg.Any<AsyncOptions>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IProjectionBatch<FakeOperations, FakeSession>>(batch));

        var slicer = Substitute.For<IEventSlicer>();
        slicer.SliceAsync(Arg.Any<EventRange>()).Returns(new ValueTask<IReadOnlyList<object>>(Array.Empty<object>()));

        var runner = new AggregationRunner<OrderSummary, Guid, FakeOperations, FakeSession>(theStore, theDatabase,
            new TaggedOrders(), SliceBehavior.JustInTime, slicer, NullLogger.Instance);

        var agent = Substitute.For<ISubscriptionAgent>();
        agent.Name.Returns(theShard);
        agent.Metrics.Returns(Substitute.For<ISubscriptionMetrics>());
        await runner.BuildBatchAsync(new EventRange(agent, 0, 100) { BatchBehavior = BatchBehavior.Individual }, mode,
            CancellationToken.None);
    }

    private void theMarkIs(long? mark)
    {
        theStore.SupportsIdentityEventSource(IdentityEventSource.SliceIndex).Returns(true);
        theDatabase.FetchEventRangeMarkAsync(SliceIndexMarks.KeyFor(theShard), Arg.Any<string?>(),
            Arg.Any<CancellationToken>()).Returns(Task.FromResult(mark));
    }

    [Fact]
    public async Task a_store_without_a_slice_index_is_asked_for_nothing()
    {
        await runAsync();

        await theDatabase.DidNotReceiveWithAnyArgs().FetchEventRangeMarkAsync(default!, default);
        await theDatabase.DidNotReceiveWithAnyArgs().SetEventRangeMarkAsync(default!, default, default);
    }

    [Fact]
    public async Task a_store_without_event_range_marks_runs_it_all_the_same()
    {
        theStore.SupportsIdentityEventSource(IdentityEventSource.SliceIndex).Returns(true);
        theDatabase.FetchEventRangeMarkAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new NotSupportedException("no marks here"));

        await Should.NotThrowAsync(() => runAsync());

        // A rebuild asks the same
        await Should.NotThrowAsync(() =>
            SliceIndexMarks.InterruptAsync(theDatabase, theShard, CancellationToken.None));

        await theDatabase.DidNotReceiveWithAnyArgs().SetEventRangeMarkAsync(default!, default, default);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(SliceIndexMarks.Interrupted)]
    public async Task nothing_is_written_when_it_has_no_index_to_interrupt(long? mark)
    {
        theMarkIs(mark);

        await runAsync();

        await theDatabase.DidNotReceiveWithAnyArgs().SetEventRangeMarkAsync(default!, default, default);
    }

    [Theory]
    [InlineData(ShardExecutionMode.Continuous)]
    [InlineData(ShardExecutionMode.CatchUp)]
    public async Task an_index_from_before_is_interrupted(ShardExecutionMode mode)
    {
        theMarkIs(0);

        await runAsync(mode);

        await theDatabase.Received(1).SetEventRangeMarkAsync(SliceIndexMarks.KeyFor(theShard), Arg.Any<string?>(),
            SliceIndexMarks.Interrupted, Arg.Any<CancellationToken>());
    }
}
