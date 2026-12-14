using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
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
        typeof(Guid), typeof(string), typeof(int), typeof(long), typeof(short)
    ];

    // Deliberately nullable, as in Marten (marten#5619): nothing calls TagTypeRegistration.Create except this
    // reflection, so a trimmer may legitimately remove it, and the consequence is only that tag types are not
    // discovered. Failing this type's initializer instead would take the whole store down over a feature an
    // application may not use.
    private static readonly MethodInfo? CreateTagTypeMethod =
        typeof(TagTypeRegistration).GetMethod(nameof(TagTypeRegistration.Create));

    /// <summary>
    ///     Whether <see cref="DiscoverTagTypesFrom" /> registers the strong-typed identity of each aggregate projection
    ///     as a Dynamic Consistency Boundary tag type, so a projection keyed by, say, <c>TicketId</c> can be queried by
    ///     that tag without an explicit <see cref="RegisterTagType{TTag}()" /> (jasperfx#1349). Explicit registrations
    ///     work either way and win over a discovered one.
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

        if (!AutoDiscoverTagTypes || CreateTagTypeMethod == null) return [];

        logger ??= NullLogger.Instance;
        var discovered = new List<ITagTypeRegistration>();

        var aggregates = projections
            .Select(x => x is IProjectionWrapper wrapper ? wrapper.InnerProjection : x)
            .OfType<IAggregateProjection>();

        foreach (var projection in aggregates)
        {
            var identityType = projection.IdentityType;
            if (identityType == null || PrimitiveIdentityTypes.Contains(identityType)) continue;
            if (FindTagType(identityType) != null) continue;

            try
            {
                var registration = (ITagTypeRegistration)CreateTagTypeMethod.MakeGenericMethod(identityType)
                    .Invoke(null, [DefaultTagTableSuffixFor(identityType)])!;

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

        return discovered;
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
