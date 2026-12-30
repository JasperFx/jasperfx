using System.Diagnostics.CodeAnalysis;
using JasperFx.Core;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;

namespace JasperFx.Events.Daemon;

public interface ISubscriptionExecution: IAsyncDisposable
{
    ShardName ShardName { get; }
    
    ValueTask EnqueueAsync(EventPage page, ISubscriptionAgent subscriptionAgent);

    Task StopAndDrainAsync(CancellationToken token);
    Task HardStopAsync();

    ShardExecutionMode Mode { get; set; }
    bool TryBuildReplayExecutor([NotNullWhen(true)]out IReplayExecutor? executor);
    Task ProcessImmediatelyAsync(SubscriptionAgent subscriptionAgent, EventPage events, CancellationToken cancellation);
    
    Task ProcessRangeAsync(EventRange range);

    /// <summary>
    /// Try to find an aggregate cache for the designated id and aggregate type
    /// </summary>
    /// <param name="caching"></param>
    /// <typeparam name="TId"></typeparam>
    /// <typeparam name="TDoc"></typeparam>
    /// <returns></returns>
    bool TryGetAggregateCache<TId, TDoc>([NotNullWhen(true)] out IAggregateCaching<TId, TDoc>? caching);

    /// <summary>
    /// Compact (apply <see cref="AsyncOptions.CacheLimitPerTenant"/>) any in-memory aggregate
    /// caches owned by this execution. Called by <see cref="Composite.CompositeExecution{TOperations,TQuerySession}"/>
    /// once all stages of a composite projection batch have completed, so that each stage's cache
    /// remains at full size for the duration of the composite batch and can be safely consulted by
    /// downstream stages without dropping in-flight (uncommitted) entities.
    /// </summary>
    Task CompactCachesAsync() => Task.CompletedTask;

    /// <summary>
    /// The batch this composite member built its last range into was thrown away, and the range is built again. Whatever
    /// the build left in memory, such as folded aggregates in a cache, was never committed and has to go.
    /// </summary>
    internal void AbandonBuild()
    {
    }

    /// <summary>
    /// marten#6003: on the shard's heartbeat, delete the slice index rows that nothing needs any more. A composite passes
    /// it on to its members (jasperfx#1571).
    /// </summary>
    internal Task MaintainSliceIndexAsync(long committed, CancellationToken token)
        => TryGetParkingHost(out var host) ? host.MaintainSliceIndexAsync(committed, token) : Task.CompletedTask;

    /// <summary>
    /// jasperfx#1201: the per-identity rebuilder behind this execution. Only a single-stream aggregation's
    /// execution has one.
    /// </summary>
    internal bool TryGetIdentityRebuilder([NotNullWhen(true)] out IIdentityRebuilder? rebuilder)
    {
        rebuilder = null;
        return false;
    }

    /// <summary>
    /// marten#6003: the parked identities behind this execution. Only an aggregation's execution has them.
    /// </summary>
    internal bool TryGetParkingHost([NotNullWhen(true)] out IParkedIdentityHost? host)
    {
        host = null;
        return false;
    }
}

/// <summary>
/// Use to create an optimized projection or subscription replay in the case of rewinding all the way
/// back to sequence = 0 (projection rebuilds most likely)
/// </summary>
public interface IReplayExecutor
{
    Task StartAsync(SubscriptionExecutionRequest request,
        ISubscriptionController controller, CancellationToken cancellation);
}
