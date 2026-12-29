using System.Reflection;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;

namespace JasperFx.Events.InMemory.Projections;

/// <summary>
/// A projection that runs against the in-memory prototyping store (jasperfx#964).
/// </summary>
public interface IInMemoryProjection : IJasperFxProjection<IInMemoryDocumentSession>;

/// <summary>
/// The projections registered on the in-memory prototyping store (jasperfx#964), and the source of the
/// aggregators that live aggregation (<c>AggregateStreamAsync</c>, <c>FetchForWriting</c>,
/// <c>FetchLatest</c>) folds with.
/// </summary>
/// <remarks>
/// Inline projections run inside the session's all-or-nothing commit, so a projection that throws rolls back
/// the events and documents of the same unit of work. Async projections run only while a daemon built with
/// <see cref="InMemoryDocumentStore.BuildProjectionDaemonAsync(string?, Microsoft.Extensions.Logging.ILogger?)"/>
/// is running; nothing starts one for you (jasperfx#1201).
/// </remarks>
public class InMemoryProjectionGraph
    : ProjectionGraph<IInMemoryProjection, IInMemoryDocumentSession, IInMemoryQuerySession>
{
    private readonly InMemoryEventRegistry _events;
    private readonly object _freezeLock = new();

    // jasperfx#1413: the inline runners and the snapshot of All they were built from, published together so a
    // reader can never pair one snapshot's runners with another's count.
    private FrozenInline? _inline;
    private List<IProjectionSource<IInMemoryDocumentSession, IInMemoryQuerySession>>? _tagDiscoverySource;
    private int _tagDiscoveryCount = -1;

    private sealed record FrozenInline(
        List<IProjectionSource<IInMemoryDocumentSession, IInMemoryQuerySession>> Source,
        int Count,
        IInlineProjection<IInMemoryDocumentSession>[] Inline)
    {
        public bool IsCurrentFor(List<IProjectionSource<IInMemoryDocumentSession, IInMemoryQuerySession>> all)
            => ReferenceEquals(Source, all) && Count == all.Count;
    }

    internal InMemoryProjectionGraph(InMemoryEventRegistry events) : base(events, "inmemory")
    {
        _events = events;
    }

    /// <inheritdoc />
    /// <remarks>The in-memory store keeps its rollouts in <see cref="InMemoryProjectionRolloutStorage" />.</remarks>
    protected override bool CanStoreRollouts => true;

    /// <inheritdoc />
    protected override string? ShardCountRefusal => null;

    /// <inheritdoc />
    protected override void onAddProjection(object projection)
    {
        if (projection is ProjectionBase projectionBase)
        {
            foreach (var eventType in projectionBase.IncludedEventTypes)
            {
                _events.AddEventType(eventType);
            }
        }
    }

    /// <summary>
    /// Keep a self-aggregating document type up to date as a snapshot, folded from its stream's events, or, for a
    /// document marked <see cref="AggregateByTagAttribute"/> (jasperfx#1420), from every event carrying its tag.
    /// An <see cref="SnapshotLifecycle.Inline"/> snapshot is written in the same commit as the events; an
    /// <see cref="SnapshotLifecycle.Async"/> one by a daemon you start.
    /// </summary>
    public void Snapshot<T>(SnapshotLifecycle lifecycle) where T : notnull
    {
        if (typeof(T).CanBeCastTo<ProjectionBase>())
        {
            throw new InvalidOperationException(
                "Snapshot<T> is for self-aggregating document types. Register a projection class with " +
                $"Add() instead of {typeof(T).FullNameInCode()}.");
        }

        // jasperfx#1420: a document keyed by a DCB tag folds every event carrying the tag, not one stream's
        if (typeof(T).GetCustomAttribute<AggregateByTagAttribute>(false) is { } byTag)
        {
            Add(InMemoryAggregateIdentity.CreateSingleTagProjection(typeof(T), byTag.TagType),
                lifecycle == SnapshotLifecycle.Async ? ProjectionLifecycle.Async : ProjectionLifecycle.Inline);
            return;
        }

        // Closed over the aggregate's own identity type, the same rule live aggregation follows, or the
        // source-generated evolver for its Apply / Create methods does not match.
        var projection = InMemoryAggregateIdentity.CreateLiveProjection<T>(
            InMemoryAggregateIdentity.ResolveIdType(typeof(T), _events.StreamIdentity));

        Add(projection, lifecycle == SnapshotLifecycle.Async ? ProjectionLifecycle.Async : ProjectionLifecycle.Inline);
    }

    /// <summary>
    /// Declare a self-aggregating type for live aggregation. Nothing has to be registered for live
    /// aggregation on this store -- an aggregator is built the first time a type is folded -- so this only
    /// builds it now, and fails now rather than at the first fold if the type cannot be aggregated.
    /// </summary>
    public void LiveStreamAggregation<T>() where T : class => AggregatorFor<T>();

    /// <summary>
    /// Register a projection class: a <see cref="SingleStreamProjection{TDoc,TId}"/>,
    /// <see cref="MultiStreamProjection{TDoc,TId}"/> or <see cref="EventProjection"/>, or an
    /// <see cref="IInMemoryProjection"/>.
    /// </summary>
    public void Add(ProjectionBase projection, ProjectionLifecycle lifecycle)
    {
        // jasperfx#1222: a backfill only runs as a Wolverine job
        if (projection is IInMemoryBackfillSource { Backfills.Count: > 0 } && !_events.HasJobHost)
        {
            throw new InvalidOperationException(
                $"Projection {projection.Name} declares a backfill, which runs as a Wolverine long-running job, and " +
                "no job host manages this store. Integrate the store with Wolverine, or remove the Backfill(...) declaration.");
        }

        projection.Lifecycle = lifecycle;
        projection.AssembleAndAssertValidity();

        switch (projection)
        {
            case IProjectionSource<IInMemoryDocumentSession, IInMemoryQuerySession> source:
                Add(source, lifecycle);
                break;
            case IInMemoryProjection bare:
                Add(bare, lifecycle);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(projection),
                    $"'{projection.GetType().Name}' is not a projection for the in-memory prototyping store. Derive " +
                    "from one of the base classes in JasperFx.Events.InMemory.Projections, or implement " +
                    "IInMemoryProjection.");
        }
    }

    /// <summary>
    /// Register the strong-typed identity of each aggregate projection as a tag type when
    /// <see cref="EventRegistry.AutoDiscoverTagTypes" /> is on (jasperfx#1349). Projections can be added at any time on
    /// this store, so it runs again whenever there are new ones: before every session's first event is built, and
    /// before the registrations are validated.
    /// </summary>
    internal void DiscoverTagTypes()
    {
        if (!_events.AutoDiscoverTagTypes) return;

        lock (_freezeLock)
        {
            // One snapshot of All for the check, the discovery and the record of what was discovered. All is
            // copy-on-write, so a projection added meanwhile publishes a new list and the next call sees it.
            var all = All;
            if (ReferenceEquals(_tagDiscoverySource, all) && _tagDiscoveryCount == all.Count) return;

            _events.DiscoverTagTypesFrom(all);
            _tagDiscoverySource = all;
            _tagDiscoveryCount = all.Count;
        }
    }

    /// <summary>
    /// The inline projections every commit runs, frozen on first use: the registrations are validated
    /// once, and their inline runners built once.
    /// </summary>
    internal IReadOnlyList<IInlineProjection<IInMemoryDocumentSession>> InlineProjections(InMemoryDocumentStore store)
    {
        var frozen = Volatile.Read(ref _inline);
        if (frozen is not null && frozen.IsCurrentFor(All)) return frozen.Inline;

        lock (_freezeLock)
        {
            // jasperfx#1413: one snapshot of All for the runners and the record of what they cover. Reading All again
            // for the count, as this used to, recorded a projection added mid-build as frozen without a runner, and it
            // then never ran inline.
            var all = All;
            frozen = _inline;
            if (frozen is not null && frozen.IsCurrentFor(all)) return frozen.Inline;

            DiscoverTagTypes();
            AssertValidity(store);

            var inline = all.Where(x => x.Lifecycle == ProjectionLifecycle.Inline)
                .Select(x => x.BuildForInline())
                .ToArray();

            Volatile.Write(ref _inline, new FrozenInline(all, all.Count, inline));

            return inline;
        }
    }
}
