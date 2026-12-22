using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Fields;

/// <summary>
/// jasperfx#1431 (Wolverine 7.2 rehearsal F16): a field built up from several events, or worked out from the aggregate,
/// declared with <c>Field("Items").AccumulatedFrom&lt;ItemAdded&gt;()</c>, so the information-completeness check stops
/// asking about it.
/// </summary>
public class AccumulatedFieldTests
{
    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static readonly JsonSerializerOptions CritterWatchWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public record AddItem;
    public record SubmitCart;
    public record ItemAdded;
    public record ItemRemoved;
    public record CartCleared;
    public record CartSubmitted;
    public record PriceChanged;
    public class Cart;
    public class CartItems;

    // The rehearsal's ShoppingCart, cut down to the view whose members are built up from several events
    private static EventModelBuilder shoppingCart()
    {
        var model = new EventModelBuilder();

        model.Command<AddItem>().StartsStream<Cart>().Emits<ItemAdded>();
        model.Command<SubmitCart>().Against<Cart>().Emits<CartSubmitted>();
        model.View<CartItems>().From<ItemAdded>().From<ItemRemoved>().From<CartCleared>();

        model.Shape<AddItem>().Field("ItemId").OfType<Guid>().Field("Price").OfType<decimal>();
        model.Shape<ItemAdded>().Field("ItemId").OfType<Guid>().Field("Price").OfType<decimal>();
        model.Shape<ItemRemoved>().Field("ItemId").OfType<Guid>();
        model.Shape<Cart>().Field("Id").OfType<Guid>().Identity();
        model.Shape<SubmitCart>().Field("Id").OfType<Guid>().Identity();

        return model;
    }

    private static IReadOnlyList<string?> questions(EventModelBuilder model)
        => model.Build("ShoppingCart").IncompleteInformation.Select(x => x.Field).ToList();

    // ---- the builder ----

    [Fact]
    public void the_field_records_every_type_it_is_accumulated_from_once()
    {
        var model = new EventModelBuilder();
        model.Shape<CartItems>()
            .Field("Items").OfType<Guid>().Many()
            .AccumulatedFrom<ItemAdded>()
            .AccumulatedFrom<ItemRemoved>()
            .AccumulatedFrom<ItemAdded>();

        var field = model.Build("ShoppingCart").Shapes.Single().Fields.Single();
        field.AccumulatedFrom.ShouldBe([T<ItemAdded>(), T<ItemRemoved>()]);
        field.Mapping.ShouldBeNull();
    }

    [Fact]
    public void a_source_can_be_named_before_it_has_a_type()
    {
        var model = new EventModelBuilder();
        model.Shape<CartItems>().Field("TotalPrice").OfType<decimal>().AccumulatedFrom("ItemAdded");

        model.Build("ShoppingCart").Shapes.Single().Fields.Single().AccumulatedFrom.ShouldHaveSingleItem().Name
            .ShouldBe("ItemAdded");
    }

    [Fact]
    public void a_field_that_declares_none_has_none()
    {
        var model = new EventModelBuilder();
        model.Shape<CartItems>().Field("Items");

        model.Build("ShoppingCart").Shapes.Single().Fields.Single().AccumulatedFrom.ShouldBeNull();
    }

    [Fact]
    public void an_accumulation_needs_a_source_name()
    {
        var model = new EventModelBuilder();
        Should.Throw<ArgumentException>(() => model.Shape<CartItems>().Field("Items").AccumulatedFrom(" "));
    }

    // ---- the completeness check ----

    [Fact]
    public void view_members_built_up_from_several_events_are_questions_until_the_model_says_so()
    {
        var before = shoppingCart();
        before.Shape<CartItems>()
            .Field("Id").OfType<Guid>().Identity()
            .Field("Items").OfType<Guid>().Many()
            .Field("TotalPrice").OfType<decimal>();

        questions(before).ShouldBe(["CartItems.Items", "CartItems.TotalPrice"]);

        var after = shoppingCart();
        after.Shape<CartItems>()
            .Field("Id").OfType<Guid>().Identity()
            .Field("Items").OfType<Guid>().Many().AccumulatedFrom<ItemAdded>().AccumulatedFrom<ItemRemoved>()
            .Field("TotalPrice").OfType<decimal>().AccumulatedFrom<ItemAdded>();

        questions(after).ShouldBeEmpty();
    }

    [Fact]
    public void the_question_tells_the_reader_how_to_declare_an_accumulation()
    {
        var model = shoppingCart();
        model.Shape<CartItems>().Field("TotalPrice").OfType<decimal>();

        model.Build("ShoppingCart").IncompleteInformation.ShouldHaveSingleItem().Text.ShouldBe(
            "CartItems.TotalPrice comes from none of the events the view consumes (ItemAdded, ItemRemoved, CartCleared). " +
            "Map it with Field(\"TotalPrice\").From<…>(…), name the events that build it up with " +
            "Field(\"TotalPrice\").AccumulatedFrom<…>(), or consume the event that carries it");
    }

    [Fact]
    public void an_accumulation_from_an_event_the_view_does_not_consume_is_still_a_question()
    {
        var model = shoppingCart();
        model.Shape<CartItems>().Field("Items").Many().AccumulatedFrom<PriceChanged>();

        questions(model).ShouldBe(["CartItems.Items"]);
    }

