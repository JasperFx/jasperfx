# Error Reference

These pages explain the exceptions that JasperFx and JasperFx.Events throw, and what to do about each one. Marten, Polecat and Fisher throw them too, either directly or through their own subclasses, so these are the shared pages for all of them.

Each of these exceptions points at its page in two places:

- `Exception.HelpLink`
- the last line of its message, `See https://shared-libs.jasperfx.net/errors/...`

So the link survives into a log line or a dead letter.

| Exception | Package | Namespace |
|---|---|---|
| [ConcurrencyException](./concurrency-exception) | `JasperFx` | `JasperFx` |
| [StreamLockedException](./stream-locked-exception) | `JasperFx.Events` | `JasperFx.Events` |
| [EventStreamUnexpectedMaxEventIdException](./event-stream-unexpected-max-event-id-exception) | `JasperFx.Events` | `JasperFx.Events` |
| [DcbConcurrencyException](./dcb-concurrency-exception) | `JasperFx.Events` | `JasperFx.Events` |
| [ExistingStreamIdCollisionException](./existing-stream-id-collision-exception) | `JasperFx.Events` | `JasperFx.Events` |
| [NonExistentStreamException](./non-existent-stream-exception) | `JasperFx.Events` | `JasperFx.Events` |
| [ArchivedStreamException](./archived-stream-exception) | `JasperFx.Events` | `JasperFx.Events` |
| [UnknownTenantIdException](./unknown-tenant-id-exception) | `JasperFx` | `JasperFx.MultiTenancy` |
| [DisabledTenantException](./disabled-tenant-exception) | `JasperFx` | `JasperFx.MultiTenancy` |
| [InvalidProjectionException](./invalid-projection-exception) | `JasperFx.Events` | `JasperFx.Events.Projections` |
| [ApplyEventException](./apply-event-exception) | `JasperFx.Events` | `JasperFx.Events.Daemon` |
| [ProgressionProgressOutOfOrderException](./progression-progress-out-of-order-exception) | `JasperFx.Events` | `JasperFx.Events.Daemon` |
| [UnknownEventTypeException](./unknown-event-type-exception) | `JasperFx.Events` | `JasperFx.Events` |
| [EventDeserializationFailureException](./event-deserialization-failure-exception) | `JasperFx.Events` | `JasperFx.Events` |

For the `JFXEVT` build diagnostics from the source generator, see [Build Diagnostics](/codegen/diagnostics).

[Errors That Tell You Where to Read Next](https://jasperfx.net/news/errors-that-tell-you-where-to-read-next) explains the idea.

## For library authors

`JasperFx.ExceptionHelpLink` is the shared helper behind that convention, and other Critter Stack libraries use it for their own exceptions. Set `HelpLink` in the exception's constructor, and override `Message` to append the link:

```cs
public class StreamLockedException : ConcurrencyException
{
    public StreamLockedException(object streamId, Exception? innerException) : base(...)
    {
        HelpLink = ExceptionHelpLink.JasperFxErrorReference + "stream-locked-exception";
    }

    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}
```

`AppendTo()` appends `See <url>` as the last line, never twice. A subclass with its own page only sets `HelpLink`.
