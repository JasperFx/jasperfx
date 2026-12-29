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

- Every identity is a stream: a single-stream projection, or a multi-stream projection that groups with `IdentityFromStream<T>()` only.
- The projection isn't a composite, or a member of one.
- It starts at the first event, without `SubscribeFromSequence()` or a similar setting.
- It isn't resolved from the application's container for each batch.

Any other projection is rebuilt by sequence. The daemon logs the reason, and publishes it on `ShardState.RebuildStrategy`.

## What happens

You start it like any other rebuild, for example with `RebuildProjectionAsync()`:

1. The shard stops, and the projection's documents and progress are removed.
2. The current end of the event store becomes the rebuild's *ceiling*, which is stored with a queue of all identities.
3. Each page of identities is committed together with its place in the queue. Side effects don't run.
4. After the last page, the projection's progress is set to the ceiling. When the shard starts again it continues from there.

`ShardState.RebuildProgress` is published for every page, and `IEventDatabase.ReadRebuildByIdentityStatusAsync()` reads the stored state from any process, also when no daemon is running.

All events of a page are in memory at once. With very long streams, use a smaller `RebuildByIdentityPageSize`.

The timeout you give a rebuild covers all of it, for each shard, and is five minutes unless you pass another. A rebuild that runs into it keeps its queue.

## When it is interrupted

The queue is stored, so a crash, a timeout or a failing event loses at most one page:

```cs
// Do the rest, up to the ceiling the rebuild started with
await daemon.ResumeRebuildAsync("Trip", tenantId: null, token);

// Or start over
await daemon.RebuildProjectionAsync("Trip", token);

// Or give it up
await daemon.AbandonRebuildAsync("Trip", tenantId: null, token);
```

Until you do one of these, the shard doesn't start. `StartAllAsync()` passes over it with a warning, and starting it by name throws a `ShardStartException` whose `Reason` is `RebuildIncomplete`. Half of the documents hold every event up to the ceiling and the projection's progress is still 0, so a running shard would apply those events twice.

Like a rebuild, resuming doesn't start the shard afterwards.

::: warning
`AbandonRebuildAsync()` leaves the projection empty. If you then start the shard, it reads every event as if it were new, and side effects do run. Rebuild it instead if you don't want that.
:::

## When an event fails

- If the rebuild error options skip failing events (`SkipApplyErrors`), the event is left out and recorded as a dead letter.
- If the projection [parks a failing identity](/events/parked-identities), in the rebuild or the ordinary error options, that identity is parked and the rebuild goes on. The identity has no document until you replay it. The usual limits apply, so a bug that fails most of a page stops the rebuild.
- Otherwise the rebuild stops with the error and keeps its queue. Fix the projection, then resume.

## Tenants

With conjoined tenancy, one queue holds the identities of all tenants. With tenant-partitioned events every tenant has its own queue and its own ceiling, and you can rebuild, resume or abandon one tenant by passing its id. With a database per tenant, every database has its own.

Each running rebuild counts against `MaxConcurrentRebuildsPerDatabase`, by identity or not.

## Supporting it in an event store

A store implements `IRebuildByIdentitySource`, which owns the stored plan and the queue and knows how to find identities and their events. It returns it from `IEventStore.RebuildByIdentitySourceFor()`. Its projection batch must not write progress for a range whose `WritesProgression` is false. `RebuildByIdentityCompliance` in JasperFx.Events.ComplianceTests checks the result.

Three rules of the contract are easy to get wrong:

- **A page belongs to a plan, not only to its tickets.** A rebuild that starts over replaces the plan and numbers its queue from the first ordinal again, so the tickets of the old plan are pending in the new one too, up to another ceiling. `EnlistCompletion()` must fail the batch when the stored plan is no longer the plan it was given, when that plan isn't `Rebuilding`, or when one of the identities is no longer pending. `CompleteAsync()` refuses for a replaced plan, and `FailAsync()` does nothing for one. A plan is identified by `StartedAt` together with `Ceiling`, which is what `RebuildByIdentityPlan.IsSamePlanAs()` compares. So a new plan needs a `StartedAt` later than the one it replaces, and `PrepareAsync()` returns it exactly as it is stored.
- **`NextIdentitiesAsync()` is given where to begin.** Its `after` argument is the last ticket of the page the daemon finished before, and null at the start of a run. Return the pending identities that come after it in queue order. That lets the store seek by the key of its queue. Without it, each page would pass over every finished identity from the start. The source keeps no cursor of its own: the same `after` gets the same answer until one of those identities is completed.
- **The source doesn't write dead letters.** An event that can't be read and is skipped goes on `RebuildIdentityEvents.Unreadable`. The daemon records its dead letter after the page is committed, so a page that is loaded twice records it once.
