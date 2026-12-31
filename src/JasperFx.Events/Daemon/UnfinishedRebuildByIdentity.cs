using JasperFx.Events.Projections;

namespace JasperFx.Events.Daemon;

/// <summary>
/// jasperfx#1569: a rebuild by identity that started and did not finish, as one database has stored it. Read with
/// <see cref="IEventStore.FetchUnfinishedRebuildsByIdentityAsync" />. The shard does not run until the rebuild is
/// resumed or started again.
/// </summary>
/// <param name="DatabaseIdentifier">The database the rebuild's plans are stored in.</param>
/// <param name="ProjectionName">The projection being rebuilt. For a member of a composite, the member.</param>
/// <param name="Version">The projection's version.</param>
/// <param name="TenantId">The tenant of the shard under tenant-partitioned events, otherwise null.</param>
/// <param name="CompositeName">The composite the projection is a member of, or null.</param>
/// <param name="IdentitySource">
///     How the rebuild finds each identity's events, or null when no registered projection of this build has the name:
///     a projection that was removed or renamed since the rebuild started.
/// </param>
/// <param name="Status">
///     How far it is: state, identities queued, done and failed, when it started and when its last page was written. The
///     plans of all tenants taken together (<see cref="RebuildByIdentityStatus.RollUp" />). See
///     <see cref="IEventDatabase.ReadRebuildByIdentityPlansAsync" /> for each tenant's.
/// </param>
public sealed record UnfinishedRebuildByIdentity(
    string DatabaseIdentifier,
    string ProjectionName,
    uint Version,
    string? TenantId,
    string? CompositeName,
    IdentityAccessClass? IdentitySource,
    RebuildByIdentityStatus Status)
{
    /// <summary>The shard the rebuild's plans are stored under.</summary>
    public ShardName Shard => Status.Shard;
}
