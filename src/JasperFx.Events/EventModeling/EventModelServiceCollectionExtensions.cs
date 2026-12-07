using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// Registration API for Event Model sources (jasperfx#687 §3). Every registration is an
/// <see cref="IEventModelDefinitionSource"/> singleton; <see cref="EventModelDiscovery"/>
/// enumerates them.
/// </summary>
public static class EventModelServiceCollectionExtensions
{
    /// <summary>
    /// Register an <see cref="EventModelDefinition"/> subclass as an overlay source. The type is
    /// resolved from DI at discovery time (or constructed with its dependencies from DI). The field
    /// shapes the source generator wrote for it into its assembly's manifest are attached, as
    /// <see cref="AddDiscoveredEventModels"/> attaches them (jasperfx#1365).
    /// </summary>
    public static IServiceCollection AddEventModel<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDefinition>(
        this IServiceCollection services)
        where TDefinition : EventModelDefinition
        => services.AddEventModelSource(
            EventModelDefinitionSource.For<TDefinition>().WithGeneratedShapes(typeof(TDefinition), typeof(TDefinition).Assembly));

    /// <summary>
    /// Register a discovered <see cref="EventModelDefinition"/> subclass as an overlay source, with the
    /// field shapes the source generator wrote for it (jasperfx#1365).
    /// </summary>
    public static IServiceCollection AddEventModel(
        this IServiceCollection services,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type definitionType)
        => services.AddEventModelSource(
            EventModelDefinitionSource.For(definitionType).WithGeneratedShapes(definitionType, definitionType.Assembly));

    /// <summary>
    /// Register a ready definition instance as an overlay source, with the field shapes the source
    /// generator wrote for its type (jasperfx#1365).
    /// </summary>
    public static IServiceCollection AddEventModel(this IServiceCollection services, EventModelDefinition definition)
    {
        var type = definition.GetType();
        return services.AddEventModelSource(EventModelDefinitionSource.For(definition).WithGeneratedShapes(type, type.Assembly));
    }

    /// <summary>
    /// Attach the shapes <paramref name="assembly"/>'s generated manifest holds for
    /// <paramref name="definitionType"/>, if it has any. The assembly is a parameter so a test can hand in
    /// a manifest without generating one.
    /// </summary>
    internal static EventModelDefinitionSource WithGeneratedShapes(this EventModelDefinitionSource source,
        Type definitionType, Assembly assembly)
    {
        var shapes = ReadShapeManifest(assembly);
        return shapes is not null && shapes.TryGetValue(definitionType, out var generated)
            ? source.WithShapes(generated)
            : source;
    }

    /// <summary>Register an inline overlay.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">Name of the model the overlay contributes to.</param>
    /// <param name="configure">The overlay.</param>
    public static IServiceCollection AddEventModel(this IServiceCollection services, string name, Action<EventModelBuilder> configure)
        => services.AddEventModelSource(EventModelDefinitionSource.For(name, configure));

    /// <summary>
    /// Register every concrete <see cref="EventModelDefinition"/> subclass exported by
    /// <paramref name="assembly"/>. Reads the source-generated manifest when the assembly has one, as
    /// <see cref="AddDiscoveredEventModels"/> does, and scans <c>ExportedTypes</c> otherwise.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Under Native AOT, when <paramref name="assembly"/> has no manifest: the scan cannot work there (jasperfx#1366).
    /// </exception>
    [RequiresUnreferencedCode("Enumerates Assembly.ExportedTypes to find EventModelDefinition subclasses when the assembly has no source-generated manifest. AOT-publishing apps should use AddDiscoveredEventModels(assembly) with JasperFx.SourceGenerator, or register each definition with AddEventModel<T>().")]
    public static IServiceCollection AddEventModelsFromAssembly(this IServiceCollection services, Assembly assembly)
        => AddEventModelsFromAssemblyCore(services, assembly, RuntimeFeature.IsDynamicCodeSupported);

