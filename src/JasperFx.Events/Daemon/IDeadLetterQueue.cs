using JasperFx.Events.Subscriptions;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

public interface IDaemonRuntime
{
    Task RecordDeadLetterEventAsync(DeadLetterEvent @event);
    ILogger Logger { get; }
    long HighWaterMark();

    /// <summary>
    /// Epic #486 WS3: the daemon-owned governor bounding concurrent projection batch
    /// execute/commit sessions against this daemon's database. Null = unbounded. See
    /// <see cref="DaemonSettings.MaxConcurrentBatchWritesPerDatabase"/>.
    /// </summary>
    SemaphoreSlim? BatchWriteThrottle => null;

    /// <summary>
    /// jasperfx#598/#610: the daemon-owned governor bounding how many shards may be inside the
    /// blue/green side-effect gate's warm-up window AND actively loading at the same time. Null =
    /// unbounded, which is the default. See
    /// <see cref="DaemonSettings.MaxConcurrentSideEffectGateWarmupsPerDatabase"/>.
    /// </summary>
    SemaphoreSlim? SideEffectGateWarmupThrottle => null;

    /// <summary>
    /// marten#6420: admits the shard <paramref name="name"/> to the shards that are catching up with a prior version of
    /// their projection. Takes the place of <see cref="SideEffectGateWarmupThrottle"/>, whose limit can't change for a
    /// shard that runs or waits already. Null = unbounded.
    /// </summary>
    /// <param name="name">The shard that is behind its prior version</param>
    /// <param name="besidePriorVersion">
    /// Whether the prior version runs next to it, see <see cref="ISubscriptionSource.PriorVersion"/>
    /// </param>
    IProjectionBuildGate? BuildGateFor(ShardName name, bool besidePriorVersion) => null;

    /// <summary>
    /// marten#6420: the part of <see cref="BatchWriteThrottle"/> that shards may use while they catch up with a prior
    /// version that runs next to them, so that the version that is served never waits for them. Null = all of it.
    /// </summary>
    SemaphoreSlim? BuildWriteThrottle => null;

    /// <summary>
    /// marten#6420: the connections that shards may use while they catch up with a prior version that runs next to them,
    /// for everything they do: loading events, reading documents and writing batches. Half of
    /// <see cref="IEventDatabase.MaxConnections"/>. Null = as many as they want.
    /// </summary>
    SemaphoreSlim? BuildConnections => null;

    /// <summary>
    /// The store-wide queue that the per-tenant shards of this projection build and commit their batches
    /// through one at a time, or null when they each build their own. See
    /// <see cref="DaemonSettings.SerializeTenantProjectionBatches"/>.
    /// </summary>
    TenantBatchQueue? TenantBatchQueueFor(ShardName name) => null;

    /// <summary>
    /// The store-wide budget on events loaded and uncommitted by per-tenant shards on this node, or null when
    /// unbounded. See <see cref="DaemonSettings.TenantLoadBudget"/>.
    /// </summary>
    TenantLoadGovernor? TenantLoadGovernorFor(ShardName name) => null;

    /// <summary>
    /// jasperfx#1478: how often the shards this runtime starts beat. See
    /// <see cref="DaemonSettings.ShardHeartbeatInterval"/>. Ten seconds unless the daemon says otherwise.
    /// </summary>
    TimeSpan ShardHeartbeatInterval => DaemonSettings.DefaultShardHeartbeatInterval;
}
