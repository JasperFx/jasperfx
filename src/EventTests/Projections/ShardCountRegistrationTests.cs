using EventTests.Daemon;
using EventTests.Daemon.Parking;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Definitions;
using JasperFx.Events.Subscriptions;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections;

public partial class OrdersByStream : JasperFxMultiStreamProjectionBase<OrderSummary, Guid, FakeOperations, FakeSession>
{
    public OrdersByStream()
    {
        Name = nameof(OrdersByStream);
        IdentityFromStream<OrderPlaced>();
    }

    public void Apply(OrderSummary doc, OrderPlaced e) => doc.Events++;
}

public partial class OrdersByDelegate : JasperFxMultiStreamProjectionBase<OrderSummary, Guid, FakeOperations, FakeSession>
{
    public OrdersByDelegate()
    {
        Name = nameof(OrdersByDelegate);
        Identity<IEvent<OrderPlaced>>(e => e.StreamId);
    }

    public void Apply(OrderSummary doc, OrderPlaced e) => doc.Events++;
}

public class ShardCountEventProjection : JasperFxEventProjectionBase<FakeOperations, FakeSession>
{
    public ShardCountEventProjection()
    {
        Name = nameof(ShardCountEventProjection);
        IncludeType<OrderPlaced>();
    }

    protected override void storeEntity<T>(FakeOperations ops, T entity)
    {
    }

    public override ValueTask ApplyAsync(FakeOperations operations, IEvent e, CancellationToken cancellation) => default;
}

// marten#6005: what AsyncOptions.ShardCount does to a registration, and which registrations can't have it
public class ShardCountRegistrationTests
{
    private readonly ShardGraph theGraph = new();

    private static T withShards<T>(T projection, int shardCount = 4,
        ProjectionLifecycle lifecycle = ProjectionLifecycle.Async) where T : ProjectionBase
    {
        projection.Options.ShardCount = shardCount;
        projection.Lifecycle = lifecycle;
        return projection;
    }

    private void register(ProjectionBase projection)
        => theGraph.All.Add((IProjectionSource<FakeOperations, FakeSession>)projection);

    private string theRefusal()
        => Should.Throw<InvalidProjectionException>(() => theGraph.AssertValidity(new object())).Message;

    [Fact]
    public void a_projection_by_stream_has_a_shard_for_every_range()
    {
        register(withShards(new RebuiltCountProjection()));
        register(withShards(new OrdersByStream(), 2));
        theGraph.AssertValidity(new object());

        theGraph.AllShards().Select(x => x.Name.Identity).ShouldBe([
            "RebuiltCount:0000-0255", "RebuiltCount:0256-0511", "RebuiltCount:0512-0767", "RebuiltCount:0768-1023",
            "OrdersByStream:0000-0511", "OrdersByStream:0512-1023"
        ]);

        ISubscriptionSource source = theGraph.All[0].ShouldBeAssignableTo<ISubscriptionSource>()!;
        source.ShardNames().Select(x => x.Identity)
            .ShouldBe(theGraph.AllShards().Take(4).Select(x => x.Name.Identity));
        theGraph.TryFindAsyncShard("RebuiltCount:0256-0511", out _).ShouldBeTrue();
        theGraph.TryFindAsyncShard("RebuiltCount:All", out _).ShouldBeFalse();
    }

    [Fact]
    public void one_shard_is_what_it_was()
    {
        register(withShards(new RebuiltCountProjection(), 1));
        theGraph.Refusal = "this store has no shards";
        theGraph.AssertValidity(new object());

        theGraph.AllShards().Single().Name.Identity.ShouldBe("RebuiltCount:All");
    }

    [Fact]
    public void a_store_that_does_not_support_it()
    {
        theGraph.Refusal = "this store has no shards";
        register(withShards(new RebuiltCountProjection()));

        theRefusal().ShouldContain("Projection 'RebuiltCount' can't have ShardCount = 4: this store has no shards.");
    }

    [Fact]
    public void a_store_that_never_heard_of_it()
    {
        var graph = new PlainGraph();
        graph.All.Add((IProjectionSource<FakeOperations, FakeSession>)withShards(new RebuiltCountProjection()));

        Should.Throw<InvalidProjectionException>(() => graph.AssertValidity(new object())).Message
            .ShouldContain("this event store does not run a projection as several shards");
    }

