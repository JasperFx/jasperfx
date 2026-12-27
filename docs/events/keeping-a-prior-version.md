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
| `--assert-deployable` | Fail when this build would refuse to start here, or when it goes [back to a version](#going-back) that is behind, see below. It changes nothing. |
| `--assert-not-waiting` | Fail when a new version in this build would have to wait for another one, see below. The build can be deployed. |

## Going Back {#going-back}

Version 3 can turn out to be wrong after it has taken over. Going back never does a side effect twice and never skips one:
version 2 processes what it missed without side effects, up to the position where version 3 stopped, and performs them from
there. What readers get depends on how far version 3 was:

| Version 3 is | To go back | What readers get |
| --- | --- | --- |
| `Building`, `CaughtUp` or `Promoted` | `projections abandon Trip` | Version 2, as before. It never stopped. |
| `Retired` | `projections abandon Trip --accept-behind`, and start the applications again | An application that is running still reads version 3. One that starts reads version 2, with old documents until that has caught up. |
| Any of these | Deploy the release from before version 3 again | Version 2, with old documents only if version 3 was `Retired`. |

- Without `--accept-behind` (`AbandonAsync(name, version, acceptBehind: true)`), giving up a `Retired` version is refused, and
  the message says how far version 2 is behind. It is refused either way when version 2 isn't there any more.
- A process decides which version it serves when it starts, so it keeps that one up to date for as long as it runs.
- A release that has version 2 alone doesn't have to give anything up. As soon as no application has version 3 any more, that
  is `Building` again: when it comes back it catches up first, and version 2 is served until then. The release that comes
  back needs `KeepPriorVersion()` for that.
- `projections rollouts --assert-deployable` fails for such a release when version 3 was `Retired`, and says how far version 2
  is behind. The release would start, so this is the only warning beforehand. With `--accept-behind` it passes, unless version 2
  is no longer there. `ProjectionRollouts.FindVersionsBehindAsync()` gives the same answer.
- What version 3 has built stays. To build it again with corrected code, raise `Version` to 4, next to version 2.

## Which Version Is Served

The same code goes to environments that may be a few releases apart, so the number in `KeepPriorVersion()` is an expectation.
`ProjectionRollouts.StartAsync()` compares it with the state that is stored, or with the progress in a few databases when
nothing is stored yet, and settles for the rest of the life of the process which version it serves (`ServedVersionOf()`).

- A prior version that is replaced already does not run, nor does one that would have to be built from nothing in a store that
  has events. The new version is served then.
- `ProjectionVersionNotServedException` stops an application that would serve something incomplete: another version than the
  prior one is served here, or `KeepPriorVersion()` was removed too early. The message says which version to keep. `ProjectionRollouts.FindConflictsAsync()` gives the same answer beforehand.

When the storage of the state can't be reached, a store that keeps a prior version does not start.

## Going On Without a Tenant {#going-on-without-a-tenant}

Version 3 takes over when it has caught up for every tenant in every database. With many tenants there may always be one that
doesn't get there, for example because an event of that tenant makes the new code fail. `projections rollouts` names the
shards that are in the way, such as `Trip:V3:All:acme (1200 behind, not running)`, with the database they are in.

If that can't wait until it is fixed, somebody can decide to go on without:

```bash
projections exempt Trip --version 3 --tenant acme
projections exempt Trip --version 3 --database trips-7
```

From code that is `ProjectionRollouts.ExemptAsync()`. It only takes the tenant out of the count:

| | What readers of the tenant get | Who performs its side effects |
| --- | --- | --- |
| As long as version 2 is served | Version 2, up to date | Version 2, until version 3 has caught up for the tenant |
| A release that serves version 3 | **What version 3 has built so far**, which can be incomplete or nothing | Nobody, until version 3 is past the position where version 2 stopped. It goes on from there, so none is skipped or done twice |

The exemption of a tenant ends by itself when version 3 has caught up for it. Until then `projections rollouts` lists it with
how far it is behind, and an application that serves version 3 logs a warning when it starts. `--undo` takes it back.
A tenant can only be exempt if the projection has a shard for each tenant.

## Another Version While One Is Being Built {#another-version-while-one-is-being-built}

A release can have something in it that can't wait, while a version is still being built. So a release with version 4 starts
while version 3 is on its way, with `KeepPriorVersion(3)`, `KeepPriorVersion(2)` or no number:

- It serves version 2 and keeps that up to date, as the release with version 3 did.
- Version 4 is `Held`. Its `WaitsForVersion` is 3, and nothing of it runs. `ReleaseAsync()` refuses to release it.
- Version 3 is `Building` with `IsPaused` as soon as no running application has it. What was built of it stays. If it had
  caught up in some databases, it has to do so again when it comes back, because nothing keeps it up to date.

There are two ways on from there. Deploy the release with version 3 again: it goes on where it was, and a later deployment
of version 4 is built next to version 3. Or give version 3 up with `projections abandon Trip --version 3`: version 4 starts by
itself, next to version 2. Neither happens by accident.

A deployment pipeline that would rather let version 3 finish first asks `projections rollouts --assert-not-waiting` before it
deploys. A release with version 4 that has no `KeepPriorVersion()` at all still doesn't start, because it would serve
something incomplete.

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
| `Building` or `CaughtUp` | The one that is stored with it. |
| `Promoted` | None. This process serves version 3 and doesn't run another one. Unless a process of the same release still runs the prior version: then it is that one. |
| `Retired` | None. |
| Nothing, or `Held` | The version that is served while the version before it is being built. Otherwise the version that was served last, from what is stored about earlier versions and the progress in at most eight databases. None if version 3 is the one that runs already, or if there is nothing. |

So the first release after version 3 was promoted reads version 3, and nobody has to remove anything. A process that restarts
by accident goes along with the others of its release, which it recognizes by `DaemonSettings.ReleaseName` or else by the
builds of the application and of the assemblies with the projection and its document. `StartAsync()`
refuses with a `ProjectionVersionNotServedException` when it can't be told which of two versions is complete. It refuses with
an `InvalidOperationException` when the storage could not be reached. That is
final for the process, because its documents were configured without a prior version by then.

## For Event Store Authors

Two versions need two sets of documents, so a store has to opt in. A store that does not refuses a projection with
`KeepPriorVersion()` when it validates its configuration.

1. Override `CanKeepPriorVersions` on your `ProjectionGraph`, next to the `CanStoreRollouts` of
   [a store with rollouts](/events/projection-rollouts#for-event-store-authors).
2. Await `ProjectionGraph.FindPriorVersionsAsync()` when the store is built, before anything looks at the projections. This is
   for `KeepPriorVersion()` without a number, and for a number of a version that is still being built. It reads nothing if
   there is no such projection. Call `SkipPriorVersions()`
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
