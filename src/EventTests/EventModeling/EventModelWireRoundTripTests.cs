using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling;

// jasperfx#687 acceptance: everything round-trips through the wire descriptor. CritterWatch
// serialises with System.Text.Json camelCase + JsonStringEnumConverter (camelCase), so that
// is the shape under test alongside the STJ defaults.
public class EventModelWireRoundTripTests
{
    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static readonly JsonSerializerOptions CritterWatchWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static readonly JsonSerializerOptions Defaults = new();

    public static IEnumerable<object[]> Options() =>
    [
        [CritterWatchWire],
        [Defaults],
    ];

    // internal so the label tests can pin this model's wire exactly as it was before labels existed
    internal static EventModelDescriptor fullModel() => new("Orders", new[]
    {
        new EventModelSliceDescriptor("PlaceOrder", "User clicks Place Order", T<PlaceOrderRequest>(), T<PlaceOrder>(), T<OrderHandler>(),
            new[] { T<OrderPlaced>() }, new[] { T<OrderProjection>() }, new[] { T<OrderSummary>() })
        {
            Pattern = SlicePattern.Command,
            TriggerKind = TriggerKind.Http,
            // who versus how: a declared Human kept beside the derived Http, and the user's handler method
            TriggeredBy = TriggerKind.Human,
            HandlerMethod = "Handle",
            TriggerOrigin = new PublisherOrigin { HttpMethod = "POST", HttpRoute = "/orders", Label = "POST /orders" },
            AggregateTypes = new[] { T<Order>() },
            // jasperfx#957: the aggregate whose stream the slice starts
            StartsStream = T<Order>(),
            // jasperfx#1203: the stream lane of an emitted event
            EmittedEventStreams = new[] { new EmittedEventStream(T<OrderPlaced>(), T<Order>()) },
            // jasperfx#994: why the slice has its aggregate, and a DCB decider model
            AggregateDeclaration = AggregateDeclaration.Explicit,
            DeciderModel = T<OrderSummary>(),
            PublishedMessages = new[] { T<NotifyWarehouse>() },
            ExternalSystems = new[] { new ExternalSystemDescriptor("Warehouse", ExternalSystemDirection.Outbound, "rabbitmq://queue/warehouse") },
            Hotspots = new[]
            {
                HotspotDescriptor.PendingSpecification("Place Order/Rejects empty cart"),
                HotspotDescriptor.Prose("Refund policy unclear when partially shipped"),
                // jasperfx#704: the third origin, with its structured pair of competing claims
                HotspotDescriptor.SourceDisagreement(EventModelRole.EmittedEvents,
                    new EventModelClaim(EventModelProvenance.Observed, "OrderPlaced, AuditRecorded"),
                    new EventModelClaim(EventModelProvenance.Derived, "OrderPlaced")),
                // jasperfx#995: the Specified rung, numbered 3 on the wire, and the unplaced-spec origin
                HotspotDescriptor.SourceDisagreement(EventModelRole.Specifications,
                    new EventModelClaim(EventModelProvenance.Specified, "Place Order/Place an order"),
                    new EventModelClaim(EventModelProvenance.Declared, "Place Order/old name")),
                HotspotDescriptor.UnresolvedSpecification("Place Order/ambiguous", "is ambiguous"),
                // jasperfx#1307: an Example Mapping question, a prose hotspot marked as one
                HotspotDescriptor.Question("Can an order be placed for a closed account?"),
            },
            // jasperfx#1308: a hint marked as a guess, which also puts a computed hotspot on the rendering contract
            InferredHints = new[] { new InferredHintDescriptor(EventModelRole.AggregateTypes, "Order") { Type = T<Order>() } },
            // jasperfx#1307: the rules the slice declares, one claimed below and one not
            Rules = new[] { new RuleDescriptor("An order needs at least one line"), new RuleDescriptor("A closed account cannot order") },
            Specifications = new[]
            {
                new SpecificationDescriptor("Place Order/Place an order", new[] { T<PlaceOrder>(), T<OrderPlaced>() }),
                // jasperfx#1300: the example the specification states, with every kind of given, act and outcome
                new SpecificationDescriptor("Place Order/Rejects empty cart") { Body = SpecificationBodyTests.fullBody() },
                // jasperfx#1307: a rule claimed on the binding, with no body
                new SpecificationDescriptor("Place Order/Needs a line") { Rule = "An order needs at least one line" },
            },
            Domain = "Orders",
        },
        EventModelSliceDescriptor.Named("OrderList") with
        {
            Pattern = SlicePattern.View,
            TriggerKind = TriggerKind.Human,
            TriggerLabel = "Orders screen",
            ReadModelTypes = new[] { T<OrderSummary>() },
            // jasperfx#824: what the slice READS. OrderPlaced is emitted by PlaceOrder above, so this
            // is also the EventConsumed half of the cross-slice links under test.
            ConsumedEvents = new[] { T<OrderPlaced>() },
            ReadsFrom = new[] { T<OrderSummary>() },
            Chapter = "Ordering",
            // jasperfx#836: which store produced the slice, beside which rung it sits on
            Origin = new Uri("marten://orders"),
        },
        EventModelSliceDescriptor.Named("NotifyOnPlaced") with
        {
            Pattern = SlicePattern.Automation,
            TriggerKind = TriggerKind.JobScheduler,
            HandlerType = T<OrderHandler>(),
            PublishedMessages = new[] { T<NotifyWarehouse>() },
        },
        EventModelSliceDescriptor.Named("ImportLegacy") with
        {
            Pattern = SlicePattern.Translation,
            TriggerKind = TriggerKind.External,
            ExternalSystems = new[] { new ExternalSystemDescriptor("Legacy", ExternalSystemDirection.Inbound) },
            EmittedEvents = new[] { T<OrderPlaced>() },
        },
        // jasperfx#703: a slice assembled from all three rungs, so the summary Provenance and the
        // per-role ClaimedBy map are on the wire under test too, not just the single-source shape.
        (EventModelSliceDescriptor.Named("MergedFromThreeSources") with
            {
                Provenance = EventModelProvenance.Declared, Domain = "Orders",
            })
            .Merge(EventModelSliceDescriptor.Named("MergedFromThreeSources") with
            {
                Provenance = EventModelProvenance.Derived, CommandType = T<PlaceOrder>(),
            })
            .Merge(EventModelSliceDescriptor.Named("MergedFromThreeSources") with
            {
                Provenance = EventModelProvenance.Observed, EmittedEvents = new[] { T<OrderPlaced>() },
            }),
        EventModelSliceDescriptor.Named("GrpcPlace") with { TriggerKind = TriggerKind.Grpc, Pattern = SlicePattern.Command },
        EventModelSliceDescriptor.Named("BusPlace") with { TriggerKind = TriggerKind.MessageHandler, Pattern = SlicePattern.Command },
    })
    {
        Aggregates = new[] { new AggregateDescriptor(T<Order>(), AggregateKind.WriteAggregate, new[] { T<OrderPlaced>() }) },
        // jasperfx#960: module membership policies travel with the model
        DomainAssignments = new[]
        {
            new DomainAssignmentDescriptor("Ordering", DomainAssignmentScope.Namespace, "Shop.Ordering"),
            new DomainAssignmentDescriptor("Warehouse", DomainAssignmentScope.Assembly, "Shop.Warehouse"),
        },
        Hotspots = new[]
        {
            HotspotDescriptor.Prose("Do we own the SLA clock, or does the CRM?"),
            // jasperfx#837: the fourth origin, emitted when a service's models are folded to fit a
            // wire that carries only one
            HotspotDescriptor.ModelCollapse("Billing", new[] { "HelpDesk", "Incidents" }),
        },
    };

