using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Labels;

/// <summary>
/// A whole labelled model, declared and derived and merged as an application assembles it: the labels show on
/// the cards, the slice headers and the fields, and they change nothing else. Slice names, element ids, edges and
/// links are the same as for the same model without labels.
/// </summary>
public class LabelledModelTests
{
    [EventModelLabel("Schaden melden")]
    public record ReportClaim(Guid ClaimId);

    [EventModelLabel("Schaden gemeldet")]
    public record ClaimReported(Guid ClaimId);

    [EventModelLabel("Schadenfall")]
    public class Claim;

    [EventModelLabel("Schadenübersicht")]
    public class ClaimSummary;

    public class ReportClaimHandler;

    public class ClaimModel : EventModelDefinition
    {
        public override void Configure(EventModelBuilder model)
        {
            model.Command<ReportClaim>().StartsStream<Claim>().Emits<ClaimReported>();
            model.View<ClaimSummary>().From<ClaimReported>();

            model.Shape<ClaimReported>().Field("ClaimId").OfType<Guid>().Identity().Label("Schadennummer");
        }
    }

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static EventModelDescriptor assembled()
    {
        var builder = new EventModelBuilder();
        new ClaimModel().Configure(builder);
        var declared = builder.Build("Claims").WithProvenance(EventModelProvenance.Declared);

        var derived = new EventModelDescriptor("Claims",
        [
            EventModelSliceDescriptor.Named("ReportClaim") with
            {
                Pattern = SlicePattern.Command,
                CommandType = T<ReportClaim>(),
                HandlerType = T<ReportClaimHandler>(),
                AggregateTypes = [T<Claim>()],
                EmittedEvents = [T<ClaimReported>()],
            },
            EventModelSliceDescriptor.Named("ClaimSummary") with
            {
                Pattern = SlicePattern.View,
                ConsumedEvents = [T<ClaimReported>()],
                ReadModelTypes = [T<ClaimSummary>()],
            },
        ])
        {
            Shapes = [new TypeShapeDescriptor(T<ClaimReported>(), [new FieldDescriptor("ClaimId", T<Guid>()) { Identity = true }])],
        }.WithProvenance(EventModelProvenance.Derived);

        return EventModelDescriptor.Merge("Claims", [declared, derived]);
    }

    public static IEnumerable<object[]> Wires() =>
    [
        [new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        }],
        [new JsonSerializerOptions()],
    ];

    [Fact]
    public void the_labels_show_on_cards_headers_and_fields()
    {
        var model = assembled();

        var report = model.Slices.Single(x => x.Name == "ReportClaim");
        report.Label.ShouldBe("Schaden melden");
        report.Elements.Where(x => x.Type is not null).Select(x => x.Label)
            .ShouldBe(["Schaden melden", nameof(ReportClaimHandler), "Schadenfall", "Schaden gemeldet"]);

        var summary = model.Slices.Single(x => x.Name == "ClaimSummary");
        summary.Label.ShouldBe("Schadenübersicht");

        model.ShapeOf(T<ClaimReported>())!.Fields.Single().Label.ShouldBe("Schadennummer");
        model.Hotspots.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Wires))]
    public void labels_change_nothing_but_the_text_on_the_canvas(JsonSerializerOptions options)
    {
        var labelled = JsonSerializer.Serialize(assembled(), options);

        // The same model as a producer without labels sends it: no label on any type or field
        var withoutLabels = JsonNode.Parse(labelled)!;
        removeLabels(withoutLabels, onlyTypesAndFields: true);
        var unlabelled = JsonSerializer.Serialize(
            JsonSerializer.Deserialize<EventModelDescriptor>(withoutLabels.ToJsonString(), options), options);

        // ASCII on purpose: the default encoder writes "ü" as ü
        unlabelled.ShouldNotContain("Schaden");
        labelled.ShouldContain("Schaden melden");

        // Take the display text out of both: what is left (names, ids, edges, links, hotspots) is identical
        textless(labelled).ShouldBe(textless(unlabelled));
    }

    private static string textless(string json)
    {
        var node = JsonNode.Parse(json)!;
        removeLabels(node, onlyTypesAndFields: false);
        return node.ToJsonString();
    }

    private static void removeLabels(JsonNode? node, bool onlyTypesAndFields, bool inFields = false)
    {
        switch (node)
        {
            case JsonObject json:
                var isType = json.Any(x => string.Equals(x.Key, "fullName", StringComparison.OrdinalIgnoreCase));
                if (!onlyTypesAndFields || isType || inFields)
                {
                    foreach (var key in json.Select(x => x.Key).Where(x => string.Equals(x, "label", StringComparison.OrdinalIgnoreCase)).ToList())
                    {
                        json.Remove(key);
                    }
                }

                foreach (var (key, value) in json.ToList())
                {
                    removeLabels(value, onlyTypesAndFields, string.Equals(key, "fields", StringComparison.OrdinalIgnoreCase));
                }

                break;

            case JsonArray array:
                foreach (var item in array) removeLabels(item, onlyTypesAndFields, inFields);
                break;
        }
    }
}
