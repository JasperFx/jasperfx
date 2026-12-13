using Microsoft.CodeAnalysis;
using Shouldly;

namespace JasperFx.Events.SourceGenerator.Tests;

/// <summary>
/// jasperfx#1404: a value-type aggregate (<c>struct</c> / <c>record struct</c>) with conventional
/// <c>Create</c> / <c>Apply</c> methods got an evolver that broke the consumer's build with CS0535. The
/// emitter writes <c>T? Evolve(T? snapshot, ...)</c>, which for a value type is <c>Nullable&lt;T&gt;</c>
/// and doesn't match <c>IGeneratedSyncEvolver&lt;TDoc, TId&gt;</c>, and its body tests
/// <c>snapshot == null</c>.
///
/// <para>Value-type aggregates aren't supported by Marten, Polecat or Fisher anyway (wolverine#6490):
/// <c>StartStream&lt;T&gt;</c>, <c>AggregateStreamAsync&lt;T&gt;</c>, <c>FetchForWriting&lt;T&gt;</c> and
/// <c>FetchLatest&lt;T&gt;</c> are all <c>where T : class</c>. So the generator emits nothing for one and
/// reports JFXEVT020 instead, as an error, where the type is used as an aggregate.</para>
/// </summary>
public class ValueTypeAggregateDiagnosticTests
{
    private const string ValueTypeAggregate = "JFXEVT020";

    private const string Usings = @"
using System;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
";

    private const string Events = @"
public record ProbeOpened(decimal Amount);
public record ProbeDeposited(decimal Amount);
";

    private const string SnapshotApi = @"
namespace Marten.Events.Projections
{
    public class ProjectionOptions
    {
        public void Snapshot<T>() where T : notnull { }
    }
}
";

    private const string ProjectionBase = @"
public abstract class SingleStreamProjection<TDoc, TId> : JasperFxSingleStreamProjectionBase<TDoc, TId, object, object>
    where TDoc : notnull where TId : notnull
{
    protected SingleStreamProjection() : base(AggregationScope.SingleStream) { }
}
";

    private const string Registration = @"
public class Registration
{
    public void Register(Marten.Events.Projections.ProjectionOptions opts) => opts.Snapshot<ProbeAccount>();
}
";

    private const string RecordStructAggregate = @"
public record struct ProbeAccount(Guid Id, decimal Balance)
{
    public static ProbeAccount Create(ProbeOpened e) => new(Guid.Empty, e.Amount);
    public ProbeAccount Apply(ProbeDeposited e) => this with { Balance = Balance + e.Amount };
}
";

