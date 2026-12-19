using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using ImTools;
using JasperFx.Core.Reflection;

namespace JasperFx.Events.Tags;

/// <summary>
///     One <see cref="DcbTagAttribute" /> member of an event type (jasperfx#1342): which member it is, the tag type
///     its value is added as, and how to read it.
/// </summary>
public sealed class DcbTagMember
{
    private readonly Func<object, object?> _reader;

    /// <param name="declaringType">The event type that declares the member.</param>
    /// <param name="memberName">The member's name, for diagnostics.</param>
    /// <param name="tagType">The tag type: the member's declared type, with <see cref="Nullable{T}" /> unwrapped.</param>
    /// <param name="reader">Reads the member from an instance of <paramref name="declaringType" />.</param>
    public DcbTagMember(Type declaringType, string memberName, Type tagType, Func<object, object?> reader)
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentException.ThrowIfNullOrEmpty(memberName);
        ArgumentNullException.ThrowIfNull(tagType);
        ArgumentNullException.ThrowIfNull(reader);

        DeclaringType = declaringType;
        MemberName = memberName;
        TagType = tagType;
        _reader = reader;
    }

    /// <summary>The event type that declares the member. A derived event type carries its base type's members.</summary>
    public Type DeclaringType { get; }

    /// <summary>The member's name.</summary>
    public string MemberName { get; }

    /// <summary>The tag type the member's value is added as.</summary>
    public Type TagType { get; }

    /// <summary>The member's value on <paramref name="eventData" />, or null when it has none.</summary>
    public object? Read(object eventData) => _reader(eventData);

    /// <inheritdoc />
    public override string ToString() => $"{DeclaringType.FullNameInCode()}.{MemberName} ({TagType.NameInCode()})";
}

/// <summary>
///     The <see cref="DcbTagAttribute" /> members of event types (jasperfx#1342). The JasperFx.Events source generator
///     registers the readers it emits through <see cref="RegisterAssembly" /> and <see cref="Register" /> from a module
///     initializer; anything it could not reach is read by reflection.
/// </summary>
/// <remarks>
///     <para>
///         <b>When reflection runs.</b> Per type in an event type's base type chain: a type the generator registered
///         uses its generated readers; a type in an assembly the generator ran over, that the generator could have
///         named and did not register, declares no <c>[DcbTag]</c> members, so nothing is reflected over; anything
///         else -- an assembly the generator never saw, a generic event type, a private nested type -- is read by
///         reflection. That is what makes the attribute trim- and Native AOT-safe in an application built with the
///         generator, the same way <c>RegisterTagType&lt;TTag, TInner&gt;</c> avoids reflecting over a tag type.
///     </para>
///     <para>
///         The answer is cached per event type, so <see cref="For" /> is a lock-free lookup after the first call.
///     </para>
/// </remarks>
public static class DcbTagMembers
{
    private static readonly ConcurrentDictionary<Type, DcbTagMember[]> _generated = new();
    private static readonly ConcurrentDictionary<Assembly, bool> _generatedAssemblies = new();
    private static readonly ConcurrentDictionary<Type, Func<string, ITagTypeRegistration>> _tagTypeFactories = new();
    private static readonly object _resolveLock = new();
    private static ImHashMap<Type, DcbTagMember[]> _resolved = ImHashMap<Type, DcbTagMember[]>.Empty;

