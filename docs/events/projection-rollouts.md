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
- **It's for the whole store.** One release covers every database and every tenant, including those added later.
- **It lasts.** The release is stored in the database and survives restarts, rebuilds and data resets.
- **It's safe to repeat.** Releasing a version that isn't held changes nothing and succeeds, so a schedule can call it every night. `ReleaseAsync()` returns true only for the call that made the difference.
- **Without a version**, it releases whichever version the application registers.

A name or a version the application doesn't register is an error, since that release could never have an effect. Run the command with the build that contains the new version.

To see what is held:

```bash
dotnet run -- projections rollouts
```

`ProjectionRollouts.AllAsync()` returns the same list, with a state per version: `Held` or `Building`.

## Good to know

- **Replacing a held version is free.** Deploy version 3 while version 2 is still held, and version 2 is simply gone. Nothing was stored for it, and nothing has to be cleaned up.
- **A version that already runs is not stopped.** Adding `StartWhenReleased()` to a version that already has progress has no effect: it counts as released. Only a version that never started can be held.
- **A manually built daemon doesn't look for releases while it runs.** The hosted daemon does so continuously. A daemon you build yourself, and `projections run`, look when they start a shard.

## For event store authors

A store supports this with three things:

1. Implement `IEventDatabase.FetchProjectionRolloutsAsync()` and `TryAddProjectionRolloutAsync()` over a small table of its own, keyed by projection name and version. A rebuild or a reset of event data must leave it alone.
2. Build one `ProjectionRollouts.For(store, logger)` and return it from `IEventStore.ProjectionRollouts`.
3. In the projection coordinator, override `Rollouts` and give the distributor `StartableShards()` instead of `AllShards()`. If the store overrides `IEventStore.TryDescribeDatabasesAsync()`, call `RefreshAsync()` there too: a host that distributes agents asks for the databases right before the shards.

Every database holds its own copy of a release, and one copy anywhere is enough. A database that was unreachable during the release, or that is added afterwards, follows the others and gets its copy when the version starts there.

`ProjectionRolloutCompliance` is the contract. Set `SupportsProjectionRollouts` on the fixture to run it. On a store without rollouts, a version that waits for a release never starts, and the daemon says so.
