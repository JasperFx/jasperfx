using System.Diagnostics.CodeAnalysis;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.DependencyInjection;

namespace JasperFx.Events.Grouping;

/// <summary>
/// Structure to hold and help organize events in "slices" by identity to apply
/// to the matching aggregate document TDoc. Note that TDoc might be a marker type.
/// </summary>
/// <typeparam name="TDoc"></typeparam>
/// <typeparam name="TId"></typeparam>
[UnconditionalSuppressMessage("Trimming", "IL2087:DynamicallyAccessedMembers",
    Justification = "Class-level: generic type-argument TId flows into EventSlice<TDoc, TId>'s ValueTypeInfo path. Preserved by the registration boundary on the caller side.")]
public class SliceGroup<TDoc, TId> : IEventGrouping<TId> where TId : notnull
{
    public LightweightCache<TId, EventSlice<TDoc, TId>> Slices { get; }
    
    public string TenantId { get; }

    public SliceGroup(string tenantId)
    {
        TenantId = tenantId;
        Slices = new LightweightCache<TId, EventSlice<TDoc, TId>>(id => new EventSlice<TDoc, TId>(id, tenantId));
    }

    /// <summary>
    /// Really only for testing
    /// </summary>
    public SliceGroup() : this(StorageConstants.DefaultTenantId)
    {
    }

    /// <summary>
    ///     Add events to streams where each event of type TEvent applies to only
    ///     one stream
    /// </summary>
    /// <param name="singleIdSource"></param>
    /// <param name="events"></param>
    /// <typeparam name="TEvent"></typeparam>
    public void AddEvents<TEvent>(Func<TEvent, TId> singleIdSource, IEnumerable<IEvent> events) where TEvent : notnull
    {
        if (typeof(TEvent).Closes(typeof(IEvent<>)))
        {
            var matching = events.OfType<TEvent>();
            foreach (var @event in matching)
            {
                var id = singleIdSource(@event);
                AddEvent(id, (IEvent)@event);
            }
        }
        else if (typeof(TEvent) == typeof(IEvent))
        {
            foreach (var @event in events)
            {
                var id = singleIdSource((TEvent)@event);
                AddEvent(id, @event);
            }
        }
        else
        {
            var matching = events.OfType<IEvent<TEvent>>();
            foreach (var @event in matching)
            {
                var id = singleIdSource(@event.Data);
                AddEvent(id, @event);
            }
        }
    }

    /// <summary>
    ///     Apply "fan out" operations to the given TSource type that inserts an enumerable of TChild events right behind the
    ///     parent
    ///     event in the event stream just after any instance of the parent
    /// </summary>
    /// <param name="fanOutFunc"></param>
    /// <typeparam name="TSource"></typeparam>
    /// <typeparam name="TChild"></typeparam>
    public void FanOutOnEach<TSource, TChild>(Func<TSource, IEnumerable<TChild>> fanOutFunc) where TSource : notnull where TChild : notnull
    {
        foreach (var slice in Slices)
        {
            slice.FanOut(fanOutFunc);
        }
    }

    /// <summary>
    ///     Add events to multiple slices where each event of type TEvent may be related to many
    ///     different aggregates
    /// </summary>
    /// <param name="multipleIdSource"></param>
    /// <param name="events"></param>
    /// <typeparam name="TEvent"></typeparam>
    public void AddEvents<TEvent>(Func<TEvent, IEnumerable<TId>> multipleIdSource, IEnumerable<IEvent> events) where TEvent : notnull
    {
        if (typeof(TEvent).Closes(typeof(IEvent<>)))
        {
            var matching = events.OfType<TEvent>();
            foreach (var @event in matching)
            {
                foreach (var id in multipleIdSource(@event))
                {
                    AddEvent(id, (IEvent)@event);
                }
            }
        }
        else
        {
            var matching = events.OfType<IEvent<TEvent>>();
            foreach (var @event in matching)
            {
                foreach (var id in multipleIdSource(@event.Data))
                {
                    AddEvent(id, (IEvent)@event);
                }
            }
        }
    }

