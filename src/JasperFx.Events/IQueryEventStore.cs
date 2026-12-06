using JasperFx.Events.Tags;

namespace JasperFx.Events;

/// <summary>
/// Read-only event-store API as seen from a session. Canonical home for the surface
/// that Marten's <c>IQueryEventStore</c> and Polecat's <c>IQueryEventStore</c> share.
/// </summary>
/// <remarks>
/// LINQ-returning methods (<c>QueryRawEventDataOnly</c>, <c>QueryAllRawEvents</c>) are
/// intentionally not part of this contract — they return product-specific queryable
/// types and stay on each product's product-specific extension of this interface.
/// </remarks>
public interface IQueryEventStore
{
    /// <summary>
    /// Fetch all of the events for the named stream.
    /// </summary>
    /// <param name="streamId">Stream identity (Guid).</param>
    /// <param name="version">If set, queries for events up to and including this version.</param>
    /// <param name="timestamp">If set, queries for events captured on or before this timestamp.</param>
    /// <param name="fromVersion">If set, queries for events on or from this version.</param>
    /// <param name="token">Cancellation token.</param>
    Task<IReadOnlyList<IEvent>> FetchStreamAsync(Guid streamId, long version = 0,
        DateTimeOffset? timestamp = null, long fromVersion = 0, CancellationToken token = default);

    /// <summary>
    /// Fetch all of the events for the named stream by string key.
    /// </summary>
    Task<IReadOnlyList<IEvent>> FetchStreamAsync(string streamKey, long version = 0,
        DateTimeOffset? timestamp = null, long fromVersion = 0, CancellationToken token = default);

    /// <summary>
    /// Perform a live aggregation of the raw events in this stream into a T object.
    /// </summary>
    Task<T?> AggregateStreamAsync<T>(Guid streamId, long version = 0, DateTimeOffset? timestamp = null,
        T? state = null, long fromVersion = 0, CancellationToken token = default) where T : class;

    /// <summary>
    /// Perform a live aggregation of the raw events in this stream into a T object.
    /// </summary>
    Task<T?> AggregateStreamAsync<T>(string streamKey, long version = 0, DateTimeOffset? timestamp = null,
        T? state = null, long fromVersion = 0, CancellationToken token = default) where T : class;

    /// <summary>
    /// Perform a live aggregation but return the last known non-null version of the aggregate,
    /// walking backwards through events if the aggregate is marked deleted at the current version.
    /// </summary>
    Task<T?> AggregateStreamToLastKnownAsync<T>(Guid streamId, long version = 0,
        DateTimeOffset? timestamp = null, CancellationToken token = default) where T : class;

    /// <summary>
    /// Perform a live aggregation but return the last known non-null version of the aggregate,
    /// walking backwards through events if the aggregate is marked deleted at the current version.
    /// </summary>
    Task<T?> AggregateStreamToLastKnownAsync<T>(string streamKey, long version = 0,
        DateTimeOffset? timestamp = null, CancellationToken token = default) where T : class;

    /// <summary>
    /// Load a single event by its id, knowing the event type upfront.
    /// </summary>
    Task<IEvent<T>?> LoadAsync<T>(Guid id, CancellationToken token = default) where T : class;

    /// <summary>
    /// Load a single event by its id.
    /// </summary>
    Task<IEvent?> LoadAsync(Guid id, CancellationToken token = default);

    /// <summary>
    /// Fetch only the metadata about a stream by id.
    /// </summary>
    Task<StreamState?> FetchStreamStateAsync(Guid streamId, CancellationToken token = default);

    /// <summary>
    /// Fetch only the metadata about a stream by string key.
    /// </summary>
    Task<StreamState?> FetchStreamStateAsync(string streamKey, CancellationToken token = default);

    // jasperfx#1350: the read-only Dynamic Consistency Boundary tag queries, so a plain query session answers them
    // and a store-agnostic caller holding this interface can reach them. IEventStoreOperations re-declares them with
    // `new` -- see the remarks there -- and these defaults forward to it, so a store that implements them only on its
    // write tier (or explicitly, as IEventStoreOperations members) answers here too without a line of code.

