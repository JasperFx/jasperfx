using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;

namespace JasperFx.SourceGenerator.Tests;

/// <summary>
/// jasperfx#1371. The <c>DiscoveredEventModels</c> manifest also carries the shapes of the documents an assembly's
/// projections and self-aggregating types build, and of the events they apply, so a Native AOT host has them with no
/// reflection.
/// </summary>
public class ProjectionShapesGeneratorTests
{
    private const string ManifestFile = "DiscoveredEventModels.g.cs";

    private static List<MetadataReference> References()
    {
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Collections.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.ComponentModel.Annotations.dll")),
            MetadataReference.CreateFromFile(typeof(EventModelDefinition).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(IJasperFxExtension).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection).Assembly.Location),
        ];
    }

    private static (string manifest, Compilation output, string[] errors) Run(string source, string assemblyName)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName: assemblyName,
            syntaxTrees: [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(documentationMode: DocumentationMode.Parse))],
            references: References(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new EventModelDiscoveryGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        var manifest = driver.GetRunResult().GeneratedTrees
            .First(t => Path.GetFileName(t.FilePath) == ManifestFile)
            .GetText().ToString();

        var errors = output.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToArray();

        return (manifest, output, errors);
    }

    private static System.Reflection.Assembly Load(Compilation output)
    {
        using var stream = new MemoryStream();
        var emitted = output.Emit(stream);
        emitted.Success.ShouldBeTrue(string.Join("\n", emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error)));

        stream.Position = 0;
        return new AssemblyLoadContext("projection-shapes-" + Guid.NewGuid(), isCollectible: true).LoadFromStream(stream);
    }

    private const string Accounts = """
        using System;
        using System.Collections.Generic;
        using JasperFx;
        using JasperFx.Events;
        using JasperFx.Events.Aggregation;
        using JasperFx.Events.EventModeling;

        namespace App;

        public interface IQuerySide { }
        public interface IOperations : IQuerySide, IStorageOperations { }

        [EventModelLabel("Konto eröffnet")]
        public record AccountOpened(Guid Id, [EventModelLabel("Inhaber")] string Owner);
        public record MoneyDeposited(Guid Id, decimal Amount);
        public record AccountClosed(Guid Id);

        /// <summary>What an account holds.</summary>
        [EventModelLabel("Kontostand")]
        public class AccountBalance
        {
            public Guid Id { get; set; }

            /// <summary>The money in it.</summary>
            [EventModelLabel("Saldo")]
            public decimal Balance { get; set; }
        }

        public class AccountBalanceProjection : JasperFxSingleStreamProjectionBase<AccountBalance, Guid, IOperations, IQuerySide>
        {
            public AccountBalance Create(AccountOpened opened) => new() { Id = opened.Id };
            public void Apply(AccountBalance balance, IEvent<MoneyDeposited> deposited) => balance.Balance += deposited.Data.Amount;
            public bool ShouldDelete(AccountClosed closed) => true;
        }

        public record CardIssued(Guid Id, string Last4);
        public record CardBlocked(Guid Id);

        public class Card
        {
            public Guid Id { get; set; }
            public bool Blocked { get; set; }

            public static Card Create(CardIssued issued) => new() { Id = issued.Id };
            public void Apply(CardBlocked blocked) => Blocked = true;
        }

        public record WidgetSpec(string Name);
        public class Widget { public string Name { get; set; } = ""; }

        public static class WidgetFactory
        {
            public static Widget Create(WidgetSpec spec) => new() { Name = spec.Name };
        }

        public class Pricing
        {
            public decimal Apply(WidgetSpec spec) => 1m;
        }
        """;

    [Fact]
    public void the_manifest_shapes_projection_documents_and_the_events_they_apply()
    {
        var (manifest, output, errors) = Run(Accounts, "ProjectionShapesAssembly");

        errors.ShouldBeEmpty();
        manifest.ShouldContain("ProjectionShapes");

        var shapes = TypeShapes.Generated(Load(output));

        shapes.Select(x => x.Type.Name).ShouldBe(
        [
            "AccountBalance", "AccountClosed", "AccountOpened", "Card", "CardBlocked", "CardIssued", "MoneyDeposited",
        ], ignoreOrder: true);

        shapes.ShouldAllBe(x => x.Provenance == EventModelProvenance.Derived);
    }

    [Fact]
    public void a_generated_shape_carries_the_labels_and_the_doc_comments()
    {
        var (_, output, errors) = Run(Accounts, "ProjectionShapeLabelsAssembly");
        errors.ShouldBeEmpty();

        var shapes = TypeShapes.Generated(Load(output));

        var balance = shapes.Single(x => x.Type.Name == "AccountBalance");
        balance.Type.Label.ShouldBe("Kontostand");
        balance.Find("Balance")!.Label.ShouldBe("Saldo");
        balance.Find("Balance")!.Description.ShouldBe("The money in it.");
        balance.Find("Id")!.Identity.ShouldBeTrue();

        var opened = shapes.Single(x => x.Type.Name == "AccountOpened");
        opened.Type.Label.ShouldBe("Konto eröffnet");
        opened.Find("Owner")!.Label.ShouldBe("Inhaber");
    }

    [Fact]
    public void a_loaded_assemblys_generated_shape_wins_over_reflection()
    {
        var (_, output, errors) = Run(Accounts, "ProjectionShapeLookupAssembly");
        errors.ShouldBeEmpty();
        Load(output);

        // Only the generator reads doc comments, so a description says the shape came from the manifest
        var shape = TypeShapes.For(new TypeDescriptor("AccountBalance", "App.AccountBalance", "ProjectionShapeLookupAssembly"));
        shape.ShouldNotBeNull().Find("Balance")!.Description.ShouldBe("The money in it.");
    }

    [Fact]
    public void a_factory_or_a_service_with_a_method_of_that_name_is_no_aggregate()
    {
        var (_, output, errors) = Run(Accounts, "ProjectionShapeFactoryAssembly");
        errors.ShouldBeEmpty();

        var names = TypeShapes.Generated(Load(output)).Select(x => x.Type.Name).ToList();

        names.ShouldNotContain("Widget");
        names.ShouldNotContain("WidgetSpec");
        names.ShouldNotContain("Pricing");
        names.ShouldNotContain("AccountBalanceProjection");
    }

    [Fact]
    public void a_file_local_or_generic_nested_aggregate_is_left_out_and_still_compiles()
    {
        var (_, output, errors) = Run("""
            using System;

            namespace App;

            public record Opened(Guid Id);

            file class Hidden
            {
                public Guid Id { get; set; }
                public void Apply(Opened opened) { }
            }

            public class Outer<T>
            {
                public class Inner
                {
                    public Guid Id { get; set; }
                    public void Apply(Opened opened) { }
                }
            }

            public class Visible
            {
                public Guid Id { get; set; }
                public void Apply(Opened opened) { }
            }
            """, "ProjectionShapeFileLocalAssembly");

        errors.ShouldBeEmpty();

        TypeShapes.Generated(Load(output)).Select(x => x.Type.Name).ShouldBe(["Opened", "Visible"], ignoreOrder: true);
    }

    [Fact]
    public void an_assembly_with_no_projection_writes_no_projection_shapes()
    {
        var (manifest, _, errors) = Run("""
            namespace App;
            public record Nothing(int Value);
            """, "NoProjectionShapesAssembly");

        errors.ShouldBeEmpty();
        manifest.ShouldNotContain("ProjectionShapes");
    }
}
