# Rebuilding by Identity

A projection rebuild normally replays every event in the order it was appended, and keeps going back to the same documents. On a large event store most of the work is reading and writing documents that a later event changes again.

`RebuildStrategy.ByIdentity` rebuilds one identity at a time instead. The daemon lists the identities the projection has, loads all events of one, folds them from nothing and writes its document once. The identities that changed last come first, so the documents people look at are back early.

```cs
public partial class TripProjection : SingleStreamProjection<Trip, Guid>
{
    public TripProjection()
    {
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;

        // How many identities are committed together. 100 is the default.
        Options.RebuildByIdentityPageSize = 200;
    }

    // Apply methods as usual
}
```

`DaemonSettings.DefaultRebuildStrategy` sets it for every projection that doesn't say otherwise. The default is `BySequence`, the ordinary rebuild.

It needs an event store that supports it (`IEventStore.SupportsRebuildByIdentity`).

## Which projections

This version rebuilds by identity when all of this is true:

- The event store can list the projection's identities. There are three ways:
  - **Every identity is a stream**: a single-stream projection, or a multi-stream projection that groups with `IdentityFromStream<T>()` only.
  - **Every identity is a tag value**: a multi-stream projection that groups with `IdentityFromTag<TTag>()` only. The event store has to support it (`IEventStore.SupportsRebuildByIdentityFor(IdentityAccessClass.Tag)`), which it says apart from its support for streams.
  - **The projection keeps a complete [slice index](#from-a-slice-index)**, for any other grouping. This is a capability of the event store as well (`IdentityAccessClass.SliceIndex`).
- A [composite projection](#composite-projections) is rebuilt as a whole. All of its members have to meet these conditions, and some have to declare something.
- Its lifecycle is `Async`. An `Inline` projection is written together with the events. It has no shard that could be stopped while the rebuild runs, and none that applies the events after the rebuild's ceiling.
- It starts at the first event, without `SubscribeFromSequence()` or a similar setting.
- It isn't resolved from the application's container for each batch.
- It has one shard. A projection with a [`ShardCount`](/events/projection-shards) is rebuilt by sequence, all of its shards at the same time.

A projection that groups by tag *and* by stream is rebuilt by sequence in this version. So is one with a custom grouping or plain `Identity<T>()` rules that has no slice index.

Any other projection is rebuilt by sequence too. The daemon logs the reason, and publishes it on `ShardState.RebuildStrategy`. That includes a composite one of whose members sets `RebuildStrategy` on its own options: the reason names the member.

### Tags or a slice index?

A rule like `Identity<OrderPlaced>(x => x.CustomerId)` says which document an event belongs to. It doesn't say which events belong to a document, and nothing translates it into a query. There are two ways to make those events findable:

| | Event tags | Slice index |
| --- | --- | --- |
| Use it for | A new projection, or an identity that is worth tagging anyway, for example because a consistency boundary uses it | A projection that already exists |
| What changes | The projection groups with `IdentityFromTag<TTag>()`, and the events are tagged when they are appended | One line, `Options.UseSliceIndex(SliceIndexRetention.Full)`. The grouping stays as it is |
| What it costs | A tag for each event, which every projection over the same tag shares | A row for each event and document, for each projection |
| Events you already have | Need their tags added first. An event without a tag belongs to no document | Are recorded by `FillSliceIndexAsync()` while the projection runs, or by the first rebuild, which goes by sequence |

With neither of them the projection is rebuilt by sequence. That always works, and for a small projection it is good enough.

### From a slice index

`Options.UseSliceIndex(SliceIndexRetention.Full)` records for every event which identities it went to, whatever the grouping rules are. A rebuild by identity reads them back from there. It goes by sequence, and writes the index again on the way, when the index can't be trusted to be complete:

- Its retention is anything but `Full`.
- It was turned on when the projection already had events, or the projection ran without it for a while.
- The grouping code changed since the index was written, or can't be compared because the grouping is outside the projection's own class.
- It was asked to run a custom grouping again, with `RerunCustomGroupingOnReplay()`.
- The projection groups across tenants and only one tenant's shard is rebuilt.

So the first rebuild after you turn the index on is one by sequence.

To avoid that one, fill the index for the events from before it was turned on. The projection keeps running, no document is touched, and a call that was interrupted carries on where it stopped:

```cs
await daemon.FillSliceIndexAsync("Trip", tenantId: null, token);
```

Or from the command line, where the first form only shows what the index is good for:

```bash
dotnet run -- projections slice-index Trip
dotnet run -- projections slice-index Trip --fill
```

It reads all old events of the projection once and runs only the grouping. It throws a `SliceIndexFillRefusedException` with the reason when the rows couldn't be trusted, above all for a projection with a custom grouping, because that would give today's answer for old events.

#### Taking the index along to a new version

Every version of a projection has an index of its own. So the first rebuild of a new version goes by sequence, and writes the index again. A new version that only changes what is in the documents, and not who gets which event, can take the index of the version before along instead:

```cs
opts.Projections.Add<TripProjection>(ProjectionLifecycle.Async, o =>
{
    o.RebuildStrategy = RebuildStrategy.ByIdentity;
    o.UseSliceIndex(SliceIndexRetention.Full).CarryOverFromPreviousVersion();
});
```

The same line works in the projection's constructor, on `Options`. A composite takes the indexes of its members along only together: turn it on for every member that has a slice index and a new version.

It's off by default. The rows are copied when the new version's first rebuild by identity starts, and not when the application starts, so nobody has to wait for a copy at startup. The old version can go on running. A copy that was interrupted carries on where it stopped. A new version that runs from the start by itself before its first rebuild by identity groups the old events by today's data, and takes nothing over.

The rebuild goes by sequence instead, and says why in the log, when:

- The old version's index isn't complete, or no older version ran in this database.
- Anything that decides who gets an event is different: the identity rules, the event types, the filters, or the code of the projection class outside its handlers.
- The projection class reads its own `Version`, or nothing can tell that it doesn't.
- The new version has already started an index of its own.

There is nothing to do then. That rebuild writes all of the new index, and the next one can go by identity.

Don't turn it on for a version that changes a grouping helper in another class. The daemon can't see that change, and the rows would still be the old helper's answers.

#### What the daemon can't see

The index is wrong, and nothing notices, after these changes: events that were rewritten in place, changed upcasters, and a grouping helper in another class whose code changed. Rebuild by sequence after such a change.

## Composite projections

<Badge type="tip" text="3.44" />

A composite is rebuilt by identity one stage after the other: every document of the first stage, then every document of the second, and so on. Set the strategy on the composite, not on its members:

```cs
composite.Options.RebuildStrategy = RebuildStrategy.ByIdentity;
```

This order has a consequence. In a running composite a later stage sees every state an earlier document goes through. In a rebuild by identity it sees each document once, finished, and for a document that no longer exists only that it was deleted. If the stage has events of its own, the document comes before them at the position of its first event, and a deletion at the position of the event that caused it. The library can't tell whether that is enough, so the members have to declare it. There are three declarations, all on the member's `Options`:

| Declaration | Says | Needed for |
| ----------- | ---- | ---------- |
| `ReadsDocumentsOf<T>()` | It loads or queries documents of `T`, which another member writes. | A member that is given a session, for each such type |
| `ReadsNoOtherMember()` | Whatever it loads, no member of this composite writes it, itself included. | A member that is given a session and reads none of the others |
| `UpstreamStateIsEnough = true` | Seeing each document of an earlier stage once, in its final state, is enough. For a deleted document it is enough to know that it was deleted. | A member that takes or reads documents of an earlier stage |

A member is "given a session" when it overrides `EnrichEventsAsync()`, `EvolveAsync()` or `DetermineActionAsync()`, has a handler with a session parameter, has a custom grouping or slicer, or takes services in its constructor. A member that only has `Identity<Updated<T>>()` rules needs no `ReadsDocumentsOf<T>()`: the rule says it.

Declare it where the projection is registered. The definition of a projection includes a hash of its class, so a new line in the constructor is a change to the projection's code, and a line in the registration isn't:

```cs
composite.Add(projection, stageNumber: 2);
projection.Options.ReadsDocumentsOf<Customer>().UpstreamStateIsEnough = true;
```

When the projection is new or changes anyway, the constructor is fine too.

Without `RebuildStrategy.ByIdentity` on the composite none of the three does anything.

### When finished documents are enough

`UpstreamStateIsEnough` promises three things about the documents of earlier stages:

1. It is enough to see each of them once, in its final state.
2. For a deleted one it is enough to know that it was deleted. What it said before is gone.
3. Its last deletion is enough. A document that was deleted and created again is handed over as deleted first and then in its final state, and one that was deleted several times is deleted once, at the last time.

So a projection that counts deletions, or that keeps something across one, must not declare it.

Neither JasperFx nor your event store can check this promise. If it is wrong, the rebuild finishes and the documents are wrong. The default is `false`. The composite is then rebuilt by sequence, which is always right, so leave it off when you aren't sure.

This projection may set it. When an order goes away, its shipping label goes away too:

<!-- snippet: sample_upstream_state_is_enough -->
<a id='snippet-sample_upstream_state_is_enough'></a>
```cs
/// <summary>May set it: when an order goes away, its label goes away too.</summary>
public partial class CbShippingLabelProjection : MultiStreamProjection<CbShippingLabel, Guid>
{
    public CbShippingLabelProjection()
    {
        Name = "CbShippingLabel";
        Options.UpstreamStateIsEnough = true;

        Identity<Updated<CbOrder>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<CbOrder, Guid>>(x => x.Identity);
        DeleteEvent<ProjectionDeleted<CbOrder, Guid>>();
    }

    public void Apply(Updated<CbOrder> e, CbShippingLabel label) => label.Customer = e.Entity.Customer;
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/InMemoryEventStoreTests/rebuilding_a_composite_by_identity.cs#L153-L171' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_upstream_state_is_enough' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

This one must not. The customer keeps the total of every order, also of one that was deleted later. In a rebuild by identity the deleted order is only known as deleted, so its total was never there:

<!-- snippet: sample_upstream_state_is_not_enough -->
<a id='snippet-sample_upstream_state_is_not_enough'></a>
```cs
/// <summary>
/// Must not set it: the customer keeps the total of an order that was deleted. Rebuilt by identity, that order is only
/// known as deleted, and its total was never there.
/// </summary>
public partial class CbSpendingProjection : MultiStreamProjection<CbSpending, string>
{
    public CbSpendingProjection()
    {
        Name = "CbSpending";
        Identity<Updated<CbOrder>>(x => x.Entity.Customer);
    }

    public void Apply(Updated<CbOrder> e, CbSpending spending) => spending.Orders[e.Entity.Id] = e.Entity.Total;
}
```
<sup><a href='https://github.com/JasperFx/jasperfx/blob/master/src/InMemoryEventStoreTests/rebuilding_a_composite_by_identity.cs#L179-L196' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_upstream_state_is_not_enough' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Documents that came and went within one page

A running composite tells a later stage of every deletion of a stored document. A document that was created and deleted within one page was never stored, so there the deletion only goes to later documents that are stored already or have other events in that page, and it never makes a document by itself.

A rebuild by identity can't make that difference, because history doesn't say where the pages ended. A member that declares `UpstreamStateIsEnough` is told of every deleted document. Take a status document per order that says "there" or "gone": an order that was placed and cancelled within one page has no status while the composite runs, or after a rebuild by sequence. After a rebuild by identity its status is "gone", as for every other cancelled order. The other way round, the "gone" of all orders that did exist for a while would be lost.

An AI assistant has to ask the developer about this promise and must never set it by itself.

It is also wrong for a projection that

- counts changes, or keeps a history of them,
- keeps what a document said after it moved to another group,
- reads documents of its own stage or a later one.

### When a composite goes by sequence

Always with a reason that names the member, before anything is removed:

- A member isn't an aggregation, or is resolved from the application's container, or is a composite itself.
- A member can't be rebuilt by identity on its own, for a reason in [Which projections](#which-projections).
- Two members write the same document type.
- A member is given a session and declares nothing.
- A member declares that it reads documents of its own type, of its own stage or of a later stage.
- A member uses documents of an earlier stage and doesn't declare `UpstreamStateIsEnough`.
- `KeepUnchangedMembers` is on.
- The stages were registered in another order than that of their numbers, such as stage 3 before stage 2. They run in the order of registration, and the daemon logs a warning. Since 3.45, `composite.RunStagesInNumberOrder = true` runs them in the order of their numbers instead, and that is no reason to go by sequence any more. It's off by default and becomes the default in the next major version.

### When a declaration is wrong

Before anything is removed, the daemon runs all stages over the newest page of events and writes nothing. The page is as large as the composite's `Options.BatchSize`. If a member reads documents of its own or a later stage, the rebuild goes by sequence, and the reason names both. This runs the members' `EnrichEventsAsync()` once more than usual, which matters if yours calls something outside the database. Other errors in this run say nothing about the declarations and are only logged, at Debug.

The newest events are a sample. So the check stays on while the rebuild runs: the sessions of the daemon check every document type that is loaded or queried through them. A read that the sample didn't come to stops the rebuild with an error. The composite then doesn't start until you resume, repeat or abandon the rebuild. This is a safety net and not a replacement for the declarations. It can't see raw SQL, a session the projection opens itself, or a wrong `UpstreamStateIsEnough`.

### Progress, resuming and errors

Every member has a plan and a queue of its own, and `ReadRebuildByIdentityStatusAsync()` answers for a member's shard. The composite's own name has no plan, so it returns null for that. `ShardState.RebuildProgress` is published for the composite, over the members so far.

The progress of the members and of the composite moves to the ceiling together, in one transaction after the last stage. Until then the composite doesn't start. `ResumeRebuildAsync()` and `AbandonRebuildAsync()` take the composite's name.

Members of a composite don't park. A failing event stops the rebuild, or is skipped if the rebuild error options say so.

## What happens

You start it like any other rebuild, for example with `RebuildProjectionAsync()`:

1. The shard stops, and the projection's documents and progress are removed.
2. The current end of the event store becomes the rebuild's *ceiling*, which is stored with a queue of all identities. See [Tenants](#tenants) for a store with more than one.
3. Each page of identities is committed together with its place in the queue. Side effects don't run.
4. After the last page, the projection's progress is set to the ceiling. When the shard starts again it continues from there.

`ShardState.RebuildProgress` is published for every page, and `IEventDatabase.ReadRebuildByIdentityStatusAsync()` reads the stored state from any process, also when no daemon is running. `EventsApplied` counts the events that went into the documents. A store that has no place to keep that count stores null. The published progress of a new rebuild still has it, and that of a resumed one doesn't.

For tag values, an event that carries several of them counts once for each document it went into.

All events of a page are in memory at once. With very long streams, use a smaller `RebuildByIdentityPageSize`.

When the rebuild parked identities, it ends with a warning in the log instead of a line at Information. The call itself returns normally.

## The timeout

A rebuild by sequence is under its timeout as a whole. A rebuild by identity isn't, because it takes as long as the store is large. For a rebuild by identity the same timeout is an *idle* timeout: how long a shard may go without committing a page of identities.

- It is the `shardTimeout` you pass to `RebuildProjectionAsync()` or `ResumeRebuildAsync()`, and five minutes when you pass none.
- The clock starts when the queue is ready, and starts again with every page.
- Filling the queue is not under it. A seeding that was cut short is seeded again from the start, so no resume could get past a timeout there. Cancel it with the token if you have to.
- A rebuild that runs into it throws a `TimeoutException` and keeps its queue. `ResumeRebuildAsync()` carries on from there.

If one page really takes longer than five minutes, pass a longer timeout or use a smaller `RebuildByIdentityPageSize`.

## When it is interrupted

The queue is stored, so a crash, a timeout or a failing event loses at most one page:

```cs
// Do the rest, up to the ceiling the rebuild started with
await daemon.ResumeRebuildAsync("Trip", tenantId: null, token);

// Or start over
await daemon.RebuildProjectionAsync("Trip", token);
```

Until you do one of these, the shard doesn't start. `StartAllAsync()` passes over it, and so does a projection coordinator. Both overloads of `StartAgentAsync()`, the one that takes a `ShardName` and the one that takes its text, throw a `ShardStartException` whose `Reason` is `RebuildIncomplete`. Half of the documents hold every event up to the ceiling and the projection's progress is still 0, so a running shard would apply those events twice.

The daemon logs the refusal as a warning once for each state it finds the rebuild in, and at Debug after that, however often something asks for the shard. It reads the stored plan every time, because another node may have finished the rebuild in the meantime.

A store can refuse a shard for one more reason, a [changed projection definition](/events/projection-definitions#a-refused-shard), with the `Reason` `DefinitionChanged`. An unfinished rebuild is checked first.

Like a rebuild, resuming doesn't start the shard afterwards.

### Giving it up

```cs
await daemon.AbandonRebuildAsync("Trip", tenantId: null, token);
```

`AbandonRebuildAsync()` removes the queue and the documents the rebuild wrote. Use it when the rebuild has to wait and half-rebuilt documents shouldn't stay.

The shard still doesn't start afterwards. The projection is empty and at sequence 0, so a shard started there would read every event as if it were new and run every side effect again. Starting it throws the same `ShardStartException`, and its message says what to do: rebuild the projection with `RebuildProjectionAsync()`, which runs no side effects. An abandoned rebuild can't be resumed.

## When an event fails

- If the rebuild error options skip failing events (`SkipApplyErrors`), the event is left out and recorded as a dead letter.
- If the projection [parks a failing identity](/events/parked-identities), in the rebuild or the ordinary error options, that identity is parked and the rebuild goes on. The identity has no document until you replay it. The usual limits apply, so a bug that fails most of a page stops the rebuild.
- Otherwise the rebuild stops with the error and keeps its queue. Fix the projection, then resume.

## Tenants

A rebuild is stored as one *plan* per tenant. A plan has its own queue and its own counts.

- **One tenant, or a database per tenant.** The rebuild is a single plan. With a database per tenant, every database has its own.
- **Tenant-partitioned events.** Every tenant has a shard of its own, with its own progress, so every tenant has its own rebuild with its own ceiling. You can rebuild, resume or abandon one tenant by passing its id.
- **Conjoined tenancy.** One shard reads the events of all tenants, so its rebuild has a plan for each tenant that has something to rebuild. A tenant without events of the projection's types gets no plan. The plans share one ceiling. The daemon works through them one after the other, newest identity first within each tenant.

Under conjoined tenancy the shard has one progress for all tenants. It moves to the ceiling once, when the last tenant's plan is done, and all plans are completed together then. Until that moment a tenant whose queue is already empty is still `Rebuilding` with nothing remaining, and the shard doesn't start. `ResumeRebuildAsync()` and `AbandonRebuildAsync()` act on all of a shard's plans: they can't take one conjoined tenant by itself, because that tenant has no shard of its own to stop and start.

`IEventDatabase.ReadRebuildByIdentityStatusAsync()` answers for the shard: its plans taken together, with `Plans` saying how many there are. `ReadRebuildByIdentityPlansAsync()` returns each tenant's. `ShardState.RebuildProgress` is the shard's.

Each running rebuild counts against `MaxConcurrentRebuildsPerDatabase`, by identity or not.

## Limits in this version

- **Which projections.** Identities that are streams, or tag values where the event store supports it or a complete slice index, `Async` lifecycle, from the first event. See [Which projections](#which-projections). Everything else is rebuilt by sequence.
- **Resume and abandon are per shard.** Under conjoined tenancy they act on the plans of all tenants at once. One tenant of such a shard can't be resumed or abandoned by itself. With tenant-partitioned events a tenant has its own shard, and you pass its id.
- **Conjoined tenants finish together.** A tenant whose queue is empty stays `Rebuilding` until the last tenant is done, because the shard has one progress for all of them. Read `Remaining == 0` on a tenant's plan as "finished, waiting for the others".
- **Seeding has no timeout.** The idle timeout starts when the queue is ready. Filling the queue is one large read of the events, and one that is cut short starts again from the beginning. Pass a cancellation token to `RebuildProjectionAsync()` if you need a way to stop it.
- **A refused shard costs a read per start attempt.** While a rebuild is unfinished or abandoned, every attempt to start its shard reads the stored plan, because another node or a command line may have resumed or restarted it. A host with a coordinator tries every few seconds. The warning is logged once per state, the read is not saved.
- **Abandoning doesn't let the shard start.** Only a rebuild does. See [Giving it up](#giving-it-up).

## Supporting it in an event store

A store implements `IRebuildByIdentitySource`, which owns the stored plan and the queue and knows how to find identities and their events. It returns it from `IEventStore.RebuildByIdentitySourceFor()`. Its projection batch must not write progress for a range whose `WritesProgression` is false. `RebuildByIdentityCompliance` in JasperFx.Events.ComplianceTests checks the result.

`PrepareAsync()` returns the plans of a rebuild, one for each tenant with identities, which is a single plan everywhere but under conjoined tenancy. Seed all of them together, without a round trip per tenant, and let none become `Rebuilding` before every queue is complete. `CompleteAsync()` gets all of them and finishes the shard in one transaction. `ReadRebuildByIdentityStatusAsync()` is read before every shard start, so make it one aggregate over the shard's plan rows.

`LoadEventsAsync()` applies what your event loader applies to the projection. Everything it needs is on `RebuildByIdentityRequest`: the event types, the stream type, archived events, the error handling, and `IncludeEventTags`, which says to read the events' DCB tags too. There is no need to look the projection up by its name.

### Tag values

A store with a source for tag values answers true for `IdentityAccessClass.Tag` in `SupportsRebuildByIdentityFor()`. The default answers false, and a tag-identified projection is then rebuilt by sequence as before.

It is the same source and not a second one: the plans, the queues, the completion and the status don't change. Only the reads behind `PrepareAsync()` and `LoadEventsAsync()` do, and `RebuildByIdentityRequest.IdentityAccess.Class` tells them which ones to use. For `Tag`:

- `TagTypes` holds the registered tag types whose values are the identities. That is nearly always one type. With more than one, take the values of all of them together, each value once.
- Queue every value that at least one event carries, among the events that the projection reads up to the ceiling, archived events left out, each tenant's in its own plan. The order is the same as for streams: the value with the latest such event first.
- A ticket's `Identity` is the text of the value inside the tag, as `TagValueCodec.Format()` writes it. `ParkedIdentityText.Parse()` reads it back as the projection's identity type. That covers `Guid`, `string`, `int`, `long` and `DateOnly`, which are the types a document can be keyed by. A tag may also hold a `short`, but no projection can be keyed by one.
- Load the events that carry the value in the plan's tenant, with *all* their tags. `IncludeEventTags` is always set. The projection groups the loaded events by their tags, and an event without them belongs to nobody. An event with several values is returned for each of them that is on the page.

`RebuildByIdentityFromTagCompliance` checks it, behind the fixture flag `SupportsRebuildByIdentityFromTags`.

### Copying a slice index

A store that keeps slice indexes can let a new version [take the old one along](#taking-the-index-along-to-a-new-version). It answers true for `IEventDatabase.SupportsCopyingSliceIndex` and implements `CopySliceIndexAsync()`, which copies the next rows and answers how far it got. Three things have to be right: all rows of an event are copied together, a row that's already there stays, and the old version's grouping mark is read in the same snapshot as its rows. `SliceIndexCarryOverCompliance` checks it, behind the fixture flag `SupportsCarryingOverSliceIndexes`.

### Composites

A store that rebuilds composites answers true for `IEventStore.SupportsRebuildByIdentityOfComposites`. The default is false, and every composite is rebuilt by sequence. It needs two more tables, or their equivalent:

- **Outputs**, one row per document a member wrote: tenant, identity, position, whether it was deleted, and `DeletedBefore`. `EnlistOutputs()` adds them in the transaction of the page. An identity that is written again replaces its row.
- **Inputs**, one row per document of a later stage and output that goes to it. `AddInputsAsync()` adds them before the later stage is queued, and a row that is there already stays.

`DeletedBefore` is set for a document that exists again after it was deleted, when a later stage takes deletions. A store that keeps it on both tables answers true for `IRebuildByIdentitySource.KeepsDeletedBefore`. The default is false, and then a rebuild stops with an error at such a document, because the later stage would be wrong. If your tables existed before that column, make its value in the old rows different from "never deleted", and refuse to read those: a rebuild that began without the column has to start again.

To find the deletions, the daemon calls `LoadEventsAsync()` a second time for some identities of a page.

`RebuildByIdentityRequest` has three members for this. `QueuedEventTypes` are the event types that put an identity in the queue when they are fewer than `EventTypes`. `QueuesInputs` asks to queue the identities of the shard's inputs as well. `ReadsStoredEvents` is false for a member that has inputs only.

`CompleteCompositeAsync()` finishes all members and the composite in one transaction. A batch started for an `EventRange` with a `ReadGuard` has to call it with the document type before every load and query of its sessions.

### One document of a composite

A store that can rebuild [one document of a composite's member](/events/parked-identities#rebuilding-one-document-of-a-composite-projection) answers true for `SupportsIdentityRebuildInComposites`. It needs nothing new: it already implements `LoadEventsForIdentityRebuildAsync()` and `LoadEventsForIdentityAsync()`, and `IProjectionStorage.HardDeleteById()` followed by a store of the same document has to work in the batch of a composite too. `CompositeIdentityRebuildCompliance` checks it, behind the fixture flag of the same name.

### Pages and batches

The batch a page is written in is started like any other, with an `EventRange`. For a page its `Events` are the events of the page's identities, and an empty list when they have none. They are never null.

`EnlistCompletion()` gets the batch as an `IProjectionBatch`, and casting it to your store's own batch class is the expected way to add to its transaction. The daemon only passes batches that your store's `StartProjectionBatchAsync()` returned.

### Easy to get wrong

Five rules of the contract are easy to get wrong:

- **A page belongs to a plan, not only to its tickets.** A rebuild that starts over replaces the plan and numbers its queue from the first ordinal again, so the tickets of the old plan are pending in the new one too, up to another ceiling. `EnlistCompletion()` must fail the batch when the stored plan of that tenant is no longer the plan it was given, when that plan isn't `Rebuilding`, or when one of the identities is no longer pending. `CompleteAsync()` refuses for replaced plans, and `FailAsync()` does nothing for one. A plan is identified by `StartedAt` together with `Ceiling`, which is what `RebuildByIdentityPlan.IsSamePlanAs()` compares. The plans of one rebuild share both. So new plans need a `StartedAt` later than the ones they replace, and `PrepareAsync()` returns it exactly as it is stored.
- **A queue belongs to one tenant.** Every plan numbers its queue from 1, so a ticket's ordinal exists in every other tenant's plan too. `NextIdentitiesAsync()` returns only the plan's own identities, and `EnlistCompletion()` fails for a ticket of another tenant.
- **`NextIdentitiesAsync()` is given where to begin.** Its `after` argument is the last ticket of the page of that plan the daemon finished before, and null at the start of a plan's queue. Return the pending identities that come after it in queue order. That lets the store seek by the key of its queue. Without it, each page would pass over every finished identity from the start. The source keeps no cursor of its own: the same `after` gets the same answer until one of those identities is completed.
- **Abandoning empties the queues.** `BeginAbandonAsync()` marks every plan of the shard `Abandoned` and deletes their queue rows in the same transaction. The plans stay until the projection is rebuilt, and nothing else would remove the rows before that. The compliance suite counts them through the fixture's `CountRebuildQueueRowsAsync()`.
- **The source doesn't write dead letters.** An event that can't be read and is skipped goes on `RebuildIdentityEvents.Unreadable`. The daemon records its dead letter after the page is committed, so a page that is loaded twice records it once.
