using System.Collections.Generic;
using System.IO;
using System.Linq;
using JasperFx;
using JasperFx.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;

namespace JasperFx.SourceGenerator.Tests;

// GH-378: the generated input parser cast a Dictionary<string, string?> flag (e.g. the inherited
// NetCoreInput.ConfigFlag) to IDictionary<string, string>, which is CS8619 under
// `#nullable enable` + TreatWarningsAsErrors and broke consumer builds (notably net10 — Wolverine).
public class InputParserGeneratorTests
{
    private const string Source = """
        using System.Collections.Generic;
        using JasperFx.CommandLine;

        namespace App;

        public class SampleInput
        {
            // Mirrors the inherited NetCoreInput.ConfigFlag that broke the Wolverine build.
            public Dictionary<string, string?> ConfigFlag = new();
        }

        public class SampleCommand : JasperFxCommand<SampleInput>
        {
            public override bool Execute(SampleInput input) => true;
        }
        """;

    private static (string? parser, IEnumerable<Diagnostic> diagnostics) Run()
    {
        var tree = CSharpSyntaxTree.ParseText(Source);
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var references = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(IJasperFxExtension).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Collections.dll")),
        };

        // Nullable enabled so the CS8619 nullability mismatch would surface if it regressed.
        var compilation = CSharpCompilation.Create("TestAssembly", [tree], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new InputParserGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        var parser = driver.GetRunResult().GeneratedTrees
            .Select(t => t.GetText().ToString())
            .FirstOrDefault(t => t.Contains("SampleInputParser"));

        return (parser, output.GetDiagnostics());
    }

    [Fact]
    public void dictionary_flag_parser_compiles_clean_under_nullable()
    {
        var (parser, diagnostics) = Run();

        parser.ShouldNotBeNull("The InputParserGenerator should have produced a parser for SampleInput");
        parser.ShouldContain("#nullable disable");
        diagnostics.Where(d => d.Id == "CS8619").ShouldBeEmpty();
    }

    // jasperfx#1353: parsers were named after the input type's short name, so two input types with the same short
    // name in one assembly -- in two namespaces, or nested in two types -- got the same parser class and the same
    // generated file name, and the generator failed on the duplicate hint name.
    private const string SameShortNames = """
        using JasperFx.CommandLine;

        namespace Billing
        {
            public class SampleInput { public string Name { get; set; } = ""; }

            public class BillingCommand : JasperFxCommand<SampleInput>
            {
                public override bool Execute(SampleInput input) => true;
            }

            public static class Jobs
            {
                public class RunInput { public bool ForceFlag { get; set; } }

                public class RunCommand : JasperFxCommand<RunInput>
                {
                    public override bool Execute(RunInput input) => true;
                }
            }
        }

        namespace Shipping
        {
            public class SampleInput { public int Count { get; set; } }

            public class ShippingCommand : JasperFxCommand<SampleInput>
            {
                public override bool Execute(SampleInput input) => true;
            }

            public static class Jobs
            {
                public class RunInput { public bool DryRunFlag { get; set; } }

                public class RunCommand : JasperFxCommand<RunInput>
                {
                    public override bool Execute(RunInput input) => true;
                }
            }
        }
        """;

    [Fact]
    public void input_types_with_the_same_short_name_each_get_their_own_parser()
    {
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var references = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(IJasperFxExtension).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Collections.dll")),
        };

        var compilation = CSharpCompilation.Create("Ops.Tool", [CSharpSyntaxTree.ParseText(SameShortNames)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new InputParserGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);

        var result = driver.GetRunResult().Results.Single();
        result.Exception.ShouldBeNull();
        generatorDiagnostics.ShouldBeEmpty();
        output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        var files = result.GeneratedSources.Select(x => x.HintName).OrderBy(x => x).ToArray();
        files.ShouldBe([
            "Billing_Jobs_RunInputParser.g.cs",
            "Billing_SampleInputParser.g.cs",
            "GeneratedParsers.g.cs",
            "Shipping_Jobs_RunInputParser.g.cs",
            "Shipping_SampleInputParser.g.cs"
        ]);

        var registration = result.GeneratedSources.Single(x => x.HintName == "GeneratedParsers.g.cs").SourceText.ToString();
        registration.ShouldContain("new Billing_SampleInputParser_Ops_Tool()");
        registration.ShouldContain("new Shipping_SampleInputParser_Ops_Tool()");
        registration.ShouldContain("new Billing_Jobs_RunInputParser_Ops_Tool()");
        registration.ShouldContain("new Shipping_Jobs_RunInputParser_Ops_Tool()");
    }
}
