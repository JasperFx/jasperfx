using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx.Descriptors;
using JasperFx.Events.Descriptors;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Projections;
using Shouldly;

namespace EventTests.EventModeling;

/// <summary>
/// jasperfx#1427: a keyed read (<c>Reads&lt;Inventories, AddItem&gt;(x =&gt; x.ProductId)</c>) and a declarable view
/// lifecycle (<c>View&lt;T&gt;().Inline()</c>), both for Wolverine's scaffold.
/// </summary>
public class ViewLifecycleAndReadKeyTests
{
    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static readonly JsonSerializerOptions CritterWatchWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static EventModelSliceDescriptor slice(EventModelBuilder model, string name)
        => model.BuildSlices().Single(x => x.Name == name);

    public record ProductId(Guid Value);
    public record AddItem(Guid CartId, ProductId ProductId, int Quantity);
    public record ItemAdded(Guid CartId, ProductId ProductId, int Quantity);
    public record InventoryChanged(ProductId ProductId, int OnHand);
    public class Inventories;
    public class CartSummary;

    public class ShoppingCart : EventModelDefinition
    {
        public override void Configure(EventModelBuilder model)
        {
            // The view is updated in the transaction that appends its events
            model.View<Inventories>().From<InventoryChanged>().Inline();
            model.View<CartSummary>().From<ItemAdded>().Lifecycle(ViewLifecycle.Async);

            // The command loads the Inventories view whose identity is its ProductId
            model.Command<AddItem>()
                .Reads<Inventories, AddItem>(x => x.ProductId)
                .Emits<ItemAdded>();
        }
    }


    private static EventModelDescriptor shoppingCart()
    {
        var model = new EventModelBuilder { Name = "ShoppingCart" };
        new ShoppingCart().Configure(model);
        return model.Build("ShoppingCart");
    }

    // ---- read keys: the builder ----

