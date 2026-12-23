namespace JasperFx.Events.Projections;

/// <summary>
///     How far one shard of one version of a projection or subscription is in a database (marten#6420).
/// </summary>
/// <param name="Name">The shard, with its version, and its tenant if it has one.</param>
/// <param name="Sequence">The last event it processed.</param>
public sealed record ProjectionPosition(ShardName Name, long Sequence)
{
    /// <summary>
    ///     Whether this version performs the side effects of the shard. Null for as long as they were never handed over
    ///     between two versions, see <see cref="SideEffectRight" />.
    /// </summary>
    public SideEffectRight? SideEffects { get; init; }
}
