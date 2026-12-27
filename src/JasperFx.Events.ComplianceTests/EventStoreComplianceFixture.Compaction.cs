namespace JasperFx.Events.ComplianceTests;

// jasperfx#1528: the capability flag for the compaction facts of StreamCompactingCompliance that run against async
// shards that are behind. It defaults to false, so a store enrolled in the suite today stays green when it takes the
// package.
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// jasperfx#1528 (marten#6050): true in a store whose <c>CompactStreamAsync&lt;T&gt;</c> refuses, with an
    /// <see cref="System.InvalidOperationException" /> naming the shards and saying "Nothing was compacted", while an
    /// async projection or a subscription has not processed the events it would delete. A single-stream projection of
    /// <c>T</c> itself is exempt, since it fast-forwards over the <c>Compacted&lt;T&gt;</c>. Gates the async shard facts
    /// of <see cref="StreamCompactingCompliance{TFixture,TOperations,TQuerySession}" />, together with
    /// <see cref="SupportsStreamCompacting" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>. The facts also register <see cref="ComplianceSubscription" /> through the
    /// registrar's <see cref="IComplianceStoreRegistrar.Subscribe" />, and start, wait for and stop a daemon through
    /// <see cref="StartDaemonAsync" />, so a store needs both before it flips this.
    /// </remarks>
    public virtual bool SupportsCompactionGuardForAsyncShards => false;
}
