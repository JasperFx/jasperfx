using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using JasperFx.Events.Tags;

namespace JasperFx.Events;

public enum EventNamingStyle
{
    /// <summary>
    /// The default, "classic" style of event name that converts *just* the type name in Pascal Case to
    /// all lower case w/ snake casing
    /// </summary>
    ClassicTypeName,
    
    /// <summary>
    /// Like the "classic" style, but handles inner type names by prepending the [outer type].[inner type] to disambiguate
    /// the naming for inner types
    /// </summary>
    SmarterTypeName,
    
    /// <summary>
    /// Use the full name for the event type alias. Note that this is going to be a little more brittle if you move
    /// event types into different namespaces, but hey, it will disambiguate event types with the same name in the same
    /// application
    /// </summary>
    FullTypeName
}

/// <summary>
/// Utility to build event wrappers for JasperFx event stores
/// </summary>
public static class Event
{
    public static EventNamingStyle NamingStyle { get; set; } = EventNamingStyle.ClassicTypeName;
    
    /// <summary>
    /// Convenience method to wrap an object with the JasperFx Event typed wrapper
    /// </summary>
    /// <param name="data"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public static IEvent<T> For<T>(T data) where T : notnull => new Event<T>(data);
    
    /// <summary>
    /// Convenience method to wrap an object with the JasperFx Event typed wrapper
    /// </summary>
    public static IEvent<T> For<T>(string tenantId, T data) where T : notnull => new Event<T>(data)
    {
        TenantId = tenantId
    };

    /// <summary>
    /// Wrap an object with the correct JasperFx event envelope
    /// </summary>
    /// <param name="data"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public static IEvent<T> AsEvent<T>(this T data) where T : notnull => For(data);

    /// <summary>
    /// Set the timestamp of an event
    /// </summary>
    /// <param name="e"></param>
    /// <param name="timestamp"></param>
    /// <returns></returns>
    public static IEvent AtTimestamp(this IEvent e, DateTimeOffset timestamp)
    {
        e.Timestamp = timestamp;
        return e;
    }

    /// <summary>
    /// Add an event to just this event
    /// </summary>
    /// <param name="e"></param>
    /// <param name="key"></param>
    /// <param name="value"></param>
    /// <returns></returns>
    public static IEvent WithHeader(this IEvent e, string key, object value)
    {
        e.SetHeader(key, value);
        return e;
    }

    /// <summary>
    /// Tag this event with a strong-typed identifier for DCB support.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="tag" /> is a collection (an <see cref="System.Collections.IEnumerable" /> other than a string).
    /// Use <see cref="WithTags{TTag}" /> to tag the event with each element (jasperfx#1418).
    /// </exception>
    public static IEvent WithTag<TTag>(this IEvent e, TTag tag) where TTag : notnull
    {
        assertNotACollection(tag);
        e.AddTag(tag);
        return e;
    }

    /// <summary>
    /// Tag this event with multiple strong-typed identifiers for DCB support.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// One of <paramref name="tags" /> is a collection; nothing is tagged. Use <see cref="WithTags(IEvent, IEnumerable{object})" />.
    /// </exception>
    public static IEvent WithTag(this IEvent e, params object[] tags)
    {
        foreach (var tag in tags)
        {
            assertNotACollection(tag);
        }

        foreach (var tag in tags)
        {
            e.AddTag(new EventTag(tag.GetType(), tag));
        }

        return e;
    }

    /// <summary>
    /// Tag this event with every identifier in <paramref name="tags" /> for DCB support, each as a
    /// <typeparamref name="TTag" /> tag (jasperfx#1418).
    /// </summary>
    public static IEvent WithTags<TTag>(this IEvent e, IEnumerable<TTag> tags) where TTag : notnull
    {
        ArgumentNullException.ThrowIfNull(tags);

        foreach (var tag in tags)
        {
            e.WithTag(tag);
        }

        return e;
    }

    /// <summary>
    /// Tag this event with every identifier in <paramref name="tags" /> for DCB support, each tagged as its own
    /// runtime type, as <see cref="WithTag(IEvent, object[])" /> does (jasperfx#1418).
    /// </summary>
    public static IEvent WithTags(this IEvent e, IEnumerable<object> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        return e.WithTag(tags as object[] ?? tags.ToArray());
    }

    // jasperfx#1418: a collection handed to WithTag binds to the generic overload and becomes ONE tag whose type is the
    // collection's. That used to fail only at append time, as an unregistered tag type, far from the call that caused it.
    private static void assertNotACollection(object tag)
    {
        if (tag is System.Collections.IEnumerable and not string)
        {
            throw new ArgumentException(
                $"WithTag() was given a collection ({tag.GetType().FullNameInCode()}), which would tag the event with the collection itself. Use WithTags() to tag the event with each element.",
                "tag");
        }
    }
}

[UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
    Justification = "Interface-level: CreateAggregateIdentitySource<TId> uses ValueTypeInfo.ForType to discover strong-typed-id shape on TId. TId is preserved at the registered projection boundary on the caller side.")]
[UnconditionalSuppressMessage("Trimming", "IL2087:DynamicallyAccessedMembers",
    Justification = "Interface-level: generic type-argument TId flows into ValueTypeInfo.ForType(typeof(TId)). TId preserved by registration.")]
