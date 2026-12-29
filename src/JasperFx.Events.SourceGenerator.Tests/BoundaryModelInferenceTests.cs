using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;

namespace JasperFx.Events.SourceGenerator.Tests;

/// <summary>
/// jasperfx#1454: a type with no identity is a boundary aggregate, with no <c>[BoundaryAggregate]</c>, when the same
/// compilation uses it as a DCB boundary model: the type of a <c>[DcbModel]</c>, <c>[BoundaryModel]</c> or
/// <c>[ReadDcbModel]</c> parameter (matched by name), of an <c>IEventBoundary&lt;T&gt;</c> parameter, or the type argument
/// of a <c>FetchForWritingByTags&lt;T&gt;</c> / <c>AggregateByTagsAsync&lt;T&gt;</c> call.
/// </summary>
public class BoundaryModelInferenceTests
{
    private const string Prelude = @"
using System;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;

namespace App;

// Stand-ins for Wolverine's attributes, which the generator matches by name
public class DcbModelAttribute : Attribute, IRefersToAggregate;
public class BoundaryModelAttribute : DcbModelAttribute;

// Deliberately without IRefersToAggregate: the name alone is what counts
public class ReadDcbModelAttribute : Attribute;

public record CourseId(Guid Value);
public record CourseCreated(CourseId Course, int Capacity);
public record StudentEnrolled(CourseId Course, Guid Student);
public record EnrollStudent(Guid Course, Guid Student);
";

    // No Id and no [BoundaryAggregate]
    private const string CourseCapacity = @"
public class CourseCapacity
{
    public int Capacity { get; set; }
    public int Enrolled { get; set; }

    public void Apply(CourseCreated e) => Capacity = e.Capacity;
    public void Apply(StudentEnrolled e) => Enrolled++;
}
";

    private const string StringEvolver = "IGeneratedSyncEvolver<global::App.CourseCapacity, string>";

    private const string Registration =
        "[assembly: global::JasperFx.Events.Aggregation.GeneratedBoundaryAggregate(typeof(global::App.CourseCapacity))]";

    [Theory]
    [InlineData("[DcbModel] CourseCapacity capacity")]
    [InlineData("[BoundaryModel] CourseCapacity capacity")]
    [InlineData("[ReadDcbModel] CourseCapacity capacity")]
    [InlineData("[ReadDcbModel] CourseCapacity? capacity")]
    [InlineData("[DcbModel] IEventBoundary<CourseCapacity> boundary")]
    [InlineData("IEventBoundary<CourseCapacity> boundary")]
    public void a_boundary_model_parameter_makes_an_identity_less_type_a_boundary_aggregate(string parameter)
    {
        var source = Prelude + CourseCapacity + $@"
public static class EnrollStudentHandler
{{
    public static StudentEnrolled Handle(EnrollStudent command, {parameter})
        => new(new CourseId(command.Course), command.Student);
}}
";

        var result = Run(source);

        result.Diagnostics.ShouldBeEmpty();
        result.Generated.Count(x => x.Contains(StringEvolver)).ShouldBe(1);
        result.Generated.Count(x => x.Contains(Registration)).ShouldBe(1);
        result.Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("FetchForWritingByTags")]
    [InlineData("AggregateByTagsAsync")]
    public void a_dcb_read_call_makes_an_identity_less_type_a_boundary_aggregate(string method)
    {
        var source = Prelude + CourseCapacity + $@"
public static class EnrollStudentHandler
{{
    public static async Task Handle(EnrollStudent command, IEventStoreOperations events)
    {{
        await events.{method}<CourseCapacity>(EventTagQuery.For(new CourseId(command.Course)));
    }}
}}
";

        var result = Run(source);

        result.Diagnostics.ShouldBeEmpty();
        result.Generated.Count(x => x.Contains(StringEvolver)).ShouldBe(1);
        result.Generated.ShouldContain(x => x.Contains(Registration));
        result.Errors.ShouldBeEmpty();
    }

    [Fact]
    public void a_bare_identity_less_type_nothing_uses_as_a_boundary_model_still_gets_nothing()
    {
        var result = Run(Prelude + CourseCapacity);

        result.Diagnostics.ShouldBeEmpty();
        result.Generated.ShouldBeEmpty();
    }