    /// <summary>
    /// <see cref="AddEventModelsFromAssembly(IServiceCollection, Assembly)"/>, with whether this is a JIT
    /// runtime as a parameter so a test can take the Native AOT path.
    /// </summary>
    [RequiresUnreferencedCode("Enumerates Assembly.ExportedTypes to find EventModelDefinition subclasses when the assembly has no source-generated manifest.")]
    internal static IServiceCollection AddEventModelsFromAssemblyCore(IServiceCollection services, Assembly assembly,
        bool dynamicCodeSupported)
    {
        if (TryReadDefinitionManifest(assembly, out var definitionTypes))
        {
            var shapes = ReadShapeManifest(assembly);
            foreach (var type in definitionTypes)
            {
                var source = EventModelDefinitionSource.For(type);
                if (shapes is not null && shapes.TryGetValue(type, out var generated)) source.WithShapes(generated);
                services.AddEventModelSource(source);
            }

            return services;
        }

        // jasperfx#1366. Under Native AOT the scan can find a definition but not its constructor, which only the
        // manifest roots, so it would fail later and far from here. Say what is missing and how to fix it now.
        if (!dynamicCodeSupported) throw new InvalidOperationException(MissingManifestMessage(assembly));

        foreach (var type in assembly.GetExportedTypes())
        {
            if (type.IsAbstract || !typeof(EventModelDefinition).IsAssignableFrom(type)) continue;
            services.AddEventModel(type);
        }

        return services;
    }

    /// <summary>
    /// Register every <see cref="EventModelDefinition"/> subclass in <paramref name="assembly"/> from
    /// its source-generated <c>JasperFx.Generated.DiscoveredEventModels</c> manifest — AOT-safe, with no
    /// type enumeration (jasperfx#993).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The manifest is emitted by <c>JasperFx.SourceGenerator</c> into every assembly that references
    /// JasperFx.Events, empty when there are no definitions, together with a <c>[ModuleInitializer]</c>
    /// whose <c>[DynamicDependency]</c> keeps it in a Native AOT image (jasperfx#1364). An assembly built
    /// without the generator has none, and falls back to the same reflective scan as
    /// <see cref="AddEventModelsFromAssembly"/>.
    /// </para>
    /// <para>
    /// The scan is not trim-safe, so under Native AOT a missing manifest throws an
    /// <see cref="InvalidOperationException"/> naming the assembly instead (jasperfx#1366): an AOT app
    /// references the generator in each assembly that declares definitions.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Under Native AOT, when <paramref name="assembly"/> has no manifest.
    /// </exception>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "The reflective scan runs only for an assembly without the source-generated DiscoveredEventModels manifest, and only under the JIT: under Native AOT a missing manifest throws before it (jasperfx#1366). The generator roots the manifest for ILC with a [ModuleInitializer] + [DynamicDependency] (jasperfx#1364), so an AOT app that references it keeps it.")]
    public static IServiceCollection AddDiscoveredEventModels(this IServiceCollection services, Assembly assembly)
        => services.AddEventModelsFromAssembly(assembly);

    /// <summary>
    /// The definition types listed by <paramref name="assembly"/>'s generated manifest, or false when it
    /// has none. The lookup is by name because the manifest is <c>internal</c> to the assembly it lists.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "JasperFx.Generated.DiscoveredEventModels is emitted by JasperFx.SourceGenerator into the consuming assembly together with DiscoveredEventModelsRoots, a [ModuleInitializer] whose [DynamicDependency(All)] keeps the manifest and its members in a trimmed or Native AOT image (jasperfx#1364). Nothing references the manifest by type, so without those roots it would be trimmed; a trimmed manifest is NOT harmless, and under Native AOT the caller throws rather than scan (jasperfx#1366).")]
    [UnconditionalSuppressMessage("Trimming", "IL2075:DynamicallyAccessedMembers",
        Justification = "Same as IL2026: DefinitionTypes is a generated public static property of the manifest type, kept by the roots' [DynamicDependency(All)].")]
    [UnconditionalSuppressMessage("Trimming", "IL2072:DynamicallyAccessedMembers",
        Justification = "The manifest roots each listed type's public constructors with [DynamicDependency] on its _definitionTypes field, which is what EventModelDefinitionSource.For needs. That field is kept because the roots keep the whole manifest (jasperfx#1364).")]
    internal static bool TryReadDefinitionManifest(Assembly assembly,
        [NotNullWhen(true)] out IReadOnlyList<Type>? definitionTypes)
    {
        definitionTypes = null;
        if (assembly.IsDynamic) return false;

        var manifestType = assembly.GetType("JasperFx.Generated.DiscoveredEventModels");
        var property = manifestType?.GetProperty("DefinitionTypes", BindingFlags.Public | BindingFlags.Static);
        if (property?.GetValue(null) is not IEnumerable<Type> types) return false;

        definitionTypes = types
            .Where(x => !x.IsAbstract && typeof(EventModelDefinition).IsAssignableFrom(x))
            .ToList();

        return true;
    }

