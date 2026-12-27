using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using ImTools;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JasperFx.Events;

public partial class EventRegistry
{
    private static readonly HashSet<Type> PrimitiveIdentityTypes =
    [
        typeof(Guid), typeof(string), typeof(int), typeof(long), typeof(short), typeof(DateOnly)
    ];

    // Deliberately nullable, as in Marten (marten#5619): nothing calls TagTypeRegistration.Create except this
    // reflection, so a trimmer may legitimately remove it, and the consequence is only that tag types are not
    // discovered. Failing this type's initializer instead would take the whole store down over a feature an
    // application may not use.
    private static readonly MethodInfo? CreateTagTypeMethod =
        typeof(TagTypeRegistration).GetMethod(nameof(TagTypeRegistration.Create));

    /// <summary>
    ///     Whether <see cref="DiscoverTagTypesFrom" /> registers Dynamic Consistency Boundary tag types it can find, so
    ///     they need no explicit <see cref="RegisterTagType{TTag}()" />. It finds two kinds: the strong-typed identity of
    ///     each aggregate projection, so a projection keyed by, say, <c>TicketId</c> can be queried by that tag
    ///     (jasperfx#1349), and the type of each <see cref="DcbTagAttribute" /> member of an event type the store knows
    ///     when it starts (jasperfx#1451). Explicit registrations work either way and win over a discovered one.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Only has any effect in a store that calls <see cref="DiscoverTagTypesFrom" /> when it starts, and each
    ///         store sets its own default: a discovered tag type is a tag table (or the store's equivalent) like any
    ///         other, so for a store with a schema turning this on is a schema change. Marten's default is true; the
    ///         in-memory prototyping store's is true. False here, so a store that has not adopted it does not claim to.
    ///     </para>
    /// </remarks>
    public bool AutoDiscoverTagTypes { get; set; }

