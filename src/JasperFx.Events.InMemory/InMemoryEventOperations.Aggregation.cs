using JasperFx.Events.Projections;

namespace JasperFx.Events.InMemory;

/// <summary>
/// Live aggregation on the in-memory prototyping store (jasperfx#964): folding a stream into its
/// aggregate with the source-generated evolver, and fetching an aggregate for writing.
/// </summary>
/// <remarks>
/// Conventional <c>Apply</c> / <c>Create</c> methods are dispatched by the compile-time
/// JasperFx.Events.SourceGenerator, which the application has to reference; there is no runtime fallback.
/// </remarks>
public partial class InMemoryEventOperations
{
    internal bool IsTracking(StreamAction stream)
        => _streams.TryGetValue(Store.StreamKeyFor(stream), out var tracked) && ReferenceEquals(tracked, stream);

    internal void TrackFetched(StreamAction stream) => _streams[Store.StreamKeyFor(stream)] = stream;

    // ---- Aggregating ----

    /// <inheritdoc />
    public Task<T?> AggregateStreamAsync<T>(Guid streamId, long version = 0, DateTimeOffset? timestamp = null,
        T? state = null, long fromVersion = 0, CancellationToken token = default) where T : class
    {
        assertGuidIdentity();
        return aggregateStreamAsync(streamId, version, timestamp, state, fromVersion, token);
    }

    /// <inheritdoc />
    public Task<T?> AggregateStreamAsync<T>(string streamKey, long version = 0, DateTimeOffset? timestamp = null,
        T? state = null, long fromVersion = 0, CancellationToken token = default) where T : class
    {
        assertStringIdentity();
        return aggregateStreamAsync(streamKey, version, timestamp, state, fromVersion, token);
    }

    /// <inheritdoc />
    public Task<T?> AggregateStreamToLastKnownAsync<T>(Guid streamId, long version = 0,
        DateTimeOffset? timestamp = null, CancellationToken token = default) where T : class
    {
        assertGuidIdentity();
        return aggregateStreamToLastKnownAsync<T>(streamId, version, timestamp, token);
    }

    /// <inheritdoc />
    public Task<T?> AggregateStreamToLastKnownAsync<T>(string streamKey, long version = 0,
        DateTimeOffset? timestamp = null, CancellationToken token = default) where T : class
    {
        assertStringIdentity();
        return aggregateStreamToLastKnownAsync<T>(streamKey, version, timestamp, token);
    }

    private async Task<T?> aggregateStreamAsync<T>(object streamId, long version, DateTimeOffset? timestamp,
        T? state, long fromVersion, CancellationToken token) where T : class
    {
        var events = Store.EventsFor(streamId, version, timestamp, fromVersion);
        if (events.Count == 0) return state;

        var aggregate = await Store.Projections.AggregatorFor<T>()
            .BuildAsync(events, _session, state, token).ConfigureAwait(false);

        if (aggregate is not null) InMemoryAggregateIdentity.TrySetIdentity(aggregate, streamId);
        return aggregate;
    }

    // The last version that folds to a non-null aggregate -- a stream whose latest event deletes the
    // aggregate still answers with what it was just before.
    private async Task<T?> aggregateStreamToLastKnownAsync<T>(object streamId, long version,
        DateTimeOffset? timestamp, CancellationToken token) where T : class
    {
        var events = Store.EventsFor(streamId, version, timestamp, 0);
        var aggregator = Store.Projections.AggregatorFor<T>();

        for (var count = events.Count; count > 0; count--)
        {
            var aggregate = await aggregator.BuildAsync(events.Take(count).ToList(), _session, null, token)
                .ConfigureAwait(false);

            if (aggregate is not null)
            {
                InMemoryAggregateIdentity.TrySetIdentity(aggregate, streamId);
                return aggregate;
            }
        }

        return null;
    }

    // ---- Fetching for writing ----

    /// <inheritdoc />
    public Task<IEventStream<T>> FetchForWriting<T, TId>(TId id, CancellationToken cancellation = default)
        where T : class where TId : notnull
        => unwrap<T, TId>(id) switch
        {
            Guid guid => FetchForWriting<T>(guid, cancellation),
            var key => FetchForWriting<T>((string)key, cancellation)
        };

