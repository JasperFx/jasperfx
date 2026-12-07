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
