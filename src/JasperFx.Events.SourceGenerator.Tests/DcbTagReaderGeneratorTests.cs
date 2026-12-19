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
    private static List<MetadataReference> baseReferences()
    {
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(IEvent).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll"))
        ];
    }

    private static (Compilation Output, GeneratorDriver Driver, ImmutableArray<Diagnostic> Diagnostics) generate(
        string assemblyName, string source, IEnumerable<MetadataReference> references)
    {
        var compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new DcbTagReaderGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        return (output, driver, diagnostics);
    }

    private static (ImmutableArray<Diagnostic> Diagnostics, string? Source, string[] CompileErrors) run(string source)
    {
        var (output, driver, diagnostics) = generate("DcbTagAssembly", source, baseReferences());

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
        source.ShouldContain("DcbTagMembers.RegisterAssembly(typeof(JasperFxDcbTagReaders_DcbTagAssembly).Assembly)");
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

    [Theory]
    [InlineData("Events.Domain", "JasperFxDcbTagReaders_Events_Domain")]
    [InlineData("My-App.Tests v2", "JasperFxDcbTagReaders_My_App_Tests_v2")]
    [InlineData("Plain", "JasperFxDcbTagReaders_Plain")]
    public void the_generated_class_is_named_after_the_assembly(string assemblyName, string expected)
    {
        var (output, driver, diagnostics) = generate(assemblyName, Preamble + "\npublic record Plain(string Text);", baseReferences());

        diagnostics.ShouldBeEmpty();
        output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

        var source = driver.GetRunResult().GeneratedTrees.Single().GetText().ToString();
        source.ShouldContain($"internal static class {expected}");
        source.ShouldContain($"RegisterAssembly(typeof({expected}).Assembly)");
    }

    private const string DomainSource = """
        using System;
        using JasperFx.Events;

        [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Events.Domain.Tests")]

        namespace Domain;

        public record StudentId(Guid Value);

        public record StudentEnrolled([property: DcbTag] StudentId Student);
        internal record StudentWithdrawn([property: DcbTag] StudentId Student);
        """;

    private const string UntaggedDomainSource = """
        using System;

        [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Events.Domain.Tests")]

        namespace Domain;

        public record StudentId(Guid Value);

        public record StudentEnrolled(StudentId Student);
        internal record StudentWithdrawn(StudentId Student);
        """;

    private const string TestsSource = """
        using System;
        using JasperFx.Events;

        namespace Domain.Tests;

        public record CourseId(Guid Value);

        // Reaches the domain assembly's internals, which is what imports its generated class
        internal record StudentTransferred([property: DcbTag] global::Domain.StudentId Student, [property: DcbTag] CourseId Course)
        {
            public static object Withdrawn(global::Domain.StudentId student) => new global::Domain.StudentWithdrawn(student);
        }
        """;

    private const string UntaggedTestsSource = """
        using System;

        namespace Domain.Tests;

        internal static class Probe
        {
            public static object Withdrawn(global::Domain.StudentId student) => new global::Domain.StudentWithdrawn(student);
        }
        """;

    // jasperfx#1348: a test assembly that sees an application assembly's internals imports that assembly's generated
    // class. Both used to be JasperFx.Generated.JasperFxDcbTagReaders, which is CS0436 -- an error under
    // TreatWarningsAsErrors.
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void an_assembly_seeing_anothers_internals_compiles_without_CS0436(bool domainTagged, bool testsTagged)
    {
        var (domain, domainDriver, domainDiagnostics) =
            generate("Events.Domain", domainTagged ? DomainSource : UntaggedDomainSource, baseReferences());

        domainDiagnostics.ShouldBeEmpty();
        domainDriver.GetRunResult().GeneratedTrees.ShouldContain(t => t.GetText(default).ToString()
            .Contains("internal static class JasperFxDcbTagReaders_Events_Domain"));

        using var image = new MemoryStream();
        var emitted = domain.Emit(image);
        emitted.Success.ShouldBeTrue(string.Join(System.Environment.NewLine, emitted.Diagnostics));

        var references = baseReferences();
        references.Add(MetadataReference.CreateFromImage(image.ToArray()));

        var (tests, testsDriver, testsDiagnostics) =
            generate("Events.Domain.Tests", testsTagged ? TestsSource : UntaggedTestsSource, references);

        testsDiagnostics.ShouldBeEmpty();
        var testsGenerated = testsDriver.GetRunResult().GeneratedTrees
            .Single(t => Path.GetFileName(t.FilePath) == "JasperFxDcbTagReaders.g.cs").GetText().ToString();
        testsGenerated.ShouldContain("internal static class JasperFxDcbTagReaders_Events_Domain_Tests");
        testsGenerated.ShouldContain("RegisterAssembly(typeof(JasperFxDcbTagReaders_Events_Domain_Tests).Assembly)");

        if (testsTagged)
        {
            testsGenerated.ShouldContain("DcbTagMembers.Register(typeof(global::Domain.Tests.StudentTransferred),");
        }
        else
        {
            testsGenerated.ShouldNotContain("DcbTagMembers.Register(");
        }

        // Neither the collision itself nor anything else that would fail a warnings-as-errors build
        var problems = tests.GetDiagnostics()
            .Where(d => d.Id == "CS0436" || d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToArray();
        problems.ShouldBeEmpty();

        using var testsImage = new MemoryStream();
        var testsEmitted = tests.Emit(testsImage);
        testsEmitted.Success.ShouldBeTrue(string.Join(System.Environment.NewLine, testsEmitted.Diagnostics));
    }

    // jasperfx#1451: each wrapper tag type of a [DcbTag] member is recorded once, with its value type and reader, so
    // AutoDiscoverTagTypes can register it without reflection

    [Fact]
    public void each_wrapper_tag_type_is_catalogued_once()
    {
        var (diagnostics, source, errors) = run(Preamble + """

            public readonly record struct StayDay(DateOnly Value);
            public sealed class RoomNumber
            {
                public RoomNumber(int value) => Value = value;
                public int Value { get; }
            }

            public record RosterUpdated([property: DcbTag] StudentId Student, [property: DcbTag] TermId? Term, string Note);
            public record StudentMoved([property: DcbTag] StudentId Student, [property: DcbTag] RoomNumber Room, [property: DcbTag] StayDay Day);
            """);

        diagnostics.ShouldBeEmpty();
        errors.ShouldBeEmpty();
        source.ShouldNotBeNull();

        source.ShouldContain("DcbTagMembers.RegisterTagType<global::Test.StudentId, global::System.Guid>(static x => x.Value);");
        source.ShouldContain("DcbTagMembers.RegisterTagType<global::Test.TermId, global::System.Guid>(static x => x.Value);");
        source.ShouldContain("DcbTagMembers.RegisterTagType<global::Test.RoomNumber, int>(static x => x.Value);");
        source.ShouldContain("DcbTagMembers.RegisterTagType<global::Test.StayDay, global::System.DateOnly>(static x => x.Value);");

        // StudentId tags two event types, and is recorded once
        source.Split("RegisterTagType<global::Test.StudentId,").Length.ShouldBe(2);
    }

    [Fact]
    public void a_raw_value_or_a_type_that_is_not_a_wrapper_is_not_catalogued()
    {
        var (diagnostics, source, errors) = run(Preamble + """

            public record Address(string City, string Street);
            public record Tagged([property: DcbTag] Guid Raw, [property: DcbTag] string Name, [property: DcbTag] Address Where);
            """);

        diagnostics.ShouldBeEmpty();
        errors.ShouldBeEmpty();
        source.ShouldNotBeNull();
        source.ShouldContain("DcbTagMembers.Register(typeof(global::Test.Tagged),");
        source.ShouldNotContain("RegisterTagType<");
    }

    [Fact]
    public void a_wrapper_around_a_value_a_tag_cannot_hold_is_JFXEVT021()
    {
        var (diagnostics, source, errors) = run(Preamble + """

            public readonly record struct Price(decimal Value);
            public record Priced([property: DcbTag] StudentId Student, [property: DcbTag] Price Amount);
            """);

        var diagnostic = diagnostics.ShouldHaveSingleItem();
        diagnostic.Id.ShouldBe("JFXEVT021");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Warning);
        diagnostic.GetMessage().ShouldContain("Test.Price");
        diagnostic.GetMessage().ShouldContain("decimal");

        errors.ShouldBeEmpty();
        source.ShouldNotBeNull();

        // The reader is still emitted, and the runtime refuses the tag type as before
        source.ShouldContain("\"Amount\", typeof(global::Test.Price)");
        source.ShouldNotContain("RegisterTagType<global::Test.Price,");
        source.ShouldContain("RegisterTagType<global::Test.StudentId, global::System.Guid>");
    }
}
