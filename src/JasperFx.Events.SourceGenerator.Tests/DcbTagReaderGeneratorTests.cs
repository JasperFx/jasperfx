using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;

namespace JasperFx.Events.SourceGenerator.Tests;

/// <summary>
/// jasperfx#1342: the readers for [DcbTag] members, emitted so an event's tags are read without reflection.
/// </summary>
public class DcbTagReaderGeneratorTests
{
    private static (ImmutableArray<Diagnostic> Diagnostics, string? Source, string[] CompileErrors) run(string source)
    {
        var references = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(IEvent).Assembly.Location),
        };

        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        references.Add(MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")));

        var compilation = CSharpCompilation.Create("DcbTagAssembly", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new DcbTagReaderGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

        var generated = driver.GetRunResult().GeneratedTrees
            .SingleOrDefault(t => Path.GetFileName(t.FilePath) == "JasperFxDcbTagReaders.g.cs")?
            .GetText().ToString();

        var errors = output.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToArray();

        return (diagnostics, generated, errors);
    }

    private const string Preamble = """
        using System;
        using JasperFx.Events;

        namespace Test;

        public record StudentId(Guid Value);
        public readonly record struct TermId(Guid Value);
        """;

    [Fact]
    public void an_assembly_with_no_tagged_members_is_still_registered()
    {
        var (diagnostics, source, errors) = run(Preamble + "\npublic record Plain(string Text);");

        diagnostics.ShouldBeEmpty();
        errors.ShouldBeEmpty();
        source.ShouldNotBeNull();
        source.ShouldContain("DcbTagMembers.RegisterAssembly(typeof(JasperFxDcbTagReaders).Assembly)");
        source.ShouldNotContain("DcbTagMembers.Register(");
    }

    [Fact]
    public void a_record_parameter_targeting_its_property_gets_a_reader()
    {
        var (diagnostics, source, errors) = run(Preamble + """

            public record RosterUpdated([property: DcbTag] StudentId Student, [property: DcbTag] TermId? Term, string Note);
            """);

        diagnostics.ShouldBeEmpty();
        errors.ShouldBeEmpty();
        source.ShouldNotBeNull();
        source.ShouldContain("DcbTagMembers.Register(typeof(global::Test.RosterUpdated),");
        source.ShouldContain(
            "new global::JasperFx.Events.Tags.DcbTagMember(typeof(global::Test.RosterUpdated), \"Student\", typeof(global::Test.StudentId), e => ((global::Test.RosterUpdated)e).Student),");

        // A Nullable<T> member is tagged by T
        source.ShouldContain("\"Term\", typeof(global::Test.TermId), e => ((global::Test.RosterUpdated)e).Term));");
    }

    [Fact]
    public void properties_and_fields_of_a_class_get_readers()
    {
        var (diagnostics, source, errors) = run(Preamble + """

            public class Flagged
            {
                [DcbTag] public StudentId? Student { get; init; }
                [DcbTag] internal StudentId? Mentor;
                [DcbTag] protected internal TermId Term;
            }
            """);

        diagnostics.ShouldBeEmpty();
        errors.ShouldBeEmpty();
        source.ShouldNotBeNull();
        source.ShouldContain("\"Student\", typeof(global::Test.StudentId)");
        source.ShouldContain("\"Mentor\", typeof(global::Test.StudentId)");
        source.ShouldContain("\"Term\", typeof(global::Test.TermId)");
    }

    [Fact]
    public void a_nested_type_the_assembly_can_reach_gets_a_reader()
    {
        var (_, source, errors) = run(Preamble + """

            public static class Outer
            {
                internal record Inner([property: DcbTag] StudentId Student);
            }
            """);

        errors.ShouldBeEmpty();
        source.ShouldNotBeNull();
        source.ShouldContain("typeof(global::Test.Outer.Inner)");
    }

    [Fact]
    public void types_the_generator_cannot_name_are_left_to_reflection()
    {
        var (diagnostics, source, errors) = run(Preamble + """

            public record Wrapped<T>([property: DcbTag] StudentId Student, T Payload);

            public class Outer
            {
                private record Hidden([property: DcbTag] StudentId Student);
            }
            """);

        diagnostics.ShouldBeEmpty();
        errors.ShouldBeEmpty();
        source.ShouldNotBeNull();
        source.ShouldNotContain("Wrapped");
        source.ShouldNotContain("Hidden");
    }

    [Theory]
    [InlineData("[DcbTag] public static StudentId? Shared { get; set; }", "is static")]
    [InlineData("[DcbTag] private StudentId? Secret { get; set; }", "is not public or internal")]
    [InlineData("[DcbTag] protected StudentId? Inherited { get; set; }", "is not public or internal")]
    [InlineData("[DcbTag] public StudentId? Hidden { private get; set; }", "is not public or internal")]
    [InlineData("[DcbTag] public StudentId WriteOnly { set { } }", "has no getter")]
    [InlineData("[DcbTag] private StudentId? _field;", "is not public or internal")]
    public void an_unreadable_member_is_JFXEVT019(string member, string problem)
    {
        var (diagnostics, source, _) = run(Preamble + $$"""

            public class Broken
            {
                {{member}}
            }
            """);

        var diagnostic = diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("JFXEVT019");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.GetMessage().ShouldContain(problem);

        source.ShouldNotBeNull();
        source.ShouldNotContain("Broken");
    }

    [Fact]
    public void a_member_of_a_type_the_assembly_cannot_name_is_JFXEVT019()
    {
        var (diagnostics, _, _) = run(Preamble + """

            public class Holder
            {
                private record SecretId(Guid Value);

                [DcbTag] public object? Tag => null;
                [DcbTag] internal SecretId? Secret => null;
            }
            """);

        diagnostics.ShouldHaveSingleItem().GetMessage().ShouldContain("has a type this assembly cannot name");
    }

    [Fact]
    public void an_attribute_of_another_namespace_named_DcbTag_is_ignored()
    {
        var (diagnostics, source, errors) = run(Preamble + """

            [AttributeUsage(AttributeTargets.Property)]
            public sealed class DcbTagAttribute : Attribute;

            public record Lookalike([property: Test.DcbTag] StudentId Student);
            """);

        diagnostics.ShouldBeEmpty();
        errors.ShouldBeEmpty();
        source.ShouldNotBeNull();
        source.ShouldNotContain("Lookalike");
    }

    [Fact]
    public void a_partial_type_is_registered_once_with_every_member()
    {
        var (diagnostics, source, errors) = run(Preamble + """

            public partial class Split
            {
                [DcbTag] public StudentId? First { get; set; }
            }

            public partial class Split
            {
                [DcbTag] public TermId Second { get; set; }
            }
            """);

        diagnostics.ShouldBeEmpty();
        errors.ShouldBeEmpty();
        source.ShouldNotBeNull();
        source.Split("DcbTagMembers.Register(typeof(global::Test.Split)").Length.ShouldBe(2);
        source.ShouldContain("\"First\"");
        source.ShouldContain("\"Second\"");
    }
}
