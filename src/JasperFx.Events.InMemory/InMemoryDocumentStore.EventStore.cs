using System.Diagnostics;
using System.Diagnostics.Metrics;
using JasperFx.Descriptors;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using JasperFx.OpenTelemetry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JasperFx.Events.InMemory;

/// <summary>
/// The prototyping store as a <see cref="IEventStore"/> (jasperfx#985), so the store-agnostic helpers written
/// against it -- Bobcat's arrange and assert steps, <c>services.EventStore()</c> -- work on a stub-first app
/// before it has chosen Marten, Polecat or Fisher.
/// </summary>
/// <remarks>
/// <para>
/// One database, opened as a session on this store; the read-only tier is a session's <c>Events</c>, as on
/// Marten and Polecat. Inline projections run inside the commit. Async projections run on JasperFx's own daemon
/// when you build and start one with <see cref="BuildProjectionDaemonAsync(string?, ILogger?)"/>; nothing starts
/// it for you (jasperfx#1201).
/// </para>
/// </remarks>
public partial class InMemoryDocumentStore : IEventStore<IInMemoryDocumentSession, IInMemoryQuerySession>
{
    private readonly OpenTelemetryOptions _openTelemetry = new("JasperFx.Events.InMemory");
    private InMemoryEventDatabase? _database;
    private object? _databaseLock;
    private ProjectionRollouts? _rollouts;
    private object? _rolloutsLock;

    // jasperfx#1415: built exactly once, so every caller (and assertOwnDatabase) sees the same database
    internal InMemoryEventDatabase Database =>
        LazyInitializer.EnsureInitialized(ref _database, ref _databaseLock, () => new InMemoryEventDatabase(this));

    /// <summary>
    /// Release the projection versions registered with <see cref="AsyncOptions.StartWhenReleased" />, and see which
    /// are still held (marten#6420).
    /// </summary>
    public ProjectionRollouts ProjectionRollouts =>
        LazyInitializer.EnsureInitialized(ref _rollouts, ref _rolloutsLock,
            () => ProjectionRollouts.For(this,
                new InMemoryProjectionRolloutStorage(Events.TimeProvider), NullLogger.Instance));

    ProjectionRollouts? IEventStore.ProjectionRollouts => ProjectionRollouts;

    /// <summary>
    /// jasperfx#1575: the definition of every registered projection, inline and async. The generic interface
    /// answers from the async shards alone, so a store with inline projections answers from its graph.
    /// </summary>
    IReadOnlyList<JasperFx.Events.Projections.Definitions.ProjectionDefinition> IEventStore.ProjectionDefinitions()
        => Projections.ProjectionDefinitions();

    // ---- IEventStore ----

    /// <inheritdoc />
    public Task<EventStoreUsage?> TryCreateUsage(CancellationToken token)
    {
        var usage = new EventStoreUsage(Subject, this)
        {
            Database = new DatabaseUsage { Cardinality = DatabaseCardinality.Single }
        };

        // jasperfx#1102: left out, this reads as a store with no projections at all
        Projections.Describe(usage, this);

        return Task.FromResult<EventStoreUsage?>(usage);
    }

    /// <inheritdoc />
    public ValueTask<IProjectionDaemon> BuildProjectionDaemonAsync(string? tenantIdOrDatabaseIdentifier = null,
        ILogger? logger = null)
        => ValueTask.FromResult<IProjectionDaemon>(
            new Daemon.InMemoryProjectionDaemon(this, Database, logger ?? NullLogger.Instance));

    /// <inheritdoc />
    public ValueTask<IProjectionDaemon> BuildProjectionDaemonAsync(DatabaseId id)
        => BuildProjectionDaemonAsync();

    /// <inheritdoc />
    public Meter Meter => _openTelemetry.Meter;

    /// <inheritdoc />
    public ActivitySource ActivitySource => _openTelemetry.ActivitySource;

    /// <inheritdoc />
    public string MetricsPrefix => "inmemory";

    /// <inheritdoc />
    public DatabaseCardinality DatabaseCardinality => DatabaseCardinality.Single;

    /// <summary>Events are single-tenanted on the prototyping store.</summary>
    public bool HasMultipleTenants => false;

    /// <inheritdoc />
    public EventStoreIdentity Identity { get; } = new("main", "inmemory");

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<IEventDatabase>> AllDatabases()
        => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([Database]);

