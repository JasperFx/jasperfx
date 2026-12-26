using System.Text.Json.Serialization;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;

namespace JasperFx.Events.Descriptors;

public class SubscriptionDescriptor : OptionsDescription
{
    public SubscriptionType SubscriptionType { get; }
    
    

    [JsonConstructor]
    public SubscriptionDescriptor(SubscriptionType subscriptionType)
    {
        SubscriptionType = subscriptionType;
    }

    public SubscriptionDescriptor(ISubscriptionSource subject, IEventStore store)
    {
        // Explicitly build — no reflection via base(subject)
        Subject = subject.GetType().FullName ?? subject.GetType().Name;
        SubscriptionType = subject.Type;

        // The CLR type that implements this projection/subscription, plus — for self-aggregating
        // projections (Snapshot<T> / SingleStreamProjection<T>) — the aggregate/document type, so
        // consumers can display "what .NET type implements this projection". This is diagnostics-only
        // metadata, so a source that fails to supply a type leaves the property null rather than
        // blowing up the whole Describe() pipeline.
        if (subject.ImplementationType is { } implementationType)
        {
            ImplementationType = TypeDescriptor.For(implementationType);
        }

        if (subject is IAggregateProjection { AggregateType: { } aggregateType } aggregation)
        {
            AggregateType = TypeDescriptor.For(aggregateType);

            // jasperfx#1004: the TId of SingleStreamProjection<TDoc, TId> and friends
            if (aggregation.IdentityType is { } identityType)
            {
                IdentityType = TypeDescriptor.For(identityType);
            }
        }

        ReadRegistrationFrom(subject, store);

        // marten#6003: whether a failing identity of this projection can be parked, and why or why not
        var access = subject is IHasIdentityAccess identified
            ? identified.IdentityAccess
            : JasperFx.Events.Projections.IdentityAccess.NotSupported(subject.Type == SubscriptionType.Subscription
                ? "A subscription has no identities to park."
                : "Only an aggregation projection has identities to park.");

        IdentityAccess = access.Class;
        IdentityAccessReason = access.Reason;
        CanPark = access.CanPark;
    }

    /// <summary>
    /// marten#6003: how the daemon finds one identity's events for this projection. See
    /// <see cref="JasperFx.Events.Projections.IdentityAccessClass" />.
    /// </summary>
    public IdentityAccessClass? IdentityAccess { get; set; }

    /// <summary>
    /// marten#6003: why the projection has its <see cref="IdentityAccess" />, and what to change when it can't park.
    /// </summary>
    public string? IdentityAccessReason { get; set; }

    /// <summary>
    /// marten#6003: does the daemon park a failing identity of this projection when the error action is park? When
    /// false, a failure falls back to pausing the shard.
    /// </summary>
    public bool CanPark { get; set; }

    /// <summary>
    /// Take everything that depends on how a projection was registered from <paramref name="subject" />:
    /// its name, version, lifecycle and shards, the metrics and spans those imply, and the events and types
    /// it declares. A container-scoped wrapper calls this on the description of the instance it resolved,
    /// which keeps whatever that instance said about itself and has seen none of this.
    /// </summary>
    internal void ReadRegistrationFrom(ISubscriptionSource subject, IEventStore store)
    {
        Name = subject.Name;
        Version = subject.Version;
        PriorVersion = subject.PriorVersion;
        ShardNames = subject.ShardNames();
        if (PriorVersion is { } prior)
        {
            ShardNames = ShardNames
                .Concat(ShardNames.Select(x => ShardName.Compose(x.Name, x.ShardKey, x.TenantId, prior)))
                .ToArray();
        }

        Lifecycle = subject.Lifecycle;

        AppliedEvents = appliedEventsFor(subject);
        PublishedTypes = publishedTypesFor(subject);

        _metrics.Clear();
        _activities.Clear();

        if (Lifecycle == ProjectionLifecycle.Async)
        {
            foreach (var shardName in ShardNames)
            {
                var metrics = new SubscriptionMetrics(store, shardName, "database://database".ToUri());
                _metrics.Add(new MetricDescriptor(metrics.GapMetricName, MetricsType.Histogram)
                {
                    DatabaseCardinality = store.DatabaseCardinality,
                    HasMultipleTenants = store.HasMultipleTenants,
                    Units = "Events"
                });
            
                _activities.Add(new ActivitySpanDescriptor(metrics.ExecutionSpanName));
                _activities.Add(new ActivitySpanDescriptor(metrics.LoadingSpanName));
                _activities.Add(new ActivitySpanDescriptor(metrics.GroupingSpanName));
            }
        }
    }

    private readonly List<ActivitySpanDescriptor> _activities = new();

    public ActivitySpanDescriptor[] ActivitySpans
    {
        get
        {
            return _activities.ToArray();
        }
        set
        {
            _activities.Clear();
            _activities.AddRange(value);
        }
    }

    private readonly List<MetricDescriptor> _metrics = new();

    public new MetricDescriptor[] Metrics
    {
        get => _metrics.ToArray();
        set
        {
            _metrics.Clear();
            _metrics.AddRange(value);
        }
    }

    public ProjectionLifecycle Lifecycle { get; set; }
    
    public ShardName[] ShardNames { get; set; }

    public string Name { get; set; }
    public uint Version { get; set; }

    /// <summary>
    /// marten#6420: the version that still runs next to <see cref="Version" /> and that readers are served from, or
    /// null when only <see cref="Version" /> runs. <see cref="ShardNames" /> lists the shards of both.
    /// </summary>
    public uint? PriorVersion { get; set; }

