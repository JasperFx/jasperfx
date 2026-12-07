using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Labels;

/// <summary>
/// Event Model labels through a merge. A label survives a merge with a source that has none, on any rung and in
/// either order: for types, for the fields of a shape, and so for slice headers. Two different labels for one type
/// or field are a disagreement, and the loser is recorded as a <see cref="HotspotOrigin.SourceDisagreement"/>. A real
/// type's label comes from its attribute in every source, so the first label in the label order wins whatever the
/// rungs, and the hotspot sits on the slices that hold the type. A label declared by name, and a field's label, keep
/// the declared rule: a declared label wins, otherwise the higher rung, otherwise the first.
/// </summary>
public class LabelMergeTests
{
    [EventModelLabel("Schaden melden")]
    public record ReportClaim(Guid ClaimId);

    [EventModelLabel("Schaden gemeldet")]
    public record ClaimReported(Guid ClaimId);

    [EventModelLabel("Schadenfall")]
    public class Claim;

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    // The same type as a source that knows no labels sends it: an older producer, or a payload from elsewhere
    private static TypeDescriptor Bare<TType>() => T<TType>() with { Label = null };

    public static TheoryData<EventModelProvenance, EventModelProvenance> RungPairs()
    {
        var pairs = new TheoryData<EventModelProvenance, EventModelProvenance>();
        foreach (var labelled in Enum.GetValues<EventModelProvenance>())
        foreach (var unlabelled in Enum.GetValues<EventModelProvenance>())
        {
            pairs.Add(labelled, unlabelled);
        }

        return pairs;
    }

    private static EventModelSliceDescriptor reportClaim(EventModelProvenance rung, bool labelled) =>
        EventModelSliceDescriptor.Named("ReportClaim") with
        {
            Pattern = SlicePattern.Command,
            CommandType = labelled ? T<ReportClaim>() : Bare<ReportClaim>(),
            AggregateTypes = [labelled ? T<Claim>() : Bare<Claim>()],
            EmittedEvents = [labelled ? T<ClaimReported>() : Bare<ClaimReported>()],
            Provenance = rung,
        };

    private static void shouldBeLabelled(EventModelSliceDescriptor slice)
    {
        slice.CommandType!.Label.ShouldBe("Schaden melden");
        slice.AggregateTypes.Single().Label.ShouldBe("Schadenfall");
        slice.EmittedEvents.Single().Label.ShouldBe("Schaden gemeldet");
        slice.Label.ShouldBe("Schaden melden");
        slice.Elements.Single(x => x.Kind == EventModelElementKind.Event).Label.ShouldBe("Schaden gemeldet");
    }

    // ---- survival ------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(RungPairs))]
    public void a_slice_merge_keeps_the_labels_of_either_side(EventModelProvenance labelledRung, EventModelProvenance unlabelledRung)
    {
        var labelled = reportClaim(labelledRung, labelled: true);
        var unlabelled = reportClaim(unlabelledRung, labelled: false);

        shouldBeLabelled(labelled.Merge(unlabelled));
        shouldBeLabelled(unlabelled.Merge(labelled));
    }

    [Theory]
    [MemberData(nameof(RungPairs))]
    public void a_model_merge_keeps_the_labels_of_either_side(EventModelProvenance labelledRung, EventModelProvenance unlabelledRung)
    {
        var labelled = new EventModelDescriptor("Claims", [reportClaim(labelledRung, labelled: true)]);
        var unlabelled = new EventModelDescriptor("Claims", [reportClaim(unlabelledRung, labelled: false)]);

        foreach (var merged in new[]
                 {
                     EventModelDescriptor.Merge("Claims", [labelled, unlabelled]),
                     EventModelDescriptor.Merge("Claims", [unlabelled, labelled]),
                 })
        {
            shouldBeLabelled(merged.Slices.Single());
            merged.Hotspots.ShouldBeEmpty();
        }
    }

    private static TypeShapeDescriptor shape(EventModelProvenance rung, bool labelled) =>
        new(labelled ? T<ClaimReported>() : Bare<ClaimReported>(),
        [
            new FieldDescriptor("ClaimId", T<Guid>()) { Identity = true, Label = labelled ? "Schadennummer" : null },
        ])
        {
            Provenance = rung,
        };

