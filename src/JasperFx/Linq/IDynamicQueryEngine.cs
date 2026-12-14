using System.Diagnostics.CodeAnalysis;

namespace JasperFx.Linq;

/// <summary>
/// Composes <see cref="DynamicQueryText" /> onto an <see cref="IQueryable" /> — the engine behind
/// <see cref="DynamicQuery" /> and <c>DocumentQueryOptions.ApplyCriteriaTo</c> (jasperfx#1417).
/// </summary>
/// <remarks>
/// The core JasperFx package defines the hook but ships no engine, so that System.Linq.Dynamic.Core never reaches an
/// application that does not ask for it. The <c>JasperFx.DynamicLinq</c> package provides one and is found
/// automatically when it is deployed with the application (see <see cref="DynamicQueryEngineAttribute" />); another
/// can be registered with <see cref="DynamicQuery.RegisterEngine" />. With no engine, <see cref="DynamicQuery.IsAvailable" />
/// is false and text criteria are refused rather than ignored.
/// </remarks>
public interface IDynamicQueryEngine
{
    /// <summary>
    /// Compose <paramref name="query" /> onto <paramref name="source" /> without executing it.
    /// </summary>
    /// <exception cref="DynamicQueryException">
    /// The text does not parse, names a member <typeparamref name="T" /> does not have, or is refused by the engine's
    /// own allow-list or by <paramref name="policy" />.
    /// </exception>
    [RequiresDynamicCode(DynamicQuery.AotMessage)]
    [RequiresUnreferencedCode(DynamicQuery.AotMessage)]
    IQueryable<T> Apply<T>(IQueryable<T> source, DynamicQueryText query, DynamicQueryPolicy policy);

    /// <summary>
    /// Compose <paramref name="query" /> onto a source whose element type is known only at runtime.
    /// </summary>
    [RequiresDynamicCode(DynamicQuery.AotMessage)]
    [RequiresUnreferencedCode(DynamicQuery.AotMessage)]
    IQueryable Apply(IQueryable source, DynamicQueryText query, DynamicQueryPolicy policy);

    /// <summary>
    /// Parse and check <paramref name="query" /> against <paramref name="elementType" /> without a source.
    /// </summary>
    [RequiresDynamicCode(DynamicQuery.AotMessage)]
    [RequiresUnreferencedCode(DynamicQuery.AotMessage)]
    void Validate(Type elementType, DynamicQueryText query, DynamicQueryPolicy policy);
}

/// <summary>
/// Declares the <see cref="IDynamicQueryEngine" /> an assembly provides, so that <see cref="DynamicQuery" /> can find it
/// by the assembly's name without the application referencing any of its types (jasperfx#1417).
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class DynamicQueryEngineAttribute : Attribute
{
    public DynamicQueryEngineAttribute(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
        Type engineType)
    {
        EngineType = engineType;
    }

    /// <summary>The engine type, which must implement <see cref="IDynamicQueryEngine" /> and have a public parameterless constructor.</summary>
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
    public Type EngineType { get; }
}
