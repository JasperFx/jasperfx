using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Definitions;

namespace EventTests.Projections.Definitions;

// Fixtures for jasperfx#1575. Their code hashes are emitted into this assembly by the source generator, which
// is what the definition tests read back.

public record DefOrderPlaced(Guid OrderId, string CustomerId, decimal Amount);
public record DefOrderShipped(Guid OrderId);
public record DefOrderCancelled(Guid OrderId);
public record DefOrderNoted(Guid OrderId, string Note);

public record DefAddress(string City, string Zip);
public record DefLine(string Sku, int Quantity);

// A self-aggregating type: registered through SingleStreamProjection<DefOrder, Guid>, the Snapshot<T>() shape
public class DefOrder
{
    public Guid Id { get; set; }
    public decimal Total { get; set; }
    public bool Shipped { get; set; }
    public int? Priority { get; set; }
    public DefAddress? ShipTo { get; set; }
    public List<DefLine> Lines { get; set; } = new();
    public string[] Tags { get; set; } = [];

    public static DefOrder Create(DefOrderPlaced e) => new() { Id = e.OrderId, Total = e.Amount };

    public void Apply(DefOrderShipped e)
    {
        Shipped = true;
    }

    public bool ShouldDelete(DefOrderCancelled e) => true;
}

public class DefOrderSummary
{
    public Guid Id { get; set; }
    public decimal Total { get; set; }
}

// A projection class with its own handlers, over a document that has none
public class DefOrderSummaryProjection : SingleStreamProjection<DefOrderSummary, Guid>
{
    public DefOrderSummaryProjection()
    {
        Name = "order-summary";
        Version = 3;
        DeleteEvent<DefOrderCancelled>();
    }

    public DefOrderSummary Create(DefOrderPlaced e) => new() { Id = e.OrderId, Total = e.Amount };

    public void Apply(DefOrderShipped e, DefOrderSummary summary)
    {
        summary.Total += 0;
    }
}

public class DefCustomerTotals
{
    public string Id { get; set; } = string.Empty;
    public decimal Total { get; set; }
}

public class DefCustomerTotalsProjection
    : JasperFxMultiStreamProjectionBase<DefCustomerTotals, string, FakeOperations, FakeSession>
{
    public DefCustomerTotalsProjection()
    {
        Name = "customer-totals";
        Identity<DefOrderPlaced>(e => e.CustomerId);
        IdentityFromStream<DefOrderNoted>();
    }

    public void Apply(DefOrderPlaced e, DefCustomerTotals totals)
    {
        totals.Total += e.Amount;
    }

    public void Apply(DefOrderNoted e, DefCustomerTotals totals)
    {
    }
}

public partial class DefAuditProjection : EventProjection
{
    public DefAuditProjection()
    {
        Name = "audit";
    }

    public void Project(DefOrderPlaced e, FakeOperations operations)
    {
    }

    public void Project(IEvent<DefOrderShipped> e, FakeOperations operations)
    {
    }
}

public partial class DefVersionedAuditProjection : EventProjection
{
    public string Table => Version > 1 ? "audit_next" : "audit";

    public void Project(DefOrderPlaced e, FakeOperations operations)
    {
    }
}

// An explicit projection: nothing the source generator hashes
public class DefExplicitProjection : IJasperFxProjection<FakeOperations>
{
    public Task ApplyAsync(FakeOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
    {
        return Task.CompletedTask;
    }
}

// An explicit projection that describes itself, as a store's own projection type would
public class DefDescribedProjection : IJasperFxProjection<FakeOperations>, IProjectionDefinitionSource
{
    public Task ApplyAsync(FakeOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
    {
        return Task.CompletedTask;
    }

    public void DescribeDefinition(ProjectionDefinitionBuilder builder)
    {
        builder.Set("table", "order_rows");
        builder.Handler(typeof(DefOrderPlaced), "handled");
        builder.CodeNotVisible("DefDescribedProjection maps events to rows in code the generator does not hash");
    }
}

// Stand-ins for code the source generator does not see. It hashes classes and records, and this is neither.
public struct DefUnseenAggregate
{
    public Guid Id { get; set; }

    public void Apply(DefOrderShipped e)
    {
    }
}

// Not a projection class and not an aggregate, so the generator passes it over
public class DefUnseenProjectionClass;

public static class DefinitionFixtures
{
    public static T Validated<T>(T projection) where T : ProjectionBase
    {
        projection.AssembleAndAssertValidity();
        return projection;
    }

    public static SingleStreamProjection<DefOrder, Guid> SelfAggregating(ProjectionLifecycle lifecycle = ProjectionLifecycle.Inline)
    {
        return Validated(new SingleStreamProjection<DefOrder, Guid> { Name = "orders", Lifecycle = lifecycle });
    }

    public static CompositeProjection<FakeOperations, FakeSession> Composite()
    {
        var composite = new CompositeProjection<FakeOperations, FakeSession>("reporting");
        composite.StageFor(1).Add(Validated(new DefOrderSummaryProjection()));
        composite.StageFor(2).Add(Validated(new DefCustomerTotalsProjection()));
        return composite;
    }
}
