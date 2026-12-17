using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Dcb;

/// <summary>
/// jasperfx#1445: narrowing a DCB boundary by event type — <c>ByTag&lt;…&gt;(…).Of&lt;E1, E2&gt;()</c> on the declaration,
/// the event types the code reads on the derived side, the merge that keeps both, and the
/// <see cref="HotspotDescriptor.BoundaryDisagreement"/> raised when they differ.
/// </summary>
public class DcbBoundaryNarrowingTests
{
    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static readonly JsonSerializerOptions CritterWatchWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public record RoomNumber(int Value);
    public record GuestEmail(string Value);
    public record BookRoom(RoomNumber RoomNumber, GuestEmail Email);
    public record RoomAdded(RoomNumber RoomNumber);
    public record RoomBooked(RoomNumber RoomNumber, GuestEmail Email);
    public record CheckedIn(RoomNumber RoomNumber);
    public record CheckedOut(RoomNumber RoomNumber);
    public record Registered(GuestEmail Email);
    public record E5;
    public record E6;
    public class RoomAvailability;
    public class GuestHistory;

    private static EventModelSliceDescriptor declared(Func<EventModelSliceBuilder, EventModelSliceBuilder> decides)
    {
        var model = new EventModelBuilder();
        decides(model.Command<BookRoom>()).Emits<RoomBooked>().TaggedBy<RoomNumber>();
        return model.BuildSlices().Single();
    }

    private static BoundaryReadDescriptor roomRead(IReadOnlyList<TypeDescriptor>? derived = null, bool unknown = false)
        => new(BoundaryReadKind.Model, T<RoomAvailability>(), "roomNumber", "RoomNumber")
        {
            DerivedEventTypes = derived,
            DerivedEventTypesUnknown = unknown,
        };

    /// <summary>What Wolverine's derived source says about the same slice: the decider model, by the same tag.</summary>
    private static EventModelSliceDescriptor derivedSlice(params BoundaryReadDescriptor[] reads)
        => EventModelSliceDescriptor.Named(nameof(BookRoom)) with
        {
            CommandType = T<BookRoom>(),
            Reads = reads,
            Provenance = EventModelProvenance.Derived,
        };

    private static string[] render(BoundaryQueryDescriptor query)
        => query.Terms.Select(x => $"{x.Tag}: {string.Join(", ", x.EventTypes.Select(e => e.Name))}").ToArray();

    // ---- the declaration ----

    [Fact]
    public void of_narrows_the_read_by_tag_just_before_it()
    {
        var slice = declared(x => x
            .Decides<RoomAvailability>().ByTag<BookRoom, RoomNumber>(r => r.RoomNumber).Of<RoomAdded, RoomBooked, CheckedOut>());

        var read = slice.Reads.ShouldHaveSingleItem();
        read.Tag.ShouldBe("roomNumber");
        read.Member.ShouldBe("RoomNumber");
        read.EventTypes.ShouldBe([T<RoomAdded>(), T<RoomBooked>(), T<CheckedOut>()]);
        read.DerivedEventTypes.ShouldBeNull();
        read.DerivedEventTypesUnknown.ShouldBeFalse();
    }

    [Fact]
    public void every_typed_arity_narrows_and_calls_add_up_without_repeats()
    {
        declared(x => x.Decides<RoomAvailability>().ByTag<RoomNumber>().Of<RoomAdded>())
            .Reads.Single().EventTypes.Count.ShouldBe(1);
        declared(x => x.Decides<RoomAvailability>().ByTag<RoomNumber>().Of<RoomAdded, RoomBooked>())
            .Reads.Single().EventTypes.Count.ShouldBe(2);
        declared(x => x.Decides<RoomAvailability>().ByTag<RoomNumber>().Of<RoomAdded, RoomBooked, CheckedIn, CheckedOut>())
            .Reads.Single().EventTypes.Count.ShouldBe(4);
        declared(x => x.Decides<RoomAvailability>().ByTag<RoomNumber>().Of<RoomAdded, RoomBooked, CheckedIn, CheckedOut, E5>())
            .Reads.Single().EventTypes.Count.ShouldBe(5);

        var six = declared(x => x.Decides<RoomAvailability>().ByTag<RoomNumber>()
            .Of<RoomAdded, RoomBooked, CheckedIn, CheckedOut, E5, E6>()
            .Of<Registered>()
            .Of<RoomAdded>());

        six.Reads.Single().EventTypes.Select(x => x.Name)
            .ShouldBe(["RoomAdded", "RoomBooked", "CheckedIn", "CheckedOut", "E5", "E6", "Registered"]);
    }