    [Theory]
    [MemberData(nameof(RungPairs))]
    public void a_shape_merge_keeps_the_type_and_field_labels_of_either_side(EventModelProvenance labelledRung, EventModelProvenance unlabelledRung)
    {
        var labelled = shape(labelledRung, labelled: true);
        var unlabelled = shape(unlabelledRung, labelled: false);

        foreach (var merged in new[] { labelled.Merge(unlabelled), unlabelled.Merge(labelled) })
        {
            merged.Type.Label.ShouldBe("Schaden gemeldet");
            merged.Fields.Single().Label.ShouldBe("Schadennummer");
        }

        foreach (var model in new[]
                 {
                     EventModelDescriptor.Merge("Claims", [new EventModelDescriptor("Claims", []) { Shapes = [labelled] }, new EventModelDescriptor("Claims", []) { Shapes = [unlabelled] }]),
                     EventModelDescriptor.Merge("Claims", [new EventModelDescriptor("Claims", []) { Shapes = [unlabelled] }, new EventModelDescriptor("Claims", []) { Shapes = [labelled] }]),
                 })
        {
            model.Shapes.Single().Fields.Single().Label.ShouldBe("Schadennummer");
            model.Hotspots.ShouldBeEmpty();
        }
    }

    [Fact]
    public void the_same_label_from_both_sides_is_no_disagreement()
    {
        var merged = EventModelDescriptor.Merge("Claims",
        [
            new EventModelDescriptor("Claims", [reportClaim(EventModelProvenance.Declared, labelled: true)]) { Shapes = [shape(EventModelProvenance.Declared, labelled: true)] },
            new EventModelDescriptor("Claims", [reportClaim(EventModelProvenance.Derived, labelled: true)]) { Shapes = [shape(EventModelProvenance.Derived, labelled: true)] },
        ]);

        merged.Hotspots.ShouldBeEmpty();
        merged.Slices.Single().Hotspots.ShouldBeEmpty();
    }

    // ---- two different labels ------------------------------------------------------------------

    private static EventModelDescriptor claimReportedAs(string label, EventModelProvenance rung, Uri? origin = null) =>
        new("Claims",
        [
            EventModelSliceDescriptor.Named("ReportClaim") with
            {
                CommandType = T<ReportClaim>(),
                EmittedEvents = [T<ClaimReported>() with { Label = label }],
                Provenance = rung,
                Origin = origin,
            },
        ]);

    private static HotspotDescriptor labelHotspotOn(EventModelSliceDescriptor slice) =>
        slice.Hotspots.Where(x => x.Text.StartsWith("Label of")).ShouldHaveSingleItem();

    // Every source reads a real type's label from the same attribute, so two different labels mean that one source
    // is out of date. Its rung says nothing about which, so the first label in the label order wins.
    [Theory]
    [MemberData(nameof(RungPairs))]
    public void two_labels_for_a_real_type_keep_the_first_whatever_the_rungs(EventModelProvenance firstRung, EventModelProvenance secondRung)
    {
        var merged = EventModelDescriptor.Merge("Claims",
        [
            claimReportedAs("Schaden gemeldet", firstRung),
            claimReportedAs("Schadenmeldung", secondRung),
        ]);

        var slice = merged.Slices.Single();
        slice.EmittedEvents.Single().Label.ShouldBe("Schaden gemeldet");
        slice.Elements.Single(x => x.Kind == EventModelElementKind.Event).Label.ShouldBe("Schaden gemeldet");

        var hotspot = labelHotspotOn(slice);
        hotspot.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
        // About the type wherever it appears, not about one role
        hotspot.Role.ShouldBeNull();
        hotspot.WinningClaim!.Provenance.ShouldBe(firstRung);
        hotspot.WinningClaim.Value.ShouldBe("\"Schaden gemeldet\"");
        hotspot.LosingClaim!.Provenance.ShouldBe(secondRung);
        hotspot.LosingClaim.Value.ShouldBe("\"Schadenmeldung\"");
        merged.Hotspots.ShouldNotContain(x => x.Text.StartsWith("Label of"));
    }

    [Fact]
    public void the_text_of_a_label_disagreement_names_the_type_and_both_labels()
    {
        var declaredFirst = EventModelDescriptor.Merge("Claims",
        [
            claimReportedAs("Schaden gemeldet", EventModelProvenance.Declared),
            claimReportedAs("Schadenmeldung", EventModelProvenance.Derived),
        ]);
        var sameRung = EventModelDescriptor.Merge("Claims",
        [
            claimReportedAs("Schaden gemeldet", EventModelProvenance.Derived),
            claimReportedAs("Schadenmeldung", EventModelProvenance.Derived),
        ]);

        labelHotspotOn(declaredFirst.Slices.Single()).Text
            .ShouldBe("Label of ClaimReported: Declared claims \"Schaden gemeldet\"; Derived claims \"Schadenmeldung\"");
        labelHotspotOn(sameRung.Slices.Single()).Text
            .ShouldBe("Label of ClaimReported: two Derived sources disagree — kept \"Schaden gemeldet\", dropped \"Schadenmeldung\"");
    }

