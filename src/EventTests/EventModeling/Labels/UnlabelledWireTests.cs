using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Labels;

/// <summary>
/// Event Model labels are opt-in: a model in which nothing is labelled goes on the wire exactly as it did
/// before labels existed. Consumers pin that JSON byte for byte (Bobcat's bridge test does), so the pins in
/// <c>Pins/</c> were captured from the code before the feature, and no part of the feature may need them
/// re-approved.
/// </summary>
public class UnlabelledWireTests
{
    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static readonly JsonSerializerOptions CamelCaseWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>
    /// The full wire model, plus the field shapes it lacks: a field is the other thing a label can name, so every
    /// flag a field carries is on the pin too.
    /// </summary>
    internal static EventModelDescriptor PinnedModel() => EventModelWireRoundTripTests.fullModel() with
    {
        Shapes =
        [
            new TypeShapeDescriptor(T<EventModelWireRoundTripTests.OrderSummary>(),
            [
                new FieldDescriptor("OrderId", T<Guid>()) { Identity = true },
                new FieldDescriptor("Lines", T<EventModelWireRoundTripTests.OrderPlaced>()) { Cardinality = FieldCardinality.Many },
                new FieldDescriptor("Total", T<decimal>())
                {
                    Mapping = new FieldMappingDescriptor(T<EventModelWireRoundTripTests.OrderPlaced>(), "OrderTotal")
                },
                new FieldDescriptor("Note", T<string>()) { Optional = true, Description = "Free text the clerk keeps" },
                new FieldDescriptor("CustomerEmail", T<string>()) { Pii = true },
                new FieldDescriptor("Number", T<int>()) { Generated = true },
                new FieldDescriptor("Account", T<Guid>()) { Tag = "AccountId" },
            ]) { Provenance = EventModelProvenance.Derived },
        ],
    };

    [Theory]
    [InlineData("camel-case")]
    [InlineData("defaults")]
    public void an_unlabelled_model_goes_on_the_wire_exactly_as_before_labels(string wire)
    {
        var options = wire == "camel-case" ? CamelCaseWire : new JsonSerializerOptions();
        var actual = JsonSerializer.Serialize(PinnedModel(), options);

        var pin = Path.Combine(AppContext.BaseDirectory, "EventModeling", "Labels", "Pins", $"unlabelled-model.{wire}.json");
        var expected = File.ReadAllText(pin).Trim();

        if (actual != expected)
        {
            File.WriteAllText(pin + ".actual", actual);
        }

        actual.ShouldBe(expected,
            $"The wire of an unlabelled model changed. The new JSON is in {pin}.actual. Only re-approve it for a change " +
            "that has nothing to do with labels.");
    }
}
