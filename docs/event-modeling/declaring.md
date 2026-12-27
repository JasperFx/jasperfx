# Declaring the Model in Code

Let's say you've just come out of an Event Modeling session for a brand new feature. You've got the slices on the board, everybody agrees on the commands and the events, and now you'd like to start building -- ideally with that model living in your codebase instead of in a photo of a whiteboard that's already drifting away from reality.

You can do exactly that. Write some stub types, declare the model against them with the fluent interface in JasperFx.Events, and write your [Bobcat](https://github.com/JasperFx/bobcat) specifications against those very same stubs. The specs will be red until the handlers exist, which is the whole point. As you build the real code, the roles Wolverine *derives* from your handlers take over from the ones you *declared*, and anywhere the two disagree shows up as a hotspot on the model. That gap between the model and the code is your to-do list.

For the rest of this page, we're going to design a feature IncidentService doesn't have yet: escalating an incident to the on-call agent.

## Start with Stub Types

Stubs first. They don't need any members yet, and that's perfectly fine:

<!-- snippet: sample_escalation_stub_types -->
<a id='snippet-sample_escalation_stub_types'></a>
```cs
// Stubs first. They carry nothing yet, and that's fine -- they're real types the model, the specs
// and eventually the handlers can all refer to.
public record EscalateIncident;
public record IncidentEscalated;
public record SendEscalationDigest;
public record EscalationQueue(Guid Id);
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/DeclaringTheModelSamples.cs#L9-L18' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_escalation_stub_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

These are real types, so the model, the specifications and later on the handlers all refer to the same thing. Add fields as the design firms up. The one exception is a read model you want to assert on in a specification, which needs an `Id` from day one so it can actually be loaded.

## Declaring Slices

Derive from `EventModelDefinition` and open a slice per behavior. The easiest way is with one of the pattern verbs:

<!-- snippet: sample_declaring_the_escalation_feature -->
<a id='snippet-sample_declaring_the_escalation_feature'></a>
```cs
public class EscalationModel : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder model)
    {
        model.InDomain("Incidents").InChapter("Escalation");

        // LogIncident already exists; say that it starts the Incident stream
        model.Command<LogIncident>()
            .TriggeredBy("Customer submits the incident form", TriggerKind.Http)
            .StartsStream<Incident>()
            .Emits<IncidentLogged>();

        model.Command<EscalateIncident>()
            .TriggeredBy("Agent clicks Escalate", TriggerKind.Http)
            .Against<Incident>()
            .Emits<IncidentEscalated>();

        // The system reacting to an escalation. Nobody has written a PageOnCallAgent
        // type yet, so name it for now and stub it later
        model.Automation("PageOnCallAgent")
            .On<IncidentEscalated>()
            .Publishes("PageOnCallAgent");

        // A command fired by Wolverine's scheduled (cron) messages
        model.Automation<SendEscalationDigest>()
            .Reads<EscalationQueue>();

        model.View<EscalationQueue>()
            .From<IncidentEscalated>()
            .From<IncidentClosed>();
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/DeclaringTheModelSamples.cs#L20-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_the_escalation_feature' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The verbs are:

| Verb | Opens | Named for |
|------|-------|-----------|
| `Command<TCommand>()` / `Command(name)` | A `Command` slice | The command |
| `Automation(name)` | An `Automation` slice -- say what it reacts to with `On<T>()` | Whatever you call it |
| `Automation<TCommand>()` | An `Automation` slice for a command fired by Wolverine's scheduled messages | The command |
| `View<TView>()` / `View(name)` | A `View` slice producing the read model | The read model |
| `Query<TReadModel>(name)` / `Query(name)` | A `Query` slice reading the read model, aggregate or document -- see [Queries](#queries) | Whatever you call it |
| `Query<TReadModel>()` | A `Query` slice reading `TReadModel` | `Get{TReadModel}` |
| `Translation(name)` | A `Translation` slice | Whatever you call it |
| `Slice(name)` | A slice with no pattern yet | Whatever you call it |

::: tip
The type-first verbs name the slice exactly the way Wolverine names the slice it derives from your handler or HTTP endpoint, so the two line up on their own. If you open slices with `Slice(name)`, use the command's short name for the same reason.
:::

`InDomain()` and `InChapter()` on the builder are running defaults for every slice opened after them, and each slice can override either one.

## Declaring Roles

Every role takes either a type or a name:

| Method | Fills |
|--------|-------|
| `Pattern(SlicePattern)` | The slice pattern |
| `TriggeredBy(label)` / `TriggeredBy(label, kind)` / `TriggeredBy(kind)` / `TriggeredBy<T>(kind)` | The trigger's label, kind and type. Declaring `TriggerKind.Human` is fine for a slice the code receives over HTTP, gRPC or the bus: see [who and how](/event-modeling/descriptors#who-triggers-a-slice-and-how-the-code-receives-it) |
| `Command<T>()` | The command or inbound message |
| `HandledBy<T>()` | The handler or endpoint type |
| `Against<T>()` (or `UsesAggregate<T>()`) | An aggregate the slice decides against |
| `StartsStream<T>()` | The aggregate whose stream the slice *starts* -- see below |
| `StartsOrAppendsTo<T>()` | The aggregate whose stream the slice starts when it is missing and appends to when it exists -- see below |
| `NoAggregate()` | Deliberately no aggregate -- see [A default aggregate](#a-default-aggregate) |
| `DeciderModel<T>()` | The DCB decider model the slice decides through, rather than single-stream aggregates |
| `Emits<T>()` | An event the slice writes |
| `OnStream<T>()` | The stream the event from the `Emits<T>()` just before goes to -- see [below](#which-stream-an-event-goes-to) |
| `Publishes<T>()` | A non-event message the slice sends out |
| `On<T>()` (or `From<T>()`) | An event the slice reacts to or folds |
| `Reads<T>()` | A read model the slice reads before deciding, or what a `Query` slice reads |
| `Produces<T>()` | A read model the slice produces |
| `Projects<T>()` | A projection that consumes the slice's events |
| `ExternalSystem(name, direction)` | A system outside on one end of the slice |
| `TaggedBy<TTag>()` | A consistency tag the event from the `Emits<T>()` just before carries -- see [Consistency boundaries](#consistency-boundaries) |
| `Decides<TModel>()` / `ByTag<TTag>(...)` | The DCB decider model the slice decides through, read by tag |
| `Of<T1, …>()` / `Of("…")` | The event types the read by tag just before selects ([narrowing a boundary](#narrowing-a-boundary-by-event-type)) |
| `Reads<T>()` + `By<TTag>(...)` | A read model consulted *by tag*, inside the consistency boundary |
| `Reads<TView, TCommand>(x => x.Key)` / `Reads<TView>("Key")` | A read model loaded by the identity in a member of the command or trigger -- see [Keyed reads and view lifecycles](#keyed-reads-and-view-lifecycles) |
| `Inline()` / `Async()` / `Live()` (or `Lifecycle(ViewLifecycle)`) | When a view's read model is brought up to date |
| `UntaggedProjection<T>()` | A projection the boundary deliberately leaves out |
| `Refuses(reason)` | A way the command can refuse |
| `Actor(name, roles...)` / `RequiringRole(role)` | Who triggers the slice -- see [Actors, screens, schedules and external events](#actors-screens-schedules-and-external-events) |
| `FromScreen(name)` | The screen a human trigger acts through, by name |
| `Every(TimeSpan)` / `OnCron(expr)` / `Scheduled(name)` | The cadence of a scheduled automation |
| `External(system)` | The event from the `On<T>()` / `From<T>()` just before comes from an external system |
| `Describe(text)` / `Describe<T>(text)` | Prose about the slice, or about one of its elements |

Calling any of these twice with the same type is harmless.

## Queries

A read-only endpoint is a `Query` slice, not a `View`. The view is the projection; the query is the code that reads it:

<!-- snippet: sample_declaring_query_slices -->
<a id='snippet-sample_declaring_query_slices'></a>
```cs
public class HelpdeskQueries : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder model)
    {
        // The projection: events -> read model
        model.View<EscalationQueue>()
            .From<IncidentEscalated>();

        // The endpoint that reads it, as its own slice. Named the way Wolverine.HTTP names
        // a GET endpoint's slice, so the declaration and the code merge
        model.Query<EscalationQueue>("GET /api/incidents/escalated")
            .TriggeredBy("Agent opens the escalation queue", TriggerKind.Http);

        // A query can read an aggregate or a document as well as a projected view
        model.Query<Incident>("GET /api/incidents/{id}")
            .TriggeredBy("Agent opens the incident detail screen", TriggerKind.Http);
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/DeclaringTheModelSamples.cs#L147-L170' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_query_slices' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`Query<T>()` records `T` in the slice's `ReadsFrom`, and that's what links the query to the `View` slice producing `T`. A query can also read an aggregate or a document that no view produces, in which case it simply has no link.

Slices merge by name, and Wolverine names a GET endpoint's slice for its request type when it has one, otherwise for the verb and route (`GET /api/incidents/{id}`). Name your declared query the same way so it lines up with the code. The parameterless `Query<T>()` names the slice `Get{T}`, which matches a Wolverine query message called `GetIncident` and deliberately differs from the `View<T>()` slice for the same type.

A `Query` takes no [default aggregate](#a-default-aggregate). Declaring `Emits<T>()`, `StartsStream<T>()` or `Publishes<T>()` on one is legal, but the model flags it as a [hotspot](/event-modeling/hotspots#a-query-that-writes-is-a-hotspot): a query changes no state.

## Types or Names

Sometimes you aren't ready to even stub a type, and that's okay. Every role also takes a plain name:

<!-- snippet: sample_declaring_roles_by_name -->
<a id='snippet-sample_declaring_roles_by_name'></a>
```cs
public class NotStubbedYet : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder model)
    {
        model.Command("ReassignIncident")
            .Against("Incident")
            .Emits("IncidentReassigned")
            .Hotspot("Does a reassignment reset the response SLA?");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/DeclaringTheModelSamples.cs#L59-L74' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_roles_by_name' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A name is recorded as a *declaration* -- no namespace and no assembly -- and once the real type exists, the model matches the two by name. So nothing breaks when `IncidentReassigned` finally shows up as a record in your codebase.

::: warning Prefer stubs
A typo in a name is just a second, mysterious box on the diagram. A typo in a type name is a compile error. Switch to a stub type as soon as you have one.
:::

## Starting a Stream

`StartsStream<T>()` says this slice *starts* a new stream for the aggregate rather than appending to an existing one. That's a different design decision than `Against<T>()`, and the code is different too: there's no existing stream to load, and you have to decide what the new stream's identity will be. Wolverine's scaffolding reads this role to write a `StartStream` instead of a write-model handler.

The aggregate is also recorded as one of the slice's aggregates, so any viewer that doesn't know about this role still draws it.

### Starting a stream, or adding to it <Badge type="tip" text="3.28" />

Some slices start the stream only the first time: a cart begins with its first item, and every later item goes into the
same cart; a product's stream begins with whichever report about it arrives first. `StartsStream<T>()` can't say that,
and adding `Against<T>()` beside it reads exactly the same. Declare it with `StartsOrAppendsTo<T>()`:

```csharp
model.Command<AddItem>()
    .StartsOrAppendsTo<Cart>()
    .Emits<CartCreated>()
    .Emits<ItemAdded>();
```

It records the aggregate as the stream the slice starts, with the same one-start-per-slice rule as `StartsStream`, and
sets `StartsOrAppends` on the slice's descriptor. Wolverine's scaffold then writes a nullable write model,
`[WriteModel] Cart? cart`, appending the creation events as well when the cart is missing, instead of a `StartStream` that
would collide on the second call. `StartsOrAppendsTo("Cart")` names the aggregate before its type exists, and
`.Inferred()` can mark it, like `StartsStream`.

`StartsOrAppends` is a plain field rather than a role, so a JasperFx 3.27 reader of the model still reads it, without the
fact; it is written only when true.

## Which Stream an Event Goes To

On a board, every event sits in a stream lane. When a slice touches more than one aggregate, say which stream each event goes to with `OnStream<T>()` right after the `Emits<T>()`:

<!-- snippet: sample_emitted_event_stream_lanes -->
<a id='snippet-sample_emitted_event_stream_lanes'></a>
```cs
public class LeadConversion : EventModelDefinition
{
    public override void Configure(EventModelBuilder model)
    {
        // Decides against the Lead, starts the Account stream, and
        // adds a Contact to an existing stream
        model.Command<ConvertLeadToAccount>()
            .Against<Lead>()
            .StartsStream<Account>()
            .Against<Contact>()
            .Emits<LeadConvertedToAccount>().OnStream<Lead>()
            .Emits<AccountCreated>().OnStream<Account>()
            .Emits<ContactCreated>().OnStream<Contact>();
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/EventTests/EventModeling/EmittedEventStreamTests.cs#L17-L35' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_emitted_event_stream_lanes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The lane is optional for each event. Leave it off and tooling like Wolverine's scaffolding falls back to working out the stream from the aggregates' `Apply` and `Create` methods. The aggregate has to be one the slice decides against or starts, or building the model throws. Don't confuse `OnStream<T>()` with `On<T>()`, which is an event the slice *reacts* to.

The lanes are on the slice descriptor as `EmittedEventStreams`, and `StreamFor(event)` reads one.

## Consistency Boundaries

A Dynamic Consistency Boundary (DCB) command does not decide against one stream. It reads a model folded over the events that carry a *tag* -- a strong-typed id such as `AgentId` -- and appends events carrying the same tag. The model can now say all of that:

<!-- snippet: sample_dcb_stub_types -->
<a id='snippet-sample_dcb_stub_types'></a>
```cs
// A strong-typed id is a consistency tag: events carry it, and a boundary query selects by it
public record AgentId(Guid Value);

public record AssignIncident(IncidentId IncidentId, AgentId AgentId);
public record IncidentAssigned(IncidentId IncidentId, AgentId AgentId);

// The decider model: how many incidents an agent holds, folded over the events tagged with their id
public class AgentWorkload;

// A read model consulted before deciding, and one the boundary deliberately leaves out
public class AgentRoster;
public class AssignmentReport;
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/RoundTwoSamples.cs#L10-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_dcb_stub_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_declaring_consistency_boundaries -->
<a id='snippet-sample_declaring_consistency_boundaries'></a>
```cs
public class IncidentAssignment : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder model)
    {
        // The tag catalogue. AgentId is the tag "agentId", a Guid inside; IncidentId is "incidentId"
        model.Tag<AgentId, Guid>();
        model.Tag<IncidentId>();

        model.Command<AssignIncident>()
            // What the command reads, and by which tag. The boundary is derived from these
            .Decides<AgentWorkload>().ByTag<AssignIncident, AgentId>(x => x.AgentId)
            .Reads<AgentRoster>().By<AssignIncident, AgentId>(x => x.AgentId)
            // What it appends, and the tags the event carries
            .Emits<IncidentAssigned>().TaggedBy<AgentId>().TaggedBy<IncidentId>()
            // A projection fed by the event that no decision depends on
            .UntaggedProjection<AssignmentReport>()
            // The ways it can refuse
            .Refuses("Agent is at capacity")
            .Refuses("Incident is already assigned");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/RoundTwoSamples.cs#L27-L53' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_consistency_boundaries' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Three rules, and the first is the one borrowed from [dcb.events](https://dcb.events):

- **Reads are declared, the boundary is derived.** A command never declares its own consistency boundary. You say what it reads (`Decides<TModel>().ByTag<TTag>(...)` for the decider model, `Reads<TProjection>().By<TTag>(...)` for a projection), and `BoundaryQuery` on the slice descriptor is computed from those reads: one term per tag, with the emitted events carrying that tag. `EventModelDescriptor.BoundaryQueryFor(slice)` adds the events the read models fold, from the aggregates' applied events and the View slices producing them.
- **Only consistency tags enter the model.** `Tag<T>()` declares one in the model-level catalogue (`EventModelDescriptor.Tags`), named in camelCase after its type (`AgentId` is `agentId`); `Tag<TTag, TInner>()` says what primitive is inside, and `Tag("agentId", typeof(Guid))` does the same before the type exists. A tag an event is `TaggedBy` joins the catalogue on its own. Informational labels never go on the model.
- **Refusals are vocabulary.** `Refuses("Agent is at capacity")` records a way the command can refuse on `RejectionReasons`. Bobcat's generated specs fill the same list from the specifications, and a spec refusing for a reason the model does not declare is a [hotspot](/event-modeling/hotspots#an-undeclared-refusal-is-a-hotspot). Code never fills it: that would mean reading method bodies.

The typed `By<TCommand, TTag>(x => x.AgentId)` says which command member supplies the tag value, so a rename keeps the model in step; `By<TTag>("AgentId")` and `By("agentId", "AgentId")` are the string forms, and `By<TTag>()` alone binds by convention. `UntaggedProjection<T>()` is the one that says "this projection is fed by the event but no decision depends on it", which is how a canvas tells a projection the boundary deliberately leaves out from one nobody has thought about.

Once the code exists, Wolverine's derived model fills tags and reads from the store's registered tag types and tag rules, and the `EventTagQuery` a handler's `Load()` or `Before()` returns; a tag the declaration puts on an event that the code does not is a disagreement on `EventTags`, rendered like an [aggregate identity](#identity-types) disagreement, naming the event.

### Narrowing a boundary by event type <Badge type="tip" text="3.30" />

A decider model is often folded over only *some* of the events that carry its tag. Room availability cares whether a room was added, booked or checked out of, but not that a guest checked in. Left unsaid, the boundary takes every event the model folds that can carry the tag, and races every unrelated event with that tag. `Of<…>()` after a `ByTag` (or `By`) says which event types the read selects, the "reads [RoomAdded, RoomBooked, CheckedOut] by roomNumber" of a [dcb.events](https://dcb.events) model:

<!-- snippet: sample_boundary_narrowing_stub_types -->
<a id='snippet-sample_boundary_narrowing_stub_types'></a>
```cs
public record RoomNumber(int Value);

public record BookRoom(RoomNumber RoomNumber, string GuestEmail);
public record RoomAdded(RoomNumber RoomNumber);
public record RoomBooked(RoomNumber RoomNumber, string GuestEmail);
public record CheckedIn(RoomNumber RoomNumber);
public record CheckedOut(RoomNumber RoomNumber);

// The decider model: is the room free? Folded over the room's events, but not every one of them
public class RoomAvailability;
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/BoundaryNarrowingSamples.cs#L8-L21' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_boundary_narrowing_stub_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_narrowing_a_boundary_by_event_type -->
<a id='snippet-sample_narrowing_a_boundary_by_event_type'></a>
```cs
public class RoomBooking : EventModelDefinition
{
    public override string Name => "Hotel";

    public override void Configure(EventModelBuilder model)
    {
        model.Tag<RoomNumber, int>();

        model.Command<BookRoom>()
            // Reads the room's availability by its number, and only these three of the room's events:
            // a CheckedIn tagged with the same room is outside this boundary
            .Decides<RoomAvailability>().ByTag<BookRoom, RoomNumber>(x => x.RoomNumber)
                .Of<RoomAdded, RoomBooked, CheckedOut>()
            .Emits<RoomBooked>().TaggedBy<RoomNumber>()
            .Refuses("Room is already booked");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/BoundaryNarrowingSamples.cs#L23-L43' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_narrowing_a_boundary_by_event_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Before the types exist, `Of("…")` takes the names, the same way every other verb has a name form:

<!-- snippet: sample_narrowing_a_boundary_by_event_name -->
<a id='snippet-sample_narrowing_a_boundary_by_event_name'></a>
```cs
public class RoomBookingStubs : EventModelDefinition
{
    public override string Name => "Hotel";

    public override void Configure(EventModelBuilder model)
    {
        // Before any of the types exist: the same boundary, by name
        model.Command("BookRoom")
            .Decides("RoomAvailability").ByTag("roomNumber", "RoomNumber").Of("RoomAdded", "RoomBooked", "CheckedOut")
            .Emits("RoomBooked").TaggedBy("roomNumber");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/BoundaryNarrowingSamples.cs#L45-L60' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_narrowing_a_boundary_by_event_name' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

| Signature | Narrows |
|-----------|---------|
| `Of<T1>()` … `Of<T1, T2, T3, T4, T5, T6>()` | The read by tag declared last, to these event types |
| `Of(params string[] eventNames)` | The same, by name, before the types exist |

- **One `Of` per read.** It narrows the read the last `By`/`ByTag` recorded, as `EventTagQuery.AndEventsOfType<…>()` narrows the tag before it, so write it straight after that call. A model read by two tags takes one `Of` after each. Calls add up, so a list longer than six types can be split over several, and a type named twice is kept once. `Of` before any read by tag, or right after a `Reads`/`Decides` that has no tag yet, throws.
- **It narrows the boundary query.** The narrowing goes on the read's `BoundaryReadDescriptor.EventTypes`, so `BoundaryQuery` and `BoundaryQueryFor(slice)` select exactly those types under the tag instead of everything the model folds. Wolverine's scaffold writes the `Load()` with `AndEventsOfType<…>()` and only those `Apply` methods.
- **The code is compared with it.** Once the code exists, Wolverine's derived model (7.2 and later) says which events the boundary model folds (the parameter types of its `Apply`, `Create` and `Evolve` methods) on `BoundaryReadDescriptor.DerivedEventTypes`. When the two differ, the slice has a [boundary disagreement](/event-modeling/hotspots#a-boundary-the-code-does-not-read-is-a-hotspot).
- **It's detail of the read.** `Decides<T>().ByTag<…>(…).Of<…>().Inferred()` still marks the decider model as a guess, as `ByTag` does.

`describe-event-model` prints a narrowed read as `RoomAvailability (model) reads [RoomAdded, RoomBooked, CheckedOut] by roomNumber from RoomNumber` (`BoundaryReadDescriptor.ToString()`), and the canvas's consistency-boundary panel lists `only RoomAdded, RoomBooked, CheckedOut` where it otherwise lists what the model folds.

## Keyed Reads and View Lifecycles

Two more facts a view and the command reading it can state, both for code generation: which member of the command identifies the view it loads, and when the view is brought up to date.

<!-- snippet: sample_keyed_read_stub_types -->
<a id='snippet-sample_keyed_read_stub_types'></a>
```cs
public record ProductId(Guid Value);
public record AddItem(Guid CartId, ProductId ProductId, int Quantity);
public record ItemAdded(Guid CartId, ProductId ProductId, int Quantity);
public record InventoryChanged(ProductId ProductId, int OnHand);

// A view of what is in stock, one per product
public class Inventories;

// A view of one cart
public class CartSummary;
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/KeyedReadSamples.cs#L8-L21' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_keyed_read_stub_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_declaring_keyed_reads_and_view_lifecycles -->
<a id='snippet-sample_declaring_keyed_reads_and_view_lifecycles'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/KeyedReadSamples.cs#L23-L47' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_keyed_reads_and_view_lifecycles' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

- **A keyed read** is a read model loaded whole by its identity. `Reads<TView, TCommand>(x => x.ProductId)` records it on the slice descriptor's `ReadKeys` (`ReadModel`, `Member`, and `Message`, the type the member belongs to), still lists the view in `ReadsFrom`, and puts `KeyMember` on the view's read model card; `ReadKeyFor(type)` reads one. `Reads<TView>("ProductId")` and `Reads("Inventories", "ProductId")` are the forms for a command or view without a type yet. Wolverine's scaffold writes `[Entity(nameof(AddItem.ProductId))]` from it. A keyed read is not a read *by tag*: it puts nothing in the consistency boundary, though `By<TTag>()` can still follow it. Reading the same view by a second, different member throws.
- **A view's lifecycle** is `Inline()` (in the transaction that appends the events), `Async()` (by the async daemon afterwards) or `Live()` (folded on demand), or `Lifecycle(ViewLifecycle.X)`. It lands on the slice descriptor's `ViewLifecycle`, beside `ViewProjection`. A view that says nothing leaves it null.

Both are optional. The store's registration of the projection says which lifecycle it runs with, and the projection source puts that on the View slice it derives; when a declaration says too, the merged slice keeps the declared lifecycle, since that is what code generation advises from. A key works the same way: per read model, the declared one wins.

<Badge type="tip" text="3.37" /> Both are provenance roles, `EventModelRole.ViewLifecycle` and `EventModelRole.ReadKeys`: a merged slice records the kept value's rung in `ClaimedBy`, and a declared lifecycle or key the code says differently is a [source disagreement](/event-modeling/hotspots#a-lifecycle-or-a-read-key-the-code-says-differently-is-a-hotspot). The declared value is still the one kept.

::: warning
A model that names these roles can't be read by a reader on JasperFx 3.27 or older, which refuses a role name it does not know. That includes CritterWatch consoles 2.0.0 to 2.0.2. Upgrade CritterWatch to 2.1.0 or later before your services move to JasperFx 3.37. Readers on 3.28 or later leave a role they do not know out and read the rest of the model.
:::

## Actors, Screens, Schedules and External Events

Five things every board has that the descriptor could not say:

<!-- snippet: sample_structural_stub_types -->
<a id='snippet-sample_structural_stub_types'></a>
```cs
public record PaymentCaptured;
public record PaymentRecorded;
public record SendShiftDigest;
public class ShiftRoster;
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/RoundTwoSamples.cs#L55-L62' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_structural_stub_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_declaring_structural_elements -->
<a id='snippet-sample_declaring_structural_elements'></a>
```cs
public class HelpdeskStructure : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder model)
    {
        model.Command<AssignIncident>()
            // Who triggers the slice, and what they act through
            .TriggeredBy("Coordinator assigns the incident", TriggerKind.Human)
            .Actor("Coordinator", "dispatch")
            .FromScreen("Assignment board")
            // Prose, for the slice and for one of its elements
            .Describe("A coordinator hands an open incident to an agent with room for it.")
            .Describe<IncidentAssigned>("The incident now counts against the agent's capacity.");

        // An event from outside the model, translated in
        model.Translation("RecordPayment")
            .From<PaymentCaptured>().External("Payments")
            .Emits<PaymentRecorded>();

        // A scheduled automation, with its cadence
        model.Automation<SendShiftDigest>()
            .Every(TimeSpan.FromHours(8))
            .Reads<ShiftRoster>();
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/RoundTwoSamples.cs#L64-L93' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_structural_elements' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

- **Actor.** `Actor("Coordinator", "dispatch")` names who triggers the slice and the roles the slice requires of them; `RequiringRole(role)` after a `TriggeredBy("Coordinator", TriggerKind.Human)` makes the label the actor. It lands on `Actor` as a name plus `RequiredRoles`. Wolverine fills the required roles from authorization metadata where it can, and a difference between what you declared and what the endpoint requires is a real finding, reported as a disagreement on `Actor`.
- **Screen.** `FromScreen("Assignment board")` is the screen's name and nothing else -- no content, no images, no HTML. It renders as a `Screen` element in the wireframe lane, pointing at the trigger.
- **Schedule.** `Every(TimeSpan)`, `OnCron("0 9 * * MON")` or `Scheduled("month-end")` put the cadence of a scheduled automation on `Schedule`, beside `TriggerKind.JobScheduler`, which they stamp if nothing else has claimed the trigger kind. The derived model fills it from the registered recurring schedules.
- **External events.** `From<PaymentCaptured>().External("Payments")` flags the consumed event as coming from outside the model and ties it to the slice's external system, adding an inbound `ExternalSystem` if there is none yet. The canvas draws the event on a stream row named for the system rather than an aggregate. The derived model sets the flag when the consumed type arrives on a non-local endpoint and no slice in the model emits it.
- **Descriptions.** `Describe("…")` is prose about the slice; `Describe<T>("…")` is prose about one of its elements, by type rather than by position in the chain, so the order of the calls never changes what a description is about. Plain text or markdown, shown on hover, carried into stubs and specs as comments. On a merge the richer text wins and nothing is ever recorded: two descriptions are two drafts of one paragraph, not two claims about the system.

## Fields

The descriptor used to carry types as names and know nothing about what was inside them. A *shape* is the fields of one modelled type -- flat fields plus one level of nesting by reference, where a field whose type is itself a modelled type is a reference to that element. No schema language.

Once the code exists, the fields come from it. The `JasperFx.SourceGenerator` reads the public properties of every type an `EventModelDefinition` names through a type-first verb and writes their shapes into the same manifest `AddDiscoveredEventModels` already reads, so the console path never reflects over a record. The flags reflection cannot see come from attributes:

<!-- snippet: sample_field_attributes -->
<a id='snippet-sample_field_attributes'></a>
```cs
public record IncidentEscalatedToAgent(
    // The system mints it, so no command has to supply it
    [property: Generated] Guid EscalationId,
    IncidentId IncidentId,
    // Personally identifiable; a canvas and an export mark it
    [property: Pii] string AgentEmail,
    DateTimeOffset? Deadline);
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/RoundTwoSamples.cs#L95-L105' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_field_attributes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

| Flag | Set by |
|------|--------|
| `Identity` | `[Identity]` (JasperFx), `[Key]` (data annotations), or a member named `Id` |
| `Generated` | `[Generated]` (JasperFx) or `[DatabaseGenerated]` |
| `Pii` | `[Pii]` (JasperFx) |
| `Optional` | A nullable type, unless `[Required]` or the `required` modifier says otherwise |
| `Cardinality` | `Many` for an array or anything enumerable, with the element type as the field's type |
| `Description` | The member's `<summary>`, or the record's `<param>` for a positional parameter |
| `Label` | `[EventModelLabel("…")]` (JasperFx, or any attribute of that name) on the member or the positional parameter -- see [Labels in the Domain Language](#labels-in-the-domain-language) |

Nothing is inferred from a method body. Tags on fields come from the store's registry, on Wolverine's side.

<!-- Jeremy to review -->
### Events in the stream and the documents projections build

The events a stream holds and the documents a projection builds have shapes too, though no handler or definition names them. The store-derived source, `ProjectionEventModelSource`, which Marten, Polecat and Fisher register for you, shapes every read model its View slices build, every aggregate, and every event those apply. The stream lifecycle events `Archived` and `Compacted<T>` are the store's own, so they get none. Their labels come with them, the type's and the fields'.

On a Native AOT host the source generator supplies these shapes. Besides the types a definition names, it shapes each projection document and the events the projection applies, reading the signatures of the conventional `Apply`, `Create` and `ShouldDelete` methods and never their bodies:

- A subclass of `SingleStreamProjection<TDoc, TId>`, `MultiStreamProjection<TDoc, TId>` or any other aggregation projection builds its `TDoc`.
- A self-aggregating type builds itself: it has an instance `Apply` that returns nothing or the type, a static `Create` that returns the type, or a `ShouldDelete`.
- The event is the method's first parameter that isn't the document, with `IEvent<T>` unwrapped.

They go into the manifest's `ProjectionShapes`. Where the runtime can generate code, a type the generator never saw is reflected at describe time with the same rules, so the JIT and AOT paths agree field for field. `TypeShapes` holds both paths, for a source of your own: `TypeShapes.WithMissingShapes(model)` adds a shape for every event and read model a model names that has none yet.

For stub-first work -- a board import, a feature designed before the stubs have members -- declare the shapes:

<!-- snippet: sample_declaring_field_shapes -->
<a id='snippet-sample_declaring_field_shapes'></a>
```cs
public class HelpdeskShapes : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder model)
    {
        model.Command<AssignIncident>()
            .Against<Incident>()
            .Emits<IncidentAssigned>();

        model.View<AgentRoster>().From<IncidentAssigned>();

        // The fields the stubs will have, declared before they do. Once the types exist, the
        // source generator reads the real fields and these become the to-do list
        model.Shape<AssignIncident>()
            .Field("IncidentId").OfType<IncidentId>().Identity()
            .Field("AgentId").OfType<AgentId>().Tagged<AgentId>();

        model.Shape<IncidentAssigned>()
            .Field("IncidentId").OfType<IncidentId>().Identity()
            .Field("AgentId").OfType<AgentId>().Tagged<AgentId>()
            .Field("AssignedAt").OfType<DateTimeOffset>().Generated();

        model.Shape<AgentRoster>()
            .Field("Id").OfType<AgentId>().Identity()
            // Named differently from the event's field, so say where it comes from
            .Field("Incidents").OfType<IncidentId>().Many().From<IncidentAssigned>(x => x.IncidentId)
            .Field("Notes").Optional().Describe("Free text the coordinator keeps per agent");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/RoundTwoSamples.cs#L107-L140' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_field_shapes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`Shape<T>()` opens a shape on the model; each `Field(name)` takes a type (`OfType<T>()`, default `string`), a cardinality (`Many()`), and the flags (`Optional()`, `Identity()`, `Tagged<TTag>()`, `Generated()`, `Pii()`), plus `Label("…")` for the text a reader sees ([Labels in the Domain Language](#labels-in-the-domain-language)). `From<TSource>(x => x.Member)` is the board's *mapping*: where the value comes from when the names differ, which is what the information-completeness check follows. Example values stay on the scenario, never on the field.

### Fields built up from several events

A view's list of items or its running total is built up by several events, so no single field of any one of them maps onto it, and `From` maps one member to one member. Say which types feed it with `AccumulatedFrom<TSource>()`, once per type:

<!-- snippet: sample_declaring_accumulated_fields -->
<a id='snippet-sample_declaring_accumulated_fields'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/AccumulatedFieldSamples.cs#L16-L42' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_accumulated_fields' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The types land on the field's `AccumulatedFrom` (`accumulatedFrom` on the wire, left out when a field declares none). The information-completeness check counts the field as supplied when one of them is among the slice's sources -- an event the view consumes, or the command, aggregate or read model of a command slice -- so a type the slice never sees leaves the question standing. `AccumulatedFrom("ItemAdded")` names a type that doesn't exist yet. Like a mapping, it is declared-only detail that travels onto the field the code derives, and it adds no `EventModelRole`.

Two rules decide what happens when the code shows up:

- **A declared field the code lacks is a disagreement; a derived field the declaration lacks is not.** The merge keeps the code's fields per type and records every declared field with no counterpart as a model-level `SourceDisagreement` on `Fields`. Code may carry more than the board knew, so the other direction is silent. A declared field's mapping, accumulation, tag, description and label travel onto the derived field, as a stream lane travels onto a derived event.
- **A field from nowhere is a question.** Once the slices and shapes are merged, the model asks where each view field and each emitted-event field comes from -- see [A field from nowhere is a question](/event-modeling/hotspots#a-field-from-nowhere-is-a-question). Only for a slice with a declared or specified rung: a purely derived model gets none.

An empty stub record is a type. Its derived shape has no fields, so every field the board declares on it is a disagreement until the stub is typed -- which is the to-do list, on purpose. `critterstack import-event-model` writes typed stubs from the board's fields, so an imported model starts with none of these; a stub you wrote by hand picks them up as you fill it in.

## Labels in the Domain Language

A team often writes its code in English while the people who own the domain speak another language. A German claims department says *Schaden gemeldet*, not `ClaimReported`, and some of its terms have no exact English counterpart. A canvas of English type names is then a canvas they can't check. `[EventModelLabel]` puts their words on the model and leaves the code alone:

<!-- snippet: sample_event_model_labels -->
<a id='snippet-sample_event_model_labels'></a>
```cs
// The card reads "Schaden melden". The type, the slice's name and every link keep ReportClaim
[EventModelLabel("Schaden melden")]
public record ReportClaim(
    // On a positional parameter the attribute stays on the parameter, and the shapes read it there...
    [EventModelLabel("Schadennummer")] Guid ClaimId,
    // ...or target the property, as for any other attribute that should land on the member
    [property: EventModelLabel("Versicherungsscheinnummer")] string PolicyNumber,
    DateOnly OccurredOn);

[EventModelLabel("Schaden gemeldet")]
public record ClaimReported(
    [EventModelLabel("Schadennummer")] Guid ClaimId,
    [EventModelLabel("Schadentag")] DateOnly OccurredOn);

[EventModelLabel("Offene Schäden")]
public class OpenClaims
{
    public Guid Id { get; set; }

    [EventModelLabel("Gemeldet am")]
    public DateOnly ReportedOn { get; set; }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/LabelSamples.cs#L9-L34' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_event_model_labels' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A label is display text and nothing more:

- **A card** shows the type's label in place of its short name, on every slice the type appears in.
- **A slice header** shows a label when the slice is named after a labelled type: its command, its trigger type or one of its read models, checked in that order. The type's name is replaced as a whole word, so `ReportClaim` reads *Schaden melden* and `ReportClaim (Billing)` reads *Schaden melden (Billing)*. A slice named for its route, or after a type it only emits, keeps its name.
- **A field** shows its label in the type's shape.
- **An enum value** in a specification body shows its member's label. `[EventModelLabel("Offen")]` on `ClaimStatus.Open` makes `Status: Open` read `Status: Offen` wherever the field's type is `ClaimStatus`. The labels ride on the enum's `TypeDescriptor` as `MemberLabels`, by member name.

Everything that joins on a name keeps the code's name: slice names, element ids, merge keys, links, specification bindings and type identity. So labelling a type changes nothing a merge, a link or a specification depends on. Hotspot texts stay in code names too, because they are findings for the developers. A model with no labels serializes exactly as it did before labels existed.

The attribute goes on a class, record, struct, enum or interface, on a property, a field or a positional record parameter, and on an enum member. It labels the type it's written on, not the types derived from it. The source generator writes field labels into the manifest with the rest of the shape.

**One label per type.** The model settles labels across all of its sources, so a type labelled in one of them shows its label on every card, including the slices of a source that sent none. Two different labels for one type, say after a rename that one source hasn't been rebuilt with, keep the first one collected: the newest source's when the caller knows it, as the Bobcat console does. The other becomes a source disagreement on every slice that holds the type:

> ⚠ `Label of ClaimReported: Derived claims "Schadenmeldung"; Declared claims "Schaden gemeldet"`

A field's label keeps the declared one, else the higher rung's, and its disagreement sits on the model, on `Fields` (`Label of ClaimReported.ClaimId: …`). A model speaks one language: a type or a field has one label. [Two labels for one type](/event-modeling/hotspots#two-labels-for-one-type) has the details.

### Without a reference to JasperFx

A domain kernel kept free of frameworks can't use the JasperFx attribute, and doesn't need to. Any attribute class named `EventModelLabelAttribute` counts, in any namespace, when it takes the label as a constructor parameter named `label`, as its constructor's only string argument, or as a named argument called `Label`. A constructor that takes another string as well, such as `(culture, label)`, works as long as the parameter is named `label`:

<!-- snippet: sample_own_event_model_label_attribute -->
<a id='snippet-sample_own_event_model_label_attribute'></a>
```cs
// Recognised by its name, in any namespace. The label is the constructor parameter named label (or the
// constructor's only string argument), or a named argument called Label
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Enum | AttributeTargets.Interface |
                AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter,
    Inherited = false)]
public sealed class EventModelLabelAttribute(string label) : Attribute
{
    public string Label { get; } = label;
}

[EventModelLabel("Schaden abgeschlossen")]
public record ClaimClosed([EventModelLabel("Schadennummer")] Guid ClaimId);
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/LabelKernelSamples.cs#L4-L19' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_own_event_model_label_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Labels on declared fields

The attribute needs a member to sit on, and some members can't keep one: a type generated from a schema loses an attribute on its members the next time it is generated. `Label("…")` on a declared field carries the word from the model definition instead:

<!-- snippet: sample_declaring_field_labels -->
<a id='snippet-sample_declaring_field_labels'></a>
```cs
// Generated from the claims schema: an attribute written on a member is gone after the next generation
public partial record ClaimAssessed(Guid ClaimId, decimal Amount);

// A partial declaration of your own still gives the generated type its label
[EventModelLabel("Schaden bewertet")]
public partial record ClaimAssessed;

[EventModelLabel("Schaden bewerten")]
public record AssessClaim(Guid ClaimId, decimal Amount);

public class ClaimsModel : EventModelDefinition
{
    public override string Name => "Claims";

    public override void Configure(EventModelBuilder model)
    {
        // The header reads "Schaden melden": the slice is named after its command, which carries a label
        model.Command<ReportClaim>().Emits<ClaimReported>();

        // The header reads "Offene Schäden", after the slice's read model
        model.View<OpenClaims>().From<ClaimReported>();

        model.Command<AssessClaim>().Emits<ClaimAssessed>();

        // The generated members can't keep an attribute, so the board's words go on the declared fields. Each
        // label lands on the code's field of that name and wins over a different one from the code
        model.Shape<ClaimAssessed>()
            .Field("ClaimId").OfType<Guid>().Label("Schadennummer")
            .Field("Amount").OfType<decimal>().Label("Schadenhöhe");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/LabelSamples.cs#L36-L70' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_field_labels' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The declared label travels onto the code's field of that name like a mapping or a description, and it wins over a different label from the code, recorded as above. A type's label comes from the attribute, which a partial declaration of a generated type can carry, as here, or from the model definition, as the next section shows.

A field label needs a field the code has. The merge keeps the code's fields, so a declared field the code lacks leaves the shape, label and all, and becomes the `Fields of …` disagreement from [Fields](#fields). That holds for every field declared on a memberless stub as soon as Wolverine or the source generator derives the stub's shape, which has no fields: the board's word for a field shows from the moment the code has the field. A model built from declarations alone, with no derived shapes, shows each declared field with its label.

### Labels on types, from the model definition

A type that can't take the attribute at all, one owned by a project that references no JasperFx and has no partial declaration to put it on, takes its label from the model definition. `Label<T>("…")` labels a type, and `Label("Name", "…")` labels a type declared by name:

<!-- snippet: sample_labelling_types_fluently -->
<a id='snippet-sample_labelling_types_fluently'></a>
```cs
// Generated from the claims schema, or owned by a project that references no JasperFx: no attribute to write on
public record RejectClaim(Guid ClaimId, string Reason);

public record ClaimRejected(Guid ClaimId, string Reason);

public class ClaimRejectionModel : EventModelDefinition
{
    public override string Name => "Claims";

    public override void Configure(EventModelBuilder model)
    {
        model.Command<RejectClaim>().Emits<ClaimRejected>();

        // The board's words for the types, from the model definition instead of an attribute
        model.Label<RejectClaim>("Schaden ablehnen");
        model.Label<ClaimRejected>("Schaden abgelehnt");

        // A type that doesn't exist yet takes its label by name
        model.Command("ReopenClaim").Emits("ClaimReopened");
        model.Label("ClaimReopened", "Schaden wiedereröffnet");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/LabelSamples.cs#L72-L97' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_labelling_types_fluently' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the model the definition declares, every copy of the type carries the label, whatever the type's attribute says. A type the definition labels but holds nowhere else rides on a shape of its own with no fields, so a definition that only labels types still names the cards that come from the code.

Across sources, `Label<T>` settles exactly like the attribute: two different labels for a real type keep the first in the label order, and the other is a disagreement. A label by name is a declared label, so it wins over the attribute once the code exists.

### Importing a board in the domain's language

<!-- Jeremy to review -->

Labels also work in the other direction. A board the domain experts drew in their own words, imported into code whose types are named in English, should land on the types that already carry those words, not on new types named after the card titles. `EventModelLabelLookup` resolves a board's titles against the labels of the code's types and fields before an import infers a name:

<!-- snippet: sample_resolving_board_titles_by_label -->
<a id='snippet-sample_resolving_board_titles_by_label'></a>
```cs
// Everything the code knows: every type the assembled model stores, with its label, and the fields of its
// shapes. An importer that scans source files adds what it finds with AddType(name, label) and
// AddField(type, member, label) instead
var lookup = EventModelLabelLookup.For(assembled);

var match = lookup.ResolveType(title);

// A title that names no type falls through to the import's own inference. When the code carries labels, the
// title is called out: it matched no label, or it matched the label of more than one type
if (match.CalloutCode is { } code) callouts.Add((code, match.Callout!));

// "Schaden gemeldet" is ClaimReported; "Schaden storniert" becomes SchadenStorniert, as before labels
return match.Type?.Name ?? inferName(title);
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/LabelImportSamples.cs#L12-L28' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_resolving_board_titles_by_label' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- Jeremy to review -->

The lookup doesn't care which board format the title came from. An eventmodelers.ai card (EM Spec `config.json` or emlang), a dcb.events Playground type and an ESDM name each give the importer a title, and the importer asks the lookup before it infers a type name. A title resolves one of five ways:

| `Resolution` | When | What the import does |
|---|---|---|
| `Label` | Exactly one type carries the title as its label | Uses that type. No new type, no callout |
| `Name` | The title is a known type's name, spaces and punctuation aside (`Claim reported` is `ClaimReported`) | Uses that type, quietly |
| `Ambiguous` | Two or more types carry the title as their label | Infers a name from the title as before, and reports `title-label-ambiguous` naming the candidates. It never guesses between them |
| `Unmatched` | The code carries labels, and none of them, nor any name, is the title | Infers a name from the title, and reports `title-matches-no-label` naming the title |
| `NotLabelled` | Nothing the lookup knows carries a label | Infers a name from the title, exactly as before labels, with no callout |

`ResolveField(type, title)` does the same for a field title against the fields of a type, and calls a title out only when that type has at least one labelled field, so a new type's fields stay quiet.

<!-- Jeremy to review -->

`ResolveMember(enumType, title)` does it for a value on the board, such as *Status: Abgeschlossen*, against the members of an enum labelled like `[EventModelLabel("Abgeschlossen")] Closed`. The lookup learns an enum's labelled members from the assembled model, every member, labelled or not, from `AddType(typeof(ClaimStatus))`, and one member at a time from `AddMember(type, member, label)`. An enum whose members carry no label never calls a value out. A value is one member: the lookup never splits a `[Flags]` combination like *Lesen, Schreiben*, because each board format writes those its own way, so the importer splits the value and resolves each part.

The lookup reads labels off the assembled model, so a label from `Label<T>("…")` or `Label("Name", "…")` in a model definition counts like one from the attribute.

<!-- Jeremy to review -->

A title matches a label after both are trimmed, Unicode-normalised and have their runs of white space collapsed: exactly first, then ignoring case, then by letters and digits alone, so the identifier `SchadenGemeldet` a dcb.events model uses matches the label *Schaden gemeldet*. Each pass that finds anything decides, and two types in the deciding pass are ambiguous. A label wins over a name.

<!-- Jeremy to review -->

Re-importing stays stable. A title that matched no label the first time becomes a stub named after the title, say `SchadenStorniert`; the next import finds that stub by name and says nothing more about it. Rename the stub to `ClaimCancelled` and give it `[EventModelLabel("Schaden storniert")]`, and the import after that follows the label. A model without a single label resolves every title exactly as it did before labels existed.

## Delivery and Ordering of Messages <Badge type="tip" text="3.29" />

A message a slice publishes, or a command it handles, carries a design decision the cards don't show: what its delivery
has to survive, and whether it has to be processed in order. Declare both once per message type, on the model, with
`Message<T>()`. Wolverine routes by message type, so every slice that publishes or handles the type inherits the
declaration, and there is no per-slice override:

<!-- snippet: sample_message_delivery_stub_types -->
<a id='snippet-sample_message_delivery_stub_types'></a>
```cs
public record CartPublished(Guid CartId, decimal Total);

public record PriceChanged(string Sku, decimal Price);
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/MessageDeliverySamples.cs#L8-L14' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_message_delivery_stub_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_declaring_message_delivery -->
<a id='snippet-sample_declaring_message_delivery'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/MessageDeliverySamples.cs#L16-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_message_delivery' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### What each guarantee means

`Delivery(…)` takes one of four guarantees. A guarantee is a promise about failure: what happens to a message when a
process crashes, a broker drops a connection or a handler throws halfway through. Each stronger guarantee costs more,
in storage, latency or code, so declare the weakest one the design can live with. A guarantee is a floor, the least the
design needs, so a configuration that delivers more still keeps it, with one exception, `AtMostOnce`
([Declared and inferred](#declared-and-inferred)). From weakest to strongest:

| Guarantee | Can it be lost? | Can it be handled twice? | Choose it for |
|-----------|-----------------|--------------------------|---------------|
| `FireAndForget` | yes | yes, if an end retries | telemetry, cache invalidation, notifications whose loss is harmless |
| `AtMostOnce` | yes | no | side effects that must not repeat, where a duplicate is worse than a miss |
| `AtLeastOnce` | no, once the sending transaction commits | yes | most business messages, with an idempotent handler |
| `EffectivelyOnce` | no, once the sending transaction commits | yes, but the second delivery has no effect | business messages whose producer may send the same thing twice |

#### FireAndForget

The message may be lost on a crash or a broker failure, and nothing tries it again. Nothing is stored on either side,
so it is the cheapest guarantee and the fastest. Choose it when a lost message costs nothing, usually because another
one replaces it soon: a price ticker, a metrics sample, a "this cache entry is stale" notice, a toast in a UI. A
`PriceChanged` message is the example above: if one goes missing, the next one carries the current price anyway.

#### AtMostOnce

The message is never handled twice, but it may be lost. Nothing redelivers it and nothing retries it: the sender sends
it once, as the work happens, and the listener handles it once or not at all. Choose it for a side effect that must not
repeat, where a duplicate does more harm than a miss: charging a card through a payment API that is not idempotent,
sending an SMS that costs money, firing a physical device. Losing one shows up as a gap a person or a reconciliation job
can notice and fix; repeating one can't be taken back.

#### AtLeastOnce

The message is never lost once the transaction that sends it commits, but it may be handled more than once. The sender
stores it with the work that sends it (an outbox), so it goes out if and only if that work commits. The listener keeps
it safe until it is handled, in one of two ways: it stores it before handling it (an inbox), or it leaves it with a
broker that redelivers what isn't acknowledged and acknowledges it only after the handler is done. Either way a crash
mid-handler means it is handled again after the restart, and a failure means it is retried. Choose it for most business messages: an order placed, a cart published, a payment received. The
price is that **the handler must be idempotent**. Handling the same message a second time has to leave the system as
the first time did, by checking state before acting, by an upsert instead of an insert, or by a natural key the
database refuses to store twice.

#### EffectivelyOnce

`AtLeastOnce`, plus explicit de-duplication on the listener: a duplicate is recognised and skipped, so it has no
effect. Choose it when the handler can't be made idempotent cheaply and the producer can send the same business message
twice: a user who clicks *Submit* twice, an upstream system that republishes after a timeout, a scheduler that fires
the same occurrence again after a failover.

::: warning EffectivelyOnce is not exactly-once delivery
No messaging system can promise that a message crosses a network exactly once. `EffectivelyOnce` still delivers at
least once; what it adds is that the second delivery is recognised by an identity and does nothing. The effect happens
once, the delivery doesn't.
:::

The de-duplication has to be explicit, keyed on something that identifies the business message, such as an order
number or an idempotency key the producer sets. Only de-duplication the listener reports counts, `Deduplicated` on its
observation, which Wolverine sets for a handler marked `[Deduplicated]`. There is no marker for "this handler is
idempotent": an idempotent handler is what `AtLeastOnce` asks of you, and it never turns a route into `EffectivelyOnce`. An inbox that refuses a message id it has already stored doesn't count
on its own: it only catches the *same* delivery arriving again, such as a broker redelivering after a lost
acknowledgement, and not a producer that sends the same business message twice as two separate messages with two ids.
A durable listener with an inbox delivers `AtLeastOnce`; only one that also de-duplicates delivers `EffectivelyOnce`.

### What each ordering means

The ordering says whether the messages of a type have to be processed in a particular order:

| Ordering | Meaning | Throughput | Choose it for |
|----------|---------|------------|---------------|
| `Unordered()` | any order, in parallel. The default | as many at a time as the listener allows | messages that don't depend on each other |
| `Sequential()` | one at a time, in the order they arrive | one at a time: a slow or failing message holds up every message behind it | a small stream where every message depends on the one before it |
| `OrderedBy(x => x.CartId)` | in order for each key, in parallel across keys | parallel across keys; a slow key holds up only its own messages | messages about one thing (a cart, an account, a stream) that must apply in order |

`OrderedBy(key)` is usually what a design means when it says "in order": the messages about one cart must apply in the
order they were sent, but two carts have nothing to do with each other. Pick the key that matches the consistency
boundary, often the stream or aggregate id. `Sequential()` costs all parallelism, so declare it only when every message
of the type really does depend on the one before it. `OrderedBy("CartId")` names the member as a string, and
`Message("Name")` declares a message whose type doesn't exist yet. Declaring the same message again replaces the earlier
declaration as a whole; it never adds a second one.

Ordering is a promise about the messages that succeed. A message retried in place holds up the messages behind it, but
one scheduled for a later retry, put back at the end of the queue or moved to a dead letter queue gives up its place, and
the messages behind it run first. A handler that can't tolerate a gap checks for it, usually with a version or sequence
number on the message.

The declaration lands on `EventModelDescriptor.Messages`, one `MessageDeliveryDescriptor` per type: the
`MessageType`, the `Guarantee` (null when only an ordering was declared), the `Ordering` and the `OrderingKey`.

### What the code does with it

A code-derived source reports what it observes of each message type: the endpoints it is sent to and received from,
how each holds the message (`EndpointDurability.Durable`, `Buffered` or `Inline`), whether the sender uses the outbox,
whether the listener uses the inbox and de-duplicates, whether an inline or buffered listener acknowledges only after
handling on a broker that redelivers what isn't acknowledged (`AcknowledgesAfterHandling`, <Badge type="tip" text="3.29.1" />,
buffered listeners <Badge type="tip" text="3.29.2" />), whether
the endpoint tries a message again after a failure (`Redelivers`), and the order the endpoint keeps. Wolverine does this from its
endpoint configuration; JasperFx defines the shape without knowing Wolverine:

<!-- snippet: sample_observing_message_delivery -->
<a id='snippet-sample_observing_message_delivery'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/MessageDeliverySamples.cs#L45-L61' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_observing_message_delivery' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

From the observations, each message infers what the configuration delivers **as built**, on `InferredGuarantee`
and `InferredOrdering`:

| Configuration | Inferred |
|---------------|----------|
| durable sender with the outbox; a durable listener with the inbox, or an inline or buffered listener that acknowledges after handling on a broker that redelivers | `AtLeastOnce` |
| the same, with de-duplication on the listener | `EffectivelyOnce` |
| inline sender with no redelivery; an inline listener, or a buffered listener that acknowledges on receipt, that doesn't retry and that nothing redelivers to | `AtMostOnce` |
| an end that can lose the message (a buffered sender, a buffered listener that acknowledges on receipt, an inline sender) on a route where an end can deliver it twice | `FireAndForget` |
| sequential listeners (or one listener with no parallelism) | `Sequential` |
| partitioning by a member, or a Kafka partition key | `OrderedBy(member)` |
| anything else | `Unordered` |

### The weakest link decides

A message's delivery is a chain, and a chain is as strong as its weakest link. The inference asks two questions of every
observed end:

- **Can a crash lose the message here?** Not at a durable sender with the outbox, a durable listener with the inbox, or
  an inline or buffered listener that acknowledges after handling on a broker that redelivers what isn't acknowledged.
  Anywhere else it can: a buffered sender, a buffered listener that acknowledges on receipt (what sits in its memory
  dies with the process), an inline sender, and an inline listener with nothing behind it, such as a local queue.
- **Can it deliver or handle the message twice?** Every end that keeps the message safe can, since keeping it safe means
  handing it over again after a crash: the outbox resends, the inbox replays, the broker redelivers. So can a buffered
  sender, and any end whose `Redelivers` says it tries again after a failure.

The route delivers `AtLeastOnce` when no end can lose the message, and `EffectivelyOnce` when every listener also
de-duplicates. It delivers `AtMostOnce` when no end can deliver it twice. Otherwise it delivers `FireAndForget`, which
includes the mixed case: a message that leaves a durable outbox and lands on a listener that buffers it in memory is lost
if that listener's process dies, and may arrive twice from the outbox, so it is neither. `InferredGuaranteeNote` names
the ends that held the route below what another end delivers: *the listener on local://carts is buffered; the sender on
rabbitmq://queue/carts may send it twice from the outbox*.

A durable sender with the outbox limits nothing on its own once a listener is observed: whether a redelivery is harmless
is decided where the message is handled. With only senders observed, it gives `AtLeastOnce`. An endpoint that can't say
whether it redelivers (`Redelivers` is null) never counts against `AtMostOnce`.

::: tip Acknowledging after handling is the listener's half of at-least-once (3.29.1)
A listener that acknowledges a message only once the handler is done, on a broker that delivers it again when it isn't
acknowledged, loses nothing to a crash: the broker still has it. On the listening side that is as good as an inbox, so
such a listener counts as `AtLeastOnce` and needs no inbox. The sending side is unchanged: a message that must commit
with the slice's events still needs the durable outbox, because nothing else stops it going out for work that rolled
back, or not going out for work that committed. 3.29.0 read such a listener as an inline one that redelivers, which
gave `FireAndForget`.

What decides is **when** the listener acknowledges, not its mode <Badge type="tip" text="3.29.2" />. Most buffered
listeners acknowledge a message as soon as it is in memory, so a crash loses whatever is still queued, and they stay
lossy: `FireAndForget` behind the outbox, `AtMostOnce` when nothing retries. A buffered listener that settles each
message only once it is handled, such as Wolverine's Kafka listener, whose committed offset never passes a record still
in its buffer, reports `AcknowledgesAfterHandling` and counts as `AtLeastOnce` on the listening side, like an inline
one. 3.29.1 ignored the flag on a buffered listener.
:::

Ordering works the same way. Every endpoint that reports an order has to keep it: one listener that processes in
parallel makes the message `Unordered`, and `InferredOrderingNote` names it (*the listener on local://carts processes in
parallel*). Endpoints that partition by different members keep no order at all. A sender that says nothing about order
leaves it to the listener.

### Declared and inferred

The two values answer different questions. The **declared** value is what the design needs, written by the people who
know the domain. The **inferred** value is what the configuration delivers **as built**, worked out from what the code
does. Neither is right by default, so when they differ the model doesn't pick one silently: it records a disagreement
on the model's hotspots, beside the others, naming both values and the endpoint
([A delivery the configuration breaks is a hotspot](/event-modeling/hotspots#a-delivery-the-configuration-breaks-is-a-hotspot)):

> ⚠ `Delivery of CartPublished: declared AtLeastOnce, but the configuration delivers FireAndForget: the sender on rabbitmq://queue/carts is buffered`

The fix is one of two. Either the configuration is wrong, and the team changes the endpoint, or the declaration was
stronger than the design needs, and the team changes the declaration. Which one is a conversation, not something a tool
can decide.

A guarantee is a floor: the least the design needs. A configuration that delivers more keeps it and raises no hotspot,
so a declared `FireAndForget` on a durable route isn't a disagreement, and `EffectivelyOnce` keeps a declared
`AtLeastOnce`. The overhead of a stronger configuration isn't hidden: `describe-event-model` still shows the inferred
value beside the declared one, so a team paying for storage the design doesn't need can see it without a warning.

| Declared | Kept by |
|----------|---------|
| `FireAndForget` | anything |
| `AtMostOnce` | `AtMostOnce` only |
| `AtLeastOnce` | `AtLeastOnce`, `EffectivelyOnce` |
| `EffectivelyOnce` | `EffectivelyOnce` |

The exception is `AtMostOnce`. It is a promise that the message is never handled twice, and every stronger guarantee
gets its strength by redelivering, so a declared `AtMostOnce` on a durable route, or on any route that redelivers,
disagrees. Orderings are floors too: sequential processing keeps every ordering, partitioning by the same key keeps
`OrderedBy`, and `Unordered` asks for nothing, so nothing disagrees with it.

`GuaranteeSource` and `OrderingSource` say whether each value was `Declared`, `Inferred` or `DeclaredAndInferred`, and
all of these go on the wire beside the declared values. With nothing declared, the inferred value is the model's answer
(`EffectiveGuarantee`, `EffectiveOrdering`), and nothing disagrees. A message nothing observed, one that never leaves the
process, has no inferred value.

### A message nobody declared

A message nobody declared has no disagreement, however it's configured. One case is worth asking about all the same: a
slice that appends events **and** publishes or sends a message has made a promise it may not know about. If the events
commit and the message is lost, or the message goes out and the events roll back, the rest of the system sees something
that didn't happen. Whether the message must commit with the events is the outbox question, so the model asks it as a
standard [question](/event-modeling/hotspots#a-question-is-the-red-card), `HotspotDescriptor.UndeclaredDelivery("CartPublished")`:

> ❓ `Must CartPublished commit with the slice's events? Declare its delivery guarantee: model.Message<CartPublished>().Delivery(DeliveryGuarantee.…)`

The answer is a declared guarantee: `AtLeastOnce` or `EffectivelyOnce` when the message must commit with the events,
`FireAndForget` or `AtMostOnce` when it doesn't have to. Declaring an ordering alone doesn't answer it. The deriving
source decides when the question applies; Wolverine asks it for exactly that case, and for nothing else.

### Describing a message

Each message describes itself for a report such as `describe-event-model`, with its declaration, what was
inferred, and what was observed:

<!-- snippet: sample_describing_message_delivery -->
<a id='snippet-sample_describing_message_delivery'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/MessageDeliverySamples.cs#L68-L82' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_describing_message_delivery' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### What it means for Wolverine

JasperFx only defines the declarations and the inference. [Wolverine](https://wolverinefx.io) reads its own endpoint
configuration and reports an observation for every endpoint a message type crosses: the endpoints it is routed to, and
the endpoints its handler listens on, local queues included. Each guarantee and each ordering maps onto Wolverine
configuration like this:

| Guarantee | Sender | Listener | Also |
|-----------|--------|----------|------|
| `FireAndForget` | anything | anything | nothing: every configuration keeps it. A [buffered](https://wolverinefx.io/guide/runtime.html#endpoint-types) endpoint, `BufferedInMemory()`, is the cheapest |
| `AtMostOnce` | `SendInline()` on the subscriber rule, with no [sending failure rule](https://wolverinefx.io/guide/messaging/sending-error-handling.html) that retries | `BufferedInMemory()`, which acknowledges on receipt, or `ProcessInline()` on an endpoint nothing redelivers to. Not an inline or native-ack listener on a broker that redelivers, and never the durable inbox | no [error policy](https://wolverinefx.io/guide/handlers/error-handling.html) that retries or requeues the message (`RetryTimes`, `RetryWithCooldown`, `ScheduleRetry`, `Requeue`, `MaximumAttempts` above 1), on the handler or globally |
| `AtLeastOnce` | the [durable outbox](https://wolverinefx.io/guide/durability/#using-the-outbox-for-outgoing-messages): `UseDurableOutbox()`, or `opts.Policies.UseDurableOutboxOnAllSendingEndpoints()` | the [durable inbox](https://wolverinefx.io/guide/durability/#using-the-inbox-for-incoming-messages): `UseDurableInbox()`, or `opts.Policies.UseDurableInboxOnAllListeners()`; or `ProcessInline()` or a native-ack listener on a broker that redelivers what isn't acknowledged, since the listener acknowledges only after handling. A local queue has no broker behind it, so only the inbox counts there | message persistence for the outbox, such as `opts.PersistMessagesWithPostgresql(...)`; an [idempotent handler](https://wolverinefx.io/tutorials/idempotency.html) |
| `EffectivelyOnce` | the durable outbox | as for `AtLeastOnce` | `[Deduplicated]` on the handler: [logical message de-duplication](https://wolverinefx.io/guide/durability/idempotency.html#logical-message-deduplication) by a business id |

For a [local queue](https://wolverinefx.io/guide/messaging/transports/local.html#durable-local-messages) the sender and the
listener are the same queue, so one switch covers both: `opts.LocalQueue("...").UseDurableInbox()`, or
`opts.Policies.UseDurableLocalQueues()` for every local queue. A durable endpoint in an application with no message
persistence has neither an outbox nor an inbox, and is reported that way.

Wolverine's inbox already discards a message id it has stored, and an
[in-memory idempotency guard](https://wolverinefx.io/guide/messaging/listeners.html#in-memory-idempotency-guard),
`WithInMemoryIdempotency()`, does the same on a buffered, inline or native-ack listener. Both key on the envelope id, so
neither is the explicit de-duplication `EffectivelyOnce` asks for, and neither is an `[Idempotent]` marker of any kind;
there is none. In practice `EffectivelyOnce` means an at-least-once listener, the durable inbox or an inline listener on
a broker that redelivers, with `[Deduplicated]` on the handler.

| Ordering | Listener | Also |
|----------|----------|------|
| `Unordered()` | nothing: listeners process in parallel by default | |
| `Sequential()` | `Sequential()` with one listener (`ListenerCount(1)`), `opts.LocalQueue("...").Sequential()`, or [`ListenWithStrictOrdering()`](https://wolverinefx.io/guide/messaging/listeners.html#strictly-ordered-listeners) | sequential processing is per node: across a cluster only `ListenWithStrictOrdering()`, which listens on one node, keeps one sequence |
| `OrderedBy(key)` | [`PartitionProcessingByGroupId(...)`](https://wolverinefx.io/guide/messaging/partitioning.html#partitioned-processing-at-any-endpoint) on the listener | a [message partitioning rule](https://wolverinefx.io/guide/messaging/partitioning.html#specifying-grouping-rules) that groups the message by the key, such as `opts.MessagePartitioning.ByMessage<T>(x => x.Key.ToString())`; a [partitioned topology](https://wolverinefx.io/guide/messaging/partitioning.html#global-partitioning) or a [Kafka topic](https://wolverinefx.io/guide/messaging/transports/kafka.html#publishing-by-partition-key), which keys each record by the group id, keeps the order on the way there. Partitioned processing on one listener is per node too: across a cluster, pin the listener with `ExclusiveNodeWithParallelism()` or use global partitioning |

::: warning The outbox and the inbox are your choice, per route
The durable outbox and inbox cost a database write per message on each side. They are a choice the team makes for each
route, and Wolverine never turns them on because a model declares `AtLeastOnce`. They are never defaults, and Wolverine's
`scaffold` command never changes configuration: for each declaration the configuration doesn't meet, it prints a notice
naming the configuration line that would meet it and the endpoint it belongs on, and leaves the decision to you.
:::

Wolverine's documentation has the details: what it reads from each endpoint and how `describe-event-model` shows it in
[Delivery guarantees and ordering](https://wolverinefx.io/guide/command-line.html#delivery-guarantees-and-ordering), the
`scaffold` notices in
[Delivery and ordering notices](https://wolverinefx.io/guide/command-line.html#delivery-and-ordering-notices), and a worked
introduction in the
[Event Modeling tutorial](https://wolverinefx.io/tutorials/event-modeling.html#delivery-guarantees-and-ordering).

## Rules and Questions

Example Mapping puts a layer between a story and its examples: the rules. On an Event Model the slice is the story, a rule is something that has to hold, and the specifications are the examples under each rule. Whatever nobody in the room could answer goes on a red card as a question.

<!-- snippet: sample_declaring_rules_and_questions -->
<a id='snippet-sample_declaring_rules_and_questions'></a>
```cs
public class IncidentAssignmentRules : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder model)
    {
        model.Command<AssignIncident>()
            // What has to hold. Each rule wants at least one specification claiming it
            .Rule("An agent holds at most five open incidents")
            .Rule("An incident has one assignee at a time")
            // What nobody in the room could answer
            .Question("Does an incident on hold count toward an agent's five?");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/ExampleMappingSamples.cs#L8-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_rules_and_questions' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

- **Rules are declared on the model and claimed by specifications.** `Rule("...")` puts the rule on the slice's `Rules`. A specification claims one by its text. The two are matched by that text, trimmed and otherwise exact, so write the rule once and copy it.
- **A rule with no example is a hotspot.** So is a claim on a rule the slice doesn't declare, which is also how a typo in a claim shows up. See [hotspots](/event-modeling/hotspots#a-rule-with-no-example-is-a-hotspot).
- **A question is a conversation, not a test.** `Question("...")` is a [prose hotspot](/event-modeling/hotspots#a-question-is-the-red-card) that the canvas draws as a red question card. Delete the line when the question is answered. If the answer turns out to be a rule, declare the rule.
- **Many rules mean the slice is doing too much.** At five rules the slice's `ExampleMap.IsSplitCandidate` turns on and the canvas says so. Nothing is wrong with the model, so that one is a flag and not a hotspot.

From Bobcat 1.2.3, a specification claims a rule with `Rule` on its attribute: `[BobcatSpec(typeof(AssignIncident), Rule = "An agent holds at most five open incidents")]`. `Rule` on `[BobcatSlice]` at the class is the default for every specification in the class that states none and is bound to the class's slice, and a specification's own `Rule` wins.

Rules never come from code. Finding one would mean reading method bodies, the same reason the code never fills `RejectionReasons`. They come from you, or from a board import where the board states them.

A rule isn't a refusal. `Refuses("Agent is at capacity")` is a way the command can say no, and `Rule("An agent holds at most five open incidents")` is why. One rule often has several examples under it, and only some of them refuse.

`slice.ExampleMap` reads it all back, grouped the way the session laid it out:

<!-- snippet: sample_reading_the_example_map -->
<a id='snippet-sample_reading_the_example_map'></a>
```cs
public static void read_the_example_map(EventModelSliceDescriptor slice, IReadOnlyDictionary<string, bool> passed)
{
    var map = slice.ExampleMap;

    foreach (var rule in map.Rules)
    {
        // The descriptor does the grouping. The verdict is yours, from your own run evidence
        var state = !rule.HasExamples ? "no examples"
            : rule.Specifications.Any(id => passed.TryGetValue(id, out var ok) && !ok) ? "in progress"
            : rule.Specifications.All(passed.ContainsKey) ? "done"
            : "not run yet";

        Console.WriteLine($"{rule.Text} ({(rule.Declared ? "declared" : "claimed only")}): {state}");

        foreach (var identity in rule.Specifications)
        {
            Console.WriteLine($"  {identity}");
        }
    }

    foreach (var identity in map.SpecificationsWithoutRule)
    {
        Console.WriteLine($"(no rule) {identity}");
    }

    foreach (var question in map.Questions)
    {
        Console.WriteLine($"? {question}");
    }

    if (map.IsSplitCandidate)
    {
        Console.WriteLine($"{map.Rules.Count} rules: think about splitting this slice");
    }

    // A rule nobody has an example for, or a claim on a rule the slice doesn't declare
    foreach (var hotspot in slice.RuleHotspots)
    {
        Console.WriteLine($"⚠ {hotspot.Origin}: {hotspot.Rule}");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/ExampleMappingSamples.cs#L29-L73' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reading_the_example_map' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The descriptor gives you the grouping and not the verdict. Whether a rule is done (every specification under it passes) or still in progress (one fails) is run evidence, and that lives with whatever ran the specifications.

## A Default Aggregate

Most commands in a chapter decide against the same aggregate. Say so once with `ForAggregate<T>()`, the companion to `InChapter()`:

```csharp
public override void Configure(EventModelBuilder model)
{
    model.InChapter("BookingAppointments");
    model.ForAggregate<Appointment>();          // or ForAggregate("Appointment")

    model.Command<ConfirmAppointment>()         // decides against Appointment
        .Emits<AppointmentConfirmed>();

    model.Command<RescheduleAppointment>()
        .Against<Calendar>()                    // an explicit Against replaces the default
        .Emits<AppointmentRescheduled>();

    model.Command<ProposeAppointment>()
        .StartsStream<Appointment>()            // a slice that starts a stream ignores the default
        .Emits<AppointmentProposed>();

    model.Command<RecordWalkIn>()
        .NoAggregate()                          // deliberately none
        .Emits<WalkInRecorded>();

    model.Command<BookSlot>()
        .DeciderModel<SlotBooking>()            // a DCB decider model instead
        .Emits<SlotBooked>();
}
```

The rules:

- The last `ForAggregate` wins, and applies to every **command** slice opened after it that declares none of `Against`, `StartsStream`, `NoAggregate` or `DeciderModel`. Earlier slices, views, automations and translations are untouched.
- Like `InDomain` and `InChapter`, it never carries into another definition: each definition gets a fresh builder.
- `ForAggregate` also declares the aggregate on the model. `Aggregate<T>()` is unchanged: it declares an aggregate and sets no default.
- `NoAggregate()` is for a slice that genuinely decides against nothing. Tooling such as Wolverine's scaffold stops warning about the missing aggregate. Combining it with `Against` on one slice throws.
- `DeciderModel<T>()` only records the decider type for now; how its events are selected waits on the Dynamic Consistency Boundary design.

Each slice says *why* it has its aggregate on `AggregateDeclaration` -- `Default`, `Explicit`, `None` or `DeciderModel` -- so tooling can explain it. A default-applied aggregate is still a declared claim: if the handler decides against something else, the code wins and the difference becomes a hotspot.

## Aggregates

You can declare the aggregates in the model itself. The events each aggregate applies get filled in from the code later:

<!-- snippet: sample_declaring_aggregates -->
<a id='snippet-sample_declaring_aggregates'></a>
```cs
public class HelpdeskAggregates : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder model)
    {
        model.Aggregate<Incident>();
        model.Aggregate("Customer", AggregateKind.ReadAggregate);
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/DeclaringTheModelSamples.cs#L76-L89' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_aggregates' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Identity types

Say what identifies an aggregate's stream with `IdentifiedBy<T>()`, right after declaring the aggregate with `Aggregate<T>()` or `ForAggregate<T>()`:

<!-- snippet: sample_declaring_an_aggregate_identity -->
<a id='snippet-sample_declaring_an_aggregate_identity'></a>
```cs
public record IncidentId(Guid Value);

public class HelpdeskIdentities : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder model)
    {
        // The aggregate's stream is identified by a strong-typed id
        model.Aggregate<Incident>().IdentifiedBy<IncidentId>();

        // Before the types exist, by name
        model.Aggregate("Customer").IdentifiedBy("CustomerNumber");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/DeclaringTheModelSamples.cs#L127-L145' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_an_aggregate_identity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

That lands on `AggregateDescriptor.IdentityType`. Wolverine's scaffold reads it to write strong-typed ids, and Bobcat's generated specifications use it to mint one (`new IncidentId(Guid.NewGuid())`).

You don't need it once the code exists. The store reads the identity type off the aggregate's single-stream projection (the `TId` of `SingleStreamProjection<TDoc, TId>`), and that derived claim wins. If it differs from what you declared, the model carries a `SourceDisagreement` hotspot on the `AggregateIdentity` role. `IdentifiedBy` with no aggregate declared before it throws.

## Modules are Domains

In a modular monolith, a module is a `Domain`. Membership is **declared, never inferred** -- nothing in the Critter Stack is going to guess a module from your namespace or assembly names on its own. You declare it with policies in the model:

<!-- snippet: sample_declaring_modules_as_domains -->
<a id='snippet-sample_declaring_modules_as_domains'></a>
```cs
public class HelpdeskModules : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder model)
    {
        // Everything in a namespace, and the namespaces beneath it...
        model.Domain("Incidents").IncludesNamespace("IncidentService.Incidents");

        // ...or the namespace of a marker type...
        model.Domain("Billing").IncludesNamespaceOf<BillingModule>();

        // ...or one specific handler
        model.Domain("Retention").Includes<IncidentRetentionHandler>();
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/DeclaringTheModelSamples.cs#L91-L110' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_modules_as_domains' title='Start of snippet'>anchor</a></sup>
<a id='snippet-sample_declaring_modules_as_domains-1'></a>
```cs
public class ModularMonolithModel : EventModelDefinition
{
    public override void Configure(EventModelBuilder model)
    {
        // Everything in the Billing module's namespace is Billing...
        model.Domain("Billing").IncludesNamespace("EventTests.EventModeling.Modules.Billing");

        // ...and Shipping is declared by a marker type's namespace
        model.Domain("Shipping").IncludesNamespaceOf<ShippingModule>();
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/EventTests/EventModeling/DomainDeclarationTests.cs#L17-L31' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_declaring_modules_as_domains-1' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

or right on the handler or HTTP endpoint, either on the class or on a single method:

<!-- snippet: sample_domain_attribute_on_a_handler -->
<a id='snippet-sample_domain_attribute_on_a_handler'></a>
```cs
[Domain("Retention")]
public class IncidentRetentionHandler
{
    public void Handle(ArchiveIncident command)
    {
        // archive the incident
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/DeclaringTheModelSamples.cs#L114-L125' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_domain_attribute_on_a_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine uses these when it derives slices from your handlers, so that two modules handling the same message come out as two slices in two different domains.

The most specific declaration wins:

1. `[Domain]` on the handler method
2. `[Domain]` on the handler or endpoint class
3. A policy naming the type with `Includes<T>()`
4. The *deepest* matching namespace policy -- `MyApp.Billing` covers `MyApp.Billing.Invoices`, but not `MyApp.BillingReports`
5. An assembly policy

`EventModelDomains.Resolve()` applies these rules, and it does two things you should know about. First, if two declarations at the same level name different domains, it won't pick one -- it reports the result as ambiguous. Second, every other declaration that disagreed with the answer comes back in `Conflicts`, even when it was legitimately overridden. A namespace policy that says `Billing` overridden by an attribute that says `Shipping` might be exactly what you meant, or it might be a mistake, and only you know which.

## Marking a Guess

A board import has to guess some of what you'd normally decide: which aggregate a command decides against, whether it starts the stream, the pattern, the trigger. `Inferred()` marks the hint written just before it as one of those guesses, so the compiled model still says so after the import's own output is gone:

<!-- snippet: sample_marking_inferred_hints -->
<a id='snippet-sample_marking_inferred_hints'></a>
```cs
public class ImportedIncidentAssignment : EventModelDefinition
{
    public override string Name => "Helpdesk";

    public override void Configure(EventModelBuilder model)
    {
        // The import worked the chapter's aggregate out from the board's examples. It's a guess for
        // every command that takes the default, until this one Inferred() is deleted
        model.ForAggregate<Incident>().Inferred();

        model.Command<AssignIncident>()
            // Takes the default, and the marker with it
            .Emits<IncidentAssigned>();

        model.Command("ReopenIncident")
            // A guess on this slice alone. Inferred() marks the hint written just before it
            .StartsStream("IncidentReview").Inferred()
            .TriggeredBy(TriggerKind.Http).Inferred()
            .Emits("IncidentReopened");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/ExampleMappingSamples.cs#L78-L102' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_marking_inferred_hints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

- **It marks the hint straight before it.** It can follow `Against`, `StartsStream`, `StartsOrAppendsTo`, `Pattern`, `TriggeredBy` and `Decides`. A `By` or `ByTag` after a `Decides` is part of that hint. Straight after the opener, as in `model.Command<AssignIncident>().Inferred()`, it marks the pattern the opener declared. Anywhere else it throws when the definition is built, and the message names the hints it can follow.
- **Each marker is a hotspot until you delete it.** Deleting `Inferred()` is how you say "decided". See [hotspots](/event-modeling/hotspots#an-inferred-hint-is-a-hotspot).
- **`ForAggregate<T>().Inferred()` marks the chapter's default.** Every command that takes the default takes the marker with it, and one deletion decides it for all of them. A slice that says its own `Against`, `StartsStream` or `NoAggregate` didn't take the guess, so it isn't marked.

The markers are on the slice descriptor as `InferredHints`, each naming the role the hint fills and, where a slice has several of one role, the type:

<!-- snippet: sample_reading_inferred_hints -->
<a id='snippet-sample_reading_inferred_hints'></a>
```cs
public static void read_the_inferred_hints(EventModelSliceDescriptor slice)
{
    foreach (var hint in slice.InferredHints)
    {
        // The role is the stable name. The type says which one, where a slice has several
        var standing = slice.IsConfirmed(hint) ? "the code agrees" : "undecided";
        Console.WriteLine($"{slice.Name}: {hint.Role} {hint.Type?.Name ?? hint.Value} is a guess ({standing})");
    }

    // The question a forward step asks before it acts on a hint
    if (slice.IsInferred(EventModelRole.AggregateTypes))
    {
        Console.WriteLine($"{slice.Name}: the aggregate was inferred, so check it before scaffolding");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/ExampleMappingSamples.cs#L106-L124' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reading_inferred_hints' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## When the Code Shows Up

Everything you declare sits on the bottom rung of the [provenance ladder](/event-modeling/descriptors#provenance-decides-the-merge). Once Wolverine derives a role from your code, the derived claim wins. If the two agree, nothing happens at all. If they don't, the merge keeps the code's answer and records yours as a [source disagreement](/event-modeling/hotspots#a-source-disagreement-is-a-hotspot), naming the model that declared it.

That's the workflow in a nutshell:

1. Stub the types
2. Declare the model
3. Write the specifications -- they'll be red
4. Build the handlers until the specifications pass and the disagreements go away

Some things never come from code. Slice names, trigger labels like "Agent clicks Escalate", domains and chapters only ever come from declarations, so those stay yours. Specification links can come from the specifications themselves -- see [Links from the specifications](/event-modeling/descriptors#links-from-the-specifications).

A link can carry the example the specification states, so a console draws a slice's examples before any spec file exists. `LinksToSpecification(identity, body)` takes a `SpecificationBody` beside the identity: the givens, the one act and the outcomes, in the same kinds Bobcat's scenario model uses. This is what an import writes for a board's examples; you would rarely type one by hand.

```cs
model.Command<EnrolStudent>()
    .LinksToSpecification("Enrol Student/Refuses a full course", new SpecificationBody
    {
        GivenEvents = [new GivenEventDescriptor("CourseOpened") { Values = new Dictionary<string, string> { ["CourseId"] = "c-1", ["Seats"] = "0" } }],
        Act = SpecificationActDescriptor.MessageReceived("EnrolStudent", new Dictionary<string, string> { ["CourseId"] = "c-1", ["StudentId"] = "s-2" }),
        Outcomes = [SpecificationOutcomeDescriptor.Refusal("Course is full")],
    });
```

An event that another writer saves while the act runs, after the act has read, goes in `ConcurrentEvents` rather than `GivenEvents`. It is what Bobcat's `WhileActingOn<TAggregate>(id, ...)` arranges, and it lets a body state a race without a note:

```cs
model.Command<CommissionCab>()
    .LinksToSpecification("CommissionCab/refuses the second of two at the same instant", new SpecificationBody
    {
        ConcurrentEvents = [new GivenEventDescriptor("CabCommissioned") { Values = new Dictionary<string, string> { ["Number"] = "12" }, Stream = "Cab" }],
        Act = SpecificationActDescriptor.HttpRequest("POST", "/cabs", "CommissionCab", new Dictionary<string, string> { ["Number"] = "12" }),
        Outcomes = [SpecificationOutcomeDescriptor.Refusal("There is already a cab 12")],
    });
```

`ConcurrentEvents` is null when there are none, and is left off the wire then, so a body without it serializes as it always has.

The body sits on the `Declared` rung with the rest of the definition. When the spec is written and its manifest carries a body for the same identity, that one replaces yours, and the two are never a disagreement -- see [Specification bodies](/event-modeling/descriptors#specification-bodies).

::: tip
For a while, this builder could only name, group and annotate slices -- the [overlay](/event-modeling/overlay). The provenance ladder is what made it safe to declare roles again: a declaration can no longer overwrite what the code actually does.
:::

## Registering the Model

Register each definition with the container, the same way as an overlay -- or all of them at once with `AddDiscoveredEventModels(assembly)`. A definition that doesn't override `Name` contributes to the application's model, so one definition per chapter merges with the code without any further wiring:

<!-- snippet: sample_registering_declared_models -->
<a id='snippet-sample_registering_declared_models'></a>
```cs
services.AddEventModel<EscalationModel>();
services.AddEventModel<HelpdeskModules>();
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/DeclaringTheModelSamples.cs#L176-L181' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_registering_declared_models' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->
