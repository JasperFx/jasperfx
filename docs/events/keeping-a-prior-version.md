# Keeping a Prior Version of a Projection

A new version of an async aggregate projection processes all events again, into documents of its own. Until it has caught
up, readers need the version before it. `KeepPriorVersion()` runs both versions from one registration, so one deployment is
enough:

```csharp
public TripProjection()
{
    Version = 3;

    // Version 2 stays the one that is served, until a later deployment removes this line
    KeepPriorVersion(2);
}
```

- The same projection object runs both versions, each with its own shards and progression: `Trip:V3:All` and `Trip:V2:All`.
  Only version 3 processes history again. Version 2 goes on where it was, with the current code.
- One of the two versions performs the side effects at any time. That starts out as version 2, and goes over to version 3
  by itself once version 3 has caught up, see below.
- A rebuild rebuilds version 3. Version 2 keeps running.
- The projection lag health check looks at version 2, because that is what everybody reads.

The prior version has to be a lower version of an async projection that is registered on its own. A member of a composite
projection can't keep one yet.

## Side Effects

Only one of the two versions raises events and publishes messages. Which one is stored with the progress of both, for each
shard (so for each tenant, when tenants have shards of their own):

- Version 2 has the side effects while version 3 is being built. Version 3 is silent, and stays behind version 2.
- When version 3 has caught up in every database of the store, the side effects go over to it. Version 2 keeps running, so
  it can still be served, and is the silent one from then on. That is before the deployment that removes version 2.
- When version 3 gets stuck after that, for longer than `VersionTakeoverTime` (30 seconds), version 2 takes them back. The
  same happens when version 3 is rebuilt or given up, and when the previous deployment, the one without version 3, comes back.

The silent version never gets past the one that has the side effects. That is what makes the hand-over exact: everything up
to the position where it happens was done by the one, and everything after it is done by the other. The update of the
progress repeats the *epoch* of the hand-over the agent knows about, so a node that missed it can't commit another page.
It means that version 2 is a moment behind version 3 after the hand-over, instead of the other way around.

The guarantee is that of the event store for one version: a side effect is stored in the transaction that stores the
progress. It covers what is part of that transaction, such as raised events and messages that go through a transactional
outbox.

## The State of a Version

A version that keeps a prior one has a state for the whole store, in the same record that
[releases a version](/events/projection-rollouts):

| State | Meaning |
| --- | --- |
| `Held` | It waits for a release, or was given up. Nothing of it runs. Version 2 is not affected. |
| `Building` | It processes history. |
| `CaughtUp` | It has caught up in every database, and the side effects are going over. |
| `Promoted` | It has the side effects everywhere. |
| `Retired` | No running application registers version 2 anymore, or it was never needed here. |

The node that runs the agents of a database compares the two versions there and reports it. Everybody else reads that one
record, so neither starting up nor looking at the state depends on the number of databases.

`ProjectionRollouts.AbandonAsync("Trip")` gives a version up: it goes back to `Held`, and version 2 takes the side effects
back if version 3 had them already. Once version 2 is past everything that version 3 has done, nothing in its progress tells
that there ever was a hand-over. That matters for a previous deployment with a version of the event store that knows nothing
about it.

From the command line, `projections abandon Trip` does the same. `projections rollouts` lists the versions with their state
and how much they are behind, and the databases and tenants they wait for. For a deployment pipeline it has:

| Option | |
| --- | --- |
| `--json` | Write everything as JSON to the standard output. Errors go to the standard error. |
| `--assert-promoted` | Fail as long as a new version is not `Promoted`. This tells when `KeepPriorVersion()` can be removed. |
| `--assert-deployable` | Fail when this build would refuse to start here, see below. It changes nothing. |

## Which Version Is Served

The same code goes to environments that may be a few releases apart, so the number in `KeepPriorVersion()` is an expectation.
`ProjectionRollouts.StartAsync()` compares it with the state that is stored, or with the progress in a few databases when
nothing is stored yet, and settles for the rest of the life of the process which version it serves (`ServedVersionOf()`).

- A prior version that is replaced already does not run, nor does one that would have to be built from nothing in a store that
  has events. The new version is served then.
- `ProjectionVersionNotServedException` stops an application that would serve something incomplete: another version than the
  prior one is served here, a newer version is still being built, or `KeepPriorVersion()` was removed too early. The message
  says which version to keep. `ProjectionRollouts.FindConflictsAsync()` gives the same answer beforehand.

When the storage of the state can't be reached, a store that keeps a prior version does not start.

## Building Without Getting in the Way