    /// <summary>
    /// The field shapes the manifest derived per definition (jasperfx#1299), or null when the manifest was
    /// written by a generator that predates shapes. The lookup is by name for the same reason the definition
    /// list's is: the manifest is <c>internal</c> to the assembly it describes.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "JasperFx.Generated.DiscoveredEventModels is emitted by JasperFx.SourceGenerator into the consuming assembly together with DiscoveredEventModelsRoots, whose [DynamicDependency(All)] keeps the manifest and its Shapes property in a trimmed or Native AOT image (jasperfx#1364). An assembly built without the generator, or by a generator that predates shapes, has none, and contributes no shapes.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075:DynamicallyAccessedMembers",
        Justification = "Same as IL2026: Shapes is a generated public static property of the manifest type, kept by the roots' [DynamicDependency(All)].")]
    internal static IReadOnlyDictionary<Type, IReadOnlyList<TypeShapeDescriptor>>? ReadShapeManifest(Assembly assembly)
    {
        if (assembly.IsDynamic) return null;

        var manifestType = assembly.GetType("JasperFx.Generated.DiscoveredEventModels");
        var property = manifestType?.GetProperty("Shapes", BindingFlags.Public | BindingFlags.Static);

        return property?.GetValue(null) as IReadOnlyDictionary<Type, IReadOnlyList<TypeShapeDescriptor>>;
    }

    /// <summary>The failure for a missing manifest under Native AOT (jasperfx#1366).</summary>
    internal static string MissingManifestMessage(Assembly assembly)
    {
        var name = assembly.GetName().Name ?? assembly.FullName ?? "the assembly";
        return $"Assembly '{name}' has no source-generated Event Model manifest (JasperFx.Generated.DiscoveredEventModels), " +
               "and the reflective scan that stands in for it cannot run under Native AOT: it would find the " +
               "EventModelDefinition subclasses but not their constructors. Reference the JasperFx.SourceGenerator " +
               $"package from '{name}' (<PackageReference Include=\"JasperFx.SourceGenerator\" PrivateAssets=\"all\" />) " +
               "so it generates the manifest, or register each definition with services.AddEventModel<T>(). " +
               "See https://github.com/JasperFx/jasperfx/issues/1366.";
    }

    /// <summary>
    /// Register any <see cref="IEventModelDefinitionSource"/> — an overlay adapter, a generated
    /// source, a Wolverine-derived source — so <see cref="EventModelDiscovery"/> sees it.
    /// </summary>
    public static IServiceCollection AddEventModelSource(this IServiceCollection services, IEventModelDefinitionSource source)
    {
        services.AddSingleton(source);
        return services;
    }

    /// <summary>
    /// Register an <see cref="IEventModelDefinitionSource"/> implementation type.
    /// </summary>
    public static IServiceCollection AddEventModelSource<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TSource>(
        this IServiceCollection services)
        where TSource : class, IEventModelDefinitionSource
    {
        services.AddSingleton<IEventModelDefinitionSource, TSource>();
        return services;
    }

    /// <summary>
    /// Register the store-derived rung (jasperfx#825): one <see cref="SlicePattern.View"/> slice per
    /// registered projection, read out of the event store's own registry.
    /// </summary>
    /// <remarks>
    /// Called by a store's own <c>AddMarten</c> / <c>AddPolecat</c> / <c>AddFisher</c>, which is the
    /// only place that knows how its <see cref="IEventStore"/> is registered — hence the resolver.
    /// Omit it for a host that registered the shared interface directly.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="stores">Resolves the stores to describe. Defaults to every registered <see cref="IEventStore"/>.</param>
    /// <param name="modelName">Name of the model these slices contribute to. Must match the other sources' model name, since discovery groups by it before merging slices.</param>
    /// <param name="subject">Identifies this source. A store registering one instance per store should mint a distinct subject for each, since it is the fallback stamped onto <see cref="EventModelSliceDescriptor.Origin"/> (jasperfx#836).</param>
    public static IServiceCollection AddProjectionEventModelSource(
        this IServiceCollection services,
        Func<IServiceProvider, IEnumerable<IEventStore>>? stores = null,
        string? modelName = null,
        Uri? subject = null)
    {
        var name = modelName ?? ProjectionEventModelSource.DefaultModelName;

        var uri = subject ?? ProjectionEventModelSource.DefaultSubject;

        return services.AddEventModelSource(stores is null
            ? new ProjectionEventModelSource { ModelName = name, Subject = uri }
            : new ProjectionEventModelSource(stores) { ModelName = name, Subject = uri });
    }
}