    [Fact]
    public void an_ordinary_aggregate_parameter_does_not_make_a_boundary_model()
    {
        var source = Prelude + CourseCapacity + @"
public class WriteAggregateAttribute : Attribute, IRefersToAggregate;

public static class EnrollStudentHandler
{
    public static void Handle(EnrollStudent command, [WriteAggregate] CourseCapacity capacity) { }
}
";

        var result = Run(source);

        result.Diagnostics.ShouldBeEmpty();
        result.Generated.ShouldBeEmpty();
    }

    [Fact]
    public void many_uses_emit_one_evolver_and_one_registration()
    {
        var source = Prelude + CourseCapacity + @"
public static class EnrollStudentHandler
{
    public static StudentEnrolled Handle(EnrollStudent command, [DcbModel] CourseCapacity capacity)
        => new(new CourseId(command.Course), command.Student);
}

public static class CourseQueries
{
    public static int Handle(Guid course, [ReadDcbModel] CourseCapacity capacity) => capacity.Capacity;

    public static async Task<CourseCapacity?> Load(IEventStoreOperations events, Guid course)
        => await events.AggregateByTagsAsync<CourseCapacity>(EventTagQuery.For(new CourseId(course)));
}
";

        var result = Run(source);

        result.Diagnostics.ShouldBeEmpty();
        result.Generated.Count(x => x.Contains(StringEvolver)).ShouldBe(1);
        result.Generated.Count(x => x.Contains(Registration)).ShouldBe(1);
        result.Errors.ShouldBeEmpty();
    }

    [Fact]
    public void an_explicit_boundary_aggregate_used_as_a_boundary_model_emits_once_and_needs_no_registration()
    {
        var source = Prelude + "[BoundaryAggregate]" + CourseCapacity + @"
public static class EnrollStudentHandler
{
    public static StudentEnrolled Handle(EnrollStudent command, [DcbModel] CourseCapacity capacity)
        => new(new CourseId(command.Course), command.Student);
}
";

        var result = Run(source);

        result.Diagnostics.ShouldBeEmpty();
        result.Generated.Count(x => x.Contains(StringEvolver)).ShouldBe(1);
        result.Generated.ShouldNotContain(x => x.Contains("GeneratedBoundaryAggregate("));
        result.Errors.ShouldBeEmpty();
    }

    // As for a [BoundaryAggregate] with an Id (jasperfx#1184): the evolver keyed on the Id stays, for single-stream
    // use, and the string-keyed one the DCB surface fetches by is added beside it.
    [Fact]
    public void a_boundary_model_with_a_guid_id_gets_the_string_evolver_beside_the_guid_one()
    {
        var source = Prelude + @"
public class Course
{
    public Guid Id { get; set; }
    public int Capacity { get; set; }

    public void Apply(CourseCreated e) => Capacity = e.Capacity;
}

public static class EnrollStudentHandler
{
    public static StudentEnrolled Handle(EnrollStudent command, [DcbModel] Course course)
        => new(new CourseId(command.Course), command.Student);
}
";

        var result = Run(source);

        result.Diagnostics.ShouldBeEmpty();
        result.Generated.Count(x => x.Contains("IGeneratedSyncEvolver<global::App.Course, global::System.Guid>")).ShouldBe(1);
        result.Generated.Count(x => x.Contains("IGeneratedSyncEvolver<global::App.Course, string>")).ShouldBe(1);
        result.Errors.ShouldBeEmpty();
    }

    // The boundary use must not stop a live aggregation call from getting the evolver for its own stream identity
    [Fact]
    public void a_boundary_model_also_aggregated_by_a_guid_stream_gets_both_evolvers()
    {
        var source = Prelude + CourseCapacity + @"
public static class EnrollStudentHandler
{
    public static StudentEnrolled Handle(EnrollStudent command, [DcbModel] CourseCapacity capacity)
        => new(new CourseId(command.Course), command.Student);

    public static Task<CourseCapacity?> Live(IEventStoreOperations events, Guid stream)
        => events.AggregateStreamAsync<CourseCapacity>(stream);
}
";

        var result = Run(source);

        result.Diagnostics.ShouldBeEmpty();
        result.Generated.Count(x => x.Contains(StringEvolver)).ShouldBe(1);
        result.Generated.Count(x => x.Contains("IGeneratedSyncEvolver<global::App.CourseCapacity, global::System.Guid>"))
            .ShouldBe(1);
        result.Errors.ShouldBeEmpty();
    }