    private static EventModelSliceDescriptor summaryOf(string label, EventModelProvenance? rung = null) =>
        EventModelSliceDescriptor.Named("ClaimSummary") with
        {
            ConsumedEvents = [T<ClaimReported>() with { Label = label }],
            ReadModelTypes = [T<Claim>()],
            Provenance = rung,
        };

    // A console that knows which source it heard from last passes the newest first: the newest label wins, and the
    // slices still come in the merge order, so the canvas doesn't reorder when another source pushes
    [Fact]
    public void a_label_order_decides_the_label_and_leaves_the_slice_order_alone()
    {
        // The older source is unstamped, as Bobcat's spec half is; the newer one derived its label from the code
        var older = new EventModelDescriptor("Claims",
        [
            EventModelSliceDescriptor.Named("ReportClaim") with
            {
                CommandType = T<ReportClaim>(), EmittedEvents = [T<ClaimReported>() with { Label = "Schaden gemeldet" }],
            },
            summaryOf("Schaden gemeldet"),
        ]);
        var newer = new EventModelDescriptor("Claims", [summaryOf("Schadenmeldung", EventModelProvenance.Derived)]);

        var merged = EventModelDescriptor.MergeWithLabelOrder("Claims", [older, newer], [newer, older]);

        merged.Slices.Select(x => x.Name).ShouldBe(EventModelDescriptor.Merge("Claims", [older, newer]).Slices.Select(x => x.Name));
        merged.Slices.Single(x => x.Name == "ReportClaim").EmittedEvents.Single().Label.ShouldBe("Schadenmeldung");
        merged.Slices.Single(x => x.Name == "ClaimSummary").ConsumedEvents.Single().Label.ShouldBe("Schadenmeldung");
        labelHotspotOn(merged.Slices.Single(x => x.Name == "ReportClaim")).WinningClaim!.Value.ShouldBe("\"Schadenmeldung\"");
    }

    [Fact]
    public void a_source_the_label_order_leaves_out_still_lends_its_labels_after_the_others()
    {
        // Declared, so the rung alone would let it win
        var reporting = claimReportedAs("Schaden gemeldet", EventModelProvenance.Declared);
        var summary = new EventModelDescriptor("Claims", [summaryOf("Schadenmeldung", EventModelProvenance.Derived)]);

        var merged = EventModelDescriptor.MergeWithLabelOrder("Claims", [reporting, summary], [summary]);

        var slice = merged.Slices.Single(x => x.Name == "ReportClaim");
        // Only the left-out source labels the command, and it still does
        slice.CommandType!.Label.ShouldBe("Schaden melden");
        // The one source in the label order comes first
        slice.EmittedEvents.Single().Label.ShouldBe("Schadenmeldung");
    }

    // A declaration by name carries no attribute: its label is somebody's choice, so it keeps the declared rule
    [Fact]
    public void a_label_declared_by_name_still_wins_over_a_derived_one_in_either_order()
    {
        var declared = new EventModelDescriptor("Claims",
        [
            EventModelSliceDescriptor.Named("ClaimSummary") with
            {
                ConsumedEvents = [new TypeDescriptor("ClaimReported", "ClaimReported", "") { Label = "Schaden gemeldet" }],
            },
        ]);
        var derived = claimReportedAs("Schadenmeldung", EventModelProvenance.Derived);

        foreach (var merged in new[]
                 {
                     EventModelDescriptor.Merge("Claims", [declared, derived]),
                     EventModelDescriptor.Merge("Claims", [derived, declared]),
                 })
        {
            merged.Slices.Single(x => x.Name == "ReportClaim").EmittedEvents.Single().Label.ShouldBe("Schaden gemeldet");
        }
    }

    // ---- where a type's label disagreement goes ------------------------------------------------

    [Fact]
    public void a_type_label_disagreement_sits_on_every_slice_that_holds_the_type()
    {
        var first = new EventModelDescriptor("Claims",
        [
            EventModelSliceDescriptor.Named("ReportClaim") with
            {
                CommandType = T<ReportClaim>(), EmittedEvents = [T<ClaimReported>()], Provenance = EventModelProvenance.Derived,
            },
            summaryOf("Schaden gemeldet", EventModelProvenance.Derived),
            EventModelSliceDescriptor.Named("ClaimFile") with { ReadModelTypes = [T<Claim>()], Provenance = EventModelProvenance.Derived },
        ]);
        var second = new EventModelDescriptor("Claims", [summaryOf("Schadenmeldung")]);

        var merged = EventModelDescriptor.Merge("Claims", [first, second]);

        labelHotspotOn(merged.Slices.Single(x => x.Name == "ReportClaim")).Text.ShouldStartWith("Label of ClaimReported:");
        labelHotspotOn(merged.Slices.Single(x => x.Name == "ClaimSummary")).Text.ShouldStartWith("Label of ClaimReported:");
        merged.Slices.Single(x => x.Name == "ClaimFile").Hotspots.ShouldNotContain(x => x.Text.StartsWith("Label of"));
        merged.Hotspots.ShouldNotContain(x => x.Text.StartsWith("Label of"));
    }

