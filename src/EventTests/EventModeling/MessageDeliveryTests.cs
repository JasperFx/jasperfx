using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace EventTests.EventModeling;

/// <summary>
/// jasperfx#1438. A message type's delivery guarantee and ordering, declared on the model, observed by a derived
/// source, and compared: an endpoint that does not deliver what was declared is a disagreement on the model.
/// </summary>
public class MessageDeliveryTests
{
    public record CartPublished(Guid CartId, decimal Total);

    public record PriceChanged(string Sku, decimal Price);

    public record CartAbandoned(Guid CartId);

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static EventModelDescriptor build(Action<EventModelBuilder> configure)
    {
        var model = new EventModelBuilder();
        configure(model);
        return model.Build("Carts");
    }

    private static readonly JsonSerializerOptions CamelCaseWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static IEnumerable<object[]> Options() =>
    [
        [CamelCaseWire],
        [new JsonSerializerOptions()],
    ];

    // ---- the builder -------------------------------------------------------------------------------

    [Fact]
    public void a_typed_declaration_records_the_guarantee_and_the_key_member()
    {
        var model = build(m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce).OrderedBy(x => x.CartId));

        var message = model.Messages.ShouldNotBeNull().ShouldHaveSingleItem();
        message.MessageType.ShouldBe(T<CartPublished>());
        message.Guarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        message.Ordering.ShouldBe(MessageOrdering.OrderedBy);
        message.OrderingKey.ShouldBe("CartId");
        message.IsDeclared.ShouldBeTrue();
        message.Observations.ShouldBeEmpty();
    }

    [Fact]
    public void a_value_type_key_member_is_read_through_the_boxing_conversion()
    {
        // x => x.Total boxes a decimal, so the body is Convert(x.Total)
        var model = build(m => m.Message<CartPublished>().OrderedBy(x => x.Total));

        model.MessageOf(T<CartPublished>()).ShouldNotBeNull().OrderingKey.ShouldBe("Total");
    }

    [Fact]
    public void a_declaration_by_name_is_for_a_type_that_does_not_exist_yet()
    {
        var model = build(m => m.Message("ExternalInventoryChanged").Delivery(DeliveryGuarantee.EffectivelyOnce).Sequential());

        var message = model.Messages.ShouldNotBeNull().ShouldHaveSingleItem();
        message.MessageType.Name.ShouldBe("ExternalInventoryChanged");
        message.MessageType.AssemblyName.ShouldBeEmpty();
        message.Guarantee.ShouldBe(DeliveryGuarantee.EffectivelyOnce);
        message.Ordering.ShouldBe(MessageOrdering.Sequential);
        message.OrderingKey.ShouldBeNull();
    }

    [Fact]
    public void the_key_member_can_be_named_as_a_string()
    {
        build(m => m.Message<CartPublished>().OrderedBy("CartId")).Messages!.Single().OrderingKey.ShouldBe("CartId");
        build(m => m.Message("CartPublished").OrderedBy(" CartId ")).Messages!.Single().OrderingKey.ShouldBe("CartId");
    }

    [Fact]
    public void unordered_is_the_default_and_declares_nothing()
    {
        var message = build(m => m.Message<CartPublished>().Unordered()).Messages!.Single();

        message.Ordering.ShouldBe(MessageOrdering.Unordered);
        message.Guarantee.ShouldBeNull();
        message.IsDeclared.ShouldBeFalse();
    }

    [Fact]
    public void the_last_ordering_call_wins_and_clears_a_key()
    {
        var message = build(m => m.Message<CartPublished>().OrderedBy(x => x.CartId).Sequential()).Messages!.Single();

        message.Ordering.ShouldBe(MessageOrdering.Sequential);
        message.OrderingKey.ShouldBeNull();
    }

    [Fact]
    public void declaring_the_same_message_again_replaces_the_earlier_declaration()
    {
        var model = build(m =>
        {
            m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce).OrderedBy(x => x.CartId);
            m.Message<PriceChanged>().Delivery(DeliveryGuarantee.FireAndForget);
            m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtMostOnce);
        });

        model.Messages.ShouldNotBeNull().Count.ShouldBe(2);

        // Replaced as a whole, in place: the ordering of the first declaration is gone
        var cart = model.Messages[0];
        cart.MessageType.ShouldBe(T<CartPublished>());
        cart.Guarantee.ShouldBe(DeliveryGuarantee.AtMostOnce);
        cart.Ordering.ShouldBe(MessageOrdering.Unordered);
        cart.OrderingKey.ShouldBeNull();
    }

    [Fact]
    public void a_declaration_by_name_and_one_by_type_are_the_same_message()
    {
        var model = build(m =>
        {
            m.Message("CartPublished").Delivery(DeliveryGuarantee.FireAndForget);
            m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce);
        });

        var message = model.Messages.ShouldNotBeNull().ShouldHaveSingleItem();
        message.MessageType.ShouldBe(T<CartPublished>());
        message.Guarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
    }

    [Fact]
    public void a_key_that_is_not_a_direct_member_is_refused()
    {
        var builder = new EventModelBuilder();

        Should.Throw<ArgumentException>(() => builder.Message<CartPublished>().OrderedBy(x => x.CartId.ToString()));
        Should.Throw<ArgumentException>(() => builder.Message<CartPublished>().OrderedBy(" "));
        Should.Throw<ArgumentException>(() => builder.Message(" "));
    }

    [Fact]
    public void a_model_that_declares_no_message_carries_none()
    {
        build(m => m.Command("PlaceOrder").Emits("OrderPlaced")).Messages.ShouldBeNull();
    }

    // ---- the expected configuration, end by end ---------------------------------------------------

    private static MessageEndpointObservation sender(EndpointDurability durability, bool outbox = false,
        bool? redelivers = null, string? endpoint = null)
        => MessageEndpointObservation.Sender(durability, outbox, endpoint) with { Redelivers = redelivers };

    private static MessageEndpointObservation listener(EndpointDurability durability, bool inbox = false,
        bool deduplicated = false, bool? redelivers = null, string? endpoint = null, bool acksAfterHandling = false)
        => MessageEndpointObservation.Listener(durability, inbox, endpoint) with
        {
            Deduplicated = deduplicated, Redelivers = redelivers, AcknowledgesAfterHandling = acksAfterHandling,
        };

    // An inline or native-ack listener on a broker that redelivers what it does not acknowledge (3.29.1)
    private static MessageEndpointObservation acking(bool deduplicated = false, bool? redelivers = null, string? endpoint = null)
        => listener(EndpointDurability.Inline, deduplicated: deduplicated, redelivers: redelivers, endpoint: endpoint,
            acksAfterHandling: true);

    // A buffered listener that settles each message only once it is handled, such as Kafka's, whose committed offset
    // never passes a record still in its buffer (3.29.2, wolverine#6715)
    private static MessageEndpointObservation bufferedAcking(bool deduplicated = false, bool? redelivers = null,
        string? endpoint = null)
        => listener(EndpointDurability.Buffered, deduplicated: deduplicated, redelivers: redelivers, endpoint: endpoint,
            acksAfterHandling: true);

    public static IEnumerable<object[]> DeliveryCases()
    {
        // AtLeastOnce: durable outbox, durable inbox
        yield return [DeliveryGuarantee.AtLeastOnce, sender(EndpointDurability.Durable, outbox: true), true];
        yield return [DeliveryGuarantee.AtLeastOnce, sender(EndpointDurability.Durable, outbox: false), false];
        yield return [DeliveryGuarantee.AtLeastOnce, sender(EndpointDurability.Buffered, outbox: true), false];
        yield return [DeliveryGuarantee.AtLeastOnce, sender(EndpointDurability.Inline), false];
        yield return [DeliveryGuarantee.AtLeastOnce, listener(EndpointDurability.Durable, inbox: true), true];
        yield return [DeliveryGuarantee.AtLeastOnce, listener(EndpointDurability.Buffered), false];
        yield return [DeliveryGuarantee.AtLeastOnce, listener(EndpointDurability.Durable, inbox: false), false];

        // 3.29.1: a listener that acknowledges after handling, on a broker that redelivers, is at least once on its side
        yield return [DeliveryGuarantee.AtLeastOnce, acking(), true];
        yield return [DeliveryGuarantee.AtLeastOnce, acking(redelivers: true), true];
        yield return [DeliveryGuarantee.AtLeastOnce, listener(EndpointDurability.Inline), false];
        yield return [DeliveryGuarantee.AtLeastOnce, listener(EndpointDurability.Inline, redelivers: true), false];
        // 3.29.2: when the listener acknowledges decides, not its mode. A buffered listener that acknowledges after
        // handling is at least once on its side; one that acknowledges on receipt is not. A sender is not a listener
        yield return [DeliveryGuarantee.AtLeastOnce, bufferedAcking(), true];
        yield return [DeliveryGuarantee.AtLeastOnce, bufferedAcking(redelivers: true), true];
        yield return [DeliveryGuarantee.AtLeastOnce, listener(EndpointDurability.Buffered, acksAfterHandling: false), false];
        yield return [DeliveryGuarantee.AtLeastOnce, sender(EndpointDurability.Inline) with { AcknowledgesAfterHandling = true }, false];
        yield return [DeliveryGuarantee.AtLeastOnce, sender(EndpointDurability.Buffered) with { AcknowledgesAfterHandling = true }, false];
        // The inbox decides a durable listener, whatever it says about acknowledging
        yield return [DeliveryGuarantee.AtLeastOnce, listener(EndpointDurability.Durable, inbox: false, acksAfterHandling: true), false];

        // EffectivelyOnce: the same, plus de-duplication on the listener
        yield return [DeliveryGuarantee.EffectivelyOnce, sender(EndpointDurability.Durable, outbox: true), true];
        yield return [DeliveryGuarantee.EffectivelyOnce, sender(EndpointDurability.Buffered), false];
        yield return [DeliveryGuarantee.EffectivelyOnce, listener(EndpointDurability.Durable, inbox: true, deduplicated: true), true];
        yield return [DeliveryGuarantee.EffectivelyOnce, listener(EndpointDurability.Durable, inbox: true), false];
        yield return [DeliveryGuarantee.EffectivelyOnce, listener(EndpointDurability.Inline, deduplicated: true), false];
        yield return [DeliveryGuarantee.EffectivelyOnce, acking(deduplicated: true), true];
        yield return [DeliveryGuarantee.EffectivelyOnce, acking(), false];
        yield return [DeliveryGuarantee.EffectivelyOnce, bufferedAcking(deduplicated: true), true];
        yield return [DeliveryGuarantee.EffectivelyOnce, bufferedAcking(), false];
        yield return [DeliveryGuarantee.EffectivelyOnce, listener(EndpointDurability.Buffered, deduplicated: true), false];

        // AtMostOnce: an inline sender with no redelivery; an inline or buffered listener that does not retry
        yield return [DeliveryGuarantee.AtMostOnce, sender(EndpointDurability.Inline), true];
        yield return [DeliveryGuarantee.AtMostOnce, sender(EndpointDurability.Inline, redelivers: false), true];
        yield return [DeliveryGuarantee.AtMostOnce, sender(EndpointDurability.Inline, redelivers: true), false];
        yield return [DeliveryGuarantee.AtMostOnce, sender(EndpointDurability.Buffered), false];
        yield return [DeliveryGuarantee.AtMostOnce, sender(EndpointDurability.Durable, outbox: true), false];
        yield return [DeliveryGuarantee.AtMostOnce, listener(EndpointDurability.Inline), true];
        yield return [DeliveryGuarantee.AtMostOnce, listener(EndpointDurability.Buffered), true];
        yield return [DeliveryGuarantee.AtMostOnce, listener(EndpointDurability.Buffered, redelivers: true), false];
        yield return [DeliveryGuarantee.AtMostOnce, listener(EndpointDurability.Durable, inbox: true), false];
        // The broker redelivers to a listener that acknowledges after handling, so it can handle a message twice
        yield return [DeliveryGuarantee.AtMostOnce, acking(), false];
        yield return [DeliveryGuarantee.AtMostOnce, acking(redelivers: false), false];
        yield return [DeliveryGuarantee.AtMostOnce, bufferedAcking(), false];
        yield return [DeliveryGuarantee.AtMostOnce, bufferedAcking(redelivers: false), false];

        // FireAndForget asks nothing of an end: a guarantee is a floor, and every end delivers at least this
        yield return [DeliveryGuarantee.FireAndForget, sender(EndpointDurability.Buffered), true];
        yield return [DeliveryGuarantee.FireAndForget, sender(EndpointDurability.Durable, outbox: true), true];
        yield return [DeliveryGuarantee.FireAndForget, sender(EndpointDurability.Inline), true];
        yield return [DeliveryGuarantee.FireAndForget, listener(EndpointDurability.Buffered), true];
        yield return [DeliveryGuarantee.FireAndForget, listener(EndpointDurability.Durable, inbox: true), true];
        yield return [DeliveryGuarantee.FireAndForget, listener(EndpointDurability.Inline), true];
        yield return [DeliveryGuarantee.FireAndForget, acking(), true];
        yield return [DeliveryGuarantee.FireAndForget, bufferedAcking(), true];
    }

    [Theory]
    [MemberData(nameof(DeliveryCases))]
    public void each_guarantee_expects_its_configuration_of_an_end(DeliveryGuarantee guarantee,
        MessageEndpointObservation observation, bool matches)
    {
        MessageDeliveryDescriptor.Satisfies(guarantee, observation).ShouldBe(matches);
    }

    private static MessageEndpointObservation ordered(MessageOrdering? ordering, string? key = null, string? endpoint = null)
        => MessageEndpointObservation.Listener(EndpointDurability.Durable, usesInbox: true, endpoint) with
        {
            Ordering = ordering, OrderingKey = key,
        };

    public static IEnumerable<object?[]> OrderingCases()
    {
        // Unordered asks for nothing, so nothing disagrees with it
        yield return [MessageOrdering.Unordered, null, ordered(MessageOrdering.Unordered), true];
        yield return [MessageOrdering.Unordered, null, ordered(MessageOrdering.Sequential), true];
        yield return [MessageOrdering.Unordered, null, ordered(MessageOrdering.OrderedBy, "CartId"), true];

        // Sequential needs sequential processing; per-key order is not a total order
        yield return [MessageOrdering.Sequential, null, ordered(MessageOrdering.Sequential), true];
        yield return [MessageOrdering.Sequential, null, ordered(MessageOrdering.Unordered), false];
        yield return [MessageOrdering.Sequential, null, ordered(MessageOrdering.OrderedBy, "CartId"), false];

        // OrderedBy is kept by sequential processing or by partitioning on the same key
        yield return [MessageOrdering.OrderedBy, "CartId", ordered(MessageOrdering.OrderedBy, "CartId"), true];
        yield return [MessageOrdering.OrderedBy, "CartId", ordered(MessageOrdering.OrderedBy, "cartId"), true];
        yield return [MessageOrdering.OrderedBy, "CartId", ordered(MessageOrdering.OrderedBy), true];
        yield return [MessageOrdering.OrderedBy, "CartId", ordered(MessageOrdering.Sequential), true];
        yield return [MessageOrdering.OrderedBy, "CartId", ordered(MessageOrdering.OrderedBy, "CustomerId"), false];
        yield return [MessageOrdering.OrderedBy, "CartId", ordered(MessageOrdering.Unordered), false];

        // An endpoint that reports no order says nothing
        yield return [MessageOrdering.Sequential, null, ordered(null), true];
        yield return [MessageOrdering.OrderedBy, "CartId", ordered(null), true];
    }

    [Theory]
    [MemberData(nameof(OrderingCases))]
    public void each_ordering_expects_its_order_of_an_end(MessageOrdering ordering, string? key,
        MessageEndpointObservation observation, bool matches)
    {
        MessageDeliveryDescriptor.Satisfies(ordering, key, observation).ShouldBe(matches);
    }

    // ---- inferring the guarantee and the order as built --------------------------------------------

    private const string Queue = "rabbitmq://queue/carts";
    private const string Local = "local://carts";
    private const string Topic = "kafka://topic/carts";

    public static IEnumerable<object?[]> GuaranteeInferenceCases()
    {
        // Durable outbox and durable inbox: AtLeastOnce, or EffectivelyOnce with de-duplication
        yield return [new[] { sender(EndpointDurability.Durable, true), listener(EndpointDurability.Durable, true) }, DeliveryGuarantee.AtLeastOnce, null];
        yield return [new[] { sender(EndpointDurability.Durable, true), listener(EndpointDurability.Durable, true, deduplicated: true) }, DeliveryGuarantee.EffectivelyOnce, null];

        // An inline sender with no redelivery, and listeners that do not retry: AtMostOnce
        yield return [new[] { sender(EndpointDurability.Inline), listener(EndpointDurability.Inline) }, DeliveryGuarantee.AtMostOnce, null];
        yield return [new[] { sender(EndpointDurability.Inline, redelivers: false), listener(EndpointDurability.Buffered) }, DeliveryGuarantee.AtMostOnce, null];

        // Buffered on both ends: FireAndForget. A buffered listener that nothing retries would be at most once on
        // its own, so the note names the buffered sender, which may send again
        yield return [new[] { sender(EndpointDurability.Buffered, endpoint: Queue), listener(EndpointDurability.Buffered) },
            DeliveryGuarantee.FireAndForget, "the sender on rabbitmq://queue/carts is buffered"];
        yield return [new[] { sender(EndpointDurability.Buffered), listener(EndpointDurability.Buffered, redelivers: true) },
            DeliveryGuarantee.FireAndForget, null];

        // 3.29.1: an inline listener that acknowledges after handling, on a broker that redelivers, with the durable
        // outbox: AtLeastOnce, or EffectivelyOnce when the listener de-duplicates
        yield return [new[] { sender(EndpointDurability.Durable, true), acking() }, DeliveryGuarantee.AtLeastOnce, null];
        yield return [new[] { sender(EndpointDurability.Durable, true), acking(redelivers: true) }, DeliveryGuarantee.AtLeastOnce, null];
        yield return [new[] { sender(EndpointDurability.Durable, true), acking(deduplicated: true) }, DeliveryGuarantee.EffectivelyOnce, null];
        yield return [new[] { acking() }, DeliveryGuarantee.AtLeastOnce, null];

        // The sender side is unchanged: without the outbox the message may be lost before it reaches the broker, and
        // the broker may redeliver it, so the route is neither at least once nor at most once
        yield return [new[] { sender(EndpointDurability.Inline, endpoint: Queue), acking(endpoint: Queue) },
            DeliveryGuarantee.FireAndForget,
            "the sender on rabbitmq://queue/carts is inline; the listener on rabbitmq://queue/carts may handle it twice when the broker redelivers it"];
        yield return [new[] { sender(EndpointDurability.Buffered, endpoint: Queue), acking(endpoint: Queue) },
            DeliveryGuarantee.FireAndForget, "the sender on rabbitmq://queue/carts is buffered"];

        // 3.29.2: a buffered listener that acknowledges after handling (a Kafka listener) is at least once on its side,
        // and effectively once when it de-duplicates
        yield return [new[] { sender(EndpointDurability.Durable, true), bufferedAcking() }, DeliveryGuarantee.AtLeastOnce, null];
        yield return [new[] { sender(EndpointDurability.Durable, true), bufferedAcking(redelivers: true) }, DeliveryGuarantee.AtLeastOnce, null];
        yield return [new[] { sender(EndpointDurability.Durable, true), bufferedAcking(deduplicated: true) }, DeliveryGuarantee.EffectivelyOnce, null];
        yield return [new[] { bufferedAcking() }, DeliveryGuarantee.AtLeastOnce, null];
        yield return [new[] { sender(EndpointDurability.Durable, true), bufferedAcking(endpoint: Topic), acking(deduplicated: true, endpoint: Queue) },
            DeliveryGuarantee.AtLeastOnce, "the listener on kafka://topic/carts does not de-duplicate"];
        yield return [new[] { sender(EndpointDurability.Inline, endpoint: Topic), bufferedAcking(endpoint: Topic) },
            DeliveryGuarantee.FireAndForget,
            "the sender on kafka://topic/carts is inline; the listener on kafka://topic/carts may handle it twice when the broker redelivers it"];

        // A buffered listener that acknowledges on receipt stays lossy: FireAndForget behind the outbox, AtMostOnce
        // when nothing retries
        yield return [new[] { sender(EndpointDurability.Durable, true), listener(EndpointDurability.Buffered, acksAfterHandling: false, endpoint: Local) },
            DeliveryGuarantee.FireAndForget,
            "the listener on local://carts is buffered; the sender may send it twice from the outbox"];
        yield return [new[] { sender(EndpointDurability.Inline, redelivers: false), listener(EndpointDurability.Buffered, acksAfterHandling: false) },
            DeliveryGuarantee.AtMostOnce, null];

        // The ends disagree: the weakest link decides, and the note names it
        yield return [new[] { sender(EndpointDurability.Durable, true, endpoint: Queue), listener(EndpointDurability.Buffered, endpoint: Local) },
            DeliveryGuarantee.FireAndForget,
            "the listener on local://carts is buffered; the sender on rabbitmq://queue/carts may send it twice from the outbox"];
        yield return [new[] { sender(EndpointDurability.Durable, true, endpoint: Queue), listener(EndpointDurability.Buffered, redelivers: true, endpoint: Local) },
            DeliveryGuarantee.FireAndForget, "the listener on local://carts is buffered and retries"];
        yield return [new[] { sender(EndpointDurability.Buffered, endpoint: Queue), listener(EndpointDurability.Durable, true, endpoint: Queue) },
            DeliveryGuarantee.FireAndForget, "the sender on rabbitmq://queue/carts is buffered"];
        // An end that can lose the message on a route where another can deliver it twice: neither at least once nor at
        // most once, and the note names both
        yield return [new[] { sender(EndpointDurability.Durable, true, endpoint: Queue), listener(EndpointDurability.Inline, endpoint: Local) },
            DeliveryGuarantee.FireAndForget,
            "the listener on local://carts is inline; the sender on rabbitmq://queue/carts may send it twice from the outbox"];
        yield return [new[] { sender(EndpointDurability.Inline, endpoint: Queue), listener(EndpointDurability.Durable, true, endpoint: Queue) },
            DeliveryGuarantee.FireAndForget,
            "the sender on rabbitmq://queue/carts is inline; the listener on rabbitmq://queue/carts may handle it twice from the inbox"];
        yield return [new[] { sender(EndpointDurability.Inline), listener(EndpointDurability.Inline, redelivers: true, endpoint: Local) },
            DeliveryGuarantee.FireAndForget, "the listener on local://carts is inline and retries"];
        yield return [new[] { sender(EndpointDurability.Durable, false, endpoint: Queue), listener(EndpointDurability.Durable, true) },
            DeliveryGuarantee.FireAndForget, "the sender on rabbitmq://queue/carts is durable but does not use the outbox"];
        yield return [new[] { sender(EndpointDurability.Durable, true), listener(EndpointDurability.Durable, true, endpoint: Queue), listener(EndpointDurability.Durable, true, deduplicated: true, endpoint: Local) },
            DeliveryGuarantee.AtLeastOnce, "the listener on rabbitmq://queue/carts does not de-duplicate"];

        // One end observed: that end decides
        yield return [new[] { sender(EndpointDurability.Durable, true) }, DeliveryGuarantee.AtLeastOnce, null];
        yield return [new[] { sender(EndpointDurability.Buffered) }, DeliveryGuarantee.FireAndForget, null];
        yield return [new[] { listener(EndpointDurability.Durable, true, deduplicated: true) }, DeliveryGuarantee.EffectivelyOnce, null];
        yield return [new[] { listener(EndpointDurability.Inline) }, DeliveryGuarantee.AtMostOnce, null];
        yield return [new[] { listener(EndpointDurability.Buffered) }, DeliveryGuarantee.AtMostOnce, null];
        yield return [new[] { listener(EndpointDurability.Buffered, redelivers: true) }, DeliveryGuarantee.FireAndForget, null];

        // An acknowledging listener without de-duplication next to one with it: the one without decides
        yield return [new[] { sender(EndpointDurability.Durable, true), acking(endpoint: Queue), acking(deduplicated: true, endpoint: Local) },
            DeliveryGuarantee.AtLeastOnce, "the listener on rabbitmq://queue/carts does not de-duplicate"];
    }

    [Theory]
    [MemberData(nameof(GuaranteeInferenceCases))]
    public void the_guarantee_is_inferred_from_the_configuration_with_the_weakest_link_deciding(
        MessageEndpointObservation[] observations, DeliveryGuarantee expected, string? note)
    {
        var message = MessageDeliveryDescriptor.Observed(T<CartPublished>(), observations);

        message.InferredGuarantee.ShouldBe(expected);
        message.InferredGuaranteeNote.ShouldBe(note);
        message.GuaranteeSource.ShouldBe(MessageFactSource.Inferred);
        message.EffectiveGuarantee.ShouldBe(expected);
        message.Disagreements().ShouldBeEmpty();
    }

    public static IEnumerable<object?[]> OrderingInferenceCases()
    {
        yield return [new[] { ordered(MessageOrdering.Sequential) }, MessageOrdering.Sequential, null, null];
        yield return [new[] { ordered(MessageOrdering.OrderedBy, "CartId") }, MessageOrdering.OrderedBy, "CartId", null];
        yield return [new[] { ordered(MessageOrdering.Unordered) }, MessageOrdering.Unordered, null, null];

        // A listener that reports nothing processes in parallel
        yield return [new[] { ordered(null) }, MessageOrdering.Unordered, null, null];

        // A Kafka partition key on the sender, a sequential listener: ordered per key
        yield return [new[] { sender(EndpointDurability.Durable, true, endpoint: "kafka://topic/carts") with { Ordering = MessageOrdering.OrderedBy, OrderingKey = "CartId" }, ordered(MessageOrdering.Sequential) },
            MessageOrdering.OrderedBy, "CartId", "the sender on kafka://topic/carts only keeps order per CartId"];

        // The weakest endpoint decides
        yield return [new[] { ordered(MessageOrdering.Sequential, endpoint: Queue), ordered(MessageOrdering.Unordered, endpoint: Local) },
            MessageOrdering.Unordered, null, "the listener on local://carts processes in parallel"];
        yield return [new[] { ordered(MessageOrdering.OrderedBy, "CartId"), ordered(MessageOrdering.OrderedBy, "CustomerId") },
            MessageOrdering.Unordered, null, "the endpoints partition by different members: CartId, CustomerId"];
    }

    [Theory]
    [MemberData(nameof(OrderingInferenceCases))]
    public void the_ordering_is_inferred_from_the_configuration(MessageEndpointObservation[] observations,
        MessageOrdering expected, string? key, string? note)
    {
        var message = MessageDeliveryDescriptor.Observed(T<CartPublished>(), observations);

        message.InferredOrdering.ShouldBe(expected);
        message.InferredOrderingKey.ShouldBe(key);
        message.InferredOrderingNote.ShouldBe(note);
        message.OrderingSource.ShouldBe(MessageFactSource.Inferred);
        message.EffectiveOrdering.ShouldBe(expected);
        message.EffectiveOrderingKey.ShouldBe(key);
    }

    [Fact]
    public void a_message_that_never_leaves_the_process_has_nothing_inferred()
    {
        var message = build(m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce).Sequential()).Messages!.Single();

        message.InferredGuarantee.ShouldBeNull();
        message.InferredOrdering.ShouldBeNull();
        message.GuaranteeSource.ShouldBe(MessageFactSource.Declared);
        message.OrderingSource.ShouldBe(MessageFactSource.Declared);
        message.Disagreements().ShouldBeEmpty();

        new MessageDeliveryDescriptor(T<CartPublished>()).GuaranteeSource.ShouldBeNull();
    }

    [Fact]
    public void a_lone_sender_leaves_order_to_whoever_receives_the_message()
    {
        MessageDeliveryDescriptor.Observed(T<CartPublished>(), sender(EndpointDurability.Durable, true))
            .InferredOrdering.ShouldBeNull();
    }

    // ---- comparing the declaration with the inference ----------------------------------------------

    private static readonly MessageEndpointObservation[] AtLeastOnceEnds =
        [sender(EndpointDurability.Durable, true, endpoint: Queue), listener(EndpointDurability.Durable, true, endpoint: Queue)];

    private static readonly MessageEndpointObservation[] EffectivelyOnceEnds =
        [sender(EndpointDurability.Durable, true, endpoint: Queue), listener(EndpointDurability.Durable, true, deduplicated: true, endpoint: Queue)];

    private static readonly MessageEndpointObservation[] AtMostOnceEnds =
        [sender(EndpointDurability.Inline, endpoint: Queue), listener(EndpointDurability.Inline, endpoint: Queue)];

    private static readonly MessageEndpointObservation[] FireAndForgetEnds =
        [sender(EndpointDurability.Buffered, endpoint: Local), listener(EndpointDurability.Buffered, endpoint: Local)];

    private static readonly MessageEndpointObservation[] BufferedSenderEnds =
        [sender(EndpointDurability.Buffered, endpoint: Queue), listener(EndpointDurability.Durable, true, endpoint: Queue)];

    // 3.29.1: the durable outbox and an inline listener that acknowledges after handling on a broker that redelivers
    private static readonly MessageEndpointObservation[] AcknowledgingEnds =
        [sender(EndpointDurability.Durable, true, endpoint: Queue), acking(endpoint: Queue)];

    private static readonly MessageEndpointObservation[] BufferedListenerEnds =
        [sender(EndpointDurability.Durable, true, endpoint: Queue), listener(EndpointDurability.Buffered, endpoint: Local)];

    public static IEnumerable<object?[]> DeclaredAgainstInferredCases()
    {
        yield return [DeliveryGuarantee.AtLeastOnce, AtLeastOnceEnds, null];
        yield return [DeliveryGuarantee.AtLeastOnce, EffectivelyOnceEnds, null];
        yield return [DeliveryGuarantee.AtLeastOnce, BufferedSenderEnds,
            "Delivery of CartPublished: declared AtLeastOnce, but the configuration delivers FireAndForget: the sender on rabbitmq://queue/carts is buffered"];
        yield return [DeliveryGuarantee.AtLeastOnce, AcknowledgingEnds, null];
        yield return [DeliveryGuarantee.AtLeastOnce, BufferedListenerEnds,
            "Delivery of CartPublished: declared AtLeastOnce, but the configuration delivers FireAndForget: the listener on " +
            "local://carts is buffered; the sender on rabbitmq://queue/carts may send it twice from the outbox"];

        yield return [DeliveryGuarantee.EffectivelyOnce, EffectivelyOnceEnds, null];
        yield return [DeliveryGuarantee.EffectivelyOnce, AtLeastOnceEnds,
            "Delivery of CartPublished: declared EffectivelyOnce, but the configuration delivers AtLeastOnce: observed " +
            "sender rabbitmq://queue/carts: Durable, outbox; listener rabbitmq://queue/carts: Durable, inbox"];

        // A guarantee is a floor, except AtMostOnce: any redelivery can process the message twice, so a durable or
        // redelivering route still disagrees with it
        yield return [DeliveryGuarantee.AtMostOnce, AtMostOnceEnds, null];
        yield return [DeliveryGuarantee.AtMostOnce, AtLeastOnceEnds,
            "Delivery of CartPublished: declared AtMostOnce, but the configuration delivers AtLeastOnce: observed " +
            "sender rabbitmq://queue/carts: Durable, outbox; listener rabbitmq://queue/carts: Durable, inbox"];
        yield return [DeliveryGuarantee.AtMostOnce, EffectivelyOnceEnds,
            "Delivery of CartPublished: declared AtMostOnce, but the configuration delivers EffectivelyOnce: observed " +
            "sender rabbitmq://queue/carts: Durable, outbox; listener rabbitmq://queue/carts: Durable, inbox, deduplicated"];
        yield return [DeliveryGuarantee.AtMostOnce, AcknowledgingEnds,
            "Delivery of CartPublished: declared AtMostOnce, but the configuration delivers AtLeastOnce: observed " +
            "sender rabbitmq://queue/carts: Durable, outbox; listener rabbitmq://queue/carts: Inline, no inbox, acks after handling"];
        yield return [DeliveryGuarantee.AtMostOnce, FireAndForgetEnds,
            "Delivery of CartPublished: declared AtMostOnce, but the configuration delivers FireAndForget: the sender on local://carts is buffered"];

        // FireAndForget asks for nothing, so no configuration disagrees with it: the overhead shows in the inferred value
        yield return [DeliveryGuarantee.FireAndForget, FireAndForgetEnds, null];
        yield return [DeliveryGuarantee.FireAndForget, AtMostOnceEnds, null];
        yield return [DeliveryGuarantee.FireAndForget, AtLeastOnceEnds, null];
        yield return [DeliveryGuarantee.FireAndForget, EffectivelyOnceEnds, null];
        yield return [DeliveryGuarantee.FireAndForget, AcknowledgingEnds, null];

        // AtLeastOnce is kept by EffectivelyOnce, not by AtMostOnce
        yield return [DeliveryGuarantee.AtLeastOnce, AtMostOnceEnds,
            "Delivery of CartPublished: declared AtLeastOnce, but the configuration delivers AtMostOnce: observed " +
            "sender rabbitmq://queue/carts: Inline, no outbox; listener rabbitmq://queue/carts: Inline, no inbox"];
        yield return [DeliveryGuarantee.EffectivelyOnce, AcknowledgingEnds,
            "Delivery of CartPublished: declared EffectivelyOnce, but the configuration delivers AtLeastOnce: observed " +
            "sender rabbitmq://queue/carts: Durable, outbox; listener rabbitmq://queue/carts: Inline, no inbox, acks after handling"];
    }

    [Theory]
    [InlineData(DeliveryGuarantee.FireAndForget, DeliveryGuarantee.FireAndForget, true)]
    [InlineData(DeliveryGuarantee.FireAndForget, DeliveryGuarantee.AtMostOnce, true)]
    [InlineData(DeliveryGuarantee.FireAndForget, DeliveryGuarantee.AtLeastOnce, true)]
    [InlineData(DeliveryGuarantee.FireAndForget, DeliveryGuarantee.EffectivelyOnce, true)]
    [InlineData(DeliveryGuarantee.AtMostOnce, DeliveryGuarantee.FireAndForget, false)]
    [InlineData(DeliveryGuarantee.AtMostOnce, DeliveryGuarantee.AtMostOnce, true)]
    [InlineData(DeliveryGuarantee.AtMostOnce, DeliveryGuarantee.AtLeastOnce, false)]
    [InlineData(DeliveryGuarantee.AtMostOnce, DeliveryGuarantee.EffectivelyOnce, false)]
    [InlineData(DeliveryGuarantee.AtLeastOnce, DeliveryGuarantee.FireAndForget, false)]
    [InlineData(DeliveryGuarantee.AtLeastOnce, DeliveryGuarantee.AtMostOnce, false)]
    [InlineData(DeliveryGuarantee.AtLeastOnce, DeliveryGuarantee.AtLeastOnce, true)]
    [InlineData(DeliveryGuarantee.AtLeastOnce, DeliveryGuarantee.EffectivelyOnce, true)]
    [InlineData(DeliveryGuarantee.EffectivelyOnce, DeliveryGuarantee.FireAndForget, false)]
    [InlineData(DeliveryGuarantee.EffectivelyOnce, DeliveryGuarantee.AtMostOnce, false)]
    [InlineData(DeliveryGuarantee.EffectivelyOnce, DeliveryGuarantee.AtLeastOnce, false)]
    [InlineData(DeliveryGuarantee.EffectivelyOnce, DeliveryGuarantee.EffectivelyOnce, true)]
    public void a_guarantee_is_a_floor_except_at_most_once(DeliveryGuarantee declared, DeliveryGuarantee inferred, bool kept)
    {
        MessageDeliveryDescriptor.InferredSatisfies(declared, inferred).ShouldBe(kept);
    }

    [Fact]
    public void an_inline_listener_with_the_durable_outbox_is_at_least_once()
    {
        var message = new MessageDeliveryDescriptor(T<CartPublished>())
        {
            Guarantee = DeliveryGuarantee.AtLeastOnce,
            Observations = [sender(EndpointDurability.Durable, true, endpoint: Queue), acking(endpoint: Queue)],
        };

        message.InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        message.InferredGuaranteeNote.ShouldBeNull();
        message.Disagreements().ShouldBeEmpty();
    }

    [Fact]
    public void a_buffered_listener_is_fire_and_forget()
    {
        var message = new MessageDeliveryDescriptor(T<CartPublished>())
        {
            Guarantee = DeliveryGuarantee.AtLeastOnce,
            Observations = [sender(EndpointDurability.Durable, true, endpoint: Queue), listener(EndpointDurability.Buffered, endpoint: Local)],
        };

        message.InferredGuarantee.ShouldBe(DeliveryGuarantee.FireAndForget);
        message.Disagreements().ShouldHaveSingleItem().MessageDisagreement.ShouldBe(MessageDisagreement.Delivery);
    }

    [Fact]
    public void at_most_once_on_a_durable_route_is_a_disagreement()
    {
        var message = new MessageDeliveryDescriptor(T<CartPublished>())
        {
            Guarantee = DeliveryGuarantee.AtMostOnce, Observations = AtLeastOnceEnds,
        };

        message.Disagreements().ShouldHaveSingleItem().LosingClaim!.Value.ShouldBe("AtMostOnce");
    }

    [Fact]
    public void fire_and_forget_on_a_durable_route_is_not_a_disagreement_and_still_shows_the_inferred_value()
    {
        var message = new MessageDeliveryDescriptor(T<CartPublished>())
        {
            Guarantee = DeliveryGuarantee.FireAndForget, Observations = AtLeastOnceEnds,
        };

        message.Disagreements().ShouldBeEmpty();
        message.InferredGuarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        message.Describe().ShouldBe(
        [
            "CartPublished: FireAndForget",
            "inferred AtLeastOnce, unordered",
            "observed sender rabbitmq://queue/carts: Durable, outbox",
            "observed listener rabbitmq://queue/carts: Durable, inbox",
        ]);
    }

    [Fact]
    public void a_stronger_ordering_than_declared_is_not_a_disagreement()
    {
        var sequential = new MessageDeliveryDescriptor(T<CartPublished>())
        {
            Ordering = MessageOrdering.OrderedBy, OrderingKey = "CartId", Observations = [ordered(MessageOrdering.Sequential)],
        };
        sequential.Disagreements().ShouldBeEmpty();

        var partitioned = new MessageDeliveryDescriptor(T<CartPublished>())
        {
            Ordering = MessageOrdering.OrderedBy, OrderingKey = "CartId", Observations = [ordered(MessageOrdering.OrderedBy, "CartId")],
        };
        partitioned.Disagreements().ShouldBeEmpty();

        // Unordered asks for nothing; a sequential endpoint keeps it, and so does a partitioned one
        MessageDeliveryDescriptor.InferredSatisfies(MessageOrdering.Unordered, null, MessageOrdering.Sequential, null).ShouldBeTrue();
        MessageDeliveryDescriptor.InferredSatisfies(MessageOrdering.Unordered, null, MessageOrdering.OrderedBy, "CartId").ShouldBeTrue();

        // A weaker one is
        MessageDeliveryDescriptor.InferredSatisfies(MessageOrdering.Sequential, null, MessageOrdering.OrderedBy, "CartId").ShouldBeFalse();
        MessageDeliveryDescriptor.InferredSatisfies(MessageOrdering.OrderedBy, "CartId", MessageOrdering.Unordered, null).ShouldBeFalse();
    }

    [Fact]
    public void acknowledging_after_handling_is_off_the_wire_for_an_older_reader_and_false_when_missing()
    {
        var observation = acking(endpoint: Queue);
        var json = JsonSerializer.Serialize(observation, CamelCaseWire);
        json.ShouldContain("\"acknowledgesAfterHandling\":true");
        JsonSerializer.Deserialize<MessageEndpointObservation>(json, CamelCaseWire).ShouldBe(observation);

        // What a 3.29.0 source writes has no such member, and reads as a listener that does not
        var older = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        older.Remove("acknowledgesAfterHandling");
        JsonSerializer.Deserialize<MessageEndpointObservation>(older.ToJsonString(), CamelCaseWire)!
            .AcknowledgesAfterHandling.ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(DeclaredAgainstInferredCases))]
    public void a_declared_guarantee_the_configuration_does_not_deliver_is_a_disagreement(DeliveryGuarantee declared,
        MessageEndpointObservation[] observations, string? text)
    {
        var message = new MessageDeliveryDescriptor(T<CartPublished>()) { Guarantee = declared, Observations = observations };
        message.GuaranteeSource.ShouldBe(MessageFactSource.DeclaredAndInferred);
        message.EffectiveGuarantee.ShouldBe(declared);

        var disagreements = message.Disagreements();
        if (text is null)
        {
            disagreements.ShouldBeEmpty();
            return;
        }

        var hotspot = disagreements.ShouldHaveSingleItem();
        hotspot.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
        hotspot.MessageDisagreement.ShouldBe(MessageDisagreement.Delivery);
        hotspot.MessageType.ShouldBe(nameof(CartPublished));
        hotspot.Role.ShouldBeNull();
        hotspot.Text.ShouldBe(text);
        hotspot.WinningClaim!.Provenance.ShouldBe(EventModelProvenance.Derived);
        hotspot.WinningClaim.Value.ShouldStartWith(message.InferredGuarantee.ToString()!);
        hotspot.LosingClaim.ShouldBe(new EventModelClaim(EventModelProvenance.Declared, declared.ToString()));
    }

    public static IEnumerable<object?[]> DeclaredOrderingAgainstInferredCases()
    {
        // Unordered asks for nothing
        yield return [MessageOrdering.Unordered, null, ordered(MessageOrdering.Sequential), null];
        yield return [MessageOrdering.Unordered, null, ordered(MessageOrdering.Unordered), null];

        yield return [MessageOrdering.Sequential, null, ordered(MessageOrdering.Sequential), null];
        yield return [MessageOrdering.Sequential, null, ordered(MessageOrdering.Unordered, endpoint: Local),
            "Ordering of CartPublished: declared sequential, but the configuration is unordered: observed " +
            "listener local://carts: Durable, inbox, unordered"];
        yield return [MessageOrdering.Sequential, null, ordered(MessageOrdering.OrderedBy, "CartId", Local),
            "Ordering of CartPublished: declared sequential, but the configuration is ordered by CartId: observed " +
            "listener local://carts: Durable, inbox, ordered by CartId"];

        yield return [MessageOrdering.OrderedBy, "CartId", ordered(MessageOrdering.OrderedBy, "CartId"), null];
        yield return [MessageOrdering.OrderedBy, "CartId", ordered(MessageOrdering.Sequential), null];
        yield return [MessageOrdering.OrderedBy, "CartId", ordered(MessageOrdering.OrderedBy, "CustomerId", Local),
            "Ordering of CartPublished: declared ordered by CartId, but the configuration is ordered by CustomerId: observed " +
            "listener local://carts: Durable, inbox, ordered by CustomerId"];
        yield return [MessageOrdering.OrderedBy, "CartId", ordered(null, endpoint: Local),
            "Ordering of CartPublished: declared ordered by CartId, but the configuration is unordered: observed " +
            "listener local://carts: Durable, inbox"];
    }

    [Theory]
    [MemberData(nameof(DeclaredOrderingAgainstInferredCases))]
    public void a_declared_ordering_the_configuration_does_not_keep_is_a_disagreement(MessageOrdering declared, string? key,
        MessageEndpointObservation observation, string? text)
    {
        var message = new MessageDeliveryDescriptor(T<CartPublished>())
        {
            Ordering = declared, OrderingKey = key, Observations = [observation],
        };

        var disagreements = message.Disagreements();
        if (text is null)
        {
            disagreements.ShouldBeEmpty();
            return;
        }

        var hotspot = disagreements.ShouldHaveSingleItem();
        hotspot.MessageDisagreement.ShouldBe(MessageDisagreement.Ordering);
        hotspot.Text.ShouldBe(text);
        hotspot.LosingClaim!.Value.ShouldBe(MessageDeliveryDescriptor.DescribeOrdering(declared, key));
    }

    [Fact]
    public void a_message_nobody_declared_has_no_disagreement_however_it_is_configured()
    {
        var observed = MessageDeliveryDescriptor.Observed(T<CartPublished>(),
            sender(EndpointDurability.Inline, redelivers: true), ordered(MessageOrdering.Unordered));

        observed.IsDeclared.ShouldBeFalse();
        observed.InferredGuarantee.ShouldBe(DeliveryGuarantee.FireAndForget);
        observed.Disagreements().ShouldBeEmpty();
    }

    [Fact]
    public void one_message_can_disagree_about_delivery_and_ordering_at_once()
    {
        var declared = new MessageDeliveryDescriptor(T<CartPublished>())
        {
            Guarantee = DeliveryGuarantee.AtLeastOnce,
            Ordering = MessageOrdering.Sequential,
            Observations = [MessageEndpointObservation.Listener(EndpointDurability.Buffered, endpoint: "local://carts") with { Ordering = MessageOrdering.Unordered }],
        };

        declared.Disagreements().Select(x => x.MessageDisagreement)
            .ShouldBe([MessageDisagreement.Delivery, MessageDisagreement.Ordering]);
    }

    // ---- merging a declaration with what a derived source observes ---------------------------------

    private static EventModelDescriptor declaredModel() => build(m =>
    {
        m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce).OrderedBy(x => x.CartId);
        m.Message<PriceChanged>().Delivery(DeliveryGuarantee.FireAndForget);
    }).WithProvenance(EventModelProvenance.Declared);

    private static EventModelDescriptor derivedModel() => new EventModelDescriptor("Carts", [])
        .Observe(T<CartPublished>(), MessageEndpointObservation.Sender(EndpointDurability.Buffered, endpoint: "rabbitmq://queue/carts"))
        .Observe(T<CartPublished>(), MessageEndpointObservation.Listener(EndpointDurability.Durable, true, "rabbitmq://queue/carts")
            with { Ordering = MessageOrdering.OrderedBy, OrderingKey = "CartId" })
        .Observe(T<PriceChanged>(), MessageEndpointObservation.Sender(EndpointDurability.Buffered, endpoint: "local://prices"))
        // Nobody declared CartAbandoned, so however it goes, it is not a disagreement
        .Observe(T<CartAbandoned>(), MessageEndpointObservation.Sender(EndpointDurability.Inline, endpoint: "local://abandoned"))
        .WithProvenance(EventModelProvenance.Derived);

    [Fact]
    public void the_merge_folds_the_declaration_and_the_observations_into_one_message()
    {
        var merged = EventModelDescriptor.Merge("Carts", [declaredModel(), derivedModel()]);

        var cart = merged.MessageOf(T<CartPublished>()).ShouldNotBeNull();
        cart.Guarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        cart.Ordering.ShouldBe(MessageOrdering.OrderedBy);
        cart.OrderingKey.ShouldBe("CartId");
        cart.Provenance.ShouldBe(EventModelProvenance.Declared);
        cart.Observations.Count.ShouldBe(2);
        cart.Observations.ShouldAllBe(x => x.Provenance == EventModelProvenance.Derived);

        merged.Messages.ShouldNotBeNull().Select(x => x.MessageType.Name)
            .ShouldBe([nameof(CartPublished), nameof(PriceChanged), nameof(CartAbandoned)]);
    }

    [Fact]
    public void the_merge_records_the_configuration_that_breaks_a_declaration_on_the_model()
    {
        // Either order: the rung decides, not the registration order
        foreach (var merged in new[]
                 {
                     EventModelDescriptor.Merge("Carts", [declaredModel(), derivedModel()]),
                     EventModelDescriptor.Merge("Carts", [derivedModel(), declaredModel()]),
                 })
        {
            var hotspot = merged.Hotspots.ShouldHaveSingleItem();
            hotspot.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
            hotspot.MessageDisagreement.ShouldBe(MessageDisagreement.Delivery);
            hotspot.MessageType.ShouldBe(nameof(CartPublished));
            hotspot.Text.ShouldBe("Delivery of CartPublished: declared AtLeastOnce, but the configuration delivers " +
                                  "FireAndForget: the sender on rabbitmq://queue/carts is buffered");
        }
    }

    [Fact]
    public void merging_a_merged_model_again_does_not_repeat_the_disagreement()
    {
        var once = EventModelDescriptor.Merge("Carts", [declaredModel(), derivedModel()]);

        EventModelDescriptor.Merge("Carts", [once]).Hotspots.Count.ShouldBe(1);
    }

    [Fact]
    public void two_declarations_that_differ_keep_the_first_and_record_the_other()
    {
        var first = build(m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce).Sequential());
        var second = build(m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.FireAndForget).OrderedBy(x => x.CartId));

        var merged = EventModelDescriptor.Merge("Carts", [first, second]);

        var cart = merged.Messages!.Single();
        cart.Guarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        cart.Ordering.ShouldBe(MessageOrdering.Sequential);

        merged.Hotspots.Select(x => x.MessageDisagreement).ShouldBe([MessageDisagreement.Delivery, MessageDisagreement.Ordering]);
        merged.Hotspots[0].Text.ShouldBe("Delivery of CartPublished: two Declared sources disagree — kept AtLeastOnce, dropped FireAndForget");
        merged.Hotspots[1].Text.ShouldBe("Ordering of CartPublished: two Declared sources disagree — kept sequential, dropped ordered by CartId");
    }

    [Fact]
    public void a_declaration_on_a_higher_rung_wins_over_a_lower_one()
    {
        var declared = build(m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.FireAndForget));
        var specified = build(m => m.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce))
            .WithProvenance(EventModelProvenance.Specified);

        var merged = EventModelDescriptor.Merge("Carts", [declared, specified]);

        merged.Messages!.Single().Guarantee.ShouldBe(DeliveryGuarantee.AtLeastOnce);
        merged.Hotspots.ShouldHaveSingleItem().WinningClaim!.Provenance.ShouldBe(EventModelProvenance.Specified);
    }

    [Fact]
    public void a_declaration_by_name_meets_the_real_type_a_source_observes()
    {
        var declared = build(m => m.Message("CartPublished").Delivery(DeliveryGuarantee.AtMostOnce));

        var merged = EventModelDescriptor.Merge("Carts", [declared, derivedModel()]);

        var cart = merged.MessageOf(T<CartPublished>()).ShouldNotBeNull();
        cart.MessageType.ShouldBe(T<CartPublished>());
        cart.Guarantee.ShouldBe(DeliveryGuarantee.AtMostOnce);
        cart.GuaranteeSource.ShouldBe(MessageFactSource.DeclaredAndInferred);

        merged.Hotspots.ShouldHaveSingleItem().Text
            .ShouldBe("Delivery of CartPublished: declared AtMostOnce, but the configuration delivers FireAndForget: " +
                      "the sender on rabbitmq://queue/carts is buffered");
    }

    [Fact]
    public void with_nothing_declared_the_inferred_value_is_the_models_answer()
    {
        var merged = EventModelDescriptor.Merge("Carts", [declaredModel(), derivedModel()]);

        var abandoned = merged.MessageOf(T<CartAbandoned>()).ShouldNotBeNull();
        abandoned.Guarantee.ShouldBeNull();
        abandoned.InferredGuarantee.ShouldBe(DeliveryGuarantee.AtMostOnce);
        abandoned.GuaranteeSource.ShouldBe(MessageFactSource.Inferred);
        abandoned.EffectiveGuarantee.ShouldBe(DeliveryGuarantee.AtMostOnce);

        // A declaration the configuration delivers is confirmed
        var price = merged.MessageOf(T<PriceChanged>()).ShouldNotBeNull();
        price.GuaranteeSource.ShouldBe(MessageFactSource.DeclaredAndInferred);
        price.InferredGuarantee.ShouldBe(price.Guarantee);
    }

    [Fact]
    public void a_model_without_messages_merges_to_none()
    {
        EventModelDescriptor.Merge("Carts", [new EventModelDescriptor("Carts", [EventModelSliceDescriptor.Named("Place")])])
            .Messages.ShouldBeNull();
    }

    [Fact]
    public void observing_the_same_endpoint_twice_records_it_once()
    {
        var observation = MessageEndpointObservation.Sender(EndpointDurability.Durable, true, "local://carts");

        var model = new EventModelDescriptor("Carts", []).Observe(T<CartPublished>(), observation).Observe(T<CartPublished>(), observation);

        model.Messages!.Single().Observations.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_definition_and_a_derived_source_assemble_through_discovery_with_the_disagreement()
    {
        var services = new ServiceCollection()
            .AddEventModel<CartsModel>()
            .AddEventModelSource(new ObservingSource())
            .BuildServiceProvider();

        var model = (await EventModelDiscovery.AssembleAsync(services, TestContext.Current.CancellationToken)).Single();

        model.MessageOf(T<CartPublished>()).ShouldNotBeNull().Observations.Count.ShouldBe(2);
        model.Hotspots.ShouldHaveSingleItem().MessageDisagreement.ShouldBe(MessageDisagreement.Delivery);
    }

    // Stands in for Wolverine: reports what it observes of each message type, and declares nothing
    private class ObservingSource : IEventModelDefinitionSource
    {
        public Uri Subject => new("wolverine://carts");

        public EventModelProvenance Provenance => EventModelProvenance.Derived;

        public Task<EventModelDescriptor?> TryCreateAsync(IServiceProvider services, CancellationToken token)
            => Task.FromResult<EventModelDescriptor?>(derivedModel());
    }

    public class CartsModel : EventModelDefinition
    {
        public override string Name => "Carts";

        public override void Configure(EventModelBuilder model)
        {
            model.Message<CartPublished>().Delivery(DeliveryGuarantee.AtLeastOnce).OrderedBy(x => x.CartId);
        }
    }

    // ---- the wire ----------------------------------------------------------------------------------

    private static EventModelDescriptor wireModel() => EventModelDescriptor.Merge("Carts",
    [
        declaredModel(),
        derivedModel().Observe(T<CartPublished>(),
            MessageEndpointObservation.Sender(EndpointDurability.Inline) with { Redelivers = false, Ordering = MessageOrdering.Sequential }),
        new EventModelDescriptor("Carts", [EventModelSliceDescriptor.Named("Checkout") with
        {
            Hotspots = [HotspotDescriptor.UndeclaredDelivery(nameof(CartAbandoned))],
        }]),
    ]);

    [Theory]
    [MemberData(nameof(Options))]
    public void messages_and_their_disagreements_round_trip(JsonSerializerOptions options)
    {
        var model = wireModel();
        model.Hotspots.ShouldHaveSingleItem().MessageDisagreement.ShouldBe(MessageDisagreement.Delivery);

        var back = JsonSerializer.Deserialize<EventModelDescriptor>(JsonSerializer.Serialize(model, options), options)!;

        back.Messages.ShouldNotBeNull().ShouldBe(model.Messages!);
        back.Hotspots.ShouldBe(model.Hotspots);
        back.Slices.Single().Hotspots.ShouldBe(model.Slices.Single().Hotspots);

        // The inference is recomputed from the observations that came back, and agrees
        back.Messages![0].DescribeInference().ShouldBe(model.Messages![0].DescribeInference());
        back.Messages[0].GuaranteeSource.ShouldBe(MessageFactSource.DeclaredAndInferred);

        // Merging what came back reaches the same answer
        EventModelDescriptor.Merge("Carts", [back]).Hotspots.ShouldBe(model.Hotspots);
    }

    [Fact]
    public void an_inference_on_the_wire_is_ignored_and_recomputed()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(wireModel(), CamelCaseWire))!;
        node["messages"]![0]!["inferredGuarantee"] = "effectivelyOnce";

        var back = JsonSerializer.Deserialize<EventModelDescriptor>(node.ToJsonString(), CamelCaseWire)!;

        back.Messages![0].InferredGuarantee.ShouldBe(DeliveryGuarantee.FireAndForget);
    }

    [Fact]
    public void the_wire_names_messages_in_camel_case_with_string_enums()
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(wireModel(), CamelCaseWire));

        var cart = doc.RootElement.GetProperty("messages")[0];
        cart.GetProperty("messageType").GetProperty("name").GetString().ShouldBe(nameof(CartPublished));
        cart.GetProperty("guarantee").GetString().ShouldBe("atLeastOnce");
        cart.GetProperty("ordering").GetString().ShouldBe("orderedBy");
        cart.GetProperty("orderingKey").GetString().ShouldBe("CartId");
        cart.TryGetProperty("isDeclared", out _).ShouldBeFalse();

        // What the configuration delivers as built, beside what was declared, and where each came from
        cart.GetProperty("inferredGuarantee").GetString().ShouldBe("fireAndForget");
        cart.GetProperty("inferredGuaranteeNote").GetString().ShouldBe("the sender on rabbitmq://queue/carts is buffered");
        cart.GetProperty("guaranteeSource").GetString().ShouldBe("declaredAndInferred");
        cart.GetProperty("inferredOrdering").GetString().ShouldBe("orderedBy");
        cart.GetProperty("inferredOrderingKey").GetString().ShouldBe("CartId");
        cart.GetProperty("orderingSource").GetString().ShouldBe("declaredAndInferred");
        cart.TryGetProperty("effectiveGuarantee", out _).ShouldBeFalse();

        var observation = cart.GetProperty("observations")[0];
        observation.GetProperty("side").GetString().ShouldBe("sender");
        observation.GetProperty("durability").GetString().ShouldBe("buffered");
        observation.GetProperty("endpoint").GetString().ShouldBe("rabbitmq://queue/carts");

        var hotspot = doc.RootElement.GetProperty("hotspots")[0];
        hotspot.GetProperty("origin").GetString().ShouldBe("sourceDisagreement");
        hotspot.GetProperty("messageDisagreement").GetString().ShouldBe("delivery");
        hotspot.GetProperty("messageType").GetString().ShouldBe(nameof(CartPublished));
    }

    [Fact]
    public void a_model_and_a_hotspot_that_use_none_of_it_write_none_of_it()
    {
        var json = JsonSerializer.Serialize(new EventModelDescriptor("Carts", [])
        {
            Hotspots = [HotspotDescriptor.Prose("Who owns pricing?")],
        }, CamelCaseWire);

        json.ShouldNotContain("messages");
        json.ShouldNotContain("messageType");
        json.ShouldNotContain("messageDisagreement");
    }

    [Fact]
    public void a_reader_that_predates_messages_still_reads_the_disagreement()
    {
        // What a reader without the jasperfx#1438 members sees: the members it does not know are skipped
        var json = JsonSerializer.Serialize(wireModel(), CamelCaseWire);

        var old = JsonSerializer.Deserialize<PredatingModel>(json, CamelCaseWire)!;

        old.Hotspots.Select(x => x.Origin).ShouldBe([HotspotOrigin.SourceDisagreement]);
        old.Hotspots.ShouldAllBe(x => x.Text.Length > 0);
    }

    public record PredatingModel(string Name, IReadOnlyList<PredatingHotspot> Hotspots);

    public record PredatingHotspot(HotspotOrigin Origin, string Text, EventModelRole? Role);

    // ---- what describe-event-model shows -----------------------------------------------------------

    [Fact]
    public void a_message_describes_its_declaration_and_what_was_observed()
    {
        var merged = EventModelDescriptor.Merge("Carts", [declaredModel(), derivedModel()]);

        merged.MessageOf(T<CartPublished>())!.Describe().ShouldBe(
        [
            "CartPublished: AtLeastOnce, ordered by CartId",
            "inferred FireAndForget, ordered by CartId (the sender on rabbitmq://queue/carts is buffered)",
            "observed sender rabbitmq://queue/carts: Buffered, no outbox",
            "observed listener rabbitmq://queue/carts: Durable, inbox, ordered by CartId",
        ]);

        merged.MessageOf(T<CartAbandoned>())!.Describe().ShouldBe(
        [
            "CartAbandoned: not declared",
            "inferred AtMostOnce",
            "observed sender local://abandoned: Inline, no outbox",
        ]);

        build(m => m.Message("Refunded").Sequential()).Messages!.Single().Describe()
            .ShouldBe(["Refunded: sequential", "nothing observed"]);
    }

    [Fact]
    public void an_observation_describes_every_fact_it_knows()
    {
        (MessageEndpointObservation.Sender(EndpointDurability.Inline, endpoint: "tcp://localhost:5000")
                with { Redelivers = true, Ordering = MessageOrdering.Sequential })
            .Describe().ShouldBe("sender tcp://localhost:5000: Inline, no outbox, redelivers, sequential");

        (MessageEndpointObservation.Listener(EndpointDurability.Durable, true) with { Deduplicated = true, Ordering = MessageOrdering.Unordered })
            .Describe().ShouldBe("listener: Durable, inbox, deduplicated, unordered");

        acking(deduplicated: true, endpoint: Queue)
            .Describe().ShouldBe("listener rabbitmq://queue/carts: Inline, no inbox, acks after handling, deduplicated");
    }

    [Fact]
    public void the_undeclared_question_asks_whether_the_message_commits_with_the_slice()
    {
        MessageDeliveryDescriptor.UndeclaredQuestion("CartPublished").ShouldBe(
            "Must CartPublished commit with the slice's events? Declare its delivery guarantee: " +
            "model.Message<CartPublished>().Delivery(DeliveryGuarantee.…)");

        var question = HotspotDescriptor.UndeclaredDelivery("CartPublished");
        question.Origin.ShouldBe(HotspotOrigin.Prose);
        question.IsQuestion.ShouldBeTrue();
        question.MessageType.ShouldBe("CartPublished");
        question.MessageDisagreement.ShouldBeNull();
        question.Text.ShouldBe(MessageDeliveryDescriptor.UndeclaredQuestion("CartPublished"));
    }

    [Fact]
    public void a_disagreement_raised_by_a_source_renders_like_every_other()
    {
        var hotspot = HotspotDescriptor.OrderingDisagreement("CartPublished",
            new EventModelClaim(EventModelProvenance.Derived, "listener local://carts: Buffered, no inbox, unordered", "wolverine://carts"),
            new EventModelClaim(EventModelProvenance.Declared, "sequential", "CartsModel"));

        hotspot.Text.ShouldBe("Ordering of CartPublished: wolverine://carts claims listener local://carts: Buffered, no inbox, unordered; " +
                              "CartsModel claims sequential");
        hotspot.MessageDisagreement.ShouldBe(MessageDisagreement.Ordering);
    }

    [Fact]
    public void declarations_describe_themselves_in_words()
    {
        new MessageDeliveryDescriptor(T<PriceChanged>()) { Guarantee = DeliveryGuarantee.FireAndForget }
            .DescribeDeclaration().ShouldBe("FireAndForget");
        new MessageDeliveryDescriptor(T<PriceChanged>()).DescribeDeclaration().ShouldBe("not declared");

        MessageDeliveryDescriptor.Expectation(DeliveryGuarantee.EffectivelyOnce, MessageEndpointSide.Listener)
            .ShouldBe("a durable listener with the inbox, or an inline listener that acknowledges after handling on a broker that redelivers, with de-duplication");
        MessageDeliveryDescriptor.Expectation(DeliveryGuarantee.AtLeastOnce, MessageEndpointSide.Listener)
            .ShouldBe("a durable listener with the inbox, or an inline listener that acknowledges after handling on a broker that redelivers");
        MessageDeliveryDescriptor.Expectation(DeliveryGuarantee.FireAndForget, MessageEndpointSide.Listener).ShouldBe("any listener");
        MessageDeliveryDescriptor.Expectation(DeliveryGuarantee.AtMostOnce, MessageEndpointSide.Sender)
            .ShouldBe("an inline sender that does not redeliver");
        MessageDeliveryDescriptor.Expectation(MessageOrdering.OrderedBy, "CartId").ShouldBe("processing in order per CartId");
        MessageDeliveryDescriptor.Expectation(MessageOrdering.Sequential, null).ShouldBe("sequential processing");
    }
}
