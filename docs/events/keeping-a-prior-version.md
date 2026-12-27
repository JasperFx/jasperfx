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

The prior version has to be a lower version of an async projection that is registered on its own, or of a composite
projection as a whole. A member of a composite can't keep one by itself.

## Composite Projections

`KeepPriorVersion()` on a composite runs every member in both versions. The members can differ:

```csharp
composite.Version = 53;
composite.KeepPriorVersion(52, prior =>
{
    // New in version 53
    prior.Without<InvoiceSearch>();

    // The current code does not fit the documents of version 52
    prior.Replace<InvoiceDetails>(new InvoiceDetailsBefore53());

    // Not in version 53 any more
    prior.Add(new InvoiceNotes(), stageNumber: 2);
});
```

- There is one shard for each version, `Orders:V53:All` and `Orders:V52:All`. The members of a version run inside it and
  commit together, so one state and one handover of the side effects covers all of them.
- The prior version is a composite of its own, in `PriorProjections()`. Find a registration by name and version, and not
  by comparing the projection object.
- A member that was registered with a factory, such as `Add<T>()`, gets an object for each version. A member that was
  registered as an object is shared.

## Removing a Version

Nothing removes the documents and progression of a version by itself, and a deployment never does. `projections cleanup`
does that for one version, in every database, after it has shown what is there:

```bash
dotnet run -- projections cleanup Orders --version 52
```

`ProjectionVersionCleanup.For(store)` is the same in code: `PlanAsync()` changes nothing, and `ExecuteAsync()` removes what
the plan says. Both check whether the version is still in use, by the current registration, by the rollout state of the
version after it, by the applications that were seen in the last five minutes, and by recent progress in the database itself.
Every database is checked again right before its turn. A database with a problem does not stop the others, and a second run
does what is left.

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

## Without a Number

`KeepPriorVersion()` without a number keeps whichever version is being served, so the line never has to change:

```csharp
public TripProjection()
{
    Version = 3;
    KeepPriorVersion();
}
```

The event store looks the number up when it is built, and it is an ordinary `KeepPriorVersion(2)` after that:

| What is stored about version 3 | The prior version |
| --- | --- |
| `Held`, `Building` or `CaughtUp` | The one that is stored with it. |
| `Promoted` | None. This process serves version 3 and doesn't run another one. Unless a process of the same release still runs the prior version: then it is that one. |
| `Retired` | None. |
| Nothing | The version that was served last, from what is stored about earlier versions and the progress in at most eight databases. None if version 3 is the one that runs already, or if there is nothing. |

So the first release after version 3 was promoted reads version 3, and nobody has to remove anything. A process that restarts
by accident goes along with the others of its release, which it recognizes by `DaemonSettings.ReleaseName` or else by the
builds of the application and of the assemblies with the projection and its document. `StartAsync()`
refuses with a `ProjectionVersionNotServedException` when another version is still being built, or when it can't be told which
of two versions is complete. It refuses with an `InvalidOperationException` when the storage could not be reached. That is
final for the process, because its documents were configured without a prior version by then.

A composite projection has the same line. When its members changed, `UpToVersion()` says up to which version something was
different:

```csharp
composite.Version = 54;
composite.KeepPriorVersion();

// Version 54 does not have this member any more
composite.UpToVersion(53, prior => prior.Add<OrderCountProjection>());

// New in version 53
composite.UpToVersion(52, prior => prior.Without<CustomerTotalProjection>());
```

Each of them holds for that version and for every version before it, and is about the members of the version right after it.
They are applied from the newest to the oldest, whatever their order in the code. So one release fits an environment that
serves version 53 and one that still serves version 52. They work next to `KeepPriorVersion(53, prior => ...)` as well. An
`UpToVersion()` can go once no environment serves that version any more.

What two versions can't have apart, such as the table of a member that isn't an aggregation, is refused as soon as the
composite has `KeepPriorVersion()`, also where there is no prior version yet.

## For Event Store Authors

Two versions need two sets of documents, so a store has to opt in. A store that does not refuses a projection with
`KeepPriorVersion()` when it validates its configuration.

1. Override `CanKeepPriorVersions` on your `ProjectionGraph`, next to the `CanStoreRollouts` of
   [a store with rollouts](/events/projection-rollouts#for-event-store-authors).
2. Await `ProjectionGraph.FindPriorVersionsAsync()` when the store is built, before anything looks at the projections. This is
   for `KeepPriorVersion()` without a number, and reads nothing if there is no such projection. Call `SkipPriorVersions()`
   instead for a tool that has no database.
3. Implement `IEventStore<TOperations, TQuerySession>.OpenSession(database, tenantId, shardName)`, and bind the session to
   the documents of `shardName.Version`. Do the same for the batch you start for an `EventRange`, whose `ShardName` has the
   version too.
4. Let every other session use the documents of `PriorVersion`. `AsyncShardsPublishingType()` already returns the shards of
   that version.
5. Tear down only the documents and the progression of `Version` for a rebuild.
6. Return `ProjectionRollouts` from the event store. Await its `StartAsync()` before the first session and the first daemon,
   and use `ServedVersionOf()` for what a session reads. Dispose it with the store.
7. Store a `SideEffectRight` with the progress of a shard, and return it from
   `IEventDatabase.FetchProjectionPositionsAsync()`. Implement `IEventDatabase.TryMoveSideEffectsAsync()`: lock both rows,
   call `SideEffectMove.Apply()` and store the answer, in one transaction.
8. When `EventRange.Agent.SideEffects` is set, make the update of the progress of that agent's own shard fail unless the row
   has that `Epoch`. Do so for a first insert too. Make sure a node with an older version of the event store, which knows
   nothing of an epoch, can't update a row that has one.
9. Resetting the progress of a shard for a rebuild must keep the right when `HandsOverSideEffectsAsync()` says that it may
   have one, and raise the epoch.
10. For a composite, `ProjectionGraph.FindKeptDocument()` says which member writes a document in either version.
    `KeptDocument` has no current member when the new version dropped it, and no prior one when the member is new.
11. Implement `IProjectionVersionCleaner` on the event store to support `projections cleanup`. It finds and removes what one
    version has in one database, and leaves the decision whether that is allowed to `ProjectionVersionCleanup`. Call
    `RecordContentsAsync()` when the store starts, because a later release does not know the members that it dropped.