    [Fact]
    public void one_consumed_source_is_enough()
    {
        // Declared from an event the view consumes and one it does not: the field has a source the view sees
        var model = shoppingCart();
        model.Shape<CartItems>().Field("Items").Many().AccumulatedFrom<PriceChanged>().AccumulatedFrom<ItemAdded>();

        questions(model).ShouldBeEmpty();
    }

    [Fact]
    public void an_emitted_event_value_worked_out_from_the_aggregate_is_answered()
    {
        var model = shoppingCart();
        model.Shape<CartSubmitted>()
            .Field("Id").OfType<Guid>()
            .Field("TotalPrice").OfType<decimal>();

        var question = model.Build("ShoppingCart").IncompleteInformation.ShouldHaveSingleItem();
        question.Field.ShouldBe("CartSubmitted.TotalPrice");
        question.Text.ShouldBe(
            "CartSubmitted.TotalPrice comes from none of the slice's sources (SubmitCart, Cart). " +
            "Map it with Field(\"TotalPrice\").From<…>(…), name what it is worked out from with " +
            "Field(\"TotalPrice\").AccumulatedFrom<…>(), mark it [Generated], or add it to the command");

        var answered = shoppingCart();
        answered.Shape<CartSubmitted>()
            .Field("Id").OfType<Guid>()
            .Field("TotalPrice").OfType<decimal>().AccumulatedFrom<Cart>();

        questions(answered).ShouldBeEmpty();
    }

    // ---- the merge with the code ----

    [Fact]
    public void the_declared_accumulation_travels_onto_the_field_the_code_derives()
    {
        var declared = shoppingCart();
        declared.Shape<CartItems>()
            .Field("Items").OfType<Guid>().Many().AccumulatedFrom<ItemAdded>().AccumulatedFrom<ItemRemoved>();

        // The type exists now: its fields come from the code, which knows nothing of accumulations
        var derived = new EventModelDescriptor("ShoppingCart", [])
        {
            Shapes =
            [
                new TypeShapeDescriptor(T<CartItems>(),
                [
                    new FieldDescriptor("Id", T<Guid>()) { Identity = true },
                    new FieldDescriptor("Items", T<Guid>()) { Cardinality = FieldCardinality.Many },
                ]),
            ],
        }.WithProvenance(EventModelProvenance.Derived);

        foreach (var order in new[] { true, false })
        {
            var sources = order
                ? new[] { derived, declared.Build("ShoppingCart") }
                : new[] { declared.Build("ShoppingCart"), derived };
            var merged = EventModelDescriptor.Merge("ShoppingCart", sources);

            var items = merged.ShapeOf(T<CartItems>())!.Find("Items")!;
            items.AccumulatedFrom.ShouldBe([T<ItemAdded>(), T<ItemRemoved>()]);
            merged.IncompleteInformation.ShouldBeEmpty();
        }
    }

    // ---- the wire ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void an_accumulation_round_trips(bool critterWatchWire)
    {
        var options = critterWatchWire ? CritterWatchWire : new JsonSerializerOptions();
        var model = shoppingCart();
        model.Shape<CartItems>().Field("Items").Many().AccumulatedFrom<ItemAdded>().AccumulatedFrom<ItemRemoved>();
        var descriptor = model.Build("ShoppingCart");

        var json = JsonSerializer.Serialize(descriptor, options);
        var back = JsonSerializer.Deserialize<EventModelDescriptor>(json, options)!;

        back.ShapeOf(T<CartItems>())!.Find("Items")!.AccumulatedFrom!.Select(x => x.FullName)
            .ShouldBe([T<ItemAdded>().FullName, T<ItemRemoved>().FullName]);
        back.IncompleteInformation.ShouldBeEmpty();

        json.ShouldContain(critterWatchWire ? "\"accumulatedFrom\":[{\"name\":\"ItemAdded\"" : "\"AccumulatedFrom\":[{\"Name\":\"ItemAdded\"");
    }

    [Fact]
    public void a_field_without_one_does_not_write_it()
    {
        var model = shoppingCart();
        var json = JsonSerializer.Serialize(model.Build("ShoppingCart"), CritterWatchWire);

        json.ShouldContain("\"fields\":[");
        json.ShouldNotContain("accumulatedFrom");
    }

    [Fact]
    public void a_payload_from_before_accumulations_still_deserializes()
    {
        const string json = """
            {"name":"Cart","slices":[],"shapes":[{"type":{"name":"CartItems","fullName":"CartItems","assemblyName":""},"fields":[{"name":"Items","type":{"name":"Guid","fullName":"System.Guid","assemblyName":""},"cardinality":"many"}]}]}
            """;

        var field = JsonSerializer.Deserialize<EventModelDescriptor>(json, CritterWatchWire)!.Shapes.Single().Fields.Single();
        field.Name.ShouldBe("Items");
        field.AccumulatedFrom.ShouldBeNull();
    }

    [Fact]
    public void no_role_is_added()
    {
        // A role goes on the wire by name. The last ones added are jasperfx#1429's, none for accumulated fields
        Enum.GetNames<EventModelRole>().Last().ShouldBe(nameof(EventModelRole.ReadKeys));
    }
}
