using JasperFx.Core;

namespace JasperFx.Events.Projections;

/// <summary>
/// marten#6005: how a projection is split into shards, read from the names of its shards. The shards of one layout own
/// every stream once. Shards of two layouts own the same streams, so only one layout of a projection version can run
/// in a database.
/// </summary>
public static class ShardLayout
{
    /// <summary>
    /// The position a store gives the <see cref="ShardName.All" /> shard of a projection that runs in slice ranges, in
    /// the transaction in which the ranges make their first progress. No event has this sequence. A node that still
    /// runs the projection as one shard can't insert its first position any more, and one that starts it finds nothing
    /// to process, also when it runs a version of the store that knows nothing about ranges. It is not progress: a
    /// store leaves it out of what it reports as progress.
    /// </summary>
    public const long Fence = long.MaxValue;

    /// <summary>
    /// What a store writes in place of <see cref="Fence" /> while a projection in slice ranges is rebuilt: a fence, and
    /// a sign for the ranges on other nodes that they can't start yet. The ranges a projection had before it became one
    /// shard again get it too, until the rebuild that takes them away is done.
    /// </summary>
    public const long RebuildFence = long.MaxValue - 1;

    /// <summary>Is a stored position one of the two fences, and so no progress?</summary>
    public static bool IsFence(long sequence) => sequence >= RebuildFence;

    /// <summary>The names of a projection's shards when it has this many: <c>All</c> for one, and otherwise the ranges.</summary>
    public static ShardName[] NamesFor(string projectionName, uint version, int shardCount)
        => shardCount == 1
            ? [ShardName.Compose(projectionName, version: version)]
            : SliceRange.For(shardCount).Select(x => ShardName.Compose(projectionName, x.ShardKey, version: version))
                .ToArray();

    /// <summary>
    /// The number of shards in the layout a shard belongs to, read from its <see cref="ShardName.ShardKey" />. Null for
    /// a key that is neither <see cref="ShardName.All" /> nor a <see cref="SliceRange" />.
    /// </summary>
    public static int? ShardCountOf(ShardName shard)
    {
        ArgumentNullException.ThrowIfNull(shard);

        if (shard.ShardKey == ShardName.All) return 1;
        return SliceRange.TryParse(shard.ShardKey, out var range) ? range.ShardCount : null;
    }

    /// <summary>
    /// A shard of another layout of the same projection version that has made progress, or null when there is none and
    /// <paramref name="shard" /> can start. A shard without progress has written nothing and does not count.
    /// </summary>
    /// <param name="shard">The shard that is about to start.</param>
    /// <param name="positions">What the database stores for the projection, the fences included.</param>
    public static ShardName? FindOtherWithProgress(ShardName shard, IEnumerable<ProjectionPosition> positions)
    {
        ArgumentNullException.ThrowIfNull(positions);
        if (ShardCountOf(shard) is not { } shardCount) return null;

        ShardName? other = null;
        foreach (var (name, sequence) in positions)
        {
            if (sequence <= 0 || name.Name != shard.Name || name.Version != shard.Version) continue;
            if (!string.Equals(name.TenantId, shard.TenantId)) continue;
            if (ShardCountOf(name) is not { } storedCount) continue;

            // The fence says that the projection runs in ranges, whether or not one of them has progress yet
            var isFence = storedCount == 1 && IsFence(sequence);
            if (isFence ? shardCount != 1 : storedCount == shardCount) continue;

            // The same answer on every start, whatever order the rows come in
            if (other == null || string.CompareOrdinal(name.Identity, other.Identity) < 0) other = name;
        }

        return other;
    }

    /// <summary>
    /// Has a rebuild of the shard's projection version started that isn't done (<see cref="RebuildFence" />)? On this
    /// node, on another one, or on one that is gone. Its documents are partly built, by shards that this one would run
    /// beside.
    /// </summary>
    public static bool HasUnfinishedRebuild(ShardName shard, IEnumerable<ProjectionPosition> positions)
    {
        ArgumentNullException.ThrowIfNull(positions);

        return ShardCountOf(shard) != null && positions.Any(x => x.Sequence == RebuildFence &&
                                                                 x.Name.Name == shard.Name &&
                                                                 x.Name.Version == shard.Version &&
                                                                 string.Equals(x.Name.TenantId, shard.TenantId));
    }

    /// <summary>Can both shard keys own the same stream?</summary>
    internal static bool ShareStreams(string shardKey, string otherShardKey)
    {
        if (shardKey.EqualsIgnoreCase(otherShardKey)) return true;

        var isRange = SliceRange.TryParse(shardKey, out var range);
        var otherIsRange = SliceRange.TryParse(otherShardKey, out var otherRange);

        return (isRange, otherIsRange) switch
        {
            (true, true) => range.Overlaps(otherRange),
            (true, false) => otherShardKey == ShardName.All,
            (false, true) => shardKey == ShardName.All,
            _ => false
        };
    }
}