    [Theory]
    [MemberData(nameof(Options))]
    public void every_role_and_element_round_trips(JsonSerializerOptions options)
    {
        var model = fullModel();

        var json = JsonSerializer.Serialize(model, options);
        var back = JsonSerializer.Deserialize<EventModelDescriptor>(json, options)!;

        // record equality covers every positional + init slot; Elements/Edges are computed, so
        // comparing them proves the typed roles came back whole
        back.Name.ShouldBe(model.Name);
        back.Hotspots.ShouldBe(model.Hotspots);
        // AggregateDescriptor / SpecificationDescriptor carry lists, and record equality compares
        // lists by reference — so compare those member-wise
        back.DomainAssignments.ShouldBe(model.DomainAssignments);
        back.Aggregates.Count.ShouldBe(model.Aggregates.Count);
        for (var i = 0; i < model.Aggregates.Count; i++)
        {
            back.Aggregates[i].Type.ShouldBe(model.Aggregates[i].Type);
            back.Aggregates[i].Kind.ShouldBe(model.Aggregates[i].Kind);
            back.Aggregates[i].AppliedEvents.ShouldBe(model.Aggregates[i].AppliedEvents);
        }
        back.Slices.Count.ShouldBe(model.Slices.Count);
        for (var i = 0; i < model.Slices.Count; i++)
        {
            var expected = model.Slices[i];
            var actual = back.Slices[i];

            actual.Name.ShouldBe(expected.Name);
            actual.Pattern.ShouldBe(expected.Pattern);
            actual.TriggerKind.ShouldBe(expected.TriggerKind);
            actual.TriggeredBy.ShouldBe(expected.TriggeredBy);
            actual.HandlerMethod.ShouldBe(expected.HandlerMethod);
            actual.TriggerLabel.ShouldBe(expected.TriggerLabel);
            actual.TriggerType.ShouldBe(expected.TriggerType);
            actual.TriggerOrigin.ShouldBe(expected.TriggerOrigin);
            actual.CommandType.ShouldBe(expected.CommandType);
            actual.HandlerType.ShouldBe(expected.HandlerType);
            actual.AggregateTypes.ShouldBe(expected.AggregateTypes);
            actual.EmittedEvents.ShouldBe(expected.EmittedEvents);
            actual.PublishedMessages.ShouldBe(expected.PublishedMessages);
            actual.ProjectionTypes.ShouldBe(expected.ProjectionTypes);
            actual.ReadModelTypes.ShouldBe(expected.ReadModelTypes);
            actual.ExternalSystems.ShouldBe(expected.ExternalSystems);
            actual.Hotspots.ShouldBe(expected.Hotspots);
            actual.Specifications.Count.ShouldBe(expected.Specifications.Count);
            for (var j = 0; j < expected.Specifications.Count; j++)
            {
                actual.Specifications[j].Identity.ShouldBe(expected.Specifications[j].Identity);
                actual.Specifications[j].ResolvedTypes.ShouldBe(expected.Specifications[j].ResolvedTypes);
                // jasperfx#1300: the body's records compare collections by reference, so compare its wire form
                JsonSerializer.Serialize(actual.Specifications[j].Body, options)
                    .ShouldBe(JsonSerializer.Serialize(expected.Specifications[j].Body, options));
                actual.Specifications[j].Rule.ShouldBe(expected.Specifications[j].Rule);
                actual.Specifications[j].ClaimedRule.ShouldBe(expected.Specifications[j].ClaimedRule);
            }

            // jasperfx#1307: the rules travel; the reading and its hotspots are recomputed and agree
            actual.Rules.ShouldBe(expected.Rules);
            actual.ExampleMap.ShouldBe(expected.ExampleMap);
            actual.RuleHotspots.ShouldBe(expected.RuleHotspots);

            // jasperfx#1308: the markers travel; their hotspots are recomputed and agree
            actual.InferredHints.ShouldBe(expected.InferredHints);
            actual.InferredHintHotspots.ShouldBe(expected.InferredHintHotspots);
            actual.Domain.ShouldBe(expected.Domain);
            actual.ConsumedEvents.ShouldBe(expected.ConsumedEvents);
            actual.ReadsFrom.ShouldBe(expected.ReadsFrom);
            actual.Chapter.ShouldBe(expected.Chapter);
            actual.Origin.ShouldBe(expected.Origin);
            actual.StartsStream.ShouldBe(expected.StartsStream);
            actual.EmittedEventStreams.ShouldBe(expected.EmittedEventStreams);
            actual.AggregateDeclaration.ShouldBe(expected.AggregateDeclaration);
            actual.DeciderModel.ShouldBe(expected.DeciderModel);
            actual.Provenance.ShouldBe(expected.Provenance);
            actual.ClaimedBy.Count.ShouldBe(expected.ClaimedBy.Count);
            foreach (var claim in expected.ClaimedBy)
            {
                actual.ClaimedBy[claim.Key].ShouldBe(claim.Value);
            }

            actual.Elements.ShouldBe(expected.Elements);
            actual.Edges.ShouldBe(expected.Edges);
        }

        // jasperfx#823: links are computed, never accepted as input — so a document that carries
        // them deserializes to the same answer the roles produce, exactly as elements and edges do.
        back.Links.ShouldBe(model.Links);
        back.Links.ShouldNotBeEmpty();
    }