    /// <inheritdoc />
    public Task<IEventStream<T>> FetchForWriting<T, TId>(TId id, long expectedVersion,
        CancellationToken cancellation = default)
        where T : class where TId : notnull
        => unwrap<T, TId>(id) switch
        {
            Guid guid => FetchForWriting<T>(guid, expectedVersion, cancellation),
            var key => FetchForWriting<T>((string)key, expectedVersion, cancellation)
        };

    /// <inheritdoc />
    public Task<IEventStream<T>> FetchForExclusiveWriting<T, TId>(TId id, CancellationToken cancellation = default)
        where T : class where TId : notnull
        => FetchForWriting<T, TId>(id, cancellation);

    /// <inheritdoc />
    public async Task<IReadOnlyList<IEventStream<T>>> FetchManyForWriting<T, TId>(IReadOnlyList<TId> ids,
        CancellationToken cancellation = default) where T : class where TId : notnull
    {
        IEventStoreOperations.AssertFetchableIds(ids, nameof(ids));

        // Nothing is gained by batching in memory, so one fetch per id, in order
        var streams = new IEventStream<T>[ids.Count];
        for (var i = 0; i < ids.Count; i++)
        {
            streams[i] = await FetchForWriting<T, TId>(ids[i], cancellation).ConfigureAwait(false);
        }

        return streams;
    }

    private async Task<IEventStream<T>> fetchForWritingAsync<T>(object streamId, long? expectedVersion,
        CancellationToken token) where T : class
    {
        var version = Store.CurrentVersion(streamId);

        if (expectedVersion.HasValue && (version ?? 0) != expectedVersion.Value)
        {
            throw new EventStreamUnexpectedMaxEventIdException(streamId, typeof(T), expectedVersion.Value,
                version ?? 0);
        }

        T? aggregate = null;
        if (version > 0)
        {
            aggregate = await aggregateStreamAsync<T>(streamId, version.Value, null, null, 0, token)
                .ConfigureAwait(false);
        }

        var stream = new InMemoryEventStream<T>(this, trackForWriting(streamId, version), aggregate, token);

        // marten#6507: kept for the session's next read, as Marten's aggregate identity map keeps it
        _held[(typeof(T), streamId)] = stream;

        return stream;
    }

    private StreamAction trackForWriting(object streamId, long? version)
    {
        if (_streams.TryGetValue(streamId, out var existing))
        {
            existing.ExpectedVersionOnServer ??= version ?? 0;
            return existing;
        }

        var actionType = version.HasValue ? StreamActionType.Append : StreamActionType.Start;
        var action = streamId is Guid guid
            ? new StreamAction(guid, actionType)
            : new StreamAction((string)streamId, actionType);

        action.ExpectedVersionOnServer = version ?? 0;
        return track(streamId, action);
    }

    // ---- Latest ----

