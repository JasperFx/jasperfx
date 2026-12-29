namespace JasperFx.Events.Projections;

/// <summary>
/// marten#6005: a projection's <see cref="AsyncOptions.ShardCount" /> isn't the one its documents were built with, and
/// its version is the same. Its shards would apply events that the shards of the other layout have applied already, so
/// they don't run. The daemon reports the start as refused
/// (<see cref="Daemon.ShardStartFailureReason.ShardCountChanged" />), and not as faulted.
/// </summary>
public class ShardCountChangedException : Exception
{
    /// <param name="shard">The shard that is refused.</param>
    /// <param name="other">A shard of the other layout, which has made progress.</param>
    public ShardCountChangedException(ShardName shard, ShardName other) : base(describe(shard, other))
    {
        Shard = shard;
        Other = other;
    }

    /// <summary>The shard that is refused.</summary>
    public ShardName Shard { get; }

    /// <summary>A shard of the other layout, which has made progress.</summary>
    public ShardName Other { get; }

    private static string describe(ShardName shard, ShardName other)
    {
        ArgumentNullException.ThrowIfNull(shard);
        ArgumentNullException.ThrowIfNull(other);

        // From the fence of a layout of ranges nobody can tell how many there are
        var isFence = shard.Identity == other.Identity;
        var configured = $"ShardCount = {ShardLayout.ShardCountOf(shard)}";
        var stored = isFence ? "a larger ShardCount" : $"ShardCount = {ShardLayout.ShardCountOf(other)}";
        var found = isFence ? "" : $", and shard '{other.Identity}' has progress in this database";

        return
            $"Projection '{shard.Name}' (version {shard.Version}) is registered with {configured}, but its documents were built with {stored}{found}. The number of shards of a projection that has data isn't changed in place, because events would be applied a second time. Give the projection a new version, rebuild it with this configuration on every node, or set ShardCount back.";
    }
}
