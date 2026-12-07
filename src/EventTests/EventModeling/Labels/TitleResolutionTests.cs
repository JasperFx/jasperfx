using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Labels;

/// <summary>
/// jasperfx#1370: an import of a board written in the domain's language resolves each card title against the labels of
/// the code's types, and each field title against the labels of the type's fields, before it infers a name.
/// </summary>
public class TitleResolutionTests
{
    [EventModelLabel("Schaden melden")]
    public record ReportClaim(
        [EventModelLabel("Schadennummer")] Guid ClaimId,
        [EventModelLabel("Schadentag")] DateOnly OccurredOn);

    [EventModelLabel("Schaden gemeldet")]
    public record ClaimReported(
        [EventModelLabel("Schadennummer")] Guid ClaimId,
        [property: EventModelLabel("Schadentag")] DateOnly OccurredOn,
        string Notes);

    [EventModelLabel("Schadenfall")]
    public class Claim;

    public class ClaimHandler;

    public record ClaimClosed(Guid ClaimId);

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static EventModelLabelLookup labelledCode()
        => new EventModelLabelLookup()
            .AddType(typeof(ReportClaim))
            .AddType(typeof(ClaimReported))
            .AddType(typeof(Claim))
            .AddType(typeof(ClaimClosed));

    // The title each importer reads for the same card: an eventmodelers.ai card's title (EM Spec config.json and
    // emlang), the type name in a dcb.events Playground model, the name in an ESDM document
    public static IEnumerable<object[]> Formats() =>
    [
        ["EM Spec config.json", "Schaden gemeldet"],
        ["emlang", "Schaden gemeldet"],
        ["dcb.events", "SchadenGemeldet"],
        ["ESDM", "schaden-gemeldet"],
    ];

    [Theory]
    [MemberData(nameof(Formats))]
    public void a_card_title_resolves_to_the_labelled_type_in_every_format(string format, string title)
    {
        var match = labelledCode().ResolveType(title);

        match.Resolution.ShouldBe(EventModelTitleResolution.Label, format);
        match.Type.ShouldBe(T<ClaimReported>());
        match.Type!.Name.ShouldBe(nameof(ClaimReported));
        match.IsResolved.ShouldBeTrue();
        match.CalloutCode.ShouldBeNull();
        match.Callout.ShouldBeNull();
    }

    [Theory]
    [InlineData("Schadennummer")]
    [InlineData("schadennummer")]
    [InlineData("  Schadennummer ")]
    public void a_field_title_resolves_to_the_labelled_member_from_a_positional_parameter(string title)
    {
        var match = labelledCode().ResolveField(T<ClaimReported>(), title);

        match.Resolution.ShouldBe(EventModelTitleResolution.Label);
        match.Member.ShouldBe(nameof(ClaimReported.ClaimId));
        match.Callout.ShouldBeNull();
    }

    [Fact]
    public void a_field_title_resolves_to_the_labelled_member_from_a_property()
    {
        var match = labelledCode().ResolveField(nameof(ClaimReported), "Schadentag");

        match.Resolution.ShouldBe(EventModelTitleResolution.Label);
        match.Member.ShouldBe(nameof(ClaimReported.OccurredOn));
    }

    [Fact]
    public void white_space_and_unicode_normalisation_do_not_stop_a_match()
    {
        // "ü" decomposed (u + combining diaeresis), as some exports write it, and a doubled space
        var lookup = new EventModelLabelLookup().AddType("ClaimSummary", "Schadenübersicht für  Kunden");

        var match = lookup.ResolveType("Schadenübersicht für Kunden");

        match.Resolution.ShouldBe(EventModelTitleResolution.Label);
        match.Type!.Name.ShouldBe("ClaimSummary");
    }

    [Fact]
    public void an_exact_match_wins_over_a_match_ignoring_case()
    {
        var lookup = new EventModelLabelLookup()
            .AddType("Order", "Auftrag")
            .AddType("Assignment", "auftrag");

        lookup.ResolveType("Auftrag").Type!.Name.ShouldBe("Order");
        lookup.ResolveType("auftrag").Type!.Name.ShouldBe("Assignment");
        lookup.ResolveType("AUFTRAG").Resolution.ShouldBe(EventModelTitleResolution.Ambiguous);
    }

