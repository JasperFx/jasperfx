# Parking a Failing Projection Identity

When an async projection throws on an event, the daemon has always had two choices: skip the event (write a dead letter and keep going) or pause the shard until somebody fixes it. Skipping loses the event for good, and pausing stops every other document the projection builds.

Parking is a third choice. When the slice of events for one identity fails, the daemon:

1. drops that identity's slice from the batch,
2. writes a parked row for the identity in the **same transaction** that moves the shard's progression,
3. keeps going with every other identity,
4. holds back every later event for the parked identity until it's replayed or discarded.

The parked identity's document stays at its last good state. Nothing is lost: the held events are still in the event store, and a replay folds them in.

## Turning it on

JasperFx's own default is unchanged: a continuous run skips apply and serialization errors (`ProjectionGraph.Errors`), and a rebuild pauses on them (`ProjectionGraph.RebuildErrors`, and any `new ErrorHandlingOptions()`). Each event store sets its own default on top of that. Marten 10, Polecat 6 and Fisher 2 park a failing identity by default, and pause where they can't park. `RestoreV9Defaults()`, `RestoreV5Defaults()` and `RestoreV1Defaults()` put skipping back.

The in-memory prototyping store (`JasperFx.Events.InMemory`) pauses the shard on an apply or serialization error by default, so a prototype stops loudly. Change it through `Projections.Errors` the same as any other store, for example `ConfigureProjections(g => g.Errors.ApplyErrors = ProjectionErrorAction.Park)`. The store's old `ContinuousErrors` and `RebuildErrors` properties still work, but they're obsolete and are now just `Projections.Errors` and `Projections.RebuildErrors`.

To ask for parking explicitly, or with a store that doesn't park by default:

```cs
// Marten / Polecat / Fisher: StoreOptions.Projections.Errors is an ErrorHandlingOptions
opts.Projections.Errors.ApplyErrors = ProjectionErrorAction.Park;

// Optional: park the stream of an event the store can't deserialize too
opts.Projections.Errors.SerializationErrors = ProjectionErrorAction.Park;
```

`SkipApplyErrors` and `SkipSerializationErrors` still work. Setting one to `true` is `Skip`, `false` is `Pause`.

Parking needs a store that supports it (`IEventStore.SupportsParkedIdentities`). A store that doesn't treats `Park` as `Pause`.

## Which projections park

Only an identity whose events can be found again on their own can be parked and replayed. Every async projection gets an `IdentityAccess` value at startup, which `describe` shows along with the reason:

| Class | What it is | Parks? |
|---|---|---|
| `SingleStream` | A single-stream projection. An identity's events are its stream. | Yes |
| `Stream` | A multi-stream projection whose every rule is `IdentityFromStream<TEvent>()`. | Yes |
| `Tag` | A multi-stream projection whose every rule is `IdentityFromTag<TTag>()` (or `IdentityFromStream`). | Yes |
| `SliceIndex` | A multi-stream projection with `UseSliceIndex()`, whatever its grouping rules. | Yes |
| `ScanOnly` | A multi-stream projection grouped with `Identity`/`Identities` delegates, custom grouping, a custom slicer, grouping across tenants, or `RollUpByTenant()`, without the slice index. | No, pauses |
| `NotSupported` | Event projections, flat tables, subscriptions, and composite projections. | No, pauses |

Anything that can't park falls back to pausing the shard when the error action is `Park`, and the daemon logs once at startup why that projection doesn't park. So does a projection whose event store can't read its identities from that source (`IEventStore.SupportsIdentityEventSource`).

### Declaring the grouping by stream or by tag

For a multi-stream projection, declare the grouping so the daemon can find one identity's events again:

```cs
public class OrderSummaryProjection : MultiStreamProjection<OrderSummary, Guid>
{
    public OrderSummaryProjection()
    {
        // The identity is the stream the event was appended to
        IdentityFromStream<OrderShipped>();

        // The identity is the value of a stored DCB tag on the event
        IdentityFromTag<OrderId>();
    }
}
```

