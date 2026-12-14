using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace JasperFx.Linq;

/// <summary>
/// Turns predicate and ordering <em>text</em> into a composed <see cref="IQueryable" /> over an element type known only
/// at runtime, so the store's own LINQ provider does the translation (jasperfx#869). The work is done by an
/// <see cref="IDynamicQueryEngine" />; this class finds and calls it (jasperfx#1417).
/// </summary>
/// <remarks>
/// <para>
/// <b>Finding the engine.</b> The core JasperFx package ships no engine, so System.Linq.Dynamic.Core never reaches an
/// application that does not ask for it — a Native AOT application on any store above all. The engine is the
/// <c>JasperFx.DynamicLinq</c> package. When it is deployed with the application, the first use of this class loads
/// it by name and creates the engine its <see cref="DynamicQueryEngineAttribute" /> names, so neither the application
/// nor the store calling this has to reference it. <see cref="RegisterEngine" /> sets an engine explicitly.
/// </para>
/// <para>
/// <b>Without an engine</b> <see cref="IsAvailable" /> is false, <see cref="Apply{T}" /> and <see cref="Validate" />
/// refuse with a <see cref="NotSupportedException" /> naming the package, and nothing happens at startup: the lookup
/// runs on first use, once, and a missing package is an answer, not an error. In a process that cannot run dynamic
/// code (Native AOT) there is no lookup at all and <see cref="IsAvailable" /> is always false.
/// </para>
/// <para>
/// The dialect, the allow-list and the policy are described on the engine; see the JasperFx docs, "Dynamic LINQ Queries".
/// </para>
/// </remarks>
public static class DynamicQuery
{
    /// <summary>The package that provides the engine, loaded by name when no engine is registered.</summary>
    public const string EnginePackage = "JasperFx.DynamicLinq";

    internal const string AotMessage =
        "Applies predicate text to a runtime element type: closes Queryable operators over it with MakeGenericMethod, and the engine resolves members reflectively. Not supported under Native AOT or full trimming.";

    private static readonly object _lock = new();
    private static IDynamicQueryEngine? _engine;
    private static bool _lookedUp;

    /// <summary>
    /// Whether text criteria can be applied in this process: dynamic code is supported and an engine is registered or
    /// found. Never throws.
    /// </summary>
    public static bool IsAvailable => Engine != null;

    /// <summary>
    /// The registered engine, found on first use from the <see cref="EnginePackage" /> package when none was
    /// registered; null when there is none, and always null in a process that cannot run dynamic code.
    /// </summary>
    public static IDynamicQueryEngine? Engine
    {
        get
        {
            if (!RuntimeFeature.IsDynamicCodeSupported)
            {
                return null;
            }

            var engine = Volatile.Read(ref _engine);
            if (engine != null || Volatile.Read(ref _lookedUp))
            {
                return engine;
            }

            lock (_lock)
            {
                if (!_lookedUp)
                {
                    _engine ??= findEnginePackage();
                    Volatile.Write(ref _lookedUp, true);
                }

                return _engine;
            }
        }
    }

    /// <summary>
    /// Use <paramref name="engine" /> for every text query in this process, in place of any engine found or registered
    /// before.
    /// </summary>
    public static void RegisterEngine(IDynamicQueryEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);

        lock (_lock)
        {
            Volatile.Write(ref _engine, engine);
            Volatile.Write(ref _lookedUp, true);
        }
    }

    // Tests only: forget the engine, so the next use looks it up again.
    internal static void ResetEngine()
    {
        lock (_lock)
        {
            Volatile.Write(ref _engine, null);
            Volatile.Write(ref _lookedUp, false);
        }
    }

    /// <summary>
    /// Compose <paramref name="query" /> onto <paramref name="source" />. Returns <paramref name="source" /> itself when
    /// the query is empty, with or without an engine.
    /// </summary>
    /// <exception cref="DynamicQueryException">
    /// The text does not parse, names a member <typeparamref name="T" /> does not have, or is refused by the engine's
    /// allow-list or the policy.
    /// </exception>
    /// <exception cref="NotSupportedException">No engine is available in this process.</exception>
    [RequiresDynamicCode(AotMessage)]
    [RequiresUnreferencedCode(AotMessage)]
    public static IQueryable<T> Apply<T>(IQueryable<T> source, DynamicQueryText query, DynamicQueryPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(query);

        return query.IsEmpty ? source : requireEngine().Apply(source, query, policy ?? DynamicQueryPolicy.Default);
    }

    /// <summary>
    /// Compose <paramref name="query" /> onto a source whose element type is known only at runtime.
    /// </summary>
    /// <inheritdoc cref="Apply{T}" />
    [RequiresDynamicCode(AotMessage)]
    [RequiresUnreferencedCode(AotMessage)]
    public static IQueryable Apply(IQueryable source, DynamicQueryText query, DynamicQueryPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(query);

        return query.IsEmpty ? source : requireEngine().Apply(source, query, policy ?? DynamicQueryPolicy.Default);
    }

    /// <summary>
    /// Parse and check <paramref name="query" /> against <paramref name="elementType" /> without a source — to answer
    /// "is this text acceptable" before there is anything to run it against.
    /// </summary>
    /// <remarks>
    /// Passing is necessary but not sufficient: a store's provider can still refuse a shape it cannot translate when
    /// the query runs.
    /// </remarks>
    /// <exception cref="DynamicQueryException">As for <see cref="Apply{T}" />.</exception>
    /// <exception cref="NotSupportedException">No engine is available in this process.</exception>
    [RequiresDynamicCode(AotMessage)]
    [RequiresUnreferencedCode(AotMessage)]
    public static void Validate(Type elementType, DynamicQueryText query, DynamicQueryPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(elementType);
        ArgumentNullException.ThrowIfNull(query);

        if (!query.IsEmpty)
        {
            requireEngine().Validate(elementType, query, policy ?? DynamicQueryPolicy.Default);
        }
    }

    /// <summary>Why text criteria are not available in this process, for a refusal message.</summary>
    public static string UnavailableReason => RuntimeFeature.IsDynamicCodeSupported
        ? $"no dynamic query engine is registered. Text predicates and orderings need the {EnginePackage} package deployed with the application."
        : "this process cannot run dynamic code (Native AOT), and text predicates and orderings are translated with runtime code generation.";

    private static IDynamicQueryEngine requireEngine()
        => Engine ?? throw new NotSupportedException($"Dynamic queries are not available: {UnavailableReason}");

    // Loads the engine package by name and creates the engine it declares. Only reached when dynamic code is
    // supported, so a Native AOT image never compiles it. A missing package, or one that declares no engine, is the
    // answer "no engine", never an exception.
    private static IDynamicQueryEngine? findEnginePackage()
    {
        Assembly assembly;
        try
        {
            assembly = Assembly.Load(new AssemblyName(EnginePackage));
        }
        catch (Exception)
        {
            return null;
        }

        var attribute = assembly.GetCustomAttribute<DynamicQueryEngineAttribute>();
        if (attribute == null)
        {
            return null;
        }

        return Activator.CreateInstance(attribute.EngineType) as IDynamicQueryEngine;
    }
}
