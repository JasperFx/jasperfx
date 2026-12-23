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
    /// marten#6420: this shard builds a version whose prior version is still registered and owns the side effects, so
    /// its agent runs normally but never raises events or publishes messages.
    /// </summary>
    public bool SuppressSideEffects { get; init; }

    public AsyncShard<TOperations, TQuerySession> OverrideProjectionName(string projectionName)
    {
        return this with { Name = ShardName.Compose(projectionName, Name.ShardKey, Name.TenantId, Name.Version) };
    }
}