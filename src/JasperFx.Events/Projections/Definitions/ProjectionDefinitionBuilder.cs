using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace JasperFx.Events.Projections.Definitions;

/// <summary>
/// A projection that can say more about its own definition than its name, version and kind (jasperfx#1575).
/// The aggregation, event and composite projection bases implement it. A store's own projection type, such as a
/// flat table projection, implements it to add the components only it knows.
/// </summary>
public interface IProjectionDefinitionSource
{
    /// <summary>
    /// Add this projection's components to <paramref name="builder" />. Called once per definition, after the
    /// projection was validated. It must read types and signatures only, and never a method body.
    /// </summary>
    void DescribeDefinition(ProjectionDefinitionBuilder builder);
}

/// <summary>
/// Collects the components of one <see cref="ProjectionDefinition" /> (jasperfx#1575). Passed to
/// <see cref="IProjectionDefinitionSource.DescribeDefinition" />.
/// </summary>
[UnconditionalSuppressMessage("Trimming", "IL2070:DynamicallyAccessedMembers",
    Justification = "Class-level: reads the public members of a projection's document type and the public handler signatures of its aggregate and projection types. Those types are registered with the event store and its serializer, which is what preserves them. A member the trimmer removed is a member nothing serializes.")]
[UnconditionalSuppressMessage("Trimming", "IL2075:DynamicallyAccessedMembers",
    Justification = "Class-level: see IL2070. Member types are walked from a registered document type.")]
[UnconditionalSuppressMessage("Trimming", "IL2067:DynamicallyAccessedMembers",
    Justification = "Class-level: see IL2070.")]
[UnconditionalSuppressMessage("Trimming", "IL2072:DynamicallyAccessedMembers",
    Justification = "Class-level: see IL2070.")]
public sealed class ProjectionDefinitionBuilder
{
    private const int MaxMemberDepth = 4;

    private static readonly string[] AggregateHandlerNames = ["Apply", "Create", "ShouldDelete", "Evolve", "EvolveAsync"];

    private readonly SortedDictionary<string, string> _components = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, SortedSet<string>> _sets = new(StringComparer.Ordinal);
    private readonly List<string> _codeNotes = new();
    private readonly List<string> _documentNotes = new();
    private readonly List<ProjectionDefinition> _members = new();
    private readonly HashSet<Type> _codeRead = new();
    private readonly Dictionary<string, int> _codeSchemes = new(StringComparer.Ordinal);
    private int _scheme;

    // Until the class of the projection was looked at, it can't be told
    private bool? _readsVersion;

    internal ProjectionDefinitionBuilder(string name, uint version)
    {
        Name = name;
        Version = version;
    }

    public string Name { get; }
    public uint Version { get; }

    /// <summary>Set a component. A later value for the same key replaces the earlier one.</summary>
    public ProjectionDefinitionBuilder Set(string key, string value)
    {
        _components[key] = value;
        return this;
    }

    /// <summary>
    /// Add one value to a component that lists several, such as the kinds of handler of an event type. The
    /// values are written in ordinal order, separated by commas.
    /// </summary>
    public ProjectionDefinitionBuilder AddTo(string key, string value)
    {
        if (!_sets.TryGetValue(key, out var set))
        {
            set = new SortedSet<string>(StringComparer.Ordinal);
            _sets[key] = set;
        }

        set.Add(value);
        return this;
    }

    /// <summary>
    /// The document type and its serialized members as <c>name: type</c>: public instance properties and
    /// fields, walked into the member types that are declared outside the base class library, four levels deep
    /// at most.
    /// </summary>
    public ProjectionDefinitionBuilder Document(Type documentType)
    {
        Set(DefinitionKeys.Document, DefinitionTypeNames.For(documentType));
        describeMembers(documentType, string.Empty, 0, [documentType]);
        return this;
    }

    /// <summary>The identity type of the document.</summary>
    public ProjectionDefinitionBuilder Identity(Type identityType)
    {
        return Set(DefinitionKeys.Identity, DefinitionTypeNames.For(identityType));
    }