    [Fact]
    public void two_types_with_one_label_are_ambiguous_and_never_guessed()
    {
        var lookup = new EventModelLabelLookup()
            .AddType(new TypeDescriptor("ClaimReported", "Claims.ClaimReported", "Claims") { Label = "Schaden gemeldet" })
            .AddType(new TypeDescriptor("ClaimFiled", "Claims.Legacy.ClaimFiled", "Claims") { Label = "Schaden gemeldet" });

        var match = lookup.ResolveType("Schaden gemeldet");

        match.Resolution.ShouldBe(EventModelTitleResolution.Ambiguous);
        match.Type.ShouldBeNull();
        match.IsResolved.ShouldBeFalse();
        match.Candidates.Select(x => x.FullName).ShouldBe(["Claims.ClaimReported", "Claims.Legacy.ClaimFiled"]);
        match.CalloutCode.ShouldBe(EventModelTitleCallouts.Ambiguous);
        match.Callout.ShouldBe(
            "\"Schaden gemeldet\" is the label of Claims.ClaimReported and Claims.Legacy.ClaimFiled, so the import does " +
            "not choose one and its name comes from the title. Give each type its own label.");
    }

    [Fact]
    public void two_fields_with_one_label_are_ambiguous()
    {
        var lookup = new EventModelLabelLookup()
            .AddField("ClaimReported", "ClaimId", "Nummer")
            .AddField("ClaimReported", "PolicyId", "Nummer");

        var match = lookup.ResolveField("ClaimReported", "Nummer");

        match.Resolution.ShouldBe(EventModelTitleResolution.Ambiguous);
        match.Member.ShouldBeNull();
        match.Candidates.ShouldBe(["ClaimId", "PolicyId"]);
        match.CalloutCode.ShouldBe(EventModelTitleCallouts.Ambiguous);
        match.Callout!.ShouldContain("ClaimReported.ClaimId and ClaimReported.PolicyId");
    }

    [Fact]
    public void a_title_matching_no_label_falls_through_with_a_callout_naming_it()
    {
        var match = labelledCode().ResolveType("Schaden storniert");

        match.Resolution.ShouldBe(EventModelTitleResolution.Unmatched);
        match.Type.ShouldBeNull();
        match.Candidates.ShouldBeEmpty();
        match.CalloutCode.ShouldBe(EventModelTitleCallouts.NoLabel);
        match.Callout.ShouldBe(
            "No type is labelled \"Schaden storniert\", so its name comes from the title. If the type exists under " +
            "another name, give it [EventModelLabel(\"Schaden storniert\")] and import again.");
    }

    [Fact]
    public void a_field_title_matching_no_label_on_a_type_with_labelled_fields_is_called_out()
    {
        var match = labelledCode().ResolveField(T<ClaimReported>(), "Schadenort");

        match.Resolution.ShouldBe(EventModelTitleResolution.Unmatched);
        match.CalloutCode.ShouldBe(EventModelTitleCallouts.NoLabel);
        match.Callout!.ShouldStartWith("No field of ClaimReported is labelled \"Schadenort\"");
    }

    [Fact]
    public void a_field_of_a_type_whose_fields_carry_no_label_is_never_called_out()
    {
        var lookup = labelledCode();

        lookup.ResolveField(T<ClaimClosed>(), "Grund").Resolution.ShouldBe(EventModelTitleResolution.NotLabelled);
        lookup.ResolveField("SomethingNew", "Grund").Resolution.ShouldBe(EventModelTitleResolution.NotLabelled);
        lookup.ResolveField("SomethingNew", "Grund").Callout.ShouldBeNull();
    }

    [Fact]
    public void a_title_spelled_like_the_code_resolves_by_name_without_a_callout()
    {
        var lookup = labelledCode();

        var type = lookup.ResolveType("Claim closed");
        type.Resolution.ShouldBe(EventModelTitleResolution.Name);
        type.Type.ShouldBe(T<ClaimClosed>());
        type.Callout.ShouldBeNull();

        var field = lookup.ResolveField(T<ClaimReported>(), "notes");
        field.Resolution.ShouldBe(EventModelTitleResolution.Name);
        field.Member.ShouldBe(nameof(ClaimReported.Notes));
    }

    [Fact]
    public void a_label_wins_over_a_name()
    {
        // A type is labelled with another type's name
        var lookup = new EventModelLabelLookup()
            .AddType("Invoice", null)
            .AddType("Rechnung", "Invoice");

        lookup.ResolveType("Invoice").Type!.Name.ShouldBe("Rechnung");
    }