    /// <summary>
    ///     Called by generated code: the source generator ran over <paramref name="assembly" />, so a type in it the
    ///     generator could name and did not <see cref="Register" /> has no <see cref="DcbTagAttribute" /> members. Not
    ///     meant for application code.
    /// </summary>
    public static void RegisterAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        _generatedAssemblies[assembly] = true;
    }

    /// <summary>
    ///     Called by generated code: the <see cref="DcbTagAttribute" /> members <paramref name="declaringType" />
    ///     declares itself, not counting those of its base types. Not meant for application code.
    /// </summary>
    public static void Register(Type declaringType, params DcbTagMember[] members)
    {
        ArgumentNullException.ThrowIfNull(declaringType);
        ArgumentNullException.ThrowIfNull(members);

        _generated[declaringType] = members;
    }

    /// <summary>
    ///     Called by generated code (jasperfx#1451): <typeparamref name="TTag" /> is the tag type of a <c>[DcbTag]</c>
    ///     member, a single-value wrapper around <typeparamref name="TInner" />, and <paramref name="unwrapper" /> reads
    ///     the value out. <see cref="EventRegistry.DiscoverTagTypesFrom" /> builds a discovered registration from this
    ///     rather than by reflection, so tag type discovery stays trim- and Native AOT-safe. Registering the catalog
    ///     entry registers nothing with any store. Not meant for application code.
    /// </summary>
    public static void RegisterTagType<TTag, TInner>(Func<TTag, TInner> unwrapper) where TTag : notnull
    {
        ArgumentNullException.ThrowIfNull(unwrapper);

        _tagTypeFactories[typeof(TTag)] = suffix => TagTypeRegistration.FromUnwrapper(unwrapper, suffix);
    }

    /// <summary>
    ///     A registration of <paramref name="tagType" /> built from the generated catalog (<see cref="RegisterTagType{TTag,TInner}" />),
    ///     or null when the generator recorded nothing for it.
    /// </summary>
    internal static ITagTypeRegistration? TryBuildGeneratedTagType(Type tagType, string tableSuffix)
    {
        runModuleInitializer(tagType);
        return _tagTypeFactories.TryGetValue(tagType, out var factory) ? factory(tableSuffix) : null;
    }

    /// <summary>Whether the source generator recorded <paramref name="tagType" /> in the tag type catalog. For tests.</summary>
    internal static bool HasGeneratedTagType(Type tagType) => _tagTypeFactories.ContainsKey(tagType);

    /// <summary>Whether the source generator registered <paramref name="assembly" />. For tests.</summary>
    internal static bool IsGeneratedAssembly(Assembly assembly) => _generatedAssemblies.ContainsKey(assembly);

    /// <summary>Whether the source generator registered readers declared by <paramref name="type" />. For tests.</summary>
    internal static bool HasGeneratedReaders(Type type) => _generated.ContainsKey(type);

    /// <summary>
    ///     Every <see cref="DcbTagAttribute" /> member of <paramref name="eventType" />, its base types' included,
    ///     base types first. Empty for an event type with none.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     A <c>[DcbTag]</c> member is static, private or protected, or has no getter.
    /// </exception>
    public static IReadOnlyList<DcbTagMember> For(Type eventType)
    {
        ArgumentNullException.ThrowIfNull(eventType);

        if (_resolved.TryFind(eventType, out var members))
        {
            return members;
        }

        lock (_resolveLock)
        {
            if (_resolved.TryFind(eventType, out members))
            {
                return members;
            }

            members = resolve(eventType);
            _resolved = _resolved.AddOrUpdate(eventType, members);
            return members;
        }
    }

    /// <summary>
    ///     The tag types <paramref name="eventType" />'s <see cref="DcbTagAttribute" /> members carry, in member order,
    ///     each once. What an Event Model reports as the event's tags.
    /// </summary>
    public static IReadOnlyList<Type> TagTypesOf(Type eventType)
    {
        var members = For(eventType);
        if (members.Count == 0) return Array.Empty<Type>();

        var tagTypes = new List<Type>(members.Count);
        foreach (var member in members)
        {
            if (!tagTypes.Contains(member.TagType)) tagTypes.Add(member.TagType);
        }

        return tagTypes;
    }

    private static DcbTagMember[] resolve(Type eventType)
    {
        var chain = new List<Type>();
        for (var type = eventType; type != null && type != typeof(object) && type != typeof(ValueType); type = type.BaseType)
        {
            chain.Add(type);
        }

        // Base types first, so a derived event reports its inherited tags ahead of its own
        chain.Reverse();

        List<DcbTagMember>? all = null;
        foreach (var type in chain)
        {
            var declared = declaredMembersOf(type);
            if (declared.Length == 0) continue;

            all ??= new List<DcbTagMember>();
            all.AddRange(declared);
        }

        return all?.ToArray() ?? Array.Empty<DcbTagMember>();
    }

    private static DcbTagMember[] declaredMembersOf(Type type)
    {
        // The generated registrations are made by the assembly's module initializer. Under the JIT that runs on
        // first touch of the module, and typeof() is not a touch, so force it -- the same way CommandFactory does
        // for the generated command registry. Under Native AOT every module initializer has already run.
        runModuleInitializer(type);

        // The generator never emits for a generic type, because it cannot name the closed type a reader would cast
        // to, so a generic event type always falls through to reflection
        if (_generated.TryGetValue(type, out var generated))
        {
            return generated;
        }

        if (_generatedAssemblies.ContainsKey(type.Assembly) && GeneratorCouldName(type))
        {
            return Array.Empty<DcbTagMember>();
        }

        return reflectDeclaredMembers(type);
    }

    private static void runModuleInitializer(Type type)
    {
        try
        {
            RuntimeHelpers.RunModuleConstructor(type.Module.ModuleHandle);
        }
        catch (Exception)
        {
            // Best effort: without it, an assembly the generator ran over is read by reflection instead
        }
    }

    /// <summary>
    ///     Whether the generator could write a reader casting to <paramref name="type" />: not generic, not file-local,
    ///     and reachable from anywhere in its own assembly. Mirrors the generator's own rule, so "registered nothing"
    ///     only ever means "declares nothing".
    /// </summary>
    internal static bool GeneratorCouldName(Type type)
    {
        for (var current = type; current != null; current = current.DeclaringType)
        {
            if (current.IsGenericType || current.Name.StartsWith('<'))
            {
                return false;
            }

            var visible = current.IsPublic || current.IsNotPublic || current.IsNestedPublic
                          || current.IsNestedAssembly || current.IsNestedFamORAssem;
            if (!visible) return false;
        }

        return true;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070:DynamicallyAccessedMembers",
        Justification = "The fallback for event types the source generator did not reach: an assembly built without it, a generic event type, or a private nested type. An event type's members are rooted by its serializer, and the generated readers are what an AOT application uses.")]
    private static DcbTagMember[] reflectDeclaredMembers(Type type)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                                   | BindingFlags.Static | BindingFlags.DeclaredOnly;

        List<DcbTagMember>? members = null;

        foreach (var property in type.GetProperties(flags))
        {
            if (!property.IsDefined(typeof(DcbTagAttribute), false)) continue;

            var getter = property.GetMethod;
            if (getter == null || property.GetIndexParameters().Length > 0)
            {
                throw invalidMember(type, property.Name, "has no getter, or is an indexer");
            }

            if (getter.IsStatic)
            {
                throw invalidMember(type, property.Name, "is static");
            }

            if (!(getter.IsPublic || getter.IsAssembly || getter.IsFamilyOrAssembly))
            {
                throw invalidMember(type, property.Name, "is not public or internal");
            }

            members ??= new List<DcbTagMember>();
            var read = property;
            members.Add(new DcbTagMember(type, property.Name, TagTypeOf(property.PropertyType),
                x => read.GetValue(x)));
        }

        foreach (var field in type.GetFields(flags))
        {
            if (!field.IsDefined(typeof(DcbTagAttribute), false)) continue;

            if (field.IsStatic)
            {
                throw invalidMember(type, field.Name, "is static");
            }

            if (!(field.IsPublic || field.IsAssembly || field.IsFamilyOrAssembly))
            {
                throw invalidMember(type, field.Name, "is not public or internal");
            }

            members ??= new List<DcbTagMember>();
            var read = field;
            members.Add(new DcbTagMember(type, field.Name, TagTypeOf(field.FieldType), x => read.GetValue(x)));
        }

        return members?.ToArray() ?? Array.Empty<DcbTagMember>();
    }

    /// <summary>The tag type of a member declared as <paramref name="memberType" />: itself, or T for a <c>T?</c>.</summary>
    public static Type TagTypeOf(Type memberType)
    {
        ArgumentNullException.ThrowIfNull(memberType);
        return Nullable.GetUnderlyingType(memberType) ?? memberType;
    }

    private static InvalidOperationException invalidMember(Type type, string member, string problem)
        => new($"[DcbTag] on {type.FullNameInCode()}.{member} cannot be read: the member {problem}. A DCB tag is read "
               + "from a public or internal instance property or field.");
}
