using System.Diagnostics.CodeAnalysis;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Fetching;

namespace JasperFx.Events;

[UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
    Justification = "Interface-level: default-interface-implementation members (BuildEvent, AddEventType, AggregateTypeFor) reflect on event Type / aggregate-id Type for envelope construction. Both flow in from caller registration and are preserved.")]
[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
    Justification = "Interface-level: BuildEvent / AddEventType use Type.MakeGenericType to construct Event<T> envelopes — runtime code generation. AOT consumers register concrete event types per the AOT publishing guide.")]
public interface IEventRegistry
{
    IEvent BuildEvent(object eventData);
    EventAppendMode AppendMode { get; set; }

    /// <summary>
    /// TimeProvider used for event timestamping metadata. Replace for controlling the timestamps
    /// in testing
    /// </summary>
    TimeProvider TimeProvider { get; set; }

    /// <summary>
    ///     Configure whether event streams are identified with Guid or strings
    /// </summary>
    StreamIdentity StreamIdentity { get; set; }

    /// <summary>
    ///     Makes the Guid stream ids JasperFx makes up itself: <c>StartStream</c> without an id, and the new
    ///     stream an <see cref="Tags.EventBoundary{T}" /> starts for an event no tag routes. The default is
    ///     <see cref="SequentialGuid.PostgresOrder" />. A store whose stream table is keyed by a SQL Server
    ///     <c>uniqueidentifier</c> answers <see cref="SequentialGuid.SqlServerOrder" />, so new streams append at
    ///     the right edge of that index.
    /// </summary>
    /// <remarks>
    ///     A store built on <see cref="EventOperationsBase" /> overrides
    ///     <see cref="EventOperationsBase.StreamIdGenerator" /> with the same answer.
    /// </remarks>
    IGuidGenerator StreamIdGenerator => SequentialGuid.PostgresOrder;

    Type AggregateTypeFor(string aggregateTypeName);
    string AggregateAliasFor(Type aggregateType);

    IEventType EventMappingFor(Type eventType);

    /// <summary>
    ///     Register an event type. This isn't strictly necessary for normal usage,
    ///     but can help with asynchronous projections where the daemon hasn't yet encountered
    ///     the event type
    /// </summary>
    /// <param name="eventType"></param>
    void AddEventType(Type eventType);
}

/// <summary>
/// Implemented by event registries that can automatically derive aggregators
/// </summary>
public interface IAggregationSourceFactory<TQuerySession>
{
    /// <summary>
    /// Try to create an aggregate source for the type TDoc
    /// </summary>
    /// <typeparam name="TDoc">The aggregate type</typeparam>
    /// <returns></returns>
    IAggregatorSource<TQuerySession>? Build<TDoc>();
}

[UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
    Justification = "Class-level: EventMappingFor uses CloseAndBuildAs to construct EventTypeData<T> envelopes via reflection. Event types are preserved by registration on the caller side per the AOT publishing guide.")]
[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
    Justification = "Class-level: CloseAndBuildAs uses MakeGenericType + Activator.CreateInstance — runtime code generation. AOT consumers should preregister event types via AddEventType for ahead-of-time delegate caching.")]
public partial class EventRegistry : IEventRegistry
{
    private ImHashMap<Type, IEventType> _eventTypes = ImHashMap<Type, IEventType>.Empty;

    private StreamIdentity _streamIdentity = StreamIdentity.AsGuid;

    public virtual StreamIdentity StreamIdentity
    {
        get => _streamIdentity;
        set => _streamIdentity = value;
    }

    private EventAppendMode _appendMode = EventAppendMode.Rich;

    public virtual EventAppendMode AppendMode
    {
        get => _appendMode;
        set => _appendMode = value;
    }

    [IgnoreDescription]
    public virtual TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <inheritdoc />
    /// <remarks>
    ///     A store keyed by a SQL Server <c>uniqueidentifier</c> sets this to <see cref="SequentialGuid.SqlServerOrder" />.
    /// </remarks>
    [IgnoreDescription]
    public virtual IGuidGenerator StreamIdGenerator { get; set; } = SequentialGuid.PostgresOrder;

    /// <summary>
    ///     Opt-in caching of aggregate snapshots between <c>FetchForWriting</c> calls. Disabled for
    ///     every aggregate type by default; see <see cref="CacheAggregatesForWriting{T}" />.
    /// </summary>
    [IgnoreDescription]
    public virtual AggregateWriteCacheOptions AggregateWriteCaching { get; } = new();

    /// <summary>
    ///     Event upcasting registrations — transformations from old stored event schemas to the
    ///     current CLR event types, applied by the store's read path. See
    ///     <see cref="Upcasting.UpcastingRegistry" /> for the resolution semantics a store must
    ///     honor, including the marten#4680 authority rule.
    /// </summary>
    [IgnoreDescription]
    public virtual Upcasting.UpcastingRegistry Upcasters { get; } = new();

    /// <summary>
    ///     jasperfx#1222: whether a host that runs long-running jobs, Wolverine, is managing this store. Wolverine's
    ///     integrations set it. A store refuses a projection <c>Backfill(...)</c> declaration at startup when it is
    ///     false, because a backfill only runs as a Wolverine job.
    /// </summary>
    [IgnoreDescription]
    public bool HasJobHost { get; set; }

