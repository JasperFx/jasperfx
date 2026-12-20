using JasperFx.Events;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using Shouldly;

namespace InMemoryEventStoreTests;

public record OrderPlaced(DateOnly Day, decimal Amount);

public record OrderRefunded(DateOnly Day, decimal Amount);

/// <summary>One read model per day, keyed by the raw <see cref="DateOnly" /> itself.</summary>
public class DailySales
{
    public DateOnly Id { get; set; }
    public decimal Amount { get; set; }
    public int Orders { get; set; }
}

public partial class DailySalesProjection : MultiStreamProjection<DailySales, DateOnly>
{
    public DailySalesProjection()
    {
        Identity<OrderPlaced>(x => x.Day);
        Identity<OrderRefunded>(x => x.Day);
    }

    public void Apply(OrderPlaced e, DailySales sales)
    {
        sales.Amount += e.Amount;
        sales.Orders++;
    }

    public void Apply(OrderRefunded e, DailySales sales) => sales.Amount -= e.Amount;
}

/// <summary>
/// jasperfx#1458: a multi-stream projection keyed by a raw <see cref="DateOnly" /> used to throw building its first
/// slice, because <c>EventSlice&lt;TDoc, DateOnly&gt;</c> took the day for a strong-typed wrapper.
/// </summary>
public class projections_keyed_by_a_raw_date_only
{
    private readonly InMemoryDocumentStore theStore = new();

    public projections_keyed_by_a_raw_date_only()
    {
        theStore.Events.AddEventType(typeof(OrderPlaced));
        theStore.Events.AddEventType(typeof(OrderRefunded));
        theStore.Projections.Add(new DailySalesProjection(), ProjectionLifecycle.Inline);
    }

    private async Task appendAsync(params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), events);
        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task events_from_many_streams_fold_into_one_document_per_day()
    {
        var monday = new DateOnly(2026, 12, 21);
        var tuesday = monday.AddDays(1);

        await appendAsync(new OrderPlaced(monday, 10m), new OrderPlaced(tuesday, 4m));
        await appendAsync(new OrderPlaced(monday, 5m));
        await appendAsync(new OrderRefunded(monday, 2m));

        await using var query = theStore.QuerySession();

        var first = (await query.LoadAsync<DailySales>(monday)).ShouldNotBeNull();
        first.Id.ShouldBe(monday);
        first.Orders.ShouldBe(2);
        first.Amount.ShouldBe(13m);

        var second = (await query.LoadAsync<DailySales>(tuesday)).ShouldNotBeNull();
        second.Orders.ShouldBe(1);
        second.Amount.ShouldBe(4m);

        (await query.LoadAsync<DailySales>(tuesday.AddDays(1))).ShouldBeNull();
    }
}
