using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using JasperFx.Descriptors;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// The field shapes of the events a stream holds and the documents a projection builds (jasperfx#1371): the types a
/// model names as an event or a read model, which no handler or declaration described.
/// </summary>
/// <remarks>
/// <para>
/// <b>Where a shape comes from.</b> The source generator writes the shapes of every projection document and the
/// events it applies into the assembly's <c>JasperFx.Generated.DiscoveredEventModels</c> manifest
/// (<see cref="ProjectionShapesProperty"/>), read off the code at compile time, so a Native AOT host has them with
/// no reflection. Without a generated shape, and only where the runtime can generate code, the type is reflected at
/// describe time with the generator's own rules (<see cref="Reflect"/>). Under Native AOT a type the generator never
/// saw has no shape, which is what it had before.
/// </para>
/// <para>
/// <b>The rules</b> are the generator's, so the two paths agree field for field: every public instance property
/// with a getter (not an indexer) and every public instance field, base type first, in declaration order.
/// <c>Nullable&lt;T&gt;</c> and a nullable reference annotation make a field optional, <c>[Required]</c> or the
/// <c>required</c> modifier takes that back. An array or an <c>IEnumerable&lt;T&gt;</c> is many of its element type.
/// <c>[Identity]</c>, <c>[Key]</c> or a member named <c>Id</c> is the identity; <c>[Generated]</c>,
/// <c>[DatabaseGenerated]</c> and <c>[Pii]</c> say what their names say. An <c>[EventModelLabel]</c> on the member,
/// else on a record's positional parameter, is the field's label. Every attribute is matched by its full name, so
/// none is ever constructed.
/// </para>
/// <para>
/// Every shape is on the <see cref="EventModelProvenance.Derived"/> rung: it is what the code says.
/// </para>
/// </remarks>
public static class TypeShapes
{
    /// <summary>The generated manifest every <c>JasperFx.SourceGenerator</c> assembly carries.</summary>
    public const string ManifestTypeName = "JasperFx.Generated.DiscoveredEventModels";

    /// <summary>
    /// The manifest's list of generated shapes for the documents the assembly's projections build and the events
    /// they apply: a <c>public static IReadOnlyList&lt;TypeShapeDescriptor&gt;</c>.
    /// </summary>
    public const string ProjectionShapesProperty = "ProjectionShapes";

    /// <summary>
    /// The events and read models <paramref name="model"/> names, each once and in the order they first appear:
    /// emitted, consumed and external events, the events in an emitted stream, read models a slice builds or reads,
    /// aggregates, and the events each aggregate applies. Commands are left out: a handler or a declaration already
    /// shapes them.
    /// </summary>
    public static IReadOnlyList<TypeDescriptor> StreamAndProjectionTypesOf(EventModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(model);

        var types = new List<TypeDescriptor>();
        var seen = new HashSet<TypeDescriptor>();

        void add(TypeDescriptor? type)
        {
            if (type is null || ProjectionEventModelSource.IsStreamLifecycleEvent(type)) return;
            if (seen.Add(type)) types.Add(type);
        }

        foreach (var slice in model.Slices)
        {
            foreach (var type in slice.EmittedEvents) add(type);
            foreach (var type in slice.ConsumedEvents) add(type);
            foreach (var external in slice.ExternalEvents) add(external.Event);
            foreach (var stream in slice.EmittedEventStreams) add(stream.Event);
            foreach (var type in slice.ReadModelTypes) add(type);
            foreach (var type in slice.ReadsFrom) add(type);
            foreach (var type in slice.AggregateTypes) add(type);
        }

        foreach (var aggregate in model.Aggregates)
        {
            add(aggregate.Type);
            foreach (var type in aggregate.AppliedEvents) add(type);
        }

        return types;
    }

