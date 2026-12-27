#nullable enable

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// Where a store sorts the rows whose ordering key it reads as missing, such as an index past the end of an array.
/// </summary>
public enum ComplianceMissingValueOrder
{
    /// <summary>The fixture has not said, so the fact that depends on it skips.</summary>
    Unstated,

    /// <summary>Missing values sort before every value in ascending order (SQLite and SQL Server read them as NULL).</summary>
    First,

    /// <summary>Missing values sort after every value in ascending order (PostgreSQL's default for NULL).</summary>
    Last
}

// jasperfx#1523: the array-indexing seams of LinqChildCollectionCompliance, in a file of their own so the workstreams
// adding facts in parallel do not edit one member list.
public abstract partial class DocumentStorageComplianceFixture
{
    /// <summary>
    /// Does this store read an index past the end of an array (or into a missing row of a jagged array) as a missing
    /// value, so a comparison against it matches nothing? Gates <c>an_index_past_the_end_matches_nothing</c>.
    /// </summary>
    /// <remarks>
    /// Marten, Polecat and Fisher all do: the element is NULL in PostgreSQL, SQL Server and SQLite. It is a flag only
    /// because LINQ to Objects throws <see cref="System.IndexOutOfRangeException" /> there, so the in-memory reference
    /// store, which answers through LINQ to Objects, cannot run it. Default false.
    /// </remarks>
    public virtual bool ReadsAnIndexPastTheEndAsMissing => false;

    /// <summary>
    /// Does a <c>Select</c> of an index past the end read the element type's default (null for a reference type)?
    /// Gates <c>selecting_an_index_past_the_end_reads_the_default</c>. Default false.
    /// </summary>
    /// <remarks>
    /// Marten and Polecat read the missing element from the database as null. Fisher reads the array and indexes it in
    /// .NET, so its <c>Select</c> throws <see cref="System.IndexOutOfRangeException" /> as LINQ to Objects does, and
    /// leaves this false.
    /// </remarks>
    public virtual bool SelectsAnIndexPastTheEndAsDefault => false;

    /// <summary>
    /// Where this store sorts a row whose indexed ordering key is past the end of its array. Gates
    /// <c>ordering_by_an_index_past_the_end_puts_the_missing_values_where_the_store_says</c>, which skips while this is
    /// <see cref="ComplianceMissingValueOrder.Unstated" /> (the default).
    /// </summary>
    /// <remarks>
    /// The stores differ, as their databases do: Marten sorts the missing values last (PostgreSQL), Fisher first
    /// (SQLite) and Polecat first (SQL Server). No other indexing fact orders a row without the element, so none of them
    /// settles this by accident; this one asks the fixture where the store says they go.
    /// </remarks>
    public virtual ComplianceMissingValueOrder MissingArrayElementsSort => ComplianceMissingValueOrder.Unstated;

    /// <summary>
    /// Does this store compare, order and select an indexed element of type enum, <see cref="System.DateTimeOffset" />
    /// and <see cref="System.Guid" /> as LINQ to Objects does? Gates <c>an_indexed_enum_timestamp_or_guid_element</c>.
    /// Default false.
    /// </summary>
    /// <remarks>
    /// Only Fisher tests these element types today (<c>enum_array</c>, <c>timestamp_array</c>,
    /// <c>order_by_timestamp_array_index</c>); Marten and Polecat test int, string, bool and double elements only. A
    /// timestamp element compares as an instant, whatever offset it was written with.
    /// </remarks>
    public virtual bool SupportsIndexedEnumTimestampAndGuidElements => false;

    /// <summary>
    /// Does this store read an index into a collection of an indexed child, <c>x.Children[0].Marks[0]</c>, in
    /// <c>Where</c> and <c>Select</c>? Gates <c>an_index_into_a_collection_of_an_indexed_child</c>. Default false.
    /// </summary>
    /// <remarks>
    /// Only Fisher tests it today (<c>index_of_an_indexed_child_member</c>).
    /// </remarks>
    public virtual bool SupportsIndexingACollectionOfAnIndexedChild => false;

    /// <summary>
    /// Does this store refuse an index computed from the document itself, <c>x.Values[x.Number]</c>, with
    /// <see cref="JasperFx.BadLinqExpressionException" />? Gates <c>an_index_computed_from_the_document_is_refused</c>.
    /// Default false.
    /// </summary>
    /// <remarks>
    /// Fisher refuses it (the index is part of the JSON path, so it cannot be read from the row) and tests the refusal.
    /// Marten and Polecat have no test of it, so what they do is unrecorded; LINQ to Objects answers it.
    /// </remarks>
    public virtual bool RefusesAnIndexComputedFromTheDocument => false;
}
