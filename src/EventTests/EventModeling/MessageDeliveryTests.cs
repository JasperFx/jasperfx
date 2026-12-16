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

    // ---- the expected configuration, guarantee by guarantee ----------------------------------------

    private static MessageEndpointObservation sender(EndpointDurability durability, bool outbox = false, bool? redelivers = null)
        => MessageEndpointObservation.Sender(durability, outbox) with { Redelivers = redelivers };

    private static MessageEndpointObservation listener(EndpointDurability durability, bool inbox = false, bool deduplicated = false)
        => MessageEndpointObservation.Listener(durability, inbox) with { Deduplicated = deduplicated };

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

        // EffectivelyOnce: the same, plus de-duplication on the listener
        yield return [DeliveryGuarantee.EffectivelyOnce, sender(EndpointDurability.Durable, outbox: true), true];
        yield return [DeliveryGuarantee.EffectivelyOnce, sender(EndpointDurability.Buffered), false];
        yield return [DeliveryGuarantee.EffectivelyOnce, listener(EndpointDurability.Durable, inbox: true, deduplicated: true), true];
        yield return [DeliveryGuarantee.EffectivelyOnce, listener(EndpointDurability.Durable, inbox: true), false];
        yield return [DeliveryGuarantee.EffectivelyOnce, listener(EndpointDurability.Inline, deduplicated: true), false];

        // AtMostOnce: an inline sender with no redelivery; an inline or buffered listener
        yield return [DeliveryGuarantee.AtMostOnce, sender(EndpointDurability.Inline), true];
        yield return [DeliveryGuarantee.AtMostOnce, sender(EndpointDurability.Inline, redelivers: false), true];
        yield return [DeliveryGuarantee.AtMostOnce, sender(EndpointDurability.Inline, redelivers: true), false];
        yield return [DeliveryGuarantee.AtMostOnce, sender(EndpointDurability.Buffered), false];
        yield return [DeliveryGuarantee.AtMostOnce, sender(EndpointDurability.Durable, outbox: true), false];
        yield return [DeliveryGuarantee.AtMostOnce, listener(EndpointDurability.Inline), true];
        yield return [DeliveryGuarantee.AtMostOnce, listener(EndpointDurability.Buffered), true];
        yield return [DeliveryGuarantee.AtMostOnce, listener(EndpointDurability.Durable, inbox: true), false];

        // FireAndForget: buffered on both sides
        yield return [DeliveryGuarantee.FireAndForget, sender(EndpointDurability.Buffered), true];
        yield return [DeliveryGuarantee.FireAndForget, sender(EndpointDurability.Durable, outbox: true), false];
        yield return [DeliveryGuarantee.FireAndForget, sender(EndpointDurability.Inline), false];
        yield return [DeliveryGuarantee.FireAndForget, listener(EndpointDurability.Buffered), true];
        yield return [DeliveryGuarantee.FireAndForget, listener(EndpointDurability.Durable, inbox: true), false];
        yield return [DeliveryGuarantee.FireAndForget, listener(EndpointDurability.Inline), false];
    }

    [Theory]
    [MemberData(nameof(DeliveryCases))]
    public void each_guarantee_expects_its_configuration(DeliveryGuarantee guarantee, MessageEndpointObservation observation,
        bool matches)
    {
        MessageDeliveryDescriptor.Satisfies(guarantee, observation).ShouldBe(matches);

        var declared = new MessageDeliveryDescriptor(T<CartPublished>()) { Guarantee = guarantee, Observations = [observation] };
        var disagreements = declared.Disagreements();

        if (matches)
        {
            disagreements.ShouldBeEmpty();
            return;
        }

        var hotspot = disagreements.ShouldHaveSingleItem();
        hotspot.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
        hotspot.MessageDisagreement.ShouldBe(MessageDisagreement.Delivery);
        hotspot.MessageType.ShouldBe(nameof(CartPublished));
        hotspot.Role.ShouldBeNull();
        hotspot.WinningClaim.ShouldBe(new EventModelClaim(EventModelProvenance.Derived, observation.Describe()));
        hotspot.LosingClaim.ShouldBe(new EventModelClaim(EventModelProvenance.Declared, guarantee.ToString()));
        hotspot.Text.ShouldBe($"Delivery of CartPublished: declared {guarantee} needs " +
                              $"{MessageDeliveryDescriptor.Expectation(guarantee, observation.Side)}; observed {observation.Describe()}");
    }

    // ---- the expected order, ordering by ordering --------------------------------------------------

    private static MessageEndpointObservation ordered(MessageOrdering? ordering, string? key = null)
        => MessageEndpointObservation.Listener(EndpointDurability.Durable, usesInbox: true) with { Ordering = ordering, OrderingKey = key };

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
    public void each_ordering_expects_its_order(MessageOrdering ordering, string? key, MessageEndpointObservation observation,
        bool matches)
    {
        MessageDeliveryDescriptor.Satisfies(ordering, key, observation).ShouldBe(matches);

        var declared = new MessageDeliveryDescriptor(T<CartPublished>())
        {
            Ordering = ordering, OrderingKey = key, Observations = [observation],
        };
        var disagreements = declared.Disagreements();

        if (matches)
        {
            disagreements.ShouldBeEmpty();
            return;
        }

        var hotspot = disagreements.ShouldHaveSingleItem();
        hotspot.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
        hotspot.MessageDisagreement.ShouldBe(MessageDisagreement.Ordering);
        hotspot.MessageType.ShouldBe(nameof(CartPublished));
        hotspot.LosingClaim!.Value.ShouldBe(MessageDeliveryDescriptor.DescribeOrdering(ordering, key));
        hotspot.WinningClaim!.Value.ShouldBe(observation.Describe());
    }

    [Fact]
    public void a_message_nobody_declared_has_no_disagreement_however_it_is_configured()
    {
        var observed = MessageDeliveryDescriptor.Observed(T<CartPublished>(),
            sender(EndpointDurability.Inline, redelivers: true), ordered(MessageOrdering.Unordered));

        observed.IsDeclared.ShouldBeFalse();
        observed.Disagreements().ShouldBeEmpty();
    }

    [Fact]
    public void a_declaration_with_nothing_observed_has_no_disagreement()
    {
        new MessageDeliveryDescriptor(T<CartPublished>()) { Guarantee = DeliveryGuarantee.AtLeastOnce, Ordering = MessageOrdering.Sequential }
            .Disagreements().ShouldBeEmpty();
    }

    [Fact]
    public void one_endpoint_can_disagree_about_delivery_and_ordering_at_once()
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
            hotspot.Text.ShouldBe("Delivery of CartPublished: declared AtLeastOnce needs a durable sender with the outbox; " +
                                  "observed sender rabbitmq://queue/carts: Buffered, no outbox");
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
        var declared = build(m => m.Message("CartPublished").Delivery(DeliveryGuarantee.FireAndForget));

        var merged = EventModelDescriptor.Merge("Carts", [declared, derivedModel()]);

        var cart = merged.MessageOf(T<CartPublished>()).ShouldNotBeNull();
        cart.MessageType.ShouldBe(T<CartPublished>());
        cart.Guarantee.ShouldBe(DeliveryGuarantee.FireAndForget);

        // FireAndForget wants a buffered listener; the observed one is durable
        merged.Hotspots.ShouldHaveSingleItem().Text
            .ShouldBe("Delivery of CartPublished: declared FireAndForget needs a buffered listener; " +
                      "observed listener rabbitmq://queue/carts: Durable, inbox, ordered by CartId");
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

        var model = (await EventModelDiscovery.AssembleAsync(services)).Single();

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
        model.Hotspots.Count.ShouldBe(2);

        var back = JsonSerializer.Deserialize<EventModelDescriptor>(JsonSerializer.Serialize(model, options), options)!;

        back.Messages.ShouldNotBeNull().ShouldBe(model.Messages!);
        back.Hotspots.ShouldBe(model.Hotspots);
        back.Slices.Single().Hotspots.ShouldBe(model.Slices.Single().Hotspots);

        // Merging what came back reaches the same answer
        EventModelDescriptor.Merge("Carts", [back]).Hotspots.ShouldBe(model.Hotspots);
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

        old.Hotspots.Select(x => x.Origin).ShouldBe([HotspotOrigin.SourceDisagreement, HotspotOrigin.SourceDisagreement]);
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
            "observed sender rabbitmq://queue/carts: Buffered, no outbox",
            "observed listener rabbitmq://queue/carts: Durable, inbox, ordered by CartId",
        ]);

        merged.MessageOf(T<CartAbandoned>())!.Describe().ShouldBe(
        [
            "CartAbandoned: not declared",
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
            .ShouldBe("a durable listener with the inbox and de-duplication");
        MessageDeliveryDescriptor.Expectation(DeliveryGuarantee.AtMostOnce, MessageEndpointSide.Sender)
            .ShouldBe("an inline sender that does not redeliver");
        MessageDeliveryDescriptor.Expectation(MessageOrdering.OrderedBy, "CartId").ShouldBe("processing in order per CartId");
        MessageDeliveryDescriptor.Expectation(MessageOrdering.Sequential, null).ShouldBe("sequential processing");
    }
}
