using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Labels;

/// <summary>
/// Event Model labels on the canvas: a labelled type's card shows its label. The card's id, its type and its
/// edges stay on the type's names, so nothing that joins on a card changes.
/// </summary>
public class ElementLabelTests
{
    [EventModelLabel("Schaden melden")]
    public record ReportClaim;

    [EventModelLabel("Schadenmeldung annehmen")]
    public class ReportClaimHandler;

    [EventModelLabel("Schadenfall")]
    public class Claim;

    [EventModelLabel("Schaden gemeldet")]
    public record ClaimReported;

    [EventModelLabel("Gutachter beauftragen")]
    public record AssignAssessor;

    [EventModelLabel("Schadenübersicht erstellen")]
    public class ClaimSummaryProjection;

    [EventModelLabel("Schadenübersicht")]
    public class ClaimSummary;

    [EventModelLabel("Police ausgestellt")]
    public record PolicyIssued;

    [EventModelLabel("Offene Policen")]
    public class OpenPolicies;

    [EventModelLabel("Schadenformular")]
    public record ClaimForm;

    public record ClaimRejected;

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static EventModelSliceDescriptor everyTypedRole() => EventModelSliceDescriptor.Named("ReportClaim") with
    {
        TriggerType = T<ClaimForm>(),
        CommandType = T<ReportClaim>(),
        HandlerType = T<ReportClaimHandler>(),
        AggregateTypes = [T<Claim>()],
        EmittedEvents = [T<ClaimReported>(), T<ClaimRejected>()],
        PublishedMessages = [T<AssignAssessor>()],
        ConsumedEvents = [T<PolicyIssued>()],
        ProjectionTypes = [T<ClaimSummaryProjection>()],
        ReadModelTypes = [T<ClaimSummary>()],
        ReadsFrom = [T<OpenPolicies>()],
    };

    [Fact]
    public void a_labelled_type_shows_its_label_on_every_kind_of_card()
    {
        var labels = everyTypedRole().Elements
            .Where(x => x.Type is not null)
            .ToDictionary(x => x.Type!.Name, x => (x.Kind, x.Label));

        labels[nameof(ClaimForm)].ShouldBe((EventModelElementKind.Trigger, "Schadenformular"));
        labels[nameof(ReportClaim)].ShouldBe((EventModelElementKind.Command, "Schaden melden"));
        labels[nameof(ReportClaimHandler)].ShouldBe((EventModelElementKind.Handler, "Schadenmeldung annehmen"));
        labels[nameof(Claim)].ShouldBe((EventModelElementKind.Aggregate, "Schadenfall"));
        labels[nameof(ClaimReported)].ShouldBe((EventModelElementKind.Event, "Schaden gemeldet"));
        labels[nameof(AssignAssessor)].ShouldBe((EventModelElementKind.Message, "Gutachter beauftragen"));
        labels[nameof(PolicyIssued)].ShouldBe((EventModelElementKind.Event, "Police ausgestellt"));
        labels[nameof(ClaimSummaryProjection)].ShouldBe((EventModelElementKind.Projection, "Schadenübersicht erstellen"));
        labels[nameof(ClaimSummary)].ShouldBe((EventModelElementKind.ReadModel, "Schadenübersicht"));
        labels[nameof(OpenPolicies)].ShouldBe((EventModelElementKind.ReadModel, "Offene Policen"));
    }

    [Fact]
    public void an_unlabelled_type_shows_its_name_as_before()
    {
        everyTypedRole().Elements.Single(x => x.Type?.Name == nameof(ClaimRejected)).Label.ShouldBe(nameof(ClaimRejected));
    }

    [Fact]
    public void a_card_keeps_its_id_and_its_type_whatever_its_label()
    {
        var element = EventModelElement.ForType("ReportClaim", EventModelElementKind.Event, T<ClaimReported>());

        element.Label.ShouldBe("Schaden gemeldet");
        element.Id.ShouldBe($"ReportClaim/Event/{typeof(ClaimReported).FullName}");
        element.Type!.Name.ShouldBe(nameof(ClaimReported));
        element.Type.Label.ShouldBe("Schaden gemeldet");
    }

    [Fact]
    public void labels_change_no_id_and_no_edge()
    {
        var labelled = everyTypedRole();
        var unlabelled = withoutLabels(labelled);

        unlabelled.Elements.ShouldAllBe(x => x.Type == null || x.Label == x.Type.Name);
        labelled.Elements.Select(x => x.Id).ShouldBe(unlabelled.Elements.Select(x => x.Id));
        labelled.Edges.ShouldBe(unlabelled.Edges);
    }

    [Fact]
    public void a_typeless_card_keeps_its_own_text()
    {
        var slice = EventModelSliceDescriptor.Named("ReportClaim") with
        {
            TriggerLabel = "Kundin ruft an",
            Screen = "Schadenformular",
            ExternalSystems = [new ExternalSystemDescriptor("Gutachterportal", ExternalSystemDirection.Outbound)],
        };

        slice.Elements.Select(x => x.Label).ShouldBe(["Kundin ruft an", "Schadenformular", "Gutachterportal"]);
    }

    // The same slice as an older producer would send it: the types without their labels
    private static EventModelSliceDescriptor withoutLabels(EventModelSliceDescriptor slice)
    {
        static TypeDescriptor bare(TypeDescriptor type) => type with { Label = null };
        static TypeDescriptor[] all(IEnumerable<TypeDescriptor> types) => types.Select(bare).ToArray();

        return slice with
        {
            TriggerType = bare(slice.TriggerType!),
            CommandType = bare(slice.CommandType!),
            HandlerType = bare(slice.HandlerType!),
            AggregateTypes = all(slice.AggregateTypes),
            EmittedEvents = all(slice.EmittedEvents),
            PublishedMessages = all(slice.PublishedMessages),
            ConsumedEvents = all(slice.ConsumedEvents),
            ProjectionTypes = all(slice.ProjectionTypes),
            ReadModelTypes = all(slice.ReadModelTypes),
            ReadsFrom = all(slice.ReadsFrom),
        };
    }
}
