# Projection Switchovers

A rebuild empties a projection's tables and fills them again. Until it is done, queries find too little. On a large event store that can take hours.

A switchover builds the projection a second time, in a **copy** of its tables beside the live ones. The live tables stay up to date meanwhile, and every query reads them. When the copy has caught up, the two trade places in one short step. The old tables stay until you drop them, so you can go back.

Use it when a projection's code changed in a way that old and new documents can both be read by, and the documents that are already there have to be built again. For example a new property that is filled from events, or a corrected `Apply` method.

It needs an event store that supports it (`IEventStore.SupportsProjectionSwitchovers`), and the feature turned on there. The store creates tables of its own for it and is asked for switchovers on a timer, so it is off by default.

## Step by step

1. **Deploy the new code** and wait until every node runs it. The live projection goes on with the new code from where it was. Its old documents are still the old ones.
2. **Start the switchover.** The nodes that run the projection build the copy from the first event, beside the live projection.
3. **Wait until it is ready.** It then follows the live projection, a few events behind.
4. **Switch.** The nodes hold the live projection, let the copy catch up to exactly the same position, and exchange the tables in one transaction.
5. **Drop the old tables** when you are sure, or go back to them.

From code, through `IEventStore.ProjectionSwitchovers()`:

```cs
var switchovers = eventStore.ProjectionSwitchovers();

await switchovers.StartAsync("Trip");

foreach (var status in await switchovers.ReadStatusAsync("Trip"))
{
    Console.WriteLine($"{status.Database}: {status.State}, ready: {status.Ready}");
    foreach (var problem in status.NotReady) Console.WriteLine(problem);
}

await switchovers.SwitchAsync("Trip");
await switchovers.DropRetiredAsync("Trip");
```

Every call works from any process that has the event store, with or without a running daemon. It writes a record into the database, and the nodes that run the projection do the work. A call without a database identifier goes through every database of the store, one after the other, and returns a result for each.

### From the command line

`projections switchover` does the same, with one action in a call:

```bash
dotnet run -- projections switchover Trip --start
dotnet run -- projections switchover Trip --status
dotnet run -- projections switchover Trip --switch
dotnet run -- projections switchover Trip --drop-old
```

