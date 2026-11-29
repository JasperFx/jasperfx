using ImTools;

namespace JasperFx.CommandLine.Parsing;

/// <summary>
/// Registry for source-generated input parsers. The source generator emits
/// registration calls that populate this registry at startup. UsageGraph
/// checks here before falling back to reflection-based InputParser.
/// </summary>
/// <remarks>
/// Every member is safe to call from any thread. <see cref="Register"/> is called from the
/// <c>[ModuleInitializer]</c> that JasperFx.SourceGenerator emits into each assembly with command
/// inputs, and two such assemblies can load on different threads at once. An exception thrown there
/// is cached by the runtime, so every later use of that assembly fails with a
/// <see cref="TypeInitializationException"/> for the life of the process (jasperfx#1303).
/// </remarks>
public static class GeneratedParserRegistry
{
    // Copy-on-write: writers replace the map under _lock so no registration is lost, readers take
    // whichever map is current without locking. The map itself is immutable, so a reader never sees
    // one half-written.
    private static readonly object _lock = new();
    private static volatile ImHashMap<Type, IGeneratedInputParser> _parsers =
        ImHashMap<Type, IGeneratedInputParser>.Empty;

    /// <summary>
    /// Registers a generated parser for its <see cref="IGeneratedInputParser.InputType"/>. The last
    /// parser registered for a type replaces any earlier one.
    /// </summary>
    public static void Register(IGeneratedInputParser parser)
    {
        var inputType = parser.InputType;

        lock (_lock)
        {
            _parsers = _parsers.AddOrUpdate(inputType, parser);
        }
    }

    public static List<ITokenHandler>? TryGetHandlers(Type inputType)
    {
        return _parsers.TryFind(inputType, out var parser) ? parser.BuildHandlers() : null;
    }

    /// <summary>
    /// Returns true if a generated parser exists for the given input type.
    /// </summary>
    public static bool HasParser(Type inputType)
    {
        return _parsers.Contains(inputType);
    }

    /// <summary>
    /// Clears all registered parsers. Used for testing.
    /// </summary>
    public static void Clear()
    {
        lock (_lock)
        {
            _parsers = ImHashMap<Type, IGeneratedInputParser>.Empty;
        }
    }
}
