using System.Reflection;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace EventTests.EventModeling;

/// <summary>
/// jasperfx#1366 — under Native AOT (<c>RuntimeFeature.IsDynamicCodeSupported</c> false) an assembly without the
/// generated <c>DiscoveredEventModels</c> manifest fails registration with a message naming the assembly and the fix.
/// The reflective scan that stands in for the manifest under the JIT finds the definitions there but not their
/// constructors, so it used to fail much later, inside ActivatorUtilities, with nothing pointing at the cause.
/// </summary>
public class MissingManifestUnderAotTests
{
    // EventTests is built without JasperFx.SourceGenerator, so it has no manifest
    private static readonly Assembly withoutManifest = typeof(MissingManifestUnderAotTests).Assembly;

    [Fact]
    public void a_missing_manifest_under_aot_names_the_assembly_and_the_fix()
    {
        var ex = Should.Throw<InvalidOperationException>(() =>
            EventModelServiceCollectionExtensions.AddEventModelsFromAssemblyCore(
                new ServiceCollection(), withoutManifest, dynamicCodeSupported: false));

        ex.Message.ShouldContain("'EventTests'");
        ex.Message.ShouldContain("JasperFx.Generated.DiscoveredEventModels");
        ex.Message.ShouldContain("Native AOT");
        ex.Message.ShouldContain("JasperFx.SourceGenerator");
        ex.Message.ShouldContain("AddEventModel<T>()");
    }

    [Fact]
    public void under_aot_a_manifest_is_read_as_usual()
    {
        var services = EventModelServiceCollectionExtensions.AddEventModelsFromAssemblyCore(
            new ServiceCollection(), new ManifestAssembly(typeof(Manifest)), dynamicCodeSupported: false);

        services.ShouldHaveSingleItem();
    }

    [Fact]
    public void under_aot_an_empty_manifest_is_still_a_manifest()
    {
        EventModelServiceCollectionExtensions.AddEventModelsFromAssemblyCore(
                new ServiceCollection(), new ManifestAssembly(typeof(EmptyManifest)), dynamicCodeSupported: false)
            .ShouldBeEmpty();
    }

    [Fact]
    public void under_the_jit_a_missing_manifest_still_falls_back_to_the_scan()
    {
        EventModelServiceCollectionExtensions.AddEventModelsFromAssemblyCore(
                new ServiceCollection(), withoutManifest, dynamicCodeSupported: true)
            .ShouldNotBeEmpty();
    }

    public class ListedModel : EventModelDefinition
    {
        public override void Configure(EventModelBuilder model) => model.Command("Listed");
    }

    private static class Manifest
    {
        public static IReadOnlyList<Type> DefinitionTypes { get; } = [typeof(ListedModel)];
    }

    private static class EmptyManifest
    {
        public static IReadOnlyList<Type> DefinitionTypes { get; } = [];
    }

    /// <summary>Answers only the manifest lookup; enumerating its types throws.</summary>
    private sealed class ManifestAssembly(Type manifest) : Assembly
    {
        public override string FullName => "WithManifest, Version=1.0.0.0";

        public override Type? GetType(string name, bool throwOnError, bool ignoreCase)
            => name == "JasperFx.Generated.DiscoveredEventModels" ? manifest : null;

        public override Type[] GetExportedTypes()
            => throw new InvalidOperationException("Registration enumerated the assembly's exported types");

        public override Type[] GetTypes()
            => throw new InvalidOperationException("Registration enumerated the assembly's types");
    }
}
