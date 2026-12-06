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

::: warning
`[DcbTag]` never registers its tag type for you. A tag type is a table in your store, and that table is created when the schema is built, which is usually long before the first event of a given type comes through. So a `[DcbTag]` member whose type isn't a registered tag type throws when the event is built, whatever its value, rather than quietly writing an event that no tag query could ever find. Register the tag type with `RegisterTagType` and you're set.
:::

::: tip
There's no "infer a tag from any property of a registered tag type" mode on purpose, at least for now. The attribute says exactly which members are tags, and nothing changes underneath you when somebody registers a new tag type later.
:::

### Trimming and Native AOT

The JasperFx.Events source generator, which every Critter Stack store already brings into your build, writes the reader for each `[DcbTag]` member, so nothing reflects over your event types at runtime. That's the same approach `RegisterTagType<TTag, TInner>(x => x.Value)` takes for tag types themselves. The generator can't name a generic event type or a type nested inside a private class, so those are read by reflection instead, and that's the only time reflection happens.

### `[DcbTag]` in the Event Model

`Emits<T>()` in an `EventModelDefinition` picks up the event's `[DcbTag]` members, so the slice reports those tags for the event exactly as if you'd written `.TaggedBy<TTag>()` for each one. `DcbTagMembers.TagTypesOf(eventType)` gives you the same list if you're building a model some other way.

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

## For event store authors

Everything above lives in JasperFx.Events. A store gets it by calling `EventRegistry.ApplyEventTags(IEvent)` on the event its `BuildEvent` builds, for new event data and for an already built `IEvent` alike. The base `EventRegistry.BuildEvent` already does. The `DcbTagRuleCompliance`, `DcbTagAttributeCompliance` and `DcbIdentityFromTagCompliance` suites in `JasperFx.Events.ComplianceTests` are the contract; flip `SupportsTagRules` and `SupportsSharedTagSources` on your fixture once you're wired in.
