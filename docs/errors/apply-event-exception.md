# ApplyEventException

`JasperFx.Events.Daemon.ApplyEventException` in the `JasperFx.Events` package.

Your projection or subscription code threw while applying one event, the classic "poison pill". The message names the event's sequence and id, `Event` carries the event, and `InnerException` is the error your code threw.

What happens next depends on the projection's error handling (`ApplyErrors`):

- **Skip** records the event as a dead letter and moves on.
- **Pause** stops the shard until it's restarted.
- **Park** sets aside just the failing identity (the stream of a single-stream projection) and keeps the rest of the shard running. Where parking isn't possible, the shard pauses instead.

Marten 10, Polecat 6 and Fisher 2 park by default in a continuous run, and a rebuild pauses on the first failure.

A database failure that would fail every event the same way, such as a missing column or a permissions problem, is never skipped or parked. It pauses the shard.

## What to do

- Read the `InnerException`. That's the actual bug.
- Fix the projection code, or the data it can't handle, and redeploy.
- Then restart the paused shard, or replay (or discard) the parked identities. See [Parking a Failing Identity](/events/parked-identities).

## Related

- [Parking a Failing Identity](/events/parked-identities)
- [EventDeserializationFailureException](./event-deserialization-failure-exception)
- [UnknownEventTypeException](./unknown-event-type-exception)

<AiSkillCallout covers="JasperFx.Events.Daemon.ApplyEventException" />