    /// <summary>
    ///     Keep recently fetched snapshots of <typeparamref name="T" /> in a node-local cache so that
    ///     a subsequent <c>FetchForWriting</c> can skip loading the stored snapshot and read only the
    ///     events after it. Effectively an identity map for aggregates with a lifetime longer than a
    ///     session.
    ///     <para>
    ///     The cached snapshot is only ever a <em>baseline</em>: the stream version and any newer
    ///     events are still read from the database on every call, and the optimistic concurrency
    ///     assertion on append is untouched. A stale entry therefore costs a larger delta query,
    ///     never a wrong aggregate and never a suppressed concurrency failure. See
    ///     <see cref="IAggregateWriteCache" /> for the full semantics.
    ///     </para>
    ///     <para>
    ///     Worth enabling where one stream is fetched for writing repeatedly, which is where the
    ///     removed snapshot load is a real share of the round. On an aggregate written once it is
    ///     only overhead, which is why this is per type rather than store-wide.
    ///     </para>
    /// </summary>
    /// <param name="sizeLimit">
    ///     Maximum number of cached aggregates, when the default cache is built. Ignored once a cache
    ///     has been resolved, and ignored entirely when
    ///     <see cref="AggregateWriteCacheOptions.Cache" /> is supplied.
    /// </param>
    public virtual void CacheAggregatesForWriting<T>(int sizeLimit = 1000) where T : class
    {
        AggregateWriteCaching.SizeLimit = sizeLimit;
        AggregateWriteCaching.Enable(typeof(T));
    }

    /// <summary>
    ///     Wrap event data in its <see cref="IEvent" /> envelope, carrying its event type names and its tags. An
    ///     envelope that is already built, one a caller made with <c>BuildEvent</c> and stamped headers onto, say, is
    ///     handed back as it is, with its type names set from its mapping and its tags applied (jasperfx#1533). Every
    ///     store used to override this method to do that one thing, and the overrides then had to repeat the rest.
    /// </summary>
    public virtual IEvent BuildEvent(object eventData)
    {
        if (eventData == null)
        {
            throw new ArgumentNullException(nameof(eventData));
        }

        if (eventData is IEvent e)
        {
            var mapping = EventMappingFor(e.EventType);
            e.EventTypeName = mapping.EventTypeName;
            e.DotNetTypeName = mapping.DotNetTypeName;

            // Idempotent, so an event a boundary already built comes through here again unchanged
            ApplyEventTags(e);
            return e;
        }

        // A C# union is stored as its active case, so each case gets its own event type name and the
        // stored JSON (which STJ writes as the bare case anyway) can be read back by that name.
        eventData = UnionTypes.Unwrap(eventData);

        var info = EventMappingFor(eventData.GetType());
        var wrapped = info.Wrap(eventData);

        // jasperfx#1342 / #1343: [DcbTag] members and tag rules, applied wherever an event is built
        ApplyEventTags(wrapped);

        return wrapped;
    }

    public virtual IEventType EventMappingFor(Type eventType)
    {
        if (_eventTypes.TryFind(eventType, out var info))
        {
            return info;
        }

        var built = typeof(EventTypeData<>).CloseAndBuildAs<IEventType>(eventType);

        // jasperfx#1415: a CAS, and the first mapping in wins. Two BuildEvent calls racing on a new event type used
        // to build two mappings and keep whichever was written last, so anything done to the other one was lost.
        while (true)
        {
            var current = Volatile.Read(ref _eventTypes);
            if (current.TryFind(eventType, out var winner))
            {
                return winner;
            }

            if (ReferenceEquals(Interlocked.CompareExchange(ref _eventTypes, current.AddOrUpdate(eventType, built), current),
                    current))
            {
                break;
            }
        }

        RegisterDotNetTypeNames(built);

        return built;
    }

    public virtual void AddEventType(Type eventType)
    {
        // A union is never stored as itself (BuildEvent unwraps it), so registering one means
        // registering each of its cases.
        foreach (var type in eventType.ExpandToCaseTypes())
        {
            EventMappingFor(type);
        }
    }

    /// <summary>
    ///     The aggregate type recorded under an alias. Throws for an alias this deployment does not know;
    ///     use <see cref="TryResolveAggregateType" /> on a read path that has to tolerate one.
    /// </summary>
    public virtual Type AggregateTypeFor(string aggregateTypeName)
    {
        return TryResolveAggregateType(aggregateTypeName)
               ?? throw new ArgumentOutOfRangeException(nameof(aggregateTypeName),
                   $"Unknown aggregate type name '{aggregateTypeName}'.");
    }

    /// <summary>
    ///     The alias an aggregate type is persisted under, cached per type. The name itself comes from
    ///     <see cref="AliasFor" />, which is what a store overrides.
    /// </summary>
    /// <remarks>
    ///     Still virtual because it always was, but overriding it now opts out of the cache and of the
    ///     alias-to-type half too: <see cref="AggregateTypeFor" /> and
    ///     <see cref="TryResolveAggregateType" /> only know what came through here.
    /// </remarks>
    public virtual string AggregateAliasFor(Type aggregateType)
    {
        var alias = _aliasByAggregateType.GetOrAdd(aggregateType,
            static (type, registry) => registry.AliasFor(type), this);

        // First one seen wins: an alias is a persisted name, so two types that share one is an ambiguity
        // in the stored data that this cache has no way to resolve.
        _aggregateTypeByAlias.TryAdd(alias, aggregateType);

        return alias;
    }
}

public abstract class EventTypeData
{
    protected EventTypeData(Type eventType)
    {
        EventType = eventType;
        EventTypeName = eventType.GetEventTypeName();
        DotNetTypeName = $"{eventType.FullName}, {eventType.Assembly.GetName().Name}";
    }

    public Type EventType { get; }

    public string DotNetTypeName { get; set; }
    public string EventTypeName { get; set; }

    public string Alias => EventTypeName;
}

public class EventTypeData<T> : EventTypeData, IEventType where T : notnull
{
    public EventTypeData() : base(typeof(T))
    {
    }

    public IEvent Wrap(object data)
    {
        return new Event<T>((T)data) { EventTypeName = EventTypeName, DotNetTypeName = DotNetTypeName };
    }
}
