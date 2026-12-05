# StreamLockedException

`JasperFx.Events.StreamLockedException` in the `JasperFx.Events` package.

The store couldn't take an exclusive lock on one or more streams, because another transaction is holding it. You get this from an exclusive write, such as `FetchForExclusiveWriting()` or `AppendExclusive()`, when the lock doesn't come free in time.

On Fisher, SQLite allows one writer per database file, so every stream in the unit of work loses the lock together. `StreamIds` lists all of them, and `StreamId` is the first one.

Since JasperFx 3.0 this derives from [ConcurrencyException](./concurrency-exception). A `catch (ConcurrencyException)` or a retry policy on `ConcurrencyException` covers it too.

## What to do

- Retry the operation. A lock timeout is the same kind of conflict as a version mismatch.
- Keep exclusive transactions short. The lock is held until the session commits, so slow work inside it makes other writers wait.
- If many writers contend for the same stream, consider optimistic concurrency (`FetchForWriting()` with a retry) instead of exclusive locks. Or route the commands for one stream through a single sequential listener.

## Related

- [ConcurrencyException](./concurrency-exception)
- [EventStreamUnexpectedMaxEventIdException](./event-stream-unexpected-max-event-id-exception)

<AiSkillCallout covers="JasperFx.Events.StreamLockedException" />
