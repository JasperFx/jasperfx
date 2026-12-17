using JasperFx.Events.EventModeling;

namespace DocSamples.EventModeling;

// jasperfx#1445: narrowing a consistency boundary by event type, on the HotelManagement shape that asked for it --
// "reads [RoomAdded, RoomBooked, CheckedOut] by roomNumber".

#region sample_boundary_narrowing_stub_types

public record RoomNumber(int Value);

public record BookRoom(RoomNumber RoomNumber, string GuestEmail);
public record RoomAdded(RoomNumber RoomNumber);
public record RoomBooked(RoomNumber RoomNumber, string GuestEmail);
public record CheckedIn(RoomNumber RoomNumber);
public record CheckedOut(RoomNumber RoomNumber);

// The decider model: is the room free? Folded over the room's events, but not every one of them
public class RoomAvailability;

#endregion

#region sample_narrowing_a_boundary_by_event_type

public class RoomBooking : EventModelDefinition
{
    public override string Name => "Hotel";

    public override void Configure(EventModelBuilder model)
    {
        model.Tag<RoomNumber, int>();

        model.Command<BookRoom>()
            // Reads the room's availability by its number, and only these three of the room's events:
            // a CheckedIn tagged with the same room is outside this boundary
            .Decides<RoomAvailability>().ByTag<BookRoom, RoomNumber>(x => x.RoomNumber)
                .Of<RoomAdded, RoomBooked, CheckedOut>()
            .Emits<RoomBooked>().TaggedBy<RoomNumber>()
            .Refuses("Room is already booked");
    }
}

#endregion

#region sample_narrowing_a_boundary_by_event_name

public class RoomBookingStubs : EventModelDefinition
{
    public override string Name => "Hotel";

    public override void Configure(EventModelBuilder model)
    {
        // Before any of the types exist: the same boundary, by name
        model.Command("BookRoom")
            .Decides("RoomAvailability").ByTag("roomNumber", "RoomNumber").Of("RoomAdded", "RoomBooked", "CheckedOut")
            .Emits("RoomBooked").TaggedBy("roomNumber");
    }
}

#endregion
