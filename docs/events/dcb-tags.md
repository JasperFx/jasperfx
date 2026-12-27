# Tagging Events for Dynamic Consistency Boundaries

A Dynamic Consistency Boundary (DCB) finds the events a decision depends on by their **tags** -- strong-typed identifiers like `StudentId` or `CourseId` that an event carries alongside its data -- rather than by the stream they live in. Marten, Polecat and Fisher all store tags, query by them (`QueryByTagsAsync`, `AggregateByTagsAsync`, `FetchForWritingByTags`) and group projections by them (`IdentityFromTag<TTag>()`). This page is about the other half: how an event gets its tags in the first place.

You've got three ways to do that, and they compose:

1. Tag one event by hand with `WithTag()`.
2. Let the event type declare its own tags with `[DcbTag]`.
3. Register a tag rule that derives tags from event data, with `TagWith<TEvent, TTag>()` or `TagEventsBy()`.

Whichever you use, the tag type has to be registered with the store first:

```cs
opts.Events.RegisterTagType<StudentId>("student");

// Or, without any reflection at all, which is the form to use under Native AOT
opts.Events.RegisterTagType<CourseId, Guid>(x => x.Value, "course");
```

For tags in use, see [Dynamic Consistency Boundaries in Practice](https://jasperfx.net/news/dynamic-consistency-boundaries-in-practice), and [Event Sourcing with Dynamic Consistency Boundaries](https://jasperfx.net/news/event-sourcing-with-dynamic-consistency-boundaries) for a full tutorial.

## Tag value types <Badge type="tip" text="3.31" />

A tag holds one value of a supported type, either raw or wrapped by a strong-typed tag: `string`, `Guid`, `int`, `long`, `short` or `DateOnly`. `TagValueCodec.SupportedValueTypes` is that list, and the stores check registrations against it.

```cs
// A day as a tag: one booking per room per day, say
public record struct BookingDay(DateOnly Value);

opts.Events.RegisterTagType<BookingDay, DateOnly>(x => x.Value, "booking_day");
```

`DateTime`, `DateTimeOffset` and `TimeOnly` are deliberately not supported. Their text forms don't make stable keys: `DateTime` carries a `Kind` and more precision than a database keeps, and two equal `DateTimeOffset` values can be written with different offsets. Use `DateOnly`, or a `string` you format yourself.

### An unsupported value is refused where it is registered <Badge type="tip" text="3.39" />

Every `RegisterTagType` overload on `EventRegistry` refuses a tag type wrapping anything else, before it registers anything, with an `InvalidOperationException` that names the value, the tag and the supported types:

```cs
public record struct BookingMoment(DateTime Value);

// InvalidOperationException: Unsupported tag value type 'DateTime' for tag type 'BookingMoment'.
// Supported types: String, Guid, Int32, Int64, Int16, DateOnly. ...
opts.Events.RegisterTagType<BookingMoment>();
```

Marten, Polecat and Fisher each did this in their own `EventGraph` before; since JasperFx 3.39 it is `EventRegistry`'s, so it applies to every store, the in-memory one included, whichever member registers the tag. An application that registered such a tag on a store that didn't check before only failed later, when the store built its schema, so the refusal now comes earlier rather than for anything new.

Tag type discovery (`AutoDiscoverTagTypes`) never refuses: a projection identity or `[DcbTag]` member type that wraps an unsupported value is passed over with a warning that says why, because an application shouldn't fail to start over a tag it may never use.

Wherever a tag value has to be text -- the DCB concurrency check's version keys, HStore values, a stream key derived from a tag -- the stores use `TagValueCodec.Format`, and they read stored text back with `TagValueCodec.Parse`. The text never depends on the current culture:

| Type | Text |
|------|------|
| `string` | the string itself |
| `Guid` | `"d"` format, lowercase with hyphens |
| `int`, `long`, `short` | invariant culture, so `-42` always has an ASCII minus sign |
| `DateOnly` | `yyyy-MM-dd` on the Gregorian calendar, whatever the current culture's calendar |

That `DateOnly` form is also what PostgreSQL, SQL Server and SQLite write for a date, and it sorts chronologically as plain text. `TagValueStringifier.Stringify` is the same method as `TagValueCodec.Format` under its older name.

## Tagging an event by hand

```cs
var enrolled = session.Events.BuildEvent(new StudentEnrolled("Alice", "Math"));
enrolled.WithTag(studentId, courseId);
session.Events.Append(streamId, enrolled);
```

That's the most explicit option, and it's fine for an event that only sometimes gets a tag. It gets old quickly when every `StudentEnrolled` needs the same two tags.

## Letting the event declare its tags with `[DcbTag]`

Put `[DcbTag]` on the properties or fields of an event type that hold its tags:

```cs
public record RosterUpdated(
    [property: DcbTag] RosterStudentId Student,
    [property: DcbTag] RosterCourseId Course,
    string Note);
```

Now every `RosterUpdated` is tagged with its student and its course wherever it's built: `Append`, `StartStream`, an aggregate handler, a DCB boundary's `AppendOne`, without a single `WithTag()` call.

A few rules:

- The tag type is the member's declared type, with `Nullable<T>` unwrapped, so `RosterCourseId?` tags by `RosterCourseId`.
- A member whose value is null adds no tag.
- A member declared on a base type tags every event derived from it.
- Two members of the same tag type both add their value.
- The member has to be a public or internal instance property or field. The source generator reports `JFXEVT019` at build time for anything else -- a static, private or protected member, a write-only property -- and the runtime refuses the same members if it ever reads one by reflection.

### Registering the tag type for you <Badge type="tip" text="3.31" />

With `AutoDiscoverTagTypes` on, which is the default in Marten, Polecat, Fisher and the in-memory store, the store registers the type of a `[DcbTag]` member as a tag type when it starts, so `RosterUpdated` above needs no `RegisterTagType` call for `RosterStudentId` or `RosterCourseId`. That's the same switch that already registers the strong-typed identity of each aggregate projection.

- **Which event types.** Discovery reads the `[DcbTag]` members of the event types the store knows when it starts: event types registered with `AddEventType`, and the event types its projections handle. A tag type is a table in your store, created when the schema is built, so an event type the store first sees later can't add one.
- **Explicit registrations win.** A tag type you registered yourself, or one that is an aggregate projection's identity, keeps that registration, including its table suffix and any `ForAggregate<T>()` association. A tag type found only through `[DcbTag]` gets the default table suffix and no aggregate association.
- **Wrappers only.** The tag type has to be a single-value wrapper, such as `record struct RoomNumber(int Value)`, around one of the [supported tag value types](#tag-value-types). A `[DcbTag]` member typed as a raw `string` or `Guid` still needs an explicit registration. A wrapper around anything else is skipped with a logged warning, and the source generator warns about it at build time with `JFXEVT021`.
- **No reflection.** The source generator records each wrapper tag type and how to read its value, so discovery builds the registration without reflection and stays trim- and Native AOT-safe. A tag type the generator couldn't see is discovered by reflection when the runtime can, and otherwise logged with the explicit registration to add.

Because a discovered tag type is a new tag table, turning this on for an existing application is a schema change. An application that had `[DcbTag]` members on unregistered types threw on every append of those events, so nothing that worked before changes underneath you.

::: warning
A `[DcbTag]` member whose type isn't a registered tag type, by you or by discovery, throws when the event is built, whatever its value, rather than quietly writing an event that no tag query could ever find. If you see that error, either register the event type with `AddEventType<T>()` so discovery sees it at startup, or register the tag type with `RegisterTagType`.
:::

::: tip
There's no "infer a tag from any property of a registered tag type" mode on purpose, at least for now. The attribute says exactly which members are tags, and nothing changes underneath you when somebody registers a new tag type later.
:::

### Trimming and Native AOT

The JasperFx.Events source generator, which every Critter Stack store already brings into your build, writes the reader for each `[DcbTag]` member, so nothing reflects over your event types at runtime. That's the same approach `RegisterTagType<TTag, TInner>(x => x.Value)` takes for tag types themselves. The generator can't name a generic event type or a type nested inside a private class, so those are read by reflection instead, and that's the only time reflection happens.

### `[DcbTag]` in the Event Model

`Emits<T>()` in an `EventModelDefinition` picks up the event's `[DcbTag]` members, so the slice reports those tags for the event exactly as if you'd written `.TaggedBy<TTag>()` for each one. `DcbTagMembers.TagTypesOf(eventType)` gives you the same list if you're building a model some other way.

A boundary that reads only some of the events carrying a tag, the way `EventTagQuery.For(room).AndEventsOfType<RoomAdded, RoomBooked, CheckedOut>()` does in a `Load()`, says so in the model with `.ByTag<…>(…).Of<RoomAdded, RoomBooked, CheckedOut>()`. See [Narrowing a boundary by event type](/event-modeling/declaring#narrowing-a-boundary-by-event-type).

## Deriving tags with tag rules

When an event names its identifiers as plain `Guid` or `string` values, or when you'd rather keep the tagging rules in one place in your configuration, register a tag rule:

```cs
opts.Events.RegisterTagType<InvoiceId>("invoice");
opts.Events.RegisterTagType<LineId>("line");

// A rule declared on an interface reaches every event that implements it
opts.Events.TagWith<IInvoiceEvent, InvoiceId>(e => new InvoiceId(e.Invoice));
opts.Events.TagWith<LineInvoiced, LineId>(e => new LineId(e.Line));
```

The second type argument is the tag type the rule produces. You can leave it off, `TagWith<LineInvoiced>(e => new LineId(e.Line))`, and the event gets tagged exactly the same way, but use the typed form anyway. A rule without it returns `object`, so nothing outside the rule knows which tag it adds until it runs. With it, the rule says what it produces, and that's what lets an Event Model (Wolverine's `describe-event-model`, for one) report the tag on the event, the same way it reports a `[DcbTag]` member. A struct tag type works too, and returning `null` still leaves the event untagged:

```cs
opts.Events.TagWith<CourseScheduled, TermId>(e => e.Term is { } term ? new TermId(term) : null);
```

`EventRegistry.TagTypesFromRules(eventType)` lists the tag types the typed rules add to an event type, counting rules declared on its base types and interfaces, and `IEventTagRule.TagType` tells you what a single rule declared. Untyped rules and `TagEventsBy()` don't show up in either.

Or, if your application already has one place that knows what an event is about, a single store-wide rule. It can't declare its tag types, so an Event Model won't show the tags it adds:

```cs
opts.Events.TagEventsBy(data => data switch
{
    LineInvoiced e => [new InvoiceId(e.Invoice), new LineId(e.Line)],
    IInvoiceEvent e => [new InvoiceId(e.Invoice)],
    _ => []
});
```

Return `null` from a rule to leave an event untagged. A rule that produces a tag type that isn't registered throws when the event is built.

::: info
Tag rules started out in Marten (9.30). As of JasperFx.Events 3.21 they live on the shared `EventRegistry`, so `TagWith` and `TagEventsBy` work the same way on Marten, Polecat and Fisher. The typed `TagWith<TEvent, TTag>()` came a little later ([#1356](https://github.com/JasperFx/jasperfx/issues/1356)).
:::

## How the three compose

When an event is built, the tags are applied in this order, and each source leaves alone any tag type that's already on the event:

1. Tags you set with `WithTag()`. Each of these has to be of a registered tag type too, or building the event throws. Without that check, a store that doesn't know the tag type drops it on write, which leaves a projection grouping by that tag building one thing inline and nothing at all asynchronously.
2. The event type's `[DcbTag]` members, base type members first.
3. The tag rules, in the order you registered them.

So an explicit `WithTag()` always wins, and a rule never fights a `[DcbTag]` member of the same tag type. Building the same event twice adds nothing the second time, which matters because a DCB boundary's `AppendOne` and the store's own `Append` both build it.

## Grouping a projection by tag

A multi-stream projection can find its identity in an event's stored tags:

```cs
public class LedgerBalanceProjection : MultiStreamProjection<LedgerBalance, Guid>
{
    public LedgerBalanceProjection()
    {
        // Every event carrying a LedgerTag goes to the ledger the tag names
        IdentityFromTag<LedgerTag>();
    }

    public void Apply(LedgerCredited e, LedgerBalance balance) => balance.Amount += e.Amount;
}
```

`IdentityFromTag<TTag>()` reads the tags the store **stored**, so the tag type has to be registered. A projection grouping by a tag type the store never registered is refused when the store validates its projections, with an `InvalidProjectionException` that tells you the `RegisterTagType` call to add.

## A tag type that is a stream identity

By default, an event a DCB boundary appends goes to the stream named by the first of its tags registered with `ForAggregate<T>()`, and an event no such tag routes starts a stream of its own. When a tag's value **is** the identity of a stream, say so at registration, and the events a boundary appends with that tag go to the stream its value keys:

```cs
opts.Events.RegisterTagType<FolioId>("folio").AsStreamIdentity();
opts.Events.RegisterTagType<RoomNumber>("room");   // an int: stays a plain tag
```

Now `FolioSettled`, `FolioSent` and the rest of a folio's own events land in the folio's stream, so a `Folio` document can be a plain single-stream snapshot keyed by that stream, while the `FolioId` tag still drives boundaries and tag queries. Without `AsStreamIdentity()` nothing changes.

The rules:

- **Only a tag whose value can key a stream** can be one: a tag wrapping a `Guid`, or a `string` on a store with `StreamIdentity.AsString`. `AsStreamIdentity()` on a tag wrapping an `int` throws; keep such a tag plain and project it with a [single-tag projection](#one-document-per-tag-value). A string tag on a Guid-identity store is refused when the store validates its configuration at startup.
- **A strong-typed tag keys the stream by the value it wraps**: the `Guid` itself, or, on a string-identity store, the value's canonical string (a `Guid` in lowercase `"d"` form).
- **Several stream-identity tags on one event.** One distinct value is fine, and so is the same value tagged twice. Several distinct values are refused with `AmbiguousTagStreamException` (an `InvalidOperationException`), unless exactly one of their tag types is marked primary: `AsStreamIdentity(primary: true)`. Two values of a primary type are still refused, since there is no one stream they belong to.
- **`ForAggregate<T>()`**: a stream-identity tag routes before any `ForAggregate` tag, wherever it sits among the event's tags. A stream-identity tag that also has `ForAggregate<T>()` stamps `T` on a stream it creates; one without leaves the stream's aggregate type alone. Events carrying no stream-identity tag route by `ForAggregate` exactly as before.
- **Concurrency.** The append to the tag's stream carries no expected version and creates the stream if it does not exist. What protects a decision is the boundary's own DCB check at `SaveChangesAsync`: a second decision made over the same tag fails with `DcbConcurrencyException`. The stream's version advances by one per event, and a writer holding the stream through `FetchForWriting` still has its expected-version check fail against what the boundary appended.

`TagStreamRouting.FindStream` is the routing rule on its own, for a store with an append path of its own to follow.

## One document per tag value

For a tag that is **not** a stream identity, whose events are spread over several streams, `SingleTagProjection<TDoc, TTag>` keeps one document per tag value. Every event carrying a tag of that type folds into the document its value names, with `Apply`, `Create`, `ShouldDelete` and `Evolve` written as on any aggregation:

```cs
// Keyed by the int inside the tag
public partial class RoomProjection : SingleTagProjection<Room, RoomNumber, int>
{
    public Room Create(RoomBooked e) => new() { Nights = e.Nights };
    public void Apply(RoomCleaned e, Room room) => room.Cleanings++;
}

// Keyed by the tag itself: RoomCard has `public RoomNumber Id`
public partial class RoomCardProjection : SingleTagProjection<RoomCard, RoomNumber>
{
    public RoomCard Create(RoomBooked e) => new() { Nights = e.Nights };
}
```

It is a multi-stream projection whose only grouping is `IdentityFromTag<TTag>()`, declared for you, so the tag type has to be registered, an event tagged with several values folds into each of their documents, and the daemon can rebuild, park and replay one document by tag. The document's identity has to be the tag type or the simple value it wraps; anything else is refused when the projection is built.

Or put the grouping on the document and register it with no projection class at all:

```cs
[AggregateByTag(typeof(RoomNumber))]
public class Housekeeping
{
    public int Id { get; set; }   // optional: with no identity member, the document is keyed by the tag
    public int Cleanings { get; set; }

    public static Housekeeping Create(RoomBooked e) => new();
    public void Apply(RoomCleaned e) => Cleanings++;
}

opts.Projections.Snapshot<Housekeeping>(SnapshotLifecycle.Inline);
```

The source generator builds the evolver for both forms: a `SingleTagProjection` subclass like any aggregation projection, and an `[AggregateByTag]` document keyed by its identity member or, without one, by the tag type.

When the tag **is** a stream identity, its events are its stream's, so a plain single-stream snapshot is the simpler fit.

### Rebuilding one tag value's document

`RebuildSingleTagAsync<TDoc>(tagValue)` folds one document again from nothing over every event in the tenant carrying the tag value, the tag-keyed sibling of `RebuildSingleStreamAsync<TDoc>(id)`. Pass the tag (`new RoomNumber(101)`) or the value it wraps (`101`). A value whose events fold to nothing, or to a delete, leaves no document. `IEventStore.RebuildSingleTagAsync(Type, object, string?, CancellationToken)` is the store-agnostic entry point, behind `SupportsSingleTagRebuild`.

## Boundary models <Badge type="tip" text="3.34" />

The model a DCB decision folds its events into usually has no identity of its own. It isn't keyed to one stream, so there's no `Id` member, and the source generator needs to know it's a boundary model before it writes the evolver, which it keys on `string` to match the projection the store builds for a fetch by tags.

You don't have to tell it. The generator treats a type as a boundary model when the same project uses it as one:

- the type of a Wolverine handler or endpoint parameter marked `[DcbModel]`, `[BoundaryModel]` or `[ReadDcbModel]`
- the `T` of an `IEventBoundary<T>` parameter
- the `T` of a `FetchForWritingByTags<T>()` or `AggregateByTagsAsync<T>()` call

```cs
// No attribute: the [DcbModel] parameter below is what makes this a boundary model
public class CourseCapacity
{
    public int Capacity { get; set; }
    public int Enrolled { get; set; }

    public void Apply(CourseCreated e) => Capacity = e.Capacity;
    public void Apply(StudentEnrolled e) => Enrolled++;
}

public static class EnrollStudentHandler
{
    public static EventTagQuery Load(EnrollStudent command)
        => EventTagQuery.For(new CourseId(command.CourseId));

    public static StudentEnrolled Handle(EnrollStudent command, [DcbModel] CourseCapacity capacity)
        => new(command.StudentId, command.CourseId);
}
```

A model that does have an `Id`, say one first written for a single stream, keeps its evolver keyed on that `Id` and gets the `string`-keyed one beside it.

::: info
The store has to know about the inference as well, because it picks the identity of the projection it fetches a boundary model through. The in-memory store does. Until your version of Marten, Polecat or Fisher does too, keep `[BoundaryAggregate]` on an identity-less model.
:::

`[BoundaryAggregate]` is still there for when that use isn't visible to the model's own project:

- **The model lives in another assembly from the code that fetches it**, a domain library and an application, say. The runtime looks for a model's evolver in the model's own assembly, and that assembly's build can't see a handler somewhere else. Put `[BoundaryAggregate]` on the model. The generator warns about this case with [`JFXEVT022`](/codegen/diagnostics#jfxevt022).
- **The boundary is only fetched by code the compiler can't see**, such as code built at runtime.

```cs
[BoundaryAggregate]
public class CourseCapacity
{
    // ...
}
```

A boundary model with nothing to fold events with, no `Evolve` method and no `Apply` or `Create` methods, is an error, `JFXEVT007`, reported on `[BoundaryAggregate]` or on the use that made it a boundary model. A type with no `Id` that nothing uses as a boundary model still gets no evolver and no diagnostic, because a missing `Id` is far more likely a mistake.

## For event store authors

Format every tag value with `TagValueCodec.Format` wherever it becomes text, and parse stored text with `TagValueCodec.Parse(text, registration.SimpleType)` (or `TryParse` for an `After` value a caller handed you), rather than `ToString()` or `Convert.ChangeType`. The tag type registrations check a tag type's inner type for you (3.39): `EventRegistry.CanStoreTagValueType(Type)` decides, by default membership of `StorableTagValueTypes`, which is `TagValueCodec.SupportedValueTypes`. A store whose tag tables hold fewer types overrides `StorableTagValueTypes` (the refusal message lists it too), or `CanStoreTagValueType` for a rule that isn't a list. Call `EventRegistry.AssertTagTypesAreSupported()` when the store is built, to refuse a registration your own code added through `AddTagType`, which checks nothing; `ProjectionsForTagDiscovery(projections, logger)` filters out, with a warning, the projections whose identity can't be a tag, though `DiscoverTagTypesFrom` now applies the same rule itself. Use `TagValueCodec.TryResolveWrapper` to rebuild a strong-typed tag from its value: it accepts a `BookingDay(DateOnly)` that `StrongTypedIdResolver`'s identity rules don't. For `[DcbTag]` discovery, call `EventRegistry.DiscoverTagTypesFrom` at startup as before, and if your store keeps its event type mappings outside the base `EventRegistry`, override `KnownEventTypes()` to return them.

Everything above lives in JasperFx.Events. A store gets it by calling `EventRegistry.ApplyEventTags(IEvent)` on the event its `BuildEvent` builds, for new event data and for an already built `IEvent` alike. The base `EventRegistry.BuildEvent` already does. The `DcbTagRuleCompliance`, `DcbTagAttributeCompliance` and `DcbIdentityFromTagCompliance` suites in `JasperFx.Events.ComplianceTests` are the contract; flip `SupportsTagRules` and `SupportsSharedTagSources` on your fixture once you're wired in.

For stream-identity tags, a store's DCB boundary has to be the shared `EventBoundary<T>`, or follow `TagStreamRouting.FindStream` in its own, and its startup validation has to run `ProjectionGraph.AssertValidity`, which reports the misfits from `EventRegistry.ValidateStreamIdentityTags()`. For single-tag projections, a store adds its own `SingleTagProjection<TDoc, TTag>` and `SingleTagProjection<TDoc, TTag, TId>` over its own `MultiStreamProjection<TDoc, TId>`, implementing `ISingleTagProjection<TOperations>` by forwarding to `SingleTagIdentity<TTag, TId>` and `RefoldIdentityAsync`, makes `Snapshot<T>()` build one for an `[AggregateByTag]` document, and implements `RebuildSingleTagAsync` by reading the tag value's events and calling `ISingleTagProjection<TOperations>.RebuildIdentityAsync`. The in-memory store is the reference implementation, and `DcbStreamIdentityTagCompliance` and `SingleTagProjectionCompliance` in `JasperFx.Events.ComplianceTests` are the contract: flip `SupportsStreamIdentityTags`, `SupportsSingleTagProjections`, `SupportsSingleTagRebuild` and, where documents can do without an identity member, `SupportsIdentityLessTagDocuments` on your fixture once you're wired in.

For boundary models, wherever your store decides the identity of a DCB fetch's projection from `[BoundaryAggregate]`, ask `BoundaryAggregates.IsBoundaryAggregate(type)` instead. It's true for the attribute and for a type the source generator inferred as a boundary model, which it registers with `[assembly: GeneratedBoundaryAggregate(typeof(T))]` beside the `string`-keyed evolver. Then flip `SupportsInferredBoundaryAggregates` on your compliance fixture.
