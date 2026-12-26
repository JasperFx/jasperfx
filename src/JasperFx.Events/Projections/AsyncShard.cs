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
    /// marten#6420: the prior version is the one that is served, and the event store looked for it. Null for
    /// <see cref="PriorVersion" /> means that there is none to keep here, unless <see cref="PriorVersionProblem" /> says
    /// that it could not be found.
    /// </summary>
    public bool KeepsServedVersion { get; init; }

    /// <summary>
    /// marten#6420: the number in the code. <see cref="PriorVersion" /> is another one while that version is not complete.
    /// </summary>
    internal uint? ExpectedPriorVersion { get; init; }

    /// <summary>
    /// marten#6420: why the prior version could not be found, so that nothing may be served.
    /// </summary>
    internal Exception? PriorVersionProblem { get; init; }

    /// <summary>
    /// marten#6420: the release this process is of, for a projection with <see cref="KeepsServedVersion" />.
    /// </summary>
    internal string? Release { get; init; }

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