`IdentityFromTag<TTag>()` groups every event carrying a tag of a registered tag type by the tag's value. The projection's identity is the tag type itself or the simple value it wraps (`Guid` for `OrderId(Guid Value)`). An event tagged with two values of the type goes to both identities. The daemon reads the events' tags for a projection that declares this rule, which it doesn't do otherwise.

These rules are declared, never inferred. `Identity<OrderPlaced>(x => x.OrderId)` stays `ScanOnly` even when a `TagWith` rule tags the same value, because a delegate can't be compared to anything, and a tag can be added to an event by hand.

### The slice index

Any other multi-stream projection can opt into a slice index. The daemon records, in the batch that applies each event, which identities the event went to. One identity's events can then be found through the index, whatever the grouping rules are:

```cs
public class InvoiceTotalsProjection : MultiStreamProjection<InvoiceTotals, Guid>
{
    public InvoiceTotalsProjection()
    {
        Identities<LineItemsBilled>(x => x.InvoiceIds);

        // Rows are kept for 7 days, and for as long as a parked identity needs them
        Options.UseSliceIndex();
    }
}

// or when you register it
opts.Projections.Add<InvoiceTotalsProjection>(ProjectionLifecycle.Async, o => o.UseSliceIndex());
```

The index costs a row per (event, identity) pair and one more write per batch, which is why it's opt-in. Retention:

- `SliceIndexRetention.ForParking(window)`, the default with a window of 7 days. Rows older than the window are deleted on the shard's heartbeat (at most once per `PruneInterval`, one hour by default), except the rows a parked identity still needs. Enough to replay or discard a parked identity, not enough to rebuild any identity from the start.
- `SliceIndexRetention.Full` keeps every row. Use it when you want to rebuild one identity from the start or step through an identity's whole history.

```cs
Options.UseSliceIndex(SliceIndexRetention.Full);
Options.UseSliceIndex(SliceIndexRetention.ForParking(TimeSpan.FromDays(30)));
```

When you turn the index on for a projection that has already run, the index starts where the shard is. Parking works from then on, because every park after that point has its rows. Rebuilding one identity from nothing is refused with `IdentityRebuildRefusal.SliceIndexIncomplete` until the index reaches back to the start: rebuild the projection once, which writes the whole index again. A full rebuild always rewrites the index, a rewind deletes the rows above the new floor, and removing a tenant or a retired projection version removes its rows. If you turn the index off and on again later, rebuild the projection, because the index can't know what it missed in between.

