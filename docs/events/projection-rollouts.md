# Releasing a Projection Version

A new version of an async projection starts building as soon as the application that registers it starts. On a large event store that is a lot of work, and it begins at the moment of the deployment, whether that suits you or not.

`StartWhenReleased()` separates the two. The version is registered and deployed, but it doesn't run until somebody releases it:

```cs
public partial class TripProjection : SingleStreamProjection<Trip, Guid>
{
    public TripProjection()
    {
        Version = 2;
        Options.StartWhenReleased();
    }

    // Apply methods as usual
}
```

It works for single-stream, multi-stream, event and composite projections, and for subscriptions. On a composite, set it on the composite itself: its members run inside it. A projection that runs inline can't wait, so that combination fails when the store is built.

## While it is held

A held version costs nothing: no agents, no event loading, no writes. It isn't started by the daemon's own distribution, by `StartAllAsync()`, by name, or by a host that distributes the agents itself, such as Wolverine. Starting it by name, rebuilding it or rewinding it is refused with a `ShardStartException` whose `Reason` is `Held`, and `projections run` and `projections rebuild` skip it with a message.

Waiting until every projection has caught up doesn't wait for a held version. Waiting for that projection by name does, and runs into its timeout.

## Releasing it

From the command line:

```bash
dotnet run -- projections release Trip --version 2
```

or from code, through `IEventStore.ProjectionRollouts`:

```cs
await eventStore.ProjectionRollouts.ReleaseAsync("Trip", 2);
```

- **A running application picks it up** at its next distribution of agents, without a restart.
- **It's for the whole store.** One release is stored once, and covers every database and every tenant, including those added later.
- **It lasts.** The release is stored in the database and survives restarts, rebuilds and data resets.
- **It's safe to repeat.** Releasing a version that isn't held changes nothing and succeeds, so a schedule can call it every night. `ReleaseAsync()` returns true only for the call that made the difference.
- **Without a version**, it releases whichever version the application registers.

A name or a version the application doesn't register is an error, since that release could never have an effect. Run the command with the build that contains the new version.

To see what is held:

```bash
dotnet run -- projections rollouts
```

`ProjectionRollouts.AllAsync()` returns the same list, with the state of each version and since when it has it. For a version that [keeps the prior one](/events/keeping-a-prior-version) it also has the databases it still waits for.

## Good to know

- **It goes together with `KeepPriorVersion()`.** Only the new version waits then, and the [prior version](/events/keeping-a-prior-version) goes on.
- **Replacing a held version is free.** Deploy version 3 while version 2 is still held, and version 2 is simply gone. Nothing was stored for it, and nothing has to be cleaned up.
- **A version that already runs is not stopped.** Adding `StartWhenReleased()` to a version that already has progress has no effect: it counts as released. Every database is checked for that progress, so a version that ran in only some of them counts too. While a database can't be read, the version stays held and that database is asked again. Only a version that never started can be held.
- **A manually built daemon doesn't look for releases while it runs.** The hosted daemon does so continuously. A daemon you build yourself, and `projections run`, look when they start a shard.

## For event store authors

A store supports this with four things:

1. Implement `IProjectionRolloutStorage` over a small table of its own, keyed by projection name, version and scope. A rebuild or a reset of event data must leave it alone. A record with an `ObservedAt` never replaces one that was updated later: the agents of a database move between nodes, and a node that lost them may still have something to say.
2. Build one `ProjectionRollouts.For(store, storage, logger)` and return it from `IEventStore.ProjectionRollouts`.
3. In the projection coordinator, override `Rollouts` and give the distributor `StartableShards()` instead of `AllShards()`. If the store overrides `IEventStore.TryDescribeDatabasesAsync()`, call `RefreshAsync()` there too: a host that distributes agents asks for the databases right before the shards.
4. Override `ProjectionGraph.CanStoreRollouts` to return `true`. Without it, `StartWhenReleased()` is a configuration error.

The table lives in **one place for the whole store**, however many databases the store has: its master database if it has one, and otherwise one database that every node and every release of the application picks the same way. So looking for a release is one query, and a database that is unreachable or added later has nothing to catch up on.

If the store can have thousands of progression rows in a database, also override `IEventDatabase.FetchProjectionPositionsAsync()` with a query for one projection. The default reads all progress and filters it.

`ProjectionRolloutCompliance` is the contract. Set `SupportsProjectionRollouts` on the fixture to run it. A store that stores rollouts overrides `ProjectionGraph.CanStoreRollouts`. On a store that doesn't, registering a version with `StartWhenReleased()` is a configuration error, so the application fails at startup instead of running with a version that could never be released.