    /// <summary>
    /// The one database: every tenant's events live in it (jasperfx#1005).
    /// </summary>
    public ValueTask<IEventDatabase?> FindDatabaseForTenantAsync(string tenantId, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(tenantId);
        return ValueTask.FromResult<IEventDatabase?>(Database);
    }

    /// <summary>
    /// The read-only event store: a query session's <see cref="InMemoryEventOperations"/>, which is also the
    /// session's <see cref="IQueryEventStore"/>, so a caller can aggregate through it as on Marten.
    /// </summary>
    public IReadOnlyEventStore OpenReadOnlyEventStore() => QuerySession().Events;

    /// <summary>
    /// Every tenant's streams (jasperfx#1079). The prototyping store keeps every tenant in one list, so this is
    /// the tenant-less read with no session behind it.
    /// </summary>
    public IQueryable<StreamState> QueryStreamStatesForAllTenants()
        => InMemoryDocumentQueryable<StreamState>.Wrap(StreamStates(null).AsQueryable());

    /// <inheritdoc />
    public IReadOnlyList<Type> RegisteredAggregateTypes() => Projections.AllAggregateTypes().ToList();

    /// <inheritdoc />
    public Task CompactStreamAsync(Guid streamId, CancellationToken token = default)
        => throw InMemoryEventRegistry.NotSupported("Compacting a stream");

    /// <inheritdoc />
    public Task CompactStreamAsync(string streamKey, CancellationToken token = default)
        => throw InMemoryEventRegistry.NotSupported("Compacting a stream");

    // ---- IEventStore<TOperations, TQuerySession> ----

    IEventRegistry IEventStore<IInMemoryDocumentSession, IInMemoryQuerySession>.Registry => Events;

    /// <inheritdoc />
    public Type IdentityTypeForProjectedType(Type aggregateType) => IdentityTypeFor(aggregateType);

    /// <inheritdoc />
    public Type IdentityTypeFor(Type aggregateType)
        => InMemoryAggregateIdentity.ResolveIdType(aggregateType, Events.StreamIdentity);

    /// <inheritdoc />
    public NaturalKeyDefinition? FindNaturalKeyDefinition(Type aggregateType)
        => Projections.TryFindAggregate(aggregateType, out var projection) ? projection.NaturalKeyDefinition : null;

    /// <inheritdoc />
    public string DefaultDatabaseName => InMemoryEventDatabase.Name;

    /// <summary>
    /// The daemon's error handling for a continuous run. This is <c>Projections.Errors</c>; set it there
    /// (jasperfx#1267).
    /// </summary>
    [Obsolete("Use Projections.Errors, which is the same object. This store pauses on an error by default.")]
    public ErrorHandlingOptions ContinuousErrors => Projections.Errors;

    /// <summary>
    /// The daemon's error handling for a rebuild. This is <c>Projections.RebuildErrors</c>; set it there
    /// (jasperfx#1267).
    /// </summary>
    [Obsolete("Use Projections.RebuildErrors, which is the same object.")]
    public ErrorHandlingOptions RebuildErrors => Projections.RebuildErrors;

    ErrorHandlingOptions IEventStore<IInMemoryDocumentSession, IInMemoryQuerySession>.ContinuousErrors
        => ErrorHandlingOptions(ShardExecutionMode.Continuous);

    ErrorHandlingOptions IEventStore<IInMemoryDocumentSession, IInMemoryQuerySession>.RebuildErrors
        => ErrorHandlingOptions(ShardExecutionMode.Rebuild);

    /// <inheritdoc />
    public ErrorHandlingOptions ErrorHandlingOptions(ShardExecutionMode mode)
        => _isCopy ? Projections.Errors.ForCopy()
            : mode == ShardExecutionMode.Rebuild ? Projections.RebuildErrors : Projections.Errors;

    /// <summary>
    /// jasperfx#1256: the pipeline the async daemon builds each projection batch through, so a batch whose build fails
    /// transiently is built again. Nothing on this store fails transiently by itself, so the default is
    /// <see cref="Polly.ResiliencePipeline.Empty" />; set it to see how the daemon behaves with a real store's pipeline.
    /// </summary>
    public Polly.ResiliencePipeline ResiliencePipeline { get; set; } = Polly.ResiliencePipeline.Empty;

    /// <inheritdoc />
    public IReadOnlyList<AsyncShard<IInMemoryDocumentSession, IInMemoryQuerySession>> AllShards()
    {
        // Freezes and validates the registrations, which the first commit would otherwise be the one to do
        Projections.InlineProjections(this);
        return Projections.AllShards();
    }

    /// <inheritdoc />
    public TimeProvider TimeProvider => TimeProvider.System;

