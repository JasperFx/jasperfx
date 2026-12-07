using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Labels;

/// <summary>
/// A slice's label: a slice named after one of its own types shows that type's label in its header, with the
/// rest of its name kept, as in <c>Schaden gemeldet (Billing)</c>. The name stays the slice's identity and merge
/// key; the label is computed from the types on every read and is null when nothing applies.
/// </summary>
public class SliceLabelTests
{
    [EventModelLabel("Schaden melden")]
    public record ReportClaim;

    [EventModelLabel("Schaden gemeldet")]
    public record ClaimReported;

    [EventModelLabel("Schadenübersicht")]
    public class ClaimSummary;

    [EventModelLabel("Schadenmeldung (Formular)")]
    public record ClaimForm;

    [EventModelLabel("Gutachter beauftragen")]
    public record AssignAssessor;

    public record CloseClaim;

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static EventModelSliceDescriptor slice(string name, SlicePattern? pattern) =>
        EventModelSliceDescriptor.Named(name) with { Pattern = pattern };

    [Fact]
    public void a_command_slice_named_after_its_command_shows_the_commands_label()
    {
        (slice("ReportClaim", SlicePattern.Command) with { CommandType = T<ReportClaim>() })
            .Label.ShouldBe("Schaden melden");
    }

    [Fact]
    public void a_qualified_name_keeps_its_qualifier()
    {
        // A policy for one event in two domains: Wolverine names the slices "ClaimReported (Billing)" and so on
        (slice("ClaimReported (Billing)", SlicePattern.Automation) with { CommandType = T<ClaimReported>() })
            .Label.ShouldBe("Schaden gemeldet (Billing)");
    }

    [Fact]
    public void a_view_slice_named_after_its_read_model_shows_the_read_models_label()
    {
        (slice("ClaimSummary", SlicePattern.View) with { ReadModelTypes = [T<ClaimSummary>()] })
            .Label.ShouldBe("Schadenübersicht");
    }

    [Fact]
    public void automation_and_translation_slices_follow_their_command()
    {
        (slice("AssignAssessor", SlicePattern.Automation) with { CommandType = T<AssignAssessor>() })
            .Label.ShouldBe("Gutachter beauftragen");
        (slice("AssignAssessor", SlicePattern.Translation) with { CommandType = T<AssignAssessor>() })
            .Label.ShouldBe("Gutachter beauftragen");
    }

    [Fact]
    public void a_slice_named_after_its_trigger_type_shows_the_triggers_label()
    {
        (slice("ClaimForm", SlicePattern.Command) with { TriggerType = T<ClaimForm>(), CommandType = T<ReportClaim>() })
            .Label.ShouldBe("Schadenmeldung (Formular)");
    }

    [Fact]
    public void a_declared_slice_with_no_pattern_yet_follows_its_command()
    {
        (slice("ReportClaim", null) with { CommandType = T<ReportClaim>() }).Label.ShouldBe("Schaden melden");
    }

    [Fact]
    public void a_slice_named_for_its_route_keeps_its_name()
    {
        (slice("POST /claims", SlicePattern.Command) with { CommandType = T<ReportClaim>() }).Label.ShouldBeNull();
    }

    [Fact]
    public void a_slice_whose_name_only_begins_like_a_type_keeps_its_name()
    {
        (slice("ReportClaimV2", SlicePattern.Command) with { CommandType = T<ReportClaim>() }).Label.ShouldBeNull();
    }

    [Fact]
    public void a_slice_named_after_an_unlabelled_type_has_no_label()
    {
        (slice("CloseClaim", SlicePattern.Command) with { CommandType = T<CloseClaim>() }).Label.ShouldBeNull();
    }

    [Fact]
    public void a_slice_named_after_no_type_of_its_own_has_no_label()
    {
        // Named after a labelled type it only emits: the header is about the command, which has no label
        (slice("ClaimReported", SlicePattern.Command) with { CommandType = T<CloseClaim>(), EmittedEvents = [T<ClaimReported>()] })
            .Label.ShouldBeNull();
        EventModelSliceDescriptor.Named("Schadenmeldung").Label.ShouldBeNull();
    }

    [Fact]
    public void the_name_is_still_the_merge_key()
    {
        var declared = slice("ReportClaim", null) with { CommandType = T<ReportClaim>() };
        var derived = slice("ReportClaim", SlicePattern.Command) with
        {
            CommandType = T<ReportClaim>(), EmittedEvents = [T<ClaimReported>()], Provenance = EventModelProvenance.Derived,
        };

        var merged = declared.Merge(derived);

        merged.Name.ShouldBe("ReportClaim");
        merged.Label.ShouldBe("Schaden melden");
    }

    private static readonly JsonSerializerOptions CamelCaseWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    [Fact]
    public void the_label_goes_on_the_wire_only_when_there_is_one()
    {
        var labelled = JsonNode.Parse(JsonSerializer.Serialize(
            slice("ReportClaim", SlicePattern.Command) with { CommandType = T<ReportClaim>() }, CamelCaseWire))!.AsObject();
        var unlabelled = JsonNode.Parse(JsonSerializer.Serialize(
            slice("CloseClaim", SlicePattern.Command) with { CommandType = T<CloseClaim>() }, CamelCaseWire))!.AsObject();

        labelled["label"]!.GetValue<string>().ShouldBe("Schaden melden");
        unlabelled.ContainsKey("label").ShouldBeFalse();
    }

    [Fact]
    public void the_label_is_recomputed_on_the_way_in_like_the_elements()
    {
        var json = JsonNode.Parse(JsonSerializer.Serialize(
            slice("ReportClaim", SlicePattern.Command) with { CommandType = T<ReportClaim>() }, CamelCaseWire))!.AsObject();
        json["label"] = "Something a viewer typed";

        var back = JsonSerializer.Deserialize<EventModelSliceDescriptor>(json.ToJsonString(), CamelCaseWire)!;

        back.Label.ShouldBe("Schaden melden");
    }
}