A new version of the projection starts an index of its own. It can [take the old version's index along](/events/rebuilding-by-identity#taking-the-index-along-to-a-new-version) for its first rebuild by identity.

### Custom grouping and the slice index

A custom grouping (an `IJasperFxAggregateGrouper` or a custom slicer) can look things up while it groups, and the answer can change after the event was applied. By default a replay uses the index **as recorded**: the identity gets exactly the events the index says it got, and the custom grouping doesn't run again. Fan-out rules that run after grouping still run.

If you'd rather run the grouping again over the indexed events and keep only what it gives the identity today, opt out:

```cs
Options.UseSliceIndex().RerunCustomGroupingOnReplay();
```

With the opt-out, an event the grouping now sends somewhere else is dropped from the replayed identity, and a replay doesn't write any other identity. Use it when your grouping is really a pure function of the events, or when today's answer is the one you want.

A custom grouping combined with a fan-out before grouping (`FanoutMode.BeforeGrouping`) stays `ScanOnly` even with the index, because the index records the parent event and only the grouping knows which child went where.

### Composite projections don't park

A composite projection does not park in this version. A parked upstream document would feed stale data to the stages after it, so a member that fails pauses the whole composite, or skips the event if the error action is `Skip`. `describe` shows composites as `NotSupported` with that reason. A full rebuild of a composite that ends up paused or stopped throws the shard's failure (since 3.12.1), so a failed composite rebuild never looks finished.

## What fails and what parks

- An exception from your `Apply`/`Create`/`Evolve` code parks the identity.
- A systemic database failure (a missing column, a permissions problem) never parks. It pauses the shard, because every identity would fail the same way.
- An event the store can't deserialize parks its stream for a single-stream projection when `SerializationErrors` is `Park`. A multi-stream projection needs the event's body to know whose it is, so it falls back.
- An exception from side effects (`RaiseSideEffects`) or enrichment falls back to the configured behavior.
- Inline projections never park: the error goes back to `SaveChanges` as before.
- A full rebuild doesn't park, unless it goes [by identity](/events/rebuilding-by-identity#when-an-event-fails). It runs under the rebuild error options, and its teardown clears the parked rows of the version it rebuilds, because a rebuild re-folds every identity anyway. Another version that runs beside it keeps its own.
- A transient failure never parks either. See the next section.

## Transient failures

A connection pool timeout, a deadlock or a dropped connection isn't the event's fault, so it doesn't park, pause or skip anything at first. The daemon builds the whole batch again through the Polly pipeline the event store hands it, for as long as that pipeline retries. Marten and Polecat give the daemon its own pipeline, separate from the one their sessions use so the retries don't multiply, and you configure it with `StoreOptions.ConfigureDaemonPolly()`. That's true under `Park`, `Pause` and `Skip`, for one failing identity or several at once, and for a failure outside your projection code, like loading the stored documents.

When the pipeline gives up, the shard pauses, and its `ShardFailure.IsTransient` is true, so Wolverine or CritterWatch can restart it later. With no pipeline (`ResiliencePipeline.Empty`, the default on `IEventStore`), that pause comes on the first failure.

What counts as transient is what `ProjectionExceptions.IsExceptionTransient` says, minus systemic database failures. A member of a composite projection isn't built again on its own, because it writes into its parent's batch.

## Guard rails

- **Cap:** a shard holds at most `MaxParkedIdentitiesPerShard` parked identities (1,000 by default, per tenant shard under tenant-partitioned events). A batch that would pass it doesn't commit, and the shard pauses with `ShardFailureCategory.ParkedLimitReached`.
- **Systemic trip:** if one batch would park more than `ParkedTripFraction` of its identities (half) and at least `ParkedTripMinimum` (20), the shard pauses with `ParkedLimitReached` instead. A bug that fails on every event of a new type stops on the first batch instead of parking a thousand identities.

A shard with parked identities reports them in `ShardState.ParkedCount`, `ISubscriptionAgent.ParkedCount` and the metrics `{prefix}.{projection}.{shard}.parked`, `.unparked`, `.parked.held_events` and `.parked.current`.

## Replay and discard

Replaying a parked identity is a per-identity rebuild in the shard that runs it, and it unparks the identity in the batch it binds to. A single-stream identity is re-folded from nothing up to that batch's ceiling. A multi-stream identity resumes from its stored document, which holds exactly its events up to the point where it parked, and folds its events since. The side effects of the events above the point where it parked run once, in that batch, because those events never ran them before. If the fold fails again, the identity stays parked, and its row gets the new error and one more replay attempt.

Discarding accepts the loss. It's a replay that drops and dead-letters each event that still fails, applies the rest, and unparks. It never loses more than skipping would have.

On the node that runs the shard:

```cs
var daemon = await store.BuildProjectionDaemonAsync();

var parked = await daemon.FetchParkedIdentitiesAsync("Trip", tenantId: null, token);

await daemon.ReplayParkedIdentityAsync("Trip", null, tripId, token);
await daemon.ReplayParkedIdentitiesAsync("Trip", null, ParkedSelection.All, token);
await daemon.ReplayParkedIdentitiesAsync("Trip", null, ParkedSelection.OldestFirst(5), token);
await daemon.DiscardParkedIdentityAsync("Trip", null, tripId, token);
```

For a projection keyed by a strong-typed identifier, `ParkedIdentity.Identity` may hold the identifier or the simple value inside it, because a store reads the row back from a database that only has the simple value. Since 3.44.0 every call that takes a parked identity accepts either one, so you can pass on what you read:

```cs
foreach (var row in parked)
{
    await daemon.ReplayParkedIdentityAsync(row.ProjectionName, row.TenantId, row.Identity, token);
}
```

That goes for `ReplayParkedIdentityAsync`, `DiscardParkedIdentityAsync`, `IsIdentityParked`, `RebuildIdentityAsync`, `RebuildIdentityByScanAsync`, `LoadIdentityEventsAsync` and `RunMultiStreamProjectionForIdentityAsync`. To compare two identities yourself, compare `IdentityText`, which is the same either way.

From anywhere else, write a durable request. The node that runs the shard picks it up on its heartbeat:

```cs
var database = (await store.AllDatabases()).Single();
await database.RequestParkedActionAsync(new ParkedActionRequest
{
    ProjectionName = "Trip",
    Action = ParkedAction.Replay
}, token);
```

Nothing replays a parked identity outside the shard's own batch. If no node is running the shard, the request waits until the shard next starts.

Any successful per-identity rebuild of a parked identity unparks it too, whoever asked for it.

## Rebuilding one identity

Parking is built on per-identity rebuilds, which you can also ask for directly when one document is wrong and you don't want to rebuild the whole projection. Since 3.6.0, `RebuildIdentityAsync` rebuilds one identity of a single-stream projection inside the shard that's already running it. The rebuild is bound to the next batch the shard builds: that batch re-folds the identity over its stream up to the batch's ceiling, through the projection's own write path, and commits it with the shard's progression. Side effects aren't repeated for the events the shard had already processed. Events that arrive in that same batch have theirs, once (until 3.44.0 they were lost). There's no window where the shard is held, and an idle shard runs the request on an empty batch.

```cs
var result = await daemon.RebuildIdentityAsync("Trip", tenantId: null, tripId, token);
```

A rebuild that can't run is refused before anything is written, with an `IdentityRebuildRefusedException` whose `IdentityRebuildRefusal` says why: the store doesn't support it, the shard is being rebuilt, has never committed (a request made while the shard's first batch is still in flight waits for that batch instead), isn't running on this node, is running on another node, or stopped before the rebuild could be bound to a batch.

### Rebuilding one document of a composite projection

<Badge type="tip" text="3.44" />

Pass the name of the member that writes the document, and the document's identity:

```cs
await daemon.RebuildIdentityAsync("Order", tenantId: null, orderId, token);
```

The composite has to be running. Its next batch folds the document again from its events, and also every document of a later stage that's made from it: the order, then its invoice, then the receipt for that invoice. All of them are committed together, or none is. If one of them fails, the call throws, the documents stay as they were, and the composite carries on. Side effects only run for events that arrived in that same batch. One batch carries one request, so several requests take several batches.

An invoice is made again from its own events and from the one order that was rebuilt. If other orders went into it too, they would be missing afterwards, so you have to say that there are none:

```cs
composite.Add(orders, stageNumber: 1);

composite.Add(invoices, stageNumber: 2);
invoices.Options.UpstreamStateIsEnough = true;
invoices.Options.HasOneUpstreamDocument = true;
```

Declare it where the projection is registered. A line there isn't a change to the projection, and a line in its constructor is a change to its code.

`HasOneUpstreamDocument` promises that each document of this projection comes from exactly one document of an earlier stage. Set it for an invoice per order. Don't set it for a customer that adds up all of its orders. The default is `false`, and then the request is refused.

::: warning
Neither JasperFx nor your event store can check this promise in full. If it's wrong, documents lose data without an error. That's for somebody who knows the data to decide. An AI assistant has to ask the developer and must never set it by itself. The same goes for [`UpstreamStateIsEnough`](/events/rebuilding-by-identity#when-finished-documents-are-enough), which such a projection needs as well.
:::

It's only used here. A rebuild of the whole composite doesn't look at it, and it isn't part of the projection's definition.

The request is refused with `IdentityRebuildRefusal.NotPossibleInComposite`, and the message names the member that's in the way, when:

- the document is made from documents of an earlier stage itself. Rebuild the earlier document instead.
- a member of a later stage takes the document and doesn't declare `HasOneUpstreamDocument` and `UpstreamStateIsEnough`, has a custom grouping, or takes documents of two members.
- another member reads one of the documents that change, or could read them and doesn't [say whether it does](/events/rebuilding-by-identity#composite-projections).
- a later stage has an event projection, a flat table, a nested composite or a projection from the application's container.
- a member it reaches can't find the events of one document. A multi-stream projection needs a complete slice index, or to group by stream or tag.
- two members write the same document type, the composite runs in several shards, or its stages were registered out of order.

It fails while it runs, and changes nothing, when the old document went to an identity of a later stage that the new one doesn't go to, for example because the invoice number was wrong. Another document may belong there, and nothing records which. Rebuild the whole composite then. It also fails on an event that the composite skipped before, because the document can't be folded over it.

`RebuildIdentityByScanAsync()` and `SkipFailingEvents` don't work for a member of a composite.

### Rebuilding one identity of a multi-stream projection

Since 3.10.0 `RebuildIdentityAsync` also works for a multi-stream projection whose identities can be found exactly. It re-folds the identity from nothing in the shard that runs it, the way it does for a single-stream projection:

```cs
await daemon.RebuildIdentityAsync("InvoiceTotals", tenantId: null, invoiceId, token);
```

A `ScanOnly` projection is refused with `IdentityRebuildRefusal.IdentityNotFindable`. For those there's a rebuild by scan, which reads every event of the projection's types, slices each page and keeps the identity's events. It's as expensive as it sounds, so it's logged as a warning and reports progress:

```cs
var progress = new Progress<IdentityScanProgress>(p =>
    Console.WriteLine($"{p.ScannedThrough} of {p.Ceiling}, {p.EventsFound} found"));

await daemon.RebuildIdentityByScanAsync("Departments", null, "engineering", progress, token);
```

## Reading one identity's events

`LoadIdentityEventsAsync` reads the events a projection gave one identity, a page at a time, from wherever that projection finds them. It's what a monitoring tool steps through:

```cs
var page = await store.LoadIdentityEventsAsync(database, new IdentityEventsRequest
{
    ProjectionName = "InvoiceTotals",
    Identity = invoiceId,
    AfterSequence = parked.ResumeAfter
}, token);

// page.Source is Stream, Tag, SliceIndex or Scan; page.Exact says whether it's every event in the range
var timeline = await store.RunMultiStreamProjectionForIdentityAsync("InvoiceTotals", invoiceId, records,
    startingState, token);
```

`RunMultiStreamProjectionForIdentityAsync` slices the events the way the daemon does, keeps the identity's slice and steps it from a starting state, so a parked identity can be stepped from its stored document straight to the event that fails. A `ScanOnly` projection needs a `ScanWindow` on the request, and its pages are never exact.

## Health checks

Each store's `Add*ParkedIdentitiesHealthCheck` registers `ParkedIdentityHealthCheck` from `JasperFx.Events.Daemon`:

- **Healthy** with nothing parked: `No projection identities are parked.`
- **Degraded** while any identity is parked in any of the store's databases. The description counts them per projection and tenant and lists at most ten of each projection, as `id (natural key)` when the stream has one, for example `2 projection identities are parked: Orders (tenant *DEFAULT*): 2. Parked identities: Orders: order-1 (ORD-1001), order-2`. The result's `Data` carries the listed identities by projection name.
- **Unhealthy** while a shard is paused at the cap (`ParkedLimitReached`), read from the progression's failure columns or from the daemons this process runs: `Paused at the parking cap: Orders:All. Fix the projection, replay or discard what's parked, then restart the shard.`

Beside it, `HighWaterMarkHealthCheck` is the shared high-water check behind each store's `Add*HighWaterHealthCheck`. It catches what the projection-lag check (`ProjectionLagHealthCheck`) can't: a high-water agent that stopped, so the mark froze and the shards caught up to it. It is Unhealthy when the mark has sat at the same value for `StaleThreshold` (30 seconds by default) with more than `MinimumGap` events behind it, or when the store records a poll time its agent re-stamps every cycle and that time is older than `StaleThreshold`. With `AutoRestart`, an Unhealthy probe also restarts the agent through the projection coordinator, at most once per `StaleThreshold`; the mark is never advanced and the probe still reports Unhealthy. `HighWaterMarkHealth.Judge` is the decision on its own, as a pure function, for a store that reads its rows its own way.

For event store authors: build the registration with `ParkedIdentityHealthCheck.CreateRegistration<TStore>` and `HighWaterMarkHealthCheck.CreateRegistration<TStore>`. Each carries its own memory between probes, so register once per store. `ProjectionLagHealthCheckCompliance` checks both against a real daemon, behind `SupportsParkedIdentityHealthCheck` and `SupportsHighWaterMarkHealthCheck`.

## Command line

```bash
dotnet run -- projections parked
dotnet run -- projections parked --projection Trip --replay --identity 3f2a...
dotnet run -- projections parked --projection Trip --replay --all
dotnet run -- projections parked --projection Trip --replay --oldest 5
dotnet run -- projections parked --projection Trip --discard --identity 3f2a... --yes
dotnet run -- projections parked --projection Trip --replay --all --wait 60
```

The command writes durable requests. It says so when no node is running the shard right now.

The listing shows one row per parked identity:

```
┌──────────┬────────────┬───────────┬──────────┬─────────────┬───────────┬──────────────────┬──────────────────────┬─────────┐
│ Database │ Projection │ Tenant    │ Identity │ Natural Key │ Failed At │ Error            │ Parked               │ Replays │
├──────────┼────────────┼───────────┼──────────┼─────────────┼───────────┼──────────────────┼──────────────────────┼─────────┤
│ main     │ Orders     │ *DEFAULT* │ order-1  │ ORD-1001    │        12 │ ApplyEvent: boom │ 2026-11-20 08:30:00Z │ 1       │
│ main     │ Orders     │ *DEFAULT* │ order-2  │             │        12 │ ApplyEvent: boom │ 2026-11-20 08:30:00Z │ 1       │
└──────────┴────────────┴───────────┴──────────┴─────────────┴───────────┴──────────────────┴──────────────────────┴─────────┘
```

`Natural Key` is the stream's natural key when the aggregate has one, and blank when it doesn't or the stream never got one. `--identity` still takes the stream id from the `Identity` column, not the natural key.

## For event store authors

A store that parks multi-stream identities implements, beyond what single-stream parking needs:

- `IEventStore.SupportsIdentityEventSource(source)` and `LoadEventsForIdentityAsync(database, IdentityEventLoadRequest, token)` for each source it reads: `Stream` (the default does this through `LoadEventsForIdentityRebuildAsync`), `Tag` (events carrying a tag of `TagType` whose value is `IdentityValue`, with their tags), `SliceIndex` (the events whose sequences the index lists for the identity, whatever tenant the event is in) and `Scan` (every event of the projection's types in the range).
- Reading the events' tags in the daemon's loader for a projection with `IncludeEventTags`, so `IdentityFromTag` groups anything in an async projection.
- For the slice index: `IProjectionBatch.AppendSliceIndex` in the batch's transaction, `IEventDatabase.PruneSliceIndexAsync`, the event-range marks (the index's start is the mark under `SliceIndexMarks.KeyFor(...)`), and deleting the index's rows with the projection's rebuild teardown, a rewind (rows above the new floor), a tenant's removal and a retired version's eject. One index per projection name and version, keyed by (tenant, identity, sequence).

The `MultiStreamParkedIdentityCompliance` suite checks all of it. The in-memory store in `JasperFx.Events.InMemory` is the reference implementation.

A store that supports natural keys fills `ParkedIdentity.NaturalKey` in `IEventDatabase.FetchParkedIdentitiesAsync`, with one natural-key lookup per projection. It's never stored on the parked row.

To have transient batch failures retried, return a Polly pipeline from `IEventStore<TOperations, TQuerySession>.ResiliencePipeline`. Make it a pipeline for the daemon rather than the one your sessions already retry through, or a batch's retries multiply with the sessions' own. The daemon only hands it failures it already judged transient, and an `AggregateException` from several identities failing at once is handed over as its first inner exception, so a `ShouldHandle` written against your driver's exceptions works as it is.
