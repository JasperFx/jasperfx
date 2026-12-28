using JasperFx.Events;

namespace JasperFx.Events.AspNetCore;

#region sample_shared_event_stream_response_types

/// <summary>
/// A stream's metadata as an HTTP response body: what <c>StreamEventState</c> writes in Marten, Polecat and Fisher
/// (jasperfx#1535).
/// </summary>
/// <remarks>
/// <para>
/// A response shape rather than <see cref="StreamState" /> itself, because <c>StreamState.AggregateType</c> is a
/// <see cref="Type" />, which System.Text.Json refuses to serialize, and which would leak an assembly-qualified name
/// into an API. The aggregate type goes on the wire as its simple name.
/// </para>
/// <para>
/// Marten, Polecat and Fisher each declared this record field for field in their own ASP.NET Core package. This is
/// that record, once. The stores' own <c>StreamStateResponse</c> types stay where they are, so code compiled against
/// them keeps working, and the JSON is the same whichever type wrote it.
/// </para>
/// </remarks>
public sealed record StreamStateResponse
{
    /// <summary>The stream's Guid identity, or <see cref="Guid.Empty" /> under string identity.</summary>
    public Guid Id { get; init; }

    /// <summary>The stream's string identity, or null under Guid identity.</summary>
    public string? Key { get; init; }

    /// <summary>The version of the last event appended, which is the count of the stream's events.</summary>
    public long Version { get; init; }

    /// <summary>The simple name of the aggregate type the stream was started as, or null.</summary>
    public string? AggregateTypeName { get; init; }

    /// <summary>When the last event was appended.</summary>
    public DateTimeOffset LastTimestamp { get; init; }

    /// <summary>When the stream was started.</summary>
    public DateTimeOffset Created { get; init; }

    /// <summary>Whether the stream has been archived.</summary>
    public bool IsArchived { get; init; }

    /// <summary>Project a <see cref="StreamState" /> onto the response shape.</summary>
    public static StreamStateResponse From(StreamState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        return new StreamStateResponse
        {
            Id = state.Id,
            Key = state.Key,
            Version = state.Version,
            AggregateTypeName = state.AggregateType?.Name,
            LastTimestamp = state.LastTimestamp,
            Created = state.Created,
            IsArchived = state.IsArchived
        };
    }
}

/// <summary>
/// One event as an HTTP response body: what <c>StreamEvents</c> writes for each event of a stream in Marten, Polecat
/// and Fisher (jasperfx#1535).
/// </summary>
/// <remarks>
/// <para>
/// Deliberately not <see cref="IEvent" />: <c>IEvent.EventType</c> is a <see cref="Type" />, which System.Text.Json
/// refuses to serialize, and the rest of the store's envelope is not an API contract. The assembly-qualified
/// <c>DotNetTypeName</c> is left off the wire too; clients tell event types apart by <see cref="EventTypeName" />, the
/// store's stable alias.
/// </para>
/// <para>
/// Like <see cref="StreamStateResponse" />, this is the record each store declared field for field, once.
/// </para>
/// </remarks>
public sealed record EventResponse
{
    /// <summary>The event's own identity.</summary>
    public Guid Id { get; init; }

    /// <summary>The event's version within its stream.</summary>
    public long Version { get; init; }

    /// <summary>The event's position in the store's global order.</summary>
    public long Sequence { get; init; }

    /// <summary>The stream's Guid identity, or <see cref="Guid.Empty" /> under string identity.</summary>
    public Guid StreamId { get; init; }

    /// <summary>The stream's string identity, or null under Guid identity.</summary>
    public string? StreamKey { get; init; }

    /// <summary>The event type's alias: short and stable, the discriminator for clients.</summary>
    public string? EventTypeName { get; init; }

    /// <summary>When the event was appended.</summary>
    public DateTimeOffset Timestamp { get; init; }

    /// <summary>The tenant the event belongs to.</summary>
    public string? TenantId { get; init; }

    /// <summary>Whether the event has been archived.</summary>
    public bool IsArchived { get; init; }

    /// <summary>Optional causation id metadata.</summary>
    public string? CausationId { get; init; }

    /// <summary>Optional correlation id metadata.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Optional user-defined headers. Null when none were set.</summary>
    public Dictionary<string, object>? Headers { get; init; }

    /// <summary>The event body.</summary>
    public object Data { get; init; } = default!;

    /// <summary>Project an <see cref="IEvent" /> onto the response shape.</summary>
    public static EventResponse From(IEvent @event)
    {
        ArgumentNullException.ThrowIfNull(@event);

        return new EventResponse
        {
            Id = @event.Id,
            Version = @event.Version,
            Sequence = @event.Sequence,
            StreamId = @event.StreamId,
            StreamKey = @event.StreamKey,
            EventTypeName = @event.EventTypeName,
            Timestamp = @event.Timestamp,
            TenantId = @event.TenantId,
            IsArchived = @event.IsArchived,
            CausationId = @event.CausationId,
            CorrelationId = @event.CorrelationId,
            Headers = @event.Headers,
            Data = @event.Data
        };
    }

    /// <summary>Project a list of <see cref="IEvent" /> onto the response shape, in order.</summary>
    public static EventResponse[] From(IReadOnlyList<IEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        var responses = new EventResponse[events.Count];
        for (var i = 0; i < events.Count; i++)
        {
            responses[i] = From(events[i]);
        }

        return responses;
    }
}

#endregion
