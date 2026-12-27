using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections;

[UnconditionalSuppressMessage("Trimming", "IL2072:DynamicallyAccessedMembers",
    Justification = "Class-level: reflects on registered projection Type values via TypeExtensions.Closes(...). The projection types are preserved at the registration boundary on the caller side.")]
public abstract partial class ProjectionGraph<TProjection, TOperations, TQuerySession> : DaemonSettings, IEventSubscriptionRegistrar
    where TOperations : TQuerySession, IStorageOperations
    where TProjection : IJasperFxProjection<TOperations>
{
    private readonly IEventRegistry _events;
    private readonly Dictionary<Type, object> _liveAggregateSources = new();
    private ImHashMap<Type, Type> _discoveredAggregateTypes = ImHashMap<Type, Type>.Empty;
    private ImHashMap<Type, object> _liveAggregators = ImHashMap<Type, object>.Empty;
    private ISubscriptionSource<TOperations, TQuerySession>[] _subscriptions = [];

    // jasperfx#1413: guards every copy-on-write publication of All, _subscriptions and _discoveredAggregateTypes.
    // Readers never take it.
    private readonly object _registrationLock = new();
    private List<IProjectionSource<TOperations, TQuerySession>> _all = new();
    private Lazy<Dictionary<string, AsyncShard<TOperations, TQuerySession>>> _asyncShards = null!;

    protected ProjectionGraph(IEventRegistry events, string otelPrefixName)
    {
        OtelPrefix = otelPrefixName;
        _events = events;
    }

    /// <summary>
    /// Async daemon error handling policies while running in a rebuild mode. The defaults are to *not* skip any
    /// errors: apply and serialization errors pause the rebuild. A rebuild never parks.
    /// </summary>
    [ChildDescription]
    public ErrorHandlingOptions RebuildErrors { get; } = new();
    
    
    // One per projection (any tenant), created on first use. Lives on the graph because the graph exists once per
    // store per process, while the store runs one daemon per database. See SerializeTenantProjectionBatches.
    private readonly ConcurrentDictionary<(string Name, string ShardKey, uint Version), TenantBatchQueue>
        _tenantBatchQueues = new();

    internal TenantBatchQueue TenantBatchQueueFor(ShardName name)
    {
        return _tenantBatchQueues.GetOrAdd((name.Name, name.ShardKey, name.Version),
            static (_, n) => new TenantBatchQueue(n.ForTenant(null).Identity), name);
    }

    private readonly object _tenantLoadGovernorLock = new();
    private TenantLoadGovernor? _tenantLoadGovernor;

    // One per store per process, shared by every projection and database. Created on first use from the settings
    // as they stand then. See TenantLoadBudget.
    internal TenantLoadGovernor? TenantLoadGovernor
    {
        get
        {
            if (TenantLoadBudget <= 0) return null;

            lock (_tenantLoadGovernorLock)
            {
                return _tenantLoadGovernor ??= new TenantLoadGovernor(TenantLoadBudget, TenantLoadMemoryThreshold);
            }
        }
    }

    // This has to be public for CritterStackPro
    public IReadOnlyList<AsyncShard<TOperations, TQuerySession>> AllShards()
    {
        return _asyncShards.Value.Values.ToList();
    }

    /// <summary>
    /// Async daemon error handling policies while running continuously. JasperFx's defaults are to skip
    /// serialization errors, unknown events, and apply errors.
    /// </summary>
    /// <remarks>
    /// Each event store sets its own default on top of these. Marten 10, Polecat 6 and Fisher 2 set
    /// <see cref="ErrorHandlingOptions.ApplyErrors" /> and <see cref="ErrorHandlingOptions.SerializationErrors" /> to
    /// <see cref="ProjectionErrorAction.Park" />, so a failing identity parks (or the shard pauses where it can't
    /// park). Their <c>RestoreV9Defaults()</c>, <c>RestoreV5Defaults()</c> and <c>RestoreV1Defaults()</c> put
    /// <see cref="ProjectionErrorAction.Skip" /> back.
    /// </remarks>
    [ChildDescription]
    public ErrorHandlingOptions Errors { get; } = new()
    {
        SkipApplyErrors = true,
        SkipSerializationErrors = true,
        SkipUnknownEvents = true
    };

    /// <summary>
    ///     The registered projections, as one published snapshot that is safe to enumerate from any thread.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Copy-on-write (jasperfx#1413). Every <c>Add</c> and <c>Register</c> overload publishes a new list with the
    ///         projection appended and never touches a list it has already handed out, so a reader that took this list
    ///         keeps a consistent view while a projection is added: no "Collection was modified", and no torn slot.
    ///         Read it once into a local when one operation looks at it more than once.
    ///     </para>
    ///     <para>
    ///         Still a <see cref="List{T}" /> so that store configuration code built against earlier versions keeps
    ///         compiling and keeps binding. Appending to it in place (<c>All.Add(...)</c>) is fine while the store is
    ///         being configured, on one thread. Once the store is built, add projections through <c>Add</c>,
    ///         <c>Register</c> or <see cref="appendProjectionSource" /> instead: a list mutated in place is exactly the
    ///         list some other thread may be enumerating.
    ///     </para>
    /// </remarks>
    public List<IProjectionSource<TOperations, TQuerySession>> All => Volatile.Read(ref _all);

    /// <summary>
    ///     Publish a new <see cref="All" /> with <paramref name="source" /> appended, leaving the list readers already
    ///     hold untouched. Use this from a store that adds a projection after it was built (Marten's and Polecat's
    ///     natural-key auto-registration, for example) instead of appending to <see cref="All" /> in place.
    /// </summary>
    protected void appendProjectionSource(IProjectionSource<TOperations, TQuerySession> source)
    {
        lock (_registrationLock)
        {
            var current = _all;
            var next = new List<IProjectionSource<TOperations, TQuerySession>>(current.Count + 1);
            next.AddRange(current);
            next.Add(source);

            Volatile.Write(ref _all, next);
        }
    }
    
    public bool HasAnyAsyncProjections()
    {
        return All.Any(x => x.Lifecycle == ProjectionLifecycle.Async) || Volatile.Read(ref _subscriptions).Length > 0;
    }

    /// <summary>
    ///     Whether any projection or subscription is registered with <see cref="AsyncOptions.StartWhenReleased" />
    ///     (marten#6420). Reads the registrations, so unlike <see cref="AllShards" /> it can be asked while the event
    ///     store is still being configured, which is when its tables are decided.
    /// </summary>
    public bool HasAnyWaitingForRelease()
    {
        return All.Any(x => x.Options.WaitsForRelease) ||
               Volatile.Read(ref _subscriptions).Any(x => x.Options.WaitsForRelease);
    }

    /// <summary>
    ///     marten#6420: whether this event store stores the rollout states that a version registered with
    ///     <see cref="AsyncOptions.StartWhenReleased" /> waits for, through <see cref="IEventStore.ProjectionRollouts" />.
    ///     False, the default, makes such a registration a configuration error, so the application fails at startup
    ///     instead of running with a version that could never be released.
    /// </summary>
    protected virtual bool CanStoreRollouts => false;

    // By projection name, for the ones that keep the served version
    private readonly Dictionary<string, Exception> _priorVersionProblems = new();

    internal string ReleaseOf(ISubscriptionSource source) => ReleaseName ?? ReleaseIdentity.Of(codeOf(source));

    // A snapshot is a type of the event store. The code is in the document. That of a composite is in its members, and
    // one of those that is resolved from a container is known before it can be resolved
    private static IEnumerable<Type> codeOf(ISubscriptionSource source)
    {
        var types = source is CompositeProjection<TOperations, TQuerySession> composite
            ? composite.AllProjections().SelectMany(codeOf)
            : [source is ICompositeMember member ? member.ProjectionType : source.ImplementationType];

        return source is IAggregateProjection aggregate ? types.Append(aggregate.AggregateType) : types;
    }

    /// <summary>
    ///     Whether any projection keeps a prior version, with or without a number (marten#6420). Reads the registrations,
    ///     like <see cref="HasAnyWaitingForRelease" />.
    /// </summary>
    public bool KeepsAnyPriorVersion() => All.Any(x => x.PriorVersion != null || x.KeepsServedVersion);

    /// <summary>
    ///     Find the version that is served here for every projection with <c>KeepPriorVersion()</c> without a number, so
    ///     that from here on it is a projection with that number (marten#6420). An event store calls this once, before
    ///     <see cref="AssertValidity" /> and before it configures any storage. It costs one query, and
    ///     for each projection one for at most eight databases while nothing is stored about its version yet.
    /// </summary>
    /// <remarks>
    ///     Never throws for what it finds: a tool that only needs the configuration goes on, and
    ///     <see cref="ProjectionRollouts.StartAsync" /> refuses to serve anything.
    /// </remarks>
    public async Task FindPriorVersionsAsync(IProjectionRolloutStorage storage,
        Func<ValueTask<IReadOnlyList<IEventDatabase>>> databases, ILogger logger, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(databases);
        ArgumentNullException.ThrowIfNull(logger);

        var finder = new ServedVersionFinder(storage, databases, logger);
        foreach (var source in All.Where(x => x.KeepsServedVersion).ToArray())
        {
            uint? prior = null;
            _priorVersionProblems.Remove(source.Name);
            try
            {
                prior = await finder.FindAsync(source.Name, source.Version, ReleaseOf(source), token).ConfigureAwait(false);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                _priorVersionProblems[source.Name] = e;
            }

            source.UsePriorVersion(prior);
        }
    }

    /// <summary>
    ///     Leave the prior versions of <see cref="FindPriorVersionsAsync" /> open, for a tool that has no database at all,
    ///     such as code generation in a build. Such an event store can't be started.
    /// </summary>
    public void SkipPriorVersions(string reason)
    {
        foreach (var source in All.Where(x => x.KeepsServedVersion))
        {
            source.UsePriorVersion(null);
            _priorVersionProblems[source.Name] = new InvalidOperationException(reason);
        }
    }

    public IEnumerable<Type> AllAggregateTypes()
    {
        var seen = new HashSet<Type>();

        foreach (var kv in _liveAggregators.Enumerate())
        {
            if (seen.Add(kv.Key)) yield return kv.Key;
        }

        foreach (var projection in All.OfType<IAggregateProjection>())
        {
            if (seen.Add(projection.AggregateType)) yield return projection.AggregateType;
        }

        foreach (var type in _liveAggregateSources.Keys)
        {
            if (seen.Add(type)) yield return type;
        }

        foreach (var kv in _discoveredAggregateTypes.Enumerate())
        {
            if (seen.Add(kv.Key)) yield return kv.Key;
        }
    }
    
    public bool TryFindAggregate(Type documentType, [NotNullWhen(true)]out IAggregateProjection? projection)
    {
        var all = All;
        projection = all.OfType<IAggregateProjection>().FirstOrDefault(x => x.AggregateType == documentType);

        if (projection == null)
        {
            var composite = all.OfType<CompositeProjection<TOperations, TQuerySession>>()
                .FirstOrDefault(x => x.PublishedTypes().Contains(documentType));

            if (composite is not null)
            {
                projection = composite.AllChildren().OfType<IAggregateProjection>()
                    .FirstOrDefault(x => x.AggregateType == documentType);
            }

            // marten#6420: a document that only the prior version of a composite has
            projection ??= all.OfType<CompositeProjection<TOperations, TQuerySession>>()
                .SelectMany(x => x.PriorProjections()).OfType<IAggregateProjection>()
                .FirstOrDefault(x => x.AggregateType == documentType);
        }
        
        return projection != null;
    }

    /// <summary>
    ///     marten#6420: what builds the documents of a type in the version the code is moving to, and what builds them in
    ///     the prior version that is kept. Null for a type that no projection with a prior version publishes.
    /// </summary>
    public KeptDocument<TOperations, TQuerySession>? FindKeptDocument(Type documentType)
    {
        foreach (var source in All)
        {
            if (source.PriorVersion is not { } priorVersion) continue;

            if (source is CompositeProjection<TOperations, TQuerySession> composite)
            {
                var current = publisherIn(composite.AllProjections());
                var prior = publisherIn(composite.PriorProjections());
                if (current == null && prior == null) continue;

                return new KeptDocument<TOperations, TQuerySession>(documentType, source, priorVersion, current, prior)
                {
                    Replacement = current == null || prior == null ? composite.CounterpartOf((current ?? prior)!) : null
                };
            }

            if (publisherIn([source]) != null)
            {
                return new KeptDocument<TOperations, TQuerySession>(documentType, source, priorVersion, source, source);
            }
        }

        return null;

        IProjectionSource<TOperations, TQuerySession>? publisherIn(
            IReadOnlyList<IProjectionSource<TOperations, TQuerySession>> members) =>
            members.FirstOrDefault(x => x is IAggregateProjection aggregate && aggregate.AggregateType == documentType) ??
            members.FirstOrDefault(x => x.PublishedTypes().Contains(documentType));
    }

    /// <summary>
    /// Every registered aggregate projection, including the children of composite projections, each once.
    /// </summary>
    public IEnumerable<IAggregateProjection> AllAggregateProjections()
    {
        var all = All;
        var children = all.OfType<CompositeProjection<TOperations, TQuerySession>>()
            .SelectMany(x => membersOf(x).Concat(x.PriorProjections()))
            .OfType<IAggregateProjection>();

        return all.OfType<IAggregateProjection>().Concat(children).Distinct();
    }

    /// <summary>
    /// The members of a composite projection, and of any composite nested in it.
    /// </summary>
    private static IEnumerable<IProjectionSource<TOperations, TQuerySession>> membersOf(
        CompositeProjection<TOperations, TQuerySession> composite)
    {
        foreach (var child in composite.AllChildren())
        {
            yield return child;

            if (child is CompositeProjection<TOperations, TQuerySession> nested)
            {
                foreach (var member in membersOf(nested)) yield return member;
            }
        }
    }

    /// <summary>
    /// An aggregate projected by a composite projection cannot own a natural key: the store keeps a key's lookup
    /// current alongside the events, which it does only for aggregate projections registered on their own. A
    /// mapped key is allowed, because it reads the lookup of an owner registered outside the composite.
    /// </summary>
    internal IReadOnlyList<string> FindOwnedNaturalKeysInComposites()
    {
        var problems = new List<string>();

        foreach (var composite in All.OfType<CompositeProjection<TOperations, TQuerySession>>())
        {
            foreach (var member in membersOf(composite).Concat(composite.PriorProjections()).Distinct()
                         .OfType<IAggregateProjection>())
            {
                if (member.NaturalKeyDefinition is not { } owned) continue;

                problems.Add(
                    $"{member.AggregateType.FullNameInCode()}.{owned.Member.Name} is an owned natural key, but {member.AggregateType.FullNameInCode()} is projected by the composite projection '{composite.Name}', and an aggregate in a composite projection cannot own a natural key. Register the aggregate's projection outside the composite, or map the key to an owner registered outside it with [MappedNaturalKey<TSource>].");
            }
        }

        return problems;
    }

    /// <summary>
    /// Points each mapped natural key at the owned key of its source projection, and reports every mapped
    /// key whose source is not registered, owns no key, or owns a key of a different type. The build-time
    /// analyzers catch most of these, but only the registered projections say which source is actually in
    /// play, and a source in another assembly can change without this one being rebuilt.
    /// </summary>
    internal IReadOnlyList<string> ResolveMappedNaturalKeys()
    {
        var aggregates = AllAggregateProjections().ToArray();
        var problems = new List<string>();

        foreach (var aggregate in aggregates)
        {
            foreach (var mapped in aggregate.MappedNaturalKeyDefinitions)
            {
                var sourceType = mapped.SourceProjectionType!;
                var key = $"Mapped natural key {aggregate.AggregateType.FullNameInCode()}.{mapped.Member.Name}";

                var source = aggregates.FirstOrDefault(x => isSourceFor(x, sourceType));
                if (source == null)
                {
                    problems.Add(
                        $"{key} reads the natural key lookup of {sourceType.FullNameInCode()}, but no aggregate projection for that type is registered. The source projection maintains the lookup, so it has to be registered too, for example with Snapshot<{sourceType.NameInCode()}>(SnapshotLifecycle.Inline), or by adding its projection class.");
                    continue;
                }

                var owned = source.NaturalKeyDefinition;
                if (owned == null)
                {
                    problems.Add(
                        $"{key} reads the natural key lookup of {sourceType.FullNameInCode()}, but {source.AggregateType.FullNameInCode()} does not own a natural key. Mark one of its properties with [NaturalKey].");
                    continue;
                }

                if (owned.OuterType != mapped.OuterType)
                {
                    problems.Add(
                        $"{key} has type {mapped.OuterType.FullNameInCode()}, but its source {source.AggregateType.FullNameInCode()} owns natural key {owned.Member.Name} of type {owned.OuterType.FullNameInCode()}. Declare it as {owned.OuterType.FullNameInCode()}, or map it to a projection that owns a key of type {mapped.OuterType.FullNameInCode()}.");
                    continue;
                }

                mapped.SourceProjectionDefinition = owned;
            }
        }

        return problems;
    }

    // A mapped key names its source either by the aggregate type or by the projection class.
    private static bool isSourceFor(IAggregateProjection candidate, Type sourceType)
    {
        if (candidate.AggregateType == sourceType) return true;

        return candidate is ISubscriptionSource subscription && subscription.ImplementationType == sourceType;
    }

    protected abstract void onAddProjection(object projection);

    /// <summary>
    ///     marten#6420: whether this event store keeps the documents of two versions of one projection apart, which
    ///     <c>KeepPriorVersion()</c> relies on. A store that does so opens the session for a shard with
    ///     <see cref="IEventStore{TOperations,TQuerySession}.OpenSession(IEventDatabase,string?,ShardName)" />.
    /// </summary>
    protected virtual bool CanKeepPriorVersions => false;

    /// <summary>
    /// Register a projection to the event store configuration
    /// </summary>
    /// <param name="projection">Value values are Inline/Async, The default is Inline</param>
    /// <param name="lifecycle"></param>
    /// <param name="projectionName">
    ///     Overwrite the named identity of this projection. This is valuable if using the projection
    ///     asynchronously
    /// </param>
    /// <param name="asyncConfiguration">
    ///     Optional configuration including teardown instructions for the usage of this
    ///     projection within the async projection daempon
    /// </param>
    public void Add(
        TProjection projection,
        ProjectionLifecycle lifecycle,
        string? projectionName = null,
        Action<AsyncOptions>? asyncConfiguration = null
    )
    {
        if (lifecycle == ProjectionLifecycle.Live)
        {
            if (!projection.GetType().Closes(typeof(IAggregator<,>)))
            {
                throw new ArgumentOutOfRangeException(nameof(lifecycle),
                    $"{nameof(ProjectionLifecycle.Live)} cannot be used for IProjection");
            }
        }

        if (projection is ProjectionBase p)
        {
            p.AssembleAndAssertValidity();
            p.Lifecycle = lifecycle;

            foreach (var eventType in p.IncludedEventTypes)
            {
                _events.AddEventType(eventType);
            }
        }

        if (projection is IProjectionSource<TOperations, TQuerySession> source)
        {
            asyncConfiguration?.Invoke(source.Options);
            appendProjectionSource(source);
        }
        else
        {
            var wrapper = new ProjectionWrapper<TOperations, TQuerySession>(projection, lifecycle);
            if (projectionName.IsNotEmpty())
            {
                ((ProjectionBase)wrapper).Name = projectionName;
            }

            asyncConfiguration?.Invoke(wrapper.Options);
            appendProjectionSource(wrapper);
        }
    }
    
    /// <summary>
    /// Register a projection to the sytem's configuration
    /// </summary>
    /// <param name="projection">Value values are Inline/Async, The default is Inline</param>
    /// <param name="lifecycle"></param>
    /// <param name="projectionName">
    ///     Overwrite the named identity of this projection. This is valuable if using the projection
    ///     asynchronously
    /// </param>
    /// <param name="asyncConfiguration">
    ///     Optional configuration including teardown instructions for the usage of this
    ///     projection within the async projection daempon
    /// </param>
    public void Register(
        IProjectionSource<TOperations, TQuerySession> source,
        ProjectionLifecycle lifecycle,
        Action<AsyncOptions>? asyncConfiguration = null
    )
    {
        if (source is ProjectionBase p)
        {
            p.AssembleAndAssertValidity();
            p.Lifecycle = lifecycle;
        }
        
        onAddProjection(source);

        asyncConfiguration?.Invoke(source.Options);
        appendProjectionSource(source);
    }
    
    /// <summary>
    /// Add a projection that will be executed inline
    /// </summary>
    /// <param name="source">A projection or projection source object</param>
    /// <param name="lifecycle">Optionally override the lifecycle of this projection. The default is Inline</param>
    /// <param name="asyncConfiguration">Use it to define behaviour during projection rebuilds</param>
    public void Add(
        IProjectionSource<TOperations, TQuerySession> source,
        ProjectionLifecycle lifecycle,
        Action<AsyncOptions>? asyncConfiguration = null
    )
    {
        Register(source, lifecycle, asyncConfiguration);
    }

    /// <summary>
    /// Register an aggregate projection that should be evaluated inline
    /// </summary>
    /// <typeparam name="TProjectionType">Projection type</typeparam>
    /// <param name="lifecycle">Optionally override the ProjectionLifecycle</param>
    /// <param name="asyncConfiguration">Use it to define behaviour during projection rebuilds</param>
    public void Add<TProjectionType>(
        ProjectionLifecycle lifecycle,
        Action<AsyncOptions>? asyncConfiguration = null
    )
        where TProjectionType : ProjectionBase, IProjectionSource<TOperations, TQuerySession>, new()
    {
        var projection = new TProjectionType { Lifecycle = lifecycle };

        asyncConfiguration?.Invoke(projection.Options);

        projection.AssembleAndAssertValidity();

        appendProjectionSource(projection);
    }
    
    /// <summary>
    /// Add a subscription to this event store
    /// </summary>
    /// <param name="subscription"></param>
    /// <inheritdoc />
    /// <remarks>
    /// Virtual rather than implemented here, because running a subscription is the store's: the daemon
    /// resolves an <see cref="ISubscriptionRunner{T}" /> from the store, and a store that had not written one
    /// would only find out at daemon start. So the default refuses at registration, and a store overrides
    /// this to wrap the subscription in its own <c>SubscriptionBase</c> using
    /// <see cref="JasperFxSubscriptionBase{TOperations,TQuerySession,TSubscription}.ConfigureFrom" />.
    /// </remarks>
    /// <exception cref="NotSupportedException">From the default implementation.</exception>
    public virtual void Subscribe(IEventSubscription subscription, Action<ISubscriptionOptions>? configure = null)
        => throw new NotSupportedException(
            $"{GetType().FullNameInCode()} does not implement {nameof(IEventSubscriptionRegistrar)}.{nameof(Subscribe)}, so subscription {subscription.SubscriptionName} was refused here rather than registered and never run.");

    protected void registerSubscription(ISubscriptionSource<TOperations, TQuerySession> subscription)
    {
        lock (_registrationLock)
        {
            Volatile.Write(ref _subscriptions, [.._subscriptions, subscription]);
        }
    }
    
    public bool IsActive()
    {
        return All.Any() || Volatile.Read(ref _subscriptions).Length > 0;
    }
    
    public IAggregator<T, TQuerySession> AggregatorFor<T>() where T : class
    {
        if (_liveAggregators.TryFind(typeof(T), out var aggregator))
        {
            return (IAggregator<T, TQuerySession>)aggregator;
        }

        aggregator = All.OfType<IAggregator<T, TQuerySession>>().FirstOrDefault();
        if (aggregator == null)
        {
            var source = tryFindProjectionSourceForAggregateType<T>();
            if (source is ProjectionBase p) p.AssembleAndAssertValidity();

            aggregator = source.As<IAggregatorSource<TQuerySession>>().Build<T>();
        }

        // jasperfx#1415: published with a CAS, and the first aggregator in wins, so every caller folds with the
        // same one and a concurrent first use for another type is never lost.
        return (IAggregator<T, TQuerySession>)publishLiveAggregator(typeof(T), aggregator);
    }

    // marten#6420: only for a document that a composite builds with another projection than its prior version does
    private readonly ConcurrentDictionary<Type, object> _newVersionAggregators = new();

    /// <summary>
    ///     marten#6420: the aggregator of the version the code is moving to. While a prior version is kept,
    ///     <see cref="AggregatorFor{T}" /> is the one of that prior version, because that is what readers are served.
    ///     They are only different when the prior version has a projection of its own for <typeparamref name="T" />.
    /// </summary>
    public IAggregator<T, TQuerySession> NewVersionAggregatorFor<T>() where T : class
    {
        if (FindKeptDocument(typeof(T)) is not { Current: IAggregatorSource<TQuerySession> source, Prior: not null } kept ||
            ReferenceEquals(kept.Current, kept.Prior))
        {
            return AggregatorFor<T>();
        }

        return (IAggregator<T, TQuerySession>)_newVersionAggregators.GetOrAdd(typeof(T), static (_, x) =>
        {
            if (x is ProjectionBase p) p.AssembleAndAssertValidity();
            return x.Build<T>();
        }, source);
    }

    private object publishLiveAggregator(Type aggregateType, object aggregator)
    {
        while (true)
        {
            var current = Volatile.Read(ref _liveAggregators);
            if (current.TryFind(aggregateType, out var winner)) return winner;

            if (ReferenceEquals(
                    Interlocked.CompareExchange(ref _liveAggregators, current.AddOrUpdate(aggregateType, aggregator), current),
                    current))
            {
                return aggregator;
            }
        }
    }
    
    private IAggregatorSource<TQuerySession> tryFindProjectionSourceForAggregateType<T>() where T : class
    {
        var all = All;
        var optionsFromComposites = all
            .OfType<CompositeProjection<TOperations, TQuerySession>>()
            // marten#6420: readers are served the prior version for as long as it is kept
            .SelectMany(x => x.PriorProjections().Concat(x.AllChildren()))
            .OfType<IAggregatorSource<TQuerySession>>();
        
        var candidate = all
            .OfType<IAggregatorSource<TQuerySession>>()
            .Concat(optionsFromComposites) 
            .FirstOrDefault(x => x.AggregateType == typeof(T));
        
        if (candidate != null)
        {
            return candidate;
        }

        if (!_liveAggregateSources.TryGetValue(typeof(T), out var source))
        {
            if (_events is IAggregationSourceFactory<TQuerySession> factory)
            {
                source = factory.Build<T>();
            }
        }

        return source as IAggregatorSource<TQuerySession>;
    }

    public string[] AllProjectionNames()
    {
        return All.Select(x => $"'{x.Name}'").Concat(Volatile.Read(ref _subscriptions).Select(x => $"'{x.Name}'")).ToArray();
    }

    public IEnumerable<Type> AllPublishedTypes()
    {
        return All.Where(x => x.Lifecycle != ProjectionLifecycle.Live)
            .SelectMany(x => x is CompositeProjection<TOperations, TQuerySession> composite
                ? composite.PublishedTypes().Concat(composite.PriorProjections().SelectMany(member => member.PublishedTypes()))
                : x.PublishedTypes())
            .Distinct();
    }

    /// <summary>
    ///     The async shards that write the documents of <paramref name="aggregationType" /> that readers are served: for a
    ///     projection that keeps a prior version, the shards of that prior version and not the ones still building.
    /// </summary>
    public ShardName[] AsyncShardsPublishingType(Type aggregationType)
    {
        var sources = All
            .Where(x => x.Lifecycle == ProjectionLifecycle.Async)
            .Select(x => (x.Name, Version: versionServing(x, aggregationType)))
            .Where(x => x.Version.HasValue)
            .ToArray();

        return _asyncShards.Value.Values
            .Where(x => sources.Any(source => source.Name == x.Name.Name && source.Version == x.Name.Version))
            .Select(x => x.Name).ToArray();
    }

    // Null for a projection that does not publish the type
    private static uint? versionServing(IProjectionSource<TOperations, TQuerySession> source, Type documentType)
    {
        if (source is CompositeProjection<TOperations, TQuerySession> { PriorVersion: { } version } composite &&
            composite.PriorProjections().Any(x => x.PublishedTypes().Contains(documentType)))
        {
            return version;
        }

        if (!source.PublishedTypes().Contains(documentType)) return null;

        // A document that is new in a composite's current version has no prior version to be read from
        return source is CompositeProjection<TOperations, TQuerySession> ? source.Version : source.PriorVersion ?? source.Version;
    }

    /// <summary>
    ///     marten#6420: the shards of a projection, and of the prior version it keeps. One registration runs both, so the
    ///     prior version is the same projection object under another version.
    /// </summary>
    private IEnumerable<AsyncShard<TOperations, TQuerySession>> shardsOf(
        IProjectionSource<TOperations, TQuerySession> source)
    {
        var shards = markedShardsOf(source, source);
        if (source.PriorVersion is not { } prior) return shards;

        // The prior version of a composite can have other members, so it is a composite of its own
        if (source is CompositeProjection<TOperations, TQuerySession> { Prior: { } priorComposite })
        {
            return shards.Select(x => x with { PriorVersion = prior })
                .Concat(markedShardsOf(priorComposite, source).Select(x => x with { NextVersion = source.Version }));
        }

        return shards.Select(x => x with { PriorVersion = prior })
            .Concat(shards.Select(x => x with
            {
                NextVersion = x.Name.Version,
                Name = ShardName.Compose(x.Name.Name, x.Name.ShardKey, x.Name.TenantId, prior)
            }));
    }

    // What was found out about the served version is the same for both versions
    private IReadOnlyList<AsyncShard<TOperations, TQuerySession>> markedShardsOf(
        ISubscriptionSource<TOperations, TQuerySession> version, IProjectionSource<TOperations, TQuerySession> source)
    {
        if (!source.KeepsServedVersion) return version.Shards();

        var problem = _priorVersionProblems.GetValueOrDefault(source.Name);
        var release = ReleaseOf(source);
        return version.Shards().Select(x => x with
        {
            KeepsServedVersion = true, PriorVersionProblem = problem, Release = release
        }).ToArray();
    }

    /// <summary>
    ///     marten#6420: a prior version has to be an older version of an asynchronous projection that is registered on its
    ///     own. Anything else would run, but not do what KeepPriorVersion() promises.
    /// </summary>
    private IEnumerable<string> findInvalidPriorVersions(
        IReadOnlyList<IProjectionSource<TOperations, TQuerySession>> all)
    {
        foreach (var source in all.Where(x => x.PriorVersion.HasValue || x.KeepsServedVersion))
        {
            var prior = describe(source);

            if (!CanKeepPriorVersions)
            {
                yield return
                    $"Projection '{source.Name}' keeps {prior}, but this event store does not keep the documents of two versions of a projection apart.";
            }

            if (source.PriorVersion is { } number && (number == 0 || number >= source.Version))
            {
                yield return
                    $"Projection '{source.Name}' is version {source.Version} and keeps {prior}. KeepPriorVersion() takes a lower version than the projection's own Version.";
            }

            if (source.Lifecycle != ProjectionLifecycle.Async)
            {
                yield return
                    $"Projection '{source.Name}' keeps {prior}, but its lifecycle is {source.Lifecycle}. KeepPriorVersion() needs {nameof(ProjectionLifecycle)}.{nameof(ProjectionLifecycle.Async)}.";
            }
        }

        foreach (var composite in all.OfType<CompositeProjection<TOperations, TQuerySession>>())
        {
            foreach (var member in membersOf(composite).Where(x => x.PriorVersion.HasValue || x.KeepsServedVersion))
            {
                yield return
                    $"Projection '{member.Name}' keeps {describe(member)}, but it is a member of the composite projection '{composite.Name}'. The members of a composite move to another version together, so call KeepPriorVersion() on the composite.";
            }

            if (composite.PriorVersion == null && !composite.KeepsServedVersion) continue;

            // Without a number too, and before there is a version to keep: otherwise the next version would be refused
            // only where one is
            var kept = describe(composite);

            foreach (var problem in composite.PriorProblems)
            {
                yield return $"Composite projection '{composite.Name}' keeps {kept}, but {problem}.";
            }

            foreach (var member in composite.AllProjections().Where(x => x.Version != composite.Version))
            {
                yield return
                    $"Composite projection '{composite.Name}' keeps {kept}, but its member '{member.Name}' is version {member.Version} and the composite is version {composite.Version}. Both versions of a member need progress of their own, so they have to have the version of the composite.";
            }

            foreach (var nested in composite.AllProjections().Concat(composite.PriorProjections()).Distinct()
                         .OfType<CompositeProjection<TOperations, TQuerySession>>())
            {
                yield return
                    $"Composite projection '{composite.Name}' keeps {kept}, but its member '{nested.Name}' is a composite projection too. KeepPriorVersion() is not supported with a composite in a composite.";
            }

            foreach (var name in composite.PriorProjections().GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Where(x => x.Count() > 1))
            {
                yield return
                    $"Composite projection '{composite.Name}' keeps {kept}, and more than one member of that version is named '{name.Key}'.";
            }
        }

        static string describe(IProjectionSource<TOperations, TQuerySession> source)
            => source.PriorVersion is { } prior ? $"prior version {prior}" : "its prior version";
    }
    
    public bool TryFindAsyncShard(string projectionOrShardName, [NotNullWhen(true)]out AsyncShard<TOperations, TQuerySession>? shard)
    {
        return _asyncShards.Value.TryGetValue(projectionOrShardName, out shard);
    }

    public bool TryFindProjection(string projectionName, [NotNullWhen(true)]out IProjectionSource<TOperations, TQuerySession>? source)
    {
        source = All.FirstOrDefault(x => x.Name.EqualsIgnoreCase(projectionName));
        return source != null;
    }

    internal bool TryFindSubscription(string projectionName, [NotNullWhen(true)]out ISubscriptionSource<TOperations, TQuerySession>? source)
    {
        source = Volatile.Read(ref _subscriptions).FirstOrDefault(x => x.Name.EqualsIgnoreCase(projectionName));
        return source != null;
    }

    /// <summary>
    ///     The projection step-through for this store, which its <see cref="IEventStore.RunProjectionAsync{TState}" />,
    ///     <see cref="IEventStore.RunProjectionByNameAsync" /> and
    ///     <see cref="IEventStore.RunMultiStreamProjectionAsync" /> forward to (jasperfx#1049).
    /// </summary>
    /// <param name="toEvent">
    ///     A wire record as an <see cref="IEvent" />, or null when this process cannot read it. This is
    ///     where a store's upcasting and event type lookup belong;
    ///     <see cref="EventExtensions.WithRecordMetadata(IEvent, EventRecord, StreamIdentity, IEnumerable{Tags.ITagTypeRegistration})" />
    ///     stamps the rest, the record's tags included, so a projection grouped by tag groups it (jasperfx#1254).
    /// </param>
    /// <param name="states">The store's own serializer.</param>
    public ProjectionStepThrough<TQuerySession> StepThrough(Func<EventRecord, IEvent?> toEvent,
        ProjectionStateSerializer states)
    {
        return new ProjectionStepThrough<TQuerySession>(findSteppableAggregation, toEvent, states);
    }

    private (ISteppableAggregation<TQuerySession> Aggregation, Type AggregateType) findSteppableAggregation(
        string projectionName)
    {
        // A composite's own name steps nothing, but its members are aggregations with names of their own.
        var all = All;
        var source = all
                         .Concat(all.OfType<CompositeProjection<TOperations, TQuerySession>>().SelectMany(x => x.AllChildren()))
                         .FirstOrDefault(x => x.Name.EqualsIgnoreCase(projectionName))
                     ?? throw new ArgumentOutOfRangeException(nameof(projectionName),
                         $"Unknown projection '{projectionName}'. A step-through folds through the registered projection, so register it before replaying. Available projections: {AllProjectionNames().Join(", ")}");

        return source is ISteppableAggregation<TQuerySession> aggregation and IAggregateProjection aggregate
            ? (aggregation, aggregate.AggregateType)
            : throw new NotSupportedException(
                $"Projection '{projectionName}' is not an aggregation (single- or multi-stream) projection, so it has no aggregate state to step through.");
    }

    public void Describe(EventStoreUsage usage, IEventStore store)
    {
        var subscriptions = Volatile.Read(ref _subscriptions);
        var all = All;

        foreach (var source in subscriptions)
        {
            usage.Subscriptions.Add(new SubscriptionDescriptor(source, store));
        }

        foreach (var eventType in subscriptions.OfType<EventFilterable>().Concat(all.OfType<EventFilterable>()).SelectMany(x => x.IncludedEventTypes))
        {
            _events.AddEventType(eventType);
        }

        foreach (var source in all)
        {
            usage.Subscriptions.Add(source.Describe(store));
        }
    }


    // Cross-store cache of evolver-attribute discovery. Multi-store apps create one
    // ProjectionGraph per IDocumentStore but iterate the same set of loaded
    // assemblies; without this cache each new store re-pays the assembly walk plus
    // the GetCustomAttributes call per assembly.
    //
    // Keyed by Assembly identity so we never re-scan an assembly we've seen,
    // regardless of which store made the call. Empty results are cached too --
    // the framework assemblies that dominate the loaded list never have user
    // attributes and we want to avoid re-asking them.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Assembly, IReadOnlyList<Type>>
        _evolverDiscoveryCache = new();

    /// <summary>
    /// Scan assemblies for GeneratedEvolverAttribute registrations and record
    /// discovered aggregate types. This ensures that self-aggregating types with
    /// source-generated evolvers are reported by AllAggregateTypes() and will
    /// use the efficient generated evolver when aggregated at runtime.
    /// </summary>
    public void DiscoverGeneratedEvolvers(params Assembly[] assemblies)
    {
        foreach (var assembly in assemblies)
        {
            // Framework / library assemblies are by far the biggest slice of the
            // loaded-assembly list in a typical app and structurally cannot carry
            // a user-defined [GeneratedEvolverAttribute]. Skip them before paying
            // for the GetCustomAttributes reflection call.
            if (IsAssemblyKnownToHaveNoEvolvers(assembly))
            {
                continue;
            }

            var types = _evolverDiscoveryCache.GetOrAdd(assembly, ReadEvolverAggregateTypes);
            if (types.Count == 0) continue;

            lock (_registrationLock)
            {
                var discovered = _discoveredAggregateTypes;
                for (var i = 0; i < types.Count; i++)
                {
                    discovered = discovered.AddOrUpdate(types[i], types[i]);
                }

                Volatile.Write(ref _discoveredAggregateTypes, discovered);
            }
        }
    }

    private static IReadOnlyList<Type> ReadEvolverAggregateTypes(Assembly assembly)
    {
        try
        {
            var attrs = assembly.GetCustomAttributes<GeneratedEvolverAttribute>();
            // Materialize so the cached value is independent of the assembly's
            // attribute caching. Most assemblies hit Array.Empty<> here.
            List<Type>? aggregateTypes = null;
            foreach (var attr in attrs)
            {
                aggregateTypes ??= new List<Type>();
                aggregateTypes.Add(attr.AggregateType);
            }

            return aggregateTypes ?? (IReadOnlyList<Type>)Array.Empty<Type>();
        }
        catch
        {
            // Match historical behavior: an assembly that throws on attribute
            // load is treated as having no evolvers and is cached so we don't
            // ask again.
            return Array.Empty<Type>();
        }
    }

    /// <summary>
    /// Cheap pre-filter for assemblies that cannot carry user-defined
    /// <see cref="GeneratedEvolverAttribute"/> registrations -- the framework BCL,
    /// well-known infrastructure libraries, and our own assemblies. Skipping these
    /// before the <see cref="System.Reflection.CustomAttributeExtensions.GetCustomAttributes{T}(Assembly)"/>
    /// call cuts the per-cold-start work proportional to "framework assemblies in
    /// the AppDomain", which on a typical .NET host is the bulk of the list.
    /// </summary>
    private static bool IsAssemblyKnownToHaveNoEvolvers(Assembly assembly)
    {
        // assembly.GetName() walks AssemblyName.GetLocale() under the hood, which
        // calls CultureInfo.GetCultureInfo(name). Under globalization-invariant
        // mode (e.g. `<InvariantGlobalization>true</InvariantGlobalization>`,
        // which is implied by NativeAOT publishing) any culture-tagged satellite
        // assembly with a non-invariant name like "pt-br" causes that lookup to
        // throw CultureNotFoundException. Use Assembly.FullName instead — it's
        // pre-cached, doesn't go through CultureInfo, and the simple name is
        // always the first comma-separated token. Wrap in try/catch as a
        // belt-and-braces guard for any other exotic loader behaviour: failing
        // to recognise the assembly as "known empty" just falls through to the
        // GetCustomAttributes path, which already has its own try/catch.
        // See https://aka.ms/GlobalizationInvariantMode.
        string? name;
        try
        {
            var fullName = assembly.FullName;
            if (string.IsNullOrEmpty(fullName)) return false;
            var commaIndex = fullName.IndexOf(',');
            name = commaIndex < 0 ? fullName : fullName.Substring(0, commaIndex);
        }
        catch
        {
            return false;
        }

        if (name == null) return false;

        return name.StartsWith("System", StringComparison.Ordinal)
            || name.StartsWith("Microsoft", StringComparison.Ordinal)
            || name.StartsWith("netstandard", StringComparison.Ordinal)
            || name.Equals("mscorlib", StringComparison.Ordinal)
            || name.Equals("WindowsBase", StringComparison.Ordinal)
            || name.StartsWith("JasperFx", StringComparison.Ordinal)
            || name.StartsWith("Marten", StringComparison.Ordinal)
            || name.StartsWith("Wolverine", StringComparison.Ordinal)
            || name.StartsWith("Weasel", StringComparison.Ordinal)
            || name.StartsWith("Npgsql", StringComparison.Ordinal)
            || name.StartsWith("Newtonsoft.Json", StringComparison.Ordinal)
            || name.StartsWith("Polly", StringComparison.Ordinal)
            || name.StartsWith("Spectre.Console", StringComparison.Ordinal)
            || name.StartsWith("xunit", StringComparison.Ordinal)
            || name.StartsWith("FluentAssertions", StringComparison.Ordinal)
            || name.StartsWith("ImTools", StringComparison.Ordinal)
            || name.StartsWith("FastExpressionCompiler", StringComparison.Ordinal);
    }

    /// <summary>
    ///     marten#6226: a projection grouping by <c>IdentityFromTag&lt;TTag&gt;()</c> over a tag type the store never
    ///     registered. Such a tag is never stored, so the projection builds from the in-memory tag inline, from nothing
    ///     async, and a rebuild deletes what inline built. Refused here, at startup, rather than discovered that way.
    /// </summary>
    /// <remarks>
    ///     Only checked against an <see cref="EventRegistry" />, which is where the tag types are. A store that
    ///     registers tag types of its own accord (Marten's <c>AutoDiscoverTagTypes</c>) has done so by the time it
    ///     calls <see cref="AssertValidity{T}" />.
    /// </remarks>
    internal IEnumerable<string> FindUnregisteredIdentityTagTypes()
    {
        if (_events is not EventRegistry registry) yield break;

        var projections = All
            .Select(x => x is IProjectionWrapper wrapper ? wrapper.InnerProjection : x)
            .OfType<ITagGroupedProjection>()
            .Distinct();

        foreach (var projection in projections)
        {
            foreach (var tagType in projection.IdentityTagTypes)
            {
                if (registry.FindTagType(tagType) != null) continue;

                var name = projection is ProjectionBase p ? p.Name : projection.GetType().FullNameInCode();
                yield return
                    $"Projection '{name}' groups by IdentityFromTag<{tagType.NameInCode()}>(), but {tagType.FullNameInCode()} "
                    + "is not a registered tag type, so no event would ever carry a stored tag of it. Register it when "
                    + $"configuring the store: {Tags.TagTypeRegistration.RegistrationLine(tagType, null, null)}";
            }
        }
    }

    public void AssertValidity<T>(T options)
    {
        var all = All;
        foreach (var composite in all.OfType<CompositeProjection<TOperations, TQuerySession>>()) composite.ResetPrior();

        var subscriptions = Volatile.Read(ref _subscriptions);

        var duplicateNames = all.Select(x => x.Name).Concat(subscriptions.Select(x => x.Name))
            .GroupBy(x => x)
            .Where(x => x.Count() > 1)
            .Select(group =>
                $"Duplicate projection or subscription name '{group.Key}': {group.Select(x => x.ToString()).Join(", ")}. You can set the 'Name' property on the projection or subscription to override the default names and thus avoid duplicates.")
            .ToArray();

        if (duplicateNames.Any())
        {
            throw new DuplicateSubscriptionNamesException(duplicateNames.Join("; "));
        }

        // Unwrapped first, because a source is not necessarily the projection the user wrote. A bare
        // IJasperFxProjection is registered through a ProjectionWrapper, and the wrapper is not its
        // inner projection's type — so a projection carrying its own configuration checks used to be
        // skipped here without a word (jasperfx#845). Distinct() after flattening, so a projection
        // reachable both directly and through a wrapper is still asked exactly once.
        var messages = all.Concat(_liveAggregateSources.Values)
            .Select(x => x is IProjectionWrapper wrapper ? wrapper.InnerProjection : x)
            .OfType<IValidatedProjection<T>>()
            .Distinct()
            .SelectMany(x => x.ValidateConfiguration(options))
            .Concat(findInvalidPriorVersions(all))
            .Concat(FindOwnedNaturalKeysInComposites())
            .Concat(ResolveMappedNaturalKeys())
            .Concat(FindUnregisteredIdentityTagTypes())
            .Concat(findInlineProjectionsWaitingForRelease(all))
            .Concat(findVersionsWaitingForReleaseWithoutRollouts(all, subscriptions))
            .Concat(_events is EventRegistry registry ? registry.ValidateStreamIdentityTags() : [])
            .ToArray();

        _asyncShards = new Lazy<Dictionary<string, AsyncShard<TOperations, TQuerySession>>>(() =>
        {
            return all
                .Where(x => x.Lifecycle == ProjectionLifecycle.Async)
                .SelectMany(shardsOf)
                .Concat(subscriptions.SelectMany(x => x.Shards()))
                .ToDictionary(x => x.Name.Identity);
        });

        if (messages.Any())
        {
            throw new InvalidProjectionException(messages);
        }
    }

    // marten#6420: on a store that cannot store rollouts, a version that waits for a release could never be released.
    // An inline projection that waits already has its own message above.
    private IEnumerable<string> findVersionsWaitingForReleaseWithoutRollouts(
        IEnumerable<IProjectionSource<TOperations, TQuerySession>> all,
        IEnumerable<ISubscriptionSource<TOperations, TQuerySession>> subscriptions)
    {
        if (CanStoreRollouts) return [];

        return all.Where(x => x.Lifecycle != ProjectionLifecycle.Inline && x.Options.WaitsForRelease)
            .Select(x => x.Name)
            .Concat(subscriptions.Where(x => x.Options.WaitsForRelease).Select(x => x.Name))
            .Select(name =>
                $"Projection or subscription '{name}' is registered with {nameof(AsyncOptions.StartWhenReleased)}(), but this event store does not store projection rollouts, so it could never be released.");
    }

    // marten#6420: an inline projection runs inside the commit, where nothing could hold it
    private static IEnumerable<string> findInlineProjectionsWaitingForRelease(
        IEnumerable<IProjectionSource<TOperations, TQuerySession>> all)
        => all.Where(x => x.Lifecycle == ProjectionLifecycle.Inline && x.Options.WaitsForRelease)
            .Select(x =>
                $"Projection '{x.Name}' is registered inline with {nameof(AsyncOptions.StartWhenReleased)}(). Only an asynchronous projection or subscription can wait for a release.");
}

