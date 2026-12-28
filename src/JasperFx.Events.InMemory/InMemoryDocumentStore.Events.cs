using JasperFx.Events.Appending;
using JasperFx.Events.Tags;
using JasperFx.Events.Daemon;
using JasperFx.MultiTenancy;

namespace JasperFx.Events.InMemory;

/// <summary>
/// The event half of the in-memory prototyping store (jasperfx#964): streams and events held in memory,
/// appended inside the same all-or-nothing commit as the documents.
/// </summary>
public partial class InMemoryDocumentStore
{
    // Both guarded by the commit gate, for reads as well as writes: a reader must never see half a commit.
    private readonly Dictionary<object, StreamRow> _streams = new();
    private readonly List<IEvent> _events = new();

    /// <summary>
    /// The event configuration: stream identity (<see cref="StreamIdentity.AsGuid"/> by default), event
    /// types, and which metadata is recorded on events.
    /// </summary>
    public InMemoryEventRegistry Events { get; } = new();

    private Projections.InMemoryProjectionGraph? _projections;
    private object? _projectionsLock;

    /// <summary>
    /// The projections registered on the store, and the source of the aggregators live aggregation folds
    /// with (jasperfx#964).
    /// </summary>
    /// <remarks>
    /// The async daemon reads its error handling from <c>Projections.Errors</c> (a continuous run) and
    /// <c>Projections.RebuildErrors</c> (a rebuild), as on Marten, Polecat and Fisher. This store's default for a
    /// continuous run is to pause the shard on an apply or serialization error, where JasperFx's own default skips:
    /// a prototyping store should stop loudly. Set <c>Projections.Errors.ApplyErrors</c> to
    /// <see cref="ProjectionErrorAction.Skip"/> or <see cref="ProjectionErrorAction.Park"/> to change it
    /// (jasperfx#1267).
    /// </remarks>
    // jasperfx#1415: built exactly once. Host start, the daemon and the first session can all get here first, and a
    // `??=` built one graph for each of them and kept the last, so registrations made on the others were lost.
    public Projections.InMemoryProjectionGraph Projections =>
        LazyInitializer.EnsureInitialized(ref _projections, ref _projectionsLock, buildProjections);

    private Projections.InMemoryProjectionGraph buildProjections()
    {
        var projections = new Projections.InMemoryProjectionGraph(Events);

        // jasperfx#1267: the in-memory store pauses by default where JasperFx's ProjectionGraph skips, the same
        // way Marten, Polecat and Fisher set Park on top of it.
        projections.Errors.ApplyErrors = ProjectionErrorAction.Pause;
        projections.Errors.SerializationErrors = ProjectionErrorAction.Pause;
        projections.Errors.SkipUnknownEvents = false;

        // Self-aggregating types with a source-generated evolver are reported by AllAggregateTypes() without
        // being registered, as on Marten, Polecat and Fisher.
        projections.DiscoverGeneratedEvolvers(AppDomain.CurrentDomain.GetAssemblies());

        return projections;
    }

    /// <summary>One stream. Immutable, so a shallow copy of <see cref="_streams"/> is a full snapshot.</summary>
    internal sealed record StreamRow(
        object Id,
        long Version,
        Type? AggregateType,
        DateTimeOffset Created,
        DateTimeOffset LastTimestamp,
        string TenantId);

    internal object StreamKeyFor(StreamAction stream)
        => Events.StreamIdentity == StreamIdentity.AsGuid ? stream.Id : stream.Key!;