    [Fact]
    public void an_evolve_based_boundary_model_gets_a_string_evolver()
    {
        var source = Prelude + @"
public class CourseCapacity
{
    public int Capacity { get; set; }

    public void Evolve(IEvent e)
    {
        if (e.Data is CourseCreated created) Capacity = created.Capacity;
    }
}

public static class EnrollStudentHandler
{
    public static StudentEnrolled Handle(EnrollStudent command, [DcbModel] CourseCapacity capacity)
        => new(new CourseId(command.Course), command.Student);
}
";

        var result = Run(source);

        result.Diagnostics.ShouldBeEmpty();
        result.Generated.Count(x => x.Contains(StringEvolver)).ShouldBe(1);
        result.Generated.ShouldContain(x => x.Contains(Registration));
        result.Errors.ShouldBeEmpty();
    }

    // JFXEVT007, as for a [BoundaryAggregate] with nothing to fold with, but at the use that made it a boundary model
    [Fact]
    public void a_boundary_model_with_nothing_to_fold_with_is_reported_at_the_parameter()
    {
        var source = Prelude + @"
public class EmptyCapacity
{
    public int Capacity { get; set; }
}

public static class EnrollStudentHandler
{
    public static StudentEnrolled Handle(EnrollStudent command, [DcbModel] EmptyCapacity capacity)
        => new(new CourseId(command.Course), command.Student);
}
";

        var result = Run(source);

        result.Generated.ShouldBeEmpty();

        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("JFXEVT007");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage().ShouldContain(
            "'EmptyCapacity' is used as a DCB boundary model by parameter 'capacity' of EnrollStudentHandler.Handle ([DcbModel])");
        diagnostic.Location.SourceTree!.GetText(TestContext.Current.CancellationToken)
            .ToString(diagnostic.Location.SourceSpan)
            .ShouldBe("[DcbModel] EmptyCapacity capacity");
    }

    [Fact]
    public void a_boundary_model_with_nothing_to_fold_with_is_reported_at_a_call()
    {
        var source = Prelude + @"
public class EmptyCapacity
{
    public int Capacity { get; set; }
}

public static class EnrollStudentHandler
{
    public static Task Handle(EnrollStudent command, IEventStoreOperations events)
        => events.FetchForWritingByTags<EmptyCapacity>(EventTagQuery.For(new CourseId(command.Course)));
}
";

        var diagnostic = Run(source).Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("JFXEVT007");
        diagnostic.GetMessage().ShouldContain("the FetchForWritingByTags<EmptyCapacity>() call");
    }

    // The explicit attribute is reported on its own declaration, as before, and not a second time at the use
    [Fact]
    public void an_explicit_boundary_aggregate_with_nothing_to_fold_with_is_reported_once_on_the_declaration()
    {
        var source = Prelude + @"
[BoundaryAggregate]
public class EmptyCapacity
{
    public int Capacity { get; set; }
}

public static class EnrollStudentHandler
{
    public static StudentEnrolled Handle(EnrollStudent command, [DcbModel] EmptyCapacity capacity)
        => new(new CourseId(command.Course), command.Student);
}
";

        var diagnostic = Run(source).Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("JFXEVT007");
        diagnostic.GetMessage().ShouldContain("'EmptyCapacity' is marked [BoundaryAggregate] but declares");
    }

    // [ReadDcbModel] on IReadOnlyList<IEvent> reads the matching events, not a model
    [Fact]
    public void reading_events_rather_than_a_model_is_not_a_boundary_model()
    {
        var source = Prelude + @"
public static class CourseQueries
{
    public static int Handle(Guid course, [ReadDcbModel] System.Collections.Generic.IReadOnlyList<IEvent> events)
        => events.Count;
}
";

        var result = Run(source);

        result.Diagnostics.ShouldBeEmpty();
        result.Generated.ShouldBeEmpty();
    }

    // ── A boundary model declared in another assembly ──
    //
    // The runtime finds a model's evolver in the model's own assembly (and the fetching projection's, which for a DCB
    // fetch is the store's), so this compilation cannot emit one that would be found. The explicit attribute is still
    // needed there, and the use says so.

