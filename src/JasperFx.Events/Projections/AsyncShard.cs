using JasperFx.Events.Subscriptions;

namespace JasperFx.Events.Projections;

public record AsyncShard<TOperations, TQuerySession>(
    AsyncOptions Options, 
    ShardRole Role, 
    ShardName Name, 
    ISubscriptionFactory<TOperations, TQuerySession> Factory, 
    EventFilterable Filters) 
    where TOperations : TQuerySession, IStorageOperations
{
    /// <summary>
    /// marten#6420: the lower version of the same projection that this application keeps running next to this shard's
    /// version, if any. The two hand the side effects over, see <see cref="SideEffectRight" />.
    /// </summary>
    public uint? PriorVersion { get; init; }

    /// <summary>
    /// marten#6420: this shard runs a version that is kept, and this is the version that replaces it.
    /// </summary>
    public uint? NextVersion { get; init; }

    /// <summary>
    /// marten#6420: whether this shard runs only after its release. A prior version that is kept never waits: it was
    /// running before, and it is what readers are served from.
    /// </summary>
    public bool WaitsForRelease => Options.WaitsForRelease && NextVersion == null;

    public AsyncShard<TOperations, TQuerySession> OverrideProjectionName(string projectionName)
    {
        return this with { Name = ShardName.Compose(projectionName, Name.ShardKey, Name.TenantId, Name.Version) };
    }
}