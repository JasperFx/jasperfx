# ProgressionProgressOutOfOrderException

`JasperFx.Events.Daemon.ProgressionProgressOutOfOrderException` in the `JasperFx.Events` package.

A projection shard tried to record its progress, and the progression row had already moved since the shard last read it. That almost always means **two processes are running the same shard**. The daemon *stops* the shard on this one, rather than pausing it, because restarting it would only race the other owner again.

Common causes:

- More than one node runs the async daemon in a mode that doesn't coordinate ownership, for example `Solo` mode on several nodes.
- In tests, two hosts, or a test host and a running application, share one database.
- A shard was stopped while it was flushing, and the drain was cut short (`DaemonSettings.StopAndDrainTimeout`). The abandoned progression write then shows up as this exception on the next start.

## What to do

- Make sure each shard has exactly one owner: use a distribution mode that coordinates nodes (`HotCold`, or Wolverine-managed distribution) when more than one node runs the daemon.
- Give each test host its own database or schema, or don't run the daemon in hosts that shouldn't.
- If shards are being stopped mid-flush, raise `StopAndDrainTimeout`.
- Then start the stopped shard again.

## Related

- [ApplyEventException](./apply-event-exception)

<AiSkillCallout covers="JasperFx.Events.Daemon.ProgressionProgressOutOfOrderException" />
