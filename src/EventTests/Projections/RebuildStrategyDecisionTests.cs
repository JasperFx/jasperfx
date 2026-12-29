using EventTests.Daemon;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections;

// jasperfx#1321: which projections are rebuilt by identity, and what is said about the ones that asked and aren't
public class RebuildStrategyDecisionTests
{
    private readonly IEventStore theStore = Substitute.For<IEventStore>();
    private readonly AsyncOptions theOptions = new() { RebuildStrategy = RebuildStrategy.ByIdentity };

    public RebuildStrategyDecisionTests()
    {
        theStore.SupportsRebuildByIdentity.Returns(true);
    }

    private RebuildStrategyDecision decide(object projection, long floor = 0)
        => RebuildStrategyDecision.For(theOptions, projection, theStore, floor);

    private static IHasIdentityAccess projectionWith(IdentityAccessClass @class)
    {
        var projection = Substitute.For<IHasIdentityAccess>();
        projection.IdentityAccess.Returns(new IdentityAccess(@class, "because of the test"));
        return projection;
    }

    [Fact]
    public void by_sequence_unless_asked()
    {
        theOptions.RebuildStrategy = null;

        var decision = decide(new RebuiltCountProjection());
        decision.Requested.ShouldBe(RebuildStrategy.BySequence);
        decision.Effective.ShouldBe(RebuildStrategy.BySequence);
        decision.FellBack.ShouldBeFalse();
    }

    [Fact]
    public void the_projection_overrides_the_stores_default_both_ways()
    {
        theStore.DefaultRebuildStrategy.Returns(RebuildStrategy.ByIdentity);
        theOptions.RebuildStrategy = null;
        decide(new RebuiltCountProjection()).Effective.ShouldBe(RebuildStrategy.ByIdentity);

        theOptions.RebuildStrategy = RebuildStrategy.BySequence;
        decide(new RebuiltCountProjection()).Effective.ShouldBe(RebuildStrategy.BySequence);
    }

    [Theory]
    [InlineData(IdentityAccessClass.SingleStream, true)]
    [InlineData(IdentityAccessClass.Stream, true)]
    [InlineData(IdentityAccessClass.Tag, false)]
    [InlineData(IdentityAccessClass.SliceIndex, false)]
    [InlineData(IdentityAccessClass.ScanOnly, false)]
    [InlineData(IdentityAccessClass.NotSupported, false)]
    public void only_identities_that_are_streams(IdentityAccessClass @class, bool byIdentity)
    {
        var decision = decide(projectionWith(@class));

        decision.Effective.ShouldBe(byIdentity ? RebuildStrategy.ByIdentity : RebuildStrategy.BySequence);
        decision.FellBack.ShouldBe(!byIdentity);
        decision.Reason.ShouldContain("because of the test");
    }

    [Fact]
    public void not_from_a_floor()
    {
        var decision = decide(new RebuiltCountProjection(), 12);
        decision.FellBack.ShouldBeTrue();
        decision.Reason.ShouldContain("starts at sequence 12");
    }

    // Written with the events, it has no shard to stop for the rebuild and none to carry on after the ceiling
    [Fact]
    public void not_an_inline_projection()
    {
        var decision = decide(new RebuiltCountProjection { Lifecycle = ProjectionLifecycle.Inline });

        decision.Requested.ShouldBe(RebuildStrategy.ByIdentity);
        decision.Effective.ShouldBe(RebuildStrategy.BySequence);
        decision.FellBack.ShouldBeTrue();
        decision.Reason.ShouldContain("Inline");

        decide(new RebuiltCountProjection { Lifecycle = ProjectionLifecycle.Async }).Effective
            .ShouldBe(RebuildStrategy.ByIdentity);
    }

    [Fact]
    public void not_a_composite_and_the_reason_is_about_rebuilding()
    {
        var composite = new CompositeProjection<FakeOperations, FakeSession>("Composite");
        composite.StageFor(1).Add(new RebuiltCountProjection());

        var decision = decide(composite);

        decision.FellBack.ShouldBeTrue();
        decision.Reason.ShouldContain("rebuilt as a whole and by sequence");
        decision.Reason.ShouldNotContain("park");
    }

    // The composite's shard is built from the composite's own options, so nothing else reads the member's
    [Fact]
    public void a_member_of_a_composite_that_asks_is_told_why_not()
    {
        theOptions.RebuildStrategy = null;
        var composite = new CompositeProjection<FakeOperations, FakeSession>("Composite");
        composite.StageFor(1).Add(new RebuiltCountProjection());
        composite.StageFor(1).Add(new NamedCountProjection());

        var decision = decide(composite);

        decision.Requested.ShouldBe(RebuildStrategy.ByIdentity);
        decision.Effective.ShouldBe(RebuildStrategy.BySequence);
        decision.FellBack.ShouldBeTrue();
        decision.Reason.ShouldContain($"'{RebuiltCountProjection.ProjectionName}'");
        decision.Reason.ShouldNotContain("NamedCount");
    }

    [Fact]
    public void a_composite_nobody_asked_about_is_no_fallback()
    {
        theOptions.RebuildStrategy = null;
        var composite = new CompositeProjection<FakeOperations, FakeSession>("Composite");
        composite.StageFor(1).Add(new NamedCountProjection());

        var decision = decide(composite);

        decision.Requested.ShouldBe(RebuildStrategy.BySequence);
        decision.FellBack.ShouldBeFalse();
    }

    [Fact]
    public void not_on_a_store_without_it()
    {
        theStore.SupportsRebuildByIdentity.Returns(false);
        var decision = decide(new RebuiltCountProjection());
        decision.FellBack.ShouldBeTrue();
        decision.Reason.ShouldContain("does not support");
    }

    [Fact]
    public void not_what_is_no_aggregation()
    {
        var decision = decide(new object());
        decision.FellBack.ShouldBeTrue();
        decision.Reason.ShouldContain("does not say how one identity's events are found");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void a_page_holds_at_least_one_identity(int size)
        => Should.Throw<ArgumentOutOfRangeException>(() => theOptions.RebuildByIdentityPageSize = size);
}