    private const string Domain = @"
using System;
using JasperFx.Events.Aggregation;

namespace Domain;

public record CourseCreated(Guid Course, int Capacity);

public class CourseCapacity
{
    public int Capacity { get; set; }
    public void Apply(CourseCreated e) => Capacity = e.Capacity;
}

[BoundaryAggregate]
public class MarkedCapacity
{
    public int Capacity { get; set; }
    public void Apply(CourseCreated e) => Capacity = e.Capacity;
}

public class StringKeyedCapacity
{
    public string Id { get; set; } = """";
    public int Capacity { get; set; }
    public void Apply(CourseCreated e) => Capacity = e.Capacity;
}

public class GuidKeyedCapacity
{
    public Guid Id { get; set; }
    public int Capacity { get; set; }
    public void Apply(CourseCreated e) => Capacity = e.Capacity;
}
";

    private static string AppUsing(string model) => @"
using System;
using JasperFx.Events.Aggregation;

namespace App;

public class DcbModelAttribute : Attribute, IRefersToAggregate;

public static class EnrollStudentHandler
{
    public static void Handle(Guid course, [DcbModel] Domain." + model + @" capacity) { }
}
";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void an_unmarked_model_from_another_assembly_is_reported_at_the_use(bool asSource)
    {
        var result = Run(AppUsing("CourseCapacity"), Domain, asSource);

        result.Generated.ShouldBeEmpty();

        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("JFXEVT022");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().ShouldContain(
            "'CourseCapacity' is used as a DCB boundary model by parameter 'capacity' of EnrollStudentHandler.Handle ([DcbModel])");
        diagnostic.GetMessage().ShouldContain("declared in 'DomainAssembly'");
        diagnostic.GetMessage().ShouldContain("mark 'CourseCapacity' [BoundaryAggregate] in 'DomainAssembly'");
        result.Errors.ShouldBeEmpty();
    }

    // Its own assembly emits an evolver the store fetches each of these by: the string-keyed one of a
    // [BoundaryAggregate], or the one keyed on the model's own Id
    [Theory]
    [InlineData("MarkedCapacity")]
    [InlineData("StringKeyedCapacity")]
    [InlineData("GuidKeyedCapacity")]
    public void a_model_from_another_assembly_its_own_assembly_covers_is_silent(string model)
    {
        var result = Run(AppUsing(model), Domain);

        result.Diagnostics.ShouldBeEmpty();
        result.Generated.ShouldBeEmpty();
        result.Errors.ShouldBeEmpty();
    }

    // ── Harness ──

    private sealed record GeneratorResult(ImmutableArray<Diagnostic> Diagnostics, string[] Generated, string[] Errors);

    private static List<MetadataReference> References()
    {
        var locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            typeof(object).Assembly.Location,
            typeof(IEvent).Assembly.Location,
            typeof(Guid).Assembly.Location
        };

        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        locations.Add(Path.Combine(runtimeDir, "System.Runtime.dll"));
        locations.Add(Path.Combine(runtimeDir, "System.Collections.dll"));

        // JasperFx.Events' own references, so a call through IEventStoreOperations binds the way it does in an app
        foreach (var name in typeof(IEvent).Assembly.GetReferencedAssemblies())
        {
            try
            {
                var location = Assembly.Load(name).Location;
                if (!string.IsNullOrEmpty(location)) locations.Add(location);
            }
            catch
            {
                // Not loadable here; the tests do not need it
            }
        }

        return locations.Select(x => (MetadataReference)MetadataReference.CreateFromFile(x)).ToList();
    }

    /// <summary>
    /// Runs the generator over <paramref name="source"/>, optionally referencing a second assembly built from
    /// <paramref name="otherAssembly"/>: as metadata, the way the build sees a project reference, or as source, the
    /// way the IDE does.
    /// </summary>
    private static GeneratorResult Run(string source, string? otherAssembly = null, bool otherAsSource = false)
    {
        var references = References();

        if (otherAssembly != null)
        {
            var other = CSharpCompilation.Create("DomainAssembly", [CSharpSyntaxTree.ParseText(otherAssembly)],
                references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            if (otherAsSource)
            {
                references.Add(other.ToMetadataReference());
            }
            else
            {
                using var stream = new MemoryStream();
                var emitted = other.Emit(stream);
                emitted.Success.ShouldBeTrue(string.Join("\n", emitted.Diagnostics));
                references.Add(MetadataReference.CreateFromImage(stream.ToArray()));
            }
        }

        var compilation = CSharpCompilation.Create("AppAssembly", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new AggregateEvolverGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

        var generated = driver.GetRunResult().GeneratedTrees
            .Where(t => !t.FilePath.EndsWith(GeneratorHarness.MarkerFileName, StringComparison.Ordinal))
            .Where(t => !t.FilePath.EndsWith(GeneratorHarness.CodeHashesFileName, StringComparison.Ordinal))
            .Select(t => t.GetText().ToString())
            .ToArray();

        var errors = output.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToArray();

        return new GeneratorResult(diagnostics, generated, errors);
    }
}