    /// <summary>
    ///     Register the strong-typed identity of each aggregate projection as a tag type, when
    ///     <see cref="AutoDiscoverTagTypes" /> is on (jasperfx#1349, lifted from Marten's <c>EventGraph</c>). A store
    ///     calls this once its projections are registered and before it builds its schema or appends an event.
    /// </summary>
    /// <param name="projections">
    ///     The store's projections, typically <c>ProjectionGraph.All</c>. Anything that is not an
    ///     <see cref="IAggregateProjection" /> is skipped, and a projection wrapper is looked through.
    /// </param>
    /// <param name="logger">Where a registration that could not be made is reported. Null logs nothing.</param>
    /// <returns>The tag types this call registered, in projection order.</returns>
    /// <remarks>
    ///     <para>
    ///         Primitive identities (<see cref="Guid" />, <see cref="string" />, <see cref="int" />, <see cref="long" />,
    ///         <see cref="short" />) are never tags, and a tag type already registered -- explicitly, or by an earlier
    ///         projection -- is left as it is. A discovered registration takes <see cref="DefaultTagTableSuffixFor" />
    ///         and is associated with the projection's aggregate type, except for a single-tag projection
    ///         (<see cref="ISingleTagProjection" />), whose documents are keyed by the tag rather than by a stream.
    ///     </para>
    ///     <para>
    ///         An identity that is not a strong-typed identifier at all is the ordinary case and is passed over
    ///         silently. Anything else -- under Native AOT, where <c>TagTypeRegistration&lt;,&gt;</c> cannot be
    ///         closed at runtime, or where the tag's members were trimmed away -- is logged as a warning naming the
    ///         explicit registration that replaces discovery, and never thrown: this runs while a store starts, and
    ///         it should not stop an application over a feature it may not use (marten#5649).
    ///     </para>
    ///     <para>
    ///         An identity, or a <see cref="DcbTagAttribute" /> member type, that wraps a value this store can't keep in a
    ///         tag table (<see cref="CanStoreTagValueType" />) is passed over with a warning that says why (jasperfx#1526).
    ///     </para>
    /// </remarks>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "TagTypeRegistration.Create reflects over the identity type. A failure is tolerated and logged with the explicit, trim-safe RegisterTagType<TTag, TInner> line that replaces discovery.")]
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "MakeGenericMethod over the projection's identity type, which the application registered. A failure is tolerated and logged with the explicit registration that replaces discovery.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
        Justification = "Closes TagTypeRegistration.Create<TTag> at runtime. Under Native AOT that can fail, which is caught and logged with the explicit RegisterTagType<TTag, TInner> line that closes the generic at compile time.")]
    public IReadOnlyList<ITagTypeRegistration> DiscoverTagTypesFrom(IEnumerable<object> projections, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(projections);

        if (!AutoDiscoverTagTypes) return [];

        logger ??= NullLogger.Instance;
        var discovered = new List<ITagTypeRegistration>();

        var unwrapped = projections
            .Select(x => x is IProjectionWrapper wrapper ? wrapper.InnerProjection : x)
            .ToList();

        // Projections first, so a tag type that is also an aggregate projection's identity keeps the aggregate
        // association only projection discovery knows to give it
        if (CreateTagTypeMethod != null)
        {
            discoverProjectionIdentities(unwrapped.OfType<IAggregateProjection>(), logger, discovered);
        }

        discoverDcbTagMemberTypes(eventTypesForTagDiscovery(unwrapped), logger, discovered);

        return discovered;
    }

    /// <summary>
    ///     The event types this registry knows apart from its projections' own, for <see cref="DiscoverTagTypesFrom" />
    ///     to read the <see cref="DcbTagAttribute" /> members of (jasperfx#1451). By default, every event type built or
    ///     added through this registry's own mapping. A store that keeps its event mappings elsewhere overrides this
    ///     to return them, so an event type it was told about with <c>AddEventType</c> is covered too.
    /// </summary>
    protected virtual IEnumerable<Type> KnownEventTypes()
    {
        return Volatile.Read(ref _eventTypes).Enumerate().Select(x => x.Key);
    }

    private List<Type> eventTypesForTagDiscovery(IEnumerable<object> projections)
    {
        var eventTypes = new List<Type>();
        var seen = new HashSet<Type>();

        void add(IEnumerable<Type>? types)
        {
            if (types == null) return;

            foreach (var type in types)
            {
                if (type != null && seen.Add(type)) eventTypes.Add(type);
            }
        }

        foreach (var projection in projections)
        {
            if (projection is IAggregateProjection aggregate) add(aggregate.AllEventTypes);
            if (projection is EventFilterable filterable) add(filterable.IncludedEventTypes);
        }

        add(KnownEventTypes());

        return eventTypes;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "The generated catalog builds the registration without reflection; the reflective fallback only runs for a tag type the source generator did not record, and a failure is logged with the explicit, trim-safe RegisterTagType<TTag, TInner> line.")]
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "See above.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
        Justification = "The reflective fallback is only taken with dynamic code available; under Native AOT a tag type the generator did not record is logged with the explicit registration instead.")]
    private void discoverDcbTagMemberTypes(IEnumerable<Type> eventTypes, ILogger logger, List<ITagTypeRegistration> discovered)
    {
        foreach (var eventType in eventTypes)
        {
            IReadOnlyList<DcbTagMember> members;
            try
            {
                members = DcbTagMembers.For(eventType);
            }
            catch (Exception e)
            {
                // A [DcbTag] member that can't be read is refused when the event is built; it is not this pass's to throw
                logger.LogWarning(e, "Unable to read the [DcbTag] members of event type {EventType} to discover their tag types",
                    eventType.FullNameInCode());
                continue;
            }

            foreach (var member in members)
            {
                var tagType = member.TagType;

                // A raw value is never discovered as a tag of its own, the same rule as projection identities
                if (PrimitiveIdentityTypes.Contains(tagType) || TagValueCodec.IsSupportedValueType(tagType)) continue;
                if (FindTagType(tagType) != null) continue;

                var suffix = DefaultTagTableSuffixFor(tagType);

                try
                {
                    var registration = DcbTagMembers.TryBuildGeneratedTagType(tagType, suffix);

                    if (registration == null)
                    {
                        if (!RuntimeFeature.IsDynamicCodeSupported || CreateTagTypeMethod == null)
                        {
                            logger.LogWarning(
                                "Unable to automatically register {TagType}, the tag type of [DcbTag] member {Member}, as an event tag type: the JasperFx.Events source generator did not record it and this image cannot discover it by reflection. Register it explicitly with {Registration}",
                                tagType.FullNameInCode(), member.ToString(),
                                TagTypeRegistration.RegistrationLine(tagType, null, null));
                            continue;
                        }

                        registration = (ITagTypeRegistration)CreateTagTypeMethod.MakeGenericMethod(tagType)
                            .Invoke(null, [suffix])!;
                    }

                    // jasperfx#1526: the store's own rule, the one every RegisterTagType overload checks
                    if (!CanStoreTagValueType(registration.SimpleType))
                    {
                        logger.LogWarning(
                            "Not registering {TagType}, the tag type of [DcbTag] member {Member}, as an event tag type: it wraps a {InnerType}, and a tag value must be one of {Supported}",
                            tagType.FullNameInCode(), member.ToString(), registration.SimpleType.FullNameInCode(),
                            string.Join(", ", StorableTagValueTypes.Select(x => x.Name)));
                        continue;
                    }

                    // A concurrent registration of the same tag type can win the add, and then it is not this
                    // call's to report
                    if (ReferenceEquals(AddTagType(registration), registration)) discovered.Add(registration);
                }
                catch (Exception e)
                {
                    var cause = e is TargetInvocationException { InnerException: not null } invocation
                        ? invocation.InnerException
                        : e;

                    logger.LogWarning(cause,
                        "Unable to automatically register {TagType}, the tag type of [DcbTag] member {Member}, as an event tag type. Register it explicitly with {Registration}",
                        tagType.FullNameInCode(), member.ToString(),
                        TagTypeRegistration.RegistrationLine(tagType, null, null));
                }
            }
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "TagTypeRegistration.Create reflects over the identity type. A failure is tolerated and logged with the explicit, trim-safe RegisterTagType<TTag, TInner> line that replaces discovery.")]
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "MakeGenericMethod over the projection's identity type, which the application registered. A failure is tolerated and logged with the explicit registration that replaces discovery.")]
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
        Justification = "Closes TagTypeRegistration.Create<TTag> at runtime. Under Native AOT that can fail, which is caught and logged with the explicit RegisterTagType<TTag, TInner> line that closes the generic at compile time.")]
    private void discoverProjectionIdentities(IEnumerable<IAggregateProjection> aggregates, ILogger logger,
        List<ITagTypeRegistration> discovered)
    {
        foreach (var projection in aggregates)
        {
            var identityType = projection.IdentityType;
            if (identityType == null || PrimitiveIdentityTypes.Contains(identityType)) continue;
            if (FindTagType(identityType) != null) continue;

            try
            {
                var registration = (ITagTypeRegistration)CreateTagTypeMethod!.MakeGenericMethod(identityType)
                    .Invoke(null, [DefaultTagTableSuffixFor(identityType)])!;

                // jasperfx#1526 (marten#6331): an identity wrapping a value this store can't keep in a tag table is passed
                // over and logged, never registered and then refused when the store is built
                if (!CanStoreTagValueType(registration.SimpleType))
                {
                    logUnstorableIdentity(logger, identityType, projection, registration.SimpleType);
                    continue;
                }

                // jasperfx#1420: a single-tag projection's documents are keyed by a tag, not by a stream, so its tag
                // is registered without the aggregate association that would make a DCB boundary route events to a
                // stream named by the tag value
                if (projection is not ISingleTagProjection) registration.ForAggregate(projection.AggregateType);

                // A concurrent registration of the same tag type can win the add, and then it is not this
                // call's to report
                if (ReferenceEquals(AddTagType(registration), registration)) discovered.Add(registration);
            }
            catch (Exception e) when (IsToleratedTagDiscoveryFailure(e, RuntimeFeature.IsDynamicCodeSupported))
            {
                // An identity that is simply not a strong-typed identifier is the ordinary case this pass has to
                // walk past, and it is not worth a word
            }
            catch (Exception e)
            {
                var cause = e is TargetInvocationException { InnerException: not null } invocation
                    ? invocation.InnerException
                    : e;

                logger.LogWarning(cause,
                    "Unable to automatically register the identity type {IdentityType} of projection {Projection} as an event tag type. Tag queries and boundary-aggregate fetches using this tag will not work. Register it explicitly with {Registration}",
                    identityType.FullNameInCode(), projection.GetType().FullNameInCode(),
                    TagTypeRegistration.RegistrationLine(identityType, null, projection.AggregateType));
            }
        }
    }

    /// <summary>
    ///     Whether a <see cref="DiscoverTagTypesFrom" /> failure is the ordinary kind: a projection identity that is not
    ///     a strong-typed identifier at all.
    /// </summary>
    /// <remarks>
    ///     Gated on <paramref name="canEmit" /> because <see cref="InvalidValueTypeException" /> does not only mean "not
    ///     a value type": under Native AOT, an application that does not root its own assembly loses the tag's members,
    ///     and <c>ValueTypeInfo</c> reports a perfectly good tag the same way. With no JIT nothing here is ordinary, so
    ///     it is logged (marten#5649). A parameter rather than a direct
    ///     <see cref="RuntimeFeature.IsDynamicCodeSupported" /> read so a JIT test can exercise the native branch.
    /// </remarks>
    internal static bool IsToleratedTagDiscoveryFailure(Exception e, bool canEmit)
    {
        if (!canEmit) return false;

        // ValueTypeInfo.ForType raises it before any generic is closed, and MethodInfo.Invoke wraps it
        for (var current = e; current != null; current = current.InnerException)
        {
            if (current is InvalidValueTypeException) return true;
        }

        return false;
    }
}
