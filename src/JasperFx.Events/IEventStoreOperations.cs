using System.Linq.Expressions;
using JasperFx.Events.Tags;

namespace JasperFx.Events;

/// <summary>
/// Full session-level event-store API: read + write + the aggregate-handler workflow
/// (FetchForWriting / WriteToAggregate / optimistic / exclusive concurrency / fetch
/// latest / project latest / tag queries / natural-key fetches).
/// </summary>
/// <remarks>
/// Canonical home of the surface that Marten's <c>IEventStoreOperations</c> and
/// Polecat's combined <c>IEventOperations</c> share. Wolverine codegen targets this
/// contract directly — both products' session types implement it so the aggregate
/// handler frames don't need to be parameterized on a session generic.
///
/// Intentionally excluded from this version of the contract:
/// <list type="bullet">
///   <item><c>StreamLatestJson&lt;T&gt;(...)</c> — Marten-specific JSON-passthrough optimization.</item>
/// </list>
/// </remarks>
public interface IEventStoreOperations : IEventOperations, IQueryEventStore
{
    /// <summary>
    /// Helper to create an event wrapper as part of appending events when custom metadata is needed.
    /// </summary>
    IEvent BuildEvent(object data);

    /// <summary>
    /// Append events to an existing stream and verify that the maximum event id for the stream
    /// matches the supplied expected version or the transaction is aborted.
    /// </summary>
    StreamAction Append(Guid stream, long expectedVersion, IEnumerable<object> events);

    /// <summary>
    /// Create a new event stream with a user-supplied Guid and append events to it.
    /// </summary>
    StreamAction StartStream<TAggregate>(Guid id, IEnumerable<object> events) where TAggregate : class;

    /// <summary>
    /// Append events to an existing stream with an optimistic concurrency check against
    /// the existing version of the stream.
    /// </summary>
    Task AppendOptimistic(string streamKey, CancellationToken token, params object[] events);

    /// <summary>
    /// Append events to an existing stream with an optimistic concurrency check against
    /// the existing version of the stream.
    /// </summary>
    Task AppendOptimistic(string streamKey, params object[] events);

    /// <summary>
    /// Append events to an existing stream with an optimistic concurrency check against
    /// the existing version of the stream.
    /// </summary>
    Task AppendOptimistic(Guid streamId, CancellationToken token, params object[] events);

    /// <summary>
    /// Append events to an existing stream with an optimistic concurrency check against
    /// the existing version of the stream.
    /// </summary>
    Task AppendOptimistic(Guid streamId, params object[] events);

    /// <summary>
    /// Append events to an existing stream with an exclusive lock against the stream until
    /// this session is saved.
    /// </summary>
    Task AppendExclusive(string streamKey, CancellationToken token, params object[] events);

    /// <summary>
    /// Append events to an existing stream with an exclusive lock against the stream until
    /// this session is saved.
    /// </summary>
    Task AppendExclusive(string streamKey, params object[] events);

    /// <summary>
    /// Append events to an existing stream with an exclusive lock against the stream until
    /// this session is saved.
    /// </summary>
    Task AppendExclusive(Guid streamId, CancellationToken token, params object[] events);

    /// <summary>
    /// Append events to an existing stream with an exclusive lock against the stream until
    /// this session is saved.
    /// </summary>
    Task AppendExclusive(Guid streamId, params object[] events);

    /// <summary>
    /// Mark a stream and all of its events as archived. Reversed by <see cref="UnArchiveStream(Guid)"/>.
    /// </summary>
    void ArchiveStream(Guid streamId);

    /// <summary>
    /// Mark a stream and all of its events as archived. Reversed by <see cref="UnArchiveStream(string)"/>.
    /// </summary>
    void ArchiveStream(string streamKey);

