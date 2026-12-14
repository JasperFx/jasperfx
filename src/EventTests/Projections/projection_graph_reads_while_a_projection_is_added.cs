using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections;

// jasperfx#1413: ProjectionGraph.All was a List appended in place, and it is appended after bootstrap (the in-memory
// store's add-at-any-time, Polecat's natural-key auto-registration). A lookup enumerating it while a projection was
// added threw "Collection was modified". Each reader here is held INSIDE its enumeration by a barrier while the test
// adds a projection, so the overlap is a held gate rather than a timing guess.
public class projection_graph_reads_while_a_projection_is_added
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly FakeProjectionGraph theGraph = new();

    [Fact]
    public void an_enumeration_of_all_is_not_disturbed_by_an_add()
    {
        theGraph.Add(source("One"), ProjectionLifecycle.Inline);
        theGraph.Add(source("Two"), ProjectionLifecycle.Inline);

        var names = new List<string>();
        foreach (var registered in theGraph.All)
        {
            names.Add(registered.Name);
            if (names.Count == 1) theGraph.Add(source("Three"), ProjectionLifecycle.Inline);
        }

        // The enumeration read the snapshot it started with, and the add is in the next one
        names.ShouldBe(["One", "Two"]);
        theGraph.All.Select(x => x.Name).ShouldBe(["One", "Two", "Three"]);
    }

    [Fact]
    public async Task an_aggregate_lookup_in_flight_survives_an_add()
    {
        using var gate = new Barrier(2);

        theGraph.Add(heldAggregate(gate), ProjectionLifecycle.Inline);
        var target = aggregate(typeof(Target));
        theGraph.Add(target, ProjectionLifecycle.Inline);

        var lookup = Task.Run(() => theGraph.TryFindAggregate(typeof(Target), out var found) ? found : null,
            TestContext.Current.CancellationToken);

        // The lookup is inside its enumeration of All, on the held projection
        gate.SignalAndWait(Timeout, TestContext.Current.CancellationToken).ShouldBeTrue();
        theGraph.Add(source("Added"), ProjectionLifecycle.Inline);
        gate.SignalAndWait(Timeout, TestContext.Current.CancellationToken).ShouldBeTrue();

        (await lookup.WaitAsync(Timeout, TestContext.Current.CancellationToken)).ShouldBeSameAs(target);
    }

    [Fact]
    public async Task an_aggregator_lookup_in_flight_survives_an_add()
    {
        using var gate = new Barrier(2);

        theGraph.Add(heldAggregate(gate), ProjectionLifecycle.Inline);

        var aggregator = Substitute.For<IAggregator<Target, FakeSession>>();
        var target = Substitute.For<IProjectionSource<FakeOperations, FakeSession>, IAggregatorSource<FakeSession>>();
        target.Name.Returns("Target");
        ((IAggregatorSource<FakeSession>)target).AggregateType.Returns(typeof(Target));
        ((IAggregatorSource<FakeSession>)target).Build<Target>().Returns(aggregator);
        theGraph.Add(target, ProjectionLifecycle.Inline);

        var lookup = Task.Run(() => theGraph.AggregatorFor<Target>(), TestContext.Current.CancellationToken);

        gate.SignalAndWait(Timeout, TestContext.Current.CancellationToken).ShouldBeTrue();
        theGraph.Add(source("Added"), ProjectionLifecycle.Inline);
        gate.SignalAndWait(Timeout, TestContext.Current.CancellationToken).ShouldBeTrue();

        (await lookup.WaitAsync(Timeout, TestContext.Current.CancellationToken)).ShouldBeSameAs(aggregator);
        theGraph.AggregatorFor<Target>().ShouldBeSameAs(aggregator);
    }

    [Fact]
    public void a_store_adding_after_it_was_built_publishes_a_new_snapshot()
    {
        theGraph.Add(source("One"), ProjectionLifecycle.Inline);
        var before = theGraph.All;

        theGraph.AddAfterTheStoreWasBuilt(source("Two"));

        before.Select(x => x.Name).ShouldBe(["One"]);
        theGraph.All.Select(x => x.Name).ShouldBe(["One", "Two"]);
    }

    public class Target;

    public class Other;

    private static IProjectionSource<FakeOperations, FakeSession> source(string name)
    {
        var source = Substitute.For<IProjectionSource<FakeOperations, FakeSession>>();
        source.Name.Returns(name);
        return source;
    }

    private static IProjectionSource<FakeOperations, FakeSession> aggregate(Type aggregateType)
    {
        var source = Substitute.For<IProjectionSource<FakeOperations, FakeSession>, IAggregateProjection>();
        source.Name.Returns(aggregateType.Name);
        ((IAggregateProjection)source).AggregateType.Returns(aggregateType);
        return source;
    }

    // An aggregate projection, and an aggregator source, that holds whoever reads its aggregate type at the gate twice:
    // once to say the reader is in its enumeration, and once more to let it go on after the add.
    private static IProjectionSource<FakeOperations, FakeSession> heldAggregate(Barrier gate)
    {
        var held = Substitute.For<IProjectionSource<FakeOperations, FakeSession>, IAggregateProjection,
            IAggregatorSource<FakeSession>>();
        held.Name.Returns("Held");

        var released = 0;
        Type readAggregateType()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                gate.SignalAndWait(Timeout);
                gate.SignalAndWait(Timeout);
            }

            return typeof(Other);
        }

        ((IAggregateProjection)held).AggregateType.Returns(_ => readAggregateType());
        ((IAggregatorSource<FakeSession>)held).AggregateType.Returns(_ => readAggregateType());
        return held;
    }

    private sealed class FakeProjectionGraph :
        ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession>
    {
        public FakeProjectionGraph() : base(Substitute.For<IEventRegistry>(), "tests")
        {
        }

        public void AddAfterTheStoreWasBuilt(IProjectionSource<FakeOperations, FakeSession> source)
            => appendProjectionSource(source);

        protected override void onAddProjection(object projection)
        {
            // Nothing
        }
    }
}