    /// <summary>There is no schema to create.</summary>
    public AutoCreate AutoCreateSchemaObjects => AutoCreate.None;

    /// <inheritdoc />
    public IInMemoryDocumentSession OpenSession(IEventDatabase database) => LightweightSession();

    /// <inheritdoc />
    public IInMemoryDocumentSession OpenSession(IEventDatabase database, string tenantId)
        => LightweightSession(tenantId);

    /// <inheritdoc />
    public async Task RewindSubscriptionProgressAsync(IEventDatabase database, string subscriptionName,
        CancellationToken token, long? sequenceFloor)
    {
        foreach (var name in withMembers(subscriptionName).ToArray())
        {
            if (sequenceFloor is null or 0)
            {
                await DeleteProjectionProgressAsync(database, name, token).ConfigureAwait(false);
            }
            else
            {
                await SetProgressionAsync(name, sequenceFloor.Value, token).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public Task RewindAgentProgressAsync(IEventDatabase database, string shardName, CancellationToken token,
        long sequenceFloor)
        => SetProgressionAsync(shardName, sequenceFloor, token);

    /// <inheritdoc />
    public Task TeardownExistingProjectionStateAsync(IEventDatabase database, string subscriptionName,
        CancellationToken token)
        => TeardownProjectionAsync(database, subscriptionName, token);

    /// <inheritdoc />
    public Task TeardownKeepingSliceIndexAsync(IEventDatabase database, string subscriptionName, string? tenantId,
        CancellationToken token)
        => tenantId == null
            ? TeardownProjectionAsync(database, subscriptionName, token, true)
            : throw new NotSupportedException("The in-memory store has no shards of a single tenant.");

    /// <inheritdoc />
    public Task DeleteProjectionProgressAsync(IEventDatabase database, string subscriptionName,
        CancellationToken token)
        => DeleteProgressionAsync(subscriptionName, token);

    /// <inheritdoc />
    public async ValueTask<IProjectionBatch<IInMemoryDocumentSession, IInMemoryQuerySession>> StartProjectionBatchAsync(
        EventRange range, IEventDatabase database, ShardExecutionMode mode, AsyncOptions projectionOptions,
        CancellationToken token)
    {
        // jasperfx#1321: the reference store holds a rebuild page's range to the contract of WritesProgression, so
        // that a store may read the events without looking
        if (range is { WritesProgression: false, Events: null })
        {
            throw new ArgumentException(
                $"The range of a page of a rebuild by identity has its events, or an empty list, and this one of '{range.ShardName.Identity}' has none.",
                nameof(range));
        }

        var batch = new Daemon.InMemoryProjectionBatch(this, mode, range.ReadGuard);
        await batch.RecordProgress(range).ConfigureAwait(false);
        return batch;
    }

    /// <inheritdoc />
    public IEventLoader BuildEventLoader(IEventDatabase database, ILogger loggerFactory, EventFilterable filtering,
        AsyncOptions shardOptions)
        => new Daemon.InMemoryEventLoader(this, filtering);

    /// <summary>jasperfx#1201: the store implements the per-identity rebuild seams.</summary>
    public bool SupportsIdentityRebuild => true;

    /// <inheritdoc />
    public bool SupportsIdentityRebuildInComposites => true;

    /// <inheritdoc />
    public Task<IReadOnlyList<IEvent>> LoadEventsForIdentityRebuildAsync(IEventDatabase database,
        IdentityRebuildEventRequest request, CancellationToken token)
        => Task.FromResult(EventsForIdentityRebuild(request));

    // ---- the reads behind the read-only tier ----

    // Everything but the tag (DCB) filters, which the prototyping store does not record
    internal const EventQueryFilters SupportedEventQueryFilters = EventQueryFilters.All & ~EventQueryFilters.Tags;

    internal PagedEvents QueryEvents(EventQuery query)
    {
        query.AssertFiltersAreSupported(SupportedEventQueryFilters);

        var typeNames = query.CombinedEventTypeNames();

        List<IEvent> matching;
        using (EnterReadGate())
        {
            matching = _events
                .Where(x => typeNames.Count == 0 || typeNames.Contains(x.EventTypeName))
                .Where(x => query.StreamId is null || streamIdMatches(x, query.StreamId))
                .Where(x => query.CorrelationId is null || x.CorrelationId == query.CorrelationId)
                .Where(x => query.CausationId is null || x.CausationId == query.CausationId)
                .Where(x => query.UserName is null || x.UserName == query.UserName)
                .Where(x => query.TenantId is null || x.TenantId == query.TenantId)
                .Where(x => query.TimestampFrom is null || x.Timestamp >= query.TimestampFrom.Value)
                .Where(x => query.TimestampTo is null || x.Timestamp <= query.TimestampTo.Value)
                .Where(x => query.SequenceFloor is null || x.Sequence >= query.SequenceFloor.Value)
                .Where(x => query.SequenceCeiling is null || x.Sequence <= query.SequenceCeiling.Value)
                .OrderBy(x => x.Sequence)
                .ToList();
        }

        // In long arithmetic, so a caller asking for "everything" with PageSize = int.MaxValue cannot overflow
        var pageNumber = Math.Max(query.PageNumber, 1);
        var pageSize = Math.Max(query.PageSize, 1);
        var skip = (long)(pageNumber - 1) * pageSize;

        var page = matching.Skip((int)Math.Min(skip, int.MaxValue)).Take(pageSize).ToList();

        // jasperfx#1318: the stored events are the appended ones and already hold every tag they were appended with,
        // so reading the tags back only has to turn "none" into an empty list. Done on the stored event: the change is
        // from null to empty, which every reader of Tags treats alike, and nothing tags an event once it is stored
        if (query.IncludeTags)
        {
            foreach (var @event in page.Where(x => x.Tags is null))
            {
                @event.ReplaceTags([]);
            }
        }

        return new PagedEvents
        {
            Events = page,
            TotalCount = matching.Count,
            PageNumber = pageNumber,
            PageSize = pageSize
        };
    }

    private bool streamIdMatches(IEvent @event, string streamId)
        => Events.StreamIdentity == StreamIdentity.AsGuid
            ? Guid.TryParse(streamId, out var id) && @event.StreamId == id
            : @event.StreamKey == streamId;

    internal IReadOnlyList<StreamState> StreamStates(string? tenantId)
    {
        using (EnterReadGate())
        {
            return _streams.Values
                .Where(x => tenantId is null || x.TenantId == tenantId)
                .Select(x => (x.Id is Guid id
                    ? new StreamState(id, x.Version, x.AggregateType, x.LastTimestamp, x.Created)
                    : new StreamState((string)x.Id, x.Version, x.AggregateType, x.LastTimestamp, x.Created))
                    .WithTenant(x.TenantId))
                .ToList();
        }
    }

    internal IReadOnlyList<T> EventData<T>(string? tenantId) where T : class
    {
        using (EnterReadGate())
        {
            return _events
                .Where(x => tenantId is null || x.TenantId == tenantId)
                .Where(x => x.EventType == typeof(T))
                .Select(x => (T)x.Data)
                .ToList();
        }
    }

    internal long HighestEventSequence()
    {
        using (EnterReadGate())
        {
            return _events.Count == 0 ? 0 : _events[^1].Sequence;
        }
    }

    internal long? EventSequenceFloorAt(DateTimeOffset timestamp)
    {
        using (EnterReadGate())
        {
            var below = _events.Where(x => x.Timestamp < timestamp).ToList();
            return below.Count == 0 ? null : below.Max(x => x.Sequence);
        }
    }

    // jasperfx#1150: events are held in sequence order, so the first match past the position is the lowest
    internal IReadOnlyList<PendingEventAge> FirstEventTimestampsAfter(
        IReadOnlyList<(string? TenantId, long Sequence)> positions)
    {
        using (EnterReadGate())
        {
            return positions
                .Select(p => new PendingEventAge(p.TenantId, p.Sequence, _events
                    .FirstOrDefault(x => x.Sequence > p.Sequence && !x.IsArchived
                                         && (p.TenantId is null || x.TenantId == p.TenantId))?.Timestamp))
                .ToList();
        }
    }

    // jasperfx#1312: one pass of the sequence-ordered list per range. An inverted or zero-width range matches
    // nothing, so it counts 0 without a special case
    internal IReadOnlyList<EventRangeCount> CountEventsInRanges(
        IReadOnlyList<(string? TenantId, long After, long UpTo)> ranges)
    {
        using (EnterReadGate())
        {
            return ranges
                .Select(r => new EventRangeCount(r.TenantId, r.After, r.UpTo, _events
                    .LongCount(x => x.Sequence > r.After && x.Sequence <= r.UpTo && !x.IsArchived
                                    && (r.TenantId is null || x.TenantId == r.TenantId))))
                .ToList();
        }
    }

    // jasperfx#1317: group the events' tags of one type by value, in the value's native order. A real store answers a
    // page from one index range scan; this one sorts every value, which is fine at the sizes it is meant for
    internal TagValuePage FetchTagValues(TagValueQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.AssertIsWellFormed();

        var registration = Events.TagTypes.RequireByTagName(query.TagName, nameof(query));

        List<(object Native, string Text, long Sequence)> tagged;
        using (EnterReadGate())
        {
            tagged = _events
                .Where(x => !x.IsArchived && (query.TenantId is null || x.TenantId == query.TenantId))
                .SelectMany(x => (x.Tags ?? []).Where(t => t.TagType == registration.TagType)
                    .Select(t => primitiveOf(registration, t.Value))
                    .Distinct()
                    .Select(v => (Native: v, Text: TagValueStringifier.Stringify(v), x.Sequence)))
                .ToList();
        }

        var after = query.After is null ? null : parseTagValue(registration, query.After);

        var values = tagged
            .Where(x => string.IsNullOrEmpty(query.Prefix)
                        || x.Text.StartsWith(query.Prefix, StringComparison.OrdinalIgnoreCase))
            .GroupBy(x => x.Native)
            .Select(g => (Native: g.Key, Summary: new TagValueSummary(g.First().Text, g.LongCount(),
                g.Min(x => x.Sequence), g.Max(x => x.Sequence))))
            .Where(x => after is null || NativeTagValueOrder.Instance.Compare(x.Native, after) > 0)
            .OrderBy(x => x.Native, NativeTagValueOrder.Instance)
            .Take(query.PageSize + 1)
            .Select(x => x.Summary)
            .ToList();

        // One value past the page says whether another page follows, so a full last page ends the walk
        if (values.Count <= query.PageSize) return new TagValuePage(values, null);

        values.RemoveAt(values.Count - 1);
        return new TagValuePage(values, values[^1].Value);
    }

    private static object primitiveOf(ITagTypeRegistration registration, object value)
        => registration.TagType.IsInstanceOfType(value) ? registration.ExtractValue(value) : value;

    private static object parseTagValue(ITagTypeRegistration registration, string text)
    {
        // jasperfx#1453: the shared invariant codec, so a DateOnly After reads from its canonical yyyy-MM-dd
        var type = registration.SimpleType;
        return TagValueCodec.IsSupportedValueType(type)
            ? TagValueCodec.Parse(text, type)
            : Convert.ChangeType(text, type, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The native order of tag values: ordinal for text, each type's own comparison otherwise. What a database index
    /// on the value column sorts by, give or take collation.
    /// </summary>
    private sealed class NativeTagValueOrder : IComparer<object>
    {
        public static readonly NativeTagValueOrder Instance = new();

        public int Compare(object? x, object? y)
            => x is string a && y is string b ? string.CompareOrdinal(a, b) : Comparer<object>.Default.Compare(x, y);
    }
}

public partial class InMemoryDocumentStore
{
    /// <summary>
    /// jasperfx#1282, over the stream rows. This store does not archive streams, so
    /// <see cref="AggregateStreamStatsRequest.IncludeArchived" /> changes nothing.
    /// </summary>
    internal IReadOnlyList<AggregateStreamStats> AggregateStreamStats(AggregateStreamStatsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        StreamRow[] rows;
        using (EnterReadGate())
        {
            rows = _streams.Values
                .Where(x => request.TenantId is null || x.TenantId == request.TenantId)
                .ToArray();
        }

        return rows
            .GroupBy(x => x.AggregateType == null ? null : Events.AggregateAliasFor(x.AggregateType))
            .Select(group => new AggregateStreamStats(
                group.Key,
                Events.TryResolveAggregateType(group.Key),
                group.LongCount(),
                group.Sum(x => x.Version),
                group.Max(x => x.Version),
                request.LengthThresholds
                    .Select(threshold => new StreamLengthBucket(threshold, group.LongCount(x => x.Version >= threshold)))
                    .ToArray(),
                group.OrderByDescending(x => x.Version)
                    .Take(request.LongestStreams)
                    .Select(x => x.Id is Guid id
                        ? new AggregateStreamLength(id, null, x.TenantId, x.Version)
                        : new AggregateStreamLength(Guid.Empty, (string)x.Id, x.TenantId, x.Version))
                    .ToArray()))
            .ToList();
    }
}

internal static class StreamStateTenantExtensions
{
    public static StreamState WithTenant(this StreamState state, string? tenantId)
    {
        state.TenantId = tenantId;
        return state;
    }
}
