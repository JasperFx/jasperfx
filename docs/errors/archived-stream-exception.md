# ArchivedStreamException

`JasperFx.Events.ArchivedStreamException` in the `JasperFx.Events` package.

An append was refused because the stream has been archived. Archiving is reversible bookkeeping, not deletion: the events are still there, but the stream no longer accepts new ones.

## What to do

- To reopen the stream, call `UnArchiveStream()` on the session's event operations, then append.
- If the stream was archived on purpose (for example, the process it records is finished), start a new stream for the new work instead.

## Related

- [ExistingStreamIdCollisionException](./existing-stream-id-collision-exception)

<AiSkillCallout covers="JasperFx.Events.ArchivedStreamException" />