| Flag | What it does | In code |
|---|---|---|
| `--start` | Starts building the copy | `StartAsync()` |
| `--status` | Shows where the switchover is, or every switchover when no projection is named | `ReadStatusAsync()` |
| `--switch` | Switches now, and waits for the outcome | `SwitchAsync()` |
| `--back` | Goes back to the old tables, and waits for the outcome | `SwitchBackAsync()` |
| `--when-ready` | The nodes switch by themselves as soon as the copy is ready. With `--start`, or by itself later | `SetSwitchModeAsync()` |
| `--hold` | The switch waits for `--switch`. With `--start`, or by itself later | `SetSwitchModeAsync()` |
| `--until <time>` | With `--when-ready`, with `--start` or by itself: the nodes switch by themselves only until then | `SwitchoverOptions.WhenReadyUntil`, `SetSwitchModeAsync(until:)` |
| `--caller <name>` | Who asks, for the status. With any action that changes something | `caller:`, `SwitchoverOptions.Caller` |
| `--compare` | Compares the documents of the copy with the live ones | `CompareDocumentsAsync()` |
| `--accept` | Goes on with the code of this build | `AcceptDefinitionAsync()` |
| `--abandon` | Gives up, and drops the copy. Asks first | `AbandonAsync()` |
| `--drop-old` | Drops the old tables after a switch. Asks first | `DropRetiredAsync()` |
| `--remove-protection` | Before you go back to an [older version](#nodes-on-an-older-version). Takes no projection. Asks first | `RemoveProtectionAsync()` |

- `--database` names one database, `--version` one version of the projection, and `--store` one event store. `--tenant` is refused, because the tenants of a database are switched together.
- `--status` also says for each database whether it is protected from older nodes (`ReadProtectionAsync()`).
- `--until` takes a time with its offset, such as `2027-01-04T06:00-06:00`. Without the offset it is the time zone of the machine that runs the command.
- `--yes` skips the question of `--abandon`, `--drop-old` and `--remove-protection`. A script needs it.
- `--json <file>` writes the status or the results to a file. The file has an empty array when the call was refused before it got to a database, for example because no projection has that name.
- The exit code is not 0 when anything was refused in any of the databases, so a script can stop there.
- The limits below are set in code only.

The command only writes the request and waits. When you stop it, the nodes go on.

## Who switches

By default the copy waits until a person switches (`ProjectionSwitchMode.Held`). **Until then every event is processed twice**, once for the live tables and once for the copy. That is the price of choosing the moment, so don't leave a finished copy waiting for weeks. The status has `ReadySince`.

With `WhenReady` the nodes switch by themselves as soon as the copy is ready:

```cs
await switchovers.StartAsync("Trip", new SwitchoverOptions { SwitchMode = ProjectionSwitchMode.WhenReady });
```

Use it when no person has to look at the result first, for example in a test environment or when many databases are switched. It still waits for a person when there is something to decide: the copy skipped events, or it has documents that the live tables don't have. After a switch that was refused it waits a minute before the next try. `SetSwitchModeAsync()` changes it later.

### Only until a certain time

To let the nodes switch during a quiet night, but not in the morning when people work, give the switch by itself an end:

```cs
await switchovers.SetSwitchModeAsync("Trip", ProjectionSwitchMode.WhenReady,
    until: new DateTimeOffset(2027, 1, 4, 6, 0, 0, TimeSpan.FromHours(-6)));
```

Or in one step with the start:

```cs
await switchovers.StartAsync("Trip", new SwitchoverOptions
{
    SwitchMode = ProjectionSwitchMode.WhenReady,
    WhenReadyUntil = new DateTimeOffset(2027, 1, 4, 6, 0, 0, TimeSpan.FromHours(-6))
});
```

```bash
dotnet run -- projections switchover Trip --start --when-ready --until 2027-01-04T06:00-06:00
dotnet run -- projections switchover Trip --when-ready --until 2027-01-04T06:00-06:00
```

The time is compared with the database's clock, not with the clock of the machine, right before a node begins the switch. A switch that starts in the last moment before the time can still go ahead. After it the nodes set the mode back to `Held`, and the status still shows the time, so you can see why nothing happened. A switch that began before the time goes on. A time that has passed already is refused with `deadline-passed`, and only `WhenReady` takes a time.

### Changing it during a switch

`SetSwitchModeAsync()` doesn't stop a switch that is under way, and `--hold` doesn't either. The new mode is for the next switch, for example going back. To stop a switch that waits too long, let it run out of time (`CatchUpTimeout`).

### Who did what

The status says who started the switchover (`StartedBy`), who set the mode last and when (`SwitchModeSetBy`, `SwitchModeSetAt`), and who asked for the last switch (`SwitchedBy`, and `RequestedBy` in `LastAttempt`). Give a name with `SwitchoverOptions.Caller`, with `caller:` on `SwitchAsync()`, `SwitchBackAsync()` and `SetSwitchModeAsync()`, or with `--caller`. Without one it is the machine and the process. When the nodes switch by themselves, `SwitchedBy` is the node that began it.

## Side effects

A switchover neither repeats a side effect nor leaves one out. Side effects are everything a projection does beside its own documents: messages it publishes, events it raises and other documents it stores in `RaiseSideEffects()`, and async listeners of the store.

- **While the copy is built and follows**, only the live projection has side effects. The copy has none.
- **During the switch** both stand still at the same position. Everything up to there has had its side effects.
- **After the switch** the projection goes on with the next event, and has side effects again.
- **When a switch is refused** or fails, the live projection goes on from where it stopped. Nothing is skipped or repeated.
- **When a node crashes**, at any point of this, the next node goes on from the stored position. A switch that had not been committed didn't happen.
- **Going back** works the same way. The old tables catch up without side effects.

The switch is safe because of the position. The live projection moves it in the same transaction as the documents and the events it raises, and the switch only happens when the copy is at exactly that position. So the first event after the switch is always the first one that hasn't had its side effects. Messages are as reliable as the outbox they go through, as without a switchover.

Events that the projection raised are ordinary events in the stream. The copy applies them like any other, and doesn't raise them again.

::: warning
A side effect that is new in the new code is never raised for history. The copy applies the old events without side effects, and the live projection has them only for events that it processes with the new code. If the past needs them too, raise them yourself.
:::

## How long the projection stands still

During a switch the projection's documents don't change, and queries go on reading the live tables. Nothing else stops: events are appended as usual, and other projections run. The exchange itself takes a short exclusive lock on the projection's tables.

Usually it takes a few seconds: until every node has seen the request (up to 2 seconds), the copy has caught up, and the tables are exchanged. A switch that finds no long-running query and no lock in its way doesn't wait for any of the limits below.

With the default limits the **longest pause is about 94 seconds**, plus the start of the projection's shards. When a limit is reached the switch is given up, nothing has changed, and the live projection goes on.

| | At most |
|---|---|
| The copy catches up (`CatchUpTimeout`) | 30 seconds |
| The store switches (`SwitchTimeout`) | 60 seconds |
| The nodes notice the request, and its end | 2 seconds each |

## Settings of a switchover

These are on `SwitchoverOptions`, which `StartAsync()` takes.

| Setting | Default | What it does |
|---|---|---|
| `SwitchMode` | `Held` | Who switches, see above |
| `Caller` | the machine and process | Who starts the switchover, for the status |
| `WhenReadyUntil` | none | With `WhenReady`: the nodes switch by themselves only until then, see [Only until a certain time](#only-until-a-certain-time) |
| `MaxGap` | 1,000 | The most **events** (not seconds) a shard of the copy may be behind when a switch begins |
| `CatchUpTimeout` | 30 seconds | How long the live projection may be held until the copy has caught up |
| `SwitchTimeout` | 60 seconds | How long the store's part of the switch may take after that |
| `CompareDocumentsAge` | 1 hour | The documents are compared again before a switch when the last comparison is older |
| `CompareDocumentsTimeout` | 10 minutes | How long one comparison may take |

- **`MaxGap`**: raise it when the copy is never ready because events arrive faster than it gets close, and give it a longer `CatchUpTimeout` with it. A larger gap means a longer pause. Lower it when the pause has to be short.
- **`CatchUpTimeout`**: raise it when switches are refused with `not-caught-up`. Lower it when the projection may not stand still that long.
- **`SwitchTimeout`**: the store waits for older transactions for at most half of it, and for locks until three quarters of it are gone. Raise it when a switch is refused because of either (`old-snapshot` or `lock-timeout`) and you can't avoid the long transaction. Lower it for a shorter worst case; every part gets shorter with it.
- **`CompareDocumentsAge`**: the comparison reads the ids of whole tables. Raise it when that is too much work and nothing deletes documents by itself. It never runs while the projection is held.
- **`CompareDocumentsTimeout`**: raise it for very large tables. A comparison that isn't done in time is a notice and stops nothing.

## Settings of the daemon

`DaemonSettings.MaxDatabasesBuildingSwitchovers` is **4** by default. With many databases, for example one for each tenant, this is in how many of them one node builds copies at the same time. The others wait their turn. Only the building is limited. Copies that have caught up and switches are not.

Choose it by what the database server can take. Each copy being built reads all events of its database and writes documents as fast as it can, beside the normal work:

- **All databases on one server**: start with the default or less, look at the server's load while a few are building, and raise it from there. More nodes multiply it: 3 nodes with 4 each are 12 databases on the same server.
- **Every database on its own server**: raise it. The node's own processor and memory are the limit then.
- **The live projections fall behind** while copies are built: lower it.

`DaemonSettings.SwitchoverPolling` says how often a daemon asks each database for switchovers: every 30 seconds while there is none (`Idle`), every 2 seconds while there is one (`Active`), and every 250 milliseconds during a switch (`Switching`). Raise `Idle` when a node has thousands of databases. A longer `Active` makes the pause of a switch longer by the same time. `Report` (5 seconds) is how often a node says that it still runs its part of a copy, and three times as long is how soon another node takes it for gone. `FirstRetry` (5 seconds) and `LongestRetry` (5 minutes) are the waits after a copy failed. There is seldom a reason to change these.

## When a switch is refused

A copy that isn't ready, and a switch that is refused, say why. Each reason has a `Code` for scripts, a `Message` for people, and the shard and tenant it is about. The live projection is never harmed by it.

| Code | What to do |
|---|---|
| `behind` | Usually wait. After five minutes the message says how far behind the copy was then, and whether it is catching up. If it isn't, and the live shard is far behind the last event itself, there is no time to spare for the copy: wait for a quieter time, or run the projection on a node with more room The status has the same in `IsCatchingUp`, `EarlierGap` and `LiveGap` for each shard |
| `not-reported`, `copy-not-running` | Usually wait. If it stays, look at the reported problem and at the nodes. A copy that failed only a moment ago can still look ready, and the switch is given up then |
| `parked-identities` | [Parked identities](/events/parked-identities) have to be replayed or discarded first. Their events have had no side effects yet, and the copy has them already. The copy is ready again by itself after the last one |
| `definition-differs` | A node runs other code than the one the copy was started with. Finish the deployment. If you changed the code since then, abandon the switchover and start a new one |
| `skipped-events` | The copy skipped events that failed. Only `WhenReady` waits for you here. Look at the dead letters under the name `Trip~copy`, and switch by hand if they don't matter |
| `documents-only-in-copy` | Something other than the projection deleted documents. They come back with the switch, see [below](#what-gets-lost). Only `WhenReady` waits for you here |
| `not-caught-up`, `timed-out` | The copy or a node took too long. Try again at a quieter time, or raise the limits |

After a change of the code that makes no difference to the documents, `AcceptDefinitionAsync()` tells a waiting copy to go on with the code of the process that calls it. It is your word that both build the same documents. It can't be used when a member of a composite was added, removed or got another version.

## Going back

```cs
await switchovers.SwitchBackAsync("Trip");
```

The old tables first catch up with everything since the switch, without side effects, and then the nodes switch by themselves. That can take long when the switch was long ago. If the call is cancelled, the nodes go on. `AbandonAsync()` stops it and keeps the old tables.

- The code that is deployed **now** does the catching up. Nothing goes back to old code by itself.
- So the code has to be able to read the old documents. If it isn't, going back fails, the live tables go on as they are, and the way out is to correct the code and build a new copy.
- Documents that no event has changed since the switch are as they were before it.
- After `DropRetiredAsync()` there is no going back.

## Giving up

`AbandonAsync()` ends the switchover and drops the copy. The live projection isn't touched. Do this before you rebuild or rewind the projection in the usual way, which is refused during a switchover.

## Composites

A composite projection is copied and switched as a whole, with the tables of all of its members in one transaction. Start it with the composite's name. A member can't be copied by itself.

A member that opens sessions by itself, from a document store it got in its constructor, would read the live tables while the copy is built. Use the session that the projection is given. The store refuses a switchover where it can see this (`own-sessions`), and it can't see what hides behind a factory or a service of your own.

Two kinds are refused (`unsupported-projection`):

- **A composite inside a composite.** Rebuild the outer one the normal way, or add the projections of the inner one directly to the outer one, which takes one normal rebuild.
- **A composite with `KeepUnchangedMembers`,** because a switchover builds the documents of every member. Turn the option off for this deployment, start the switchover, and turn it on again after the switch. To switch back later, turn it off again first. In a composite with more than one stage the option has no effect, so there is nothing to turn off.

Every member stores its own progress, at the position of the composite. In a database where the composite was once rewound, or began at a later event, a member's progress can have stayed behind. The switch sets it right and says so (`member-positions-set`). There is nothing to do about it.

## Building by identity

When the projection is [rebuilt by identity](/events/rebuilding-by-identity) (`Options.RebuildStrategy = RebuildStrategy.ByIdentity`), its copy is built that way too: one document at a time with all of its events, up to where the live projection was when the copy began. After that the copy follows event by event like any other. A crash or a deployment doesn't start it over.

The status shows how many identities are done. The copy's position stays at 0 until the last one is, so don't read it as progress here.

An identity that fails stops the copy until it can be built, because a copy can't park. Where a rebuild in place falls back to the sequence, for example in a composite or with several shards, the copy does so as well.

## What gets lost

The copy has what the projection makes of the events, and nothing else:

- **Documents that your application changed itself** are as the events make them after the switch.
- **Documents that it deleted itself** come back. The store compares the ids of both sets of documents once when the copy is ready, and reports the difference (`documents-only-in-copy`). `CompareDocumentsAsync()` does it at any time.

If the application writes to a projection's documents directly, don't use a switchover for it.

## Nodes on an older version

A node on a version of the event store from before switchovers, or with the feature turned off, doesn't know that there is one. It can't damage anything, but it can hold things up:

| When | What happens |
|---|---|
| The copy is built | The old node goes on as before, side effects included. A shard that runs there has no copy, so the switchover isn't ready and says `not-reported` with the name of the shard |
| A shard moves to the old node during a switch | The switch is refused, or runs out of time, and the projection goes on |
| After the first switch | The database refuses the old node's writes to this projection, because it can't know which tables are live. Nothing of the refused batch is stored and none of its side effects happen. The shard fails there with an error, and stands still until a node with the feature on runs it |
| Somebody rebuilds the projection on an old node | Before a switch the live tables are rebuilt, and the switchover is ready again when they have caught up. After a switch the rebuild is refused like any other write |

So get every node onto the same version, with the feature on, before you start.

### Going back to an older version

After a switch the projection would stand still on an older version, or with the feature turned off. That is still so after you went back to the old tables or dropped them. Remove the protection first, with the version that still has the feature on:

1. Finish or abandon every switchover, and drop the old tables with `--drop-old`.
2. Run `projections switchover --remove-protection`. A database in which a projection still has a switchover or its old tables is refused, with the name of the projection.
3. Deploy the older version, or turn the feature off.
4. When you use switchovers again later, first stop every node on an older version, or with the feature turned off. Without the protection a switch can go through beside such a node, because it can't notice all of them. In Marten that is a node whose daemon runs with `DaemonMode.Solo`.

```cs
foreach (var database in await eventStore.ProjectionSwitchovers().RemoveProtectionAsync())
{
    foreach (var problem in database.Problems) Console.WriteLine($"{database.Database}: {problem}");
}
```

The next switch turns the protection on again. Don't remove it for any other reason: it is what stops a node that missed a switch from writing old documents into the new tables. `IsProtected` is null for an event store that has no such protection.

## Good to know

- **Finish a rolling deployment first.** Nothing refuses a node with old code that starts after the switch. It would write old documents into the new tables, as in any deployment.
- **A copy costs** its own disk space, and as much work as a rebuild while it is built. The old tables take up their space until you drop them.
- **It works per database.** Each database is switched on its own, with all of its tenants together.
- **A tenant that was removed** doesn't hold up a switch.
- **The copy handles failing events** with `Errors`, like the running projection, and not with `RebuildErrors`. It never parks an identity: where the projection would park, the copy pauses.
- **Metrics and logs** of the copy have its own name, `Trip~copy`. Lists of a store's progress leave it out.

## For event store authors

A store supports this with four things:

1. Return true from `IEventStore.SupportsProjectionSwitchovers` once the application turned the feature on.
2. Implement `IProjectionCopyStorage`: one record for each projection version that has a switchover, a small row for each shard, and `SwitchAsync()` as a single transaction. The comments on the interface say what each member has to guarantee. Return it from `IEventStore.ProjectionCopyStorageFor()`.
3. Return a store from `StoreForCopy()` whose batches, sessions and projection storage use the tables that are not live. Everything else is the live store's.
4. Leave rows whose shard name `IsCopy` out of `IEventDatabase.AllProjectionProgress()`, and return them from `FetchProjectionPositionsAsync("Trip~copy")`.

`RemoveProtectionAsync()` and `ProjectionCopySnapshot.IsProtected` are for a store that refuses the writes of nodes that don't know of switchovers. Without that, leave both out.

When `RewindSubscriptionProgressAsync()` sets the position of a composite's copy, it has to set the rows of the copy's members too. The daemon calls it for a projection that starts at a later event.

What the store finds out before the commit of a switch and a person should know goes into the record with `ProjectionSwitchRequest.CompletedWith()`.

A batch also has to be refused when its `EventRange.StorageGeneration` is lower than the one stored with the shard. That is what stops a node that missed a switch.

`ProjectionCopyStorageCompliance` checks the storage without a daemon, and `ProjectionSwitchoverCompliance` the whole of it with one. Set `SupportsProjectionSwitchovers` on the fixture to run them. A store without any of this keeps working unchanged.
