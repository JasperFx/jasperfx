using JasperFx.Core.Reflection;

namespace JasperFx.Events.Daemon;

/// <summary>
/// Thrown when user projection or subscription code fails while applying a single event — the classic
/// "poison pill". Carries the offending event, which is what lets both the
/// <see cref="ErrorHandlingOptions.SkipApplyErrors"/> dead-letter path and (jasperfx#565) the pause
/// reporting name it.
/// </summary>
/// <remarks>
/// The message names the event (sequence, id and type), the type it was being applied to when that is known
/// (<see cref="ProjectedType"/>), and the inner exception's type and message (jasperfx#1432), so a reader that keeps
/// only the outer message still sees what failed and why:
/// <code>
/// Failure to apply event #1 Id(ef14f530-…) (CartCreated) to CartItems: NotImplementedException: TODO: CartItems.Apply(CartCreated)
/// See https://shared-libs.jasperfx.net/errors/apply-event-exception
/// </code>
/// The original exception stays on <see cref="Exception.InnerException"/>.
/// </remarks>
public class ApplyEventException: Exception, IEventFailureContext
{
    public ApplyEventException(IEvent @event, Exception innerException): this(@event, innerException, null)
    {
    }

    /// <param name="event">The event that could not be applied.</param>
    /// <param name="innerException">What the user code threw.</param>
    /// <param name="projectedType">
    ///     The aggregate, view document or projection the event was being applied to, when the caller knows it.
    /// </param>
    public ApplyEventException(IEvent @event, Exception innerException, Type? projectedType): base(
        $"Failure to apply event #{@event.Sequence} Id({@event.Id})", innerException)
    {
        Event = @event;
        ProjectedType = projectedType;
        HelpLink = ExceptionHelpLink.JasperFxErrorReference + "apply-event-exception";
    }

    /// <summary>
    ///     The message, naming the event's type, the <see cref="ProjectedType"/> and the inner exception (jasperfx#1432),
    ///     with a last line pointing at this exception's error-reference page (jasperfx#1341).
    /// </summary>
    /// <remarks>
    ///     Composed when read rather than at construction, so a wrapper that rethrows an exception raised by
    ///     source-generated code can still fill in <see cref="ProjectedType"/>.
    /// </remarks>
    public override string Message => ExceptionHelpLink.AppendTo(describe(), HelpLink);

    public IEvent Event { get; }

    /// <summary>
    ///     The aggregate, view document or event projection the event was being applied to (jasperfx#1432). Null when
    ///     the code that wrapped the failure did not know it, e.g. a subscription's dead letter.
    /// </summary>
    public Type? ProjectedType { get; internal set; }

    private string describe()
    {
        var text = base.Message;

        var eventType = eventTypeName(Event);
        if (eventType is not null) text += $" ({eventType})";

        if (ProjectedType is not null) text += $" to {ProjectedType.ShortNameInCode()}";

        if (InnerException is { } inner) text += $": {inner.GetType().ShortNameInCode()}: {inner.Message}";

        return text;
    }

    private static string? eventTypeName(IEvent @event)
    {
        try
        {
            var type = @event.EventType;
            if (type is not null && type != typeof(object)) return type.ShortNameInCode();
        }
        catch (Exception)
        {
            // A message must never throw; fall back to the alias below
        }

        return string.IsNullOrEmpty(@event.EventTypeName) ? null : @event.EventTypeName;
    }

    ShardFailureCategory IEventFailureContext.Category => ShardFailureCategory.ApplyEvent;

    long IEventFailureContext.Sequence => Event.Sequence;

    string? IEventFailureContext.EventTypeName => Event.EventTypeName;

    Guid? IEventFailureContext.EventId => Event.Id;

    // Guid.Empty is how a string-keyed stream reports "no Guid id", and an empty key is the mirror image
    // on a Guid-keyed stream. Normalize both away so a consumer never renders a meaningless value.
    Guid? IEventFailureContext.StreamId => Event.StreamId == Guid.Empty ? null : Event.StreamId;

    string? IEventFailureContext.StreamKey => string.IsNullOrEmpty(Event.StreamKey) ? null : Event.StreamKey;

    string? IEventFailureContext.TenantId => Event.TenantId;

    long? IEventFailureContext.Version => Event.Version;
}