    // A source can hold one type at several rungs (a derived slice beside an unstamped shape): still one conflict
    [Fact]
    public void one_disagreement_per_type_and_pair_of_labels_however_many_copies_the_source_holds()
    {
        // The losing source holds the type twice
        var older = claimReportedAs("Schaden gemeldet", EventModelProvenance.Derived) with
        {
            Shapes = [new TypeShapeDescriptor(T<ClaimReported>() with { Label = "Schaden gemeldet" }, [])],
        };
        var newer = claimReportedAs("Schadenmeldung", EventModelProvenance.Declared);

        var merged = EventModelDescriptor.MergeWithLabelOrder("Claims", [older, newer], [newer, older]);

        merged.Slices.Single().EmittedEvents.Single().Label.ShouldBe("Schadenmeldung");
        labelHotspotOn(merged.Slices.Single()).WinningClaim!.Value.ShouldBe("\"Schadenmeldung\"");
        merged.Hotspots.ShouldNotContain(x => x.Text.StartsWith("Label of"));
    }

    [Fact]
    public void a_label_disagreement_about_a_type_no_slice_holds_stays_on_the_model()
    {
        static EventModelDescriptor shapeOnly(string label, EventModelProvenance rung) =>
            new("Claims", [])
            {
                Shapes = [new TypeShapeDescriptor(T<ClaimReported>() with { Label = label }, []) { Provenance = rung }],
            };

        var merged = EventModelDescriptor.Merge("Claims",
            [shapeOnly("Schaden gemeldet", EventModelProvenance.Derived), shapeOnly("Schadenmeldung", EventModelProvenance.Derived)]);

        merged.Shapes.Single().Type.Label.ShouldBe("Schaden gemeldet");
        merged.Hotspots.Where(x => x.Text.StartsWith("Label of ClaimReported:")).ShouldHaveSingleItem();
    }

    private static EventModelDescriptor fieldLabelled(string label, EventModelProvenance rung) =>
        new("Claims", [])
        {
            Shapes =
            [
                new TypeShapeDescriptor(T<ClaimReported>(), [new FieldDescriptor("ClaimId", T<Guid>()) { Label = label }])
                {
                    Provenance = rung,
                },
            ],
        };

    [Fact]
    public void a_declared_field_label_wins_over_a_different_derived_one_in_either_order()
    {
        var declared = fieldLabelled("Schadennummer", EventModelProvenance.Declared);
        var derived = fieldLabelled("Schaden-Nr.", EventModelProvenance.Derived);

        foreach (var merged in new[]
                 {
                     EventModelDescriptor.Merge("Claims", [declared, derived]),
                     EventModelDescriptor.Merge("Claims", [derived, declared]),
                 })
        {
            var shape = merged.Shapes.Single();
            shape.Provenance.ShouldBe(EventModelProvenance.Derived);
            shape.Fields.Single().Label.ShouldBe("Schadennummer");

            var hotspot = merged.Hotspots.ShouldHaveSingleItem();
            hotspot.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
            hotspot.Role.ShouldBe(EventModelRole.Fields);
            hotspot.WinningClaim.ShouldBe(new EventModelClaim(EventModelProvenance.Declared, "\"Schadennummer\""));
            hotspot.LosingClaim.ShouldBe(new EventModelClaim(EventModelProvenance.Derived, "\"Schaden-Nr.\""));
            hotspot.Text.ShouldBe("Label of ClaimReported.ClaimId: Declared claims \"Schadennummer\"; Derived claims \"Schaden-Nr.\"");
        }
    }

    [Fact]
    public void two_field_labels_on_one_rung_keep_the_first()
    {
        var merged = fieldLabelled("Schadennummer", EventModelProvenance.Declared)
            .Shapes.Single()
            .Merge(fieldLabelled("Schaden-Nr.", EventModelProvenance.Declared).Shapes.Single());

        merged.Fields.Single().Label.ShouldBe("Schadennummer");
    }
}