    /// <summary>
    /// Append a unit of work's streams. Called from inside <see cref="CommitAtomicallyAsync"/>, so any throw
    /// here -- a collision, a stale expected version -- rolls back the documents and every stream.
    /// </summary>
    /// <remarks>
    /// On the same decision table as the stores that number events client-side (jasperfx#1051), which is what
    /// puts that table under the compliance suites in this repository. The commit gate is what makes the
    /// reads below safe to plan from.
    /// </remarks>
    internal void AppendStreams(IReadOnlyCollection<StreamAction> streams, IMetadataContext session)
    {
        // StreamAction.AddEvent stamped the stream's tenant at the time the event was added, and the plan
        // only fills an EMPTY tenant -- so the session's tenant is applied here explicitly.
        foreach (var @event in streams.SelectMany(x => x.Events))
        {
            @event.TenantId = session.TenantId;
        }

        var eventCount = _events.Count;

        var plan = ClientSideAppendPlanner.Plan(streams, rowFor, new ClientSideAppendContext
        {
            Metadata = session,
            Timestamp = Events.TimeProvider.GetUtcNow(),
            Tenancy = TenancyStyle.Single,

            // Rich whatever the registry says: this store is its own database, so nothing assigns a
            // sequence behind the plan's back for a Quick mode to read back.
            AppendMode = EventAppendMode.Rich,
            ReservedSequences = Enumerable.Range(1, streams.Sum(x => x.Events.Count))
                .Select(i => (long)eventCount + i)
                .ToArray()
        });

        plan.Apply();

        foreach (var write in plan.Writes)
        {
            var stream = write.Stream;
            var key = StreamKeyFor(stream);

            _events.AddRange(stream.Events);

            var last = stream.Events[^1].Timestamp;
            _streams[key] = _streams.TryGetValue(key, out var row)
                ? row with
                {
                    Version = stream.Version,
                    LastTimestamp = last,
                    AggregateType = row.AggregateType ?? stream.AggregateType
                }
                : new StreamRow(key, stream.Version, stream.AggregateType, stream.Events[0].Timestamp, last,
                    session.TenantId);
        }
    }

    private StreamRowSnapshot rowFor(StreamAction stream)
        => _streams.TryGetValue(StreamKeyFor(stream), out var row)
            ? StreamRowSnapshot.Live(row.Version)
            : StreamRowSnapshot.Missing;

    internal long? CurrentVersion(object streamKey)
    {
        using (EnterReadGate())
        {
            return _streams.TryGetValue(streamKey, out var row) ? row.Version : null;
        }
    }

    internal StreamState? StreamStateFor(object streamKey)
    {
        using (EnterReadGate())
        {
            if (!_streams.TryGetValue(streamKey, out var row)) return null;

            return streamKey is Guid id
                ? new StreamState(id, row.Version, row.AggregateType, row.LastTimestamp, row.Created)
                : new StreamState((string)streamKey, row.Version, row.AggregateType, row.LastTimestamp, row.Created);
        }
    }

    internal IReadOnlyList<IEvent> EventsFor(object streamKey, long version, DateTimeOffset? timestamp,
        long fromVersion)
    {
        using (EnterReadGate())
        {
            return _events
                .Where(x => streamKey is Guid id ? x.StreamId == id : x.StreamKey == (string)streamKey)
                .Where(x => version <= 0 || x.Version <= version)
                .Where(x => fromVersion <= 0 || x.Version >= fromVersion)
                .Where(x => timestamp is null || x.Timestamp <= timestamp.Value)
                .OrderBy(x => x.Version)
                .ToList();
        }
    }

    internal IEvent? EventById(Guid eventId)
    {
        using (EnterReadGate())
        {
            return _events.FirstOrDefault(x => x.Id == eventId);
        }
    }

    // ---- Dynamic Consistency Boundary (jasperfx#1343) ----

    /// <summary>
    /// Every committed event matching any of the query's conditions, in sequence order: an OR of (tag, optional event
    /// type) conditions, as <see cref="EventTagQuery" /> defines.
    /// </summary>
    internal IReadOnlyList<IEvent> QueryByTags(EventTagQuery query)
    {
        var conditions = resolve(query);

        using (EnterReadGate())
        {
            return _events.Where(e => conditions.Any(c => c.Matches(e))).OrderBy(x => x.Sequence).ToList();
        }
    }

    /// <summary>
    /// The events a boundary reads, and the position its check starts from, in one read: the highest sequence it read,
    /// or under <see cref="DcbConflictsIgnoreEventTypes" /> the highest sequence of any event carrying one of the
    /// query's tag values, read or not. Otherwise an unselected event that landed before the read would conflict with
    /// every later boundary over the tag, forever.
    /// </summary>
    internal (IReadOnlyList<IEvent> Events, long LastSeenSequence) ReadBoundary(EventTagQuery query)
    {
        var conditions = resolve(query);

        using (EnterReadGate())
        {
            var events = _events.Where(e => conditions.Any(c => c.Matches(e))).OrderBy(x => x.Sequence).ToList();
            var lastSeen = events.Count == 0 ? 0 : events[^1].Sequence;

            if (DcbConflictsIgnoreEventTypes)
            {
                foreach (var @event in _events)
                {
                    if (@event.Sequence > lastSeen && conditions.Any(c => c.Matches(@event, true)))
                    {
                        lastSeen = @event.Sequence;
                    }
                }
            }

            return (events, lastSeen);
        }
    }

