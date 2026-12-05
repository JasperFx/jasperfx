# EventStreamUnexpectedMaxEventIdException

`JasperFx.Events.EventStreamUnexpectedMaxEventIdException` in the `JasperFx.Events` package.

When the session committed, the stream's version wasn't the version the append expected. This is optimistic concurrency on an event stream doing its job. Another writer appended to the same stream between your read (`FetchForWriting()`, or an append with an expected version) and your commit.

The message names the stream and both versions: "Unexpected starting version number for event stream '...', expected N but was M".

It derives from [ConcurrencyException](./concurrency-exception), so concurrency retry policies cover it.

## What to do

- Retry the command. Fetch the stream again, decide again against the new state and append again. In Wolverine, an error policy on `ConcurrencyException` does this for you.
- If the expected version comes from the caller (an HTTP request carrying the version it read), a mismatch means the caller is out of date. Return a conflict to the caller instead of retrying.
- If every attempt fails, check where the expected version comes from. An off-by-one there looks exactly like a constant conflict.

## Related

- [ConcurrencyException](./concurrency-exception)
- [StreamLockedException](./stream-locked-exception)

<AiSkillCallout covers="JasperFx.Events.EventStreamUnexpectedMaxEventIdException" />