Building version 3 means loading and storing the whole history, on the same database servers that serve version 2. Two
limits keep that in hand:

```csharp
// At most 2 shards per database build a new version at the same time...
settings.MaxConcurrentSideEffectGateWarmupsPerDatabase = 2;

// ...and at most 8 on all databases of one database server, over all nodes together
settings.MaxConcurrentBuildsPerDatabaseServer = 8;
```

Neither is set by default. A shard that waits for its turn is started and has its agent, but loads nothing. It waits
again after every page when the limit was lowered in the meantime. The first limit is the one that already applied to a
version that catches up behind the [blue/green side effect gate](/events/); both ways of building share it.

Version 2 is never limited by either. Where loading events or writing batches is throttled, a version that is being built
can only use a part of the slots, and the rest stays free for what is served. All builds on a node together also use at
most half of the connections in the pool of a database, for everything they do there. With a pool of 3 that is one
connection, which leaves two for version 2 and for the rest of the application.

The limits can be changed while the application runs, with the build that runs or any other of the same store:

```bash
dotnet run -- projections limits                                   # what is set
dotnet run -- projections limits --per-server 16 --per-database 4
dotnet run -- projections limits --per-server 0                    # no limit
dotnet run -- projections limits --reset                           # back to the configuration
```

The nodes that build something follow within ten seconds or so. What was set this way is stored for the whole store and
wins from the configuration until `--reset`.

The nodes divide the slots of a server among themselves. Each gets an equal share, and what one doesn't use goes to the
others. A node that disappears frees its slots after 30 seconds. When that record can't be reached, what is building goes
on, and what waits keeps waiting.

## Watching the Build

Each node publishes two gauges on the meter of the event store, prefixed with its name (`marten` for Marten):

| Metric | Unit | Meaning |
| --- | --- | --- |
| `{store}.projection.build.events_behind` | `{event}` | What the new versions on this node still have to process, over all of their shards |
| `{store}.projection.build.shards` | `{shard}` | How many shards of the new versions on this node are behind, including the ones that wait for a slot |

They are tagged with `projection` and `version`, and with nothing else: a series for each tenant or database would be too
many. Sum them over the nodes to see how much work is left, or to scale on it. A shard that no node runs is in neither;
the host that distributes the agents knows about those.

## For Event Store Authors

Two versions need two sets of documents, so a store has to opt in. A store that does not refuses a projection with
`KeepPriorVersion()` when it validates its configuration.

1. Override `CanKeepPriorVersions` on your `ProjectionGraph`, next to the `CanStoreRollouts` of
   [a store with rollouts](/events/projection-rollouts#for-event-store-authors).
2. Implement `IEventStore<TOperations, TQuerySession>.OpenSession(database, tenantId, shardName)`, and bind the session to
   the documents of `shardName.Version`. Do the same for the batch you start for an `EventRange`, whose `ShardName` has the
   version too.
3. Let every other session use the documents of `PriorVersion`. `AsyncShardsPublishingType()` already returns the shards of
   that version.
4. Tear down only the documents and the progression of `Version` for a rebuild.
5. Return `ProjectionRollouts` from the event store. Await its `StartAsync()` before the first session and the first daemon,
   and use `ServedVersionOf()` for what a session reads. Dispose it with the store.
6. Store a `SideEffectRight` with the progress of a shard, and return it from
   `IEventDatabase.FetchProjectionPositionsAsync()`. Implement `IEventDatabase.TryMoveSideEffectsAsync()`: lock both rows,
   call `SideEffectMove.Apply()` and store the answer, in one transaction.
7. When `EventRange.Agent.SideEffects` is set, make the update of the progress of that agent's own shard fail unless the row
   has that `Epoch`. Do so for a first insert too. Make sure a node with an older version of the event store, which knows
   nothing of an epoch, can't update a row that has one.
8. Resetting the progress of a shard for a rebuild must keep the right when `HandsOverSideEffectsAsync()` says that it may
   have one, and raise the epoch.
9. To make the limit per database server hold for all nodes together, and to let it be changed at runtime, implement
   `IProjectionBuildSlotStorage` and return it from `IEventStore.ProjectionBuildSlots`. Answer a claim with
   `ProjectionBuildGrant.SlotsFor()`, one at a time per server, by the clock of the database. Like the state of a version
   it lives in one database. Without it, the limit is for each node on its own. Return `DatabaseDescriptor.ServerKey` from
   `IEventDatabase.ServerKey`, so that two servers on one host each have their own limit.
10. Return the size of the connection pool from `IEventDatabase.MaxConnections`. Without it a build isn't held back when the
    pool is small.