    /// <summary>
    /// Reverse <see cref="ArchiveStream(Guid)"/>: clear the archived flag from a stream and all of its
    /// events, so the stream can be appended to again and its events come back into the default reads.
    /// Queued until <c>SaveChangesAsync</c>, like <see cref="ArchiveStream(Guid)"/>.
    /// </summary>
    /// <param name="streamId">Identity of the stream to re-open.</param>
    /// <remarks>
    /// <para>
    /// This is the way back that <see cref="ArchivedStreamException"/> names. Archiving is reversible
    /// bookkeeping rather than deletion: the stream keeps its version and its events, so once the
    /// unarchive is saved the stream behaves as if it had never been archived.
    /// </para>
    /// <para>
    /// The contract every implementation keeps, pinned by the <c>StreamArchivingCompliance</c> suite:
    /// after the save, an append to the stream is accepted (including one at an expected version, and
    /// one through <see cref="FetchForWriting{T}(Guid, CancellationToken)"/>); the stream state reports
    /// <see cref="StreamState.IsArchived"/> as false at the version it had; and its events read back,
    /// un-archived, from <c>FetchStreamAsync</c>, live aggregation and raw event queries. Unarchiving a
    /// stream that is not archived is a no-op, and unarchiving a stream that does not exist is not an
    /// error and creates nothing. Only the stream named is re-opened — its neighbours stay archived —
    /// and under conjoined tenancy only the copy in the session's tenant.
    /// </para>
    /// <para>
    /// The suite saves the unarchive in its own unit of work before appending. Whether an unarchive and
    /// an append to the same stream can share one <c>SaveChangesAsync</c> is not part of the contract:
    /// a store that checks for an archived stream before it writes the batch refuses that append.
    /// </para>
    /// <para>
    /// A default-implemented member for the reason <see cref="TombstoneStream(Guid)"/> is one: an
    /// abstract member added to this shipped interface would make every store compiled against an
    /// earlier JasperFx fail to load (jasperfx#933). A store that has not implemented it refuses at
    /// runtime with <see cref="NotSupportedException"/> (JasperFx/marten#5476).
    /// </para>
    /// </remarks>
    void UnArchiveStream(Guid streamId)
        => throw new NotSupportedException(
            $"Unarchiving a stream is not implemented by {GetType().FullName}. Start a new stream instead, or use an event store that implements UnArchiveStream.");

    /// <summary>
    /// Reverse <see cref="ArchiveStream(string)"/>: clear the archived flag from a stream and all of its
    /// events, so the stream can be appended to again and its events come back into the default reads.
    /// Queued until <c>SaveChangesAsync</c>, like <see cref="ArchiveStream(string)"/>.
    /// </summary>
    /// <param name="streamKey">String identity of the stream to re-open.</param>
    /// <inheritdoc cref="UnArchiveStream(Guid)" path="/remarks"/>
    void UnArchiveStream(string streamKey)
        => throw new NotSupportedException(
            $"Unarchiving a stream is not implemented by {GetType().FullName}. Start a new stream instead, or use an event store that implements UnArchiveStream.");

    /// <summary>
    /// Permanently delete a stream and every event in it. Queued until <c>SaveChangesAsync</c>, like
    /// <see cref="ArchiveStream(Guid)"/>.
    /// </summary>
    /// <param name="streamId">Identity of the stream to delete.</param>
    /// <remarks>
    /// <para>
    /// Unlike <see cref="ArchiveStream(Guid)"/>, which only sets a flag, this destroys data: the
    /// stream's events, their tag (DCB) rows and the stream itself are gone, and cannot be re-read or
    /// re-projected. Archiving is what you want for a stream that is merely finished; this is for
    /// purging, e.g. data retention or erasure.
    /// </para>
    /// <para>
    /// The contract every implementation keeps, pinned by the <c>StreamTombstoningCompliance</c> suite:
    /// only the stream in the session's tenant is deleted, deleting a stream that does not exist is not
    /// an error, the identity can be used to start a new stream afterwards, and the deleted events'
    /// sequence numbers are never reused, so a tombstoned stream cannot hide later events behind an
    /// async projection's high-water mark. Documents already projected from the stream are left alone.
    /// </para>
    /// <para>
    /// A default-implemented member for the reason <see cref="CompactStreamAsync{T}(Guid, Action{Protected.StreamCompactingRequest{T}})"/>
    /// gives: a store that has not implemented it stays source-compatible and refuses at runtime
    /// (jasperfx#1014).
    /// </para>
    /// </remarks>
    void TombstoneStream(Guid streamId)
        => throw new NotSupportedException(
            "Deleting a stream is not implemented on this event store. Use ArchiveStream, or an event store that implements TombstoneStream.");