    [Fact]
    public void a_typed_keyed_read_names_the_member_and_the_message()
    {
        var addItem = shoppingCart().Slices.Single(x => x.Name == nameof(AddItem));

        addItem.ReadsFrom.ShouldBe([T<Inventories>()]);
        var key = addItem.ReadKeys.ShouldHaveSingleItem();
        key.ReadModel.ShouldBe(T<Inventories>());
        key.Member.ShouldBe(nameof(AddItem.ProductId));
        key.Message.ShouldBe(T<AddItem>());

        addItem.ReadKeyFor(T<Inventories>()).ShouldBe("ProductId");
        addItem.ReadKeyFor(T<CartSummary>()).ShouldBeNull();

        // A keyed read is a whole read model loaded by identity, not a read by tag
        addItem.Reads.ShouldBeEmpty();
        addItem.BoundaryQuery.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public void a_key_can_be_named_before_the_command_has_a_type()
    {
        var model = new EventModelBuilder();
        model.Command("AddItem").Reads<Inventories>("ProductId").Emits("ItemAdded");
        model.Command("RemoveItem").Reads("Inventories", "ProductId");

        var addItem = slice(model, "AddItem");
        addItem.ReadsFrom.ShouldBe([T<Inventories>()]);
        var key = addItem.ReadKeys.ShouldHaveSingleItem();
        key.Member.ShouldBe("ProductId");
        key.Message.ShouldBeNull();

        var removeItem = slice(model, "RemoveItem");
        removeItem.ReadsFrom.ShouldHaveSingleItem().Name.ShouldBe("Inventories");
        removeItem.ReadKeyFor(EventModelSliceBuilder.Declared("Inventories")).ShouldBe("ProductId");
    }

    [Fact]
    public void an_unkeyed_read_is_unchanged()
    {
        var model = new EventModelBuilder();
        model.Command<AddItem>().Reads<Inventories>();

        var addItem = slice(model, nameof(AddItem));
        addItem.ReadsFrom.ShouldBe([T<Inventories>()]);
        addItem.ReadKeys.ShouldBeEmpty();
        addItem.Claims(EventModelRole.ReadKeys).ShouldBeFalse();
        addItem.Elements.Single(x => x.Kind == EventModelElementKind.ReadModel).KeyMember.ShouldBeNull();
    }

    [Fact]
    public void the_same_key_twice_is_one_key_and_a_different_one_is_refused()
    {
        var model = new EventModelBuilder();
        var builder = model.Command<AddItem>()
            .Reads<Inventories>("ProductId")
            .Reads<Inventories, AddItem>(x => x.ProductId);

        // The second, typed declaration brings the message along
        var key = slice(model, nameof(AddItem)).ReadKeys.ShouldHaveSingleItem();
        key.Message.ShouldBe(T<AddItem>());

        Should.Throw<InvalidOperationException>(() => builder.Reads<Inventories, AddItem>(x => x.CartId))
            .Message.ShouldBe("Slice 'AddItem' already reads Inventories by ProductId, so it cannot also read it by CartId");
    }

    [Fact]
    public void a_key_must_name_a_member()
    {
        var builder = new EventModelBuilder().Command<AddItem>();

        Should.Throw<ArgumentException>(() => builder.Reads<Inventories, AddItem>(x => x.Quantity + 1));
        Should.Throw<ArgumentException>(() => builder.Reads<Inventories>(" "));
    }

    [Fact]
    public void a_keyed_read_can_still_be_read_by_tag()
    {
        var model = new EventModelBuilder();
        model.Tag<ProductId>();
        model.Command<AddItem>().Reads<Inventories, AddItem>(x => x.ProductId).By<ProductId>();

        var addItem = slice(model, nameof(AddItem));
        addItem.ReadKeys.ShouldHaveSingleItem().Member.ShouldBe("ProductId");
        addItem.Reads.ShouldHaveSingleItem().Type.ShouldBe(T<Inventories>());
    }

    // ---- read keys: the rendering contract ----

    [Fact]
    public void the_read_model_card_carries_its_key()
    {
        var addItem = shoppingCart().Slices.Single(x => x.Name == nameof(AddItem));

        var card = addItem.Elements.Single(x => x.Kind == EventModelElementKind.ReadModel);
        card.Type.ShouldBe(T<Inventories>());
        card.KeyMember.ShouldBe("ProductId");

        // Only the read model the key is for
        addItem.Elements.Where(x => x.Kind != EventModelElementKind.ReadModel).ShouldAllBe(x => x.KeyMember == null);
    }

    // ---- read keys: merge ----

    [Fact]
    public void a_declared_key_survives_a_merge_with_code_that_says_nothing_about_keys()
    {
        var declared = shoppingCart().Slices.Single(x => x.Name == nameof(AddItem));
        var derived = EventModelSliceDescriptor.Named(nameof(AddItem)) with
        {
            CommandType = T<AddItem>(),
            ReadsFrom = [T<Inventories>()],
            Provenance = EventModelProvenance.Derived,
        };

        var merged = derived.Merge(declared);
        merged.ReadKeyFor(T<Inventories>()).ShouldBe("ProductId");
        merged.ProvenanceFor(EventModelRole.ReadKeys).ShouldBe(EventModelProvenance.Declared);
        merged.Hotspots.ShouldBeEmpty();
    }

    [Fact]
    public void a_derived_key_that_differs_wins_and_records_the_declared_one()
    {
        var declared = shoppingCart().Slices.Single(x => x.Name == nameof(AddItem));
        var derived = EventModelSliceDescriptor.Named(nameof(AddItem)) with
        {
            ReadsFrom = [T<Inventories>()],
            ReadKeys = [new ReadKeyDescriptor(T<Inventories>(), "CartId")],
            Provenance = EventModelProvenance.Derived,
        };

        var merged = declared.Merge(derived);
        merged.ReadKeyFor(T<Inventories>()).ShouldBe("CartId");

        var hotspot = merged.Hotspots.ShouldHaveSingleItem();
        hotspot.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
        hotspot.Role.ShouldBe(EventModelRole.ReadKeys);
        hotspot.Text.ShouldBe("ReadKeys: Derived claims Inventories by CartId; Declared claims Inventories by ProductId");
    }

    // ---- view lifecycle: the builder ----

    [Fact]
    public void a_view_declares_its_lifecycle()
    {
        var model = new EventModelBuilder();
        model.View<Inventories>().Inline();
        model.View<CartSummary>().Async();
        model.View("Prices").Live();
        model.View("Stock").Lifecycle(ViewLifecycle.Async);
        model.View("Orders");

        slice(model, nameof(Inventories)).ViewLifecycle.ShouldBe(ViewLifecycle.Inline);
        slice(model, nameof(CartSummary)).ViewLifecycle.ShouldBe(ViewLifecycle.Async);
        slice(model, "Prices").ViewLifecycle.ShouldBe(ViewLifecycle.Live);
        slice(model, "Stock").ViewLifecycle.ShouldBe(ViewLifecycle.Async);

        var orders = slice(model, "Orders");
        orders.ViewLifecycle.ShouldBeNull();
        orders.Claims(EventModelRole.ViewLifecycle).ShouldBeFalse();
    }

    [Fact]
    public void the_lifecycle_sits_beside_the_projection_shape()
    {
        var model = new EventModelBuilder();
        model.View<CartSummary>().AsMultiStream().Async();

        var view = slice(model, nameof(CartSummary));
        view.ViewProjection.ShouldBe(ViewProjection.MultiStream);
        view.ViewLifecycle.ShouldBe(ViewLifecycle.Async);
    }

    [Fact]
    public void view_lifecycle_has_the_values_of_projection_lifecycle()
    {
        ((int)ViewLifecycle.Inline).ShouldBe((int)ProjectionLifecycle.Inline);
        ((int)ViewLifecycle.Async).ShouldBe((int)ProjectionLifecycle.Async);
        ((int)ViewLifecycle.Live).ShouldBe((int)ProjectionLifecycle.Live);

        ProjectionEventModelSource.ToViewLifecycle(ProjectionLifecycle.Inline).ShouldBe(ViewLifecycle.Inline);
        ProjectionEventModelSource.ToViewLifecycle(ProjectionLifecycle.Async).ShouldBe(ViewLifecycle.Async);
        ProjectionEventModelSource.ToViewLifecycle(ProjectionLifecycle.Live).ShouldBe(ViewLifecycle.Live);
    }

    // ---- view lifecycle: derived from the store, and the hotspot ----

    private static SubscriptionDescriptor inventories(ProjectionLifecycle lifecycle) => new(SubscriptionType.SingleStreamProjection)
    {
        Name = nameof(Inventories),
        AggregateType = T<Inventories>(),
        AppliedEvents = [T<InventoryChanged>()],
        ShardNames = [],
        Lifecycle = lifecycle,
    };

    [Theory]
    [InlineData(ProjectionLifecycle.Inline, ViewLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async, ViewLifecycle.Async)]
    [InlineData(ProjectionLifecycle.Live, ViewLifecycle.Live)]
    public void the_projection_source_derives_the_lifecycle_from_the_registration(ProjectionLifecycle registered, ViewLifecycle expected)
    {
        ProjectionEventModelSource.ToSlice(inventories(registered)).ShouldNotBeNull().ViewLifecycle.ShouldBe(expected);
    }

    [Fact]
    public void a_declared_lifecycle_the_code_agrees_with_is_quiet()
    {
        var declared = shoppingCart().Slices.Single(x => x.Name == nameof(Inventories));
        var derived = ProjectionEventModelSource.ToSlice(inventories(ProjectionLifecycle.Inline))!
            .WithProvenance(EventModelProvenance.Derived);

        var merged = declared.Merge(derived);
        merged.ViewLifecycle.ShouldBe(ViewLifecycle.Inline);
        merged.ProvenanceFor(EventModelRole.ViewLifecycle).ShouldBe(EventModelProvenance.Derived);
        merged.Hotspots.ShouldBeEmpty();
    }

    [Fact]
    public void a_declared_lifecycle_the_code_does_not_use_is_a_hotspot_and_the_code_wins()
    {
        var declared = shoppingCart().Slices.Single(x => x.Name == nameof(Inventories));
        var derived = ProjectionEventModelSource.ToSlice(inventories(ProjectionLifecycle.Async))!
            .WithProvenance(EventModelProvenance.Derived);

        foreach (var merged in new[] { declared.Merge(derived), derived.Merge(declared) })
        {
            merged.ViewLifecycle.ShouldBe(ViewLifecycle.Async);

            var hotspot = merged.Hotspots.ShouldHaveSingleItem();
            hotspot.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
            hotspot.Role.ShouldBe(EventModelRole.ViewLifecycle);
            hotspot.Text.ShouldBe("ViewLifecycle: Derived claims Async; Declared claims Inline");
        }
    }

    [Fact]
    public void the_model_merge_raises_the_lifecycle_hotspot_too()
    {
        var derived = new EventModelDescriptor("ShoppingCart",
            [ProjectionEventModelSource.ToSlice(inventories(ProjectionLifecycle.Live))!])
            .WithProvenance(EventModelProvenance.Derived);

        var merged = EventModelDescriptor.Merge("ShoppingCart", [derived, shoppingCart()]);

        var view = merged.Slices.Single(x => x.Name == nameof(Inventories));
        view.ViewLifecycle.ShouldBe(ViewLifecycle.Live);
        view.Hotspots.ShouldHaveSingleItem().Role.ShouldBe(EventModelRole.ViewLifecycle);
    }

    [Fact]
    public void a_view_that_declares_no_lifecycle_takes_the_codes_quietly()
    {
        var model = new EventModelBuilder();
        model.View<Inventories>().From<InventoryChanged>();
        var declared = slice(model, nameof(Inventories));

        var derived = ProjectionEventModelSource.ToSlice(inventories(ProjectionLifecycle.Async))!
            .WithProvenance(EventModelProvenance.Derived);

        var merged = declared.Merge(derived);
        merged.ViewLifecycle.ShouldBe(ViewLifecycle.Async);
        merged.Hotspots.ShouldBeEmpty();
    }

    // ---- wire ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void keys_and_lifecycles_round_trip(bool critterWatchWire)
    {
        var options = critterWatchWire ? CritterWatchWire : new JsonSerializerOptions();
        var descriptor = shoppingCart();

        var json = JsonSerializer.Serialize(descriptor, options);
        var back = JsonSerializer.Deserialize<EventModelDescriptor>(json, options)!;

        var addItem = back.Slices.Single(x => x.Name == nameof(AddItem));
        addItem.ReadKeys.ShouldBe(descriptor.Slices.Single(x => x.Name == nameof(AddItem)).ReadKeys);
        addItem.Elements.Single(x => x.Kind == EventModelElementKind.ReadModel).KeyMember.ShouldBe("ProductId");

        back.Slices.Single(x => x.Name == nameof(Inventories)).ViewLifecycle.ShouldBe(ViewLifecycle.Inline);
        back.Slices.Single(x => x.Name == nameof(CartSummary)).ViewLifecycle.ShouldBe(ViewLifecycle.Async);

        if (critterWatchWire)
        {
            json.ShouldContain("\"viewLifecycle\":\"inline\"");
            json.ShouldContain("\"readKeys\":[{\"readModel\":{");
            json.ShouldContain("\"member\":\"ProductId\",\"message\":{\"name\":\"AddItem\"");
            json.ShouldContain("\"keyMember\":\"ProductId\"");
        }
        else
        {
            json.ShouldContain("\"ViewLifecycle\":0");
            json.ShouldContain("\"KeyMember\":\"ProductId\"");
        }
    }

    [Fact]
    public void an_element_without_a_key_does_not_write_one()
    {
        var model = new EventModelBuilder();
        model.Command<AddItem>().Reads<Inventories>();

        var json = JsonSerializer.Serialize(slice(model, nameof(AddItem)), CritterWatchWire);
        json.ShouldNotContain("keyMember");
    }

    [Fact]
    public void a_payload_from_before_keys_and_lifecycles_still_deserializes()
    {
        const string json = """
            {"name":"Cart","slices":[{"name":"AddItem","emittedEvents":[],"projectionTypes":[],"readModelTypes":[],"readsFrom":[{"name":"Inventories","fullName":"Inventories","assemblyName":""}]}]}
            """;

        var slice = JsonSerializer.Deserialize<EventModelDescriptor>(json, CritterWatchWire)!.Slices.Single();
        slice.ViewLifecycle.ShouldBeNull();
        slice.ReadKeys.ShouldBeEmpty();
        slice.Elements.Single(x => x.Kind == EventModelElementKind.ReadModel).KeyMember.ShouldBeNull();

        const string spelledNull = """
            {"name":"Cart","slices":[{"name":"AddItem","emittedEvents":[],"projectionTypes":[],"readModelTypes":[],"readKeys":null}]}
            """;
        JsonSerializer.Deserialize<EventModelDescriptor>(spelledNull, CritterWatchWire)!.Slices.Single().ReadKeys.ShouldBeEmpty();
    }

    [Fact]
    public void the_new_roles_are_appended_so_existing_wire_values_keep_their_meaning()
    {
        ((int)EventModelRole.Fields).ShouldBe(36);
        ((int)EventModelRole.ViewLifecycle).ShouldBe(37);
        ((int)EventModelRole.ReadKeys).ShouldBe(38);
    }
}