    /// <summary>One kind of handler for an event type: <c>Apply</c>, <c>Create</c>, <c>ShouldDelete</c>, ...</summary>
    public ProjectionDefinitionBuilder Handler(Type eventType, string kind)
    {
        return AddTo(DefinitionKeys.Event + DefinitionTypeNames.For(eventType), kind);
    }

    /// <summary>The projection takes every event type.</summary>
    public ProjectionDefinitionBuilder HandlesEveryEvent()
    {
        return Set(DefinitionKeys.Events, "all");
    }

    /// <summary>One kind of identity rule for a subject, such as <c>Identity</c> for an event type.</summary>
    public ProjectionDefinitionBuilder IdentityRule(string subject, string kind)
    {
        return AddTo(DefinitionKeys.IdentityRule + subject, kind);
    }

    /// <summary>The definition of a member of a composite projection.</summary>
    public ProjectionDefinitionBuilder Member(ProjectionDefinition member)
    {
        _members.Add(member);
        return this;
    }

    /// <summary>
    /// Record the kinds of conventional handler a type declares for the event types in
    /// <paramref name="eventTypes" />, from the signatures of its public <c>Apply</c>, <c>Create</c> and
    /// <c>ShouldDelete</c> methods (and <paramref name="otherNames" />). A handled event type no signature
    /// accounts for is recorded as <c>handled</c>.
    /// </summary>
    public ProjectionDefinitionBuilder HandlersFromSignatures(IReadOnlyCollection<Type> eventTypes, Type? aggregateType,
        IEnumerable<Type> searchTypes, params string[] otherNames)
    {
        string[] names = ["Apply", "Create", "ShouldDelete", ..otherNames];

        foreach (var searchType in searchTypes)
        {
            for (var type = searchType; type != null && type != typeof(object) && !ProjectionDefinition.IsFrameworkAssembly(type.Assembly); type = type.BaseType)
            {
                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if (Array.IndexOf(names, method.Name) < 0) continue;

                    Type? eventType;
                    try
                    {
                        eventType = method.GetEventType(aggregateType);
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    if (eventType == null) continue;

                    foreach (var handled in eventTypes)
                    {
                        if (handled != eventType && !eventType.IsAssignableFrom(handled)) continue;

                        Handler(handled, method.Name);
                    }
                }
            }
        }

        // A public constructor that takes one event creates the aggregate from it
        if (aggregateType != null)
        {
            foreach (var constructor in aggregateType.GetConstructors())
            {
                var parameters = constructor.GetParameters();
                if (parameters.Length != 1) continue;

                var eventType = parameters[0].ParameterType.UnwrapEventType();
                if (eventType == null || !eventTypes.Contains(eventType)) continue;

                Handler(eventType, "Create");
            }
        }

        // Handled, but by nothing a signature shows: an Evolve method, IncludeType<T>(), a lambda
        foreach (var eventType in eventTypes)
        {
            if (!_sets.ContainsKey(DefinitionKeys.Event + DefinitionTypeNames.For(eventType))) Handler(eventType, "handled");
        }

        return this;
    }

    /// <summary>
    /// Read the code hashes of a projection class and of its base classes up to the framework's. Every class in
    /// that chain is one an application can change, so a class the source generator did not hash is recorded as
    /// not visible.
    /// </summary>
    public ProjectionDefinitionBuilder CodeOfProjection(Type projectionType)
    {
        _readsVersion ??= false;

        for (var type = projectionType; type != null && type != typeof(object) && !ProjectionDefinition.IsFrameworkAssembly(type.Assembly); type = type.BaseType)
        {
            if (ProjectionCodeHashes.ClassOf(type) is not { Scheme: >= 2, ReadsVersion: false }) _readsVersion = true;

            if (!readCode(type))
            {
                CodeNotVisible(
                    $"{DefinitionTypeNames.For(type)} was not seen by the source generator ({describeAssembly(type.Assembly)})");
            }
        }

        return this;
    }

