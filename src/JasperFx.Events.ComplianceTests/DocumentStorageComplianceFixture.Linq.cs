#nullable enable

using System;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// The LINQ compliance suites' half of the document fixture (jasperfx#1473): the capability flags that let a store
/// excuse an operator it does not translate, and the seam for the asynchronous terminators the document contract does
/// not carry.
/// </summary>
/// <remarks>
/// <para>
/// Every flag defaults to <b>false</b>, the established pattern: a store that has not looked at a fact skips it rather
/// than failing it. Each flag names a behaviour at least two of Marten, Polecat and Fisher already test and at least one
/// refuses or answers differently; the remarks on each one record which store does what, so the excuse is a recorded
/// reason rather than a silent gap.
/// </para>
/// <para>
/// The facts that run with no flag at all are the ones every store answers the same way. They avoid the two places the
/// stores are known to part company by default: string case (Polecat follows the database collation, which is
/// case-insensitive on SQL Server's default) and <c>!=</c> against a member holding null (Polecat drops the null rows,
/// as SQL does; Marten and Fisher keep them, as C# does). Those are pinned behind
/// <see cref="SupportsCaseSensitiveStringComparison" /> and <see cref="LinqFollowsCSharpNullSemantics" />.
/// </para>
/// </remarks>
public abstract partial class DocumentStorageComplianceFixture
{
    /// <summary>
    /// Does this store implement <see cref="LinqTerminators" /> — <c>FirstAsync</c>, <c>SingleAsync</c>,
    /// <c>SingleOrDefaultAsync</c>, <c>LongCountAsync</c>, <c>SumAsync</c>, <c>MinAsync</c>, <c>MaxAsync</c> and
    /// <c>AverageAsync</c> through its own extension methods? Gates the facts that need them.
    /// </summary>
    /// <remarks>
    /// All three stores have every one of these, spelled the same way in their own namespaces; the shared contract only
    /// carries <c>ToListAsync</c>, <c>FirstOrDefaultAsync</c>, <c>CountAsync</c> and <c>AnyAsync</c>. Flip this and
    /// override <see cref="LinqTerminators" /> together.
    /// </remarks>
    public virtual bool SupportsLinqTerminators => false;

    /// <summary>
    /// The store's own asynchronous LINQ terminators. See <see cref="ComplianceLinqTerminators" />.
    /// </summary>
    public virtual ComplianceLinqTerminators LinqTerminators
        => throw new NotSupportedException(
            $"{GetType().FullName} does not expose its LINQ terminators, so it cannot run the LINQ compliance facts that need them.");

    /// <summary>
    /// Does this store implement <c>LastAsync</c> / <c>LastOrDefaultAsync</c>, through
    /// <see cref="ComplianceLinqTerminators.LastAsync{T}" /> and
    /// <see cref="ComplianceLinqTerminators.LastOrDefaultAsync{T}" />?
    /// </summary>
    /// <remarks>
    /// Polecat and Fisher translate <c>Last</c> by reversing the ordering. Marten refuses <c>Last()</c> with
    /// <see cref="NotSupportedException" /> and has no <c>LastAsync</c>, so it leaves this false.
    /// </remarks>
    public virtual bool SupportsLinqLast => false;

    /// <summary>
    /// Does this store refuse a LINQ expression it cannot translate with <see cref="JasperFx.BadLinqExpressionException" />
    /// rather than answering it? Gates the refusal facts.
    /// </summary>
    /// <remarks>
    /// True for every database-backed store. The in-memory reference store answers everything through LINQ to Objects,
    /// so it has nothing to refuse and leaves this false.
    /// </remarks>
    public virtual bool RefusesUntranslatableLinqExpressions => false;

    /// <summary>
    /// Are <c>==</c>, <c>Contains</c>, <c>StartsWith</c> and <c>EndsWith</c> on a string member case-sensitive, as they
    /// are in C#?
    /// </summary>
    /// <remarks>
    /// Marten and Fisher compare case-sensitively and test that they do. Polecat compares under the database
    /// collation, which on SQL Server's default (<c>SQL_Latin1_General_CP1_CI_AS</c>) is case-insensitive, so it
    /// leaves this false; that is a deliberate divergence, not a gap.
    /// </remarks>
    public virtual bool SupportsCaseSensitiveStringComparison => false;

    /// <summary>
    /// Does this store translate <c>StartsWith</c>, <c>EndsWith</c> and <c>Contains</c> with a
    /// <see cref="StringComparison" /> argument (<c>OrdinalIgnoreCase</c>)?
    /// </summary>
    /// <remarks>
    /// Marten and Fisher fold both sides for the ignore-case comparisons. Polecat refuses every string method that
    /// carries a <see cref="StringComparison" /> other than <c>Equals</c>.
    /// </remarks>
    public virtual bool SupportsStringComparisonOverloads => false;