    /// <summary>
    /// jasperfx#1449: Marten and CritterWatch read a stored model from a stream, and there no reader STJ hands a
    /// converter is on its final block. A small buffer makes that true of every member, so the model has to read
    /// from a stream exactly as it reads from its text.
    /// </summary>
    [Theory]
    [MemberData(nameof(Options))]
    public async Task the_model_reads_from_a_stream_as_it_reads_from_text(JsonSerializerOptions options)
    {
        var json = JsonSerializer.Serialize(fullModel(), options);
        var fromText = JsonSerializer.Deserialize<EventModelDescriptor>(json, options)!;

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var fromStream = (await JsonSerializer.DeserializeAsync<EventModelDescriptor>(stream,
            new JsonSerializerOptions(options) { DefaultBufferSize = 16 }))!;

        JsonSerializer.Serialize(fromStream, options).ShouldBe(JsonSerializer.Serialize(fromText, options));
    }

    /// <summary>
    /// A payload whose <c>links</c> disagree with its roles is ignored and recomputed, which is the
    /// whole reason the member is computed rather than stored.
    /// </summary>
    /// <remarks>
    /// The same treatment <c>elements</c> and <c>edges</c> already get. Without it a stale or
    /// hand-edited document could assert a relationship the slices do not have, and a viewer would
    /// draw an arrow between two stickies with nothing behind it.
    /// </remarks>
    [Theory]
    [MemberData(nameof(Options))]
    public void a_payload_that_carries_links_has_them_ignored_and_recomputed(JsonSerializerOptions options)
    {
        var json = JsonSerializer.Serialize(fullModel(), options);

        // Replace the whole links array with a fabricated one naming slices that do not relate.
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        var linkProperty = node.AsObject().ContainsKey("links") ? "links" : "Links";
        node[linkProperty] = System.Text.Json.Nodes.JsonNode.Parse("""
            [{"fromSlice":"nonsense","fromElementId":"a","toSlice":"nonsense","toElementId":"b","kind":"eventTriggers","via":{"name":"X","fullName":"X","assemblyName":"X"}}]
            """);

        var back = JsonSerializer.Deserialize<EventModelDescriptor>(node.ToJsonString(), options)!;

        back.Links.ShouldBe(fullModel().Links);
        back.Links.ShouldNotContain(x => x.FromSlice == "nonsense");
    }

