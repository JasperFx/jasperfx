# NonExistentStreamException

`JasperFx.Events.NonExistentStreamException` in the `JasperFx.Events` package.

An append that had to read the stream first found no stream with that id. Only the appends that check the stream's current state throw this: the optimistic and exclusive overloads (`AppendOptimistic()`, `AppendExclusive()`).

A plain `Append()` never throws it. On every store, `Append()` starts the stream when it's missing.

## What to do

- If the stream should already exist, check the id, and check the session's tenant. Streams are per tenant, so a stream started for one tenant doesn't exist in another tenant's session.
- If the stream may legitimately be new, call `StartStream()` first, or use plain `Append()`.

## Related

- [ExistingStreamIdCollisionException](./existing-stream-id-collision-exception)
- [UnknownTenantIdException](./unknown-tenant-id-exception)

<AiSkillCallout covers="JasperFx.Events.NonExistentStreamException" />
