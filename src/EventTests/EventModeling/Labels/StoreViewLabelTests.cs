using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using NSubstitute;
using Shouldly;

namespace EventTests.EventModeling.Labels;

/// <summary>
/// The store-derived rung reads its types through <see cref="JasperFx.Descriptors.TypeDescriptor.For"/>, so a view
/// slice and an aggregate from a registered projection carry the labels of the document and the events.
/// </summary>
public class StoreViewLabelTests
{
    [EventModelLabel("Konto eröffnet")]
    public class AccountOpened;

    [EventModelLabel("Geld eingezahlt")]
    public class MoneyDeposited;

    [EventModelLabel("Kontostand")]
    public class AccountBalance;

    [EventModelLabel("Kontostand fortschreiben")]
    public class BalanceProjection;

    private static SubscriptionDescriptor registered() =>
        new(new FakeAggregateProjection([typeof(AccountOpened), typeof(MoneyDeposited)]), Substitute.For<IEventStore>());

    [Fact]
    public void a_view_slice_from_the_store_carries_the_labels()
    {
        var slice = ProjectionEventModelSource.ToSlice(registered())!;

        slice.Name.ShouldBe(nameof(AccountBalance));
        slice.Label.ShouldBe("Kontostand");
        slice.Elements.Select(x => (x.Kind, x.Label)).ShouldBe(
        [
            (EventModelElementKind.Event, "Konto eröffnet"),
            (EventModelElementKind.Event, "Geld eingezahlt"),
            (EventModelElementKind.Projection, "Kontostand fortschreiben"),
            (EventModelElementKind.ReadModel, "Kontostand"),
        ]);
    }

    [Fact]
    public void an_aggregate_from_the_store_carries_the_labels()
    {
        var aggregate = ProjectionEventModelSource.ToAggregate(registered())!;

        aggregate.Type.Label.ShouldBe("Kontostand");
        aggregate.AppliedEvents.Select(x => x.Label).ShouldBe(["Konto eröffnet", "Geld eingezahlt"]);
    }

    private sealed class FakeAggregateProjection(Type[] events) : ISubscriptionSource, IAggregateProjection
    {
        public string Name => nameof(AccountBalance);
        public uint Version => 1;
        public SubscriptionType Type => SubscriptionType.SingleStreamProjection;
        public ProjectionLifecycle Lifecycle => ProjectionLifecycle.Inline;
        public ShardName[] ShardNames() => [];
        public Type ImplementationType => typeof(BalanceProjection);
        public SubscriptionDescriptor Describe(IEventStore store) => new(this, store);

        public Type IdentityType => typeof(Guid);
        public Type AggregateType => typeof(AccountBalance);
        public AggregationScope Scope => AggregationScope.SingleStream;
        public Type[] AllEventTypes => events;
        public AsyncOptions Options { get; } = new();
        public NaturalKeyDefinition? NaturalKeyDefinition => null;
        public NaturalKeyDefinition[] MappedNaturalKeyDefinitions => [];
    }
}
