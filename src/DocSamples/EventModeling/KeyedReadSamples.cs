using JasperFx.Events.EventModeling;

namespace DocSamples.EventModeling;

// jasperfx#1427: a keyed read and a declarable view lifecycle, the two facts Wolverine's scaffold needs to load a
// view for a handler and to register the projection that builds it.

#region sample_keyed_read_stub_types

public record ProductId(Guid Value);
public record AddItem(Guid CartId, ProductId ProductId, int Quantity);
public record ItemAdded(Guid CartId, ProductId ProductId, int Quantity);
public record InventoryChanged(ProductId ProductId, int OnHand);

// A view of what is in stock, one per product
public class Inventories;

// A view of one cart
public class CartSummary;

#endregion

#region sample_declaring_keyed_reads_and_view_lifecycles

public class ShoppingCartModel : EventModelDefinition
{
    public override string Name => "ShoppingCart";

    public override void Configure(EventModelBuilder model)
    {
        // When each view is brought up to date: with the append, by the async daemon, or on demand
        model.View<Inventories>().From<InventoryChanged>().Inline();
        model.View<CartSummary>().From<ItemAdded>().Async();

        model.Command<AddItem>()
            // The Inventories view this command reads is the one whose identity is the command's ProductId
            .Reads<Inventories, AddItem>(x => x.ProductId)
            .Emits<ItemAdded>();

        // Before the command has a type, name the member instead
        model.Command("RemoveItem")
            .Reads<Inventories>("ProductId")
            .Emits("ItemRemoved");
    }
}

#endregion
