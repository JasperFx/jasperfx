using System.Diagnostics;
using System.Diagnostics.Metrics;
using EventTests.Daemon;
using EventTests.Daemon.Parking;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using Microsoft.Extensions.Logging;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections;

public partial class TaggedOrders : JasperFxMultiStreamProjectionBase<OrderSummary, Guid, FakeOperations, FakeSession>
{
    public TaggedOrders()
    {
        IdentityFromTag<OrderNumber>();
    }

    public void Apply(OrderSummary doc, OrderPlaced e) => doc.Events++;
}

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

    // jasperfx#1570: whatever a store says, there is no way to go by identity for the last two
    [Theory]
    [InlineData(IdentityAccessClass.SingleStream, true)]
    [InlineData(IdentityAccessClass.Stream, true)]
    [InlineData(IdentityAccessClass.Tag, true)]
    [InlineData(IdentityAccessClass.ScanOnly, false)]
    [InlineData(IdentityAccessClass.NotSupported, false)]
    public void tag_values_too_where_the_store_can(IdentityAccessClass @class, bool byIdentity)
    {
        theStore.SupportsRebuildByIdentityFor(Arg.Any<IdentityAccessClass>()).Returns(true);

        var decision = decide(projectionWith(@class));

        decision.Effective.ShouldBe(byIdentity ? RebuildStrategy.ByIdentity : RebuildStrategy.BySequence);
        decision.Reason.ShouldContain("because of the test");
    }

    // jasperfx#1571: the rows are only good with the grouping that wrote them, and this one can't say what its grouping is
    [Fact]
    public void a_slice_index_of_a_grouping_that_nothing_can_compare()
    {
        theStore.SupportsRebuildByIdentityFor(Arg.Any<IdentityAccessClass>()).Returns(true);

        var decision = decide(projectionWith(IdentityAccessClass.SliceIndex));

        decision.FellBack.ShouldBeTrue();
        decision.Reason.ShouldContain("whether the projection's grouping is still the one that wrote its slice index");
    }

    [Fact]
    public void grouped_by_tag_alone_and_not_by_stream_as_well()
    {
        theStore.SupportsRebuildByIdentityFor(IdentityAccessClass.Tag).Returns(true);

        decide(new TaggedOrders()).Effective.ShouldBe(RebuildStrategy.ByIdentity);

        var decision = decide(new OrderSummaryByTag());
        decision.FellBack.ShouldBeTrue();
        decision.Reason.ShouldContain("by stream as well as by tag");
    }

    // jasperfx#1571: there are two ways out, and the reason names both
    [Fact]
    public void a_plain_identity_rule_is_told_about_tags_and_the_slice_index()
    {
        theStore.SupportsRebuildByIdentityFor(Arg.Any<IdentityAccessClass>()).Returns(true);

        var decision = decide(new OrdersByDelegate());

        decision.FellBack.ShouldBeTrue();
        decision.Reason.ShouldContain("IdentityFromTag<TTag>()");
        decision.Reason.ShouldContain("UseSliceIndex(SliceIndexRetention.Full)");
    }

    [Fact]
    public void a_store_that_does_not_rebuild_from_an_index_does_not_ask_for_a_complete_one()
    {
        theStore.SupportsRebuildByIdentityFor(IdentityAccessClass.Tag).Returns(true);

        var decision = decide(new OrdersByDelegate());

        decision.FellBack.ShouldBeTrue();
        decision.Reason.ShouldContain("IdentityFromTag<TTag>()");
        decision.Reason.ShouldNotContain("SliceIndexRetention");
    }

    // The interface's own answer, for a store that says nothing about it
    [Theory]
    [InlineData(IdentityAccessClass.SingleStream, true)]
    [InlineData(IdentityAccessClass.Stream, true)]
    [InlineData(IdentityAccessClass.Tag, false)]
    [InlineData(IdentityAccessClass.SliceIndex, false)]
    public void a_store_supports_streams_and_nothing_else_by_default(IdentityAccessClass @class, bool supported)
    {
        // Not the substitute, which would answer for the default members too
        ((IEventStore)new BareEventStore(true)).SupportsRebuildByIdentityFor(@class).ShouldBe(supported);
        ((IEventStore)new BareEventStore(false)).SupportsRebuildByIdentityFor(@class).ShouldBeFalse();
    }

    private sealed class BareEventStore(bool rebuildsByIdentity) : IEventStore
    {
        public bool SupportsRebuildByIdentity => rebuildsByIdentity;

        public Task<EventStoreUsage?> TryCreateUsage(CancellationToken token) => throw new NotImplementedException();
        public Uri Subject => throw new NotImplementedException();

        public ValueTask<IProjectionDaemon> BuildProjectionDaemonAsync(
            string? tenantIdOrDatabaseIdentifier = null, ILogger? logger = null)
            => throw new NotImplementedException();

        public ValueTask<IProjectionDaemon> BuildProjectionDaemonAsync(DatabaseId id)
            => throw new NotImplementedException();

        public Meter Meter => throw new NotImplementedException();
        public ActivitySource ActivitySource => throw new NotImplementedException();
        public string MetricsPrefix => throw new NotImplementedException();
        public DatabaseCardinality DatabaseCardinality => throw new NotImplementedException();
        public bool HasMultipleTenants => throw new NotImplementedException();
        public EventStoreIdentity Identity => throw new NotImplementedException();
        public IReadOnlyEventStore OpenReadOnlyEventStore() => throw new NotImplementedException();

        public Task CompactStreamAsync(Guid streamId, CancellationToken token = default)
            => throw new NotImplementedException();

        public Task CompactStreamAsync(string streamKey, CancellationToken token = default)
            => throw new NotImplementedException();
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