    /// <summary>
    ///     Add a single event to a single event slice by id
    /// </summary>
    /// <param name="id">The aggregate id</param>
    /// <param name="event"></param>
    public void AddEvent(TId id, IEvent @event)
    {
        if (id != null && !id.Equals(default(TId)))
        {
            Slices[id].AddEvent(@event);
        }

    }

    /// <summary>
    ///     Add many events to a single event slice by aggregate id
    /// </summary>
    /// <param name="id">The aggregate id</param>
    /// <param name="events"></param>
    public void AddEvents(TId id, IEnumerable<IEvent> events)
    {
        if (id != null && !id.Equals(default(TId)))
        {
            Slices[id].AddEvents(events);
        }
    }

    public void ApplyFanOutRules(List<IFanOutRule> fanoutRules)
    {
        foreach (var slice in Slices)
        {
            slice.ApplyFanOutRules(fanoutRules);
        }
    }

    // Used by composite projections to relay aggregate cache dependencies
    internal List<ISubscriptionExecution> Upstream { get; set; } = [];
    internal IStorageOperations? Operations { get; set; }

    // jasperfx#1573: set while a composite is rebuilt by identity, instead of Upstream
    internal CompositeRebuildView? RebuildView { get; set; }

    /// <summary>
    /// Apply "enrichment" to the event groups to add contextual inforation with data
    /// lookups from other data in the system or upstream projections
    /// </summary>
    /// <typeparam name="TEntity"></typeparam>
    /// <returns></returns>
    /// <exception cref="InvalidOperationException"></exception>
    public EntityStep<TEntity> EnrichWith<TEntity>()
    {
        if (Operations == null)
        {
            throw new InvalidOperationException("This method can only be used within projection execution");
        }

        RebuildView?.AssertFinished(typeof(TEntity));
        return new EntityStep<TEntity>(this, Operations);
    }
    
    private IAggregateCache<TEntityId, TEntity>? findCache<TEntityId, TEntity>()
    {
        if (RebuildView != null)
        {
            return RebuildView.TryFind<TEntityId, TEntity>(TenantId, out var finished) ? finished : null;
        }

        foreach (var execution in Upstream)
        {
            if (execution.TryGetAggregateCache<TEntityId, TEntity>(out var cache))
            {
                return cache.CacheFor(TenantId);
            }
        }

        return null;
    }

    /// <summary>
    /// Try to find the in-memory aggregate cache for an upstream stage of a composite projection
    /// that produces entities of type <typeparamref name="TEntity"/> keyed by
    /// <typeparamref name="TEntityId"/>. Useful inside <see cref="EnrichWith{TEntity}"/> /
    /// <c>EnrichUsingEntityQuery</c> callbacks when the calling stage needs to read the in-flight
    /// (uncommitted) output of an upstream stage by id without going to the database — a SQL query
    /// in the same composite batch will not see those writes until the batch flushes.
    /// </summary>
    /// <remarks>
    /// Returns <c>false</c> when no upstream stage of this composite is registered as producing
    /// entities of type <typeparamref name="TEntity"/>. Returns <c>true</c> with a per-tenant cache
    /// otherwise; callers should still treat the cache as a hint and fall back to other resolution
    /// strategies when <see cref="IAggregateCache{TKey,TItem}.TryFind"/> misses.
    /// </remarks>
    public bool TryFindUpstreamCache<TEntityId, TEntity>(
        [NotNullWhen(true)] out IAggregateCache<TEntityId, TEntity>? cache)
        where TEntityId : notnull
        where TEntity : notnull
    {
        cache = findCache<TEntityId, TEntity>();
        return cache != null;
    }

    public class EntityStep<TEntity>(SliceGroup<TDoc, TId> parent, IStorageOperations session, bool disposeAfterUse = false)
    {
        /// <summary>
        /// Service provider from the current session. Used by store-specific extensions
        /// (e.g. Marten's UsingStore&lt;T&gt;()) to resolve ancillary stores from DI.
        /// </summary>
        public IServiceProvider? Services => session.Services;