    /// <summary>
    /// Read the code hashes of an aggregate or document type and its base classes. One that declares handlers, or other
    /// code that its signatures show, and that the source generator did not hash is recorded as not visible. A type with
    /// nothing but properties has no code to see.
    /// </summary>
    public ProjectionDefinitionBuilder CodeOfAggregate(Type aggregateType)
    {
        for (var type = aggregateType; type != null && type != typeof(object) && !ProjectionDefinition.IsFrameworkAssembly(type.Assembly); type = type.BaseType)
        {
            if (type.Namespace is { } ns && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal))) break;

            if (readCode(type)) continue;

            if (declaresHandler(type))
            {
                CodeNotVisible(
                    $"the handlers on {DefinitionTypeNames.For(type)} were not seen by the source generator ({describeAssembly(type.Assembly)})");
            }
            else if (declaresCode(type))
            {
                _documentNotes.Add(
                    $"the code of the document class {DefinitionTypeNames.For(type)} was not seen by the source generator, which finds a document in the project of its projection");
            }
        }

        return this;
    }

    // jasperfx#1571: the code of a grouper, or of the class a grouping delegate was written in. Nested in the projection
    // class (a closure is) it is part of that class's hash.
    internal void CodeOfGrouping(Type? type, Type projectionType)
    {
        for (var outer = type; outer != null; outer = outer.DeclaringType)
        {
            var definition = outer.IsGenericType ? outer.GetGenericTypeDefinition() : outer;
            if (_codeRead.Contains(definition)) return;
        }

        if (type != null && readCode(type)) return;

        CodeNotVisible(type == null
            ? "a grouping rule was built at runtime"
            : $"{DefinitionTypeNames.For(type)}, which takes part in the grouping of {DefinitionTypeNames.For(projectionType)}, was not seen by the source generator");
    }

    /// <summary>Say that a part of the projection's code is not in the definition, and why.</summary>
    public ProjectionDefinitionBuilder CodeNotVisible(string note)
    {
        if (!_codeNotes.Contains(note)) _codeNotes.Add(note);
        return this;
    }

    internal ProjectionDefinition Build()
    {
        foreach (var pair in _sets) _components[pair.Key] = string.Join(",", pair.Value);

        var hasCode = _components.Keys.Any(DefinitionKeys.IsCode);

        // When nothing at all was hashed, the notes say so already
        if (hasCode) foreach (var note in _documentNotes) CodeNotVisible(note);

        // An assembly that was built with an earlier source generator. Its hashes say so themselves, because the definition
        // has one scheme for all of them
        foreach (var (key, scheme) in _codeSchemes)
        {
            if (scheme != _scheme) _components[key] = $"{scheme}:{_components[key]}";
        }

        var visibility = _codeNotes.Count == 0
            ? ProjectionCodeVisibility.Visible
            : hasCode
                ? ProjectionCodeVisibility.Partial
                : ProjectionCodeVisibility.NotVisible;

        return new ProjectionDefinition(Name, Version, hasCode ? _scheme : 0, visibility, _codeNotes, _components, _members)
        {
            ReadsVersion = _members.Count > 0 ? _members.Any(x => x.ReadsVersion != false) : _readsVersion ?? true
        };
    }

    private bool readCode(Type type)
    {
        var hashes = ProjectionCodeHashes.For(type);
        if (hashes.Count == 0) return false;
        if (!_codeRead.Add(type.IsGenericType ? type.GetGenericTypeDefinition() : type)) return true;

        var owner = DefinitionTypeNames.For(type);
        foreach (var hash in hashes)
        {
            var key = DefinitionKeys.Code + owner + ":" + hash.Component;
            _components[key] = hash.Hash;
            _codeSchemes[key] = hash.Scheme;
            if (hash.Scheme > _scheme) _scheme = hash.Scheme;
        }

        return true;
    }

    private static bool declaresHandler(Type type)
    {
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (method.GetParameters().Length > 0 && Array.IndexOf(AggregateHandlerNames, method.Name) >= 0) return true;
        }

        return false;
    }

    // Methods, computed properties and constructors that somebody wrote, by their signatures. What the compiler writes for
    // a property or a record is marked. The initializer of a property can't be seen this way.
    private static bool declaresCode(Type type)
    {
        const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                      BindingFlags.Static | BindingFlags.DeclaredOnly;

        var methods = type.GetMethods(declared);
        if (methods.Any(x => !x.IsAbstract && !x.IsDefined(typeof(CompilerGeneratedAttribute), false))) return true;

        // The constructor of a positional record isn't marked
        return methods.All(x => x.Name != "<Clone>$") &&
               type.GetConstructors(declared).Any(x => x.GetParameters().Length > 0);
    }

    private static string describeAssembly(Assembly assembly)
    {
        var name = assembly.GetName().Name;
        return assembly.IsDefined(typeof(Aggregation.JasperFxSourceGeneratorAppliedAttribute), false)
            ? $"{name} was built with a JasperFx.Events.SourceGenerator that does not hash projection code, or the type is not C#"
            : $"{name} was built without JasperFx.Events.SourceGenerator, or the type is not C#";
    }

    private void describeMembers(Type type, string path, int depth, HashSet<Type> ancestors)
    {
        foreach (var (name, memberType) in serializedMembers(type))
        {
            var key = path + name;
            Set(DefinitionKeys.DocumentMember + key, DefinitionTypeNames.For(memberType));

            if (depth >= MaxMemberDepth) continue;

            var (walked, suffix) = typeToWalk(memberType);
            if (walked == null || !ancestors.Add(walked)) continue;

            describeMembers(walked, key + suffix + ".", depth + 1, ancestors);
            ancestors.Remove(walked);
        }
    }

    private static IEnumerable<(string Name, Type Type)> serializedMembers(Type type)
    {
        var members = new SortedDictionary<string, Type>(StringComparer.Ordinal);

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetMethod == null || property.GetIndexParameters().Length > 0) continue;
            members[property.Name] = property.PropertyType;
        }

        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            members[field.Name] = field.FieldType;
        }

        return members.Select(x => (x.Key, x.Value));
    }

    // The type whose members are part of the document: the member's own type, or the element type of a
    // collection, when it is declared outside the base class library.
    private static (Type? Type, string Suffix) typeToWalk(Type memberType)
    {
        var type = Nullable.GetUnderlyingType(memberType) ?? memberType;
        var suffix = string.Empty;

        if (type.IsArray)
        {
            type = type.GetElementType()!;
            suffix = "[]";
        }
        else if (type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type) && type.IsGenericType)
        {
            // The last type argument: the element of a list, the value of a dictionary
            type = type.GetGenericArguments()[^1];
            suffix = "[]";
        }

        type = Nullable.GetUnderlyingType(type) ?? type;

        if (type.IsPrimitive || type.IsEnum || type.IsGenericParameter || type.IsPointer) return (null, suffix);
        if (type.Namespace is { } ns && (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal) ||
                                         ns.StartsWith("Microsoft.", StringComparison.Ordinal)))
        {
            return (null, suffix);
        }

        return (type, suffix);
    }
}

