using System.Threading;
using System.Threading.Tasks;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1527: the capability flags and the one hook the composite and async facts of SingleTagProjectionCompliance
// need. Both flags default to false, so a store enrolled in the suite today stays green when it takes the package.
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// jasperfx#1527: true in a store whose composite projections take tag-grouped members: an
    /// <c>[AggregateByTag]</c> document through <see cref="IComplianceCompositeBuilder.Snapshot{TDoc}" />, and a
    /// single-tag projection through <see cref="IComplianceCompositeBuilder.AddSingleTagProjection{TDoc,TTag,TId}" />.
    /// Gates the composite facts of <see cref="SingleTagProjectionCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>. It also needs the registrar's
    /// <see cref="IComplianceStoreRegistrar.AddCompositeProjection" /> and a daemon <see cref="StartDaemonAsync" /> can
    /// start, since a composite only runs asynchronously. A composite loads its events once for every member, so it has
    /// to read the stored tags back whenever any member groups by them; a store that forgets builds nothing for the
    /// tag-grouped member, and these facts catch that.
    /// </remarks>
    public virtual bool SupportsSingleTagProjectionsInComposites => false;

    /// <summary>
    /// jasperfx#1527: true in a store whose <see cref="IEventStore.RebuildSingleTagAsync" /> handles an
    /// <see cref="Projections.ProjectionLifecycle.Async" /> single-tag projection: with no daemon running it folds up to
    /// the shard's committed position, so the daemon does not apply the later events twice, and with the shard running
    /// in this process it goes through that daemon. Gates the async rebuild facts of
    /// <see cref="SingleTagProjectionCompliance{TFixture,TOperations,TQuerySession}" />, together with
    /// <see cref="SupportsSingleTagRebuild" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>. The facts start, wait for and stop a daemon through
    /// <see cref="StartDaemonAsync" />, and call <see cref="AgeStoppedShardsAsync" /> after stopping it.
    /// </remarks>
    public virtual bool SupportsSingleTagRebuildOfAsyncProjections => false;

    /// <summary>
    /// jasperfx#1527: called after a fact stops the daemon and before it rebuilds one identity of an async projection,
    /// for a store that judges whether a shard is live elsewhere by how recently its progression was written. Such a
    /// store refuses the rebuild for a while after a clean stop (Polecat counts a shard live for 30 seconds after its
    /// last write), so it ages its progression rows here, as if the daemon had stopped a while ago.
    /// </summary>
    /// <remarks>
    /// The default does nothing, which is right for a store that records the stop itself (Marten, Fisher with extended
    /// progression tracking, the in-memory store).
    /// </remarks>
    public virtual Task AgeStoppedShardsAsync(CancellationToken token) => Task.CompletedTask;
}
