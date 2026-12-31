using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;

namespace JasperFx.Events.SourceGenerator.Tests;

/// <summary>
/// jasperfx#1575 / marten#6006: the generator emits one hash per conventional handler and one for the rest of
/// the class, as <c>[assembly: ProjectionCodeHash(type, component, hash)]</c>, for projection classes and
/// self-aggregating types. JasperFx.Events reads them into a projection's definition.
/// </summary>
public class ProjectionCodeHashTests
{
    private const string FileName = GeneratorHarness.CodeHashesFileName;

    private const string Events = @"
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;

namespace App;

public record OrderPlaced(Guid OrderId, decimal Amount);
public record OrderShipped(Guid OrderId);
public record OrderCancelled(Guid OrderId);

public interface IOps : IQuery, IStorageOperations;
public interface IQuery;
";

    private const string SelfAggregating = Events + @"
public class Order
{
    public Guid Id { get; set; }
    public decimal Total { get; set; }
    public bool Shipped { get; set; }

    public static Order Create(OrderPlaced e) => new Order { Id = e.OrderId, Total = e.Amount };

    public void Apply(OrderShipped e)
    {
        Shipped = true;
    }

    public bool ShouldDelete(OrderCancelled e) => true;
}
";

    private const string ProjectionClass = Events + @"
public class OrderSummary
{
    public Guid Id { get; set; }
    public decimal Total { get; set; }
}

public class OrderSummaryProjection : JasperFxSingleStreamProjectionBase<OrderSummary, Guid, IOps, IQuery>
{
    public OrderSummaryProjection()
    {
        Name = ""orders"";
    }

    public OrderSummary Create(OrderPlaced e) => new OrderSummary { Id = e.OrderId, Total = e.Amount };

    public void Apply(OrderShipped e, OrderSummary summary)
    {
        summary.Total += 0;
    }
}
";