/// <summary>
/// How a type is named in a projection definition (jasperfx#1575). The names are stored and checked in, so they
/// are fixed here and not taken from a formatter that serves another purpose.
/// </summary>
public static partial class DefinitionTypeNames
{
    private static readonly ConcurrentDictionary<Type, string> _names = new();

    private static readonly Dictionary<Type, string> _keywords = new()
    {
        [typeof(string)] = "string", [typeof(bool)] = "bool", [typeof(byte)] = "byte", [typeof(sbyte)] = "sbyte",
        [typeof(short)] = "short", [typeof(ushort)] = "ushort", [typeof(int)] = "int", [typeof(uint)] = "uint",
        [typeof(long)] = "long", [typeof(ulong)] = "ulong", [typeof(float)] = "float", [typeof(double)] = "double",
        [typeof(decimal)] = "decimal", [typeof(char)] = "char", [typeof(object)] = "object"
    };

    /// <summary>
    /// <c>Orders.OrderPlaced</c>, <c>Orders.Outer.Inner</c>, <c>System.Collections.Generic.List&lt;string&gt;</c>,
    /// <c>int?</c>, <c>string[]</c>. A <c>file</c>-scoped type is named without the compiler's prefix, which is
    /// derived from the path of its file and differs between machines.
    /// </summary>
    public static string For(Type type)
    {
        return _names.GetOrAdd(type, static t => build(t));
    }