    [Theory]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Live)]
    public void only_an_async_projection(ProjectionLifecycle lifecycle)
    {
        register(withShards(new RebuiltCountProjection(), lifecycle: lifecycle));

        theRefusal().ShouldContain($"it is registered with the {lifecycle} lifecycle");
    }

    [Fact]
    public void only_a_projection_by_stream()
    {
        // TaggedOrders, which is named for its document
        register(withShards(new TaggedOrders()));
        register(withShards(new OrdersByDelegate()));

        // The slice index finds an identity's events whatever the grouping is, and that is another identity than the stream
        var indexed = withShards(new OrdersByStream());
        indexed.Options.UseSliceIndex();
        register(indexed);

        register(withShards(new ShardCountEventProjection()));

        var refusal = theRefusal();
        refusal.ShouldContain("'OrderSummary' can't have ShardCount = 4: only a projection whose identity is the stream can be split by stream, and this one is Tag:");
        refusal.ShouldContain("'OrdersByDelegate' can't have ShardCount = 4: only a projection whose identity is the stream can be split by stream, and this one is ScanOnly:");
        refusal.ShouldContain("'OrdersByStream' can't have ShardCount = 4: only a projection whose identity is the stream can be split by stream, and this one is SliceIndex:");
        refusal.ShouldContain("'ShardCountEventProjection' can't have ShardCount = 4: only an aggregation projection");
    }

    [Fact]
    public void no_composite_and_none_of_its_members()
    {
        var composite = new CompositeProjection<FakeOperations, FakeSession>("Everything");
        composite.StageFor(1).Add(withShards(new OrdersByStream()));
        composite.Options.ShardCount = 2;
        theGraph.All.Add(composite);

        var refusal = theRefusal();
        refusal.ShouldContain("'Everything' can't have ShardCount = 2: a composite projection runs its stages in order");
        refusal.ShouldContain("'OrdersByStream' can't have ShardCount = 4: it is a member of the composite projection 'Everything'");
    }

    [Fact]
    public void not_with_a_mark_for_the_whole_projection()
    {
        var projection = withShards(new RebuiltCountProjection());
        projection.Options.SubscribeFromPriorVersionMark("backfill");
        register(projection);

        theRefusal().ShouldContain("SubscribeFromPriorVersionMark()");
    }

    // ---- a rebuild by identity ----

    [Fact]
    public void a_projection_in_ranges_is_rebuilt_by_sequence()
    {
        var store = Substitute.For<IEventStore>();
        store.SupportsRebuildByIdentity.Returns(true);

        // RebuiltCountProjection asks for a rebuild by identity
        var projection = new RebuiltCountProjection();
        RebuildStrategyDecision.For(projection.Options, projection, store).Effective.ShouldBe(RebuildStrategy.ByIdentity);

        withShards(projection);
        var decision = RebuildStrategyDecision.For(projection.Options, projection, store);
        decision.FellBack.ShouldBeTrue();
        decision.Reason.ShouldStartWith("A projection with ShardCount = 4 is rebuilt by sequence");
    }

    // ---- the projection's definition ----

    [Fact]
    public void a_changed_shard_count_is_a_changed_definition_that_needs_a_rebuild()
    {
        var one = ProjectionDefinition.For(withShards(new RebuiltCountProjection(), 1));
        var two = ProjectionDefinition.For(withShards(new RebuiltCountProjection(), 2));
        var four = ProjectionDefinition.For(withShards(new RebuiltCountProjection()));

        // One shard leaves no trace, so no stored definition or lock file changes
        one.Components.ShouldNotContainKey(DefinitionKeys.ShardCount);
        four.Components[DefinitionKeys.ShardCount].ShouldBe("4");

        foreach (var (before, after) in new[] { (one, four), (two, four), (four, one) })
        {
            var comparison = ProjectionDefinitionComparison.Compare(before, after);
            comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
            comparison.Changes.Single().Key.ShouldBe(DefinitionKeys.ShardCount);
        }
    }

    private class ShardGraph : PlainGraph
    {
        public string? Refusal { get; set; }

        protected override string? ShardCountRefusal => Refusal;
    }

    private class PlainGraph : ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession>
    {
        public PlainGraph() : base(Substitute.For<IEventRegistry>(), "tests")
        {
        }

        protected override void onAddProjection(object projection)
        {
            // Nothing
        }
    }
}