    [Fact]
    public void of_by_name_narrows_a_declared_stub()
    {
        var model = new EventModelBuilder();
        model.Command("BookRoom")
            .Decides("RoomAvailability").ByTag("roomNumber", "RoomNumber").Of("RoomAdded", "RoomBooked", "CheckedOut")
            .Emits("RoomBooked").TaggedBy("roomNumber");

        var read = model.BuildSlices().Single().Reads.ShouldHaveSingleItem();
        read.EventTypes.Select(x => x.Name).ShouldBe(["RoomAdded", "RoomBooked", "CheckedOut"]);
        read.EventTypes.ShouldAllBe(x => x.AssemblyName == string.Empty);
    }

    [Fact]
    public void each_tag_of_a_model_takes_its_own_of()
    {
        var slice = declared(x => x
            .Decides<RoomAvailability>()
            .ByTag<BookRoom, RoomNumber>(r => r.RoomNumber).Of<RoomAdded, CheckedOut>()
            .ByTag<BookRoom, GuestEmail>(r => r.Email).Of<Registered>());

        slice.Reads.Select(x => $"{x.Tag}: {string.Join(", ", x.EventTypes.Select(e => e.Name))}")
            .ShouldBe(["roomNumber: RoomAdded, CheckedOut", "guestEmail: Registered"]);
    }

    [Fact]
    public void of_narrows_a_projection_read_too()
    {
        var slice = declared(x => x.Reads<GuestHistory>().By<BookRoom, GuestEmail>(r => r.Email).Of<Registered>());

        var read = slice.Reads.ShouldHaveSingleItem();
        read.Kind.ShouldBe(BoundaryReadKind.Projection);
        read.EventTypes.ShouldBe([T<Registered>()]);
    }

    [Fact]
    public void of_after_a_repeated_by_narrows_the_existing_read()
    {
        var slice = declared(x => x
            .Decides<RoomAvailability>().ByTag<RoomNumber>()
            .Decides<RoomAvailability>().ByTag<RoomNumber>().Of<RoomAdded>());

        slice.Reads.ShouldHaveSingleItem().EventTypes.ShouldBe([T<RoomAdded>()]);
    }

    [Fact]
    public void of_keeps_the_decider_hint_open_for_inferred()
    {
        var slice = declared(x => x.Decides<RoomAvailability>().ByTag<RoomNumber>().Of<RoomAdded>().Inferred());

        slice.IsInferred(EventModelRole.DeciderModel, T<RoomAvailability>()).ShouldBeTrue();
        slice.Reads.Single().EventTypes.ShouldBe([T<RoomAdded>()]);
    }

    [Fact]
    public void of_needs_a_read_by_tag_before_it()
    {
        Should.Throw<InvalidOperationException>(() => new EventModelBuilder().Command<BookRoom>().Of<RoomAdded>())
            .Message.ShouldContain("before any read by tag");

        // A read with no tag yet
        Should.Throw<InvalidOperationException>(() =>
            new EventModelBuilder().Command<BookRoom>().Decides<RoomAvailability>().Of<RoomAdded>());

        // A new read starts over, even of the same model
        Should.Throw<InvalidOperationException>(() =>
            new EventModelBuilder().Command<BookRoom>().Decides<RoomAvailability>().ByTag<RoomNumber>()
                .Reads<GuestHistory>().Of<RoomAdded>());
        Should.Throw<InvalidOperationException>(() =>
            new EventModelBuilder().Command<BookRoom>().Reads<GuestHistory>().By<GuestEmail>()
                .Decides<RoomAvailability>().Of<RoomAdded>());

        Should.Throw<ArgumentException>(() =>
            new EventModelBuilder().Command<BookRoom>().Decides<RoomAvailability>().ByTag<RoomNumber>().Of());
        Should.Throw<ArgumentException>(() =>
            new EventModelBuilder().Command<BookRoom>().Decides<RoomAvailability>().ByTag<RoomNumber>().Of(" "));
    }