    [Fact]
    public void the_wire_carries_the_rendering_contract_in_camel_case_with_string_enums()
    {
        var json = JsonSerializer.Serialize(fullModel(), CritterWatchWire);
        using var doc = JsonDocument.Parse(json);

        var slice = doc.RootElement.GetProperty("slices")[0];
        slice.GetProperty("pattern").GetString().ShouldBe("command");
        slice.GetProperty("triggerKind").GetString().ShouldBe("http");
        slice.GetProperty("domain").GetString().ShouldBe("Orders");
        slice.GetProperty("aggregateTypes").GetArrayLength().ShouldBe(1);
        slice.GetProperty("specifications")[0].GetProperty("identity").GetString().ShouldBe("Place Order/Place an order");
        slice.GetProperty("hotspots")[0].GetProperty("origin").GetString().ShouldBe("pendingSpecification");
        slice.GetProperty("hotspots")[0].GetProperty("specificationIdentity").GetString().ShouldBe("Place Order/Rejects empty cart");
        slice.GetProperty("externalSystems")[0].GetProperty("direction").GetString().ShouldBe("outbound");

        // the computed rendering contract is ON the wire — a viewer needs no second transform
        var elements = slice.GetProperty("elements");
        elements.GetArrayLength().ShouldBeGreaterThan(0);
        var first = elements[0];
        first.GetProperty("id").GetString().ShouldNotBeNullOrEmpty();
        first.GetProperty("kind").GetString().ShouldBe("trigger");
        first.GetProperty("lane").GetString().ShouldBe("wireframe");
        slice.GetProperty("edges")[0].GetProperty("fromId").GetString().ShouldNotBeNullOrEmpty();

        // jasperfx#824: the two read roles and the chapter, on the View slice
        var view = doc.RootElement.GetProperty("slices")[1];
        view.GetProperty("chapter").GetString().ShouldBe("Ordering");
        view.GetProperty("consumedEvents").GetArrayLength().ShouldBe(1);
        view.GetProperty("readsFrom").GetArrayLength().ShouldBe(1);

        // jasperfx#836: the store attribution, as a plain uri string
        view.GetProperty("origin").GetString().ShouldBe("marten://orders");
        doc.RootElement.GetProperty("slices")[0].GetProperty("origin").ValueKind.ShouldBe(JsonValueKind.Null);

        // jasperfx#823: the cross-slice links, beside elements and edges
        var links = doc.RootElement.GetProperty("links");
        links.GetArrayLength().ShouldBeGreaterThan(0);
        var link = links[0];
        link.GetProperty("fromSlice").GetString().ShouldNotBeNullOrEmpty();
        link.GetProperty("fromElementId").GetString().ShouldNotBeNullOrEmpty();
        link.GetProperty("kind").GetString().ShouldBe("eventConsumed");
        link.GetProperty("via").GetProperty("name").GetString().ShouldBe("OrderPlaced");

        // the model-level aggregate element
        doc.RootElement.GetProperty("aggregates")[0].GetProperty("kind").GetString().ShouldBe("writeAggregate");

        // ...and the model-level prose hotspot (jasperfx#690)
        var modelHotspot = doc.RootElement.GetProperty("hotspots")[0];
        modelHotspot.GetProperty("origin").GetString().ShouldBe("prose");
        modelHotspot.GetProperty("text").GetString().ShouldBe("Do we own the SLA clock, or does the CRM?");
        modelHotspot.GetProperty("specificationIdentity").ValueKind.ShouldBe(JsonValueKind.Null);

        // ...and jasperfx#837's collapse note beside it
        doc.RootElement.GetProperty("hotspots")[1].GetProperty("origin").GetString().ShouldBe("modelCollapse");
    }

