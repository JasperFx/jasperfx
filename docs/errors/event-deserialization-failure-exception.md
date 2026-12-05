# EventDeserializationFailureException

`JasperFx.Events.EventDeserializationFailureException` in the `JasperFx.Events` package.

The store found the event's type, but couldn't deserialize or upcast the stored body. The message names the sequence and the event type, and `InnerException` is the serializer's error. `Sequence`, `EventTypeName` and, when the store supplies them, `StreamId`, `StreamKey` and `TenantId` identify the row.

Common causes:

- The event class changed in a way old payloads don't fit, such as a renamed or retyped property, or a new required constructor parameter.
- The serializer's settings changed between the version that wrote the event and the one reading it.
- An upcaster failed, or is missing for an older shape of the event.
- The stored payload is corrupt or was edited by hand.

## What to do

- Read the `InnerException`, and look at the stored row at that sequence.
- Add an upcaster for the old shape, or make the event class tolerant of it.
- In the async daemon, the `SerializationErrors` setting decides what happens to the failing event: skip it, pause the shard, or park the stream. Marten 10, Polecat 6 and Fisher 2 park by default.

## Related

- [UnknownEventTypeException](./unknown-event-type-exception)
- [ApplyEventException](./apply-event-exception)
- [Parking a Failing Identity](/events/parked-identities)

<AiSkillCallout covers="JasperFx.Events.EventDeserializationFailureException" />
