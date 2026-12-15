using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling;

/// <summary>
/// A slice that starts its stream when it does not exist yet and appends to it when it does (the Wolverine 7.2 release
/// rehearsal, F5): a cart that begins with its first item, a product's stream begun by whichever report about it comes
/// first. <c>StartsOrAppendsTo&lt;T&gt;()</c> declares it; a plain <c>StartsStream&lt;T&gt;()</c> could not say it, and
/// declaring <c>StartsStream&lt;T&gt;().Against&lt;T&gt;()</c> read exactly the same.
/// </summary>
public class StartsOrAppendsToTests
{
    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static readonly JsonSerializerOptions CritterWatchWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public record AddItem(Guid CartId, Guid ProductId);
    public record CartCreated(Guid CartId);
    public record ItemAdded(Guid CartId, Guid ProductId);
    public record ClearCart(Guid CartId);
    public record CartCleared(Guid CartId);
    public class Cart { public Guid Id { get; set; } }
    public class Product { public Guid Id { get; set; } }

    private static EventModelSliceDescriptor one(Action<EventModelBuilder> configure)
    {
        var model = new EventModelBuilder();
        configure(model);
        return model.BuildSlices().Single();
    }

    private static EventModelDescriptor shoppingCart()
    {
        var model = new EventModelBuilder();
        model.Command<AddItem>().StartsOrAppendsTo<Cart>().Emits<CartCreated>().Emits<ItemAdded>();
        model.Command<ClearCart>().Against<Cart>().Emits<CartCleared>();
        return model.Build("ShoppingCart");
    }

    [Fact]
    public void the_slice_starts_its_stream_and_says_it_may_append()
    {
        var slice = one(m => m.Command<AddItem>().StartsOrAppendsTo<Cart>().Emits<ItemAdded>());

        slice.StartsStream.ShouldBe(T<Cart>());
        slice.AggregateTypes.ShouldBe([T<Cart>()]);
        slice.StartsOrAppends.ShouldBeTrue();
    }

    [Fact]
    public void by_name_before_the_aggregate_exists()
    {
        var slice = one(m => m.Command<AddItem>().StartsOrAppendsTo("Cart").Emits<ItemAdded>());

        slice.StartsStream!.Name.ShouldBe("Cart");
        slice.StartsOrAppends.ShouldBeTrue();
    }

    [Fact]
    public void a_plain_stream_start_only_ever_starts()
    {
        one(m => m.Command<AddItem>().StartsStream<Cart>().Emits<ItemAdded>()).StartsOrAppends.ShouldBeFalse();
        one(m => m.Command<AddItem>().StartsStream<Cart>().Against<Cart>().Emits<ItemAdded>()).StartsOrAppends.ShouldBeFalse();
    }

    [Fact]
    public void it_is_still_one_stream_start_per_slice()
    {
        var ex = Should.Throw<InvalidOperationException>(() =>
            one(m => m.Command<AddItem>().StartsOrAppendsTo<Cart>().StartsStream<Product>()));

        ex.Message.ShouldContain("already starts the Cart stream, so it cannot also start the Product stream");
    }

    [Fact]
    public void naming_the_same_stream_with_both_verbs_is_harmless()
        => one(m => m.Command<AddItem>().StartsStream<Cart>().StartsOrAppendsTo<Cart>().Emits<ItemAdded>())
            .StartsOrAppends.ShouldBeTrue();

    [Fact]
    public void the_declaration_passes_through_a_merge_with_the_code()
    {
        var declared = shoppingCart().Slices.Single(x => x.Name == nameof(AddItem));

        // What the code says of a start-or-append handler: a write model of the cart, no start
        var derived = (EventModelSliceDescriptor.Named(nameof(AddItem)) with
        {
            CommandType = T<AddItem>(),
            AggregateTypes = [T<Cart>()],
            EmittedEvents = [T<CartCreated>(), T<ItemAdded>()],
        }).WithProvenance(EventModelProvenance.Derived);

        foreach (var merged in new[] { declared.Merge(derived), derived.Merge(declared) })
        {
            merged.StartsOrAppends.ShouldBeTrue();
            merged.StartsStream.ShouldBe(T<Cart>());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void it_round_trips_and_is_left_out_when_false(bool critterWatchWire)
    {
        var options = critterWatchWire ? CritterWatchWire : new JsonSerializerOptions();
        var descriptor = shoppingCart();

        var json = JsonSerializer.Serialize(descriptor, options);
        var back = JsonSerializer.Deserialize<EventModelDescriptor>(json, options)!;

        back.Slices.Single(x => x.Name == nameof(AddItem)).StartsOrAppends.ShouldBeTrue();
        back.Slices.Single(x => x.Name == nameof(ClearCart)).StartsOrAppends.ShouldBeFalse();

        // Written once, for the one slice that says it: a model that does not use it serializes as before
        var name = critterWatchWire ? "\"startsOrAppends\":true" : "\"StartsOrAppends\":true";
        json.Split(name).Length.ShouldBe(2);
        json.ShouldNotContain(critterWatchWire ? "\"startsOrAppends\":false" : "\"StartsOrAppends\":false");
    }
}
