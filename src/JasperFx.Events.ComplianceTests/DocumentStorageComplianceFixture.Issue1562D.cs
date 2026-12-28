#nullable enable

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1562 item 7: the LINQ shapes Marten kept local tests for after marten#6412. In a file of their own so the
// workstreams adding fixture seams in parallel do not edit one member list.
public abstract partial class DocumentStorageComplianceFixture
{
    /// <summary>
    /// Does a <c>GroupBy</c> translate when its <c>Select</c> projects into an anonymous type, as well as into a class
    /// with a member initializer (jasperfx#1562)?
    /// </summary>
    /// <remarks>
    /// Marten parses the anonymous form separately (<c>GroupBySelectParser.VisitNew</c>), and its
    /// <c>group_by_operator</c> projects the aggregates of a group into anonymous types. Fisher's
    /// <c>grouping_queries</c> does too, and Polecat's <c>group_by_operator</c> projects a count. Gates the
    /// <c>*_into_an_anonymous_type</c> facts of <see cref="LinqGroupByCompliance{TFixture}" />. Default <b>false</b>. Needs
    /// <see cref="SupportsLinqGroupBy" /> as well.
    /// </remarks>
    public virtual bool SupportsAnonymousTypeGroupByProjections => false;

    /// <summary>
    /// Does the result selector of a left or right join read the unmatched side with no null check, as SQL does
    /// (jasperfx#1562)? A member read through the missing side is null, or the default of a non-nullable member type.
    /// </summary>
    /// <remarks>
    /// Marten translates the selector to SQL, where the missing side reads as <c>NULL</c> (its <c>join_operators</c> and
    /// <c>group_join_operator</c>). Polecat reads it as null since its #1243 (<c>Bug_1243</c>). LINQ to Objects throws a
    /// <see cref="System.NullReferenceException" />, so a store that answers through it leaves this false, and so does
    /// one that has not tested the unguarded form. Gates the <c>*_without_a_null_check</c> facts of
    /// <see cref="LinqJoinCompliance{TFixture}" />. Default <b>false</b>. Needs <see cref="SupportsLinqJoins" /> as well.
    /// </remarks>
    public virtual bool SupportsUnguardedReadsOfAnUnmatchedJoinSide => false;

    /// <summary>
    /// Do two <c>Where()</c>s chained on the inner source of a join both apply (jasperfx#1562)?
    /// </summary>
    /// <remarks>
    /// Marten's <c>group_join_operator.GroupJoin_inner_join_with_multiple_wheres_on_inner_source</c>. Gates
    /// <see cref="LinqJoinCompliance{TFixture}" />'s <c>two_wheres_chained_on_the_inner_source_of_an_inner_join</c>.
    /// Default <b>false</b>. Needs <see cref="SupportsLinqJoins" /> as well.
    /// </remarks>
    public virtual bool SupportsChainedWheresOnAJoinedSource => false;
}