    /// <inheritdoc />
    public async ValueTask<T?> FetchLatest<T>(Guid id, CancellationToken cancellation = default) where T : class
    {
        assertGuidIdentity();
        return await fetchLatestAsync<T>(id, cancellation).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<T?> FetchLatest<T>(string id, CancellationToken cancellation = default) where T : class
    {
        assertStringIdentity();
        return await fetchLatestAsync<T>(id, cancellation).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<T?> FetchLatest<T, TId>(TId id, CancellationToken cancellation = default)
        where T : class where TId : notnull
        => unwrap<T, TId>(id) switch
        {
            Guid guid => FetchLatest<T>(guid, cancellation),
            var key => FetchLatest<T>((string)key, cancellation)
        };

    private async ValueTask<T?> fetchLatestAsync<T>(object streamId, CancellationToken token) where T : class
        => (await readLatestAsync<T>(streamId, token).ConfigureAwait(false)).Aggregate;

    private bool isInline<T>()
        => Store.Projections.TryFindAggregate(typeof(T), out var projection)
           && projection.Lifecycle == ProjectionLifecycle.Inline;

    // An aggregate kept current by an Inline snapshot is read as the stored document; anything else is
    // folded from its events.
    //
    // marten#6507: Marten's FetchForReading, which every store follows. When this session fetched the aggregate for
    // writing, the read starts from the instance the write handle holds instead of reading it again. Inline answers
    // that instance as it is, the stored snapshot. Live folds the events the handle holds onto it and lets go of it,
    // so this first read shows events still pending and every later read answers the committed state.
    // FoldedEvents is the list the read folded, so ProjectLatest does not fold it a second time.
    private async ValueTask<(T? Aggregate, IReadOnlyList<IEvent>? FoldedEvents)> readLatestAsync<T>(object streamId,
        CancellationToken token) where T : class
    {
        var inline = isInline<T>();
        var key = (typeof(T), streamId);

        if (_held.TryGetValue(key, out var raw) && raw is IEventStream<T> held)
        {
            if (!inline)
            {
                var events = held.Events;
                var starting = held.Aggregate;
                var aggregate = events.Count == 0
                    ? starting
                    : await foldAsync(events, starting, streamId, token).ConfigureAwait(false);

                if (starting != null && events.Count > 0)
                {
                    _held.Remove(key);
                }

                return (aggregate, events);
            }

            if (held.Aggregate != null)
            {
                return (held.Aggregate, null);
            }
        }

        if (inline)
        {
            // The snapshot is keyed on the aggregate's own identity, which may wrap the stream id
            return (await _session.LoadAsync<T>(InMemoryAggregateIdentity.DocumentIdFor(typeof(T), streamId), token)
                .ConfigureAwait(false), null);
        }

        return (await aggregateStreamAsync<T>(streamId, 0, null, null, 0, token).ConfigureAwait(false), null);
    }

    private async ValueTask<T?> foldAsync<T>(IReadOnlyList<IEvent> events, T? starting, object streamId,
        CancellationToken token) where T : class
    {
        var aggregate = await Store.Projections.AggregatorFor<T>()
            .BuildAsync(events, _session, starting, token).ConfigureAwait(false);

        if (aggregate is not null) InMemoryAggregateIdentity.TrySetIdentity(aggregate, streamId);
        return aggregate;
    }

    /// <inheritdoc />
    public ValueTask<T?> ProjectLatest<T>(Guid id, CancellationToken cancellation = default) where T : class
    {
        assertGuidIdentity();
        return projectLatestAsync<T>(id, cancellation);
    }

    /// <inheritdoc />
    public ValueTask<T?> ProjectLatest<T>(string id, CancellationToken cancellation = default) where T : class
    {
        assertStringIdentity();
        return projectLatestAsync<T>(id, cancellation);
    }

    // The committed state, with this session's not-yet-committed events for the stream folded on top.
    //
    // marten#6507: Marten's ProjectLatest, which every store follows. The committed state is what readLatestAsync
    // answers, so the pending events land on the instance the write handle holds when there is one: a performance
    // optimization, which changes a mutable aggregate the caller holds. The session then lets go of that instance, so
    // the next read starts from what is stored and the events are applied once.
    private async ValueTask<T?> projectLatestAsync<T>(object streamId, CancellationToken token) where T : class
    {
        var (snapshot, foldedByRead) = await readLatestAsync<T>(streamId, token).ConfigureAwait(false);

        if (!_streams.TryGetValue(streamId, out var pending) || pending.Events.Count == 0) return snapshot;

        if (!ReferenceEquals(pending.Events, foldedByRead))
        {
            snapshot = await foldAsync(pending.Events, snapshot, streamId, token).ConfigureAwait(false);
        }

        // Inline: Marten's EjectFoldedInstance. Live has already let go of it in readLatestAsync.
        if (isInline<T>()) _held.Remove((typeof(T), streamId));

        return snapshot;
    }

    private object unwrap<T, TId>(TId id) where TId : notnull
    {
        if (InMemoryAggregateIdentity.TryUnwrap(id, out var streamId)
            && (streamId is Guid ? IsGuidIdentity : !IsGuidIdentity))
        {
            return streamId;
        }

        throw new NotSupportedException(
            $"The in-memory prototyping store cannot address a {typeof(T).Name} stream by a {typeof(TId).Name}: " +
            $"it addresses streams by {(IsGuidIdentity ? "Guid" : "string")} or a strong-typed identity wrapping " +
            "one. Natural keys are not supported; switch to Marten, Polecat or Fisher when you need them.");
    }
}
