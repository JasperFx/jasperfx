using EventTests.Projections;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

/// <summary>
///     marten#6420: loading events isn't the only thing a build needs a connection for. The members of a composite read
///     their documents at the same time, and one build with a handful of members would have a small pool to itself.
/// </summary>
public class BuildConnectionsTests
{
    private readonly ISubscriptionAgent theAgent = Substitute.For<ISubscriptionAgent>();
    private readonly IEventStore<FakeOperations, FakeSession> theStore =
        Substitute.For<IEventStore<FakeOperations, FakeSession>>();
    private readonly IProjectionBatch<FakeOperations, FakeSession> theBatch =
        Substitute.For<IProjectionBatch<FakeOperations, FakeSession>>();
    private readonly SemaphoreSlim theConnections = new(1);
    private int _busy;
    private int _most;

    public BuildConnectionsTests()
    {
        theAgent.Metrics.Returns(Substitute.For<ISubscriptionMetrics>());
        theAgent.BuildConnections.Returns(theConnections);
        theStore.ErrorHandlingOptions(Arg.Any<ShardExecutionMode>()).Returns(new ErrorHandlingOptions());
        theBatch.SessionForTenant(Arg.Any<string>()).Returns(new FakeOperations());
        theBatch.ExecuteAsync(Arg.Any<CancellationToken>()).Returns(_ => useConnectionAsync());
        theStore.StartProjectionBatchAsync(Arg.Any<EventRange>(), Arg.Any<IEventDatabase>(),
                Arg.Any<ShardExecutionMode>(), Arg.Any<AsyncOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<IProjectionBatch<FakeOperations, FakeSession>>(theBatch));
    }

    private async Task useConnectionAsync()
    {
        var busy = Interlocked.Increment(ref _busy);
        InterlockedMax(ref _most, busy);
        await Task.Delay(50);
        Interlocked.Decrement(ref _busy);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    private EventRange rangeOf(string name) => new(ShardName.Compose(name), 0, 5, theAgent)
    {
        Events = new List<IEvent> { new Event<AEvent>(new AEvent()) { TenantId = "foo" } }
    };

    private async Task shouldTakeTurnsAsync(IEnumerable<Task> work)
    {
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        _most.ShouldBe(1);

        // And every connection is given back
        theConnections.CurrentCount.ShouldBe(1);
    }

    [Fact]
    public async Task projections_that_are_not_an_aggregation_read_and_write_in_turn()
    {
        var projection = Substitute.For<IJasperFxProjection<FakeOperations>>();
        projection.ApplyAsync(Arg.Any<FakeOperations>(), Arg.Any<IReadOnlyList<IEvent>>(), Arg.Any<CancellationToken>())
            .Returns(_ => useConnectionAsync());

        await shouldTakeTurnsAsync(Enumerable.Range(1, 4).Select(async i =>
        {
            await using var execution = new ProjectionExecution<FakeOperations, FakeSession>(ShardName.Compose($"p{i}"),
                new AsyncOptions(), theStore, Substitute.For<IEventDatabase>(), projection, NullLogger.Instance);
            await execution.ProcessRangeAsync(rangeOf($"p{i}"));
        }));

        await theBatch.Received(4).ExecuteAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task aggregations_read_their_documents_in_turn()
    {
        await shouldTakeTurnsAsync(Enumerable.Range(1, 4).Select(i => runnerFor().BuildBatchAsync(rangeOf($"p{i}"),
            ShardExecutionMode.Continuous, CancellationToken.None)));
    }

    [Fact]
    public async Task the_part_of_the_write_slots_for_builds_counts_for_every_kind_of_projection()
    {
        theAgent.BuildConnections.Returns((SemaphoreSlim?)null);
        theAgent.BuildWriteThrottle.Returns(theConnections);
        theAgent.BatchWriteThrottle.Returns(new SemaphoreSlim(4));

        await shouldTakeTurnsAsync(Enumerable.Range(1, 4).Select(async i =>
        {
            await using var execution = new ProjectionExecution<FakeOperations, FakeSession>(ShardName.Compose($"p{i}"),
                new AsyncOptions(), theStore, Substitute.For<IEventDatabase>(),
                Substitute.For<IJasperFxProjection<FakeOperations>>(), NullLogger.Instance);
            await execution.ProcessRangeAsync(rangeOf($"p{i}"));
        }));
    }

    private AggregationRunner<User, Guid, FakeOperations, FakeSession> runnerFor()
    {
        var projection = Substitute.For<IAggregationProjection<User, Guid, FakeOperations, FakeSession>>();
        projection.Options.Returns(new AsyncOptions());
        projection.EnrichEventsAsync(Arg.Any<SliceGroup<User, Guid>>(), Arg.Any<FakeSession>(), Arg.Any<CancellationToken>())
            .Returns(_ => useConnectionAsync());

        var storage = Substitute.For<IProjectionStorage<User, Guid>>();
        storage.LoadManyAsync(Arg.Any<Guid[]>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await useConnectionAsync();
            return (IReadOnlyDictionary<Guid, User>)new Dictionary<Guid, User>();
        });
        theBatch.SessionForTenant(Arg.Any<string>()).Returns(new FakeOperations { ProjectionStorage = storage });

        var slicer = Substitute.For<IEventSlicer>();
        slicer.SliceAsync(Arg.Any<EventRange>())
            .Returns(new ValueTask<IReadOnlyList<object>>(new object[] { new SliceGroup<User, Guid>("foo") }));

        return new AggregationRunner<User, Guid, FakeOperations, FakeSession>(theStore, Substitute.For<IEventDatabase>(),
            projection, SliceBehavior.JustInTime, slicer, NullLogger.Instance);
    }
}