    /// <summary>
    /// Does <c>x.Member != value</c> keep the rows where the member is null, as C# does?
    /// </summary>
    /// <remarks>
    /// Marten and Fisher keep them (and Fisher tests every negated shape against LINQ to Objects). Polecat follows SQL's
    /// three-valued logic and drops them: its own tests assert that <c>NullableBoolean != true</c> returns only the
    /// false row. The facts behind this flag are the C# answer.
    /// </remarks>
    public virtual bool LinqFollowsCSharpNullSemantics => false;

    /// <summary>
    /// Does this store translate <c>Any()</c>, <c>Any(predicate)</c>, <c>All(predicate)</c>, <c>Count()</c> and
    /// <c>Count(predicate)</c> over a collection member of the document?
    /// </summary>
    /// <remarks>
    /// Marten and Fisher translate all of them. Polecat refuses <c>Any</c>, <c>All</c> and the <c>Count()</c> method on a
    /// child collection with <see cref="JasperFx.BadLinqExpressionException" />; it does translate <c>Contains</c> and
    /// the <c>Count</c> property, which run with no flag.
    /// </remarks>
    public virtual bool SupportsChildCollectionOperators => false;

    /// <summary>
    /// Does this store translate <c>GroupBy</c> followed by a <c>Select</c> over the groups? All three stores do.
    /// </summary>
    public virtual bool SupportsLinqGroupBy => false;

    /// <summary>
    /// Does this store translate <c>GroupJoin</c> + <c>SelectMany</c> and the .NET 10 <c>Join</c>, <c>LeftJoin</c> and
    /// <c>RightJoin</c> operators between two document types? All three stores do.
    /// </summary>
    public virtual bool SupportsLinqJoins => false;

    /// <summary>
    /// Does this store translate the date-part members (<c>Year</c>, <c>Month</c>, <c>Day</c>, <c>Hour</c>,
    /// <c>Minute</c>, <c>Second</c>) of <see cref="DateTime" />, <see cref="DateTimeOffset" />, <see cref="DateOnly" />
    /// and <see cref="TimeOnly" /> members, reading a <see cref="DateTimeOffset" /> at its own offset?
    /// </summary>
    /// <remarks>Polecat and Fisher test this. Marten has no test for it.</remarks>
    public virtual bool SupportsDatePartMembers => false;

    /// <summary>
    /// Do two pagings compose the way LINQ composes them — <c>Take(2).Take(5)</c> is two rows,
    /// <c>Skip(2).Skip(3)</c> skips five?
    /// </summary>
    /// <remarks>
    /// Polecat and Fisher compose them. Marten's <c>Bug_261_double_take_or_skip</c> asserts that the later operator
    /// replaces the earlier one (<c>Take(4).Take(8)</c> returns eight rows), so Marten leaves this false.
    /// </remarks>
    public virtual bool ComposesRepeatedPaging => false;

    /// <summary>
    /// Do operators after a <c>Select</c> apply to the projected value — a <c>Where</c> that filters on it, and a
    /// <c>Where</c>, <c>OrderBy</c> or <c>Distinct</c> over a computed projection such as <c>x.Number % 3</c>?
    /// </summary>
    /// <remarks>
    /// Marten and Polecat translate them. Fisher refuses a <c>Where</c> or second <c>Select</c> after a projection, and
    /// computes a computed projection in .NET, so it refuses the operators over it.
    /// </remarks>
    public virtual bool SupportsWhereAfterSelect => false;

    /// <summary>
    /// Does <c>DistinctBy(key)</c> over whole documents keep one document per key?
    /// </summary>
    /// <remarks>Polecat and Fisher do. Marten refuses it and points the caller at a <c>Select</c> first (marten#4565).</remarks>
    public virtual bool SupportsDistinctByOnDocuments => false;

    /// <summary>
    /// Does <c>Select(...).DistinctBy(key)</c> keep one projected row per key?
    /// </summary>
    /// <remarks>Marten and Polecat do. Fisher refuses <c>DistinctBy</c> after a projection.</remarks>
    public virtual bool SupportsDistinctByAfterSelect => false;

    /// <summary>
    /// Do <c>Sum</c>, <c>Min</c>, <c>Max</c> and <c>Average</c> accept a computed selector such as
    /// <c>x =&gt; x.Number % 3</c>?
    /// </summary>
    /// <remarks>Marten and Polecat translate it (marten#5942). Fisher refuses an aggregate over anything but a member.</remarks>
    public virtual bool SupportsComputedAggregateSelectors => false;
}
