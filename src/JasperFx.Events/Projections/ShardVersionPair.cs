namespace JasperFx.Events.Projections;

/// <summary>
///     Two versions of one shard that run next to each other, because the projection keeps its prior version
///     (marten#6420)
/// </summary>
/// <param name="Current">The shard of the new version, which builds until it has caught up</param>
/// <param name="Prior">The shard of the version before it, which readers are served from</param>
public sealed record ShardVersionPair(ShardName Current, ShardName Prior)
{
    internal static IReadOnlyList<ShardVersionPair> FindAll<TOperations, TQuerySession>(
        IEnumerable<AsyncShard<TOperations, TQuerySession>> shards, ProjectionRollouts? rollouts)
        where TOperations : TQuerySession, IStorageOperations
    {
        return shards
            .Where(x => x.PriorVersion.HasValue)
            // From then on it performs the side effects, which makes it the one that everything depends on
            .Where(x => rollouts?.StateOf(x.Name) is not (ProjectionRolloutState.Promoted or ProjectionRolloutState.Retired))
            .Select(x => new ShardVersionPair(x.Name,
                ShardName.Compose(x.Name.Name, x.Name.ShardKey, x.Name.TenantId, x.PriorVersion!.Value)))
            .ToArray();
    }
}