    /// <summary>
    /// Lightweight existence check: are there any events matching the given tag query?
    /// Useful for DCB guard clauses.
    /// </summary>
    /// <remarks>
    /// The default forwards to <see cref="IEventStoreOperations.EventsExistAsync" /> when this object is also an
    /// <see cref="IEventStoreOperations" />, and otherwise throws <see cref="NotSupportedException" />: a store
    /// whose query session has its own read tier implements it there (jasperfx#1350).
    /// </remarks>
    Task<bool> EventsExistAsync(EventTagQuery query, CancellationToken cancellation = default)
        => this is IEventStoreOperations operations
            ? operations.EventsExistAsync(query, cancellation)
            : throw tagQueryNotSupported(nameof(EventsExistAsync));

    /// <summary>
    /// Query events by their tags. Returns events matching any of the OR'd conditions
    /// in the query, ordered by sequence id.
    /// </summary>
    /// <remarks>
    /// The default forwards to <see cref="IEventStoreOperations.QueryByTagsAsync(EventTagQuery, CancellationToken)" />
    /// when this object is also an <see cref="IEventStoreOperations" />, and otherwise throws
    /// <see cref="NotSupportedException" /> (jasperfx#1350).
    /// </remarks>
    Task<IReadOnlyList<IEvent>> QueryByTagsAsync(EventTagQuery query, CancellationToken cancellation = default)
        => this is IEventStoreOperations operations
            ? operations.QueryByTagsAsync(query, cancellation)
            : throw tagQueryNotSupported(nameof(QueryByTagsAsync));

    /// <summary>
    /// <see cref="QueryByTagsAsync(EventTagQuery, CancellationToken)"/>, optionally reading back every tag each
    /// returned event carries (jasperfx#1318).
    /// </summary>
    /// <param name="query">The tag query; its conditions are OR'd.</param>
    /// <param name="includeTags">
    /// When true, each event's <see cref="IEvent.Tags"/> carries all of its tags — not only the queried one — and is
    /// never null: empty for an event with none. The same contract as <see cref="EventQuery.IncludeTags"/>. When
    /// false, the same read as the overload without it.
    /// </param>
    /// <param name="cancellation"></param>
    /// <remarks>
    /// The default forwards to <see cref="IEventStoreOperations" />'s overload when this object is also one. Otherwise
    /// it answers <paramref name="includeTags"/> false through the original overload, and throws
    /// <see cref="NotSupportedException" /> for true rather than returning events whose missing tags would read as
    /// "not asked".
    /// </remarks>
    Task<IReadOnlyList<IEvent>> QueryByTagsAsync(EventTagQuery query, bool includeTags,
        CancellationToken cancellation = default)
    {
        if (this is IEventStoreOperations operations)
        {
            return operations.QueryByTagsAsync(query, includeTags, cancellation);
        }

        return includeTags
            ? throw new NotSupportedException(
                $"{GetType().FullName} does not implement {nameof(IQueryEventStore)}.{nameof(QueryByTagsAsync)} with includeTags (jasperfx#1318), so it cannot read back the tags of the events it returns.")
            : QueryByTagsAsync(query, cancellation);
    }

    /// <summary>
    /// Query events by tag and aggregate them into type T using a live fold.
    /// </summary>
    /// <remarks>
    /// The default forwards to <see cref="IEventStoreOperations.AggregateByTagsAsync{T}" /> when this object is also
    /// an <see cref="IEventStoreOperations" />, and otherwise throws <see cref="NotSupportedException" />
    /// (jasperfx#1350).
    /// </remarks>
    Task<T?> AggregateByTagsAsync<T>(EventTagQuery query, CancellationToken cancellation = default) where T : class
        => this is IEventStoreOperations operations
            ? operations.AggregateByTagsAsync<T>(query, cancellation)
            : throw tagQueryNotSupported(nameof(AggregateByTagsAsync));

    private NotSupportedException tagQueryNotSupported(string member)
        => new($"{GetType().FullName} does not implement {nameof(IQueryEventStore)}.{member} (jasperfx#1350), so the DCB tag queries cannot be read through this event store. Implement it on the store's query-side event store, or read through a document session's events.");
}
