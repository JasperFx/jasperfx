using System.Linq.Expressions;
using JasperFx.Events.Tags;

namespace JasperFx.Events.InMemory;

/// <summary>
/// The Dynamic Consistency Boundary (DCB) half of <c>session.Events</c> on the in-memory prototyping store
/// (jasperfx#1343): tag queries, aggregation by tags, the writable boundary and <c>AssignTagWhere</c>, so the
/// store-neutral DCB compliance suites have a reference store in this repository.
/// </summary>
/// <remarks>
/// The consistency check is the one every store makes, in the simplest form: the boundary remembers the highest
/// sequence it read, and the commit -- which holds the store's commit gate -- refuses it with a
/// <see cref="DcbConcurrencyException" /> when a committed event above that sequence matches the boundary's query.
/// </remarks>
public partial class InMemoryEventOperations
{
    private readonly List<(EventTagQuery Query, long LastSeenSequence)> _boundaries = new();

    internal IReadOnlyList<(EventTagQuery Query, long LastSeenSequence)> PendingBoundaries => _boundaries;

    internal void ClearPendingBoundaries() => _boundaries.Clear();

    /// <inheritdoc />
    public Task<IReadOnlyList<IEvent>> QueryByTagsAsync(EventTagQuery query, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Task.FromResult(Store.QueryByTags(query));
    }

    /// <inheritdoc />
    /// <remarks>Every event a tag query matches carries its tags here, so <paramref name="includeTags" /> changes nothing.</remarks>
    public Task<IReadOnlyList<IEvent>> QueryByTagsAsync(EventTagQuery query, bool includeTags,
        CancellationToken cancellation = default)
        => QueryByTagsAsync(query, cancellation);

    /// <inheritdoc />
    public Task<bool> EventsExistAsync(EventTagQuery query, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Task.FromResult(Store.QueryByTags(query).Count > 0);
    }

    /// <inheritdoc />
    public async Task<T?> AggregateByTagsAsync<T>(EventTagQuery query, CancellationToken cancellation = default)
        where T : class
    {
        var events = await QueryByTagsAsync(query, cancellation).ConfigureAwait(false);
        return events.Count == 0
            ? null
            : await Store.Projections.AggregatorFor<T>().BuildAsync(events, _session, null, cancellation)
                .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IEventBoundary<T>> FetchForWritingByTags<T>(EventTagQuery query,
        CancellationToken cancellation = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(query);

        // An unconditioned query matches nothing, so a boundary over it would assert nothing and route nothing
        if (query.Conditions.Count == 0)
        {
            throw new ArgumentException(
                "A DCB boundary needs at least one tag condition; an empty query matches no events and "
                + "would assert nothing on save.", nameof(query));
        }

        var events = await QueryByTagsAsync(query, cancellation).ConfigureAwait(false);
        var aggregate = events.Count == 0
            ? null
            : await Store.Projections.AggregatorFor<T>().BuildAsync(events, _session, null, cancellation)
                .ConfigureAwait(false);

        var boundary = new EventBoundary<T>(this, Registry, Registry.TagTypes, aggregate, events);
        _boundaries.Add((query, boundary.LastSeenSequence));

        return boundary;
    }

    /// <inheritdoc />
    public void AssignTagWhere(Expression<Func<IEvent, bool>> expression, object tag)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(tag);

        if (Registry.FindTagType(tag.GetType()) == null)
        {
            throw new InvalidOperationException(
                $"Tag type '{tag.GetType().Name}' is not registered on this event store. Call "
                + $"RegisterTagType<{tag.GetType().Name}>() first.");
        }

        var matches = expression.Compile();
        _session.Enqueue(changes => Store.AssignTag(matches, new EventTag(tag.GetType(), tag), changes));
    }
}
