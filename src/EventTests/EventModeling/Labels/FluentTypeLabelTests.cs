using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Labels;

/// <summary>
/// jasperfx#1368. A model declared in code labels a type fluently, for a type that can't carry the attribute:
/// <c>model.Label&lt;ClaimReported&gt;("Schaden gemeldet")</c>. Across sources it settles as the attribute's label does.
/// </summary>
public class FluentTypeLabelTests
{
    public record ReportClaim;

    public record ClaimReported;

    public class Claim;

    // Labelled in code too, to weigh a fluent label against the attribute
    [EventModelLabel("Schaden geschlossen")]
    public record ClaimClosed;

    public record CloseClaim;

    public class ClaimLabels : EventModelDefinition
    {
        public override void Configure(EventModelBuilder model)
        {
            model.Aggregate<Claim>();
            model.Command<ReportClaim>().Against<Claim>().Emits<ClaimReported>();

            // For types that can't carry [EventModelLabel]: generated, or owned by another project
            model.Label<ClaimReported>("Schaden gemeldet");
            model.Label<Claim>("Schadenfall");
        }
    }

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static EventModelDescriptor build(Action<EventModelBuilder> configure)
    {
        var model = new EventModelBuilder();
        configure(model);
        return model.Build("Claims");
    }

    private static IEnumerable<TypeDescriptor> copiesOf<TType>(EventModelDescriptor model)
    {
        var slices = model.Slices.SelectMany(x => new[] { x.CommandType, x.StartsStream }
            .Concat(x.EmittedEvents).Concat(x.AggregateTypes).Concat(x.EmittedEventStreams.SelectMany(s => new[] { s.Event, s.Aggregate })));
        var aggregates = model.Aggregates.Select(x => (TypeDescriptor?)x.Type);
        var shapes = model.Shapes.Select(x => (TypeDescriptor?)x.Type);

        return slices.Concat(aggregates).Concat(shapes).OfType<TypeDescriptor>()
            .Where(x => x.FullName == typeof(TType).FullName);
    }

    [Fact]
    public void every_copy_of_a_labelled_type_in_the_declared_model_carries_the_label()
    {
        var model = build(x => new ClaimLabels().Configure(x));

        var reported = copiesOf<ClaimReported>(model).ToList();
        reported.ShouldNotBeEmpty();
        reported.ShouldAllBe(x => x.Label == "Schaden gemeldet");

        var claims = copiesOf<Claim>(model).ToList();
        claims.Count.ShouldBeGreaterThan(1);
        claims.ShouldAllBe(x => x.Label == "Schadenfall");

        copiesOf<ReportClaim>(model).ShouldAllBe(x => x.Label == null);
    }

    [Fact]
    public void a_label_declared_before_the_slices_that_hold_the_type_reaches_them_too()
    {
        var model = build(x =>
        {
            x.Label<ClaimReported>("Schaden gemeldet");
            x.Command<ReportClaim>().Emits<ClaimReported>();
        });

        model.Slices.Single().EmittedEvents.Single().Label.ShouldBe("Schaden gemeldet");
        model.Slices.Single().Elements.Single(x => x.Kind == EventModelElementKind.Event).Label.ShouldBe("Schaden gemeldet");
    }

    [Fact]
    public void build_slices_carries_the_label_as_well()
    {
        var builder = new EventModelBuilder();
        builder.Command<ReportClaim>().Emits<ClaimReported>();
        builder.Label<ClaimReported>("Schaden gemeldet");

        builder.BuildSlices().Single().EmittedEvents.Single().Label.ShouldBe("Schaden gemeldet");
    }

