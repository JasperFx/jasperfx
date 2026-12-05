# UnknownEventTypeException

`JasperFx.Events.UnknownEventTypeException` in the `JasperFx.Events` package.

A stored event's type name or alias doesn't resolve to any event type in this deployment. It's usually a deployment problem, not bad data:

- The event type was never registered with the store, so the store has no type for that alias.
- The event class was renamed or moved to another namespace, and the stored name no longer matches.
- The application was rolled back to a version that predates the event type.

`EventTypeName` holds the stored name, and `Sequence` the event's position when the store knows it.

## What to do

- Register the event type with the store, for example `opts.Events.AddEventType<T>()`.
- For a renamed or moved class, map the old name to the new type, or give the event a stable alias, so stored events keep resolving.
- In the async daemon, `SkipUnknownEvents` decides whether an unknown event stops a shard or is skipped. Skipping is only safe when the events genuinely don't matter to that projection.

## Related

- [EventDeserializationFailureException](./event-deserialization-failure-exception)
- [ApplyEventException](./apply-event-exception)

<AiSkillCallout covers="JasperFx.Events.UnknownEventTypeException" />
