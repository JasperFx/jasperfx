using JasperFx.Core;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;

namespace JasperFx.Events;

public interface IEventDatabase 
{
    /// <summary>
    ///     Identifying name for infrastructure and logging
    /// </summary>
    string Identifier { get; }
    
    Uri DatabaseUri { get; }
    
    /// <summary>
    ///     *If* a projection daemon has been started for this database, this
    ///     is the ShardStateTracker for the running daemon. This is useful in testing
    ///     scenarios
    /// </summary>
    ShardStateTracker Tracker { get; }

    /// <summary>
    /// Store a dead letter event for a failed event in a projection or subscription
    /// </summary>
    /// <param name="storage">The parent event store</param>
    /// <param name="deadLetterEvent"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task StoreDeadLetterEventAsync(object storage, DeadLetterEvent deadLetterEvent, CancellationToken token);

    Task EnsureStorageExistsAsync(Type storageType, CancellationToken token);

    /// <summary>
    ///     Wait until every shard in <see cref="RegisteredShardNames" /> has caught up to the event sequence as
    ///     of this call, measured against <see cref="FetchHighestEventSequenceNumber(CancellationToken)" />.
    ///     Intended for test automation. A database with no registered shards or no events returns at once.
    ///     See <see cref="NonStaleProjectionWait.WaitAsync" /> for the rules, jasperfx#1046.
    /// </summary>
    /// <param name="timeout">How long to wait for.</param>
    /// <exception cref="TimeoutException">
    ///     The shards had not caught up in time, whatever a store's provider threw when the clock ran out.
    /// </exception>
    async Task WaitForNonStaleProjectionDataAsync(TimeSpan timeout)
        => await NonStaleProjectionWait.WaitAsync(this, RegisteredShardNames(), timeout).ConfigureAwait(false);

