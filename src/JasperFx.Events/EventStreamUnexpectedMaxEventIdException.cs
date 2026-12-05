using System.Runtime.Serialization;

namespace JasperFx.Events;

public class EventStreamUnexpectedMaxEventIdException: ConcurrencyException
{
    public EventStreamUnexpectedMaxEventIdException(object id, Type? aggregateType, long expected, long actual): base(
        $"Unexpected starting version number for event stream '{id}', expected {expected} but was {actual}",
        aggregateType, id)
    {
        Id = id;
        AggregateType = aggregateType;
        HelpLink = ErrorReferencePage;
    }

    public EventStreamUnexpectedMaxEventIdException(string? message) : base(message)
    {
        HelpLink = ErrorReferencePage;
    }

    private const string ErrorReferencePage =
        ExceptionHelpLink.JasperFxErrorReference + "event-stream-unexpected-max-event-id-exception";

    public Type? AggregateType { get; }
}