        /// <summary>
        /// On which event type can you find an identity of type TId for the entity TDoc?
        /// This can be a marker interface. Think of this as equivalent to the LINQ OfType<T>() operator
        /// </summary>
        /// <typeparam name="TEvent"></typeparam>
        /// <returns></returns>
        public EventStep<TEntity, TEvent> ForEvent<TEvent>() => new(parent, session, disposeAfterUse);

        /// <summary>
        /// On which event types can you find an identity for the entity TDoc?
        /// This can use marker interfaces. Think of this as equivalent to the LINQ OfType&lt;T&gt;() operator.
        /// </summary>
        /// <param name="eventTypes"></param>
        /// <returns></returns>
        public EventsStep<TEntity> ForEvents(params Type[] eventTypes) => new(parent, session, disposeAfterUse, eventTypes);

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3, TEvent4>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3), typeof(TEvent4));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3, TEvent4, TEvent5>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3), typeof(TEvent4), typeof(TEvent5));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3, TEvent4, TEvent5, TEvent6>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3), typeof(TEvent4), typeof(TEvent5),
                typeof(TEvent6));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3, TEvent4, TEvent5, TEvent6, TEvent7>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3), typeof(TEvent4), typeof(TEvent5),
                typeof(TEvent6), typeof(TEvent7));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3, TEvent4, TEvent5, TEvent6, TEvent7, TEvent8>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3), typeof(TEvent4), typeof(TEvent5),
                typeof(TEvent6), typeof(TEvent7), typeof(TEvent8));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3, TEvent4, TEvent5, TEvent6, TEvent7, TEvent8,
            TEvent9>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3), typeof(TEvent4), typeof(TEvent5),
                typeof(TEvent6), typeof(TEvent7), typeof(TEvent8), typeof(TEvent9));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3, TEvent4, TEvent5, TEvent6, TEvent7, TEvent8,
            TEvent9, TEvent10>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3), typeof(TEvent4), typeof(TEvent5),
                typeof(TEvent6), typeof(TEvent7), typeof(TEvent8), typeof(TEvent9), typeof(TEvent10));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3, TEvent4, TEvent5, TEvent6, TEvent7, TEvent8,
            TEvent9, TEvent10, TEvent11>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3), typeof(TEvent4), typeof(TEvent5),
                typeof(TEvent6), typeof(TEvent7), typeof(TEvent8), typeof(TEvent9), typeof(TEvent10),
                typeof(TEvent11));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3, TEvent4, TEvent5, TEvent6, TEvent7, TEvent8,
            TEvent9, TEvent10, TEvent11, TEvent12>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3), typeof(TEvent4), typeof(TEvent5),
                typeof(TEvent6), typeof(TEvent7), typeof(TEvent8), typeof(TEvent9), typeof(TEvent10),
                typeof(TEvent11), typeof(TEvent12));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3, TEvent4, TEvent5, TEvent6, TEvent7, TEvent8,
            TEvent9, TEvent10, TEvent11, TEvent12, TEvent13>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3), typeof(TEvent4), typeof(TEvent5),
                typeof(TEvent6), typeof(TEvent7), typeof(TEvent8), typeof(TEvent9), typeof(TEvent10),
                typeof(TEvent11), typeof(TEvent12), typeof(TEvent13));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3, TEvent4, TEvent5, TEvent6, TEvent7, TEvent8,
            TEvent9, TEvent10, TEvent11, TEvent12, TEvent13, TEvent14>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3), typeof(TEvent4), typeof(TEvent5),
                typeof(TEvent6), typeof(TEvent7), typeof(TEvent8), typeof(TEvent9), typeof(TEvent10),
                typeof(TEvent11), typeof(TEvent12), typeof(TEvent13), typeof(TEvent14));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3, TEvent4, TEvent5, TEvent6, TEvent7, TEvent8,
            TEvent9, TEvent10, TEvent11, TEvent12, TEvent13, TEvent14, TEvent15>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3), typeof(TEvent4), typeof(TEvent5),
                typeof(TEvent6), typeof(TEvent7), typeof(TEvent8), typeof(TEvent9), typeof(TEvent10),
                typeof(TEvent11), typeof(TEvent12), typeof(TEvent13), typeof(TEvent14), typeof(TEvent15));

        public EventsStep<TEntity> ForEvents<TEvent1, TEvent2, TEvent3, TEvent4, TEvent5, TEvent6, TEvent7, TEvent8,
            TEvent9, TEvent10, TEvent11, TEvent12, TEvent13, TEvent14, TEvent15, TEvent16>() =>
            ForEvents(typeof(TEvent1), typeof(TEvent2), typeof(TEvent3), typeof(TEvent4), typeof(TEvent5),
                typeof(TEvent6), typeof(TEvent7), typeof(TEvent8), typeof(TEvent9), typeof(TEvent10),
                typeof(TEvent11), typeof(TEvent12), typeof(TEvent13), typeof(TEvent14), typeof(TEvent15),
                typeof(TEvent16));

        /// <summary>
        /// Switch enrichment to load entities from an alternate session (e.g. an ancillary store).
        /// The alternate session will be disposed after enrichment completes.
        /// </summary>
        public EntityStep<TEntity> WithAlternateSession(IStorageOperations alternateSession)
            => new(parent, alternateSession, disposeAfterUse: true);

        /// <summary>
        /// Switch enrichment to load entities from an ancillary store resolved from the DI container.
        /// The store must have been registered via <c>AddMartenStore&lt;TStore&gt;()</c> (or equivalent),
        /// which also registers a <c>Func&lt;TStore, IStorageOperations&gt;</c> session factory.
        /// A lightweight session is opened per enrichment call and disposed automatically.
        /// </summary>
        /// <typeparam name="TStore">The ancillary store interface registered in DI.</typeparam>
        public EntityStep<TEntity> UsingStore<TStore>() where TStore : class
        {
            var sp = Services
                ?? throw new InvalidOperationException(
                    $"UsingStore<{typeof(TStore).Name}>() requires a session with a ServiceProvider. " +
                    "Ensure the store is configured via AddMarten() or AddMartenStore().");
            var factory = sp.GetService<Func<TStore, IStorageOperations>>()
                ?? throw new InvalidOperationException(
                    $"No Func<{typeof(TStore).Name}, IStorageOperations> is registered in DI. " +
                    $"Did you call AddMartenStore<{typeof(TStore).Name}>()?");
            var store = sp.GetRequiredService<TStore>();
            return WithAlternateSession(factory(store));
        }
    }

    public class EventsStep<TEntity>
    {
        private readonly Type[] _eventTypes;
        private readonly SliceGroup<TDoc, TId> _parent;
        private readonly IStorageOperations _session;
        private readonly bool _disposeAfterUse;

        public EventsStep(
            SliceGroup<TDoc, TId> parent,
            IStorageOperations session,
            bool disposeAfterUse,
            Type[] eventTypes)
        {
            ArgumentNullException.ThrowIfNull(eventTypes);

            if (eventTypes.Length == 0)
            {
                throw new ArgumentException("At least one event type is required", nameof(eventTypes));
            }

            if (eventTypes.Any(x => x == null))
            {
                throw new ArgumentException("Event types cannot contain null values", nameof(eventTypes));
            }

            _parent = parent;
            _session = session;
            _disposeAfterUse = disposeAfterUse;
            _eventTypes = eventTypes.Distinct().ToArray();
        }

        /// <summary>
        /// Specify *how* the enrichment can find the identity from each matching event for entities
        /// of type TEntity.
        /// </summary>
        /// <param name="identitySource"></param>
        /// <typeparam name="TEntityId"></typeparam>
        /// <returns></returns>
        public MultiEventIdentityStep<TEntity, TEntityId> ForEntityId<TEntityId>(
            Func<IEvent, TEntityId> identitySource)
        {
            ArgumentNullException.ThrowIfNull(identitySource);

            return new MultiEventIdentityStep<TEntity, TEntityId>(_parent, _session, _eventTypes,
                (_, @event) => identitySource(@event), _disposeAfterUse);
        }

        /// <summary>
        /// Specify *how* the enrichment can find the identity from each matching event for entities
        /// of type TEntity.
        /// </summary>
        /// <param name="identitySource"></param>
        /// <typeparam name="TEntityId"></typeparam>
        /// <returns></returns>
        public MultiEventIdentityStep<TEntity, TEntityId> ForEntityIdFromEvent<TEntityId>(
            Func<IEvent, TEntityId> identitySource) =>
            ForEntityId(identitySource);

        /// <summary>
        /// Use the containing stream id as the entity identity for every matching event.
        /// </summary>
        /// <returns></returns>
        public MultiEventIdentityStep<TEntity, TId> ForEntityIdFromStreamId() =>
            new(_parent, _session, _eventTypes, (slice, _) => slice.Id, _disposeAfterUse);
    }

    public class EventStep<TEntity, TEvent>(SliceGroup<TDoc, TId> parent, IStorageOperations session, bool disposeAfterUse = false) where TEvent : notnull where TEntity : notnull
    {
        /// <summary>
        /// Specify *how* the enrichment can find the identity TId from the events of type TEvent for entities
        /// of type TEntity
        /// </summary>
        /// <param name="identitySource"></param>
        /// <typeparam name="TEntityId"></typeparam>
        /// <returns></returns>
        public IdentityStep<TEntity, TEvent, TEntityId> ForEntityId<TEntityId>(
            Func<TEvent, TEntityId> identitySource) =>
            new(parent, session, (_, e) => identitySource(e.Data), disposeAfterUse);

        /// <summary>
        /// Specify *how* the enrichment can find the identity TId from the events of type TEvent for entities
        /// of type TEntity
        /// </summary>
        /// <param name="identitySource"></param>
        /// <typeparam name="TEntityId"></typeparam>
        /// <returns></returns>
        public IdentityStep<TEntity, TEvent, TEntityId> ForEntityIdFromEvent<TEntityId>(
            Func<IEvent<TEvent>, TEntityId> identitySource) =>
            new(parent, session, (_, e) => identitySource(e), disposeAfterUse);

        /// <summary>
        /// Specify *how* to extract a collection of identities of type <typeparamref name="TEntityId"/>
        /// for entities of type <typeparamref name="TEntity"/> from each event of type
        /// <typeparamref name="TEvent"/>. Use this for fan-out enrichment where a single event references
        /// multiple entities of the same type — for example an event carrying a list of foreign-key ids.
        /// </summary>
        /// <param name="identitiesSource">
        /// Returns the entity ids referenced by a single event. May be empty, may contain duplicates
        /// (duplicates within an event are passed through to the application callback as-is so callers
        /// retain control; ids are de-duplicated when fetching from storage to avoid redundant loads).
        /// </param>
        /// <typeparam name="TEntityId"></typeparam>
        public MultiIdentityStep<TEntity, TEvent, TEntityId> ForEntityIds<TEntityId>(
            Func<TEvent, IEnumerable<TEntityId>> identitiesSource) =>
            new(parent, session, (_, e) => identitiesSource(e.Data), disposeAfterUse);

        /// <summary>
        /// Like <see cref="ForEntityIds{TEntityId}(Func{TEvent, IEnumerable{TEntityId}})"/> but the
        /// callback receives the wrapper <see cref="IEvent{T}"/> rather than the unwrapped event payload,
        /// so it can also reach event headers, sequence, timestamps, etc.
        /// </summary>
        public MultiIdentityStep<TEntity, TEvent, TEntityId> ForEntityIdsFromEvent<TEntityId>(
            Func<IEvent<TEvent>, IEnumerable<TEntityId>> identitiesSource) =>
            new(parent, session, (_, e) => identitiesSource(e), disposeAfterUse);

        /// <summary>
        /// Use the containing stream id as the entity identity for every event of type <typeparamref name="TEvent"/>.
        /// </summary>
        /// <returns></returns>
        public IdentityStep<TEntity, TEvent, TId> ForEntityIdFromStreamId() =>
            new(parent, session, (slice, _) => slice.Id, disposeAfterUse);

        /// <summary>
        /// Execute a batched enrichment operation for events of type <typeparamref name="TEvent"/>,
        /// allowing the caller to perform a single lookup using any external query mechanism
        /// captured in the provided delegate and apply the results directly to the active slices.
        /// </summary>
        /// <remarks>
        /// This method is intended for enrichment scenarios where related entities cannot be
        /// resolved by a simple identity lookup, or where applying the enrichment requires custom
        /// logic beyond a basic reference or replacement.
        ///
        /// The delegate receives all slices and all matching events in the current batch, so it can:
        /// query data in one round trip, match the results to events using any correlation key,
        /// and then mutate the slices by referencing entities, replacing events, or adding synthetic events.
        ///
        /// An upstream aggregate cache, if available, is passed through to the delegate but is never
        /// accessed or mutated by this method. Cache usage is entirely controlled by the caller.
        /// </remarks>
        /// <param name="enrichment">
        /// A delegate invoked once per enrichment execution. The delegate receives:
        /// <list type="bullet">
        /// <item>
        /// <description>
        /// The active <see cref="EventSlice{TDoc, TId}"/> instances for this batch
        /// </description>
        /// </item>
        /// <item>
        /// <description>
        /// The complete set of events of type <typeparamref name="TEvent"/> occurring in those slices
        /// </description>
        /// </item>
        /// <item>
        /// <description>
        /// An optional upstream aggregate cache for entities that the caller may consult or populate
        /// </description>
        /// </item>
        /// <item>
        /// <description>
        /// A cancellation token
        /// </description>
        /// </item>
        /// </list>
        /// </param>
        /// <param name="cancellation">
        /// A cancellation token used to cancel the enrichment operation.
        /// </param>
        public async Task EnrichUsingEntityQuery<TEntityId>(
            Func<
                IReadOnlyList<EventSlice<TDoc, TId>>,
                IReadOnlyList<IEvent<TEvent>>,
                IAggregateCache<TEntityId, TEntity>?,
                CancellationToken,
                Task> enrichment,
            CancellationToken cancellation = default)
            where TEntityId : notnull
        {
            var slices = parent.Slices.ToList();

            var events = slices
                .SelectMany(x => x.Events())
                .OfType<IEvent<TEvent>>()
                .ToList();

            if (events.Count == 0) return;

            var cache = parent.findCache<TEntityId, TEntity>();

            await enrichment(slices, events, cache, cancellation);
        }
    }

    public class IdentityStep<TEntity, TEvent, TEntityId>(
        SliceGroup<TDoc, TId> parent,
        IStorageOperations session,
        Func<EventSlice<TDoc, TId>, IEvent<TEvent>, TEntityId> identitySource,
        bool disposeAfterUse = false) where TEvent : notnull
    {
        public async Task EnrichAsync(
            Action<EventSlice<TDoc, TId>, IEvent<TEvent>, TEntity> application)
        {
            var cache = await FetchEntitiesAsync();

            foreach (EventSlice<TDoc, TId> eventSlice in parent.Slices)
            {
                var events = eventSlice.Events().OfType<IEvent<TEvent>>().ToArray();
                foreach (var @event in events)
                {
                    var id = identitySource(eventSlice, @event);
                    if (cache.TryFind(id, out var entity))
                    {
                        eventSlice.EnrichedEvent = @event;
                        application(eventSlice, @event, entity);
                        eventSlice.EnrichedEvent = null;
                    }
                }
            }
        }

        public Task AddReferences()
        {
            return EnrichAsync((slice, _, entity) => slice.Reference(entity));
        }

        internal async Task<IAggregateCache<TEntityId, TEntity>> FetchEntitiesAsync()
        {
            try
            {
                var cache = parent.findCache<TEntityId, TEntity>();

                var storage = await session.FetchProjectionStorageAsync<TEntity, TEntityId>(parent.TenantId, CancellationToken.None);
                var ids = parent.Slices
                    .SelectMany(slice => slice.Events().OfType<IEvent<TEvent>>()
                        .Select(@event => identitySource(slice, @event)))
                    .ToArray();
                if (!ids.Any())
                {
                    return new NulloAggregateCache<TEntityId, TEntity>();
                }

                if (cache == null)
                {
                    var dict = await storage.LoadManyAsync(ids, CancellationToken.None);
                    return new DictionaryAggregateCache<TEntityId, TEntity>(dict);
                }

                var toLoad = ids.Where(id => !cache.Contains(id)).ToArray();
                if (!toLoad.Any()) return cache;

                var loaded = await storage.LoadManyAsync(toLoad, CancellationToken.None);

                foreach (var pair in loaded)
                {
                    cache.Store(pair.Key, pair.Value);
                }

                return cache;
            }
            finally
            {
                if (disposeAfterUse) await session.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Fan-out variant of <see cref="IdentityStep{TEntity, TEvent, TEntityId}"/>: each event of type
    /// <typeparamref name="TEvent"/> maps to zero or more entity identities of type
    /// <typeparamref name="TEntityId"/>. The application callback is invoked once per (slice, event,
    /// resolved-entity) triple for entities found in the upstream cache or loaded from storage.
    /// </summary>
    public class MultiIdentityStep<TEntity, TEvent, TEntityId>(
        SliceGroup<TDoc, TId> parent,
        IStorageOperations session,
        Func<EventSlice<TDoc, TId>, IEvent<TEvent>, IEnumerable<TEntityId>> identitiesSource,
        bool disposeAfterUse = false) where TEvent : notnull
    {
        public async Task EnrichAsync(
            Action<EventSlice<TDoc, TId>, IEvent<TEvent>, TEntity> application)
        {
            var cache = await FetchEntitiesAsync();

            foreach (EventSlice<TDoc, TId> eventSlice in parent.Slices)
            {
                var events = eventSlice.Events().OfType<IEvent<TEvent>>().ToArray();
                foreach (var @event in events)
                {
                    foreach (var id in identitiesSource(eventSlice, @event))
                    {
                        if (cache.TryFind(id, out var entity))
                        {
                            eventSlice.EnrichedEvent = @event;
                            application(eventSlice, @event, entity);
                            eventSlice.EnrichedEvent = null;
                        }
                    }
                }
            }
        }

        public Task AddReferences()
        {
            return EnrichAsync((slice, _, entity) => slice.Reference(entity));
        }

        internal async Task<IAggregateCache<TEntityId, TEntity>> FetchEntitiesAsync()
        {
            try
            {
                var cache = parent.findCache<TEntityId, TEntity>();

                var storage = await session.FetchProjectionStorageAsync<TEntity, TEntityId>(parent.TenantId, CancellationToken.None);
                var ids = parent.Slices
                    .SelectMany(slice => slice.Events().OfType<IEvent<TEvent>>()
                        .SelectMany(@event => identitiesSource(slice, @event)))
                    .Distinct()
                    .ToArray();

                if (!ids.Any())
                {
                    return new NulloAggregateCache<TEntityId, TEntity>();
                }

                if (cache == null)
                {
                    var dict = await storage.LoadManyAsync(ids, CancellationToken.None);
                    return new DictionaryAggregateCache<TEntityId, TEntity>(dict);
                }

                var toLoad = ids.Where(id => !cache.Contains(id)).ToArray();
                if (!toLoad.Any()) return cache;

                var loaded = await storage.LoadManyAsync(toLoad, CancellationToken.None);

                foreach (var pair in loaded)
                {
                    cache.Store(pair.Key, pair.Value);
                }

                return cache;
            }
            finally
            {
                if (disposeAfterUse) await session.DisposeAsync();
            }
        }
    }

    public class MultiEventIdentityStep<TEntity, TEntityId>(
        SliceGroup<TDoc, TId> parent,
        IStorageOperations session,
        Type[] eventTypes,
        Func<EventSlice<TDoc, TId>, IEvent, TEntityId> identitySource,
        bool disposeAfterUse = false)
    {
        public async Task EnrichAsync(
            Action<EventSlice<TDoc, TId>, IEvent, TEntity> application)
        {
            var cache = await FetchEntitiesAsync();

            foreach (EventSlice<TDoc, TId> eventSlice in parent.Slices)
            {
                var events = eventSlice.Events().Where(matches).ToArray();
                foreach (var @event in events)
                {
                    var id = identitySource(eventSlice, @event);
                    if (cache.TryFind(id, out var entity))
                    {
                        eventSlice.EnrichedEvent = @event;
                        application(eventSlice, @event, entity);
                        eventSlice.EnrichedEvent = null;
                    }
                }
            }
        }

        public Task AddReferences()
        {
            return EnrichAsync((slice, _, entity) => slice.Reference(entity));
        }

        internal async Task<IAggregateCache<TEntityId, TEntity>> FetchEntitiesAsync()
        {
            try
            {
                var cache = parent.findCache<TEntityId, TEntity>();

                var storage = await session.FetchProjectionStorageAsync<TEntity, TEntityId>(parent.TenantId, CancellationToken.None);
                var ids = parent.Slices
                    .SelectMany(slice => slice.Events().Where(matches)
                        .Select(@event => identitySource(slice, @event)))
                    .ToArray();
                if (!ids.Any())
                {
                    return new NulloAggregateCache<TEntityId, TEntity>();
                }

                if (cache == null)
                {
                    var dict = await storage.LoadManyAsync(ids, CancellationToken.None);
                    return new DictionaryAggregateCache<TEntityId, TEntity>(dict);
                }

                var toLoad = ids.Where(id => !cache.Contains(id)).ToArray();
                if (!toLoad.Any()) return cache;

                var loaded = await storage.LoadManyAsync(toLoad, CancellationToken.None);

                foreach (var pair in loaded)
                {
                    cache.Store(pair.Key, pair.Value);
                }

                return cache;
            }
            finally
            {
                if (disposeAfterUse) await session.DisposeAsync();
            }
        }

        private bool matches(IEvent @event) => eventTypes.Any(type => type.IsAssignableFrom(@event.EventType));
    }

    /// <summary>
    /// If you have a parallel projected view (or document) that shares
    /// the same identity, this will look up and reference the matching T
    /// for each active event slice
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public async Task ReferencePeerView<T>()
    {
        if (Operations == null)
        {
            throw new InvalidOperationException("This method can only be used within projection execution");
        }

        var cache = await loadPeerEntities<T>(Operations);
        foreach (var slice in Slices)
        {
            if (cache.TryFind(slice.Id, out var item))
            {
                slice.Reference(item);
            }
        }
    }

    private async Task<IAggregateCache<TId, T>> loadPeerEntities<T>(IStorageOperations session)
    {
        var cache = findCache<TId, T>();
        var storage = await session.FetchProjectionStorageAsync<T, TId>(TenantId, CancellationToken.None);

        var ids = Slices.Select(x => x.Id).ToArray();
        if (!ids.Any())
        {
            return new NulloAggregateCache<TId, T>();
        }
            
        if (cache == null)
        {
            var dict = await storage.LoadManyAsync(ids, CancellationToken.None);
            return new DictionaryAggregateCache<TId, T>(dict);
        }

        var toLoad = ids.Where(id => !cache.Contains(id)).ToArray();
        if (!toLoad.Any()) return cache;
            
        var loaded = await storage.LoadManyAsync(toLoad, CancellationToken.None);

        foreach (var pair in loaded)
        {
            cache.Store(pair.Key, pair.Value);
        }

        return cache;
    }
}