public interface IEvent
{
    /// <summary>
    ///     Unique identifier for the event. Uses a sequential Guid
    /// </summary>
    Guid Id { get; set; }

    /// <summary>
    ///     The version of the stream this event reflects. The place in the stream.
    /// </summary>
    long Version { get; set; }

    /// <summary>
    ///     The sequential order of this event in the entire event store
    /// </summary>
    long Sequence { get; set; }

    /// <summary>
    ///     The actual event data body
    /// </summary>
    object Data { get; }

    /// <summary>
    ///     If using Guid's for the stream identity, this will
    ///     refer to the Stream's Id, otherwise it will always be Guid.Empty
    /// </summary>
    Guid StreamId { get; set; }

    /// <summary>
    ///     If using strings as the stream identifier, this will refer
    ///     to the containing Stream's Id
    /// </summary>
    string? StreamKey { get; set; }

    /// <summary>
    ///     The UTC time that this event was originally captured
    /// </summary>
    DateTimeOffset Timestamp { get; set; }

    /// <summary>
    ///     If using multi-tenancy by tenant id
    /// </summary>
    string TenantId { get; set; }

    /// <summary>
    ///     The .Net type of the event body
    /// </summary>
    Type EventType { get; }

    /// <summary>
    ///     JasperFx.Event's type alias string for the Event type
    /// </summary>
    string EventTypeName { get; set; }

    /// <summary>
    ///     JasperFx.Events's string representation of the event type
    ///     in assembly qualified name
    /// </summary>
    string DotNetTypeName { get; set; }

    /// <summary>
    ///     Optional metadata describing the causation id
    /// </summary>
    string? CausationId { get; set; }

    /// <summary>
    ///     Optional metadata describing the correlation id
    /// </summary>
    string? CorrelationId { get; set; }

    /// <summary>
    ///     Optional user defined metadata values. This may be null.
    /// </summary>
    Dictionary<string, object>? Headers { get; set; }

    /// <summary>
    /// Optional tags for Dynamic Consistency Boundary (DCB) support.
    /// Tags are strong-typed identifier values used for cross-stream querying and consistency.
    /// This may be null if no tags have been set.
    /// </summary>
    IReadOnlyList<EventTag>? Tags { get; }

    /// <summary>
    ///     Has this event been archived and no longer applicable
    ///     to projected views
    /// </summary>
    bool IsArchived { get; set; }

    /// <summary>
    ///     JasperFx.Events's name for the aggregate type that will be persisted
    ///     to the streams table. This will only be available when running
    ///     within the Async Daemon
    /// </summary>
    public string? AggregateTypeName { get; set; }

    /// <summary>
    ///     Set an optional user defined metadata value by key
    /// </summary>
    /// <param name="key"></param>
    /// <param name="value"></param>
    void SetHeader(string key, object value);

    /// <summary>
    ///     Get an optional user defined metadata value by key
    /// </summary>
    /// <param name="key"></param>
    /// <returns></returns>
    object? GetHeader(string key);
    
    /// <summary>
    /// Build a Func that can resolve an identity from the IEvent and even
    /// handles the dastardly strong typed identifiers
    /// </summary>
    /// <typeparam name="TId"></typeparam>
    /// <returns></returns>
    /// <exception cref="NotSupportedException"></exception>
    public static Func<IEvent, TId> CreateAggregateIdentitySource<TId>()
        where TId : notnull
    {
        if (typeof(TId) == typeof(Guid)) return e => e.StreamId.As<TId>();
        if (typeof(TId) == typeof(string)) return e => e.StreamKey!.As<TId>();

        // GH-950: composed from ValueTypeInfo.CreateWrapper, which falls back to reflection under
        // Native AOT, rather than compiling an expression tree of its own.
        return Internals.StrongTypedIdentitySource.For<IEvent, TId>(e => e.StreamId, e => e.StreamKey!);
    }
    
    /// <summary>
    ///     Optional metadata describing the user name or
    ///     process name for the unit of work that captured this event
    /// </summary>
    string? UserName { get; set; }
    
    /// <summary>
    /// No, this is *not* idiomatic event sourcing, but this may be used as metadata to direct
    /// projection replays or subscription rewinding as an event that should not be used
    /// </summary>
    bool IsSkipped { get; set; }

    /// <summary>
    /// Add a tag to this event for DCB support. The tag must be a strong-typed identifier
    /// registered with the event store.
    /// </summary>
    void AddTag<TTag>(TTag tag) where TTag : notnull;

    /// <summary>
    /// Add a tag to this event using a raw EventTag value.
    /// </summary>
    void AddTag(EventTag tag);

    /// <summary>
    /// jasperfx#1318: replace this event's tags with exactly <paramref name="tags"/>, as read back from the store.
    /// Afterwards <see cref="Tags"/> is never null, so an event read with its tags but carrying none is told apart
    /// from one whose tags were not read. What a store calls when it hydrates tags for
    /// <see cref="EventQuery.IncludeTags"/>.
    /// </summary>
    /// <param name="tags">Every tag the event carries; empty for none. A tag listed twice is kept once.</param>
    void ReplaceTags(IEnumerable<EventTag> tags)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEvent)}.{nameof(ReplaceTags)} (jasperfx#1318).");
}