    /// <summary>
    ///     The shards that make progress on this database, at their current versions, which is the set
    ///     <see cref="WaitForNonStaleProjectionDataAsync" /> waits on. Normally the store's
    ///     <c>AllShards()</c> projected onto <see cref="AsyncShard{TOperations,TQuerySession}.Name" />: a
    ///     composite commits its members in its own batch, so its one row speaks for them.
    ///     <para>
    ///     The default throws <see cref="NotSupportedException" /> rather than returning an empty list. Empty
    ///     means nothing runs asynchronously, and a store that has not implemented this must not borrow that
    ///     answer, because the wait would then report stale data as current. See jasperfx#1046.
    ///     </para>
    /// </summary>
    IReadOnlyList<ShardName> RegisteredShardNames()
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventDatabase)}.{nameof(RegisteredShardNames)} (jasperfx#1046), so it cannot use the default {nameof(WaitForNonStaleProjectionDataAsync)}.");

    /// <summary>
    ///     Check the current progress of a single projection or projection shard
    /// </summary>
    /// <param name="tenantId">
    ///     Specify the database containing this tenant id. If omitted, this method uses the default
    ///     database
    /// </param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<long> ProjectionProgressFor(ShardName name,
        CancellationToken token = default);

    /// <summary>
    /// Find the position of the event store sequence just below the supplied timestamp. Will
    /// return null if there are no events below that time threshold
    /// </summary>
    /// <param name="timestamp"></param>
    /// <param name="token"></param>
    /// <returns></returns>
    Task<long?> FindEventStoreFloorAtTimeAsync(DateTimeOffset timestamp, CancellationToken token);

    /// <summary>
    /// Find the position of the event store sequence just below the supplied timestamp for a single
    /// tenant partition. A null <paramref name="tenantId" /> is store-global and delegates to the
    /// tenant-less overload (today's behavior). Event stores that implement per-tenant partitioning
    /// override this; the default throws for a non-null tenant. See jasperfx#407.
    /// </summary>
    Task<long?> FindEventStoreFloorAtTimeAsync(DateTimeOffset timestamp, string? tenantId, CancellationToken token)
        => tenantId == null
            ? FindEventStoreFloorAtTimeAsync(timestamp, token)
            : throw new NotSupportedException(
                "Per-tenant FindEventStoreFloorAtTimeAsync is not implemented on this IEventDatabase. Use an event store that implements per-tenant partitioning.");

    string StorageIdentifier { get; }
    Task<long> FetchHighestEventSequenceNumber(CancellationToken token);

    /// <summary>
    ///     Fetch the highest assigned event sequence number for a single tenant partition — the "head"
    ///     an explorer subtracts projection progress from to render lag. A null <paramref name="tenantId" />
    ///     is store-global and delegates to the tenant-less overload (today's behavior). Under
    ///     <c>UseTenantPartitionedEvents</c> each tenant draws its own sequence, so the store-global head
    ///     is not a meaningful lag baseline for any single tenant; event stores that implement per-tenant
    ///     partitioning override this. The default throws for a non-null tenant. See jasperfx#503.
    /// </summary>
    /// <param name="tenantId">Tenant partition to scope the head sequence to. Null means store-global.</param>
    /// <param name="token"></param>
    Task<long> FetchHighestEventSequenceNumber(string? tenantId, CancellationToken token)
        => tenantId == null
            ? FetchHighestEventSequenceNumber(token)
            : throw new NotSupportedException(
                "Per-tenant FetchHighestEventSequenceNumber is not implemented on this IEventDatabase. Use an event store that implements per-tenant partitioning.");

    /// <summary>
    ///     jasperfx#1150: for each position, the timestamp of the first event after it, which is how old the
    ///     oldest event a projection or subscription shard has not processed yet is. Monitoring turns that
    ///     into projection lag measured in time rather than in events.
    /// </summary>
    /// <remarks>
    /// <para>
    ///     <b>Semantics.</b> For each position, the store's timestamp of the event with the lowest sequence
    ///     strictly greater than <c>Sequence</c>; null when there is no such event, meaning the shard is caught
    ///     up. The result has exactly one entry per position, in the order given, echoing each position's
    ///     tenant and sequence, duplicates included.
    /// </para>
    /// <para>
    ///     <b>Tenants.</b> A null <c>TenantId</c> considers every event in this database. A non-null one
    ///     considers only that tenant's events where events carry a tenant, that is under conjoined tenancy
    ///     and under per-tenant partitioning, where each tenant also draws its own sequence. Pass the shard's
    ///     <see cref="ShardName.TenantId" />, which is only non-null under per-tenant partitioning.
    /// </para>
    /// <para>
    ///     <b>Archived events do not count.</b> The async daemon skips archived events, so one cannot be
    ///     waiting on a shard, and reads leave archived events out unless the caller opts in. A shard whose
    ///     only remaining events are archived is caught up.
    /// </para>
    /// <para>
    ///     <b>Cost.</b> Implementations answer the whole list in one round trip per database, and each lookup
    ///     must be an index seek on the sequence (<c>seq_id &gt; @n order by seq_id limit 1</c>), never a scan
    ///     or a count. Callers should ask only for shards that are behind.
    /// </para>
    /// <para>
    ///     The default implementation throws <see cref="NotSupportedException" /> rather than answering:
    ///     a null timestamp is the meaningful "caught up" answer, so a store that has not implemented this
    ///     must not borrow it and report a lagging shard as current.
    /// </para>
    /// </remarks>
    /// <param name="positions">
    ///     The positions to look past: normally each lagging shard's tenant and persisted progression.
    /// </param>
    /// <param name="token"></param>
    Task<IReadOnlyList<PendingEventAge>> FetchFirstEventTimestampsAfterAsync(
        IReadOnlyList<(string? TenantId, long Sequence)> positions, CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventDatabase)}.{nameof(FetchFirstEventTimestampsAfterAsync)} (jasperfx#1150), so it cannot report the age of the oldest unprocessed event.");

    /// <summary>
    ///     jasperfx#1150: the timestamp of the first event after <paramref name="sequence" />, or null when
    ///     there is none. A convenience over
    ///     <see cref="FetchFirstEventTimestampsAfterAsync" />,
    ///     with the same semantics; prefer the batched form when asking about more than one shard.
    /// </summary>
    /// <param name="sequence">The position to look past, normally a shard's persisted progression.</param>
    /// <param name="tenantId">Tenant to scope the lookup to. Null means every tenant in this database.</param>
    /// <param name="token"></param>
    async Task<DateTimeOffset?> FetchFirstEventTimestampAfterAsync(long sequence, string? tenantId,
        CancellationToken token = default)
    {
        var ages = await FetchFirstEventTimestampsAfterAsync([(tenantId, sequence)], token).ConfigureAwait(false);
        return ages.Count == 0 ? null : ages[0].Timestamp;
    }

    /// <summary>
    ///     jasperfx#1312: for each sequence range, how many events this database holds in it. Monitoring uses
    ///     it to report backlog, progress, rate and ETA in events rather than in sequence distance, which
    ///     overstates progress whenever the sequence has holes.
    /// </summary>
    /// <remarks>
    /// <para>
    ///     <b>Semantics.</b> For each range, the number of events with <c>After &lt; seq_id &lt;= UpTo</c>.
    ///     The result has exactly one <see cref="EventRangeCount" /> per range, in the order given, echoing
    ///     each range's tenant and bounds, duplicates included. An empty list answers an empty list. A
    ///     zero-width or inverted range (<c>UpTo &lt;= After</c>) counts 0, and so does the part of a range
    ///     that lies above the high-water mark.
    /// </para>
    /// <para>
    ///     Two questions are answered with it: <b>pending work</b> is
    ///     <c>(shard tenant, shard.Sequence, highWaterMark)</c>, and <b>events processed</b> between two
    ///     observations is <c>(shard tenant, previousSequence, currentSequence)</c>, so a rate can be events
    ///     per second rather than sequence positions per second.
    /// </para>
    /// <para>
    ///     <b>Tenants.</b> A null <c>TenantId</c> counts every event in this database. A non-null one counts
    ///     only that tenant's events where events carry a tenant, that is under conjoined tenancy and under
    ///     per-tenant partitioning, where each tenant also draws its own sequence. Pass the shard's
    ///     <see cref="ShardName.TenantId" />, which is only non-null under per-tenant partitioning.
    /// </para>
    /// <para>
    ///     <b>Archived events do not count.</b> The async daemon skips archived events, so they are never
    ///     work. A range whose only events are archived counts 0.
    /// </para>
    /// <para>
    ///     <b>Cost.</b> Implementations answer the whole list in one round trip per database. Each count is an
    ///     index range count on the sequence (under per-tenant partitioning, a range scan of that tenant's
    ///     partition), so its cost grows with the number of events in the range. Callers should ask only for
    ///     shards that are behind, and throttle.
    /// </para>
    /// <para>
    ///     The default implementation throws <see cref="NotSupportedException" /> rather than answering:
    ///     zero is the meaningful "caught up" answer, so a store that has not implemented this must not
    ///     borrow it and report a lagging shard as current.
    /// </para>
    /// </remarks>
    /// <param name="ranges">
    ///     The ranges to count: an exclusive lower bound <c>After</c> and an inclusive upper bound
    ///     <c>UpTo</c>, scoped to <c>TenantId</c> when it is not null.
    /// </param>
    /// <param name="token"></param>
    Task<IReadOnlyList<EventRangeCount>> CountEventsInRangesAsync(
        IReadOnlyList<(string? TenantId, long After, long UpTo)> ranges, CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventDatabase)}.{nameof(CountEventsInRangesAsync)} (jasperfx#1312), so it cannot count the events in a sequence range.");

    /// <summary>
    ///     jasperfx#1317: one tag type's values in this database, a page at a time, ordered by value, each with how many
    ///     events carry it and the first and last of their sequences. What a by-value view of a tag starts from: one row
    ///     per course, one row per student.
    /// </summary>
    /// <remarks>
    /// <para>
    ///     <b>Paging.</b> Keyset paging by value, never by offset: a page is the values after
    ///     <see cref="TagValueQuery.After" />, at most <see cref="TagValueQuery.PageSize" /> of them, and
    ///     <see cref="TagValuePage.NextAfter" /> is null exactly when no value follows. Walking the pages from a null
    ///     <c>After</c> lists every value once.
    /// </para>
    /// <para>
    ///     <b>Order.</b> The store's native order of the stored value: what its tag storage is indexed by, so a page
    ///     is one index range scan. Within a store it is a total order, stable between calls. It is not promised to
    ///     be the ordinal order of the string form, and differs between engines for Guid values (SQL Server sorts a
    ///     <c>uniqueidentifier</c> by its last bytes first) and between numbers and their text. Order a page by
    ///     <see cref="TagValueSummary.EventCount" /> or <see cref="TagValueSummary.LastSequence" /> on the client.
    /// </para>
    /// <para>
    ///     <b>Archived events never count</b>, as in <see cref="CountEventsInRangesAsync" />: a value carried only by
    ///     archived events is not listed at all.
    /// </para>
    /// <para>
    ///     <b>Tenants.</b> See <see cref="TagValueQuery.TenantId" />. Under per-tenant partitioning each tenant draws
    ///     its own sequence, so with a null tenant the first and last sequences of a value can come from different
    ///     tenants' sequences.
    /// </para>
    /// <para>
    ///     <b>Refusals.</b> <see cref="TagValueQuery.AssertIsWellFormed" /> first, then an unknown tag name is an
    ///     <see cref="ArgumentException" /> naming the registered tag types.
    /// </para>
    /// <para>
    ///     The default implementation throws <see cref="NotSupportedException" /> rather than answering an empty page,
    ///     which would read as a tag no event carries.
    /// </para>
    /// </remarks>
    /// <param name="query">The tag type, tenant, keyset position, page size and optional prefix.</param>
    /// <param name="token"></param>
    Task<TagValuePage> FetchTagValuesAsync(TagValueQuery query, CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventDatabase)}.{nameof(FetchTagValuesAsync)} (jasperfx#1317), so it cannot list a tag's values.");

    /// <summary>
    ///     jasperfx#1282: the streams in this database grouped by aggregate type: how many there are, how many
    ///     events they hold, how many reach each length threshold, and the longest of them. What a monitoring
    ///     tool shows event-stream size by aggregate type from.
    /// </summary>
    /// <remarks>
    /// <para>
    ///     <b>Semantics.</b> One <see cref="AggregateStreamStats" /> per aggregate type alias found on the
    ///     streams, in no particular order, and one more under a null alias for the streams started without an
    ///     aggregate type. An alias this deployment cannot resolve is still reported, with a null
    ///     <see cref="AggregateStreamStats.AggregateType" />. A type with no streams has no entry, so an empty
    ///     database answers an empty list. Stream length is the stream's version.
    /// </para>
    /// <para>
    ///     <b>Tenants and archiving.</b> See <see cref="AggregateStreamStatsRequest.TenantId" /> and
    ///     <see cref="AggregateStreamStatsRequest.IncludeArchived" />.
    /// </para>
    /// <para>
    ///     <b>Cost.</b> This reads every stream row in the database, so it is an on-demand read, never one to
    ///     poll or put on a first paint. Implementations answer it in one round trip over the streams table:
    ///     one grouped count with a conditional count per threshold, and one ranking per type for the longest
    ///     streams when <see cref="AggregateStreamStatsRequest.LongestStreams" /> is not zero. Never one query
    ///     per aggregate type, and never by reading the events table.
    /// </para>
    /// <para>
    ///     The default implementation throws <see cref="NotSupportedException" /> rather than answering an
    ///     empty list, which would read as a database with no streams.
    /// </para>
    /// </remarks>
    /// <param name="request">What to report. <c>new AggregateStreamStatsRequest()</c> has usable defaults.</param>
    /// <param name="token"></param>
    Task<IReadOnlyList<AggregateStreamStats>> FetchAggregateStreamStatsAsync(AggregateStreamStatsRequest request,
        CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventDatabase)}.{nameof(FetchAggregateStreamStatsAsync)} (jasperfx#1282), so it cannot report stream counts and lengths by aggregate type.");


    /// <summary>
    ///     Check the current progress of all asynchronous projections
    /// </summary>
    /// <param name="token"></param>
    /// <param name="tenantId">
    ///     Specify the database containing this tenant id. If omitted, this method uses the default
    ///     database
    /// </param>
    /// <returns></returns>
    Task<IReadOnlyList<ShardState>> AllProjectionProgress(
        CancellationToken token = default);

    /// <summary>
    ///     Check the current progress of all asynchronous projections for a single tenant partition.
    ///     A null <paramref name="tenantId" /> is store-global and delegates to the tenant-less overload
    ///     (today's behavior). Event stores that implement per-tenant partitioning override this; the
    ///     default throws for a non-null tenant. See jasperfx#407.
    /// </summary>
    /// <param name="tenantId">Tenant partition to scope progress to. Null means store-global.</param>
    /// <param name="token"></param>
    Task<IReadOnlyList<ShardState>> AllProjectionProgress(string? tenantId, CancellationToken token = default)
        => tenantId == null
            ? AllProjectionProgress(token)
            : throw new NotSupportedException(
                "Per-tenant AllProjectionProgress is not implemented on this IEventDatabase. Use an event store that implements per-tenant partitioning.");

    /// <summary>
    ///     How far behind each registered projection/subscription cell is on this database, at the
    ///     version registered right now. This is the supported read behind "how far behind is
    ///     projection X, at its current version, for tenant T?" — the correlation every readiness
    ///     probe, status endpoint and lag explorer has otherwise had to re-derive from raw
    ///     progression-row names. See jasperfx#619, marten#5170.
    ///     <para>
    ///     No new SQL: this is an in-memory correlation over the single
    ///     <see cref="AllProjectionProgress(CancellationToken)" /> round trip plus the registry the
    ///     caller passes in. Rules — anchored on the registry so prior-version rows and non-shard
    ///     bookkeeping rows can never be mistaken for progress; a registered cell with NO row reports
    ///     <c>HasProgressionRow == false</c> (fully behind, not caught up); tenants are discovered
    ///     from the <c>HighWaterMark:{tenant}</c> rows and each cell is measured against its own
    ///     tenant's mark. See <see cref="Daemon.ProjectionLagCalculator.Calculate" /> for the full set.
    ///     </para>
    ///     <para>
    ///     <b>Documented limitation.</b> The tenant set is discovered from the high-water rows
    ///     themselves. A tenant that exists but has never had a high-water row written produces no
    ///     row, and therefore no result — invisible rather than "fully behind". For a readiness probe
    ///     that is the same failure mode this API exists to eliminate, just relocated, so cross-check
    ///     the results against a tenant list from the store when you have one.
    ///     </para>
    /// </summary>
    /// <param name="registeredShards">
    ///     The shards registered in the running application at their current versions — i.e. the
    ///     <see cref="ShardName" />s of <c>IEventStore&lt;,&gt;.AllShards()</c>.
    /// </param>
    /// <param name="token"></param>
    async Task<IReadOnlyList<ProjectionLag>> FetchProjectionLagAsync(
        IReadOnlyList<ShardName> registeredShards, CancellationToken token = default)
    {
        var progress = await AllProjectionProgress(token).ConfigureAwait(false);
        return ProjectionLagCalculator.Calculate(registeredShards, progress, Identifier);
    }

    /// <summary>
    ///     The lag of the cells addressed by <paramref name="name" />. The overload takes a
    ///     <see cref="ShardName" /> rather than a <c>string? tenantId</c> because a tenant-scoped read
    ///     is just a tenant-qualified shard name, and because suffix-matching a tenant onto a shard
    ///     identity is how marten#5171 happened.
    ///     <para>
    ///     A <see cref="ShardName.ShardKey" /> of <see cref="ShardName.All" /> means every slice of a
    ///     sliced projection, a null <see cref="ShardName.TenantId" /> means every tenant, and
    ///     <see cref="ShardName.Version" /> is not matched at all — the read is anchored on the
    ///     registry, which only holds the current version.
    ///     </para>
    /// </summary>
    async Task<IReadOnlyList<ProjectionLag>> FetchProjectionLagAsync(
        IReadOnlyList<ShardName> registeredShards, ShardName name, CancellationToken token = default)
    {
        var all = await FetchProjectionLagAsync(registeredShards, token).ConfigureAwait(false);
        return ProjectionLagCalculator.Filter(all, name);
    }

    /// <summary>
    ///     Delete a single projection-progression row by its raw shard-name
    ///     <see cref="ShardName.Identity" /> (e.g. <c>claim_lines:V9:All</c>), independent of whether a
    ///     matching projection is still registered in the running application. This is the store-agnostic,
    ///     DI-reachable companion to the read side (<see cref="AllProjectionProgress(CancellationToken)" />,
    ///     <see cref="ProjectionProgressFor" />) and is the eject path for an <em>orphaned</em> shard — a
    ///     renamed/versioned/removed projection, or a shard left behind by a topology change — whose row can
    ///     no longer be dropped through the registered-projection-keyed
    ///     <c>IEventStore&lt;,&gt;.DeleteProjectionProgressAsync</c> (which resolves its argument against the
    ///     registered projections and so cannot target an unregistered identity).
    ///     The match is on the exact shard identity, <em>not</em> a projection name or prefix. The default
    ///     implementation throws <see cref="NotSupportedException" />; event stores (Marten, Polecat) override
    ///     this to delete the row directly, bypassing any registered-projection lookup. See jasperfx#473.
    /// </summary>
    /// <param name="shardIdentity">The raw <see cref="ShardName.Identity" /> of the progression row to delete.</param>
    /// <param name="token"></param>
    Task DeleteProjectionProgressByShardNameAsync(string shardIdentity, CancellationToken token = default)
        => throw new NotSupportedException(
            "DeleteProjectionProgressByShardNameAsync is not implemented on this IEventDatabase. Use an event store (Marten or Polecat) that supports deleting a projection-progression row by its raw shard identity.");

    /// <summary>
    ///     jasperfx#809: the persisted <b>start floor</b> of a projection in this database, or null when none
    ///     is stored. A floor is the sequence below which the projection has no meaningful history: a
    ///     continuous start begins at <c>max(progress, floor)</c> and a rebuild replays from it.
    /// </summary>
    /// <remarks>
    /// <para>
    ///     Keyed by the projection's <see cref="ShardName.Name" /> without its version, so a version bump
    ///     inherits the floor, plus the tenant under per-tenant partitioning (null for store-global). Not per
    ///     shard key.
    /// </para>
    /// <para>
    ///     A floor must <b>survive rebuild teardown</b>, so it cannot live on the progression row a rebuild
    ///     deletes. A small table of its own is the expected shape, which also keeps "no progression row means
    ///     a fresh shard" intact.
    /// </para>
    /// <para>
    ///     The default implementation throws <see cref="NotSupportedException" />. The daemon treats that as
    ///     "no stored floor" for every strategy except <see cref="AsyncOptions.SubscribeFromFirstRun" />, which
    ///     cannot work without it.
    /// </para>
    /// </remarks>
    Task<long?> FetchProjectionFloorAsync(string projectionName, string? tenantId, CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventDatabase)}.{nameof(FetchProjectionFloorAsync)} (jasperfx#809), so it cannot persist a projection start floor.");

    /// <summary>
    ///     jasperfx#809: store <paramref name="floor" /> as the projection's start floor <b>only if none is
    ///     stored yet</b>, and return the floor that is stored afterwards, which is the winner of any race.
    ///     Several nodes starting the same projection for the first time must all use the one stored value,
    ///     never their own locally captured high water.
    /// </summary>
    /// <remarks>See <see cref="FetchProjectionFloorAsync" /> for the key and the storage rule.</remarks>
    Task<long> TrySetProjectionFloorAsync(string projectionName, string? tenantId, long floor,
        CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventDatabase)}.{nameof(TrySetProjectionFloorAsync)} (jasperfx#809), so it cannot persist a projection start floor.");

    /// <summary>
    ///     jasperfx#809: the operator's override. Set the projection's start floor unconditionally, or clear it
    ///     with a null <paramref name="floor" />. A stored floor wins over a code-configured
    ///     <see cref="AsyncOptions.SubscribeFromSequence" /> or <see cref="AsyncOptions.SubscribeFromTime" /> for
    ///     this database, which is what lets one database be fixed without a deploy.
    /// </summary>
    /// <remarks>
    ///     Neither setting nor clearing reprocesses anything by itself. The next continuous start or rebuild
    ///     honours the new value: after a clear, the next rebuild starts from 0 (or the code-configured floor).
    /// </remarks>
    Task SetProjectionFloorAsync(string projectionName, string? tenantId, long? floor,
        CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventDatabase)}.{nameof(SetProjectionFloorAsync)} (jasperfx#809), so it cannot persist a projection start floor.");

    /// <summary>
    ///     jasperfx#1215 / #1222: the event-range mark stored under <paramref name="key" /> for
    ///     <paramref name="tenantId" /> (null for store-global), or null when none is stored. A stored-event rewrite
    ///     and a projection backfill keep their ceiling and their cursor here; see <see cref="EventRangeMarks" /> for
    ///     the keys.
    /// </summary>
    /// <remarks>
    /// <para>
    ///     Stored like the projection floors (<see cref="FetchProjectionFloorAsync" />): a small table of its own,
    ///     keyed by the string key and the tenant, that <b>survives rebuild teardown</b> and any cleaning of
    ///     projection progress. A store writes a cursor mark in the same transaction as the page it covers.
    /// </para>
    /// <para>
    ///     The default implementation throws <see cref="NotSupportedException" />, so a store that predates the
    ///     seam refuses a rewrite, a backfill and <see cref="AsyncOptions.SubscribeFromPriorVersionMark" />.
    /// </para>
    /// </remarks>
    Task<long?> FetchEventRangeMarkAsync(string key, string? tenantId, CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventDatabase)}.{nameof(FetchEventRangeMarkAsync)} (jasperfx#1222), so it cannot store event-range marks.");

    /// <summary>
    ///     jasperfx#1215 / #1222: store <paramref name="mark" /> under <paramref name="key" /> <b>only if none is
    ///     stored yet</b>, and return the mark that is stored afterwards, which is the winner of any race. A ceiling
    ///     is captured this way, so every node and job that asks uses the one stored value.
    /// </summary>
    /// <remarks>See <see cref="FetchEventRangeMarkAsync" /> for the key and the storage rule.</remarks>
    Task<long> TrySetEventRangeMarkAsync(string key, string? tenantId, long mark, CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventDatabase)}.{nameof(TrySetEventRangeMarkAsync)} (jasperfx#1222), so it cannot store event-range marks.");

    /// <summary>
    ///     jasperfx#1215 / #1222: set the mark under <paramref name="key" /> unconditionally, or clear it with a null
    ///     <paramref name="mark" />. This is how an operator rewinds a cursor or lets a new run capture a new ceiling.
    /// </summary>
    /// <remarks>
    ///     Neither setting nor clearing runs anything by itself. See <see cref="FetchEventRangeMarkAsync" /> for the
    ///     key and the storage rule.
    /// </remarks>
    Task SetEventRangeMarkAsync(string key, string? tenantId, long? mark, CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventDatabase)}.{nameof(SetEventRangeMarkAsync)} (jasperfx#1222), so it cannot store event-range marks.");

    /// <summary>
    ///     marten#6420: how far every version of a projection or subscription is in this database, one entry for each
    ///     shard that has progress.
    /// </summary>
    /// <remarks>
    ///     The default implementation picks them from <see cref="AllProjectionProgress" />. A store that can have
    ///     thousands of progression rows, one for each tenant, answers with a query for only this projection.
    /// </remarks>
    /// <param name="projectionName">The projection or subscription name, without its version.</param>
    async Task<IReadOnlyList<ProjectionPosition>> FetchProjectionPositionsAsync(string projectionName,
        CancellationToken token = default)
        => (await AllProjectionProgress(token).ConfigureAwait(false))
            .Select(x => ShardName.TryParse(x.ShardName, out var name) && name!.Name.EqualsIgnoreCase(projectionName)
                ? new ProjectionPosition(name, x.Sequence)
                : null)
            .OfType<ProjectionPosition>()
            .ToArray();

    /// <summary>
    ///     Persist the extended progression telemetry for a single projection/subscription shard —
    ///     heartbeat, agent status, pause reason, running node — onto the store's progression row for
    ///     <see cref="ShardState.ShardName" /> (the raw shard identity). This is the write half of the
    ///     extended progression tracking feature (<see cref="IEventStoreInstrumentation.ExtendedProgressionEnabled" />):
    ///     the daemon computes these values in process (agent status transitions, the ~10s heartbeat
    ///     timer) and drives this method through <see cref="Daemon.ExtendedProgressionWriter" />, so a
    ///     monitoring consumer polling the database (e.g. CritterWatch when the publishing node is down)
    ///     can see shard health without an in-process channel. See jasperfx#537.
    ///     <para>
    ///     Contract for implementations:
    ///     <list type="bullet">
    ///     <item>Best-effort telemetry. Never throw because the shard has no progression row yet.
    ///     Transient failures may throw; the caller logs at debug and never fails the shard.</item>
    ///     <item>A missing row depends on the state. A state carrying a <see cref="ShardState.Failure" />
    ///     creates the shard's progression row at the shard's start position, <c>max(state.Sequence, 0)</c>,
    ///     and writes the failure onto it, so a shard that pauses before its first commit still records why
    ///     (marten#6127, fisher#660). Every other state is update-only: with no row, it writes nothing. The
    ///     shard's first commit must still succeed over a row created this way, and must clear the failure
    ///     it carried.</item>
    ///     <item>Do NOT advance or regress <c>last_seq_id</c>-equivalent progression on an existing row.
    ///     Progression is owned by the projection batch commit; on an existing row this write updates only
    ///     the extended telemetry columns, so it can never race a concurrent batch commit into losing
    ///     progress.</item>
    ///     <item>jasperfx#565: persist <see cref="ShardState.Failure" /> when it is non-null, and CLEAR the
    ///     persisted failure when it is null on a <see cref="Daemon.ShardAction.Started" /> state — a
    ///     recovered shard must not keep reporting the reason it paused an hour ago. The classified fields
    ///     worth their own columns are <see cref="ShardFailure.Category" />,
    ///     <see cref="EventFailureDetails.Sequence" /> and <see cref="EventFailureDetails.EventTypeName" />
    ///     of <see cref="ShardFailure.Event" />, and the tenant; the rest of the reason text already rides
    ///     in the existing pause-reason column (<see cref="ShardFailure.Detail" /> is exactly what
    ///     <see cref="ShardState.PauseReason" /> carries).</item>
    ///     </list>
    ///     </para>
    ///     The default implementation is a graceful no-op so existing stores compile and degrade
    ///     silently until they implement the write (the established graceful-no-op pattern).
    /// </summary>
    /// <param name="state">
    ///     The published shard state carrying <see cref="ShardState.AgentStatus" />,
    ///     <see cref="ShardState.PauseReason" />, <see cref="ShardState.Failure" />,
    ///     <see cref="ShardState.LastHeartbeat" /> and
    ///     <see cref="ShardState.RunningOnNode" /> for the shard named by
    ///     <see cref="ShardState.ShardName" />.
    /// </param>
    /// <param name="token"></param>
    Task WriteExtendedProgressionAsync(ShardState state, CancellationToken token = default)
        => Task.CompletedTask;

    /// <summary>
    ///     Persist the extended progression telemetry for a batch of shards on ONE rented connection.
    ///     The <see cref="Daemon.ExtendedProgressionWriter" /> coalesces the heartbeat publications of
    ///     every shard on a database into one batch per flush interval and drives this overload, because
    ///     renting a connection per shard does not scale under per-tenant agent fan-out:
    ///     agents = projections × tenants, and one connection rent per agent per heartbeat interval drove
    ///     a sharded multi-tenant deployment to its database server's connection ceiling (jasperfx#553).
    ///     <para>
    ///     Same contract as the single-state overload: best-effort telemetry, never advance or
    ///     regress progression on an existing row, and create a missing row only for a state carrying a
    ///     <see cref="ShardState.Failure" />, at <c>max(state.Sequence, 0)</c>. The batch is at-most-one-state-per-shard
    ///     (the writer keeps only the latest state per shard between flushes), and it arrives ordered by
    ///     shard name so that two writers racing over the same rows can never take their locks in
    ///     opposite orders.
    ///     </para>
    ///     <para>
    ///     <b>One row per transaction — required, not an optimization.</b> Implementations MUST NOT fold
    ///     the batch into a single multi-row statement (an <c>UPDATE … FROM unnest(…)</c>, a
    ///     <c>VALUES</c> join, or several statements inside one explicit transaction). Such a statement
    ///     takes a row lock on every shard in the batch and holds all of them until it commits, so one
    ///     slow projection batch sitting on one row stalls the telemetry write of every OTHER shard on
    ///     the database behind it — and, transitively, whatever those shards were waiting to do. It was
    ///     measured (marten#5167): an unrelated shard's progress write, contending with nothing, timed
    ///     out after 4s queued behind a telemetry statement that had locked its row on the way to a
    ///     different, genuinely contended one. Rewritten as one autocommit statement per row the same
    ///     collision clears in ~1ms and only the genuinely contended row waits. Amortize the CONNECTION,
    ///     not the transaction: N single-row statements on one rented connection cost one rent and N
    ///     round trips, and answer jasperfx#553 in full.
    ///     </para>
    ///     <para>
    ///     Implementations should also skip rows whose telemetry is unchanged (e.g. a
    ///     <c>… AND (col IS DISTINCT FROM $n OR …)</c> guard). The progression table is small and hot,
    ///     and an unconditional <c>SET</c> gives every matched row a new tuple version on every flush;
    ///     each avoided rewrite is also an avoided row lock.
    ///     </para>
    ///     The default implementation degrades to the single-state overload per shard, which already
    ///     satisfies the one-row-per-transaction rule.
    /// </summary>
    /// <param name="states">
    ///     The latest published state per shard, at most one entry per shard name, ordered by shard name.
    /// </param>
    /// <param name="token"></param>
    async Task WriteExtendedProgressionAsync(IReadOnlyList<ShardState> states, CancellationToken token = default)
    {
        foreach (var state in states)
        {
            await WriteExtendedProgressionAsync(state, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Count the stored dead letter events for a single projection/subscription shard. With
    ///     <c>ApplyErrors</c> set to <c>Skip</c> (JasperFx's own continuous-run default; Marten 10, Polecat 6 and
    ///     Fisher 2 park a failing identity instead), a failed <c>Apply()</c> is
    ///     recorded as a <see cref="DeadLetterEvent" /> and the shard keeps advancing, so the
    ///     accumulation of these is the primary "this projection is unhealthy" signal.
    ///     The default implementation returns 0 as a stand-in; event stores that persist dead
    ///     letters should override this. See jasperfx#356.
    /// </summary>
    /// <param name="shard">The projection/subscription shard to count dead letters for.</param>
    /// <param name="token"></param>
    Task<long> CountDeadLetterEventsAsync(ShardName shard, CancellationToken token = default)
        => Task.FromResult(0L);

    /// <summary>
    ///     Fetch the stored dead letter event rows for a single projection/subscription shard — the
    ///     drill-in companion to <see cref="CountDeadLetterEventsAsync" />. Returns the most recent
    ///     failures first (by event sequence), paged via <paramref name="offset" /> /
    ///     <paramref name="limit" />. A null <paramref name="tenantId" /> spans every tenant sharing the
    ///     database; under <c>UseTenantPartitionedEvents</c> pass a tenant to scope to one partition (the
    ///     dead-letter table stays store-global but each row records the failing event's tenant).
    ///     The default implementation returns an empty list as a stand-in; event stores that persist
    ///     dead letters should override this. See CritterWatch#369.
    /// </summary>
    /// <param name="shard">The projection/subscription shard whose dead-letter rows to fetch.</param>
    /// <param name="tenantId">Tenant partition to scope to. Null spans the whole database.</param>
    /// <param name="offset">Number of rows to skip (paging).</param>
    /// <param name="limit">Maximum number of rows to return (paging).</param>
    /// <param name="token"></param>
    Task<IReadOnlyList<DeadLetterEvent>> QueryDeadLetterEventsAsync(ShardName shard, string? tenantId,
        int offset, int limit, CancellationToken token = default)
        => Task.FromResult<IReadOnlyList<DeadLetterEvent>>([]);

    /// <summary>
    ///     Fetch the stored dead letter event counts for this database, one row per shard
    ///     (<see cref="DeadLetterShardCount.ProjectionName" /> + <see cref="DeadLetterShardCount.ShardKey" />).
    ///     Mirrors the "give me every row" shape of <see cref="AllProjectionProgress(CancellationToken)" />.
    ///     The default implementation returns an empty list as a stand-in; event stores that
    ///     persist dead letters should override this. See jasperfx#356.
    /// </summary>
    /// <param name="token"></param>
    Task<IReadOnlyList<DeadLetterShardCount>> FetchDeadLetterCountsAsync(CancellationToken token = default)
        => Task.FromResult<IReadOnlyList<DeadLetterShardCount>>([]);

    /// <summary>
    ///     Fetch the stored dead letter event counts for a single tenant partition, one row per shard.
    ///     A null <paramref name="tenantId" /> is store-global and delegates to the tenant-less overload
    ///     (today's behavior). Under <c>UseTenantPartitionedEvents</c> the same shard accumulates dead
    ///     letters per tenant; event stores that implement per-tenant partitioning override this to group
    ///     by tenant and stamp <see cref="DeadLetterShardCount.TenantId" /> so a consumer keying by
    ///     <c>{ProjectionName}:{ShardKey}</c> no longer collapses the counts across tenants. The default
    ///     throws for a non-null tenant. See jasperfx#450.
    /// </summary>
    /// <param name="tenantId">Tenant partition to scope counts to. Null means store-global.</param>
    /// <param name="token"></param>
    Task<IReadOnlyList<DeadLetterShardCount>> FetchDeadLetterCountsAsync(string? tenantId,
        CancellationToken token = default)
        => tenantId == null
            ? FetchDeadLetterCountsAsync(token)
            : throw new NotSupportedException(
                "Per-tenant FetchDeadLetterCountsAsync is not implemented on this IEventDatabase. Use an event store that implements per-tenant partitioning.");

    /// <summary>
    ///     Read the current sequence + lifecycle state for a single (projection, tenant) cell directly
    ///     from the progression table, without spinning up an <see cref="Daemon.IProjectionDaemon" />.
    ///     Returns null when no row exists for the pair yet — e.g. the daemon has not yet observed this
    ///     projection for this tenant. A null <paramref name="tenantId" /> means store-global on a
    ///     non-tenanted store, or the default-tenant row on a tenanted store.
    ///     <para>
    ///     This is the targeted counterpart to <see cref="AllProjectionProgress(CancellationToken)" />,
    ///     which returns every row across every projection × tenant pair and leaves the caller to filter.
    ///     For a per-cell UI polling loop (e.g. 1Hz against a single visible batch) the targeted query is
    ///     materially cheaper.
    ///     </para>
    ///     The default implementation throws <see cref="NotSupportedException" /> rather than returning
    ///     null: null is the meaningful "no row yet" answer, so a store that simply has not implemented
    ///     this must not borrow it and report a live cell as absent. Event stores (Marten, Polecat)
    ///     override this against their progression table. See jasperfx#435.
    /// </summary>
    /// <param name="projectionName">Name of the projection whose cell to read.</param>
    /// <param name="tenantId">Tenant owning the cell. Null means store-global / default tenant.</param>
    /// <param name="token"></param>
    ValueTask<ProjectionProgressRow?> ReadProjectionProgressAsync(
        string projectionName,
        string? tenantId,
        CancellationToken token)
        => throw new NotSupportedException(
            "ReadProjectionProgressAsync is not implemented on this IEventDatabase. Use an event store (Marten or Polecat) that supports reading a single projection progression row.");

    /// <summary>
    ///     Exact per-cell progression read: look up the single progression row whose stored identity equals
    ///     <paramref name="name" />'s <see cref="ShardName.Identity" />. Unlike the
    ///     <see cref="ReadProjectionProgressAsync(string,string?,CancellationToken)" /> overload there is no
    ///     version/shard collapsing — the caller supplies the full <see cref="ShardName" /> it already holds
    ///     (for example a cell from <see cref="AllProjectionProgress(CancellationToken)" />), so a blue/green
    ///     deploy's versions, a sliced projection's shard keys, and per-tenant partitions each address their
    ///     own row unambiguously. A <see cref="ShardName.ShardKey" /> of <c>All</c> is the projection's global
    ///     cell, matching the store's "All means the whole projection" convention. Returns null when no row
    ///     exists for that identity yet.
    ///     <para>
    ///     Like the other overload the default implementation throws rather than returning null: null is the
    ///     meaningful "no row yet" answer and must not be borrowed by a store that has not implemented this.
    ///     Event stores (Marten, Polecat) override it against their progression table. See jasperfx#435.
    ///     </para>
    /// </summary>
    /// <param name="name">Full shard identity of the cell to read.</param>
    /// <param name="token"></param>
    ValueTask<ProjectionProgressRow?> ReadProjectionProgressAsync(
        ShardName name,
        CancellationToken token)
        => throw new NotSupportedException(
            "ReadProjectionProgressAsync is not implemented on this IEventDatabase. Use an event store (Marten or Polecat) that supports reading a single projection progression row.");

    // ---- marten#6003: parked identities ----

    /// <summary>
    ///     marten#6003: the parked identities this database holds, oldest first, for a monitor or the command line.
    ///     Works from any process. A database that doesn't park answers an empty list.
    /// </summary>
    Task<IReadOnlyList<ParkedIdentity>> FetchParkedIdentitiesAsync(ParkedIdentityQuery query,
        CancellationToken token = default)
        => Task.FromResult<IReadOnlyList<ParkedIdentity>>([]);

    /// <summary>
    ///     marten#6003: how many identities each shard holds parked, optionally for one tenant. A database that
    ///     doesn't park answers an empty list.
    /// </summary>
    Task<IReadOnlyList<ParkedShardCount>> FetchParkedCountsAsync(string? tenantId, CancellationToken token = default)
        => Task.FromResult<IReadOnlyList<ParkedShardCount>>([]);

    /// <summary>
    ///     marten#6003: record a durable replay or discard request on every parked row that matches. The node that
    ///     runs the shard picks it up on its heartbeat, so this works from any process, including one with no daemon.
    ///     Returns how many rows it marked.
    /// </summary>
    Task<int> RequestParkedActionAsync(ParkedActionRequest request, CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not park projection identities (marten#6003).");

    /// <summary>
    ///     marten#6003, daemon-internal: every parked row of one shard (its name, version, shard key, and its tenant
    ///     under tenant-partitioned events), read once when the shard starts. An empty answer should cost one indexed
    ///     read.
    /// </summary>
    Task<IReadOnlyList<ParkedIdentity>> LoadParkedIdentitiesAsync(ShardName shard, CancellationToken token = default)
        => Task.FromResult<IReadOnlyList<ParkedIdentity>>([]);

    /// <summary>
    ///     marten#6003, daemon-internal: the parked rows of one shard that carry a
    ///     <see cref="ParkedIdentity.RequestedAction" />, oldest request first. Read on the shard's heartbeat, and only
    ///     while the shard holds anything parked.
    /// </summary>
    Task<IReadOnlyList<ParkedIdentity>> LoadRequestedParkedActionsAsync(ShardName shard,
        CancellationToken token = default)
        => Task.FromResult<IReadOnlyList<ParkedIdentity>>([]);

    /// <summary>
    ///     marten#6003, daemon-internal: a replay or discard of a parked identity failed. Add one to its
    ///     <see cref="ParkedIdentity.ReplayAttempts" />, set <see cref="ParkedIdentity.LastAttemptAt" /> and
    ///     <see cref="ParkedIdentity.LastAttemptError" />, and clear its <see cref="ParkedIdentity.RequestedAction" />
    ///     so the heartbeat doesn't retry it until someone asks again. Written out of band and best effort: losing it
    ///     loses a counter, not data.
    /// </summary>
    Task RecordParkedReplayFailureAsync(ParkedIdentityKey key, DateTimeOffset attemptedAt, string error,
        CancellationToken token = default)
        => Task.CompletedTask;

    /// <summary>
    ///     marten#6003, daemon-internal: delete the slice index rows of one projection version that are at or below
    ///     <see cref="SliceIndexPruneRequest.DeleteThrough" /> and whose event is older than
    ///     <see cref="SliceIndexPruneRequest.OlderThan" />. Returns the highest sequence it deleted a row for, or null
    ///     when it deleted nothing; the daemon moves the index's start mark up to it. Runs on the shard's heartbeat, at
    ///     most once per <see cref="SliceIndexOptions.PruneInterval" />, for <see cref="SliceIndexRetention.ForParking" />.
    ///     A database without slice indexes answers null.
    /// </summary>
    Task<long?> PruneSliceIndexAsync(SliceIndexPruneRequest request, CancellationToken token = default)
        => Task.FromResult<long?>(null);

    /// <summary>
    ///     jasperfx#1571, daemon-internal: can <see cref="CopySliceIndexAsync" /> be called? False by default, and then a
    ///     new version's first rebuild writes its slice index itself, by sequence.
    /// </summary>
    bool SupportsCopyingSliceIndex => false;

    /// <summary>
    ///     jasperfx#1571, daemon-internal: copy the next rows of one projection version's slice index to another version,
    ///     and leave alone the ones that are already there. Called again with the answer as
    ///     <see cref="SliceIndexCopyRequest.AfterSequence" /> until that is the ceiling.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     All rows of one event are copied in one transaction or none of them: an event with some of its rows would pass
    ///     for one that has them all.
    ///     </para>
    ///     <para>
    ///     The old version may be running, and may be changed to another grouping during the copy. That sets its grouping
    ///     mark first and writes rows afterwards, so the mark and the rows have to come from one snapshot. Copy nothing
    ///     and answer null when the mark isn't <see cref="SliceIndexCopyRequest.Grouping" />, or when the old version has
    ///     no index in this database.
    ///     </para>
    /// </remarks>
    /// <returns>The sequence through which the rows are copied, and the ceiling when there are no more.</returns>
    Task<long?> CopySliceIndexAsync(SliceIndexCopyRequest request, CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IEventDatabase)}.{nameof(CopySliceIndexAsync)} (jasperfx#1571).");

    /// <summary>
    ///     jasperfx#1321: where a shard's rebuild by identity stands, or null when it has none. Works from any
    ///     process, also while no node runs the rebuild. The daemon reads it before it starts a shard, so it should
    ///     cost one indexed read.
    /// </summary>
    /// <remarks>
    ///     A rebuild is one plan per tenant, which is one plan everywhere but under conjoined tenancy. This is the
    ///     shard's plans as one status, by the rules of <see cref="RebuildByIdentityStatus.RollUp" />: with a single
    ///     plan that plan's, with several their sum, which a store can read with one aggregate over the shard's plan
    ///     rows. The shard doesn't start while it is unfinished. See <see cref="ReadRebuildByIdentityPlansAsync" /> for
    ///     each tenant's.
    /// </remarks>
    Task<RebuildByIdentityStatus?> ReadRebuildByIdentityStatusAsync(ShardName shard, CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not rebuild projections by identity (jasperfx#1321).");

    /// <summary>
    ///     jasperfx#1321: every plan of a shard's rebuild by identity, one for each tenant, or none. For a monitoring
    ///     tool that shows a conjoined rebuild tenant by tenant. By default the one status
    ///     <see cref="ReadRebuildByIdentityStatusAsync" /> answers, which is right wherever a rebuild is a single plan.
    /// </summary>
    async Task<IReadOnlyList<RebuildByIdentityStatus>> ReadRebuildByIdentityPlansAsync(ShardName shard,
        CancellationToken token = default)
        => await ReadRebuildByIdentityStatusAsync(shard, token).ConfigureAwait(false) is { } status ? [status] : [];

    /// <summary>
    ///     jasperfx#1569: every shard of this database with a rebuild by identity that is not completed, each as one
    ///     status by the rules of <see cref="RebuildByIdentityStatus.RollUp" />, as
    ///     <see cref="ReadRebuildByIdentityStatusAsync" /> answers for one shard. Abandoned rebuilds are included. One read
    ///     of the stored plans, for a monitoring tool. Empty when there are none.
    /// </summary>
    /// <exception cref="NotSupportedException">From the default implementation, on a database without rebuilds by identity.</exception>
    Task<IReadOnlyList<RebuildByIdentityStatus>> ReadUnfinishedRebuildsByIdentityAsync(CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not rebuild projections by identity (jasperfx#1569).");

    /// <summary>
    ///     jasperfx#1569: every projection definition this database has recorded, each name and version once, without
    ///     <see cref="Projections.Definitions.RecordedProjectionDefinition.Members" />, which
    ///     <see cref="IEventStore.FetchRecordedProjectionDefinitionsAsync" /> fills in. Empty when there are none.
    /// </summary>
    /// <exception cref="NotSupportedException">From the default implementation, on a database that records no definitions.</exception>
    Task<IReadOnlyList<Projections.Definitions.RecordedProjectionDefinition>> ReadRecordedProjectionDefinitionsAsync(
        CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not record projection definitions (jasperfx#1569).");
}
