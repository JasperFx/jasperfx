using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Tasks;
using JasperFx.Events.EventModeling;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace JasperFx.SourceGenerator.Tests;

/// <summary>
/// jasperfx#1365 — <c>AddEventModel&lt;T&gt;()</c>, and the other <c>AddEventModel</c> overloads, attach the field
/// shapes the generator wrote for the definition into its assembly's manifest, exactly as
/// <c>AddDiscoveredEventModels</c> does. Before, a model registered one definition at a time had no shapes at all.
/// </summary>
public class AddEventModelShapesTests
{
    private const string Claims = """
        using System;
        using JasperFx.Events.EventModeling;

        namespace Claims;

        public record ReportClaim(Guid ClaimId, string PolicyNumber);
        public record ClaimReported(Guid ClaimId, string PolicyNumber);

        public class ClaimsModel : EventModelDefinition
        {
            public override string Name => "Claims";

            public override void Configure(EventModelBuilder model)
                => model.Command<ReportClaim>().Emits<ClaimReported>();
        }
        """;

    private static Assembly compile()
    {
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var compilation = CSharpCompilation.Create(
            assemblyName: "AddEventModelShapes",
            syntaxTrees: [CSharpSyntaxTree.ParseText(Claims)],
            references:
            [
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
                MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Collections.dll")),
                MetadataReference.CreateFromFile(typeof(EventModelDefinition).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IJasperFxExtension).Assembly.Location),
            ],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new EventModelDiscoveryGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        using var stream = new MemoryStream();
        var emitted = output.Emit(stream);
        emitted.Success.ShouldBeTrue(string.Join("\n", emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error)));

        stream.Position = 0;
        return new AssemblyLoadContext("add-event-model-" + Guid.NewGuid(), isCollectible: true).LoadFromStream(stream);
    }

    private static async Task<EventModelDescriptor> describe(IServiceCollection services)
    {
        using var provider = services.BuildServiceProvider();
        var source = provider.GetServices<IEventModelDefinitionSource>().ShouldHaveSingleItem();
        return (await source.TryCreateAsync(provider, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    private static void shouldHaveTheGeneratedShapes(EventModelDescriptor model)
    {
        model.Name.ShouldBe("Claims");
        model.Slices.Select(x => x.Name).ShouldBe(["ReportClaim"]);
        model.Shapes.Select(x => x.Type.Name).ShouldBe(["ClaimReported", "ReportClaim"], ignoreOrder: true);
        model.Shapes.ShouldAllBe(x => x.Provenance == EventModelProvenance.Derived);
    }

    [Fact]
    public async Task add_event_model_of_t_attaches_the_generated_shapes()
    {
        var definition = compile().GetType("Claims.ClaimsModel", throwOnError: true)!;

        // AddEventModel<ClaimsModel>(), with ClaimsModel only known at run time
        var services = new ServiceCollection();
        typeof(EventModelServiceCollectionExtensions).GetMethods()
            .Single(x => x is { Name: nameof(EventModelServiceCollectionExtensions.AddEventModel), IsGenericMethodDefinition: true })
            .MakeGenericMethod(definition)
            .Invoke(null, [services]);

        shouldHaveTheGeneratedShapes(await describe(services));
    }

    [Fact]
    public async Task add_event_model_by_type_attaches_the_generated_shapes()
    {
        var definition = compile().GetType("Claims.ClaimsModel", throwOnError: true)!;

        shouldHaveTheGeneratedShapes(await describe(new ServiceCollection().AddEventModel(definition)));
    }

    [Fact]
    public async Task add_event_model_with_an_instance_attaches_the_generated_shapes()
    {
        var definition = compile().GetType("Claims.ClaimsModel", throwOnError: true)!;
        var instance = (EventModelDefinition)Activator.CreateInstance(definition)!;

        shouldHaveTheGeneratedShapes(await describe(new ServiceCollection().AddEventModel(instance)));
    }

    [Fact]
    public async Task the_same_shapes_as_add_discovered_event_models()
    {
        var assembly = compile();
        var definition = assembly.GetType("Claims.ClaimsModel", throwOnError: true)!;

        var one = await describe(new ServiceCollection().AddEventModel(definition));
        var all = await describe(new ServiceCollection().AddDiscoveredEventModels(assembly));

        static IEnumerable<string> fields(EventModelDescriptor model)
            => model.Shapes.SelectMany(s => s.Fields.Select(f => $"{s.Type.Name}.{f.Name}:{f.Type.Name}")).Order();

        fields(one).ShouldBe(fields(all));
        fields(one).ShouldContain("ClaimReported.PolicyNumber:String");
    }
}
