using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using JasperFx.Events.EventModeling;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;

namespace JasperFx.SourceGenerator.Tests;

/// <summary>
/// jasperfx#1364 — the Native AOT roots the generator writes beside the <c>DiscoveredEventModels</c> manifest. Nothing
/// references the manifest by type, so without a <c>[ModuleInitializer]</c> carrying a <c>[DynamicDependency]</c> on it
/// ILC trims it, and <c>AddDiscoveredEventModels</c> finds nothing. That the roots actually work under ILC is proven
/// by the native publish in <c>./build.sh smoke-test-aot-event-model</c>; these cases pin what is generated.
/// </summary>
public class EventModelAotRootsTests
{
    private const string RootsFile = "DiscoveredEventModelsRoots.g.cs";
    private const string AssemblyName = "RootsTestAssembly";

    private static List<MetadataReference> references(bool includeEvents)
    {
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var references = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Collections.dll")),
        };

        if (includeEvents)
        {
            references.Add(MetadataReference.CreateFromFile(typeof(EventModelDefinition).Assembly.Location));
            references.Add(MetadataReference.CreateFromFile(typeof(IJasperFxExtension).Assembly.Location));
        }

        return references;
    }

    private static (string? roots, Compilation output) run(string source, bool includeEvents = true,
        params string[] preprocessorSymbols)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName: AssemblyName,
            syntaxTrees: [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(preprocessorSymbols: preprocessorSymbols))],
            references: references(includeEvents),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        // The generated trees take the compilation's parse options, preprocessor symbols included, as they do in a build
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new EventModelDiscoveryGenerator().AsSourceGenerator()],
            parseOptions: (CSharpParseOptions)compilation.SyntaxTrees[0].Options);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        var roots = driver.GetRunResult().GeneratedTrees
            .FirstOrDefault(t => Path.GetFileName(t.FilePath) == RootsFile)
            ?.GetText().ToString();

        return (roots, output);
    }

    private const string Booking = """
        using JasperFx.Events.EventModeling;

        namespace App;

        public class BookingModel : EventModelDefinition
        {
            public override void Configure(EventModelBuilder model) { }
        }
        """;

    private static Assembly emit(Compilation output)
    {
        using var stream = new MemoryStream();
        var emitted = output.Emit(stream);
        emitted.Success.ShouldBeTrue(string.Join("\n", emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error)));

        stream.Position = 0;
        return new AssemblyLoadContext("roots-" + Guid.NewGuid(), isCollectible: true).LoadFromStream(stream);
    }

    [Fact]
    public void the_manifest_is_rooted_from_a_module_initializer()
    {
        var (roots, output) = run(Booking);

        roots.ShouldNotBeNull();
        roots.ShouldContain("internal static class DiscoveredEventModelsRoots");
        roots.ShouldContain("[global::System.Runtime.CompilerServices.ModuleInitializer]");
        roots.ShouldContain(
            "[global::System.Diagnostics.CodeAnalysis.DynamicDependency(global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.All, \"JasperFx.Generated.DiscoveredEventModels\", \"RootsTestAssembly\")]");

        // Not one warning, let alone an error: a consuming project may treat warnings as errors
        output.GetDiagnostics()
            .Where(x => x.Severity >= DiagnosticSeverity.Warning)
            .Select(x => x.ToString())
            .ShouldBeEmpty();
    }

    [Fact]
    public void the_dynamic_dependency_names_the_manifest_ilc_has_to_keep()
    {
        var (_, output) = run(Booking);
        var assembly = emit(output);

        var root = assembly.GetType("JasperFx.Generated.DiscoveredEventModelsRoots", throwOnError: true)!
            .GetMethod("Root", BindingFlags.NonPublic | BindingFlags.Static).ShouldNotBeNull();

        root.GetCustomAttribute<ModuleInitializerAttribute>().ShouldNotBeNull();

        // Resolve the dependency the way ILC does, by type and assembly name: it must land on the very type
        // AddDiscoveredEventModels looks up, and keep all of it (DefinitionTypes, Shapes, the rooted field).
        var dependency = root.GetCustomAttribute<DynamicDependencyAttribute>().ShouldNotBeNull();
        dependency.MemberTypes.ShouldBe(DynamicallyAccessedMemberTypes.All);
        dependency.AssemblyName.ShouldBe(assembly.GetName().Name);
        assembly.GetType(dependency.TypeName!).ShouldNotBeNull().FullName.ShouldBe("JasperFx.Generated.DiscoveredEventModels");
    }

    [Fact]
    public void an_empty_manifest_is_rooted_too()
    {
        // An empty manifest is how the runtime knows the generator ran, so it has to survive trimming as well:
        // without it a Native AOT app would be told its manifest is missing (jasperfx#1366)
        var (roots, _) = run("""
            namespace App;
            public class NotADefinition { }
            """);

        roots.ShouldNotBeNull().ShouldContain("DiscoveredEventModelsRoots");
    }

    [Fact]
    public void no_roots_where_there_is_no_manifest()
    {
        var (roots, _) = run("""
            namespace App;
            public class Anything { }
            """, includeEvents: false);

        roots.ShouldBeNull();
    }

    [Fact]
    public void the_smoke_tests_negative_control_compiles_the_roots_out()
    {
        var (roots, output) = run(Booking, preprocessorSymbols: "JASPERFX_EVENT_MODEL_AOT_ROOTS_DISABLED");

        roots.ShouldNotBeNull();
        output.GetDiagnostics().Where(x => x.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        var assembly = emit(output);
        assembly.GetType("JasperFx.Generated.DiscoveredEventModelsRoots").ShouldBeNull();
        assembly.GetType("JasperFx.Generated.DiscoveredEventModels").ShouldNotBeNull();
    }
}
