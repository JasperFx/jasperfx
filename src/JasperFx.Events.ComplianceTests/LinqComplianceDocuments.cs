// See ComplianceDocuments.cs: these compile inside the consumer, and the stores' LINQ parsers read nullable-reference
// annotations, so the annotations have to be on regardless of the consumer's own setting.
#nullable enable

using System;
using System.Collections.Generic;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// The colours <see cref="ComplianceLinqTarget.Color" /> takes. Stored however the store stores enums by default; the
/// LINQ facts only compare for equality and membership, which every storage answers the same way.
/// </summary>
public enum ComplianceLinqColor
{
    Red,
    Green,
    Blue,
    Yellow
}

/// <summary>
/// The document the shared LINQ suites query (jasperfx#1473): one member of each kind the three stores' own LINQ tests
/// keep in step — Marten's <c>Target</c>, Polecat's <c>LinqTarget</c> and Fisher's per-file documents.
/// </summary>
/// <remarks>
/// A suite seeds only the members it queries and leaves the rest at their defaults. Collections are initialised so a
/// document read back never has a null collection unless a fact sets one on purpose.
/// </remarks>
public class ComplianceLinqTarget
{
    public Guid Id { get; set; }

    public string String { get; set; } = string.Empty;

    public string OtherString { get; set; } = string.Empty;

    public string? NullableString { get; set; }

    public string Category { get; set; } = string.Empty;

    public int Number { get; set; }

    public int AnotherNumber { get; set; }

    public long Long { get; set; }

    public double Double { get; set; }

    public decimal Decimal { get; set; }

    public float Float { get; set; }

    public bool Flag { get; set; }

    public ComplianceLinqColor Color { get; set; }

    public int? NullableNumber { get; set; }

    public bool? NullableFlag { get; set; }

    public decimal? NullableDecimal { get; set; }

    public DateTime? NullableDate { get; set; }

    public DateTime Date { get; set; }

    public DateTimeOffset DateOffset { get; set; }

    public DateOnly Day { get; set; }

    public TimeOnly Time { get; set; }

    public TimeSpan Duration { get; set; }

    public Guid OtherGuid { get; set; }

    public ComplianceLinqInner? Inner { get; set; }

    public List<ComplianceLinqChild> Children { get; set; } = new();

    public int[] NumberArray { get; set; } = [];

    public List<int> NumberList { get; set; } = new();

    public List<string> Tags { get; set; } = new();

    public int[][] Grid { get; set; } = [];
}

/// <summary>
/// A nested object on <see cref="ComplianceLinqTarget" />, for member paths below the document's top level.
/// </summary>
public class ComplianceLinqInner
{
    public int Number { get; set; }

    public long Long { get; set; }

    public string String { get; set; } = string.Empty;

    public string City { get; set; } = string.Empty;

    public ComplianceLinqInner? Inner { get; set; }
}

/// <summary>
/// An element of <see cref="ComplianceLinqTarget.Children" />.
/// </summary>
public class ComplianceLinqChild
{
    public string Name { get; set; } = string.Empty;

    public int Number { get; set; }

    public double Double { get; set; }

    public string? String { get; set; }

    public bool Active { get; set; }

    public List<string> Tags { get; set; } = new();

    public List<ComplianceLinqGrandchild> Grandchildren { get; set; } = new();
}

/// <summary>
/// An element of <see cref="ComplianceLinqChild.Grandchildren" />, for collection predicates two levels down.
/// </summary>
public class ComplianceLinqGrandchild
{
    public string Name { get; set; } = string.Empty;
}

/// <summary>
/// The outer side of the join facts.
/// </summary>
public class ComplianceLinqCustomer
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string City { get; set; } = string.Empty;
}

/// <summary>
/// The inner side of the join facts, pointing at a <see cref="ComplianceLinqCustomer" />.
/// </summary>
public class ComplianceLinqOrder
{
    public Guid Id { get; set; }

    public Guid CustomerId { get; set; }

    public decimal Amount { get; set; }

    public string Status { get; set; } = string.Empty;
}

/// <summary>
/// A document that joins to itself through <see cref="ParentId" /> (marten#6318).
/// </summary>
public class ComplianceLinqItem
{
    public Guid Id { get; set; }

    public string Code { get; set; } = string.Empty;

    public Guid? ParentId { get; set; }
}

/// <summary>
/// The shades <see cref="ComplianceIndexedDocument.Shades" /> holds: an enum element type for the indexing facts.
/// </summary>
public enum ComplianceIndexedShade
{
    Pale,
    Mid,
    Deep
}

/// <summary>
/// The document the array-indexing facts of <see cref="LinqChildCollectionCompliance{TFixture}" /> query (jasperfx#1523):
/// one member of each shape the three stores' own indexing tests read through an index (Marten's
/// <c>Bug_5949_indexing_document_arrays.IndexedArrayDoc</c>, Polecat's <c>CalcIndexedDoc</c>, Fisher's
/// <c>IndexedArrayDoc</c>), arrays and lists of each element type, jagged and nested collections, three levels deep,
/// and arrays and lists of child documents.
/// </summary>
public class ComplianceIndexedDocument
{
    public Guid Id { get; set; }

    public int Number { get; set; }

    public string Category { get; set; } = string.Empty;

    public int[] Values { get; set; } = [];

    public List<int> List { get; set; } = new();

    public string[] Names { get; set; } = [];

    public List<string> NameList { get; set; } = new();

    public bool[] Flags { get; set; } = [];

    public double[] Ratios { get; set; } = [];

    public ComplianceIndexedShade[] Shades { get; set; } = [];

    public DateTimeOffset[] Stamps { get; set; } = [];

    public Guid[] Keys { get; set; } = [];

    public int[][] Grid { get; set; } = [];

    public List<List<int>> Nested { get; set; } = new();

    public string[][] Words { get; set; } = [];

    public int[][][] Cube { get; set; } = [];

    public ComplianceIndexedChild[] Children { get; set; } = [];

    public List<ComplianceIndexedChild> ChildList { get; set; } = new();

    public ComplianceIndexedChild[][] ChildGrid { get; set; } = [];
}

/// <summary>
/// An element of the child collections of <see cref="ComplianceIndexedDocument" />. A record, so a child selected whole
/// compares by value with the LINQ to Objects oracle.
/// </summary>
public record ComplianceIndexedChild
{
    public string Name { get; set; } = string.Empty;

    public int Score { get; set; }

    public int[] Marks { get; set; } = [];

    public virtual bool Equals(ComplianceIndexedChild? other)
        => other is not null && Name == other.Name && Score == other.Score && Marks.AsSpan().SequenceEqual(other.Marks);

    public override int GetHashCode() => HashCode.Combine(Name, Score, Marks.Length);
}

/// <summary>
/// The record the indexing facts select into, as Marten's and Polecat's <c>IndexedProjection</c> did.
/// </summary>
public record ComplianceIndexedProjection(int Number, int Cell, string Word);