    private const string StructAggregate = @"
public struct ProbeAccount
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }

    public static ProbeAccount Create(ProbeOpened e) => new ProbeAccount { Balance = e.Amount };
    public ProbeAccount Apply(ProbeDeposited e) => new ProbeAccount { Id = Id, Balance = Balance + e.Amount };
}
";

    public static TheoryData<string, string> Aggregates() => new()
    {
        { "record struct", RecordStructAggregate },
        { "struct", StructAggregate }
    };

    [Theory]
    [MemberData(nameof(Aggregates))]
    public void a_value_type_aggregate_registered_with_snapshot_is_reported_at_the_call_site(string kind,
        string aggregate)
    {
        var source = Usings + SnapshotApi + @"
namespace Test;
" + Events + aggregate + Registration;

        var (diagnostics, generatedSources) = GeneratorHarness.Run(source);

        generatedSources.ShouldBeEmpty($"no evolver is emitted for a {kind} aggregate");

        var error = diagnostics.Where(d => d.Id == ValueTypeAggregate).ShouldHaveSingleItem();
        error.Severity.ShouldBe(DiagnosticSeverity.Error);
        error.GetMessage().ShouldContain("'ProbeAccount' is a value type");
        error.GetMessage().ShouldContain("must be reference types (class or record)");
        lineOf(error).ShouldContain("opts.Snapshot<ProbeAccount>()");

        GeneratorHarness.GeneratedCodeErrors(source).ShouldBeEmpty();
    }

    [Fact]
    public void a_record_struct_with_conventional_methods_is_reported_at_its_declaration_when_nothing_registers_it()
    {
        // Pipeline 1 analyzes a record declaration on its own, registration or not, and used to emit the
        // same uncompilable evolver from the declaration alone.
        var source = Usings + @"
namespace Test;
" + Events + RecordStructAggregate;

        var (diagnostics, generatedSources) = GeneratorHarness.Run(source);

        generatedSources.ShouldBeEmpty();

        var error = diagnostics.Where(d => d.Id == ValueTypeAggregate).ShouldHaveSingleItem();
        error.Severity.ShouldBe(DiagnosticSeverity.Error);
        lineOf(error).ShouldContain("public record struct ProbeAccount");

        GeneratorHarness.GeneratedCodeErrors(source).ShouldBeEmpty();
    }

    [Fact]
    public void a_value_type_aggregate_with_an_evolve_method_is_reported()
    {
        var source = Usings + SnapshotApi + @"
namespace Test;
" + Events + @"
public struct ProbeAccount
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }

    public ProbeAccount Evolve(IEvent e) => e.Data switch
    {
        ProbeOpened opened => new ProbeAccount { Id = e.StreamId, Balance = opened.Amount },
        ProbeDeposited deposited => new ProbeAccount { Id = Id, Balance = Balance + deposited.Amount },
        _ => this
    };
}
" + Registration;

        var (diagnostics, generatedSources) = GeneratorHarness.Run(source);

        generatedSources.ShouldBeEmpty();
        diagnostics.Where(d => d.Id == ValueTypeAggregate).ShouldHaveSingleItem()
            .Severity.ShouldBe(DiagnosticSeverity.Error);
        GeneratorHarness.GeneratedCodeErrors(source).ShouldBeEmpty();
    }

    [Fact]
    public void a_value_type_aggregate_named_by_an_aggregate_parameter_is_reported_at_the_parameter()
    {
        var source = Usings + @"
namespace Test;

public class WriteAggregateAttribute : Attribute, IRefersToAggregate;
" + Events + StructAggregate + @"
public record Deposit(Guid AccountId, decimal Amount);

public static class DepositHandler
{
    public static ProbeDeposited Handle(Deposit command, [WriteAggregate] ProbeAccount account)
        => new(command.Amount);
}
";

        var (diagnostics, generatedSources) = GeneratorHarness.Run(source);

        generatedSources.ShouldBeEmpty();

        var error = diagnostics.Where(d => d.Id == ValueTypeAggregate).ShouldHaveSingleItem();
        lineOf(error).ShouldContain("[WriteAggregate] ProbeAccount account");

        GeneratorHarness.GeneratedCodeErrors(source).ShouldBeEmpty();
    }

    [Fact]
    public void a_projection_over_a_value_type_aggregate_is_reported_at_the_projection()
    {
        var source = Usings + @"
namespace Test;
" + Events + ProjectionBase + @"
public struct ProbeAccount
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }
}

public class ProbeAccountProjection : SingleStreamProjection<ProbeAccount, Guid>
{
    public ProbeAccount Create(ProbeOpened e) => new ProbeAccount { Balance = e.Amount };
    public ProbeAccount Apply(ProbeAccount account, ProbeDeposited e)
        => new ProbeAccount { Id = account.Id, Balance = account.Balance + e.Amount };
}
";

        var (diagnostics, generatedSources) = GeneratorHarness.Run(source);

        generatedSources.ShouldBeEmpty();

        var error = diagnostics.Where(d => d.Id == ValueTypeAggregate).ShouldHaveSingleItem();
        error.GetMessage().ShouldContain("'ProbeAccount' is a value type");
        lineOf(error).ShouldContain("class ProbeAccountProjection");

        GeneratorHarness.GeneratedCodeErrors(source).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("record")]
    [InlineData("record class")]
    [InlineData("class")]
    public void a_reference_type_aggregate_still_gets_its_evolver(string kind)
    {
        var source = Usings + SnapshotApi + @"
namespace Test;
" + Events + @"
public " + kind + @" ProbeAccount
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }

    public static ProbeAccount Create(ProbeOpened e) => new ProbeAccount { Balance = e.Amount };
    public void Apply(ProbeDeposited e) => Balance += e.Amount;
}
" + Registration;

        var (diagnostics, generatedSources) = GeneratorHarness.Run(source);

        diagnostics.ShouldNotContain(d => d.Id == ValueTypeAggregate);
        generatedSources.ShouldHaveSingleItem()
            .ShouldContain("IGeneratedSyncEvolver<global::Test.ProbeAccount, global::System.Guid>");

        GeneratorHarness.GeneratedCodeErrors(source).ShouldBeEmpty();
    }

    private static string lineOf(Diagnostic diagnostic)
    {
        var line = diagnostic.Location.GetLineSpan().StartLinePosition.Line;
        return diagnostic.Location.SourceTree!.GetText().Lines[line].ToString();
    }
}