    // ---- the boundary query ----

    [Fact]
    public void the_declared_narrowing_is_what_the_boundary_query_selects()
    {
        var model = new EventModelBuilder();
        model.Tag<RoomNumber>();
        model.Command("AddRoom").Emits<RoomAdded>().TaggedBy<RoomNumber>();
        model.Command("CheckIn").Emits<CheckedIn>().TaggedBy<RoomNumber>();
        model.Command<BookRoom>()
            .Decides<RoomAvailability>().ByTag<BookRoom, RoomNumber>(x => x.RoomNumber).Of<RoomAdded, RoomBooked, CheckedOut>()
            .Emits<RoomBooked>().TaggedBy<RoomNumber>();

        var descriptor = model.Build("Hotel") with
        {
            Aggregates =
            [
                new AggregateDescriptor(T<RoomAvailability>(), AggregateKind.WriteAggregate,
                    [T<RoomAdded>(), T<RoomBooked>(), T<CheckedIn>(), T<CheckedOut>()]),
            ],
        };

        var book = descriptor.Slices.Single(x => x.Name == nameof(BookRoom));

        // CheckedIn is folded and tagged by the room, but the declaration leaves it out of the boundary
        render(book.BoundaryQuery).ShouldBe(["roomNumber: RoomBooked, RoomAdded, CheckedOut"]);
        render(descriptor.BoundaryQueryFor(book)).ShouldBe(["roomNumber: RoomBooked, RoomAdded, CheckedOut"]);
    }

    [Fact]
    public void what_the_code_folds_joins_the_folded_events_of_an_undeclared_read()
    {
        var descriptor = new EventModelDescriptor("Hotel", [derivedSlice(roomRead([T<RoomAdded>(), T<CheckedOut>()]))]);
        var slice = descriptor.Slices.Single();

        descriptor.FoldedEventsOf(slice.Reads.Single()).ShouldBe([T<RoomAdded>(), T<CheckedOut>()]);
        render(descriptor.BoundaryQueryFor(slice)).ShouldBe(["roomNumber: RoomAdded, CheckedOut"]);

        // Unknown says nothing about what is folded
        descriptor.FoldedEventsOf(roomRead([T<RoomAdded>()], unknown: true)).ShouldBeEmpty();
    }

    // ---- the merge keeps both sides ----

    [Fact]
    public void the_merged_read_carries_the_declared_narrowing_and_what_the_code_reads()
    {
        var declaredSlice = declared(x => x
            .Decides<RoomAvailability>().ByTag<BookRoom, RoomNumber>(r => r.RoomNumber).Of<RoomAdded, RoomBooked, CheckedOut>());
        var derived = derivedSlice(roomRead([T<RoomAdded>(), T<RoomBooked>(), T<CheckedOut>()]));

        foreach (var merged in new[] { declaredSlice.Merge(derived), derived.Merge(declaredSlice) })
        {
            var read = merged.Reads.ShouldHaveSingleItem();
            read.EventTypes.ShouldBe([T<RoomAdded>(), T<RoomBooked>(), T<CheckedOut>()]);
            read.DerivedEventTypes.ShouldBe([T<RoomAdded>(), T<RoomBooked>(), T<CheckedOut>()]);
            merged.ProvenanceFor(EventModelRole.Reads).ShouldBe(EventModelProvenance.Derived);

            // The two agree: nothing to report
            merged.BoundaryDisagreements.ShouldBeEmpty();
            merged.Hotspots.ShouldBeEmpty();
        }
    }

    [Fact]
    public void an_unknown_derived_side_survives_the_merge()
    {
        var declaredSlice = declared(x => x.Decides<RoomAvailability>().ByTag<BookRoom, RoomNumber>(r => r.RoomNumber).Of<RoomAdded>());
        var merged = declaredSlice.Merge(derivedSlice(roomRead(unknown: true)));

        var read = merged.Reads.ShouldHaveSingleItem();
        read.EventTypes.ShouldBe([T<RoomAdded>()]);
        read.DerivedEventTypesUnknown.ShouldBeTrue();
        read.HasDerivedEventTypes.ShouldBeFalse();
        merged.BoundaryDisagreements.ShouldBeEmpty();
    }

