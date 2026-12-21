using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.InMemory;
using JasperFx.Events.Tags;
using Shouldly;

namespace InMemoryEventStoreTests;

public record ShowId(Guid Value);

public record SeatsReleased(ShowId Show, int Count);

public record SeatsHeld(ShowId Show, int Count);

/// <summary>
/// A DCB decision model with no identity and no <c>[BoundaryAggregate]</c>. The <c>FetchForWritingByTags</c> and
/// <c>AggregateByTagsAsync</c> calls below are what make it a boundary aggregate to the source generator
/// (jasperfx#1454).
/// </summary>
public class SeatAvailability
{
    public int Available { get; set; }

    public void Apply(SeatsReleased e) => Available += e.Count;

    public void Apply(SeatsHeld e) => Available -= e.Count;
}

/// <summary>
/// jasperfx#1454 at runtime: the generator registered the inferred boundary aggregate in its assembly, and the store
/// takes the <c>string</c> identity its evolver is keyed on from that, as it does from <c>[BoundaryAggregate]</c>.
/// Before, an identity-less type without the attribute was closed over the stream identity (<c>Guid</c>) and failed
/// with "No source-generated dispatcher found".
/// </summary>
public class inferred_boundary_aggregates
{
    private readonly InMemoryDocumentStore theStore = new();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public inferred_boundary_aggregates()
    {
        theStore.Events.RegisterTagType<ShowId, Guid>(x => x.Value, "show");
        theStore.Events.AddEventType(typeof(SeatsReleased));
        theStore.Events.AddEventType(typeof(SeatsHeld));
    }

    [Fact]
    public void the_model_carries_no_attribute_but_is_a_boundary_aggregate()
    {
        typeof(SeatAvailability).IsDefined(typeof(BoundaryAggregateAttribute), false).ShouldBeFalse();
        BoundaryAggregates.IsBoundaryAggregate(typeof(SeatAvailability)).ShouldBeTrue();

        // A type with no identity that nothing uses as a boundary model is not one, and nor is one with an identity
        BoundaryAggregates.IsBoundaryAggregate(typeof(DepotActivity)).ShouldBeFalse();
        BoundaryAggregates.IsBoundaryAggregate(typeof(Tab)).ShouldBeFalse();

        // [BoundaryAggregate] still answers on its own
        BoundaryAggregates.IsBoundaryAggregate(typeof(TabSpending)).ShouldBeTrue();
    }

    [Fact]
    public async Task fetch_for_writing_and_aggregate_by_tags_fold_the_model()
    {
        var show = new ShowId(Guid.NewGuid());

        await using (var session = theStore.LightweightSession())
        {
            var boundary = await session.Events.FetchForWritingByTags<SeatAvailability>(EventTagQuery.For(show),
                Cancellation);
            boundary.Aggregate.ShouldBeNull();

            boundary.AppendOne(new SeatsReleased(show, 100));
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var session = theStore.LightweightSession())
        {
            var boundary = await session.Events.FetchForWritingByTags<SeatAvailability>(EventTagQuery.For(show),
                Cancellation);
            boundary.Aggregate.ShouldNotBeNull().Available.ShouldBe(100);

            boundary.AppendOne(new SeatsHeld(show, 30));
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = theStore.QuerySession();
        var model = await query.Events.AggregateByTagsAsync<SeatAvailability>(EventTagQuery.For(show), Cancellation);
        model.ShouldNotBeNull().Available.ShouldBe(70);
    }
}
