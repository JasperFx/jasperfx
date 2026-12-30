using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;

namespace EventTests.Projections.Definitions.Recorded;

// The projections whose definitions earlier versions of JasperFx.Events recorded, in the files beside this one. The files
// were written by those versions from this source, so nothing in it may change. New cases go somewhere else.

public record RecOpened(string Region);
public record RecShipped(int Boxes);
public record RecClosed;

// Its own projection
public class RecTicket
{
    public Guid Id { get; set; }
    public bool Closed { get; set; }

    public static RecTicket Create(RecOpened e) => new();
    public void Apply(RecClosed e) => Closed = true;
}

public class RecTicketProjection : JasperFxSingleStreamProjectionBase<RecTicket, Guid, FakeOperations, FakeSession>
{
    public RecTicketProjection() => Name = "Ticket";
}

// A document with code of its own and no handlers
public class RecParcel
{
    public Guid Id { get; set; }
    public int Boxes { get; set; }
    public bool Heavy => Boxes > 10;

    public static RecParcel Empty() => new();
}

// Options in the constructor, and side effects
public class RecParcelProjection : JasperFxSingleStreamProjectionBase<RecParcel, Guid, FakeOperations, FakeSession>
{
    public RecParcelProjection()
    {
        Name = "Parcel";
        Options.BatchSize = 250;
        Options.CacheLimitPerTenant = 1000;
    }

    public RecParcel Create(RecOpened e) => RecParcel.Empty();
    public void Apply(RecShipped e, RecParcel parcel) => parcel.Boxes += e.Boxes;

    public override ValueTask RaiseSideEffects(FakeOperations operations, IEventSlice<RecParcel> slice) => new();
}

public class RecComposite : CompositeProjection<FakeOperations, FakeSession>
{
    public RecComposite() : base("Tracking")
    {
        Version = 2;
        StageFor(1).Add(validated(new RecTicketProjection()));
        StageFor(2).Add(validated(new RecParcelProjection()));
    }

    private static T validated<T>(T projection) where T : ProjectionBase
    {
        projection.AssembleAndAssertValidity();
        return projection;
    }
}

public static class RecordedProjections
{
    public static ProjectionBase[] All()
    {
        ProjectionBase[] all = [new RecTicketProjection(), new RecParcelProjection(), new RecComposite()];
        foreach (var projection in all) projection.AssembleAndAssertValidity();
        return all;
    }
}