    [Fact]
    public void derived_event_types_union_across_sources_on_one_rung()
    {
        var merged = derivedSlice(roomRead([T<RoomAdded>()])).Merge(derivedSlice(roomRead([T<CheckedOut>(), T<RoomAdded>()])));

        merged.Reads.ShouldHaveSingleItem().DerivedEventTypes.ShouldBe([T<RoomAdded>(), T<CheckedOut>()]);
    }

    // ---- the hotspot ----

    [Fact]
    public void the_code_reading_an_event_the_declaration_does_not_name_is_a_boundary_disagreement()
    {
        var merged = declared(x => x
                .Decides<RoomAvailability>().ByTag<BookRoom, RoomNumber>(r => r.RoomNumber).Of<RoomAdded, RoomBooked, CheckedOut>())
            .Merge(derivedSlice(roomRead([T<RoomAdded>(), T<RoomBooked>(), T<CheckedIn>(), T<CheckedOut>()])));

        var hotspot = merged.BoundaryDisagreements.ShouldHaveSingleItem();
        hotspot.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
        hotspot.Role.ShouldBe(EventModelRole.Reads);
        hotspot.BoundaryReadType.ShouldBe("RoomAvailability");
        hotspot.SliceName.ShouldBe(nameof(BookRoom));
        hotspot.WinningClaim.ShouldBe(new EventModelClaim(EventModelProvenance.Derived, "[RoomAdded, RoomBooked, CheckedIn, CheckedOut]"));
        hotspot.LosingClaim.ShouldBe(new EventModelClaim(EventModelProvenance.Declared, "[RoomAdded, RoomBooked, CheckedOut]"));
        hotspot.Text.ShouldBe(
            "Boundary of RoomAvailability by roomNumber: the code reads CheckedIn, which the declaration does not name. " +
            "Correct the .Of<…>() or the events the code folds");

        // Drawn like any other computed hotspot, and not stored: it goes when either side is corrected
        merged.Elements.ShouldContain(x => x.Kind == EventModelElementKind.Hotspot && x.Label == hotspot.Text);
        merged.Hotspots.ShouldBeEmpty();
    }

    [Fact]
    public void the_code_not_reading_an_event_the_declaration_names_is_a_boundary_disagreement()
    {
        var merged = declared(x => x
                .Decides<RoomAvailability>().ByTag<BookRoom, RoomNumber>(r => r.RoomNumber).Of<RoomAdded, RoomBooked, CheckedOut>())
            .Merge(derivedSlice(roomRead([T<RoomAdded>(), T<RoomBooked>(), T<Registered>()])));

        merged.BoundaryDisagreements.ShouldHaveSingleItem().Text.ShouldBe(
            "Boundary of RoomAvailability by roomNumber: the code reads Registered, which the declaration does not name; " +
            "the declaration names CheckedOut, which the code does not read. Correct the .Of<…>() or the events the code folds");
    }

    [Fact]
    public void declared_names_match_the_code_by_short_name()
    {
        var model = new EventModelBuilder();
        model.Command("BookRoom")
            .Decides("RoomAvailability").ByTag("roomNumber", "RoomNumber").Of("RoomAdded", "RoomBooked")
            .Emits("RoomBooked");
        var stubs = model.BuildSlices().Single();

        var derived = derivedSlice(new BoundaryReadDescriptor(BoundaryReadKind.Model, T<RoomAvailability>(), "roomNumber", "RoomNumber")
        {
            DerivedEventTypes = [T<RoomAdded>(), T<RoomBooked>()],
        });

        stubs.Merge(derived).BoundaryDisagreements.ShouldBeEmpty();
    }

