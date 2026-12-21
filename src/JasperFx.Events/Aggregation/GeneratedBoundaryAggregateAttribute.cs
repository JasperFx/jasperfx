using System.Collections.Concurrent;
using System.Reflection;

namespace JasperFx.Events.Aggregation;

/// <summary>
/// Assembly-level attribute emitted by the source generator for a type it treats as a boundary aggregate
/// without <see cref="BoundaryAggregateAttribute" />, because the same compilation uses the type as a DCB boundary
/// model: the type of a Wolverine <c>[DcbModel]</c>, <c>[BoundaryModel]</c> or <c>[ReadDcbModel]</c> parameter, of an
/// <c>IEventBoundary&lt;T&gt;</c> parameter, or the type argument of a <c>FetchForWritingByTags&lt;T&gt;</c> /
/// <c>AggregateByTagsAsync&lt;T&gt;</c> call. The generator emits the type's <c>string</c>-keyed evolver beside it.
/// See <see href="https://github.com/JasperFx/jasperfx/issues/1454">#1454</see>.
/// </summary>
/// <remarks>
/// Event stores read it through <see cref="BoundaryAggregates.IsBoundaryAggregate" /> rather than directly, so an
/// inferred boundary aggregate and a <c>[BoundaryAggregate]</c> are one case at runtime.
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class GeneratedBoundaryAggregateAttribute : Attribute
{
    public GeneratedBoundaryAggregateAttribute(Type aggregateType)
    {
        AggregateType = aggregateType;
    }

    public Type AggregateType { get; }
}

/// <summary>
/// Whether a type is a DCB boundary aggregate, for an event store deciding the identity to close a boundary
/// fetch's <c>SingleStreamProjection&lt;T, TId&gt;</c> over. See
/// <see href="https://github.com/JasperFx/jasperfx/issues/1454">#1454</see>.
/// </summary>
public static class BoundaryAggregates
{
    private static readonly ConcurrentDictionary<Assembly, HashSet<Type>> _generated = new();

    /// <summary>
    /// True when <paramref name="aggregateType" /> is marked <see cref="BoundaryAggregateAttribute" />, or when the
    /// source generator found it used as a DCB boundary model in its own assembly and registered it with
    /// <see cref="GeneratedBoundaryAggregateAttribute" />. Either way the generator emitted an evolver keyed on
    /// <c>string</c> for it, so <c>string</c> is the identity that finds that evolver.
    /// </summary>
    /// <remarks>
    /// Not inherited, as <see cref="BoundaryAggregateAttribute" /> is not: the generator reads the attribute, and
    /// the use, off the type itself, so a subclass of a boundary aggregate has no evolver of its own.
    /// </remarks>
    public static bool IsBoundaryAggregate(Type aggregateType)
    {
        ArgumentNullException.ThrowIfNull(aggregateType);

        if (aggregateType.IsDefined(typeof(BoundaryAggregateAttribute), inherit: false)) return true;

        return _generated.GetOrAdd(aggregateType.Assembly, static assembly =>
        {
            var types = new HashSet<Type>();

            try
            {
                foreach (var attribute in assembly.GetCustomAttributes<GeneratedBoundaryAggregateAttribute>())
                {
                    types.Add(attribute.AggregateType);
                }
            }
            catch
            {
                // An assembly whose attributes cannot be loaded registers nothing, as ProjectionGraph treats it
            }

            return types;
        }).Contains(aggregateType);
    }
}
