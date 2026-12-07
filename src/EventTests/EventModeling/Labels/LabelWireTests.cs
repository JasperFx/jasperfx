using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Labels;

/// <summary>
/// Event Model labels on the wire: a type's label rides on its <see cref="TypeDescriptor"/>, a field's on its
/// <see cref="FieldDescriptor"/>. Both are written only when set, so an unlabelled model is unchanged
/// (<see cref="UnlabelledWireTests"/>).
/// </summary>
public class LabelWireTests
{
    [EventModelLabel("Schaden gemeldet")]
    public record ClaimReported(Guid ClaimId);

    [EventModelLabel("Schadenfall")]
    public class Claim;

    public record ClaimRejected;

    public enum ClaimStatus
    {
        [EventModelLabel("Offen")] Open,
        [EventModelLabel("Geschlossen")] Closed,
        Archived,
    }

    public enum Priority { High, Low }

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static readonly JsonSerializerOptions CamelCaseWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static IEnumerable<object[]> Wires() =>
    [
        [CamelCaseWire, "label"],
        [new JsonSerializerOptions(), "Label"],
    ];

    private static EventModelDescriptor labelledModel() => new("Claims",
    [
        EventModelSliceDescriptor.Named("ReportClaim") with
        {
            Pattern = SlicePattern.Command,
            CommandType = T<ClaimReported>(),
            AggregateTypes = [T<Claim>()],
            EmittedEvents = [T<ClaimReported>()],
        },
    ])
    {
        Shapes =
        [
            new TypeShapeDescriptor(T<ClaimReported>(),
            [
                new FieldDescriptor("ClaimId", T<Guid>()) { Identity = true, Label = "Schadennummer" },
                new FieldDescriptor("Amount", T<decimal>()) { Label = "Schadenhöhe" },
                new FieldDescriptor("Note", T<string>()) { Optional = true },
            ]),
        ],
    };

    [Fact]
    public void a_field_carries_its_label_and_prints_by_its_name_as_before()
    {
        var field = new FieldDescriptor("ClaimId", T<Guid>()) { Label = "Schadennummer" };

        field.Label.ShouldBe("Schadennummer");
        field.ToString().ShouldBe("ClaimId: Guid");
    }

    [Theory]
    [MemberData(nameof(Wires))]
    public void a_labelled_type_writes_its_label(JsonSerializerOptions options, string property)
    {
        var json = JsonNode.Parse(JsonSerializer.Serialize(T<ClaimReported>(), options))!.AsObject();

        json[property]!.GetValue<string>().ShouldBe("Schaden gemeldet");
    }

