# ExistingStreamIdCollisionException

`JasperFx.Events.ExistingStreamIdCollisionException` in the `JasperFx.Events` package.

`StartStream()` was called with a stream id that already exists. `StartStream()` is the one call that insists on a new stream, so it refuses an id that's already taken.

The usual cause is a "create" command that runs twice: a retried message, a double-clicked form, or a client-generated id that was reused.

## What to do

- To add events to a stream that may or may not exist yet, use `Append()`. It starts the stream if it's missing. Or use `FetchForWriting()`.
- Make create commands idempotent on the stream id. A second "create" for an existing id should succeed quietly or answer with a conflict, not fail with an exception.
- If you generate ids on the client, check that a new id really is new for each stream.

## Related

- [NonExistentStreamException](./non-existent-stream-exception)
- [ArchivedStreamException](./archived-stream-exception)

<AiSkillCallout covers="JasperFx.Events.ExistingStreamIdCollisionException" />