    public List<EventDescriptor> Events { get; set; } = new();

    /// <summary>The CLR type that implements this projection/subscription.</summary>
    public TypeDescriptor? ImplementationType { get; set; }

    /// <summary>
    /// For self-aggregating projections (Snapshot&lt;T&gt; / SingleStreamProjection&lt;T&gt;), the
    /// aggregate/document type T. Null for non-aggregating subscriptions/projections.
    /// </summary>
    public TypeDescriptor? AggregateType { get; set; }

    /// <summary>
    /// For an aggregation projection, the identity type of its document — the <c>TId</c> of
    /// <c>SingleStreamProjection&lt;TDoc, TId&gt;</c> or <c>MultiStreamProjection&lt;TDoc, TId&gt;</c>, e.g. a
    /// strong-typed <c>OrderId</c>, <see cref="Guid"/> or <see cref="string"/> (jasperfx#1004). Null for
    /// anything else.
    /// </summary>
    /// <remarks>
    /// For a single-stream projection this is the aggregate's stream identity, which
    /// <c>ProjectionEventModelSource</c> stamps on the Event Model's <c>AggregateDescriptor.IdentityType</c>.
    /// </remarks>
    public TypeDescriptor? IdentityType { get; set; }

    /// <summary>
    /// The event types this projection applies — what its <c>Apply</c> / <c>Create</c> /
    /// <c>Evolve</c> methods take, or the allow list it was configured with (jasperfx#825).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The store knows this exactly and nothing store-neutral could read it: the projection's applied
    /// event set is the whole role content of a State View slice, and without it a View slice exists
    /// on an Event Model canvas only when a human declared one.
    /// <c>ProjectionEventModelSource</c> is what reads this.
    /// </para>
    /// <para>
    /// Derived here rather than on each store, so all three inherit it: an
    /// <see cref="IAggregateProjection"/> is asked for its <c>AllEventTypes</c> (the real apply set,
    /// resolved from method signatures), and anything else falls back to the
    /// <see cref="IEventFilterable"/> allow list, which is what an <c>EventProjection</c> or a
    /// subscription carries. <b>Empty is a legitimate answer</b> and means "this subscription did not
    /// narrow its event types", not "it applies nothing" — an unfiltered subscription sees every
    /// event in the store.
    /// </para>
    /// </remarks>
    public TypeDescriptor[] AppliedEvents { get; set; } = [];

    private TypeDescriptor[] _publishedTypes = [];

    /// <summary>
    /// The types this projection declares that it writes (jasperfx#1102): its aggregate document, every
    /// document an event projection creates or stores, every member's documents for a composite, and
    /// anything named for teardown through <see cref="AsyncOptions.DeleteViewTypeOnTeardown(Type)" />.
    /// Distinct, in ordinal order by full name, so a descriptor does not reorder between runs. Never null.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A list, where <see cref="AggregateType" /> is one type, because an event projection can write
    /// several. The two answer different questions and neither replaces the other:
    /// <see cref="AggregateType" /> is what is aggregated and is null for an event projection, and for a
    /// composite this is what its members write.
    /// </para>
    /// <para>
    /// These are the projection's own declarations, read from <c>PublishedTypes()</c> without running or
    /// validating anything, so they are not all documents of the store: an EF Core projection's type is
    /// an entity of its <c>DbContext</c>, and a teardown rule can name a type another projection also
    /// writes.
    /// </para>
    /// <para>
    /// <b>Empty is a legitimate answer</b> and does not mean "writes nothing". A subscription writes
    /// nothing, but a flat table projection writes rows that have no type, and a bare
    /// <c>IProjection</c> or an EF Core event projection says what it writes only when it implements
    /// <see cref="IPublishesTypes" /> or its registration names a type with
    /// <see cref="AsyncOptions.DeleteViewTypeOnTeardown(Type)" /> (wolverine#6713).
    /// </para>
    /// </remarks>
    public TypeDescriptor[] PublishedTypes
    {
        get => _publishedTypes;

        // A payload that spells the field null reads the same as one written before it existed
        set => _publishedTypes = value ?? [];
    }

    /// <inheritdoc cref="PublishedTypes" />
    private static TypeDescriptor[] publishedTypesFor(ISubscriptionSource subject)
    {
        if (subject is not IPublishesTypes source) return [];

        // Diagnostics-only metadata, for the same reason as ImplementationType above: PublishedTypes() is
        // a public virtual that anybody can override, and one bad projection must not lose the whole
        // Describe() pipeline.
        try
        {
            return source.PublishedTypes()
                .Select(TypeDescriptor.For)
                .Distinct()
                .OrderBy(x => x.FullName, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <inheritdoc cref="AppliedEvents" />
    private static TypeDescriptor[] appliedEventsFor(ISubscriptionSource subject)
    {
        var types = subject switch
        {
            IAggregateProjection aggregation => aggregation.AllEventTypes.AsEnumerable(),
            EventFilterable filterable => filterable.IncludedEventTypes,
            _ => [],
        };

        // Distinct because a projection may name one event type through several routes -- an Apply
        // overload and an explicit IncludeType<T>() -- and a canvas draws one sticky per event.
        return types.Distinct().Select(TypeDescriptor.For).ToArray();
    }

    /// <summary>
    /// Agent URIs that would be assigned for each shard of this subscription
    /// as per EventSubscriptionAgentFamily conventions
    /// </summary>
    public string[] AgentUris { get; set; } = [];
}