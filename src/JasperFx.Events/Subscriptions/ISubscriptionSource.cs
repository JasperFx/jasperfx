using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;

namespace JasperFx.Events.Subscriptions;

public interface ISubscriptionSource
{
    void OverwriteVersion(uint version)
    {
        // Do nothing.   
    }
    
    string Name { get; }
    
    /// <summary>
    /// Specify that this projection is a non 1 version of the original projection definition to opt
    /// into the event store's parallel blue/green deployment of this projection.
    /// </summary>
    uint Version { get; }

    /// <summary>
    /// The version of this projection that still runs next to <see cref="Version" /> and that readers are served
    /// from, or null when only <see cref="Version" /> runs. See
    /// <see cref="ProjectionBase.PriorVersion" /> (marten#6420).
    /// </summary>
    uint? PriorVersion => null;

    /// <summary>
    /// The event store finds <see cref="PriorVersion" /> when it starts, see
    /// <see cref="ProjectionBase.KeepsServedVersion" /> (marten#6420).
    /// </summary>
    bool KeepsServedVersion => false;

    /// <summary>
    /// The number in the code, see <see cref="ProjectionBase.ExpectedPriorVersion" /> (marten#6420).
    /// </summary>
    uint? ExpectedPriorVersion => null;

    /// <summary>
    /// Tells a source with <see cref="KeepsServedVersion" /> or an <see cref="ExpectedPriorVersion" /> what its
    /// <see cref="PriorVersion" /> is.
    /// </summary>
    void UsePriorVersion(uint? version)
    {
        // Do nothing.
    }

    SubscriptionType Type { get; }
    
    ProjectionLifecycle Lifecycle { get; }

    ShardName[] ShardNames();
    
    /// <summary>
    /// The actual type that implements this subscription or projection
    /// </summary>
    Type ImplementationType { get; }
    
    SubscriptionDescriptor Describe(IEventStore store);
}

public interface ISubscriptionSource<TOperations, TQuerySession> : ISubscriptionSource
    where TOperations : TQuerySession, IStorageOperations
{
    IReadOnlyList<AsyncShard<TOperations, TQuerySession>> Shards();
    
    AsyncOptions Options { get; }

    
}