    /// <summary>
    /// Permanently delete a stream and every event in it. Queued until <c>SaveChangesAsync</c>, like
    /// <see cref="ArchiveStream(string)"/>.
    /// </summary>
    /// <param name="streamKey">String identity of the stream to delete.</param>
    /// <inheritdoc cref="TombstoneStream(Guid)" path="/remarks"/>
    void TombstoneStream(string streamKey)
        => throw new NotSupportedException(
            "Deleting a stream is not implemented on this event store. Use ArchiveStream, or an event store that implements TombstoneStream.");

    /// <summary>
    /// Compact a stream by replacing its earlier events with a single <c>Compacted&lt;T&gt;</c> event
    /// establishing the snapshot. Use when older stream data no longer matters but database size and
    /// replay cost do.
    /// </summary>
    /// <param name="streamId">Identity of the stream to compact.</param>
    /// <param name="configure">
    /// Configure the request. The default compacts at the latest point in the stream.
    /// </param>
    /// <remarks>
    /// <para>
    /// A default-implemented member rather than an abstract one, so a store that has not implemented
    /// compacting stays source-compatible -- the same treatment the event store explorer surface gets
    /// on <see cref="IEventStore"/>. <see cref="Protected.StreamCompactingRequest{T}"/> already lived
    /// here; only the declaration was duplicated per product (marten#5153).
    /// </para>
    /// <para>
    /// The refusal names the <em>capability</em> rather than a list of stores, because a store list in
    /// an exception message goes stale in both directions and did: it named Marten and Polecat while
    /// Fisher implemented compacting and went unmentioned, and while Polecat implemented this typed
    /// overload but refused the untyped <see cref="IEventStore.CompactStreamAsync(Guid, CancellationToken)"/>
    /// -- which is the one a caller holding a runtime <see cref="Type"/> actually needs. Support is
    /// per-overload, so no store name is a safe answer here. See jasperfx#800, polecat#572.
    /// </para>
    /// </remarks>
    Task CompactStreamAsync<T>(Guid streamId, Action<Protected.StreamCompactingRequest<T>>? configure = null)
        where T : class
        => throw new NotSupportedException(
            "Stream compacting is not implemented on this event store. Use an event store that implements stream compacting.");

    /// <summary>
    /// Compact a stream by replacing its earlier events with a single <c>Compacted&lt;T&gt;</c> event
    /// establishing the snapshot. Use when older stream data no longer matters but database size and
    /// replay cost do.
    /// </summary>
    /// <param name="streamKey">String identity of the stream to compact.</param>
    /// <param name="configure">
    /// Configure the request. The default compacts at the latest point in the stream.
    /// </param>
    /// <inheritdoc cref="CompactStreamAsync{T}(Guid, Action{Protected.StreamCompactingRequest{T}})"
    ///     path="/remarks"/>
    Task CompactStreamAsync<T>(string streamKey, Action<Protected.StreamCompactingRequest<T>>? configure = null)
        where T : class
        => throw new NotSupportedException(
            "Stream compacting is not implemented on this event store. Use an event store that implements stream compacting.");