/// <summary>
/// The enumeration path (jasperfx#687 §3): walk every registered
/// <see cref="IEventModelDefinitionSource"/> and assemble the full picture.
/// </summary>
public static class EventModelDiscovery
{
    /// <summary>
    /// The name of <em>the application's</em> model — what a definition with no
    /// <see cref="EventModelDefinition.Name"/> contributes to (jasperfx#992).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="JasperFxOptions.ServiceName"/> when one is registered. That is the name the
    /// code-derived sources use: Wolverine names its model after <c>WolverineOptions.ServiceName</c> and
    /// carries it back to <see cref="JasperFxOptions"/>, and Marten, Polecat and Fisher name theirs after
    /// the same value unless a store sets its own model name. Otherwise the entry assembly's name, which
    /// is what <see cref="JasperFxOptions.ServiceName"/> defaults to; failing that,
    /// <see cref="ProjectionEventModelSource.DefaultModelName"/>.
    /// </para>
    /// <para>
    /// Public so a source that derives a model from code can name it the same way rather than repeat
    /// the rule.
    /// </para>
    /// </remarks>
    public static string ApplicationModelName(IServiceProvider services)
    {
        var serviceName = services.GetService<JasperFxOptions>()?.ServiceName;
        if (!string.IsNullOrWhiteSpace(serviceName)) return serviceName;

        var entry = Assembly.GetEntryAssembly()?.GetName().Name;
        return string.IsNullOrWhiteSpace(entry) ? ProjectionEventModelSource.DefaultModelName : entry;
    }

    /// <summary>
    /// Ask every registered source for its descriptor, stamping each one with the source's
    /// <see cref="IEventModelDefinitionSource.Provenance"/> (jasperfx#703). Sources that return null
    /// are skipped. Returned in registration order, which <see cref="Assemble"/> now uses only to
    /// break ties between sources on the same rung.
    /// </summary>
    public static async Task<IReadOnlyList<EventModelDescriptor>> DiscoverAsync(IServiceProvider services, CancellationToken token = default)
    {
        var descriptors = new List<EventModelDescriptor>();
        foreach (var source in services.GetServices<IEventModelDefinitionSource>())
        {
            var descriptor = await source.TryCreateAsync(services, token).ConfigureAwait(false);
            if (descriptor is not null) descriptors.Add(descriptor.WithProvenance(source.Provenance));
        }

        return descriptors;
    }

    /// <summary>
    /// Fold the discovered descriptors into one model per name — slices by name, each role decided by
    /// the <see cref="EventModelProvenance"/> ladder — and return them in first-appearance order.
    /// </summary>
    /// <remarks>
    /// ⚠️ Several models in one host are legal, supported, and never an error here — a modular
    /// monolith whose modules each name their own model through <c>StoreOptions.EventModelName</c>
    /// produces exactly that. A caller that folds this list back down to one descriptor loses a model
    /// name outright and has its slices merged into another model's (jasperfx#837);
    /// <see cref="AssembleSetAsync"/> is the shape that carries the service and the models as a pair.
    /// </remarks>
    public static IReadOnlyList<EventModelDescriptor> Assemble(IEnumerable<EventModelDescriptor> descriptors)
        => EventModelDescriptor.GroupByName(descriptors);

    /// <summary>
    /// <see cref="DiscoverAsync"/> then <see cref="Assemble"/>: the full picture, one descriptor
    /// per model name.
    /// </summary>
    public static async Task<IReadOnlyList<EventModelDescriptor>> AssembleAsync(IServiceProvider services, CancellationToken token = default)
        => Assemble(await DiscoverAsync(services, token).ConfigureAwait(false));

    /// <summary>
    /// <see cref="AssembleAsync"/>, scoped to the service that hosts the models — the shape an
    /// exporter should put on the wire (jasperfx#837).
    /// </summary>
    /// <remarks>
    /// The service dimension has to come from the caller: <c>WolverineOptions.ServiceName</c>, a
    /// CritterWatch manifest id, an assembly name. Nothing in this library knows what service it is
    /// running inside, which is precisely why the exporters reached for the service name as the
    /// <em>model</em> name and collapsed the models to fit.
    /// </remarks>
    /// <param name="services">The service provider to enumerate sources from.</param>
    /// <param name="serviceName">The service hosting the models.</param>
    /// <param name="token">Cancellation token.</param>
    public static async Task<EventModelSetDescriptor> AssembleSetAsync(IServiceProvider services, string serviceName,
        CancellationToken token = default)
        => EventModelSetDescriptor.For(serviceName, await DiscoverAsync(services, token).ConfigureAwait(false));
}