    /// <summary>
    /// Check DCB boundaries by tag value alone, ignoring the event types a condition names (Marten's and Polecat's
    /// <c>DcbConflictScope.TagValue</c>). Off: the store checks the DCB specification's append condition. Internal,
    /// and only there so the shared compliance suites can run their TagValue conflict scope axis against the reference
    /// store (marten#6412).
    /// </summary>
    internal bool DcbConflictsIgnoreEventTypes { get; set; }

    /// <summary>
    /// Refuse a commit when any of its boundaries moved: a committed event above the sequence the boundary read
    /// matches its query. Called from inside the commit, which holds the gate.
    /// </summary>
    internal void AssertBoundariesHold(IReadOnlyList<(EventTagQuery Query, long LastSeenSequence)> boundaries)
    {
        foreach (var (query, lastSeen) in boundaries)
        {
            var conditions = resolve(query);

            IEvent? first = null;
            var moved = new List<EventTag>();

            foreach (var @event in _events)
            {
                if (@event.Sequence <= lastSeen) continue;

                var matched = false;
                foreach (var condition in conditions)
                {
                    if (!condition.Matches(@event, DcbConflictsIgnoreEventTypes)) continue;

                    matched = true;
                    var tag = new EventTag(condition.Condition.TagType, condition.Condition.TagValue);
                    if (!moved.Contains(tag)) moved.Add(tag);
                }

                if (matched && (first == null || @event.Sequence < first.Sequence)) first = @event;
            }

            if (first != null)
            {
                throw new DcbConcurrencyException(query, lastSeen, first.Sequence, moved, first.EventTypeName);
            }
        }
    }

    /// <summary>
    /// Tag every committed event <paramref name="matches" /> accepts that does not carry the tag yet, undone if the
    /// commit fails.
    /// </summary>
    internal void AssignTag(Func<IEvent, bool> matches, EventTag tag, InMemoryChangeSet changes)
    {
        var registration = Events.FindTagType(tag.TagType)!;
        var value = registration.ExtractValue(tag.Value);

        foreach (var @event in _events.Where(matches).ToArray())
        {
            if (@event.Tags is { } tags && tags.Any(x => x.TagType == tag.TagType
                                                          && Equals(registration.ExtractValue(x.Value), value)))
            {
                continue;
            }

            var before = @event.Tags?.ToArray();
            @event.AddTag(tag);
            changes.OnUndo(() => @event.ReplaceTags(before ?? []));
        }
    }

    private IReadOnlyList<TagCondition> resolve(EventTagQuery query)
    {
        var conditions = new List<TagCondition>(query.Conditions.Count);
        foreach (var condition in query.Conditions)
        {
            var registration = Events.FindTagType(condition.TagType)
                               ?? throw new InvalidOperationException(
                                   $"Tag type '{condition.TagType.Name}' is not registered on this event store. "
                                   + $"Call RegisterTagType<{condition.TagType.Name}>() before querying by it.");

            conditions.Add(new TagCondition(condition, registration));
        }

        return conditions;
    }

    private sealed class TagCondition(EventTagQueryCondition condition, ITagTypeRegistration registration)
    {
        private readonly object _value = registration.TagType.IsInstanceOfType(condition.TagValue)
            ? registration.ExtractValue(condition.TagValue)
            : condition.TagValue;

        public EventTagQueryCondition Condition => condition;

        public bool Matches(IEvent @event, bool ignoreEventType = false)
        {
            if (!ignoreEventType && condition.EventType != null && @event.EventType != condition.EventType) return false;
            if (@event.Tags is not { Count: > 0 } tags) return false;

            foreach (var tag in tags)
            {
                if (tag.TagType != condition.TagType) continue;

                var value = registration.TagType.IsInstanceOfType(tag.Value)
                    ? registration.ExtractValue(tag.Value)
                    : tag.Value;

                if (Equals(value, _value)) return true;
            }

            return false;
        }
    }
}