    /// <summary>
    /// <paramref name="model"/> with a shape for every type <see cref="StreamAndProjectionTypesOf"/> names that has
    /// none yet. A type that already has a shape keeps it, untouched.
    /// </summary>
    /// <param name="model">The model to complete.</param>
    /// <param name="shapeFor">
    /// Where a missing shape comes from; null for <see cref="For(TypeDescriptor)"/>. A caller that reads more off a
    /// type than the generator can, such as Wolverine with the store's tags and the XML documentation, passes its own
    /// and falls back to this one.
    /// </param>
    public static EventModelDescriptor WithMissingShapes(EventModelDescriptor model,
        Func<TypeDescriptor, TypeShapeDescriptor?>? shapeFor = null)
    {
        ArgumentNullException.ThrowIfNull(model);

        if (shapeFor is null)
        {
            // One read of the manifests for the whole model, not one per type
            var generated = GeneratedShapes();
            shapeFor = type => find(type, generated);
        }

        // Matched as the model matches types, so a shape declared by name counts for the type of that name
        var shaped = model.Shapes.Select(x => x.Type).ToList();
        var added = new List<TypeShapeDescriptor>();

        foreach (var type in StreamAndProjectionTypesOf(model))
        {
            if (shaped.Any(x => EventModelSliceDescriptor.SameType(x, type))) continue;
            if (shapeFor(type) is not { } shape) continue;

            shaped.Add(type);
            added.Add(shape.Provenance is null ? shape with { Provenance = EventModelProvenance.Derived } : shape);
        }

        return added.Count == 0 ? model : model with { Shapes = model.Shapes.Concat(added).ToList() };
    }

    /// <summary>
    /// The shapes of <paramref name="types"/> that can be had, each type once: the generated shape, else a reflected
    /// one when the runtime can generate code.
    /// </summary>
    public static IReadOnlyList<TypeShapeDescriptor> For(IEnumerable<TypeDescriptor> types)
    {
        ArgumentNullException.ThrowIfNull(types);

        var generated = GeneratedShapes();
        var shapes = new List<TypeShapeDescriptor>();
        var seen = new HashSet<TypeDescriptor>();

        foreach (var type in types)
        {
            if (!seen.Add(type)) continue;
            if (find(type, generated) is { } shape) shapes.Add(shape);
        }

        return shapes;
    }

    /// <summary>
    /// The shape of the type <paramref name="type"/> names: the generated one, else, where the runtime can generate
    /// code, one reflected off the loaded type. Null when neither can be had, or the type has no fields worth
    /// modelling (<see cref="IsShapeable"/>).
    /// </summary>
    public static TypeShapeDescriptor? For(TypeDescriptor type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return find(type, GeneratedShapes());
    }

    /// <summary>
    /// The shape of <paramref name="type"/>: the generated one, else, where the runtime can generate code, the
    /// reflected one. Null when neither can be had, or the type has no fields worth modelling.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "Reflection is reached only where RuntimeFeature.IsDynamicCodeSupported; under Native AOT the generated manifest supplies the shape. Describe-time diagnostics, never dispatch.")]
    public static TypeShapeDescriptor? For(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!IsShapeable(type)) return null;

        var descriptor = TypeDescriptor.For(type);
        if (GeneratedShapes().TryGetValue(descriptor, out var generated)) return generated;

        return RuntimeFeature.IsDynamicCodeSupported ? Reflect(type) : null;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Reflection is reached only where RuntimeFeature.IsDynamicCodeSupported; under Native AOT the generated manifest supplies the shape. Describe-time diagnostics, never dispatch.")]
    private static TypeShapeDescriptor? find(TypeDescriptor type, IReadOnlyDictionary<TypeDescriptor, TypeShapeDescriptor> generated)
    {
        if (generated.TryGetValue(type, out var shape)) return shape;
        if (!RuntimeFeature.IsDynamicCodeSupported) return null;

        return Resolve(type) is { } resolved && IsShapeable(resolved) ? Reflect(resolved) : null;
    }

