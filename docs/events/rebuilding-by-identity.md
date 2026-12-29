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

- The event store can list the projection's identities. There are two ways:
  - **Every identity is a stream**: a single-stream projection, or a multi-stream projection that groups with `IdentityFromStream<T>()` only.
  - **Every identity is a tag value**: a multi-stream projection that groups with `IdentityFromTag<TTag>()` only. The event store has to support it (`IEventStore.SupportsRebuildByIdentityFor(IdentityAccessClass.Tag)`), which it says apart from its support for streams.
- The projection isn't a composite, or a member of one.
- Its lifecycle is `Async`. An `Inline` projection is written together with the events. It has no shard that could be stopped while the rebuild runs, and none that applies the events after the rebuild's ceiling.
- It starts at the first event, without `SubscribeFromSequence()` or a similar setting.
- It isn't resolved from the application's container for each batch.
- It has one shard. A projection with a [`ShardCount`](/events/projection-shards) is rebuilt by sequence, all of its shards at the same time.

A projection that groups by tag *and* by stream is rebuilt by sequence in this version. So is one with a slice index, a custom grouping, or plain `Identity<T>()` rules.

Any other projection is rebuilt by sequence too. The daemon logs the reason, and publishes it on `ShardState.RebuildStrategy`. That includes a composite one of whose members sets `RebuildStrategy` on its own options: the reason names the member.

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

- **Which projections.** Identities that are streams, or tag values where the event store supports it, `Async` lifecycle, no composite, from the first event. See [Which projections](#which-projections). Everything else is rebuilt by sequence.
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
