namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// How a fact reaches an aggregate fetch: straight off the session's event store, or as one item of a
/// batched query (jasperfx#1466). The fetch suites take it as theory data, so one fact pins both paths.
/// </summary>
/// <remarks>
/// The two paths are separate code in every store: a batched fetch is a query handler that reads its
/// answer out of a shared result set, and a store can get one right and not the other. Marten's own
/// suites carried an <c>_in_batch</c> twin of most of their fetch facts for that reason.
/// </remarks>
public enum FetchStyle
{
    /// <summary><c>session.Events.FetchForWriting</c>, <c>FetchLatest</c> and the rest.</summary>
    Direct,

    /// <summary>
    /// The same call through <see cref="IComplianceBatch" />, executed in a batch of its own. Skipped unless
    /// the fixture sets <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsBatchedAggregateFetching" />.
    /// </summary>
    Batched
}