    private static CSharpCompilation compile(string assemblyName, params (string Path, string Source)[] files)
    {
        var references = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(IEvent).Assembly.Location),
        };

        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        references.Add(MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")));
        references.Add(MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Collections.dll")));

        return CSharpCompilation.Create(assemblyName,
            files.Select(x => CSharpSyntaxTree.ParseText(x.Source, path: x.Path)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static string? hashesFor(CSharpCompilation compilation)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new AggregateEvolverGenerator());
        driver = driver.RunGenerators(compilation);

        return driver.GetRunResult().GeneratedTrees
            .SingleOrDefault(t => Path.GetFileName(t.FilePath) == FileName)?.GetText().ToString();
    }

    private static string? hashesFor(string source) => hashesFor(compile("TestAssembly", ("/src/App.cs", source)));

    /// <summary>The emitted attributes as "Type|component" to hash.</summary>
    private static Dictionary<string, string> parse(string? generated)
    {
        generated.ShouldNotBeNull();

        return Regex.Matches(generated, "ProjectionCodeHash\\(\"([^\"]+)\", \"([^\"]+)\", \"([0-9a-f]{16})\"(?:, Scheme = 2)?(?:, ReadsVersion = true)?\\)")
            .ToDictionary(m => m.Groups[1].Value + "|" + m.Groups[2].Value, m => m.Groups[3].Value);
    }

    [Fact]
    public void a_self_aggregating_type_gets_one_hash_per_handler_and_one_for_the_class()
    {
        parse(hashesFor(SelfAggregating)).Keys.OrderBy(x => x, StringComparer.Ordinal).ShouldBe([
            "App.Order|Apply(OrderShipped)",
            "App.Order|Create(OrderPlaced)",
            "App.Order|ShouldDelete(OrderCancelled)",
            "App.Order|class"
        ]);
    }

    [Fact]
    public void the_generated_file_is_the_attributes_in_ordinal_order()
    {
        var generated = hashesFor(SelfAggregating)!;

        var lines = generated.Split('\n').Where(x => x.StartsWith("[assembly:", StringComparison.Ordinal)).ToArray();
        lines.Length.ShouldBe(4);
        lines[0].ShouldStartWith(
            "[assembly: global::JasperFx.Events.Projections.Definitions.ProjectionCodeHash(\"App.Order\", \"Apply(OrderShipped)\", \"");
        lines[3].ShouldStartWith(
            "[assembly: global::JasperFx.Events.Projections.Definitions.ProjectionCodeHash(\"App.Order\", \"class\", \"");

        // Written out, because an older JasperFx.Events would take it for its own scheme otherwise
        lines.ShouldAllBe(x => x.EndsWith("\", Scheme = 2)]"));

        generated.ShouldStartWith("// <auto-generated/>");
        generated.ShouldNotContain("\r");
    }

    // Pinned since scheme 1: SHA-256 over the UTF-8 of the declaration's tokens joined by one space, cut to 64 bits.
    // A change to this value is a change of scheme, and ProjectionCodeHashAttribute.CurrentScheme has to move
    // with it, or every lock file and stored definition reads as changed.
    [Fact]
    public void the_hash_of_a_declaration_is_pinned()
    {
        var hashes = parse(hashesFor(SelfAggregating));

        hashes["App.Order|Apply(OrderShipped)"].ShouldBe(sha256Prefix("public void Apply ( OrderShipped e ) { Shipped = true ; }"));
        hashes["App.Order|ShouldDelete(OrderCancelled)"].ShouldBe(
            sha256Prefix("public bool ShouldDelete ( OrderCancelled e ) => true ;"));
    }

    private static string sha256Prefix(string text)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    [Fact]
    public void a_projection_class_and_its_handlers()
    {
        // The document declares no handler. Its class is hashed all the same: it can have code of its own
        parse(hashesFor(ProjectionClass)).Keys.OrderBy(x => x, StringComparer.Ordinal).ShouldBe([
            "App.OrderSummaryProjection|Apply(OrderShipped, OrderSummary)",
            "App.OrderSummaryProjection|Create(OrderPlaced)",
            "App.OrderSummaryProjection|class",
            "App.OrderSummary|class"
        ]);
    }

    [Fact]
    public void a_projection_class_with_only_a_constructor_is_hashed_as_a_class()
    {
        const string source = Events + @"
public class Totals { public Guid Id { get; set; } }

public class TotalsProjection : JasperFxMultiStreamProjectionBase<Totals, Guid, IOps, IQuery>
{
    public TotalsProjection()
    {
        Identity<OrderPlaced>(e => e.OrderId);
    }
}
";
        parse(hashesFor(source)).Keys.ShouldBe(["App.Totals|class", "App.TotalsProjection|class"]);
    }

    [Fact]
    public void an_event_projection()
    {
        const string source = Events + @"
public partial class AuditProjection : JasperFxEventProjectionBase<IOps, IQuery>
{
    public void Project(OrderPlaced e, IOps ops) { }
    public void Project(IEvent<OrderShipped> e, IOps ops) { }
}
";
        parse(hashesFor(source)).Keys.OrderBy(x => x, StringComparer.Ordinal).ShouldBe([
            "App.AuditProjection|Project(IEvent<OrderShipped>, IOps)",
            "App.AuditProjection|Project(OrderPlaced, IOps)",
            "App.AuditProjection|class"
        ]);
    }

    [Fact]
    public void whitespace_comments_line_endings_and_the_file_path_do_not_change_a_hash()
    {
        var reformatted = SelfAggregating
            .Replace("        Shipped = true;", "        // set the flag\n\n        Shipped   =   true;   /* done */")
            .Replace("public bool ShouldDelete(OrderCancelled e) => true;",
                "/// <summary>Deletes.</summary>\n    public bool ShouldDelete( OrderCancelled e )\n        => true;")
            .Replace("\r\n", "\n").Replace("\n", "\r\n");

        var original = hashesFor(compile("TestAssembly", ("/home/one/src/Order.cs", SelfAggregating)));
        var other = hashesFor(compile("TestAssembly", ("C:\\build\\agent 7\\Order.cs", reformatted)));

        other.ShouldBe(original);
    }

    [Fact]
    public void a_line_ending_inside_a_verbatim_string_does_not_change_a_hash()
    {
        const string source = Events + @"
public class Note
{
    public Guid Id { get; set; }
    public string Text { get; set; } = """";

    public void Apply(OrderShipped e)
    {
        Text = @""line one
line two"";
    }
}
";
        var lf = source.Replace("\r\n", "\n");
        var crlf = lf.Replace("\n", "\r\n");

        hashesFor(crlf).ShouldBe(hashesFor(lf));
    }

    [Fact]
    public void a_changed_handler_body_changes_only_that_handler()
    {
        var before = parse(hashesFor(SelfAggregating));
        var after = parse(hashesFor(SelfAggregating.Replace("Shipped = true;", "Shipped = !Shipped;")));

        after["App.Order|Apply(OrderShipped)"].ShouldNotBe(before["App.Order|Apply(OrderShipped)"]);
        after["App.Order|Create(OrderPlaced)"].ShouldBe(before["App.Order|Create(OrderPlaced)"]);
        after["App.Order|ShouldDelete(OrderCancelled)"].ShouldBe(before["App.Order|ShouldDelete(OrderCancelled)"]);
        after["App.Order|class"].ShouldBe(before["App.Order|class"]);
    }

    [Fact]
    public void a_renamed_local_changes_the_hash()
    {
        var before = parse(hashesFor(SelfAggregating));
        var after = parse(hashesFor(SelfAggregating.Replace("Apply(OrderShipped e)", "Apply(OrderShipped shipped)")));

        after["App.Order|Apply(OrderShipped)"].ShouldNotBe(before["App.Order|Apply(OrderShipped)"]);
    }

    [Fact]
    public void a_changed_constructor_lambda_changes_only_the_class()
    {
        var before = parse(hashesFor(ProjectionClass));
        var after = parse(hashesFor(ProjectionClass.Replace("Name = \"orders\";", "Name = \"orders\"; IncludeArchivedEvents = true;")));

        after["App.OrderSummaryProjection|class"].ShouldNotBe(before["App.OrderSummaryProjection|class"]);
        after["App.OrderSummaryProjection|Create(OrderPlaced)"].ShouldBe(before["App.OrderSummaryProjection|Create(OrderPlaced)"]);
        after["App.OrderSummaryProjection|Apply(OrderShipped, OrderSummary)"]
            .ShouldBe(before["App.OrderSummaryProjection|Apply(OrderShipped, OrderSummary)"]);
    }

    // jasperfx#1571: a slice index holds what the grouping answered, so its rows are only good for the same grouping
    private const string Grouper = Events + @"
public class OrderGrouper : IJasperFxAggregateGrouper<Guid, IQuery>
{
    public Task Group(IQuery session, IReadOnlyList<IEvent> events, IEventGrouping<Guid> grouping)
    {
        grouping.AddEvents<OrderPlaced>(e => e.OrderId, events);
        return Task.CompletedTask;
    }
}
";

    private static readonly string GrouperInScope = Grouper.Replace("using JasperFx.Events.Projections;",
        "using JasperFx.Events.Projections;\nusing JasperFx.Events.Grouping;");

    [Fact]
    public void a_custom_grouping_is_hashed_as_a_class()
    {
        var before = parse(hashesFor(GrouperInScope));
        before.Keys.ShouldBe(["App.OrderGrouper|class"]);

        parse(hashesFor(GrouperInScope.Replace("e => e.OrderId, events", "e => Guid.Empty, events")))
            ["App.OrderGrouper|class"].ShouldNotBe(before["App.OrderGrouper|class"]);
    }

    [Fact]
    public void enriching_and_side_effects_are_told_apart_from_the_class_that_groups()
    {
        string withHooks(string enrich, string raise) => ProjectionClass.Replace("    public void Apply(OrderShipped e, OrderSummary summary)",
            $"    public override Task EnrichEventsAsync(SliceGroup<OrderSummary, Guid> group, IQuery query, System.Threading.CancellationToken token) {{ {enrich} }}\n" +
            $"    public override ValueTask RaiseSideEffects(IOps operations, IEventSlice<OrderSummary> slice) {{ {raise} }}\n" +
            "    public void Apply(OrderShipped e, OrderSummary summary)");

        var before = parse(hashesFor(withHooks("return Task.CompletedTask;", "return default;")));
        var after = parse(hashesFor(withHooks("return Task.FromResult(1);", "return new ValueTask();")));

        after["App.OrderSummaryProjection|class"].ShouldBe(before["App.OrderSummaryProjection|class"]);
        after.Where(x => before[x.Key] != x.Value).Select(x => x.Key.Split('|', '(')[1])
            .OrderBy(x => x, StringComparer.Ordinal).ShouldBe(["EnrichEventsAsync", "RaiseSideEffects"]);
    }

    private const string DocumentWithCode = Events + @"
public abstract class Entity
{
    public Guid Id { get; set; }
    public string Label => Id.ToString();
}

public class Parcel : Entity
{
    public int Boxes { get; set; } = 1;
    public bool Heavy => Boxes > 10;
    public static Parcel Empty() => new Parcel();
    public class Lid { public int Weight => 1; }
}

public class ParcelProjection : JasperFxSingleStreamProjectionBase<Parcel, Guid, IOps, IQuery>
{
    public Parcel Create(OrderPlaced e) => Parcel.Empty();
}
";

    [Theory]
    [InlineData("Boxes > 10", "Boxes > 20", "App.Parcel|class")]
    [InlineData("=> new Parcel();", "=> new Parcel { Boxes = 2 };", "App.Parcel|class")]
    [InlineData("{ get; set; } = 1;", "{ get; set; } = 3;", "App.Parcel|class")]
    [InlineData("Weight => 1", "Weight => 2", "App.Parcel|class")]
    [InlineData("Label => Id.ToString()", "Label => Id.ToString().Trim()", "App.Entity|class")]
    public void the_code_of_a_document_that_is_no_aggregate(string before, string after, string changed)
    {
        var first = parse(hashesFor(DocumentWithCode));
        var second = parse(hashesFor(DocumentWithCode.Replace(before, after)));

        second.Keys.ShouldBe(first.Keys);
        first.Where(x => second[x.Key] != x.Value).Select(x => x.Key).ShouldBe([changed]);
    }

    [Fact]
    public void an_aggregate_whose_handlers_are_all_in_its_base_class()
    {
        const string source = Events + @"
public abstract class Tracked { public Guid Id { get; set; } public bool Done { get; set; } public void Apply(OrderShipped e) => Done = true; }
public class Order : Tracked { public bool Open => !Done; }
";
        parse(hashesFor(source)).Keys.OrderBy(x => x, StringComparer.Ordinal)
            .ShouldBe(["App.Order|class", "App.Tracked|Apply(OrderShipped)", "App.Tracked|class"]);
    }

    private static string withConstructor(string body) => ProjectionClass.Replace("Name = \"orders\";", body);

    [Theory]
    [InlineData("Options.BatchSize = 100;", "Options.BatchSize = 200;")]
    [InlineData("this.Options.CacheLimitPerTenant = 100;", "this.Options.CacheLimitPerTenant = 200;")]
    [InlineData("Options.ReadsNoOtherMember();", "Options.ReadsDocumentsOf<OrderSummary>().ReadsDocumentsOf<OrderPlaced>();")]
    [InlineData("Options.GateSideEffectsBehindPriorVersion = false;", "")]
    [InlineData("Options.UseSliceIndex();", "")]
    [InlineData("Options.UseSliceIndex();", "Options.UseSliceIndex().KeepEverything();")]
    [InlineData("Options.UseSliceIndex(SliceIndexRetention.Full);", "Options.UseSliceIndex(SliceIndexRetention.ForParking(TimeSpan.FromDays(30)));")]
    public void options_that_only_decide_how_a_projection_runs_are_apart_from_the_class(string before, string after)
    {
        var first = parse(hashesFor(withConstructor("Name = \"orders\"; " + before)));
        var second = parse(hashesFor(withConstructor("Name = \"orders\"; " + after)));

        second["App.OrderSummaryProjection|class"].ShouldBe(first["App.OrderSummaryProjection|class"]);
        second.GetValueOrDefault("App.OrderSummaryProjection|options")
            .ShouldNotBe(first["App.OrderSummaryProjection|options"]);
    }

    [Theory]
    [InlineData("Options.EnableDocumentTrackingByIdentity = true;")]
    [InlineData("Options.TeardownDataOnRebuild = false;")]
    [InlineData("Options.SubscribeFromPresent();")]
    [InlineData("Options.UseSliceIndex().RerunCustomGroupingOnReplay();")]
    [InlineData("Options.UseSliceIndex().PruneInterval = TimeSpan.FromHours(2);")]
    [InlineData("Options.UseSliceIndex(SliceIndexRetention.ForParking(TimeSpan.FromDays(Sizes.Next())));")]
    [InlineData("Options.BatchSize = Sizes.Next();")]
    [InlineData("if (DateTime.Now.Year > 2000) Options.BatchSize = 100;")]
    [InlineData("var Other = new AsyncOptions(); Other.BatchSize = 100;")]
    [InlineData("IncludeArchivedEvents = true;")]
    public void anything_else_in_a_constructor_stays_in_the_class(string statement)
    {
        const string sizes = "\npublic static class Sizes { public static int Next() => 1; }\n";
        var first = parse(hashesFor(withConstructor("Name = \"orders\";") + sizes));
        var second = parse(hashesFor(withConstructor("Name = \"orders\"; " + statement) + sizes));

        second["App.OrderSummaryProjection|class"].ShouldNotBe(first["App.OrderSummaryProjection|class"]);
        second.Keys.ShouldNotContain("App.OrderSummaryProjection|options");
    }

    [Fact]
    public void a_constructor_that_is_only_there_for_its_options_is_no_change_to_the_class()
    {
        var without = ProjectionClass.Replace("    public OrderSummaryProjection()\n    {\n        Name = \"orders\";\n    }\n", "");
        without.ShouldNotBe(ProjectionClass);

        parse(hashesFor(withConstructor("Options.BatchSize = 100;")))["App.OrderSummaryProjection|class"]
            .ShouldBe(parse(hashesFor(without))["App.OrderSummaryProjection|class"]);
    }

    [Fact]
    public void an_option_behind_the_arrow_of_a_constructor()
    {
        var hashes = parse(hashesFor(ProjectionClass.Replace("    {\n        Name = \"orders\";\n    }", "        => Options.BatchSize = 100;")));

        hashes.ShouldBe(parse(hashesFor(withConstructor("Options.BatchSize = 100;"))));
        hashes.Keys.ShouldContain("App.OrderSummaryProjection|options");
    }

    // The definition holds the version by itself. In a hash, every bump would look like a change to the class
    [Theory]
    [InlineData("Version = 2;")]
    [InlineData("this.Version = 2;")]
    [InlineData("const uint next = 3; Version = 2;", "const uint next = 3;")]
    public void the_version_in_the_constructor_is_in_no_hash(string statements, string without = "")
    {
        parse(hashesFor(withConstructor("Name = \"orders\"; " + statements)))
            .ShouldBe(parse(hashesFor(withConstructor("Name = \"orders\"; " + without))));
    }

    [Theory]
    [InlineData("    {\n        Version = 2;\n    }")]
    [InlineData("    {\n        Version = 2; Version = 3;\n    }")]
    [InlineData("        => Version = 2;")]
    public void a_constructor_that_only_sets_the_version_is_no_change(string body)
    {
        const string constructor = "    public OrderSummaryProjection()\n    {\n        Name = \"orders\";\n    }\n";
        ProjectionClass.ShouldContain(constructor);

        parse(hashesFor(ProjectionClass.Replace(constructor, "    public OrderSummaryProjection()\n" + body + "\n")))
            .ShouldBe(parse(hashesFor(ProjectionClass.Replace(constructor, ""))));
    }

    [Fact]
    public void a_constructor_with_the_version_and_an_option_is_no_change_to_the_class()
    {
        parse(hashesFor(withConstructor("Version = 2; Options.BatchSize = 100;")))
            .ShouldBe(parse(hashesFor(withConstructor("Options.BatchSize = 100;"))));
    }

    // An aggregation reads it from its document, any other projection from its own class
    [Theory]
    [InlineData("public class OrderSummary\n")]
    [InlineData("public class OrderSummaryProjection ")]
    public void the_version_attribute_is_in_no_hash(string declaration)
    {
        ProjectionClass.ShouldContain(declaration);
        var versioned = ProjectionClass.Replace(declaration, "[ProjectionVersion(2)]\n" + declaration);

        parse(hashesFor(versioned)).ShouldBe(parse(hashesFor(ProjectionClass)));
    }

    [Fact]
    public void the_version_attribute_of_an_aggregate_is_in_no_hash()
    {
        parse(hashesFor(SelfAggregating.Replace("public class Order\n", "[ProjectionVersion(2)]\npublic class Order\n")))
            .ShouldBe(parse(hashesFor(SelfAggregating)));
    }

    [Theory]
    [InlineData("Version = Sizes.Next();")]
    [InlineData("if (DateTime.Now.Year > 2000) Version = 2;")]
    [InlineData("var Other = new OrderSummaryProjection(); Other.Version = 2;")]
    public void any_other_way_to_set_the_version_stays_in_the_class(string statement)
    {
        const string sizes = "\npublic static class Sizes { public static uint Next() => 1; }\n";
        var first = parse(hashesFor(withConstructor("Name = \"orders\";") + sizes));
        var second = parse(hashesFor(withConstructor("Name = \"orders\"; " + statement) + sizes));

        second["App.OrderSummaryProjection|class"].ShouldNotBe(first["App.OrderSummaryProjection|class"]);
    }

    // It may decide which identities an event has, so an index written under another version can't stand for this one
    [Theory]
    [InlineData("if (Version > 1) Name = \"next\";")]
    [InlineData("if (this.Version > 1) Name = \"next\";")]
    [InlineData("if (this is { Version: > 1 }) Name = \"next\";")]
    [InlineData("Func<uint> version = () => Version;")]
    public void the_version_stays_in_a_class_that_reads_it(string reads)
    {
        var first = parse(hashesFor(withConstructor("Version = 1; " + reads)));
        var second = parse(hashesFor(withConstructor("Version = 2; " + reads)));

        second["App.OrderSummaryProjection|class"].ShouldNotBe(first["App.OrderSummaryProjection|class"]);
    }

    // With the version set where the projection is registered, or by its composite, no hash can show the difference
    [Theory]
    [InlineData("Name = \"orders\";", false)]
    [InlineData("Version = 2;", false)]
    [InlineData("if (Version > 1) Name = \"next\";", true)]
    public void the_class_says_whether_it_reads_its_version(string statement, bool reads)
    {
        var lines = hashesFor(withConstructor(statement))!.Split('\n').Where(x => x.Contains("ReadsVersion")).ToArray();

        lines.Length.ShouldBe(reads ? 1 : 0);
        if (reads) lines[0].ShouldStartWith("[assembly: global::JasperFx.Events.Projections.Definitions.ProjectionCodeHash(\"App.OrderSummaryProjection\", \"class\"");
    }

    // Something else with that name
    [Fact]
    public void the_version_of_an_event_is_not_the_version_of_the_projection()
    {
        string source(string version) => withConstructor("Name = \"orders\"; " + version)
            .Replace("Apply(OrderShipped e, OrderSummary summary)", "Apply(IEvent<OrderShipped> e, OrderSummary summary)")
            .Replace("summary.Total += 0;", "summary.Total += e.Version;");

        source("").ShouldContain("e.Version");
        parse(hashesFor(source("Version = 2;"))).ShouldBe(parse(hashesFor(source(""))));
    }

    private const string WithBaseClass = Events + @"
[ProjectionVersion(1)]
public class OrderSummary { public Guid Id { get; set; } }

public abstract class Versioned : JasperFxSingleStreamProjectionBase<OrderSummary, Guid, IOps, IQuery>
{
    protected Versioned() { Version = 4; }
    protected bool IsLater() => false;
}

public class OrderSummaryProjection : Versioned
{
    public OrderSummaryProjection() { Version = 7; Name = IsLater() ? ""a"" : ""b""; }
    public OrderSummary Create(OrderPlaced e) => new OrderSummary { Id = e.OrderId };
}
";

    [Theory]
    [InlineData("ProjectionVersion(1)", "ProjectionVersion(2)")]
    [InlineData("Version = 4", "Version = 5")]
    [InlineData("Version = 7", "Version = 8")]
    public void a_class_that_reads_the_version_through_its_base_class_or_that_a_base_class_sets(string before, string after)
    {
        // Nobody reads it
        parse(hashesFor(WithBaseClass.Replace(before, after))).ShouldBe(parse(hashesFor(WithBaseClass)));

        // The base class reads it, and the projection that is registered has another hash
        var reading = WithBaseClass.Replace("IsLater() => false", "IsLater() => Version > 4");
        parse(hashesFor(reading.Replace(before, after)))["App.OrderSummaryProjection|class"]
            .ShouldNotBe(parse(hashesFor(reading))["App.OrderSummaryProjection|class"]);

        // It says so, for the base class and for the projection
        hashesFor(reading)!.Split('\n').Count(x => x.EndsWith(", ReadsVersion = true)]")).ShouldBe(2);
        hashesFor(WithBaseClass)!.ShouldNotContain("ReadsVersion");

        // The projection itself reads it
        reading = WithBaseClass.Replace("Name = IsLater()", "Name = Version > 4");
        parse(hashesFor(reading.Replace(before, after)))["App.OrderSummaryProjection|class"]
            .ShouldNotBe(parse(hashesFor(reading))["App.OrderSummaryProjection|class"]);
    }

    [Fact]
    public void a_method_that_only_has_the_name_of_the_side_effects_stays_in_the_class()
    {
        string withHelper(string body) => ProjectionClass.Replace("    public void Apply(OrderShipped e, OrderSummary summary)",
            $"    private int RaiseSideEffects(int number) => {body};\n    public void Apply(OrderShipped e, OrderSummary summary)");

        var before = parse(hashesFor(withHelper("number")));
        before.Keys.ShouldNotContain(x => x.Contains("RaiseSideEffects"));
        parse(hashesFor(withHelper("number + 1")))["App.OrderSummaryProjection|class"]
            .ShouldNotBe(before["App.OrderSummaryProjection|class"]);
    }

    [Fact]
    public void a_new_member_of_a_self_aggregating_type_changes_the_class()
    {
        var before = parse(hashesFor(SelfAggregating));
        var after = parse(hashesFor(SelfAggregating.Replace("public bool Shipped { get; set; }",
            "public bool Shipped { get; set; }\n    public string? Carrier { get; set; }")));

        after["App.Order|class"].ShouldNotBe(before["App.Order|class"]);
        after["App.Order|Apply(OrderShipped)"].ShouldBe(before["App.Order|Apply(OrderShipped)"]);
    }

    [Fact]
    public void partial_declarations_hash_the_same_in_either_file_order()
    {
        const string first = Events + @"
public partial class Order
{
    public Guid Id { get; set; }
    public void Apply(OrderShipped e) { }
}
";
        const string second = @"
using System;
namespace App;

public partial class Order
{
    public decimal Total { get; set; }
    public static Order Create(OrderPlaced e) => new Order();
}
";
        var one = hashesFor(compile("TestAssembly", ("/a/Order.cs", first), ("/b/Order.Create.cs", second)));
        var two = hashesFor(compile("TestAssembly", ("/z/Order.Create.cs", second), ("/y/Order.cs", first)));

        two.ShouldBe(one);
        parse(one).Keys.OrderBy(x => x, StringComparer.Ordinal).ShouldBe([
            "App.Order|Apply(OrderShipped)", "App.Order|Create(OrderPlaced)", "App.Order|class"
        ]);
    }

    [Fact]
    public void overloads_whose_parameter_types_share_a_short_name_are_told_apart()
    {
        const string source = Events + @"
public class Tally
{
    public Guid Id { get; set; }
    public void Apply(One.Counted e) { }
    public void Apply(Two.Counted e) { }
}
" + "namespace One { public record Counted; }\nnamespace Two { public record Counted; }\n";

        // The fixture's file-scoped namespace becomes a block, so the two namespaces can follow it
        var keys = parse(hashesFor(source.Replace("namespace App;", "namespace App {") + "}")).Keys;

        keys.ShouldContain(x => x.Contains("Apply(") && x.Contains("One.Counted"));
        keys.ShouldContain(x => x.Contains("Apply(") && x.Contains("Two.Counted"));
    }

    [Fact]
    public void a_generic_and_a_nested_type_are_named_as_the_runtime_names_them()
    {
        const string source = Events + @"
public class Outer
{
    public class Inner<T>
    {
        public Guid Id { get; set; }
        public void Apply(OrderShipped e) { }
    }
}
";
        parse(hashesFor(source)).Keys.ShouldContain("App.Outer+Inner`1|Apply(OrderShipped)");
    }

    [Fact]
    public void a_factory_is_not_a_self_aggregating_type()
    {
        const string source = Events + @"
public class Order { public Guid Id { get; set; } }

public class OrderFactory
{
    public Order Create(OrderPlaced e) => new Order();
}

public class Unrelated : IDisposable
{
    public void Dispose() { }
}
";
        hashesFor(source).ShouldBeNull();
    }

    [Fact]
    public void nothing_is_emitted_when_jasperfx_events_has_no_attribute_for_it()
    {
        GeneratorHarness.GeneratedFileNamesWithoutJasperFxReference(@"
namespace App;
public record Started;
public class Thing
{
    public System.Guid Id { get; set; }
    public void Apply(Started e) { }
}
").ShouldNotContain(FileName);
    }

    [Theory]
    [InlineData("Marten")]
    [InlineData("Polecat")]
    [InlineData("Fisher")]
    [InlineData("Marten.EntityFrameworkCore")]
    public void nothing_is_emitted_for_a_framework_assembly(string assemblyName)
    {
        hashesFor(compile(assemblyName, ("/src/App.cs", SelfAggregating))).ShouldBeNull();
        hashesFor(compile(assemblyName + ".Tests", ("/src/App.cs", SelfAggregating))).ShouldNotBeNull();
    }

    [Fact]
    public void nothing_is_emitted_for_an_assembly_marked_as_a_projection_framework()
    {
        const string marked = "[assembly: JasperFx.Events.Projections.Definitions.ProjectionFrameworkAssembly]\n";

        hashesFor(compile("SharedProjections", ("/src/App.cs", marked + SelfAggregating))).ShouldBeNull();
    }

    [Fact]
    public void the_generated_file_compiles_and_reports_nothing()
    {
        GeneratorHarness.GeneratedCodeErrors(SelfAggregating).ShouldBeEmpty();

        var (diagnostics, _) = GeneratorHarness.Run(SelfAggregating);
        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public void an_edit_to_another_file_leaves_the_hashes_cached()
    {
        const string other = "namespace App; public static class Maths { public static int Next(int x) => x + 1; }";

        var compilation = compile("TestAssembly", ("/src/Order.cs", SelfAggregating), ("/src/Maths.cs", other));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new AggregateEvolverGenerator().AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

        driver = driver.RunGenerators(compilation);

        var otherTree = compilation.SyntaxTrees.Last();
        var edited = otherTree.WithChangedText(Microsoft.CodeAnalysis.Text.SourceText.From(other.Replace("x + 1", "x + 2")));

        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(otherTree, edited));

        var outputs = driver.GetRunResult().Results.Single().TrackedSteps["JasperFxProjectionCodeHashes"]
            .SelectMany(s => s.Outputs).ToArray();

        outputs.ShouldNotBeEmpty();
        outputs.ShouldAllBe(o => o.Reason == IncrementalStepRunReason.Cached || o.Reason == IncrementalStepRunReason.Unchanged);
    }
}
