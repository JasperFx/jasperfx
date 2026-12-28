#nullable enable

namespace JasperFx.Events.ComplianceTests;

public abstract partial class DocumentStorageComplianceFixture
{
    /// <summary>
    /// Do <c>Sum</c>, <c>Min</c>, <c>Max</c> and <c>Average</c> run over the rows of a join (jasperfx#1473)?
    /// </summary>
    /// <remarks>
    /// Marten and Fisher aggregate the joined rows (Marten's <c>Bug_groupjoin_distinct_and_scalar_projection</c>, Fisher's
    /// <c>joined_queries</c>). Polecat refuses an aggregate after a join with
    /// <see cref="JasperFx.BadLinqExpressionException" /> (its <c>operators_after_group_join_tests</c>), so it leaves this
    /// false. Needs <see cref="SupportsLinqTerminators" /> as well.
    /// </remarks>
    public virtual bool SupportsAggregatesOverJoins => false;

    /// <summary>
    /// Does a join of a join translate, rather than being refused (fisher#804)?
    /// </summary>
    /// <remarks>
    /// Marten and Polecat refuse a second <c>Join</c> over the result of a first with
    /// <see cref="JasperFx.BadLinqExpressionException" />, and the shared fact <c>a_join_of_a_join_is_refused</c> pins
    /// that. Fisher translates chained joins (its #55) on purpose, so it sets this true: the refusal fact skips and
    /// <c>a_join_of_a_join_answers_every_joined_row</c> checks the answer against LINQ to Objects instead. Default
    /// <b>false</b>. Needs <see cref="SupportsLinqJoins" /> as well.
    /// </remarks>
    public virtual bool SupportsChainedJoins => false;
}
