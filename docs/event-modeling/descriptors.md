# Descriptors and the Wire

Every source of an Event Model — Wolverine's chains, the Bobcat generator, a source generator, your overlay — writes into the same two records, and every viewer reads from them. This page is the shape.

## `EventModelSliceDescriptor`

One slice. The positional constructor is the original 2.x shape and is kept source- and binary-compatible; everything added since is an `init` property with a safe default, so older payloads and precompiled callers keep working.

"Derived" below is where a role normally comes from once code exists. Every one of them can also be [declared](/event-modeling/declaring) for design-first work; a declaration sits on the lowest rung, so the derived claim wins when both are present.

| Slot | Filled by | Holds |
|------|-----------|-------|
| `Name` | Both | Display name, unless `Label` gives one in the domain's language; also the merge key across sources |
| `Label` | Computed | The name with the labelled type the slice is named after replaced by its label, or null. Display only, computed on every read like `Elements`. See [Labels](#labels) |
| `Pattern` | Derived | `Command`, `View`, `Automation`, `Translation` or `Query` |
| `TriggerKind` | Derived | `Http`, `Grpc`, `MessageHandler`, `JobScheduler`, `Human`, `External` — on a merged slice, *how* the code receives the trigger |
| `TriggeredBy` | Merge | *Who* triggers the slice when that differs from how — `Human` beside a derived `Http`, `Grpc` or `MessageHandler`. See [Who and how](#who-triggers-a-slice-and-how-the-code-receives-it) |
| `TriggerOrigin` | Derived | HTTP verb + route (and the route name, `HttpRouteName`, when there is one), gRPC service + method, or a label |
| `TriggerType` | Derived | CLR type of the trigger, e.g. an inbound request DTO |
| `TriggerLabel` | **Overlay** | "Agent clicks Close" |
| `CommandType` | Derived | The inbound message type |
| `HandlerType` | Derived | The user's handler or endpoint class — distinct from the aggregates, and never generated code. See [Handler identity](#handler-identity) |
| `HandlerMethod` | Derived | The name of the user's handler or endpoint method on `HandlerType` |
| `AdditionalEntryPoints` | Merge | The ways into the slice beyond the one `TriggerKind` and `HandlerType` name. See [Two entry points to one command](#two-entry-points-to-one-command) |
| `AggregateTypes` | Derived | Projected write models the handler decides against |
| `EmittedEvents` | Derived | Events the slice writes, in declaration order |
| `PublishedMessages` | Derived | Non-event messages — cascaded commands, integration messages |
| `ProjectionTypes` | Derived | Projections consuming the slice's events |
| `ReadModelTypes` | Derived | Read models the slice produces |
| `ConsumedEvents` | Derived | Events the slice's projection / read model / automation **applies** |
| `ReadsFrom` | Derived | Read models the slice **reads before deciding**, or what a `Query` slice reads and returns |
| `ExternalSystems` | Derived | Systems on either end of a translation |
| `Specifications` | Derived (mostly) | Bound specs by `{Feature}/{Scenario}` plus resolved types, and optionally the example each states as a `Body`. See [Specification bodies](#specification-bodies) |
| `Hotspots` | Both | Pending specs (derived) and prose (overlay), a prose one marked `IsQuestion` when it's an Example Mapping question |
| `Domain` | **Declared** | Bounded context -- in a modular monolith, the module |
| `Chapter` | **Declared** | A named span of slices — the navigation unit above `Domain` |
| `StartsStream` | Either | The aggregate whose stream the slice *starts*, as against appends to |
| `AggregateDeclaration` | **Declared** | *Why* the slice has its aggregate: `Default` (from `ForAggregate`), `Explicit`, `None` or `DeciderModel` |
| `DeciderModel` | **Declared** | The Dynamic Consistency Boundary decider model the slice decides through |
| `Origin` | Any source | *Which* source contributed the slice — a file path, a suite or assembly name, a store URI. Stamp it and a [source disagreement](/event-modeling/hotspots#a-rung-is-not-an-identity) names a party rather than a rung |
| `EventTags` | Either | The consistency tags each emitted event carries, by tag name — see [Consistency boundaries](#consistency-boundaries) |
| `Reads` | Either | What a command slice reads *by tag* before deciding: a model or a projection, the tag, and the command member supplying its value |
| `BoundaryQuery` | Computed | The boundary the reads imply: one term per tag with the emitted events carrying it. Computed on every read like `Elements` |
| `BoundaryDisagreements` | Computed | A `SourceDisagreement` on `Reads`, marked with `BoundaryReadType`, per model or projection whose declared `.Of<…>()` event types differ from what the code reads through it. Computed on every read like `PatternViolations`, and drawn as a `Hotspot` element the same way. See [A boundary the code does not read](/event-modeling/hotspots#a-boundary-the-code-does-not-read-is-a-hotspot) |
| `UntaggedProjections` | **Declared** | Projections the boundary deliberately leaves out |
| `RejectionReasons` | Declared, Specified | The ways a command slice can refuse. Never derived: that would mean reading method bodies |
| `Rules` | **Declared** | The rules the slice declares, Example Mapping's middle layer. Never derived. See [Rules and the example map](#rules-and-the-example-map) |
| `ExampleMap` | Computed | The rules with the specifications grouped under the rule each claims, the specifications that claim none, and the open questions. Computed on every read like `Elements` |
| `InferredHints` | **Declared** | The hints marked as guesses with `Inferred()`: the role each fills (`AggregateTypes`, `StartsStream`, `Pattern`, `TriggerKind` or `TriggerLabel`, `DeciderModel`), the value guessed, and the type where the hint names one. A merge unions them and never drops one |
| `InferredHintHotspots` | Computed | One `InferredHint` hotspot per marker, saying whether a higher rung agrees or says otherwise. Computed on every read like `PatternViolations`, and drawn as a `Hotspot` element the same way |
| `RuleHotspots` | Computed | An `UnclaimedRule` hotspot per declared rule with no specification, an `UndeclaredRule` per claimed rule the slice doesn't declare. Computed on every read like `PatternViolations` |
| `Actor` | Either | Who triggers the slice, by name, with the roles the slice requires |
| `ExternalEvents` | Either | Which consumed events come from an external system, and which one |
| `Schedule` | Either | The cadence of a scheduled automation: an interval, a cron expression or a named schedule |
| `Screen` | **Declared** | The name of the screen a human trigger acts through; also a `Screen` element in the wireframe lane |
| `Description` / `ElementDescriptions` | Either | Prose about the slice and about each element, by type. The richer text wins a merge; never a disagreement |

### What a slice reads

The first three roles above record what a slice *produces*. `ConsumedEvents` and `ReadsFrom` are the other direction, and without them two ordinary arrows could not be drawn at all:

- **State View** — event → read model, across slices. Nothing could say "this projection applies `AccountOpened`", so a View slice existed on a canvas only when somebody declared one.
- **Automation input** — Event → Read Model (todo list) → ⚙ Command. `ReadModelTypes` meant "reads from *or* produces", so nothing linked a read model *to* a processor.

Each `ConsumedEvents` entry becomes an `Event` element in the consuming slice's own event-stream lane — the "repeat the sticky where it is consumed" convention — and each `ReadsFrom` entry a `ReadModel` element pointing at the processor. An event a slice both emits and consumes is **one** element, and the same for a read model it both reads and produces.

`TriggerOrigin` merges as one value, except for `HttpRouteName`: a known route name beats an unknown one even when the other source's origin wins, and two different known names for the same origin leave a `SourceDisagreement` on `TriggerOrigin`.

### Who triggers a slice, and how the code receives it

`Human` answers *who* triggers a slice. Every other `TriggerKind` answers *how* the code receives it. A board or a declaration usually says `Human`; Wolverine derives `MessageHandler`, `Http` or `Grpc`. Those two claims don't disagree, so the merge keeps both:

- `TriggerKind` holds the derived *how*, with its `TriggerOrigin` (verb + route, or gRPC service + method) and the slice's `HandlerType` / `HandlerMethod`.
- `TriggeredBy` holds the declared `Human`.
- No hotspot is raised. `ProvenanceFor(EventModelRole.TriggerKind)` reads `Derived` and `ProvenanceFor(EventModelRole.TriggeredBy)` reads `Declared`.

A slice that hasn't met any code keeps `Human` on `TriggerKind`, and `TriggeredBy` stays null. `IsTriggeredByHuman()` answers the question either way.

| Declared | Derived | Result |
|----------|---------|--------|
| `Human` | `Http` | Compatible: `TriggerKind = Http`, `TriggeredBy = Human` |
| `Human` | `Grpc` | Compatible: `TriggerKind = Grpc`, `TriggeredBy = Human` |
| `Human` | `MessageHandler` | Compatible: `TriggerKind = MessageHandler`, `TriggeredBy = Human` |
| `Human` | `Human` | Same claim; nothing to merge |
| `Human` | `JobScheduler` | `SourceDisagreement` on `TriggerKind`: a schedule is not a person |
| `Human` | `External` | `SourceDisagreement` on `TriggerKind`: another system is not a person |
| any other pair of different kinds | | `SourceDisagreement` on `TriggerKind`, as before |

The rule is symmetric and doesn't depend on the rungs. `TriggerKindCompatibility.IsCompatibleWith` and `CanBeHumanTriggered` are the table in code.

<!-- JEREMY: why "who" and "how" are different questions, with the CritterCrush rehearsal as the example -->

### Two entry points to one command

Wolverine.HTTP names an endpoint's slice for its request type, the same name a message handler for that command gets, so the two fold into one slice. Both claims are true, so the fold raises no hotspot on the roles that name an entry point. Whichever source came first, the merged slice keeps the HTTP side:

- `TriggerKind` is `Http`, beside the route on `TriggerOrigin`.
- `HandlerType`, `HandlerMethod` and `Origin` are the endpoint's.
- `AdditionalEntryPoints` holds the message handler: its `Kind`, `HandlerType`, `HandlerMethod` and `Origin`.

`AdditionalEntryPoints` is for a console that wants to navigate to the other handler, and a spec manifest's `Namespace` matches it as well as `HandlerType`. The slice's `Elements` still draw one handler.

This is the fold of two `Derived` sources claiming `Http` and `MessageHandler`, and nothing else is:

| Sources | Result |
|---------|--------|
| Two `Derived` sources, `Http` and `MessageHandler` | The fold above |
| The same pair from one source (the same `Origin`) | `SourceDisagreement` on `TriggerKind`, or a `SliceCollision` if the handlers differ |
| A declared `Http` met by a derived `MessageHandler`, or the reverse | `SourceDisagreement`: the board wants an entry point the code doesn't have |
| An observed kind met by a derived one | `SourceDisagreement`: production outranks the code |
| Two unstamped sources | `SourceDisagreement`, as before |
| Two `Derived` sources with any other kinds | `SourceDisagreement` on `TriggerKind`, `HandlerType` and `Origin`, as before |

Roles outside the entry point still merge as usual, so an endpoint and a handler in two different `Domain`s disagree about `Domain`. `Grpc` isn't part of the pair: Wolverine stamps an RPC's trigger onto the message handler's slice inside one source, so the two never meet in a merge.

Merges are pairwise, so a declared `Http` that meets the message handler before the endpoint records `MessageHandler` beating it on the way, and that hotspot stays even though the slice ends on `Http`.

### Handler identity

`HandlerType` and `HandlerMethod` name the code the user wrote, so a viewer like CritterWatch can navigate straight to it. They never name generated code. Wolverine wraps every handler in a generated `MessageHandler` subclass and every HTTP endpoint in a generated `HttpHandler` subclass, and neither of those belongs on a descriptor:

| Source | `HandlerType` | `HandlerMethod` |
|--------|---------------|-----------------|
| A message handler | `chain.Handlers[0].HandlerType` | `chain.Handlers[0].Method.Name` |
| An HTTP endpoint | `HttpChain.Method.HandlerType` | `HttpChain.Method.Method.Name` |

`HandlerRelationshipDescriptor` has the same pair (`HandlerType` plus an optional `HandlerMethod`), and `ToSliceDescriptor()` carries both onto the slice.

`HandlerMethod` merges as part of the handler. It goes with whichever `HandlerType` wins, and it's never taken from a different type. If both sides name the same type, a known method fills in an unknown one. Two different methods on the same type leave a `SourceDisagreement` on `HandlerType`, e.g. `Derived claims OrderHandler.Handle; Declared claims OrderHandler.Consume`, unless they're [an endpoint and a message handler](#two-entry-points-to-one-command) on one class.

`Chapter` merges like `Domain`: first non-null wins, and a genuine disagreement between two sources becomes a `SourceDisagreement` hotspot rather than a silent drop.

This is what a derived source produces for `CloseIncident`:

<!-- snippet: sample_a_derived_slice -->
<a id='snippet-sample_a_derived_slice'></a>
```cs
// This is what a source builds -- Wolverine reading its own HTTP chain for
// CloseIncidentEndpoint. You never hand-write this; it is here so you can see
// exactly which slots the code fills in.
var derived = new EventModelSliceDescriptor(
    "CloseIncident",
    TriggerLabel: null,
    TriggerType: null,
    CommandType: TypeDescriptor.For(typeof(CloseIncident)),
    HandlerType: TypeDescriptor.For(typeof(CloseIncidentEndpoint)),
    EmittedEvents: [TypeDescriptor.For(typeof(IncidentClosed))],
    ProjectionTypes: [],
    ReadModelTypes: [TypeDescriptor.For(typeof(Incident))])
{
    Pattern = SlicePattern.Command,
    TriggerKind = TriggerKind.Http,
    TriggerOrigin = new PublisherOrigin
    {
        HttpMethod = "POST",
        HttpRoute = "/api/incidents/close/{id}",
        Label = "POST /api/incidents/close/{id}"
    },
    AggregateTypes = [TypeDescriptor.For(typeof(Incident))],
    PublishedMessages = [TypeDescriptor.For(typeof(ArchiveIncident))],
    Provenance = EventModelProvenance.Derived
};
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/EventModelUsageSamples.cs#L72-L100' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_a_derived_slice' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## `EventModelDescriptor`

The whole model: its `Slices`, the `Aggregates` those slices reference by type (each with its kind, applied events and identity type), the `Tags` catalogue, the `Shapes` of its types, model-level `Hotspots`, the computed `IncompleteInformation` questions, the cross-slice `Links`, and `DomainAssignments` -- the declared policies putting handlers and endpoints into domains (see [Modules are Domains](/event-modeling/declaring#modules-are-domains)).

A type declared by name -- a `TypeDescriptor` with no namespace and no assembly -- is the same type as the real one once it exists. `EventModelSliceDescriptor.SameType()` is that rule: full names when both sides are real types, simple names when either side is a declaration. The merge, the links, the rendered elements and the model's aggregates all use it, so a declaration and its real type are one element, never two.

### An aggregate's identity type

`AggregateDescriptor.IdentityType` is the type of the aggregate's stream id: `IncidentId`, `Guid` or `string`. `ProjectionEventModelSource` derives it from the aggregate's single-stream projection, so a running system needs no declaration; `Aggregate<T>().IdentifiedBy<TId>()` [declares](/event-modeling/declaring#identity-types) it before the code exists.

`AggregateDescriptor.Provenance` records the rung of the source that described the aggregate, and `WithProvenance` stamps it along with the slices. The merge uses it for the identity type only: the higher rung wins, a tie keeps the first, and two different identity types leave a model-level `SourceDisagreement` hotspot with `Role = AggregateIdentity`:

> ⚠ `AggregateIdentity of Incident: Derived claims Guid; Declared claims IncidentId`

Which aggregate entry survives a merge hasn't changed: the first one, unless a real type replaces a declaration.

### Consistency boundaries

`Reads` is a command slice's declared reads, each a `BoundaryReadDescriptor`: a `Kind` (`Model` or `Projection`), the `Type` read, the `Tag` it is read by, the command `Member` whose value the tag takes (null when bound by convention), and optionally the `EventTypes` the read selects: the declared narrowing of [`.Of<…>()`](/event-modeling/declaring#narrowing-a-boundary-by-event-type), or a `Load()` that narrows with `AndEventsOfType<...>()` (empty when the read does not say). `EventTags` says which tags each emitted event carries, as `EmittedEventTags` entries keyed by event; `TagsFor(event)` reads one.

`BoundaryQuery` is computed from the two: one `BoundaryQueryTerm` per distinct tag read, carrying the tag, the member, and every emitted event of the slice tagged with it — the slice's own append condition. The events a read model *folds* are a model-level answer, so `EventModelDescriptor.BoundaryQueryFor(slice)` resolves the full dcb.events query: an aggregate's or decider model's `AppliedEvents` for a `Model` read, the producing View slice's `ConsumedEvents` for a `Projection` read. Each term keeps only the folded events that carry its tag, by the tags the model's slices report for them (`EventTagsOf(event)`); an event no slice reports tags for stays on every term. A read that declares its `EventTypes` contributes exactly those instead of what its read model folds. `FoldedEventsOf(read)` is the fold lookup on its own, and includes what a derived source says the code folds through the read (below).

#### What the code reads through a boundary <Badge type="tip" text="3.30" />

Three members of `BoundaryReadDescriptor` carry the code's side of a boundary, for a derived source to fill (jasperfx#1445):

| Member | Type | Meaning |
|--------|------|---------|
| `DerivedEventTypes` | `IReadOnlyList<TypeDescriptor>?` | The event types the code reads through the boundary. Wolverine fills it with what the handler's `[DcbModel]`/`[BoundaryModel]` aggregate folds: the parameter types of its `Apply`, `Create` and `Evolve` methods. Null when no derived source said, and then not written to the wire; an empty list is a known answer |
| `DerivedEventTypesUnknown` | `bool` | The derived source looked and could not tell: an `Evolve(object)` or a fold over the whole batch. Wins over `DerivedEventTypes`. Not written when false |
| `HasDerivedEventTypes` | `bool` | Computed: `DerivedEventTypes` is set and not marked unknown. Not written |

A derived source sets them on each read of the model, the same list on every tag:

```cs
new BoundaryReadDescriptor(BoundaryReadKind.Model, TypeDescriptor.For(typeof(RoomAvailability)), "roomNumber", "RoomNumber")
{
    DerivedEventTypes = [TypeDescriptor.For(typeof(RoomAdded)), TypeDescriptor.For(typeof(RoomBooked))],
};

// or, when the aggregate folds through Evolve(object)
read with { DerivedEventTypesUnknown = true };
```

They're not a narrowing of the query: an event a model folds can arrive through any of its tags, so `FoldedEventsOf(read)` adds them, and `BoundaryQueryFor` keeps those that can carry each term's tag, as it does an aggregate's applied events. The merge keeps both sides on the winning read of the same type by the same tag: the declared `EventTypes` when the higher rung's read names none, and the derived members (unknown when any side is, the union otherwise). `EventModelSliceDescriptor.BoundaryDisagreements` compares the two per model or projection, as described in [A boundary the code does not read](/event-modeling/hotspots#a-boundary-the-code-does-not-read-is-a-hotspot). `BoundaryReadDescriptor.ToString()` is the one-line form `describe-event-model` prints: `RoomAvailability (model) reads [RoomAdded, RoomBooked, CheckedOut] by roomNumber from RoomNumber` for a narrowed read, `… folds [RoomAdded, RoomBooked] by roomNumber …` when only the code says, and `RoomAvailability (model) by roomNumber from RoomNumber` otherwise.

The catalogue lives on `EventModelDescriptor.Tags` as `EventTagDescriptor`s: `Name`, the strong `Type` when one exists, the `InnerType` primitive when known, and `Provenance`. `EventTagDescriptor.NameFor(type)` is the one naming rule, camelCase of the simple name. The merge unions the catalogue by name, lets a real type replace a declaration, and ranks two different types for one tag like an aggregate's identity: a model-level `SourceDisagreement` with `Role = TagType`.

> ⚠ `TagType of courseId: Derived claims StudentId; Declared claims CourseId`

### Shapes

`EventModelDescriptor.Shapes` is one `TypeShapeDescriptor` per modelled type: the `Type`, its `Fields` and a `Provenance`. A `FieldDescriptor` is a `Name` and a `Type` (the element type when `Cardinality` is `Many`), plus `Optional`, `Identity`, `Tag`, `Generated`, `Pii`, an optional `Mapping` (`FieldMappingDescriptor`: the source type and field the value comes from), an optional `AccumulatedFrom` (the types whose data builds the value up, when no single field maps onto it; left off the wire when null), a `Description` and a `Label` (see [Labels](#labels)). `ShapeOf(type)` finds one; `shape.Find(name)` finds a field, case-insensitively.

The source generator writes shapes into the `DiscoveredEventModels` manifest under `Shapes`, keyed by definition type, and both `AddDiscoveredEventModels(assembly)` and `AddEventModel<T>()` (like the other `AddEventModel` overloads) attach them to each definition's source on the `Derived` rung (`EventModelDefinitionSource.WithShapes`). An assembly built with an older generator has no `Shapes` member and contributes none.

<!-- Jeremy to review -->
The generator also writes `ProjectionShapes`: the shapes of the documents the assembly's projections and self-aggregating types build, and of the events they apply. It writes the member only when the assembly has such a type, so other manifests are unchanged. `TypeShapes` reads them:

| Member | What it does |
|--------|--------------|
| `TypeShapes.StreamAndProjectionTypesOf(model)` | The events and read models a model names: emitted, consumed and external events, the events in emitted streams, read models built or read, aggregates and the events they apply. It leaves out commands and the stream lifecycle events |
| `TypeShapes.WithMissingShapes(model, shapeFor)` | The model with a shape for each of those types that has none. Existing shapes stay as they are. `shapeFor` defaults to `TypeShapes.For` |
| `TypeShapes.For(type)` | The generated shape from any loaded assembly's manifest, else, where `RuntimeFeature.IsDynamicCodeSupported`, a reflected one, else null. Takes a `Type` or a `TypeDescriptor` |
| `TypeShapes.Reflect(type)` | The reflected shape, with the generator's rules, labels included |
| `TypeShapes.Generated(assembly)` | The shapes one assembly's manifest carries |
| `TypeShapes.Resolve(descriptor)` | The loaded `Type` a descriptor names, or null. It never loads an assembly |

`ProjectionEventModelSource` calls `WithMissingShapes` on what it derives, so the store-derived rung carries the shapes of its documents and events. Set `IncludeShapes = false` to leave them out.

`Merge` keeps the higher rung's fields per type, carries a lower-rung field's mapping, tag, description and label onto the matching field, and records every lower-rung field with no counterpart as a `SourceDisagreement` on `Fields`:

> ⚠ `Fields of OrderPlaced: Derived claims OrderId, Total, PlacedAt; Declared also declares Note, which Derived lacks`

### Messages <Badge type="tip" text="3.29" />

`EventModelDescriptor.Messages` is one `MessageDeliveryDescriptor` per message type whose delivery the model declares
or a source observed ([Delivery and Ordering of Messages](/event-modeling/declaring#delivery-and-ordering-of-messages),
which also says what each guarantee and ordering means):
the `MessageType`, the declared `Guarantee` (`DeliveryGuarantee?`), `Ordering` (`MessageOrdering`, `Unordered` by
default) and `OrderingKey`, the `Observations` and a `Provenance`. A `MessageEndpointObservation` is a `Side` (`Sender`
or `Listener`) and a `Durability` (`Durable`, `Buffered`, `Inline`), plus `Endpoint`, `UsesOutbox`, `UsesInbox`,
`Deduplicated`, `AcknowledgesAfterHandling` (3.29.1: an inline listener that acknowledges only after handling, on a
broker that redelivers what isn't acknowledged, and since 3.29.2 a buffered one that does; false when a source doesn't
say), `Redelivers`, `Ordering`,
`OrderingKey` and `Provenance`. `MessageDeliveryDescriptor.HoldsUntilHandled(observation)` says whether a listener keeps
a message safe until it is handled, with the inbox or with such a broker. `MessageOf(type)` finds one, and
`model.Observe(type, observation)` adds an observation.

Computed from the observations on every read, and written beside the declared values (ignored coming back in, like
`Links`): `InferredGuarantee` and `InferredGuaranteeNote`, `InferredOrdering`, `InferredOrderingKey` and
`InferredOrderingNote`, and `GuaranteeSource` and `OrderingSource` (`MessageFactSource`: `Declared`, `Inferred` or
`DeclaredAndInferred`). `EffectiveGuarantee`, `EffectiveOrdering` and `EffectiveOrderingKey` are the model's answer, the
declared value else the inferred one; they stay off the wire.

`Merge` unions messages by type: the observations union, a declaration on one side is kept, and two different
declarations keep the higher rung's with the other recorded as a disagreement. It then records each declared value the
inference doesn't keep on the model's `Hotspots`. A declared value is a floor: `InferredSatisfies(declared, inferred)`
keeps it for a stronger inferred guarantee or ordering, except a declared `AtMostOnce`, which only `AtMostOnce` keeps. `Messages` is null, and not written, when the model says nothing about
any message, so such a model goes on the wire as before.

### `IncompleteInformation`

Computed on the model, like `PatternViolations` is on a slice: one `IncompleteInformation` hotspot per field the model cannot source, each with `SliceName` and `Field` (`{Type}.{Field}`) as the structured form. A View slice's read-model field is sourced when a consumed event or a read model the view reads (`ReadsFrom`, or by tag in `Reads`; never the read model itself) has a field of the same name, or the field's `Mapping` names one of them, or one of the types on its `AccumulatedFrom` is one of them; an emitted-event field when the command, an aggregate or decider model the slice decides against, a consumed event, or a read model the slice reads (`ReadsFrom`, or by tag in `Reads`) supplies it, or the field is `Generated`. A mapping counts when it names one of those sources, and so does an accumulation (`AccumulatedFrom`) naming one. Only slices with a `Declared` or `Specified` rung are asked (`slice.HasRung`), and only about types whose shape the model carries. The question text lists the sources it checked: "comes from none of the slice's sources (…)" for an emitted event, "comes from none of the events the view consumes (…)" for a view, with "or the read models it reads" added when the view reads any. `IncompleteInformationFor(slice)` is the per-slice form.

## The rendering contract

`Elements`, `Edges` and `Links` are **computed from the typed roles on every read**. They are not stored and cannot disagree with the roles underneath them; a deserializer simply ignores whatever arrived and recomputes.

Each element carries a deterministic id — `{slice}/{kind}/{type full name}`, or the free text of a typeless trigger, external system or hotspot in place of the type — a kind, a lane, a label, and the CLR type identity when it has one. The label is the type's [Event Model label](#labels) when it has one, else its short name; the id never uses it. Edges reference elements by that id.

### `PatternViolations`

`PatternViolations` is computed the same way: a `PatternViolation` hotspot for each role the slice's pattern rules out. Today that's a `Query` slice carrying `EmittedEvents`, `StartsStream` or `PublishedMessages`; `Role` on the hotspot names which. `ConsumedEvents` on a query is fine, since reading an aggregate by live aggregation consumes its events without changing anything.

It's evaluated over the merged roles, so a declared Query that the code turns out to make a Command is a `SourceDisagreement` on `Pattern`, not a violation. A violation isn't stored in `Hotspots`; it renders as a `Hotspot` element in the slice's wireframe lane and goes away when the slice is fixed.

`InferredHintHotspots` is computed and drawn the same way, one per entry of `InferredHints`. That one goes away when its `Inferred()` is deleted from the definition, and not when the code agrees with the guess; `slice.IsConfirmed(hint)` and `slice.IsInferred(role, type)` are the two questions a tool asks of the markers. See [an inferred hint is a hotspot](/event-modeling/hotspots#an-inferred-hint-is-a-hotspot).

### `Links` — the relationships *between* slices

`Elements` and `Edges` are slice-local: element ids are scoped to a slice, so the same event type in two slices is two ids, and neither says how the slices relate. `EventModelDescriptor.Links` is that missing axis — one entry per cause→effect relationship, with both ends given as element ids so a viewer that has laid out the elements can draw a link with no further resolution.

| Kind | Means |
|------|-------|
| `EventTriggers` | A emits `E`; B's `CommandType` or `TriggerType` **is** `E` |
| `MessageTriggers` | A publishes `M`; B handles `M` — the cascading-message arrow |
| `EventConsumed` | A emits `E`; B's `ConsumedEvents` contains `E` — the State View arrow |
| `ReadModelRead` | A produces `R`; B's `ReadsFrom` contains `R` — the Automation input, and the View → Query arrow |

Three rules are worth knowing:

- **A slice never links to itself.** A slice that emits an event and handles it already says so through its own `Edges`.
- **Type identity follows the merge rule.** Key on `FullName` when *both* sides carry a non-empty `AssemblyName`, else on the short `Name` — an empty assembly name marks a declaration whose `FullName` is a synthesized guess, so a spec-declared slice still links to the code that implements it.
- **Order is deterministic** — by `FromSlice` declaration order, then `ToSlice`, then kind, then type — so a serialized document is byte-stable and a diff of two exports shows only what changed.

The join is a public pure function, `EventModelLinks.Compute(model)`, so a consumer that needs the relationship for something other than rendering (Wolverine's Automation reclassification, an MCP "what consumes `OrderPlaced`?" tool) uses the same rule rather than a second copy of it. Because links are computed over the *merged* slices, a relationship no single source could see — one source knows the event is emitted, another knows the second slice handles it — appears once the model is assembled.

<!-- snippet: sample_reading_the_rendering_contract -->
<a id='snippet-sample_reading_the_rendering_contract'></a>
```cs
// Elements and Edges are computed from the typed roles on every read, so a viewer
// draws straight from the descriptor with no second transform
foreach (var element in slice.Elements)
{
    Console.WriteLine($"{element.Lane,-12} {element.Kind,-15} {element.Label} " +
                      $"({EventModelPalette.ColorFor(element.Kind)})");
}

foreach (var edge in slice.Edges)
{
    Console.WriteLine($"{edge.FromId} -> {edge.ToId}");
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/EventModelUsageSamples.cs#L124-L139' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reading_the_rendering_contract' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

`EventModelPalette.ColorFor` is the shared reference so two viewers of one descriptor agree on what a colour means:

| Kind | Lane | Colour |
|------|------|--------|
| `Trigger` | Wireframe | `#FFFFFF` white |
| `ExternalSystem` | Wireframe | `#F8BBD0` pink |
| `Hotspot` | Wireframe | `#E91E63` magenta |
| `Screen` | Wireframe | `#FFFFFF` white, framed |
| `Command` | Command | `#5B9BD5` blue |
| `Handler` | Command | `#5B9BD5` blue, outlined |
| `Aggregate` | Command | `#FFF2A8` pale yellow |
| `Event` | EventStream | `#F5A623` orange |
| `Message` | EventStream | `#5B9BD5` blue, dashed |
| `Projection` | ReadModel | `#7ED321` green, outlined |
| `ReadModel` | ReadModel | `#7ED321` green |

### Labels

An [Event Model label](/event-modeling/declaring#labels-in-the-domain-language) is the text a reader sees for a type, a field or a slice, in the domain's own language. It reaches the wire in four places, all display only:

| Member | Holds |
|--------|-------|
| `TypeDescriptor.Label` | The type's label. Not part of `TypeDescriptor` equality or its hash code, so a labelled and an unlabelled copy of a type are the same type |
| `FieldDescriptor.Label` | The field's label, from the member, the positional record parameter or a declared `Label("…")` |
| `EventModelSliceDescriptor.Label` | Computed: the slice's `Name` with the labelled type it's named after (its command, trigger type or a read model, as a whole word) replaced by the type's label. Null when there is none |
| `EventModelElement.Label` | The type's label, else its short name. The id keeps the full name |

Each is written only when it's set, so a model without labels serializes byte for byte as before, and a reader that knows nothing of labels skips them. A slice's `Label` is recomputed on every read, like `Elements`, so a deserializer ignores whatever arrived:

```json
"commandType": {
  "name": "ReportClaim",
  "fullName": "Claims.ReportClaim",
  "assemblyName": "Claims",
  "label": "Schaden melden"
}
```

`EventModelDescriptor.Merge` collects the labels of every source before any slice merge can drop a losing copy of a type, then puts them back on every copy, so a type labelled by one source shows its label in the slices of a source that sent none.

Two different labels for a type of the code mean that one source was built from older code. Every source reads the label from the same attribute, so a rung says nothing about which label is current, and the first label collected wins. `Merge` collects in the order it merges. A caller that knows which source is newest passes that order separately, and the slices keep the merge order, so a canvas doesn't reorder when the newest source changes:

```cs
// The Bobcat console: the slices in the order the sources first arrived, the labels newest push first
var merged = EventModelDescriptor.MergeWithLabelOrder(name, sources, sourcesNewestFirst);
```

A source the label order leaves out still lends its labels, after the others. A label declared by name, with no type behind it, is somebody's choice rather than an attribute's: it keeps the declared one, else the higher rung's, else the first. So does a field's label.

The losing label becomes a `SourceDisagreement` (`HotspotDescriptor.LabelDisagreement`), one per type and pair of labels. A type's has no `Role` and goes on every slice that holds the type, so a canvas badges the slice header; a type no slice holds keeps it on the model. A field's has `Role = Fields` and stays on the model. See [Two labels for one type](/event-modeling/hotspots#two-labels-for-one-type).

<!-- Jeremy to review -->

`EventModelLabelLookup.For(model)` reads the labels the other way, from a board title back to the code: every type the model stores, every field of its shapes and the labelled members of their enums, by label and by name. An import uses it to turn a board drawn in the domain's language into the code's existing types. See [Importing a board in the domain's language](/event-modeling/declaring#importing-a-board-in-the-domain-s-language).

A viewer reads the label where it shows a name and keeps joining on the name:

<!-- snippet: sample_reading_event_model_labels -->
<a id='snippet-sample_reading_event_model_labels'></a>
```cs
foreach (var slice in model.Slices)
{
    // The header: the label when the slice is named after a labelled type. Name stays the merge key
    Console.WriteLine(slice.Label ?? slice.Name);

    // A card: the type's label, else its short name. The id is built from the full name either way
    foreach (var element in slice.Elements)
    {
        Console.WriteLine($"  {element.Label} [{element.Id}]");
    }
}

foreach (var shape in model.Shapes)
{
    Console.WriteLine(shape.Type.Label ?? shape.Type.Name);
    foreach (var field in shape.Fields)
    {
        Console.WriteLine($"  {field.Label ?? field.Name}: {field.Type.Name}");
    }
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/LabelSamples.cs#L103-L126' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_reading_event_model_labels' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Discovery and assembly

`EventModelDiscovery` walks every registered `IEventModelDefinitionSource`, asks each for its descriptor (skipping any that return null), and folds the results into one descriptor per model name:

<!-- snippet: sample_assembling_the_event_model -->
<a id='snippet-sample_assembling_the_event_model'></a>
```cs
// Ask every registered source — Wolverine's chains, the Bobcat generator, your
// overlays — for its view, then fold them into one descriptor per model name
var models = await EventModelDiscovery.AssembleAsync(services);

var helpdesk = models.Single(x => x.Name == "Helpdesk");

foreach (var slice in helpdesk.Slices)
{
    Console.WriteLine($"{slice.Domain}/{slice.Name}: {slice.Pattern}");

    foreach (var hotspot in slice.Hotspots)
    {
        Console.WriteLine($"  ⚠ {hotspot.Origin}: {hotspot.Text}");
    }
}

// Questions that belong to the model rather than to one slice
foreach (var hotspot in helpdesk.Hotspots)
{
    Console.WriteLine($"⚠ {hotspot.Text}");
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/EventModelUsageSamples.cs#L43-L67' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_assembling_the_event_model' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Provenance decides the merge

Four producers feed one descriptor — Gherkin specs, the C# overlay and code-first specs, Wolverine's chains, and runtime observation from CritterWatch — so something has to arbitrate when two of them describe the same slice. That something is a ladder of authority, `EventModelProvenance`:

| Rung | Who | Beats |
| --- | --- | --- |
| `Declared` | A Gherkin spec, a code-first spec, the `EventModelDefinition` overlay | — |
| `Specified` | Links read off the specifications by [`EventModelSpecifications.Link`](#links-from-the-specifications) | `Declared` |
| `Derived` | Wolverine's handler / HTTP / gRPC chains, the source generator | `Specified`, `Declared` |
| `Observed` | CritterWatch watching a running system | `Derived`, `Specified`, `Declared` |

::: warning Compare rungs by rank
`Specified` was added after the others, so its wire value is `3` although it ranks second. Compare rungs with `Rank()` / `Outranks()`, never with `>` on the enum.
:::

Production beats what the code implies, and the code beats what somebody wrote down. A source declares its rung once, on `IEventModelDefinitionSource.Provenance`; `EventModelDiscovery.DiscoverAsync` stamps it onto every slice the source returns.

::: warning This inverts the pre-2.56 ordering
Registration order used to be the mechanism — `WolverineEventModelSource` was registered at index 0 specifically so derived roles would beat overlays. It is now only a **tie-breaker between sources on the same rung**. `Provenance` defaults to `Declared` on every source, so an application whose sources have not been stamped yet gets exactly the merge it got before.
:::

**Precedence is per claimed role, not wholesale.** A role is claimed when the slice carries a value for it — a non-null scalar or a non-empty list — and a source that does not claim a role never overrides one that does, whatever rung it sits on. This is why slice names, domains, trigger labels and specification links keep coming from declarations and keep winning by default: production has no opinion about what a slice is called. The ladder only decides *factual* roles — which events are emitted, which aggregates are touched, which read models are produced.

Concretely:

- **Scalars** go to the highest rung that claims them; a tie keeps the first value.
- **Lists** go to the highest rung that claims them **outright** — a higher rung *replaces* rather than unions, because unioning derived `{A, C}` with observed `{A, B}` invents a slice emitting three events that nobody claimed. Lists claimed at the **same** rung union in order and deduplicate by identity: types by full name, external systems by direction + name, specifications by identity.
- **Hotspots** always union, whatever the rungs. They are annotations rather than claims about the system, and arbitrating them would discard findings.
- **Any dropped claim** becomes a [`SourceDisagreement` hotspot](/event-modeling/hotspots#a-source-disagreement-is-a-hotspot) naming the role, both claims and the rung each came from — so a losing claim is recorded rather than silently discarded. Where the sources stamped `Origin`, it names [*which* source](/event-modeling/hotspots#a-rung-is-not-an-identity) rather than only the rung, which matters most when they share one.
- **Slices** fold by name; slice order is first appearance.
- **Aggregates** union by type full name.

Ask a merged slice where any role came from with `ProvenanceFor`:

```cs
slice.ProvenanceFor(EventModelRole.EmittedEvents);  // Observed — production claimed these
slice.ProvenanceFor(EventModelRole.Domain);         // Declared — only the overlay claims a domain
slice.ProvenanceFor(EventModelRole.HandlerType);    // null — nothing claims it
```

Every rendered `EventModelElement` carries the same answer on its own `Provenance`, so a viewer can shade "production has seen this happen" differently from "somebody wrote it down" without re-deriving anything.

Merging two slices with different names throws — slices merge by name, and a mismatch means a bug in whoever assembled the list.

### Links from the specifications

A specification already says which command it exercises, so it can say which slice it specifies without anyone typing a link. A spec manifest is a list of `SpecificationBindingDescriptor`s: the spec's `{Feature}/{Scenario}` identity, the `CommandType` it sends, optionally a `Domain`, a `Namespace` or an explicit `SliceName`, optionally the example it states as a [`Body`](#specification-bodies), and optionally the [`Rule`](#rules-and-the-example-map) it claims. Bobcat emits it. The contract lives in JasperFx, so neither Bobcat nor Wolverine depends on the other.

`EventModelSpecifications.Link(model, manifest)` joins it onto an assembled model:

```cs
var linked = EventModelSpecifications.Link(model, manifest);
```

- **The join key is the command type.** A spec links to the one slice whose `CommandType` is its command.
- **Several slices handling one command** -- one per module -- are narrowed by the spec's `Domain`, then by its `Namespace` (a prefix of the namespace of the slice's handler, or of any handler on its `AdditionalEntryPoints`). If that leaves exactly one, the spec links there. Otherwise it links nowhere, and an `UnresolvedSpecification` hotspot on the model names the candidates rather than guessing.
- **An explicit `SliceName`** replaces the inference. One naming a slice the model doesn't have is reported the same way.
- **A spec whose command no slice handles** is not linked and not reported: it specifies code that doesn't exist yet.
- **Derived links sit on the `Specified` rung.** A hand-typed `LinksToSpecification` that agrees records nothing. One that the specifications don't include loses, and is recorded as a `SourceDisagreement`. Specifications beyond the declared links (hand-written specs past the board's examples) are normal and record nothing.

The join runs over an *assembled* model, not as one more source, because it has to see every source's slices to find the one handling a command. The specifications also live in a test assembly the application host never loads, so the join runs in a model command handed that assembly (Wolverine's `describe-event-model --specs`).

A spec generator writes the manifest into the spec assembly as a type with a static `All`, marked `[assembly: SpecificationManifest(typeof(...))]`. `SpecificationManifest` reads it, with no reference to the tool that wrote it:

```cs
// From an assembly already loaded
var manifest = SpecificationManifest.In(typeof(SomeSpec).Assembly);

// From a path, as a --specs flag gets it. Its dependencies resolve from its own .deps.json.
var manifest = SpecificationManifest.Load("tests/Specs/bin/Debug/net10.0/Specs.dll");

var linked = EventModelSpecifications.Link(model, manifest);
```

It also reads `Bobcat.SpecificationManifestAttribute`, which Bobcat versions from before the attribute moved into JasperFx write.

### Specification bodies

A `SpecificationDescriptor` is an identity plus the types the spec resolved, which is enough for a verdict dot and nothing else. `Body` is the rest: the example as the specification states it, so a console can draw a declared slice's examples before any spec file exists, and an export of the model loses nothing a board said. It is optional, and null on a spec bound by identity alone.

The body is a projection of Bobcat's scenario model (`CuratedScenario.Model`, bobcat#846), member for member, so the mapping between the two is a lookup and not a redesign:

| Member | Holds |
|--------|-------|
| `Status` | `Normal`, or what makes a generated spec pending: `Pending` (a board's *Blocked* slice) or `Informational` |
| `Rule`, `Note` | The rule the example illustrates, and background the source could not say with steps. A `Rule` on the specification itself wins over this one; see [Rules and the example map](#rules-and-the-example-map) |
| `GivenEvents` | Prior events, oldest first: `GivenEventDescriptor` with the `Event`, its `Values`, the `Stream` when the model says, and its consistency `Tags` |
| `Context` | Read models the act decides against: `ContextReadModelDescriptor` with the `ReadModel`, one document's `Values` or the `Rows` of a list |
| `Clock`, `Tenant`, `Actor` | The clock the act runs under, the tenant, and who acts, each as text when the source says |
| `Act` | The one act, or null for an example that only says how events project |
| `Outcomes` | What the example expects, in order |

Acts and outcomes are each one flat record with a `Kind` and the payload that kind fills, rather than a type per kind, so they serialize with no discriminator and an older viewer reads a kind it does not know as a line it cannot draw rather than as a failed payload.

`SpecificationActDescriptor.Kind` is `MessageReceived`, `MessagePublished`, `HttpRequest`, `ReadModelQueried`, `TimeAdvances`, `ForeignEventReceived` or `ScheduledMessagesExecute`. `Subject` is the message, the HTTP body type, the read model queried or the foreign event; `Values` its fields or a query's parameters; `Method`, `Route` and `RouteValues` belong to an HTTP request; `By` to a clock move. Each kind has a factory: `SpecificationActDescriptor.HttpRequest("POST", "/courses/{courseId}/enrol", "EnrolStudent", values, routeValues)`.

`SpecificationOutcomeDescriptor.Kind` is `EventEmitted`, `ReadModel`, `Refusal`, `MessageCaused`, `BoundaryExpectation` or `NothingEmitted`:

| Kind | Fills |
|------|-------|
| `EventEmitted` | `Subject` (the event), `Values`, `Stream`, `Tags`, and `IgnoredMembers` -- the generated fields a comparison leaves out |
| `ReadModel` | `Subject`, `Shape` (`Single`, `Partial`, `Rows`, `None`), `Match` (`Exact` or `Subset`), `Values`, `Rows`, `Id` |
| `Refusal` | `Reason`, `RefusalKind` (`Validation`, `Refused`, `ProblemDetails`, `NotFound`), `Mentioned` |
| `MessageCaused` | `Subject` (the message), `Values`, `Scheduled` |
| `BoundaryExpectation` | `Query`, `Conflicting`, `NotConflicting` |
| `NothingEmitted` | Nothing else |

Values are text, as the board gives them. Nothing in JasperFx reads them: `NULL`, `EMPTY` and relative times mean what they mean when Bobcat runs the specification. Every collection member is never null, whatever a payload omitted.

**Where a body comes from, and what a merge does with it.** The body follows the ladder like the link it rides on. An import writes it with the link, `LinksToSpecification(identity, body)`, on the `Declared` rung ([declaring](/event-modeling/declaring#when-the-code-shows-up)); a spec manifest carries it on `SpecificationBindingDescriptor.Body`, and `EventModelSpecifications.Link` stamps it onto the `Specified` rung. In a merge a body on the Specified rung replaces one on the Declared rung, and an entry with no body takes the other side's for the same identity. Bodies never produce a disagreement: a body is an example, not a claim about the system. The identities themselves still merge as before, so two rungs naming different specs still disagree about `Specifications`.

The renderer shows a slice's examples as given / when / then lines under its column when a bound specification carries a body. The verdict badge is unchanged, because a body says what the example states and never how it ran.

### Rules and the example map

Example Mapping's middle layer is three things on the wire and two more computed from them.

**What travels.**

| Member | Holds |
|--------|-------|
| `EventModelSliceDescriptor.Rules` | The rules the slice declares, each a `RuleDescriptor`: the `Text`, and the `Provenance` of whoever stated it, which every merge stamps. `slice.ProvenanceOf(rule)` reads the rung either way |
| `SpecificationDescriptor.Rule` | The rule a specification claims, stated on the binding. It needs no `Body`. `SpecificationBindingDescriptor.Rule` is the same member in a manifest, and `EventModelSpecifications.Link` carries it across onto the `Specified` rung |
| `HotspotDescriptor.IsQuestion` | Marks a `Prose` hotspot as a question. `HotspotDescriptor.Question(text)` builds one, and `Question("...")` on a slice declares one |

**What is computed**, on every read, so a deserializer ignores what arrived and recomputes:

| Member | Holds |
|--------|-------|
| `slice.ExampleMap.Rules` | One `ExampleMapRule` per rule: `Text`, `Declared`, `Provenance`, and `Specifications`, the identities of the specifications claiming it. Declared rules first, in order, then the rules only a specification claims |
| `slice.ExampleMap.SpecificationsWithoutRule` | The identities of the bound specifications that claim no rule |
| `slice.ExampleMap.Questions` | The text of each question |
| `slice.ExampleMap.IsSplitCandidate` | True at `ExampleMapDescriptor.SplitCandidateRuleCount` rules (five) or more |
| `slice.RuleHotspots` | The `UnclaimedRule` and `UndeclaredRule` [hotspots](/event-modeling/hotspots#a-rule-with-no-example-is-a-hotspot), each with `Rule` and `SliceName` set |

The map holds identities and not the specifications themselves, so it stays small. Join them back to `slice.Specifications` for a body and to your own run evidence for a verdict. The descriptor never says whether a rule is done.

**A rule is matched to a claim by text.** `RuleDescriptor.SameText` is the comparison: ordinal, after trimming. `SpecificationDescriptor.ClaimedRule` is the rule a specification claims by either route, its own `Rule` or the `Rule` inside its `Body`.

**When a specification has both, the binding's `Rule` wins.** The binding is what the specification's author wrote on the specification. A body's rule is part of an example, and that example may have been carried over from a board on a lower rung. `Body` reads back with its `Rule` set to the winning one, so the two can't be seen to disagree, on the descriptor or on the wire.

**What a merge does.** Rules are vocabulary, like `RejectionReasons`: they union by text whatever the rungs, and a merge never records a disagreement over one. Each rule comes out stamped with the rung that stated it. Rules have no `EventModelRole` and so no entry in `ClaimedBy`: a role is a dictionary key on the wire, and a consumer built before the role existed can't read a key it has no name for. A claim follows the specification it's on, so a claim on the `Specified` rung replaces a declared one for the same specification by winning the list. An entry that brought neither a body nor a rule takes the other side's, the way it takes a body. `Link` writes nothing into `Rules`; those stay what the model declares, which is why correcting a claim makes its hotspot go away instead of leaving a stale rule behind.

The renderer lists a slice's rules in the examples strip, each over the specifications that claim it, and draws a question as a red card.

## Serialization

The descriptors are plain records and serialize with `System.Text.Json` as-is. CritterWatch's wire shape is camelCase with camelCase string enums:

<!-- snippet: sample_serializing_an_event_model -->
<a id='snippet-sample_serializing_an_event_model'></a>
```cs
var options = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
};

var json = JsonSerializer.Serialize(model, options);
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/DocSamples/EventModeling/EventModelUsageSamples.cs#L144-L154' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_serializing_an_event_model' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Because `Elements`, `Edges`, `Links`, `PatternViolations`, `BoundaryQuery`, `BoundaryDisagreements` and `IncompleteInformation` are computed properties, they go **out** on the wire — a viewer gets the rendering contract without a second transform — and are ignored coming back in. A payload whose `links` disagree with its roles is recomputed rather than believed.

### Roles a reader does not know <Badge type="tip" text="3.28" />

An `EventModelRole` goes on the wire by name: always as a `claimedBy` key, and as a hotspot's or an inferred hint's
`role` under a `JsonStringEnumConverter`, as on CritterWatch's wire. From 3.28 a reader that meets a role it does not
know, written by a newer JasperFx, reads the rest of the model and leaves only that role out:

- a `claimedBy` entry for it is dropped, so `ProvenanceFor` falls back to the slice's `Provenance` for it;
- a hotspot naming it keeps its origin and text, with a null `Role`;
- an inferred hint of it is dropped, since a hint names nothing without its role.

Before 3.28 the whole payload failed to deserialize. What is written is unchanged. New roles are only added once
readers in the field tolerate them ([jasperfx#1429](https://github.com/JasperFx/jasperfx/issues/1429)), which is why
a declared view lifecycle and a keyed read (3.27) are plain fields for now.

## Where the slices come from

Four rungs write into this vocabulary, and a slice is usually assembled from more than one:

| Rung | Source | Claims |
|------|--------|--------|
| Declared | Bobcat specs, a curated model file, your overlay | Names, domains, chapters, hotspots, spec links |
| Derived | Wolverine's chains; the event store's projection registry | Commands, handlers, emitted events, projections, consumed events |
| Observed | CritterWatch watching a running system | What actually happened |

The store rung is `ProjectionEventModelSource`, which reads the registered projections straight out of `IEventStore` — one `View` slice per projection, carrying the projection type, the document it produces and every event it applies, plus one aggregate per single-stream projection carrying its identity type. It is registered by the store's own `AddMarten` / `AddPolecat` / `AddFisher`, or directly:

```cs
services.AddProjectionEventModelSource();
```

Slices are named after the **document type**, which is how a declared View slice is already named — so the spec-declared `AccountBalance` and the store-derived one merge into one slice carrying both a `Declared` and a `Derived` claim, rather than two stickies that say the same thing.

`ConsumedEvents` on a derived slice is the projection's apply set **minus the stream lifecycle events** — `Archived` and `Compacted<T>`, which every aggregation projection handles whether or not the aggregate declares an `Apply` for them. They are honest about what the projection handles and are not what a canvas means by the events a read model consumes: no command slice emits them, so they would render as stickies that link to nothing. `SubscriptionDescriptor.AppliedEvents` still carries them for consumers asking the wider question.

A derived slice names one document, from `SubscriptionDescriptor.AggregateType`. A projection with no aggregate type that declares what it writes, a batch `IProjection` or an `EventProjection`, gets one View slice per document in its `PublishedTypes` instead, each handled by that projection (`ToSlices(subscription)` returns them all). A composite gets no slice of its own, because its events are every member's, and neither does a projection that names nothing it writes: declare that view with `Projects<TProjection>()`. `SubscriptionDescriptor.PublishedTypes` is the list for a consumer that wants every type a projection writes: the aggregate document, each document an event projection creates, what a composite's members write, flattened, and anything the composite names for teardown itself. It is distinct, ordered by full name, and empty for a subscription. Empty does not always mean "writes nothing", because a flat table projection writes rows with no type behind them, and a bare `IProjection` says what it writes only when it is told to (below). An EF Core projection reports its entity type, which belongs to its `DbContext` rather than to the store's document mappings.

### A batch `IProjection` names the documents it writes

A batch `IProjection` writes its documents in its own code, so nothing in its registration says what they are, and a declared View of its read model stays "declared only" (wolverine#6713). Say what it writes in one of two ways, and the store derives a View slice per document, handled by the projection, which merges with the declared slice of the same name:

```cs
// 1. On the projection: implement IPublishesTypes
public class CleaningScheduleProjection : IProjection, IPublishesTypes
{
    public IEnumerable<Type> PublishedTypes() => [typeof(CleaningSchedule)];

    public Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
    {
        // ...
    }
}

// 2. At registration: name the document as a teardown target
opts.Projections.Add(new CleaningScheduleProjection(), ProjectionLifecycle.Async, "CleaningSchedule",
    asyncConfiguration: x => x.DeleteViewTypeOnTeardown<CleaningSchedule>());
```

Both make the document a teardown target, so a rebuild of the projection deletes the documents it wrote before it replays, which a batch projection needs anyway. `IPublishesTypes` is read the same way by Marten, Polecat and Fisher, through `ProjectionWrapper`, the container-scoped wrapper and a composite's member wrapper. A projection that derives from `ProjectionBase` (an `EventProjection`, an aggregation) declares its types through `RegisterPublishedType` as before; the interface is for the projection that does not.