    [Fact]
    public void the_label_is_trimmed_and_the_last_call_for_a_type_wins()
    {
        var model = build(x =>
        {
            x.Command<ReportClaim>().Emits<ClaimReported>();
            x.Label<ClaimReported>("Schadenmeldung");
            x.Label<ClaimReported>("  Schaden gemeldet  ");
        });

        model.Slices.Single().EmittedEvents.Single().Label.ShouldBe("Schaden gemeldet");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void a_fluent_label_needs_text(string label)
    {
        var model = new EventModelBuilder();

        Should.Throw<ArgumentException>(() => model.Label<ClaimReported>(label));
        Should.Throw<ArgumentException>(() => model.Label<ClaimReported>(null!));
        Should.Throw<ArgumentException>(() => model.Label("ClaimReported", label));
    }

    [Fact]
    public void a_model_without_fluent_labels_builds_as_before()
    {
        var model = build(x => x.Command<ReportClaim>().Emits<ClaimReported>());

        model.Shapes.ShouldBeEmpty();
        model.Slices.Single().EmittedEvents.Single().Label.ShouldBeNull();
    }

    // ---- a labelled type the declared model holds nowhere else -----------------------------------------------

    [Fact]
    public void a_labelled_type_held_nowhere_else_is_carried_on_a_bare_shape()
    {
        var model = build(x => x.Label<ClaimReported>("Schaden gemeldet"));

        var shape = model.Shapes.ShouldHaveSingleItem();
        shape.Type.FullName.ShouldBe(typeof(ClaimReported).FullName);
        shape.Type.Label.ShouldBe("Schaden gemeldet");
        shape.Fields.ShouldBeEmpty();
    }

    [Fact]
    public void a_labelled_type_already_on_a_shape_gets_no_second_one()
    {
        var model = build(x =>
        {
            x.Shape<ClaimReported>().Field("ClaimId").OfType<Guid>();
            x.Label<ClaimReported>("Schaden gemeldet");
        });

        var shape = model.Shapes.ShouldHaveSingleItem();
        shape.Type.Label.ShouldBe("Schaden gemeldet");
        shape.Fields.ShouldHaveSingleItem();
    }

    [Fact]
    public void a_label_from_a_labels_only_definition_reaches_the_cards_of_another_source()
    {
        // The slices come from code (Wolverine, say); the definition only names the type in the domain's language
        var labels = build(x => x.Label<ClaimReported>("Schaden gemeldet"));
        var derived = new EventModelDescriptor("Claims",
        [
            EventModelSliceDescriptor.Named("ReportClaim") with
            {
                CommandType = T<ReportClaim>(),
                EmittedEvents = [T<ClaimReported>()],
                Provenance = EventModelProvenance.Derived,
            },
        ]);

        var merged = EventModelDescriptor.Merge("Claims", [derived, labels]);

        merged.Slices.Single().EmittedEvents.Single().Label.ShouldBe("Schaden gemeldet");
        merged.Hotspots.ShouldNotContain(x => x.Text.StartsWith("Label of"));
    }

    // ---- settling with the attribute ------------------------------------------------------------------------

    private static EventModelDescriptor derivedClosing() => new("Claims",
    [
        EventModelSliceDescriptor.Named("CloseClaim") with
        {
            CommandType = T<CloseClaim>(),
            EmittedEvents = [T<ClaimClosed>()], // "Schaden geschlossen", from the attribute
            Provenance = EventModelProvenance.Derived,
        },
    ]);

    [Fact]
    public void in_the_declared_model_the_fluent_label_replaces_the_attributes()
    {
        var model = build(x =>
        {
            x.Command<CloseClaim>().Emits<ClaimClosed>();
            x.Label<ClaimClosed>("Schadenfall abgeschlossen");
        });

        T<ClaimClosed>().Label.ShouldBe("Schaden geschlossen");
        model.Slices.Single().EmittedEvents.Single().Label.ShouldBe("Schadenfall abgeschlossen");
    }

    [Fact]
    public void against_the_attribute_from_another_source_the_first_label_in_the_label_order_wins()
    {
        var declared = build(x =>
        {
            x.Command<CloseClaim>().Emits<ClaimClosed>();
            x.Label<ClaimClosed>("Schadenfall abgeschlossen");
        });
        var derived = derivedClosing();

        var declaredFirst = EventModelDescriptor.MergeWithLabelOrder("Claims", [derived, declared], [declared, derived]);
        var derivedFirst = EventModelDescriptor.MergeWithLabelOrder("Claims", [derived, declared], [derived, declared]);

        declaredFirst.Slices.Single().EmittedEvents.Single().Label.ShouldBe("Schadenfall abgeschlossen");
        derivedFirst.Slices.Single().EmittedEvents.Single().Label.ShouldBe("Schaden geschlossen");

        // Whichever wins, the other is a disagreement, the same as two attributes from two builds would be
        foreach (var (merged, winner, loser) in new[]
                 {
                     (declaredFirst, "Schadenfall abgeschlossen", "Schaden geschlossen"),
                     (derivedFirst, "Schaden geschlossen", "Schadenfall abgeschlossen"),
                 })
        {
            var hotspot = merged.Slices.Single().Hotspots.Where(x => x.Text.StartsWith("Label of ClaimClosed")).ShouldHaveSingleItem();
            hotspot.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
            hotspot.WinningClaim!.Value.ShouldBe(quoted(winner));
            hotspot.LosingClaim!.Value.ShouldBe(quoted(loser));
        }
    }

    [Fact]
    public void a_fluent_label_settles_by_label_order_whatever_the_rungs()
    {
        // A real type's label is weighed by order, never by rung: the derived source first keeps its label even
        // though the fluent one is declared
        var declared = build(x =>
        {
            x.Command<CloseClaim>().Emits<ClaimClosed>();
            x.Label<ClaimClosed>("Schadenfall abgeschlossen");
        });

        var merged = EventModelDescriptor.Merge("Claims", [derivedClosing(), declared]);

        merged.Slices.Single().EmittedEvents.Single().Label.ShouldBe("Schaden geschlossen");
    }

    // ---- by name --------------------------------------------------------------------------------------------

    [Fact]
    public void a_label_by_name_goes_on_the_declarations_of_that_name()
    {
        var model = build(x =>
        {
            x.Command("ReportClaim").Emits("ClaimReported");
            x.Label("ClaimReported", "Schaden gemeldet");
        });

        var slice = model.Slices.Single();
        slice.EmittedEvents.Single().Label.ShouldBe("Schaden gemeldet");
        slice.CommandType!.Label.ShouldBeNull();
    }

    [Fact]
    public void a_label_by_name_wins_over_the_attribute_once_the_code_exists()
    {
        // Declared by name, the label is somebody's choice and wins by rung, as any label declared by name does
        var declared = build(x =>
        {
            x.Command("CloseClaim").Emits("ClaimClosed");
            x.Label("ClaimClosed", "Schadenfall abgeschlossen");
        });

        var merged = EventModelDescriptor.Merge("Claims", [derivedClosing(), declared]);

        merged.Slices.Single().EmittedEvents.Single().Label.ShouldBe("Schadenfall abgeschlossen");
    }

    [Fact]
    public void a_label_for_the_real_type_leaves_a_declaration_of_its_name_to_the_merge()
    {
        var model = build(x =>
        {
            x.Command("ReportClaim").Emits("ClaimReported");
            x.Label<ClaimReported>("Schaden gemeldet");
        });

        // In the declared model alone the declaration keeps no label; the bare shape carries the real type's
        model.Slices.Single().EmittedEvents.Single().Label.ShouldBeNull();
        model.Shapes.ShouldHaveSingleItem().Type.Label.ShouldBe("Schaden gemeldet");

        // Merged, the declaration meets the one real type of its name and shows its label
        var merged = EventModelDescriptor.Merge("Claims", [model]);
        merged.Slices.Single().EmittedEvents.Single().Label.ShouldBe("Schaden gemeldet");
    }

    private static string quoted(string label) => $"\"{label}\"";
}
