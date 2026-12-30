using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;

namespace EventTests.Projections.Definitions;

// The members of the composites in the tests of marten#5247

public record KeepOpened(string Region);
public record KeepReturned(string Region);

public class KeepOrder
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

public class KeepReturn
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

public class KeepRegion
{
    public string Id { get; set; } = string.Empty;
    public int Count { get; set; }
}

public class KeepLabel
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

// Can't read anything: its handlers take the event and the document
public class KeepOrderProjection : SingleStreamProjection<KeepOrder, Guid>
{
    public KeepOrderProjection() => Name = "Order";
    public void Apply(KeepOpened e, KeepOrder order) => order.Count++;
}

public class KeepReturnProjection : SingleStreamProjection<KeepReturn, Guid>
{
    public KeepReturnProjection() => Name = "Return";
    public void Apply(KeepReturned e, KeepReturn document) => document.Count++;
}

// Takes what another member hands on, and says so in its grouping rule
public class KeepRegionProjection : JasperFxMultiStreamProjectionBase<KeepRegion, string, FakeOperations, FakeSession>
{
    public KeepRegionProjection()
    {
        Name = "Region";
        Identity<Updated<KeepReturn>>(x => x.Entity.Id.ToString());
    }

    public void Apply(Updated<KeepReturn> e, KeepRegion region) => region.Count++;
}

// Given a session, so it could read anything
public class KeepLabelProjection : SingleStreamProjection<KeepLabel, Guid>
{
    public KeepLabelProjection() => Name = "Label";
    public void Apply(KeepOpened e, KeepLabel label) => label.Count++;

    public override Task EnrichEventsAsync(SliceGroup<KeepLabel, Guid> group, FakeSession querySession,
        CancellationToken cancellation) => Task.CompletedTask;
}