    [Fact]
    public void no_hotspot_while_either_side_is_silent_or_unknown()
    {
        var narrowed = declared(x => x.Decides<RoomAvailability>().ByTag<BookRoom, RoomNumber>(r => r.RoomNumber).Of<RoomAdded>());
        var undeclared = declared(x => x.Decides<RoomAvailability>().ByTag<BookRoom, RoomNumber>(r => r.RoomNumber));
        var folds = derivedSlice(roomRead([T<RoomAdded>(), T<CheckedOut>()]));

        // The declaration names no events
        undeclared.Merge(folds).BoundaryDisagreements.ShouldBeEmpty();

        // No derived source named any
        narrowed.BoundaryDisagreements.ShouldBeEmpty();
        narrowed.Merge(derivedSlice(roomRead())).BoundaryDisagreements.ShouldBeEmpty();

        // The code folds through Evolve(object) or the whole batch
        narrowed.Merge(derivedSlice(roomRead([T<CheckedOut>()], unknown: true))).BoundaryDisagreements.ShouldBeEmpty();

        // The control: the same pair with a known derived side disagrees
        narrowed.Merge(folds).BoundaryDisagreements.ShouldHaveSingleItem();
    }

    [Fact]
    public void a_model_read_by_several_tags_is_compared_over_all_its_reads()
    {
        var declaredSlice = declared(x => x
            .Decides<RoomAvailability>()
            .ByTag<BookRoom, RoomNumber>(r => r.RoomNumber).Of<RoomAdded, CheckedOut>()
            .ByTag<BookRoom, GuestEmail>(r => r.Email).Of<Registered>());

        IReadOnlyList<TypeDescriptor> folds = [T<RoomAdded>(), T<CheckedOut>(), T<Registered>()];
        var derived = derivedSlice(
            roomRead(folds),
            new BoundaryReadDescriptor(BoundaryReadKind.Model, T<RoomAvailability>(), "guestEmail", "Email") { DerivedEventTypes = folds });

        // Per tag the code "reads" more than each Of names; over the model it reads exactly what is declared
        declaredSlice.Merge(derived).BoundaryDisagreements.ShouldBeEmpty();

        // Only one of the two tags narrowed: the declaration has not said what the model reads
        var partly = declared(x => x
            .Decides<RoomAvailability>()
            .ByTag<BookRoom, RoomNumber>(r => r.RoomNumber).Of<RoomAdded>()
            .ByTag<BookRoom, GuestEmail>(r => r.Email));
        partly.Merge(derived).BoundaryDisagreements.ShouldBeEmpty();

        // A difference names both tags
        var short1 = declared(x => x
            .Decides<RoomAvailability>()
            .ByTag<BookRoom, RoomNumber>(r => r.RoomNumber).Of<RoomAdded>()
            .ByTag<BookRoom, GuestEmail>(r => r.Email).Of<Registered>());
        short1.Merge(derived).BoundaryDisagreements.ShouldHaveSingleItem().Text
            .ShouldStartWith("Boundary of RoomAvailability by roomNumber, guestEmail: the code reads CheckedOut");
    }

    [Fact]
    public void the_hotspot_factory_defaults_its_text_to_the_two_claims()
    {
        var hotspot = HotspotDescriptor.BoundaryDisagreement("RoomAvailability",
            new EventModelClaim(EventModelProvenance.Derived, "[RoomAdded, CheckedIn]"),
            new EventModelClaim(EventModelProvenance.Declared, "[RoomAdded]"));

        hotspot.Text.ShouldBe("Boundary of RoomAvailability: Derived claims [RoomAdded, CheckedIn]; Declared claims [RoomAdded]");
        hotspot.Role.ShouldBe(EventModelRole.Reads);
        hotspot.BoundaryReadType.ShouldBe("RoomAvailability");
        hotspot.ShouldNotBe(hotspot with { BoundaryReadType = "Other" });

        Should.Throw<ArgumentException>(() => HotspotDescriptor.BoundaryDisagreement(" ",
            new EventModelClaim(EventModelProvenance.Derived, "[]"), new EventModelClaim(EventModelProvenance.Declared, "[]")));
    }

    // ---- the one-line form describe-event-model prints ----

    [Fact]
    public void a_read_renders_its_narrowing()
    {
        var read = new BoundaryReadDescriptor(BoundaryReadKind.Model, T<RoomAvailability>(), "roomNumber", "RoomNumber");

        read.ToString().ShouldBe("RoomAvailability (model) by roomNumber from RoomNumber");
        (read with { EventTypes = [T<RoomAdded>(), T<RoomBooked>(), T<CheckedOut>()] }).ToString()
            .ShouldBe("RoomAvailability (model) reads [RoomAdded, RoomBooked, CheckedOut] by roomNumber from RoomNumber");
        (read with { Member = null, DerivedEventTypes = [T<RoomAdded>(), T<RoomBooked>()] }).ToString()
            .ShouldBe("RoomAvailability (model) folds [RoomAdded, RoomBooked] by roomNumber");
        (read with { DerivedEventTypes = [T<RoomAdded>()], DerivedEventTypesUnknown = true }).ToString()
            .ShouldBe("RoomAvailability (model) by roomNumber from RoomNumber");
    }

