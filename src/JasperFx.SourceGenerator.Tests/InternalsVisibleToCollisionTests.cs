using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using JasperFx.Events.EventModeling;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace JasperFx.SourceGenerator.Tests;

/// <summary>
/// jasperfx#1352 (after #1348): every generator writing into <c>JasperFx.Generated</c> runs over both an application
/// assembly and the test assembly that sees its internals through <c>InternalsVisibleTo</c>. The test assembly imports
/// the application's generated types, so a type both of them declare under the same name is CS0436 wherever it is
/// named -- an error under TreatWarningsAsErrors.
/// </summary>
/// <remarks>
/// Only the input parsers collided: <c>GeneratedParsers</c> names each <c>{Input}Parser</c>, so two assemblies with an
/// input type of the same name failed, and the parsers are now named after their assembly. The manifests
/// (<c>DiscoveredCommands</c>, <c>DiscoveredExtensions</c>, <c>GeneratedServiceRegistrations</c>,
/// <c>DiscoveredEventModels</c>, <c>GeneratedParsers</c>) keep their fixed names: no generated code names them, so the
/// duplicate is never bound and cannot be CS0436, and JasperFx and Wolverine read them by exactly those names. These
/// cases keep it that way.
/// </remarks>
public class InternalsVisibleToCollisionTests
{
    // The application and the test assembly declare the same shapes, input type names included: a test project with
    // its own commands, parsers, extensions, services and event models beside the application it tests.
    private static string sourceFor(string ns, bool exposeInternalsTo) => $$"""
        using System;
        using JasperFx;
        using JasperFx.CommandLine;
        using JasperFx.Events.EventModeling;
        using Microsoft.Extensions.DependencyInjection;

        [assembly: JasperFxAssembly]
        {{(exposeInternalsTo ? "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"App.Tests\")]" : "")}}

        namespace {{ns}};

        public class SampleInput
        {
            public string Name { get; set; } = "";
            public bool VerboseFlag { get; set; }
        }

        public class SampleCommand : JasperFxCommand<SampleInput>
        {
            public override bool Execute(SampleInput input) => true;
        }

        public class SampleExtension : IJasperFxExtension { }

        public interface ISampleService { }

        [JasperFxService(typeof(ISampleService), ServiceLifetime.Singleton)]
        public class SampleService : ISampleService { }

        public class SampleModel : EventModelDefinition
        {
            public override void Configure(EventModelBuilder model) { }
        }
        """;

    private static List<MetadataReference> references()
    {
        return ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(x => x.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(x => (MetadataReference)MetadataReference.CreateFromFile(x))
            .Append(MetadataReference.CreateFromFile(typeof(IJasperFxExtension).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(EventModelDefinition).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(ServiceLifetime).Assembly.Location))
            .GroupBy(x => Path.GetFileName(((PortableExecutableReference)x).FilePath), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    public static IEnumerable<object[]> Generators()
    {
        yield return [nameof(CommandDiscoveryGenerator)];
        yield return [nameof(InputParserGenerator)];
        yield return [nameof(ExtensionDiscoveryGenerator)];
        yield return [nameof(ServiceRegistrationGenerator)];
        yield return [nameof(EventModelDiscoveryGenerator)];
    }

    private static IIncrementalGenerator create(string name) => name switch
    {
        nameof(CommandDiscoveryGenerator) => new CommandDiscoveryGenerator(),
        nameof(InputParserGenerator) => new InputParserGenerator(),
        nameof(ExtensionDiscoveryGenerator) => new ExtensionDiscoveryGenerator(),
        nameof(ServiceRegistrationGenerator) => new ServiceRegistrationGenerator(),
        nameof(EventModelDiscoveryGenerator) => new EventModelDiscoveryGenerator(),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    private static (Compilation Output, ImmutableArray<SyntaxTree> Generated) generate(string generator,
        string assemblyName, string source, IEnumerable<MetadataReference> refs)
    {
        var compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source)], refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(create(generator));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        return (output, driver.GetRunResult().GeneratedTrees);
    }

    private static string[] problems(Compilation compilation) => compilation.GetDiagnostics()
        .Where(d => d.Id is "CS0436" or "CS0433" || d.Severity == DiagnosticSeverity.Error)
        .Select(d => d.ToString())
        .ToArray();

    [Theory]
    [MemberData(nameof(Generators))]
    public void an_assembly_seeing_anothers_internals_compiles_without_CS0436(string generator)
    {
        var refs = references();

        var (app, appGenerated) = generate(generator, "App", sourceFor("App", exposeInternalsTo: true), refs);
        appGenerated.ShouldNotBeEmpty($"{generator} emitted nothing for the application");
        problems(app).ShouldBeEmpty();

        using var image = new MemoryStream();
        var emitted = app.Emit(image, cancellationToken: TestContext.Current.CancellationToken);
        emitted.Success.ShouldBeTrue(string.Join(System.Environment.NewLine, emitted.Diagnostics));

        refs.Add(MetadataReference.CreateFromImage(image.ToArray()));

        var (tests, testsGenerated) = generate(generator, "App.Tests", sourceFor("App.Tests", exposeInternalsTo: false), refs);
        testsGenerated.ShouldNotBeEmpty($"{generator} emitted nothing for the test assembly");
        problems(tests).ShouldBeEmpty();

        using var testsImage = new MemoryStream();
        var testsEmitted = tests.Emit(testsImage, cancellationToken: TestContext.Current.CancellationToken);
        testsEmitted.Success.ShouldBeTrue(string.Join(System.Environment.NewLine, testsEmitted.Diagnostics));
    }

    [Fact]
    public void each_input_parser_is_named_after_its_assembly()
    {
        var (output, generated) = generate(nameof(InputParserGenerator), "App.Tests",
            sourceFor("App.Tests", exposeInternalsTo: false), references());

        problems(output).ShouldBeEmpty();

        var all = string.Join(System.Environment.NewLine, generated.Select(t => t.GetText().ToString()));
        all.ShouldContain("internal sealed class App_Tests_SampleInputParser_App_Tests : IGeneratedInputParser");
        all.ShouldContain("GeneratedParserRegistry.Register(new App_Tests_SampleInputParser_App_Tests());");
    }
}
