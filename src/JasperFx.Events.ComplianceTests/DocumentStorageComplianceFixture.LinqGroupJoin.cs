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
}