    /// <summary>
    /// Fetch the projected aggregate T by id with built-in optimistic concurrency checks
    /// starting at the point the aggregate was fetched.
    /// </summary>
    Task<IEventStream<T>> FetchForWriting<T>(Guid id, CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Fetch the projected aggregate T by id with built-in optimistic concurrency checks
    /// starting at the point the aggregate was fetched.
    /// </summary>
    Task<IEventStream<T>> FetchForWriting<T>(string key, CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Fetch projected aggregate T by id and expected, current version. Fails immediately
    /// with a concurrency exception if the expectedVersion is stale.
    /// </summary>
    Task<IEventStream<T>> FetchForWriting<T>(Guid id, long expectedVersion, CancellationToken cancellation = default)
        where T : class;

    /// <summary>
    /// Fetch projected aggregate T by id and expected, current version. Fails immediately
    /// with a concurrency exception if the expectedVersion is stale.
    /// </summary>
    Task<IEventStream<T>> FetchForWriting<T>(string key, long expectedVersion, CancellationToken cancellation = default)
        where T : class;

    /// <summary>
    /// Fetch the projected aggregate T for each of <paramref name="ids" /> for writing, in one round
    /// trip on a store that implements this member — the many-stream form of
    /// <see cref="FetchForWriting{T}(Guid, CancellationToken)" />.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Returns exactly one <see cref="IEventStream{T}" /> per id, in the order of <paramref name="ids" />,
    /// and each one behaves as if it had been fetched by its own <c>FetchForWriting</c> call: a stream
    /// that does not exist yet comes back with a <see langword="null" /> aggregate at version 0, and
    /// each handle keeps its own starting version, so <c>SaveChangesAsync</c> still guards every stream
    /// it was appended to and no other. Repeated ids are rejected with an
    /// <see cref="ArgumentException" />, because two handles on one stream in one session would race
    /// each other's expected version.
    /// </para>
    /// <para>
    /// A distinct name rather than a <c>FetchForWriting</c> overload, so that nothing which resolves
    /// <c>FetchForWriting</c> by name — Wolverine's aggregate-handler codegen among others — has a new
    /// candidate to consider. See <see href="https://github.com/JasperFx/jasperfx/issues/930" />.
    /// </para>
    /// <para>
    /// <b>The default implementation is correct but not batched:</b> it calls
    /// <see cref="FetchForWriting{T}(Guid, CancellationToken)" /> once per id, sequentially, because a
    /// session is not safe for concurrent use. A store overrides it — every store already has a
    /// batched <c>FetchForWriting</c> in its batch-query API — to get the single round trip; the shared
    /// compliance suite pins the semantics, not the round-trip count.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">When <paramref name="ids" /> repeats an id.</exception>
    async Task<IReadOnlyList<IEventStream<T>>> FetchManyForWriting<T>(IReadOnlyList<Guid> ids,
        CancellationToken cancellation = default) where T : class
    {
        assertDistinct(ids, nameof(ids));

        var streams = new IEventStream<T>[ids.Count];
        for (var i = 0; i < ids.Count; i++)
        {
            streams[i] = await FetchForWriting<T>(ids[i], cancellation).ConfigureAwait(false);
        }

        return streams;
    }

    /// <summary>
    /// Fetch the projected aggregate T for each of <paramref name="keys" /> for writing, in one round
    /// trip on a store that implements this member — the many-stream form of
    /// <see cref="FetchForWriting{T}(string, CancellationToken)" />.
    /// </summary>
    /// <inheritdoc cref="FetchManyForWriting{T}(IReadOnlyList{Guid}, CancellationToken)" path="/remarks"/>
    /// <exception cref="ArgumentException">When <paramref name="keys" /> repeats a key.</exception>
    async Task<IReadOnlyList<IEventStream<T>>> FetchManyForWriting<T>(IReadOnlyList<string> keys,
        CancellationToken cancellation = default) where T : class
    {
        assertDistinct(keys, nameof(keys));

        var streams = new IEventStream<T>[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            streams[i] = await FetchForWriting<T>(keys[i], cancellation).ConfigureAwait(false);
        }

        return streams;
    }

    /// <summary>
    /// Fetch the projected aggregate T for each of <paramref name="ids" /> for writing, by a natural key or
    /// any registered identifier type, in one round trip on a store that implements this member — the
    /// many-stream form of <see cref="FetchForWriting{T, TId}(TId, CancellationToken)" />.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The same contract as <see cref="FetchManyForWriting{T}(IReadOnlyList{Guid}, CancellationToken)" />: one
    /// handle per id, in order, each with its own starting version. An id that matches no stream comes back
    /// as a handle with a <see langword="null" /> aggregate at version 0, as a single fetch by that id would.
    /// </para>
    /// <para>
    /// <typeparamref name="TId" /> is never <c>Nullable&lt;T&gt;</c>, and no id is null: drop the ids you
    /// already know to be missing before fetching.
    /// </para>
    /// <para>
    /// <b>The default implementation is correct but not batched</b>, like the
    /// <see cref="FetchManyForWriting{T}(IReadOnlyList{Guid}, CancellationToken)" /> default: it checks the ids
    /// with <see cref="AssertFetchableIds{TId}" />, then calls
    /// <see cref="FetchForWriting{T, TId}(TId, CancellationToken)" /> once per id, sequentially. A store
    /// overrides it to get the single round trip.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// When <paramref name="ids" /> repeats an id, or <typeparamref name="TId" /> is <c>Nullable&lt;T&gt;</c>.
    /// </exception>
    /// <exception cref="ArgumentNullException">When an id is null.</exception>
    async Task<IReadOnlyList<IEventStream<T>>> FetchManyForWriting<T, TId>(IReadOnlyList<TId> ids,
        CancellationToken cancellation = default) where T : class where TId : notnull
    {
        AssertFetchableIds(ids, nameof(ids));

        var streams = new IEventStream<T>[ids.Count];
        for (var i = 0; i < ids.Count; i++)
        {
            streams[i] = await FetchForWriting<T, TId>(ids[i], cancellation).ConfigureAwait(false);
        }

        return streams;
    }

    /// <summary>
    /// The argument checks of <see cref="FetchManyForWriting{T, TId}(IReadOnlyList{TId}, CancellationToken)" />,
    /// for a store that overrides it: <typeparamref name="TId" /> is not <c>Nullable&lt;T&gt;</c>, and
    /// <paramref name="ids" /> holds no null and no repeated id.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// When <paramref name="ids" /> repeats an id, or <typeparamref name="TId" /> is <c>Nullable&lt;T&gt;</c>.
    /// </exception>
    /// <exception cref="ArgumentNullException">When <paramref name="ids" /> or an id in it is null.</exception>
    public static void AssertFetchableIds<TId>(IReadOnlyList<TId> ids, string paramName) where TId : notnull
    {
        if (Nullable.GetUnderlyingType(typeof(TId)) is { } underlying)
        {
            throw new ArgumentException(
                $"{nameof(FetchManyForWriting)} fetches by {underlying.Name}, not {underlying.Name}?. Drop the null ids before fetching.",
                paramName);
        }

        ArgumentNullException.ThrowIfNull(ids, paramName);

        for (var i = 0; i < ids.Count; i++)
        {
            if (ids[i] is null)
            {
                throw new ArgumentNullException(paramName,
                    $"{nameof(FetchManyForWriting)} was given a null id at position {i}. Drop the null ids before fetching.");
            }
        }

        assertDistinct(ids, paramName);
    }

    private static void assertDistinct<TKey>(IReadOnlyList<TKey> keys, string paramName) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(keys, paramName);

        var seen = new HashSet<TKey>();
        foreach (var key in keys)
        {
            if (!seen.Add(key))
            {
                throw new ArgumentException(
                    $"{nameof(FetchManyForWriting)} was given the stream identity '{key}' more than once. Each stream can be fetched for writing once per call, because two handles on one stream would race each other's expected version.",
                    paramName);
            }
        }
    }

    /// <summary>
    /// Fetch projected aggregate T by id for exclusive writing.
    /// </summary>
    Task<IEventStream<T>> FetchForExclusiveWriting<T>(Guid id, CancellationToken cancellation = default)
        where T : class;

    /// <summary>
    /// Fetch projected aggregate T by id for exclusive writing.
    /// </summary>
    Task<IEventStream<T>> FetchForExclusiveWriting<T>(string key, CancellationToken cancellation = default)
        where T : class;

    /// <summary>
    /// Conditionally write to an event stream for the current version of the aggregate of type T.
    /// Automatically persists the entire session.
    /// </summary>
    Task WriteToAggregate<T>(Guid id, Action<IEventStream<T>> writing, CancellationToken cancellation = default)
        where T : class;

    /// <summary>
    /// Conditionally write to an event stream for the current version of the aggregate of type T.
    /// Automatically persists the entire session.
    /// </summary>
    Task WriteToAggregate<T>(Guid id, Func<IEventStream<T>, Task> writing, CancellationToken cancellation = default)
        where T : class;

    /// <summary>
    /// Conditionally write to an event stream for the current version of the aggregate of type T.
    /// Automatically persists the entire session.
    /// </summary>
    Task WriteToAggregate<T>(string id, Action<IEventStream<T>> writing, CancellationToken cancellation = default)
        where T : class;

    /// <summary>
    /// Conditionally write to an event stream for the current version of the aggregate of type T.
    /// Automatically persists the entire session.
    /// </summary>
    Task WriteToAggregate<T>(string id, Func<IEventStream<T>, Task> writing, CancellationToken cancellation = default)
        where T : class;

    /// <summary>
    /// Conditionally write to an event stream at a specific expected starting version.
    /// </summary>
    Task WriteToAggregate<T>(Guid id, int expectedVersion, Action<IEventStream<T>> writing,
        CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Conditionally write to an event stream at a specific expected starting version.
    /// </summary>
    Task WriteToAggregate<T>(Guid id, int expectedVersion, Func<IEventStream<T>, Task> writing,
        CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Conditionally write to an event stream at a specific expected starting version.
    /// </summary>
    Task WriteToAggregate<T>(string id, int expectedVersion, Action<IEventStream<T>> writing,
        CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Conditionally write to an event stream at a specific expected starting version.
    /// </summary>
    Task WriteToAggregate<T>(string id, int expectedVersion, Func<IEventStream<T>, Task> writing,
        CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Write exclusively to the stream for aggregate of type T. May time out if a lock
    /// cannot be attained on the stream in time.
    /// </summary>
    Task WriteExclusivelyToAggregate<T>(Guid id, Action<IEventStream<T>> writing,
        CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Write exclusively to the stream for aggregate of type T. May time out if a lock
    /// cannot be attained on the stream in time.
    /// </summary>
    Task WriteExclusivelyToAggregate<T>(string id, Action<IEventStream<T>> writing,
        CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Write exclusively to the stream for aggregate of type T. May time out if a lock
    /// cannot be attained on the stream in time.
    /// </summary>
    Task WriteExclusivelyToAggregate<T>(Guid id, Func<IEventStream<T>, Task> writing,
        CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Write exclusively to the stream for aggregate of type T. May time out if a lock
    /// cannot be attained on the stream in time.
    /// </summary>
    Task WriteExclusivelyToAggregate<T>(string id, Func<IEventStream<T>, Task> writing,
        CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Advanced usage: register an operation with the current session to overwrite an
    /// existing event. The stored payload is replaced along with its event type (the type
    /// name and .NET type), and the headers too when headers are enabled.
    /// </summary>
    void OverwriteEvent(IEvent e);

    /// <summary>
    /// Fetch the projected aggregate T by id. Functions regardless of the projection
    /// lifecycle — a lightweight, read-only counterpart to FetchForWriting.
    /// </summary>
    ValueTask<T?> FetchLatest<T>(Guid id, CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Fetch the projected aggregate T by id. Functions regardless of the projection
    /// lifecycle — a lightweight, read-only counterpart to FetchForWriting.
    /// </summary>
    ValueTask<T?> FetchLatest<T>(string id, CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Fetch the projected aggregate T by id, including any events appended in this
    /// session that have not yet been committed. For inline projections, the updated
    /// document is also stored in the session so it will be persisted on the next
    /// SaveChangesAsync call.
    /// </summary>
    ValueTask<T?> ProjectLatest<T>(Guid id, CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Fetch the projected aggregate T by id, including any events appended in this
    /// session that have not yet been committed.
    /// </summary>
    ValueTask<T?> ProjectLatest<T>(string id, CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Replace event data at a specified spot in the event store without changing stream
    /// identity or version. Replaces all header information with empty. Originally
    /// intended for stream compacting.
    /// </summary>
    Guid CompletelyReplaceEvent<T>(long sequence, T eventBody) where T : class;

    /// <summary>
    /// Retroactively assign a tag to all events matching the given LINQ predicate. The
    /// tag's type must be registered via the event registry. The operation is queued
    /// and applied at SaveChangesAsync time.
    /// </summary>
    void AssignTagWhere(Expression<Func<IEvent, bool>> expression, object tag);

    // jasperfx#1350: the four read-only tag queries below are declared on IQueryEventStore too, whose defaults forward
    // here. They stay declared on this interface, with `new`, on purpose:
    //   - binary compatibility: an assembly compiled against JasperFx 3.21.0 or earlier calls them through member
    //     references that name IEventStoreOperations, and those must keep resolving under a patch release;
    //   - source compatibility: an explicit `IEventStoreOperations.QueryByTagsAsync(...)` implementation, such as a
    //     test double, keeps compiling;
    //   - lookup: `new` hides the IQueryEventStore declarations wherever this interface is in the picture, so a call
    //     through IEventStoreOperations -- or through a product interface deriving from it and from the product's
    //     IQueryEventStore -- is never ambiguous once the product drops its own re-declarations.
    // A class implementing them publicly fills both slots with the same method.

    /// <summary>
    /// Lightweight existence check: are there any events matching the given tag query?
    /// Useful for DCB guard clauses.
    /// </summary>
    new Task<bool> EventsExistAsync(EventTagQuery query, CancellationToken cancellation = default);

    /// <summary>
    /// Query events by their tags. Returns events matching any of the OR'd conditions
    /// in the query, ordered by sequence id.
    /// </summary>
    new Task<IReadOnlyList<IEvent>> QueryByTagsAsync(EventTagQuery query, CancellationToken cancellation = default);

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
    /// The default answers <paramref name="includeTags"/> false through the original overload, and throws
    /// <see cref="NotSupportedException"/> for true rather than returning events whose missing tags would read as
    /// "not asked".
    /// </remarks>
    new Task<IReadOnlyList<IEvent>> QueryByTagsAsync(EventTagQuery query, bool includeTags,
        CancellationToken cancellation = default)
        => includeTags
            ? throw new NotSupportedException(
                $"{GetType().FullName} does not implement {nameof(IEventStoreOperations)}.{nameof(QueryByTagsAsync)} with includeTags (jasperfx#1318), so it cannot read back the tags of the events it returns.")
            : QueryByTagsAsync(query, cancellation);

    /// <summary>
    /// Query events by tag and aggregate them into type T using a live fold.
    /// </summary>
    new Task<T?> AggregateByTagsAsync<T>(EventTagQuery query, CancellationToken cancellation = default) where T : class;

    /// <summary>
    /// Fetch every event matching the tag query, aggregate them into <typeparamref name="T"/>,
    /// and return a writable <see cref="IEventBoundary{T}"/> that enforces Dynamic
    /// Consistency Boundary (DCB) checking. Additional events appended via the
    /// boundary are routed to the appropriate stream(s) by tag; at
    /// <c>SaveChangesAsync()</c> time the consuming product asserts that no new
    /// events matching the tag query have been written past
    /// <see cref="IEventBoundary{T}.LastSeenSequence"/>, throwing a product-specific
    /// DCB concurrency exception if the boundary has shifted.
    /// </summary>
    Task<IEventBoundary<T>> FetchForWritingByTags<T>(EventTagQuery query,
        CancellationToken cancellation = default) where T : class;

    // Natural-key (strong-typed-id) fetch overloads ---------------------------------------------

    /// <summary>
    /// Fetch projected aggregate T by a natural key or any registered identifier type
    /// with built-in optimistic concurrency checks.
    /// </summary>
    Task<IEventStream<T>> FetchForWriting<T, TId>(TId id, CancellationToken cancellation = default)
        where T : class where TId : notnull;

    /// <summary>
    /// Fetch projected aggregate T by a natural key or any registered identifier type, and expected,
    /// current version. Fails immediately with a concurrency exception if the expectedVersion is stale.
    /// </summary>
    /// <remarks>
    /// The default implementation fetches with <see cref="FetchForWriting{T, TId}(TId, CancellationToken)" />
    /// and compares the stream's starting version, a stream that does not exist being at version 0. The
    /// handle it returns then guards that version at <c>SaveChangesAsync</c>, as any fetch for writing does.
    /// Because the check follows the fetch, the stream is already enlisted in the session when a stale version
    /// throws, so abandon the session rather than carry on with it. A store overrides this to check the version
    /// before it enlists anything, as its by-id overloads do.
    /// </remarks>
    /// <exception cref="EventStreamUnexpectedMaxEventIdException">
    /// When the stream is not at <paramref name="expectedVersion" />.
    /// </exception>
    async Task<IEventStream<T>> FetchForWriting<T, TId>(TId id, long expectedVersion,
        CancellationToken cancellation = default)
        where T : class where TId : notnull
    {
        var stream = await FetchForWriting<T, TId>(id, cancellation).ConfigureAwait(false);

        var actual = stream.StartingVersion ?? 0;
        if (actual != expectedVersion)
        {
            throw new EventStreamUnexpectedMaxEventIdException(id, typeof(T), expectedVersion, actual);
        }

        return stream;
    }

    /// <summary>
    /// Fetch projected aggregate T by a natural key for exclusive writing with row-level locking.
    /// </summary>
    Task<IEventStream<T>> FetchForExclusiveWriting<T, TId>(TId id, CancellationToken cancellation = default)
        where T : class where TId : notnull;

    /// <summary>
    /// Fetch the projected aggregate T by a natural key or any registered identifier
    /// type. Lightweight, read-only counterpart to FetchForWriting.
    /// </summary>
    ValueTask<T?> FetchLatest<T, TId>(TId id, CancellationToken cancellation = default)
        where T : class where TId : notnull;
}
