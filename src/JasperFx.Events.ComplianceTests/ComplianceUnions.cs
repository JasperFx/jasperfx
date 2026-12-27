#if NET11_0_OR_GREATER
using System;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1529: the union types of the union facts in LinqWhereCompliance, PatchingCompliance and EventAppendCompliance.
//
// .NET 11 only: UnionAttribute and IUnion are new in .NET 11, so on net10.0 this file is empty and the facts that use
// it are compiled out. Every union here is hand-written, a [Union] struct implementing IUnion with one public
// constructor per case, rather than declared with the C# 15 `union` keyword: these sources compile in each store's test
// assembly at the package's C# 13 floor, where the keyword does not parse. JasperFx.Events.UnionTypes, the aggregate
// source generator and System.Text.Json treat a hand-written union exactly like a keyword one (EventTests/Unions).
//
// C# refuses a union pattern inside an expression tree, and C# 13 has no union patterns at all, so every query and every
// fold reaches the case through the union's Value.

#region Document unions

/// <summary>An object case of <see cref="ComplianceTender" />.</summary>
public record ComplianceUnionCard(string Last4, DateTimeOffset Expires);

/// <summary>
/// One object case and two primitive cases of different JSON kinds, so System.Text.Json can read every row back (the
/// stores' <c>Tender</c> / <c>UnionPayment</c> + <c>UnionCode</c>).
/// </summary>
[Union]
public readonly struct ComplianceTender : IUnion
{
    public ComplianceTender(ComplianceUnionCard value) => Value = value;
    public ComplianceTender(int value) => Value = value;
    public ComplianceTender(string value) => Value = value;

    public object? Value { get; }
}

/// <summary>A document with a union member and a nullable union member.</summary>
public class ComplianceUnionTill
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public ComplianceTender Tender { get; set; }
    public ComplianceTender? Maybe { get; set; }
}

public record ComplianceUnionDeposited(decimal Amount);

public record ComplianceUnionWithdrawn(decimal Amount, int Code);

/// <summary>
/// Two object cases where one's shape contains the other's: <c>Amount</c> is in both, and only the absence of
/// <c>Code</c> tells a deposit row from a withdrawal. System.Text.Json writes it and cannot read it back (its structural
/// classifier refuses a case another case shadows), so the facts over it only ever select other members.
/// </summary>
[Union]
public readonly struct ComplianceMovement : IUnion
{
    public ComplianceMovement(ComplianceUnionDeposited value) => Value = value;
    public ComplianceMovement(ComplianceUnionWithdrawn value) => Value = value;

    public object? Value { get; }
}

public class ComplianceUnionAccount
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public ComplianceMovement Last { get; set; }
}

/// <summary>Two primitive cases written as one JSON kind (a number), which no type test can tell apart.</summary>
[Union]
public readonly struct ComplianceWidth : IUnion
{
    public ComplianceWidth(int value) => Value = value;
    public ComplianceWidth(long value) => Value = value;

    public object? Value { get; }
}

/// <summary>Only ever queried, never stored: the refusals.</summary>
public class ComplianceUnionOddity
{
    public Guid Id { get; set; }
    public ComplianceWidth Size { get; set; }
}

/// <summary>
/// The card case as version 2 of an application writes it: <c>ExpiryYear</c> was added. A value type on purpose, so it
/// is always written and would have been required of a card row (marten#6329, polecat#1235).
/// </summary>
public record ComplianceEvolvingCard(string Last4, int ExpiryYear);

public record ComplianceEvolvingCash(decimal Amount);

[Union]
[JsonUnion(TypeClassifier = typeof(JsonUnionTypeStructuralClassifier))]
public readonly struct ComplianceEvolvingPayment : IUnion
{
    public ComplianceEvolvingPayment(ComplianceEvolvingCard value) => Value = value;
    public ComplianceEvolvingPayment(ComplianceEvolvingCash value) => Value = value;

    public object? Value { get; }
}

public class ComplianceEvolvingInvoice
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public ComplianceEvolvingPayment Payment { get; set; }
}

#endregion

#region Event unions

public record ComplianceUnionLedgerOpened(string Owner);

public record ComplianceUnionFundsDeposited(decimal Amount);

public record ComplianceUnionFundsWithdrawn(decimal Amount, string Reason);

[Union]
public readonly struct ComplianceUnionLedgerEvent : IUnion
{
    public ComplianceUnionLedgerEvent(ComplianceUnionFundsDeposited value) => Value = value;
    public ComplianceUnionLedgerEvent(ComplianceUnionFundsWithdrawn value) => Value = value;

    public object? Value { get; }
}

/// <summary>An aggregate folding the union through one <c>Apply</c>, which the source generator splits per case.</summary>
public partial class ComplianceUnionLedger
{
    public Guid Id { get; set; }
    public string Owner { get; set; } = string.Empty;
    public decimal Balance { get; set; }
    public int Movements { get; set; }

    public static ComplianceUnionLedger Create(ComplianceUnionLedgerOpened opened) => new() { Owner = opened.Owner };

    public void Apply(ComplianceUnionLedgerEvent movement)
    {
        Movements++;
        if (movement.Value is ComplianceUnionFundsDeposited deposited) Balance += deposited.Amount;
        if (movement.Value is ComplianceUnionFundsWithdrawn withdrawn) Balance -= withdrawn.Amount;
    }
}

#endregion
#endif