    /// <summary>
    /// jasperfx#837 — the service-scoped envelope is a wire type too, so an exporter can put the whole
    /// pair on the wire rather than folding it to fit.
    /// </summary>
    [Theory]
    [MemberData(nameof(Options))]
    public void a_service_and_its_models_round_trip_as_a_pair(JsonSerializerOptions options)
    {
        var set = EventModelSetDescriptor.For("Billing",
        [
            fullModel(),
            new EventModelDescriptor("Incidents", [EventModelSliceDescriptor.Named("CloseIncident")]),
        ]);

        var back = JsonSerializer.Deserialize<EventModelSetDescriptor>(JsonSerializer.Serialize(set, options), options)!;

        back.ServiceName.ShouldBe("Billing");
        back.Models.Select(x => x.Name).ShouldBe(["Orders", "Incidents"]);
        back.IsAmbiguous.ShouldBeTrue();
        back.Find("Incidents").ShouldNotBeNull().Slices.ShouldHaveSingleItem().Name.ShouldBe("CloseIncident");
        back.Models[0].Slices.Count.ShouldBe(set.Models[0].Slices.Count);
    }

    [Fact]
    public void a_set_that_omits_its_models_round_trips()
    {
        var set = JsonSerializer.Deserialize<EventModelSetDescriptor>("""{"serviceName":"Billing"}""", Web)!;

        set.Models.ShouldBeEmpty();
        set.Sole.ShouldBeNull();
        Should.NotThrow(() => JsonSerializer.Serialize(set, Web));
    }

