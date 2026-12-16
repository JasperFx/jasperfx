using JasperFx.Events.EventModeling;

namespace DocSamples.EventModeling.Accumulations;

// jasperfx#1431: a field built up from several events, so the information-completeness check has its answer.

public record AddItem(Guid CartId, Guid ItemId, decimal Price);
public record RemoveItem(Guid CartId, Guid ItemId);
public record SubmitCart(Guid CartId);
public record ItemAdded(Guid CartId, Guid ItemId, decimal Price);
public record ItemRemoved(Guid CartId, Guid ItemId);
public record CartSubmitted(Guid CartId, decimal TotalPrice);
public class Cart;
public class CartItems;

#region sample_declaring_accumulated_fields

public class CartItemsModel : EventModelDefinition
{
    public override string Name => "ShoppingCart";

    public override void Configure(EventModelBuilder model)
    {
        model.Command<AddItem>().Against<Cart>().Emits<ItemAdded>();
        model.Command<RemoveItem>().Against<Cart>().Emits<ItemRemoved>();
        model.Command<SubmitCart>().Against<Cart>().Emits<CartSubmitted>();

        model.View<CartItems>().From<ItemAdded>().From<ItemRemoved>();

        model.Shape<CartItems>()
            .Field("Id").OfType<Guid>().Identity()
            // No event has an Items or a TotalPrice field: the view builds them up
            .Field("Items").OfType<Guid>().Many().AccumulatedFrom<ItemAdded>().AccumulatedFrom<ItemRemoved>()
            .Field("TotalPrice").OfType<decimal>().AccumulatedFrom<ItemAdded>().AccumulatedFrom<ItemRemoved>();

        // An emitted event's value the slice works out from the aggregate's state
        model.Shape<CartSubmitted>()
            .Field("TotalPrice").OfType<decimal>().AccumulatedFrom<Cart>();
    }
}

#endregion
