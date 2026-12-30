using System.Collections.Concurrent;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

// marten#6005: a projection can run as several shards, each with a range of the streams (AsyncOptions.ShardCount). What
// the daemon has to know about that: a shard never starts beside the progress of another layout of its projection, and
// one identity belongs to one of the shards.
public partial class JasperFxAsyncDaemon<TOperations, TQuerySession, TProjection>
{
    private const string describeRebuildUnderWay =
        "A rebuild of this projection was started and has not finished, on this node or on another one. Its shards start when it is done. If the rebuild was interrupted, start it again with RebuildProjectionAsync().";

    // The refusals already logged at Warning, by shard. A coordinator asks for every shard without an agent on every
    // pass, and a changed shard count stays until somebody rebuilds the projection.
    private readonly ConcurrentDictionary<string, string> _reportedLayoutRefusals = new();

    // Read on every start, also of a projection with one shard: it may have had ranges before, or have them on a node
    // that is newer than this one
    private async Task<ShardStartException?> findLayoutRefusalAsync(AsyncShard<TOperations, TQuerySession> shard,
        CancellationToken token)
    {
        if (shard.Role != ShardRole.Projection || !_projections.CanRunInSliceRanges) return null;

        var positions = await Database.FetchProjectionPositionsAsync(shard.Name.Name, token).ConfigureAwait(false);

        // First, because the old layout can be gone already while its replacement is still being built
        if (ShardLayout.HasUnfinishedRebuild(shard.Name, positions))
        {
            return new ShardStartException(shard.Name.Identity, describeRebuildUnderWay,
                ShardStartFailureReason.RebuildIncomplete);
        }

        if (ShardLayout.FindOtherWithProgress(shard.Name, positions) is not { } other) return null;

        var changed = new ShardCountChangedException(shard.Name, other);
        return new ShardStartException(shard.Name.Identity, changed.Message, ShardStartFailureReason.ShardCountChanged,
            changed);
    }

    private async Task assertShardLayoutAsync(AsyncShard<TOperations, TQuerySession> shard, CancellationToken token)
    {
        if (await findLayoutRefusalAsync(shard, token).ConfigureAwait(false) is { } refusal) throw refusal;
    }

    // For the starts that report a failure through _lastStartFailures instead of throwing
    private async Task<bool> refuseOtherLayoutAsync(AsyncShard<TOperations, TQuerySession> shard)
    {
        // This daemon's own rebuild has its own, transient, refusal
        if (IsRebuilding(shard.Name)) return false;

        try
        {
            var refusal = await findLayoutRefusalAsync(shard, _cancellation.Token).ConfigureAwait(false);
            if (refusal == null)
            {
                if (!_reportedLayoutRefusals.IsEmpty) _reportedLayoutRefusals.TryRemove(shard.Name.Identity, out _);
                return false;
            }

            var again = _reportedLayoutRefusals.TryGetValue(shard.Name.Identity, out var before) &&
                        before == refusal.Description;
            _reportedLayoutRefusals[shard.Name.Identity] = refusal.Description;

            Logger.Log(again ? LogLevel.Debug : LogLevel.Warning, "Projection shard {Name} is not started. {Reason}",
                shard.Name.Identity, refusal.Description);

            await recordStartFailureAsync(shard.Name.Identity, refusal).ConfigureAwait(false);
            return true;
        }
        catch (Exception e)
        {
            Logger.LogError(e,
                "Error finding out whether projection shard {Name} has the progress of another number of shards. The shard is left stopped, because running it beside them would apply events twice",
                shard.Name.Identity);
            await recordStartFailureAsync(shard.Name.Identity, e).ConfigureAwait(false);
            return true;
        }
    }

    // The projection's one shard, from before it was split into ranges, or null for a shard that is no range. It can
    // have left an unfinished rebuild by identity behind; the ranges themselves never have one.
    private static ShardName? unslicedShardOf(ShardName shard)
        => SliceRange.TryParse(shard.ShardKey, out _)
            ? ShardName.Compose(shard.Name, ShardName.All, shard.TenantId, shard.Version)
            : null;

    // Of a projection's agents, the ones that can have this identity: the one whose range has its stream, and all of
    // them for a projection that is not in ranges
    private SubscriptionAgent[] ownersOf(SubscriptionAgent[] agents, object identity)
    {
        if (!agents.Any(x => SliceRange.TryParse(x.Name.ShardKey, out _))) return agents;
        if (!StreamSlices.TryFor(identity, _store.Registry.StreamIdentity, out var slice)) return agents;

        return agents
            .Where(x => !SliceRange.TryParse(x.Name.ShardKey, out var range) || range.Contains(slice))
            .ToArray();
    }
}
