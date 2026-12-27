# ProgressionProgressOutOfOrderException

`JasperFx.Events.Daemon.ProgressionProgressOutOfOrderException` in the `JasperFx.Events` package.

A projection shard tried to record its progress, and the progression row had already moved since the shard last read it. That almost always means **two processes are running the same shard**. The daemon *stops* the shard on this one, rather than pausing it, because restarting it would only race the other owner again.

Common causes:

- More than one node runs the async daemon in a mode that doesn't coordinate ownership, for example `Solo` mode on several nodes.
- In tests, two hosts, or a test host and a running application, share one database.
- A subscription failed in a way the daemon did not report, and a later page then failed the position check. In JasperFx.Events 3.39.0 and earlier, an `HttpClient` timeout inside a subscription (a `TaskCanceledException`) was discarded like this (jasperfx#1549). In that case no second process exists, and the fix is the upgrade.
- A shard was stopped while it was flushing, and the drain was cut short (`DaemonSettings.StopAndDrainTimeout`). The abandoned progression write then shows up as this exception on the next start.
- Two copies of a shard started together from no progression row, and both inserted one. See below.

## What to do

- Make sure each shard has exactly one owner. If more than one node runs the daemon, use Wolverine-managed distribution (`UseWolverineManagedEventSubscriptionDistribution`). It runs each shard on one node, and from Wolverine 7.4.1 it restarts a shard that stopped on this error once no other node is running it. Marten's or Polecat's own `HotCold` mode also gives each shard one owner, but it does not restart a shard that stopped this way.
- Give each test host its own database or schema, or don't run the daemon in hosts that shouldn't.
- If shards are being stopped mid-flush, raise `StopAndDrainTimeout`.
- Then start the stopped shard again.

## A duplicate key on the first progression write <Badge type="tip" text="3.38" />

When two copies of a shard start from an empty progression, both try to insert the shard's progression row, and the loser's insert fails on the row's key. On Marten that is the database's own unique-violation error (`23505` on `mt_event_progression`), not this exception. The daemon treats it exactly like this exception: the shard's `ShardFailure.Category` is `ProgressionOutOfOrder` and the shard stops. It used to be classified as `Other`, and the shard paused, so recovery written for `ProgressionOutOfOrder` never saw it.

The daemon decides this with `ProgressionConflicts.IsProgressionConflict(exception)`, which looks through the whole exception, inner and aggregated exceptions included. A daemon stop decided by `ShardFailure.Category` also means a `ProgressionProgressOutOfOrderException` that arrives wrapped in another exception now stops the shard, where it used to pause it.

### For store authors

A store whose first progression write can fail on the row's key registers a classifier that recognizes that failure, and only that one. A unique violation on a projected document's table is the projection's fault and must stay `Other`:

```cs
ProgressionConflicts.AddClassifier(e => e is PostgresException { SqlState: "23505" } pg
    ? pg.TableName == "mt_event_progression"
    : null);
```

Return `true` for a progression conflict, `false` for an exception you know isn't one, and `null` for anything you don't recognize. Adding the same delegate twice adds it once. A store that reports the conflict as a `ProgressionProgressOutOfOrderException` itself needs no classifier.

## Related

- [ApplyEventException](./apply-event-exception)

<AiSkillCallout covers="JasperFx.Events.Daemon.ProgressionProgressOutOfOrderException" />