    /// <summary>
    /// Can the fields of <paramref name="type"/> be modelled? A closed class, struct or record of the application's
    /// own: not a primitive, string, enum, array, interface, delegate, or a type from <c>System</c> or
    /// <c>Microsoft</c>.
    /// </summary>
    public static bool IsShapeable(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        if (type.IsPrimitive || type.IsEnum || type.IsArray || type.IsInterface || type.IsPointer || type.IsByRef) return false;
        if (type == typeof(string) || type == typeof(object) || type == typeof(void) || type == typeof(decimal) || type == typeof(Guid)) return false;
        if (type.IsGenericTypeDefinition || type.ContainsGenericParameters) return false;
        if (typeof(Delegate).IsAssignableFrom(type)) return false;

        return type.Namespace is not { } ns
               || !(ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal) ||
                    ns.StartsWith("Microsoft.", StringComparison.Ordinal));
    }

    /// <summary>
    /// The loaded type <paramref name="type"/> names, found among the assemblies already loaded by its assembly's
    /// name and its full name; null when none is. Never loads an assembly.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Finds an already loaded type by name for describe-time diagnostics; a type trimmed away is simply not found.")]
    public static Type? Resolve(TypeDescriptor type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (string.IsNullOrEmpty(type.AssemblyName) || string.IsNullOrEmpty(type.FullName)) return null;

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic) continue;
            if (!string.Equals(assembly.GetName().Name, type.AssemblyName, StringComparison.Ordinal)) continue;

            try
            {
                if (assembly.GetType(type.FullName, throwOnError: false) is { } found) return found;
            }
            catch (Exception)
            {
                // A name the loader rejects names no type here
            }
        }

        return null;
    }

    /// <summary>
    /// Every generated shape the loaded assemblies' manifests carry, by type: the documents their projections build
    /// and the events those apply (<see cref="ProjectionShapesProperty"/>), and the types their Event Model
    /// definitions name. The first assembly to shape a type wins.
    /// </summary>
    public static IReadOnlyDictionary<TypeDescriptor, TypeShapeDescriptor> GeneratedShapes()
    {
        var shapes = new Dictionary<TypeDescriptor, TypeShapeDescriptor>();

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            foreach (var shape in Generated(assembly))
            {
                shapes.TryAdd(shape.Type, shape);
            }
        }

        return shapes;
    }

    /// <summary>
    /// The shapes <paramref name="assembly"/>'s generated manifest carries: its projection shapes first, then the
    /// shapes of the types its Event Model definitions name. Empty for an assembly without a manifest, or with one
    /// written by a generator that predates them.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "JasperFx.Generated.DiscoveredEventModels is emitted by JasperFx.SourceGenerator into the consuming assembly as ordinary code; when it has been trimmed away the lookup degrades to 'no shapes'.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075:DynamicallyAccessedMembers",
        Justification = "Same as IL2026: the shapes are generated public static properties of the manifest type.")]
    public static IReadOnlyList<TypeShapeDescriptor> Generated(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        if (assembly.IsDynamic) return Array.Empty<TypeShapeDescriptor>();

        try
        {
            var manifest = assembly.GetType(ManifestTypeName);
            if (manifest is null) return Array.Empty<TypeShapeDescriptor>();

            var shapes = new List<TypeShapeDescriptor>();

            if (manifest.GetProperty(ProjectionShapesProperty, BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                is IEnumerable<TypeShapeDescriptor> projections)
            {
                shapes.AddRange(projections);
            }

            if (manifest.GetProperty("Shapes", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                is IReadOnlyDictionary<Type, IReadOnlyList<TypeShapeDescriptor>> definitions)
            {
                shapes.AddRange(definitions.Values.SelectMany(x => x));
            }

            return shapes;
        }
        catch (Exception)
        {
            // A manifest that can't be read is no manifest; describing the model goes on
            return Array.Empty<TypeShapeDescriptor>();
        }
    }

    // ------------------------------------------------------------------ reflection, the generator's rules

    private const string IdentityAttribute = "JasperFx.IdentityAttribute";
    private const string KeyAttribute = "System.ComponentModel.DataAnnotations.KeyAttribute";
    private const string GeneratedAttribute = "JasperFx.GeneratedAttribute";
    private const string DatabaseGeneratedAttribute = "System.ComponentModel.DataAnnotations.Schema.DatabaseGeneratedAttribute";
    private const string PiiAttribute = "JasperFx.PiiAttribute";
    private const string RequiredAttribute = "System.ComponentModel.DataAnnotations.RequiredAttribute";
    private const string RequiredMemberAttribute = "System.Runtime.CompilerServices.RequiredMemberAttribute";

    /// <summary>
    /// The shape of <paramref name="type"/>, reflected with the source generator's rules, on the
    /// <see cref="EventModelProvenance.Derived"/> rung. Prefer <see cref="For(Type)"/>, which takes the generated
    /// shape first and reflects only where the runtime can generate code.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Describe-time diagnostics on a JIT runtime, never dispatch: For() reflects only where RuntimeFeature.IsDynamicCodeSupported.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Describe-time diagnostics on a JIT runtime, never dispatch: For() reflects only where RuntimeFeature.IsDynamicCodeSupported.")]
    public static TypeShapeDescriptor Reflect(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields |
                                    DynamicallyAccessedMemberTypes.PublicConstructors)] Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        var fields = new List<FieldDescriptor>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var nullability = new NullabilityInfoContext();

        // A record's positional parameters carry the attributes written on them
        var parameters = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(x => x.GetParameters())
            .ToList();

        foreach (var level in hierarchyOf(type))
        {
            foreach (var member in level.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                switch (member)
                {
                    case PropertyInfo { CanRead: true } property when property.GetIndexParameters().Length == 0 &&
                                                                     property.GetMethod?.IsStatic == false &&
                                                                     seen.Add(property.Name):
                        fields.Add(field(property, property.PropertyType, read(() => nullability.Create(property)), parameters));
                        break;

                    case FieldInfo { IsStatic: false, IsLiteral: false } info when seen.Add(info.Name):
                        fields.Add(field(info, info.FieldType, read(() => nullability.Create(info)), parameters));
                        break;
                }
            }
        }

        return new TypeShapeDescriptor(TypeDescriptor.For(type), fields) { Provenance = EventModelProvenance.Derived };
    }

    private static NullabilityInfo? read(Func<NullabilityInfo> create)
    {
        try
        {
            return create();
        }
        catch (Exception)
        {
            // Nullability metadata that can't be read leaves the field required, as the generator would
            return null;
        }
    }

    private static IEnumerable<Type> hierarchyOf(Type type)
    {
        var chain = new List<Type>();
        for (var current = type; current is not null && current != typeof(object) && current != typeof(ValueType); current = current.BaseType)
        {
            chain.Insert(0, current);
        }

        return chain;
    }

    private static FieldDescriptor field(MemberInfo member, Type memberType, NullabilityInfo? nullability,
        IReadOnlyList<ParameterInfo> parameters)
    {
        var parameter = parameters.FirstOrDefault(x => string.Equals(x.Name, member.Name, StringComparison.Ordinal));

        var attributes = attributesOf(member);
        if (parameter is not null) attributes.AddRange(attributesOf(parameter));

        bool has(params string[] names) => attributes.Any(a => names.Contains(a.AttributeType.FullName));

        var optional = nullability?.ReadState == NullabilityState.Nullable;
        var fieldType = memberType;

        if (Nullable.GetUnderlyingType(fieldType) is { } underlying)
        {
            optional = true;
            fieldType = underlying;
        }

        var many = false;
        if (fieldType.IsArray)
        {
            many = true;
            fieldType = fieldType.GetElementType()!;
        }
        else if (fieldType != typeof(string) && elementTypeOf(fieldType) is { } element)
        {
            many = true;
            fieldType = element;
        }

        if (has(RequiredAttribute, RequiredMemberAttribute)) optional = false;

        // The member's own label before the positional parameter's, as the generator reads them
        var label = EventModelLabels.Of(member) ?? (parameter is null ? null : EventModelLabels.Of(parameter));

        return new FieldDescriptor(member.Name, TypeDescriptor.For(fieldType))
        {
            Cardinality = many ? FieldCardinality.Many : FieldCardinality.One,
            Optional = optional,
            Identity = has(IdentityAttribute, KeyAttribute) || string.Equals(member.Name, "Id", StringComparison.OrdinalIgnoreCase),
            Generated = has(GeneratedAttribute, DatabaseGeneratedAttribute),
            Pii = has(PiiAttribute),
            Label = label,
        };
    }

    private static List<CustomAttributeData> attributesOf(MemberInfo member)
    {
        try
        {
            return member.GetCustomAttributesData().ToList();
        }
        catch (Exception)
        {
            return new List<CustomAttributeData>();
        }
    }

    private static List<CustomAttributeData> attributesOf(ParameterInfo parameter)
    {
        try
        {
            return parameter.GetCustomAttributesData().ToList();
        }
        catch (Exception)
        {
            return new List<CustomAttributeData>();
        }
    }

    /// <summary>The <c>T</c> of an <c>IEnumerable&lt;T&gt;</c> the type is or implements, else null: the generator's rule.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Describe-time diagnostics on a JIT runtime; only the interface list is read.")]
    private static Type? elementTypeOf(Type type)
    {
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            return type.GetGenericArguments()[0];
        }

        return type.GetInterfaces()
            .FirstOrDefault(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            ?.GetGenericArguments()[0];
    }
}
