# ConcurrencyException

`JasperFx.ConcurrencyException` in the `JasperFx` package.

An optimistic concurrency check failed. Something you read has changed since you read it, so the write that depended on it was refused. The usual causes:

- **A stale document revision.** A document that implements `IRevisioned` or `ILongVersioned` (or uses a `Guid` version) was saved with a revision that no longer matches the stored one.
- **An unexpected stream version.** A stream fetched for writing with an expected version, or appended to with one, had moved on by the time the session committed.

`ConcurrencyException` is also the base type of the event store's own conflicts. Catching it catches all of these:

- [StreamLockedException](./stream-locked-exception)
- [EventStreamUnexpectedMaxEventIdException](./event-stream-unexpected-max-event-id-exception)
- [DcbConcurrencyException](./dcb-concurrency-exception)

The Critter Stack stores also throw their own subclasses, such as a saga version conflict in Wolverine.

## What to do

A concurrency conflict is usually worth retrying: reload what you read, decide again and save again.

- In a Wolverine handler, retry it with an error policy, for example `opts.OnException<ConcurrencyException>().RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds())`.
- If the expected version comes from a client, make sure it is the version the client actually read. A conflict on every attempt usually means the expected version is wrong, not that someone else is writing.
- For documents, call `UpdateRevision()`, or set the version on the document to the one you expect.

## Related

- [StreamLockedException](./stream-locked-exception)
- [EventStreamUnexpectedMaxEventIdException](./event-stream-unexpected-max-event-id-exception)
- [DcbConcurrencyException](./dcb-concurrency-exception)

<AiSkillCallout covers="JasperFx.ConcurrencyException" />