    [Theory]
    [MemberData(nameof(Wires))]
    public void an_unlabelled_type_and_an_unlabelled_field_write_no_label_at_all(JsonSerializerOptions options, string property)
    {
        var type = JsonNode.Parse(JsonSerializer.Serialize(T<ClaimRejected>(), options))!.AsObject();
        var field = JsonNode.Parse(JsonSerializer.Serialize(new FieldDescriptor("Note", T<string>()), options))!.AsObject();

        type.ContainsKey(property).ShouldBeFalse();
        field.ContainsKey(property).ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(Wires))]
    public void labels_on_types_and_fields_survive_the_round_trip(JsonSerializerOptions options, string _)
    {
        var json = JsonSerializer.Serialize(labelledModel(), options);
        var back = JsonSerializer.Deserialize<EventModelDescriptor>(json, options)!;

        var slice = back.Slices.Single();
        slice.CommandType!.Label.ShouldBe("Schaden gemeldet");
        slice.AggregateTypes.Single().Label.ShouldBe("Schadenfall");
        slice.EmittedEvents.Single().Label.ShouldBe("Schaden gemeldet");

        var shape = back.Shapes.Single();
        shape.Type.Label.ShouldBe("Schaden gemeldet");
        shape.Fields.Select(x => x.Label).ShouldBe(new string?[] { "Schadennummer", "Schadenhöhe", null });
    }

    // jasperfx#1369: an enum's member labels ride on its TypeDescriptor, written only when there are any
    public static IEnumerable<object[]> MemberLabelWires() =>
    [
        [CamelCaseWire, "memberLabels"],
        [new JsonSerializerOptions(), "MemberLabels"],
    ];

    [Theory]
    [MemberData(nameof(MemberLabelWires))]
    public void an_enum_with_labelled_members_writes_them_by_member_name(JsonSerializerOptions options, string property)
    {
        var json = JsonNode.Parse(JsonSerializer.Serialize(T<ClaimStatus>(), options))!.AsObject();

        var members = json[property]!.AsObject();
        members.Select(x => (x.Key, x.Value!.GetValue<string>()))
            .ShouldBe([("Open", "Offen"), ("Closed", "Geschlossen")], ignoreOrder: true);
    }

    [Theory]
    [MemberData(nameof(MemberLabelWires))]
    public void an_enum_without_labelled_members_and_any_other_type_write_no_member_labels(JsonSerializerOptions options, string property)
    {
        JsonNode.Parse(JsonSerializer.Serialize(T<Priority>(), options))!.AsObject().ContainsKey(property).ShouldBeFalse();
        JsonNode.Parse(JsonSerializer.Serialize(T<ClaimReported>(), options))!.AsObject().ContainsKey(property).ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(MemberLabelWires))]
    public void enum_member_labels_survive_the_round_trip_on_a_field_and_in_a_merge(JsonSerializerOptions options, string _)
    {
        var model = labelledModel() with
        {
            Shapes =
            [
                new TypeShapeDescriptor(T<ClaimReported>(),
                [
                    new FieldDescriptor("ClaimId", T<Guid>()) { Identity = true },
                    new FieldDescriptor("Status", T<ClaimStatus>()),
                    new FieldDescriptor("Priority", T<Priority>()),
                ]),
            ],
        };

        var back = JsonSerializer.Deserialize<EventModelDescriptor>(JsonSerializer.Serialize(model, options), options)!;
        var merged = EventModelDescriptor.Merge("Claims", [back]);

        foreach (var shape in new[] { back.Shapes.Single(), merged.Shapes.Single() })
        {
            shape.Find("Status")!.Type.MemberLabels!
                .ShouldBe(new Dictionary<string, string> { ["Open"] = "Offen", ["Closed"] = "Geschlossen" }, ignoreOrder: true);
            shape.Find("Priority")!.Type.MemberLabels.ShouldBeNull();
        }
    }

    [Theory]
    [MemberData(nameof(MemberLabelWires))]
    public void member_labels_from_a_payload_are_read_even_when_the_enum_is_not_loaded(JsonSerializerOptions options, string property)
    {
        var elsewhere = new TypeDescriptor("PolicyState", "Elsewhere.PolicyState", "Elsewhere");
        var json = JsonNode.Parse(JsonSerializer.Serialize(elsewhere, options))!.AsObject();
        json[property] = new JsonObject { ["Active"] = "Aktiv" };

        var back = JsonSerializer.Deserialize<TypeDescriptor>(json.ToJsonString(), options)!;

        back.MemberLabels!["Active"].ShouldBe("Aktiv");
        back.ShouldBe(elsewhere);
    }

    [Theory]
    [MemberData(nameof(Wires))]
    public void a_label_from_a_payload_is_read_even_when_the_type_is_not_loaded(JsonSerializerOptions options, string property)
    {
        // A viewer merges pushes from other processes: the label comes off the wire, not from reflection
        var elsewhere = new TypeDescriptor("PolicyIssued", "Elsewhere.PolicyIssued", "Elsewhere");
        var json = JsonNode.Parse(JsonSerializer.Serialize(elsewhere, options))!.AsObject();
        json[property] = "Police ausgestellt";

        var back = JsonSerializer.Deserialize<TypeDescriptor>(json.ToJsonString(), options)!;

        back.Label.ShouldBe("Police ausgestellt");
        back.ShouldBe(elsewhere);
    }
}