    [Theory]
    [MemberData(nameof(Options))]
    public void a_payload_from_before_687_still_deserializes(JsonSerializerOptions options)
    {
        // Exactly the 2.x positional shape and nothing else — what a 2.53 producer sends.
        var old = new EventModelDescriptor("m", new[]
        {
            new EventModelSliceDescriptor("place", null, null, T<PlaceOrder>(), T<OrderHandler>(),
                new[] { T<OrderPlaced>() }, Array.Empty<TypeDescriptor>(), Array.Empty<TypeDescriptor>()),
        });

        var json = JsonSerializer.Serialize(old, options);
        using (var doc = JsonDocument.Parse(json))
        {
            // prove the serializer wrote the new slots too (additive on the wire)...
            doc.RootElement.GetProperty(options.PropertyNamingPolicy is null ? "Slices" : "slices")[0]
                .TryGetProperty(options.PropertyNamingPolicy is null ? "Pattern" : "pattern", out _).ShouldBeTrue();
        }

        // ...and that a payload WITHOUT them deserializes to the same defaults
        var stripped = options.PropertyNamingPolicy is null
            ? """{"Name":"m","Slices":[{"Name":"place","TriggerLabel":null,"TriggerType":null,"CommandType":{"Name":"PlaceOrder","FullName":"x.PlaceOrder","AssemblyName":"x"},"HandlerType":null,"EmittedEvents":[],"ProjectionTypes":[],"ReadModelTypes":[]}]}"""
            : """{"name":"m","slices":[{"name":"place","triggerLabel":null,"triggerType":null,"commandType":{"name":"PlaceOrder","fullName":"x.PlaceOrder","assemblyName":"x"},"handlerType":null,"emittedEvents":[],"projectionTypes":[],"readModelTypes":[]}]}""";

        var back = JsonSerializer.Deserialize<EventModelDescriptor>(stripped, options)!;
        back.Aggregates.ShouldBeEmpty();
        back.Hotspots.ShouldBeEmpty();
        var slice = back.Slices.Single();
        slice.CommandType!.FullName.ShouldBe("x.PlaceOrder");
        slice.Pattern.ShouldBeNull();
        slice.TriggerKind.ShouldBeNull();
        slice.Origin.ShouldBeNull();
        slice.AggregateTypes.ShouldBeEmpty();
        slice.Specifications.ShouldBeEmpty();
        slice.Hotspots.ShouldBeEmpty();
        slice.Elements.Select(e => e.Kind).ShouldBe(new[] { EventModelElementKind.Command });
    }

    // jasperfx#807. Partial descriptors are the intended shape -- Merge folds several sources'
    // halves together by slice name, and a source is by definition partial. System.Text.Json leaves
    // any constructor parameter the JSON does not carry at its `default`, which for a non-nullable
    // IReadOnlyList is null, so the halves below used to deserialize into a descriptor that threw
    // on the way back OUT, through the computed Elements getter.
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void a_slice_that_omits_the_constructor_collections_round_trips()
    {
        // Verbatim from jasperfx#807: the Bobcat half of a Critter Stack model, which knows the
        // specifications and nothing else.
        const string partial = """
            {
              "name": "BankAccount",
              "slices": [
                { "name": "EnrollClient",
                  "specifications": [ { "identity": "Bank Account Event Sourcing/Enroll a client" } ] }
              ]
            }
            """;

        var model = JsonSerializer.Deserialize<EventModelDescriptor>(partial, Web)!;

        var slice = model.Slices.Single();
        slice.EmittedEvents.ShouldBeEmpty();
        slice.ProjectionTypes.ShouldBeEmpty();
        slice.ReadModelTypes.ShouldBeEmpty();
        slice.Specifications.Single().Identity.ShouldBe("Bank Account Event Sourcing/Enroll a client");
        slice.Specifications.Single().ResolvedTypes.ShouldBeEmpty();

        // The failure landed here, not at the parse: Elements is computed on every read and the
        // serializer reads it.
        Should.NotThrow(() => JsonSerializer.Serialize(model, Web));

        JsonSerializer.Deserialize<EventModelDescriptor>(JsonSerializer.Serialize(model, Web), Web)!
            .Slices.Single().Specifications.Single().Identity
            .ShouldBe("Bank Account Event Sourcing/Enroll a client");
    }

