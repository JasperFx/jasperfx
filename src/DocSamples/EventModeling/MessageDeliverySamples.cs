using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;

namespace DocSamples.EventModeling;

// jasperfx#1438: a message type's delivery guarantee and ordering, declared on the model.

#region sample_message_delivery_stub_types

public record CartPublished(Guid CartId, decimal Total);

public record PriceChanged(string Sku, decimal Price);

#endregion

#region sample_declaring_message_delivery

public class CartMessagesModel : EventModelDefinition
{
    public override string Name => "Carts";

    public override void Configure(EventModelBuilder model)
    {
        // Must commit with the work that publishes it, and be handled in order per cart
        model.Message<CartPublished>()
            .Delivery(DeliveryGuarantee.AtLeastOnce)
            .OrderedBy(x => x.CartId);

        // A ticker: losing one is fine, and the next one replaces it anyway
        model.Message<PriceChanged>().Delivery(DeliveryGuarantee.FireAndForget);

        // A message with no type yet, by name: redelivery must not apply it twice, and order matters
        model.Message("ExternalInventoryChanged")
            .Delivery(DeliveryGuarantee.EffectivelyOnce)
            .Sequential();
    }
}

#endregion

public static class MessageDeliveryObservationSamples
{
    public static EventModelDescriptor Observe(EventModelDescriptor derived)
    {
        #region sample_observing_message_delivery

        // What a code-derived source reports for each endpoint a message type goes through. Wolverine maps its
        // endpoint modes onto EndpointDurability; JasperFx knows nothing about Wolverine.
        var cartPublished = TypeDescriptor.For(typeof(CartPublished));

        derived = derived
            .Observe(cartPublished,
                MessageEndpointObservation.Sender(EndpointDurability.Buffered, usesOutbox: false, "rabbitmq://queue/carts"))
            .Observe(cartPublished,
                MessageEndpointObservation.Listener(EndpointDurability.Durable, usesInbox: true, "rabbitmq://queue/carts") with
                {
                    Ordering = MessageOrdering.OrderedBy,
                    OrderingKey = "CartId",
                });

        #endregion

        return derived;
    }

    public static void Describe(EventModelDescriptor model)
    {
        #region sample_describing_message_delivery

        foreach (var message in model.Messages ?? [])
        {
            // "CartPublished: AtLeastOnce, ordered by CartId", then one "observed …" line per endpoint
            foreach (var line in message.Describe()) Console.WriteLine(line);
        }

        // The disagreements are model-level hotspots, beside the others
        foreach (var hotspot in model.Hotspots.Where(x => x.MessageDisagreement is not null))
        {
            Console.WriteLine($"{hotspot.MessageDisagreement} of {hotspot.MessageType}: {hotspot.Text}");
        }

        #endregion
    }
}
