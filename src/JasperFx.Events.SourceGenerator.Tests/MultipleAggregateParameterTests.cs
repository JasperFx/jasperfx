using Shouldly;

namespace JasperFx.Events.SourceGenerator.Tests;

/// <summary>
/// jasperfx#1423: the <c>IRefersToAggregate</c> pipeline returned on the first marked parameter, so a
/// second aggregate parameter on the same handler was never analysed: it got no evolver, and a value-type
/// aggregate there was never reported. Every parameter is analysed now.
/// </summary>
public class MultipleAggregateParameterTests
{
    private const string Prelude = @"
using System;
using JasperFx.Events;
using JasperFx.Events.Aggregation;

namespace Test;

public class WriteAggregateAttribute : Attribute, IRefersToAggregate;
public class ReadAggregateAttribute : Attribute, IRefersToAggregate;

public record AccountOpened(decimal Amount);
public record AccountDebited(decimal Amount);
public record LedgerOpened(string Name);
public record LedgerCredited(decimal Amount);

// The aggregates inherit their conventional methods, so no declaration of Account or Ledger has an Apply
// or Create of its own and the declaration pipeline never sees them: only their aggregate parameters do.
public abstract class AccountBase
{
    public decimal Balance { get; set; }
    public void Apply(AccountOpened e) => Balance = e.Amount;
    public void Apply(AccountDebited e) => Balance -= e.Amount;
}

public class Account : AccountBase
{
    public Guid Id { get; set; }
}

public abstract class LedgerBase
{
    public decimal Total { get; set; }
    public void Apply(LedgerOpened e) => Total = 0;
    public void Apply(LedgerCredited e) => Total += e.Amount;
}

public class Ledger : LedgerBase
{
    public Guid Id { get; set; }
}

public record Transfer(Guid AccountId, Guid LedgerId, decimal Amount);
";

    [Fact]
    public void every_aggregate_parameter_on_a_handler_gets_an_evolver()
    {
        var source = Prelude + @"
public static class TransferHandler
{
    public static AccountDebited Handle(Transfer command, [WriteAggregate] Account account, [ReadAggregate] Ledger ledger)
        => new(command.Amount);
}
";

        var (diagnostics, generatedSources) = GeneratorHarness.Run(source);

        diagnostics.Where(d => d.Id == "CS8785").ShouldBeEmpty();

        var allGenerated = string.Join("\n", generatedSources);
        allGenerated.ShouldContain("IGeneratedSyncEvolver<global::Test.Account, global::System.Guid>");
        allGenerated.ShouldContain("IGeneratedSyncEvolver<global::Test.Ledger, global::System.Guid>");

        GeneratorHarness.GeneratedCodeErrors(source).ShouldBeEmpty();
    }

    [Fact]
    public void the_same_aggregate_on_two_parameters_emits_one_evolver()
    {
        var source = Prelude + @"
public record Merge(Guid FromId, Guid ToId);

public static class MergeHandler
{
    public static AccountDebited Handle(Merge command, [WriteAggregate] Account from, [WriteAggregate] Account to)
        => new(from.Balance);
}
";

        var (diagnostics, generatedSources) = GeneratorHarness.Run(source);

        diagnostics.Where(d => d.Id == "CS8785").ShouldBeEmpty();
        generatedSources.Count(x => x.Contains("class AccountEvolver")).ShouldBe(1);

        GeneratorHarness.GeneratedCodeErrors(source).ShouldBeEmpty();
    }

    [Fact]
    public void a_value_type_aggregate_on_the_second_parameter_is_still_reported()
    {
        var source = Prelude + @"
public record ProbeOpened(decimal Amount);

public struct Probe
{
    public Guid Id { get; set; }
    public static Probe Create(ProbeOpened e) => new Probe();
}

public static class ProbeHandler
{
    public static AccountDebited Handle(Transfer command, [WriteAggregate] Account account, [ReadAggregate] Probe probe)
        => new(command.Amount);
}
";

        var (diagnostics, generatedSources) = GeneratorHarness.Run(source);

        // The first parameter's aggregate still gets its evolver...
        string.Join("\n", generatedSources)
            .ShouldContain("IGeneratedSyncEvolver<global::Test.Account, global::System.Guid>");

        // ...and the second parameter, which used to be skipped, is reported (JFXEVT020, jasperfx#1404)
        diagnostics.Where(d => d.Id == "JFXEVT020").ShouldHaveSingleItem();
    }
}