    [Fact]
    public void a_model_without_labels_resolves_as_before_and_says_nothing()
    {
        var lookup = new EventModelLabelLookup()
            .AddType("ClaimReported", null)
            .AddField("ClaimReported", "ClaimId", null);

        lookup.HasLabels.ShouldBeFalse();

        var unknown = lookup.ResolveType("Schaden gemeldet");
        unknown.Resolution.ShouldBe(EventModelTitleResolution.NotLabelled);
        unknown.Type.ShouldBeNull();
        unknown.CalloutCode.ShouldBeNull();
        unknown.Callout.ShouldBeNull();

        lookup.ResolveType("ClaimReported").Resolution.ShouldBe(EventModelTitleResolution.Name);
        lookup.ResolveField("ClaimReported", "Schadennummer").Resolution.ShouldBe(EventModelTitleResolution.NotLabelled);

        var empty = new EventModelLabelLookup();
        empty.ResolveType("Anything").Resolution.ShouldBe(EventModelTitleResolution.NotLabelled);
        empty.ResolveField("Anything", "Else").Resolution.ShouldBe(EventModelTitleResolution.NotLabelled);
    }

    [Fact]
    public void a_reimport_resolves_the_stub_an_unmatched_title_produced_by_name()
    {
        var lookup = labelledCode();

        // First import: no label, so the importer infers SchadenStorniert from the title and calls it out
        lookup.ResolveType("Schaden storniert").Resolution.ShouldBe(EventModelTitleResolution.Unmatched);

        // The stub it wrote is in the source the next import scans: the same title now names it, quietly
        lookup.AddType("SchadenStorniert", null);
        var again = lookup.ResolveType("Schaden storniert");
        again.Resolution.ShouldBe(EventModelTitleResolution.Name);
        again.Type!.Name.ShouldBe("SchadenStorniert");
        again.Callout.ShouldBeNull();

        // The user renames the stub to English and labels it: the title follows the label
        lookup.AddType("ClaimCancelled", "Schaden storniert");
        lookup.ResolveType("Schaden storniert").Type!.Name.ShouldBe("ClaimCancelled");
    }

    [Fact]
    public void resolving_is_repeatable()
    {
        var lookup = labelledCode();

        var first = lookup.ResolveType("Schaden gemeldet");
        var second = lookup.ResolveType("Schaden gemeldet");

        second.Resolution.ShouldBe(first.Resolution);
        second.Candidates.ShouldBe(first.Candidates);
    }

    [Fact]
    public void a_declaration_and_the_real_type_of_its_name_are_one_candidate()
    {
        // The project's source declares the type with its label; the derived model holds the real type
        var lookup = new EventModelLabelLookup()
            .AddType("ClaimReported", "Schaden gemeldet", "Claims.ClaimReported")
            .AddType(new TypeDescriptor("ClaimReported", "Claims.ClaimReported", "Claims"))
            .AddField("ClaimReported", "ClaimId", "Schadennummer");

        var match = lookup.ResolveType("Schaden gemeldet");
        match.Resolution.ShouldBe(EventModelTitleResolution.Label);
        match.Type!.AssemblyName.ShouldBe("Claims");
        match.Type.Label.ShouldBe("Schaden gemeldet");

        lookup.ResolveField(new TypeDescriptor("ClaimReported", "Claims.ClaimReported", "Claims"), "Schadennummer")
            .Member.ShouldBe("ClaimId");
        lookup.Types.Count.ShouldBe(1);
    }

    [Fact]
    public void a_declaration_beside_two_real_types_of_its_name_stays_its_own_candidate()
    {
        var lookup = new EventModelLabelLookup()
            .AddType(new TypeDescriptor("Claim", "Claims.Claim", "Claims"))
            .AddType(new TypeDescriptor("Claim", "Legacy.Claim", "Legacy"))
            .AddType("Claim", "Schadenfall");

        var match = lookup.ResolveType("Schadenfall");

        match.Resolution.ShouldBe(EventModelTitleResolution.Label);
        match.Type!.AssemblyName.ShouldBeEmpty();
    }