    [Fact]
    public void the_two_halves_of_a_model_merge_after_a_round_trip()
    {
        // The scenario the bug blocked: each source pushes its half over the wire, and the
        // consumer merges them by slice name.
        var host = roundTrip(
            """
            { "name": "BankAccount", "slices": [ { "name": "EnrollClient",
              "commandType": { "name": "EnrollClient", "fullName": "Bank.EnrollClient", "assemblyName": "Bank" },
              "emittedEvents": [ { "name": "ClientEnrolled", "fullName": "Bank.ClientEnrolled", "assemblyName": "Bank" } ] } ] }
            """);

        var specs = roundTrip(
            """
            { "name": "BankAccount", "slices": [ { "name": "EnrollClient",
              "specifications": [ { "identity": "Bank Account Event Sourcing/Enroll a client" } ] } ] }
            """);

        var merged = EventModelDescriptor.Merge("BankAccount", new[] { host, specs });

        var slice = merged.Slices.Single();
        slice.EmittedEvents.Single().Name.ShouldBe("ClientEnrolled");
        slice.Specifications.Single().Identity.ShouldBe("Bank Account Event Sourcing/Enroll a client");
        slice.Elements.Select(x => x.Kind)
            .ShouldBe(new[] { EventModelElementKind.Command, EventModelElementKind.Event });
    }

    private static EventModelDescriptor roundTrip(string json)
    {
        var descriptor = JsonSerializer.Deserialize<EventModelDescriptor>(json, Web)!;
        return JsonSerializer.Deserialize<EventModelDescriptor>(JsonSerializer.Serialize(descriptor, Web), Web)!;
    }

    [Fact]
    public void a_model_that_omits_slices_round_trips()
    {
        var model = JsonSerializer.Deserialize<EventModelDescriptor>("""{"name":"BankAccount"}""", Web)!;

        model.Slices.ShouldBeEmpty();
        model.Aggregates.ShouldBeEmpty();
        Should.NotThrow(() => JsonSerializer.Serialize(model, Web));
        model.WithProvenance(EventModelProvenance.Declared).Slices.ShouldBeEmpty();
    }

    [Fact]
    public void the_rest_of_the_family_normalizes_its_constructor_collections_too()
    {
        JsonSerializer.Deserialize<AggregateDescriptor>(
                """{"type":{"name":"Order","fullName":"x.Order","assemblyName":"x"}}""", Web)!
            .AppliedEvents.ShouldBeEmpty();

        JsonSerializer.Deserialize<SpecificationDescriptor>("""{"identity":"F/S"}""", Web)!
            .ResolvedTypes.ShouldBeEmpty();

        var handler = JsonSerializer.Deserialize<HandlerRelationshipDescriptor>(
            """
            { "handlerType": { "name": "H", "fullName": "x.H", "assemblyName": "x" },
              "messageType": { "name": "M", "fullName": "x.M", "assemblyName": "x" } }
            """, Web)!;

        handler.EmittedEvents.ShouldBeEmpty();
        handler.ToSliceDescriptor().EmittedEvents.ShouldBeEmpty();
    }

    [Fact]
    public void specification_feature_and_scenario_are_derived_and_not_on_the_wire()
    {
        var spec = new SpecificationDescriptor("Place Order/Place an order");
        spec.Feature.ShouldBe("Place Order");
        spec.Scenario.ShouldBe("Place an order");
        new SpecificationDescriptor("Loose").Feature.ShouldBe("Loose");
        new SpecificationDescriptor("Loose").Scenario.ShouldBeNull();

        var json = JsonSerializer.Serialize(spec, CritterWatchWire);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.TryGetProperty("feature", out _).ShouldBeFalse();
        doc.RootElement.TryGetProperty("scenario", out _).ShouldBeFalse();
    }

    public class PlaceOrderRequest { }
    public class PlaceOrder { }
    public class OrderHandler { }
    public class Order { }
    public class OrderPlaced { }
    public class NotifyWarehouse { }
    public class OrderProjection { }
    public class OrderSummary { }
}
