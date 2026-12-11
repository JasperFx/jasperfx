using JasperFx.Core.Reflection;
using JasperFx.Events.Protected;
using JasperFx.Events.Tags;

namespace JasperFx.Events;

#region sample_IEvent

#endregion

public interface IEvent<out T>: IEvent where T : notnull
{
    new T Data { get; }
}

public class Event<T>: IEvent<T>, IReplaceableEventData, IInlineOrdinal where T : notnull
{
    // jasperfx#1399: transient, never persisted. See IInlineOrdinal.
    int? IInlineOrdinal.InlineOrdinal { get; set; }

    public Event(T data)
    {
        Data = data;
    }

    /// <summary>
    ///     The actual event data
    /// </summary>
    public T Data { get; set; }

    object IEvent.Data => Data;

    void IReplaceableEventData.ReplaceData(object data)
    {
        // Only a masking rule against a base type or interface can get this wrong. It fails the pass rather
        // than skipping the event, because a skipped event keeps its protected information.
        Data = data is T replacement
            ? replacement
            : throw new InvalidOperationException(
                $"A masking rule returned {data.GetType().FullNameInCode()} for an event of type {typeof(T).FullNameInCode()}, which cannot hold it.");
    }

    public Type EventType => typeof(T);
    public string EventTypeName { get; set; } = null!;
    public string DotNetTypeName { get; set; } = null!;

    public void SetHeader(string key, object value)
    {
        Headers ??= new Dictionary<string, object>();
        Headers[key] = value;
    }

    public object? GetHeader(string key)
    {
        return Headers?.TryGetValue(key, out var value) ?? false ? value : null;
    }

    public bool IsArchived { get; set; }

    public string? AggregateTypeName { get; set; }
    
    /// <summary>
    ///     Optional metadata describing the user name or
    ///     process name for this unit of work
    /// </summary>
    public string? UserName { get; set; }

    public bool IsSkipped { get; set; }

    protected bool Equals(Event<T> other)
    {
        return Id.Equals(other.Id);
    }

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(null, obj))
        {
            return false;
        }

        if (ReferenceEquals(this, obj))
        {
            return true;
        }

        if (obj.GetType() != GetType())
        {
            return false;
        }

        return Equals((Event<T>)obj);
    }

    public override int GetHashCode()
    {
        return Id.GetHashCode();
    }

    #region sample_event_metadata

    /// <summary>
    ///     A reference to the stream that contains
    ///     this event
    /// </summary>
    public Guid StreamId { get; set; }

    /// <summary>
    ///     A reference to the stream if the stream
    ///     identifier mode is AsString
    /// </summary>
    public string? StreamKey { get; set; }

    /// <summary>
    ///     An alternative Guid identifier to identify
    ///     events across databases
    /// </summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    ///     An event's version position within its event stream
    /// </summary>
    public long Version { get; set; }

    /// <summary>
    ///     A global sequential number identifying the Event
    /// </summary>
    public long Sequence { get; set; }

    /// <summary>
    ///     The UTC time that this event was originally captured
    /// </summary>
    public DateTimeOffset Timestamp { get; set; }

    public string TenantId { get; set; } = StorageConstants.DefaultTenantId;

    /// <summary>
    ///     Optional metadata describing the causation id
    /// </summary>
    public string? CausationId { get; set; }

    /// <summary>
    ///     Optional metadata describing the correlation id
    /// </summary>
    public string? CorrelationId { get; set; }

    /// <summary>
    ///     This is meant to be lazy created, and can be null
    /// </summary>
    public Dictionary<string, object>? Headers { get; set; }

    #endregion

    private List<EventTag>? _tags;

    /// <summary>
    /// Optional tags for DCB support. Lazy-created.
    /// </summary>
    public IReadOnlyList<EventTag>? Tags => _tags;

    /// <inheritdoc />
    public void AddTag<TTag>(TTag tag) where TTag : notnull
    {
        _tags ??= new List<EventTag>();
        _tags.Add(new EventTag(typeof(TTag), tag));
    }

    /// <inheritdoc />
    public void AddTag(EventTag tag)
    {
        _tags ??= new List<EventTag>();
        _tags.Add(tag);
    }

    /// <inheritdoc />
    public void ReplaceTags(IEnumerable<EventTag> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);

        var replacement = new List<EventTag>();
        foreach (var tag in tags)
        {
            if (!replacement.Contains(tag)) replacement.Add(tag);
        }

        _tags = replacement;
    }
}
/// <summary>
/// jasperfx#1399: the position of an event within one inline projection pass, for putting a slice back
/// into append order when the store has not assigned sequences yet (a Quick append). Transient and never
/// persisted. Only <see cref="EventSlice{TDoc,TId}"/> reads it, and only between events whose
/// <see cref="IEvent.Sequence"/> is still 0.
/// </summary>
internal interface IInlineOrdinal
{
    int? InlineOrdinal { get; set; }
}