    [Fact]
    public void a_lookup_of_an_assembled_model_knows_every_labelled_type_and_field_once()
    {
        var builder = new EventModelBuilder();
        builder.Command<ReportClaim>().StartsStream<Claim>().Emits<ClaimReported>();
        builder.View<ClaimSummaryView>().From<ClaimReported>();
        builder.Shape<ClaimReported>().Field("ClaimId").OfType<Guid>().Identity().Label("Schadennummer");
        var declared = builder.Build("Claims").WithProvenance(EventModelProvenance.Declared);

        var derived = new EventModelDescriptor("Claims",
        [
            EventModelSliceDescriptor.Named("ReportClaim") with
            {
                Pattern = SlicePattern.Command,
                CommandType = T<ReportClaim>(),
                HandlerType = T<ClaimHandler>(),
                AggregateTypes = [T<Claim>()],
                EmittedEvents = [T<ClaimReported>()],
            },
        ])
        {
            Shapes = [new TypeShapeDescriptor(T<ClaimReported>(), [new FieldDescriptor("ClaimId", T<Guid>()), new FieldDescriptor("Notes", T<string>())])],
        }.WithProvenance(EventModelProvenance.Derived);

        var lookup = EventModelLabelLookup.For(EventModelDescriptor.Merge("Claims", [declared, derived]));

        lookup.HasLabels.ShouldBeTrue();
        lookup.ResolveType("Schaden melden").Type.ShouldBe(T<ReportClaim>());
        lookup.ResolveType("Schaden gemeldet").Type.ShouldBe(T<ClaimReported>());
        lookup.ResolveType("Schadenfall").Type.ShouldBe(T<Claim>());
        lookup.ResolveType("Schadenübersicht").Type.ShouldBe(T<ClaimSummaryView>());
        lookup.ResolveType("Schaden storniert").Resolution.ShouldBe(EventModelTitleResolution.Unmatched);

        lookup.ResolveField(T<ClaimReported>(), "Schadennummer").Member.ShouldBe("ClaimId");
        lookup.ResolveField(T<ClaimReported>(), "Notes").Resolution.ShouldBe(EventModelTitleResolution.Name);

        // The shapes' field types are not cards
        lookup.Types.ShouldNotContain(T<Guid>());
    }

    [Fact]
    public void labels_from_the_model_definition_count_like_the_attribute()
    {
        var builder = new EventModelBuilder();
        builder.Command<CloseClaim>().Emits<ClaimClosed>();
        builder.Label<CloseClaim>("Schaden schließen");
        builder.Command("ReopenClaim").Emits("ClaimReopened");
        builder.Label("ClaimReopened", "Schaden wiedereröffnet");

        var lookup = EventModelLabelLookup.For(builder.Build("Claims"));

        lookup.ResolveType("Schaden schließen").Type.ShouldBe(T<CloseClaim>());
        var reopened = lookup.ResolveType("Schaden wiedereröffnet");
        reopened.Resolution.ShouldBe(EventModelTitleResolution.Label);
        reopened.Type!.Name.ShouldBe("ClaimReopened");
    }

    public record CloseClaim(Guid ClaimId);

    [Fact]
    public void a_lookup_of_a_model_without_labels_never_calls_out()
    {
        var model = new EventModelDescriptor("Plain",
        [
            EventModelSliceDescriptor.Named("CloseClaim") with
            {
                Pattern = SlicePattern.Command,
                CommandType = new TypeDescriptor("CloseClaim", "Plain.CloseClaim", "Plain"),
                EmittedEvents = [T<ClaimClosed>()],
            },
        ]);

        var lookup = EventModelLabelLookup.For(model);

        lookup.HasLabels.ShouldBeFalse();
        lookup.ResolveType("Close claim").Type!.Name.ShouldBe("CloseClaim");
        lookup.ResolveType("Schaden geschlossen").Resolution.ShouldBe(EventModelTitleResolution.NotLabelled);
    }

    [Fact]
    public void a_domain_kernel_attribute_of_its_own_counts()
    {
        var lookup = new EventModelLabelLookup().AddType(typeof(KernelClaim));

        lookup.ResolveType("Schaden aus dem Kern").Type!.Name.ShouldBe(nameof(KernelClaim));
        lookup.ResolveField(nameof(KernelClaim), "Kernnummer").Member.ShouldBe(nameof(KernelClaim.Number));
    }

    [EventModelLabel("Schadenübersicht")]
    public class ClaimSummaryView;

    [OwnKernel.EventModelLabel("Schaden aus dem Kern")]
    public record KernelClaim([OwnKernel.EventModelLabel("Kernnummer")] int Number);
}