    private static string build(Type type)
    {
        if (_keywords.TryGetValue(type, out var keyword)) return keyword;
        if (type.IsArray) return For(type.GetElementType()!) + "[]";
        if (Nullable.GetUnderlyingType(type) is { } inner) return For(inner) + "?";
        if (type.IsGenericParameter) return type.Name;

        // Outermost type first. A nested type carries the generic arguments of the types around it at the start
        // of its own list, so each type in the chain is written with the ones it adds.
        var chain = new List<Type>();
        for (var current = type; current != null; current = current.DeclaringType) chain.Insert(0, current);

        var arguments = type.IsGenericType ? type.GetGenericArguments() : [];
        var written = 0;
        var parts = new List<string>(chain.Count);

        foreach (var link in chain)
        {
            var name = FileLocalPrefix().Replace(link.Name, string.Empty);
            var tick = name.IndexOf('`');
            if (tick > 0) name = name[..tick];

            var total = link.IsGenericType ? Math.Min(link.GetGenericArguments().Length, arguments.Length) : 0;
            if (total > written)
            {
                name += "<" + string.Join(", ", arguments.Skip(written).Take(total - written).Select(For)) + ">";
                written = total;
            }

            parts.Add(name);
        }

        var joined = string.Join(".", parts);
        return string.IsNullOrEmpty(type.Namespace) ? joined : type.Namespace + "." + joined;
    }

    // <Orders>F0123ABCD__Summary: the name the compiler gives a file-scoped type
    [GeneratedRegex(@"^<[^>]*>F[0-9A-Fa-f]+__")]
    private static partial Regex FileLocalPrefix();
}

/// <summary>
/// The <see cref="ProjectionCodeHashAttribute" />s of an assembly by type name, read once per assembly.
/// </summary>
internal static class ProjectionCodeHashes
{
    private static readonly ConcurrentDictionary<Assembly, Dictionary<string, List<ProjectionCodeHashAttribute>>> _byAssembly = new();

    /// <summary>The one for the rest of the class, or null when the source generator didn't see the type.</summary>
    public static ProjectionCodeHashAttribute? ClassOf(Type type)
    {
        return For(type).FirstOrDefault(x => x.Component == ProjectionCodeHashAttribute.ClassComponent);
    }

    public static IReadOnlyList<ProjectionCodeHashAttribute> For(Type type)
    {
        var key = (type.IsGenericType ? type.GetGenericTypeDefinition() : type).FullName;
        if (key == null) return [];

        var hashes = _byAssembly.GetOrAdd(type.Assembly, static assembly =>
        {
            var byType = new Dictionary<string, List<ProjectionCodeHashAttribute>>(StringComparer.Ordinal);
            foreach (var attribute in assembly.GetCustomAttributes<ProjectionCodeHashAttribute>())
            {
                if (!byType.TryGetValue(attribute.TypeName, out var list))
                {
                    list = new List<ProjectionCodeHashAttribute>();
                    byType[attribute.TypeName] = list;
                }

                // A compilation that loaded the generator twice carries every attribute twice (jasperfx#462)
                if (!list.Any(x => x.Component == attribute.Component)) list.Add(attribute);
            }

            return byType;
        });

        return hashes.TryGetValue(key, out var found) ? found : [];
    }
}