    // ---- equality and the wire ----

    [Fact]
    public void the_derived_side_is_part_of_the_reads_value()
    {
        var plain = roomRead();
        plain.DerivedEventTypes.ShouldBeNull();

        var known = roomRead([T<RoomAdded>()]);
        known.ShouldNotBe(plain);
        known.ShouldBe(roomRead(new List<TypeDescriptor> { T<RoomAdded>() }));
        known.GetHashCode().ShouldBe(roomRead([T<RoomAdded>()]).GetHashCode());

        // Known-empty is an answer; null is no answer
        roomRead([]).ShouldNotBe(plain);
        roomRead(unknown: true).ShouldNotBe(plain);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void both_sides_round_trip(bool critterWatchWire)
    {
        var options = critterWatchWire ? CritterWatchWire : new JsonSerializerOptions();
        var read = roomRead([T<RoomAdded>(), T<CheckedOut>()]) with { EventTypes = [T<RoomAdded>()] };
        var unknown = roomRead(unknown: true);

        JsonSerializer.Deserialize<BoundaryReadDescriptor>(JsonSerializer.Serialize(read, options), options).ShouldBe(read);
        JsonSerializer.Deserialize<BoundaryReadDescriptor>(JsonSerializer.Serialize(unknown, options), options).ShouldBe(unknown);

        var json = JsonSerializer.Serialize(read, options);
        json.ShouldContain(critterWatchWire ? "\"derivedEventTypes\":[" : "\"DerivedEventTypes\":[");
        json.ShouldNotContain("HasDerivedEventTypes", Case.Insensitive);
    }

    [Fact]
    public void a_read_with_no_derived_side_goes_on_the_wire_as_before()
    {
        var json = JsonSerializer.Serialize(roomRead(), CritterWatchWire);

        json.ShouldNotContain("derivedEventTypes");
        json.ShouldNotContain("derivedEventTypesUnknown");

        // And a payload written before jasperfx#1445 reads as "no derived side"
        const string old = """{"kind":"model","type":{"name":"RoomAvailability"},"tag":"roomNumber","member":"RoomNumber","eventTypes":[{"name":"RoomAdded"}]}""";
        var back = JsonSerializer.Deserialize<BoundaryReadDescriptor>(old, CritterWatchWire)!;
        back.DerivedEventTypes.ShouldBeNull();
        back.DerivedEventTypesUnknown.ShouldBeFalse();
        back.EventTypes.Select(x => x.Name).ShouldBe(["RoomAdded"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void a_merged_model_round_trips_and_the_disagreement_is_recomputed(bool critterWatchWire)
    {
        var options = critterWatchWire ? CritterWatchWire : new JsonSerializerOptions();
        var merged = declared(x => x
                .Decides<RoomAvailability>().ByTag<BookRoom, RoomNumber>(r => r.RoomNumber).Of<RoomAdded>())
            .Merge(derivedSlice(roomRead([T<RoomAdded>(), T<CheckedIn>()])));
        var model = new EventModelDescriptor("Hotel", [merged]);

        var json = JsonSerializer.Serialize(model, options);
        json.ShouldContain(critterWatchWire ? "\"boundaryReadType\":\"RoomAvailability\"" : "\"BoundaryReadType\":\"RoomAvailability\"");

        var back = JsonSerializer.Deserialize<EventModelDescriptor>(json, options)!.Slices.Single();
        back.Reads.ShouldBe(merged.Reads);
        back.BoundaryDisagreements.ShouldBe(merged.BoundaryDisagreements);
    }

    [Fact]
    public void a_hotspot_without_a_boundary_read_type_goes_on_the_wire_as_before()
    {
        JsonSerializer.Serialize(HotspotDescriptor.Prose("x"), CritterWatchWire).ShouldNotContain("boundaryReadType");
    }
}
