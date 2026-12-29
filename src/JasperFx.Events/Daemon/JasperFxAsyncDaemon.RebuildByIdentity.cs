using JasperFx.Core;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

// jasperfx#1321: what a rebuild by identity needs of the daemon beyond replaying it: picking the strategy, replacing an
// unfinished plan safely, resuming and abandoning one, and keeping its shard from starting meanwhile.
public partial class JasperFxAsyncDaemon<TOperations, TQuerySession, TProjection>
{
    private const string describeUnfinishedRebuild =
        "A rebuild by identity of this shard was started and has not finished. Finish it with ResumeRebuildAsync(), start over with RebuildProjectionAsync(), or give it up with AbandonRebuildAsync().";

    // Remove a projection's state before it is rebuilt from nothing. An unfinished plan is closed first and dropped, or
    // replaced, only after the documents are gone. Whatever is interrupted in between, nobody can resume a queue whose
    // finished documents were removed, and nobody can start the shard over the documents of half a rebuild.
    private async Task<IReadOnlyDictionary<string, RebuildStrategyDecision>> resetForRebuildAsync(
        IProjectionSource<TOperations, TQuerySession> source, IReadOnlyList<SubscriptionAgent> agents,
        Func<Task> teardown, CancellationToken token)
    {
        var strategies = new Dictionary<string, RebuildStrategyDecision>();
        foreach (var agent in agents)
        {
            var strategy = await decideRebuildStrategyAsync(source, agent.Name, agent.Options, token)
                .ConfigureAwait(false);

            // Nothing to report where nobody asked
            if (strategy.Requested == RebuildStrategy.ByIdentity) strategies[agent.Name.Identity] = strategy;

            if (strategy.FellBack)
            {
                Logger.LogInformation("Projection shard {Shard} is rebuilt by sequence, not by identity. {Reason}",
                    agent.Name.Identity, strategy.Reason);
            }
        }

        if (!_store.SupportsRebuildByIdentity)
        {
            await teardown().ConfigureAwait(false);
            return strategies;
        }

        var plans = _store.RebuildByIdentitySourceFor(Database);
        foreach (var agent in agents)
        {
            await plans.BeginAbandonAsync(agent.Name, token).ConfigureAwait(false);
        }

        await teardown().ConfigureAwait(false);

        foreach (var agent in agents)
        {
            // A rebuild by identity replaces the plan itself
            if (strategies.TryGetValue(agent.Name.Identity, out var strategy) &&
                strategy.Effective == RebuildStrategy.ByIdentity)
            {
                continue;
            }

            await plans.AbandonAsync(agent.Name, token).ConfigureAwait(false);
        }

        return strategies;
    }

    private async Task<RebuildStrategyDecision> decideRebuildStrategyAsync(
        IProjectionSource<TOperations, TQuerySession> source, ShardName shard, AsyncOptions options,
        CancellationToken token)
    {
        var strategy = RebuildStrategyDecision.For(options, source, _store);
        if (strategy.Effective != RebuildStrategy.ByIdentity) return strategy;

        // The floor is stored, so it is only read when it can matter
        var floor = await options.DetermineRebuildFloorAsync(shard, Database, token).ConfigureAwait(false);
        return RebuildStrategyDecision.For(options, source, _store, floor);
    }

    // Starting a shard over an unfinished rebuild would apply events a second time to every document that is done,
    // because the shard's progression is still at 0. The plan is stored, so this holds after a crash, and on another
    // node while this one rebuilds.
    private async Task<bool> hasUnfinishedRebuildAsync(AsyncShard<TOperations, TQuerySession> shard,
        CancellationToken token)
    {
        if (shard.Role != ShardRole.Projection || !_store.SupportsRebuildByIdentity) return false;

        var status = await Database.ReadRebuildByIdentityStatusAsync(shard.Name, token).ConfigureAwait(false);
        return status is { IsUnfinished: true };
    }

    private async Task assertNoUnfinishedRebuildAsync(AsyncShard<TOperations, TQuerySession> shard,
        CancellationToken token)
    {
        if (await hasUnfinishedRebuildAsync(shard, token).ConfigureAwait(false))
        {
            throw new ShardStartException(shard.Name.Identity, describeUnfinishedRebuild,
                ShardStartFailureReason.RebuildIncomplete);
        }
    }

    // For the starts that report a failure through _lastStartFailures instead of throwing
    private async Task<bool> refuseUnfinishedRebuildAsync(AsyncShard<TOperations, TQuerySession> shard)
    {
        // This daemon's own rebuild has its own, transient, refusal
        if (IsRebuilding(shard.Name)) return false;

        try
        {
            await assertNoUnfinishedRebuildAsync(shard, _cancellation.Token).ConfigureAwait(false);
            return false;
        }
        catch (ShardStartException e)
        {
            Logger.LogWarning("Projection shard {Name} is not started. {Reason}", shard.Name.Identity,
                describeUnfinishedRebuild);
            await recordStartFailureAsync(shard.Name.Identity, e).ConfigureAwait(false);
            return true;
        }
        catch (Exception e)
        {
            Logger.LogError(e,
                "Error finding out whether projection shard {Name} has an unfinished rebuild. The shard is left stopped, because running it over one would apply events twice",
                shard.Name.Identity);
            await recordStartFailureAsync(shard.Name.Identity, e).ConfigureAwait(false);
            return true;
        }
    }

    public Task ResumeRebuildAsync(string projectionName, string? tenantId, CancellationToken token)
        => ResumeRebuildAsync(projectionName, tenantId, 5.Minutes(), token);

    public async Task ResumeRebuildAsync(string projectionName, string? tenantId, TimeSpan shardTimeout,
        CancellationToken token)
    {
        var source = findProjectionForRebuild(projectionName);
        await assertReleasedAsync(source, token).ConfigureAwait(false);

        using var claim = claimRebuild(source.Name, tenantId);

        var unfinished = await findUnfinishedRebuildsAsync(source, tenantId, token).ConfigureAwait(false);
        if (unfinished.Count == 0)
        {
            throw new InvalidOperationException(
                $"Projection '{projectionName}' has no unfinished rebuild by identity to resume{(tenantId == null ? "" : $" for tenant '{tenantId}'")} in database {Database.Identifier}. Start one with {nameof(RebuildProjectionAsync)}().");
        }

        var strategies = new Dictionary<string, RebuildStrategyDecision>();
        foreach (var (shard, status) in unfinished)
        {
            if (status.State == RebuildByIdentityState.Abandoned)
            {
                throw new InvalidOperationException(
                    $"The rebuild by identity of '{shard.Name.Identity}' was abandoned and can't be resumed. Start over with {nameof(RebuildProjectionAsync)}(), or finish abandoning it with {nameof(AbandonRebuildAsync)}().");
            }

            var strategy = await decideRebuildStrategyAsync(source, shard.Name, shard.Options, token)
                .ConfigureAwait(false);
            if (strategy.Effective != RebuildStrategy.ByIdentity)
            {
                throw new InvalidOperationException(
                    $"The unfinished rebuild of '{shard.Name.Identity}' went by identity, and now this projection rebuilds by sequence. {strategy.Reason} Start over with {nameof(RebuildProjectionAsync)}().");
            }

            strategies[shard.Name.Identity] = strategy;
        }

        await stopForRebuildAsync(source.Name, tenantId).ConfigureAwait(false);

        await Parallel.ForEachAsync(unfinished,
            new ParallelOptions
            {
                CancellationToken = token,

                // The shared budget bounds what replays at once, as for a rebuild of every tenant
                MaxDegreeOfParallelism = MaxConcurrentRebuildsPerDatabase is { } max and > 0 ? max : 1
            },
            async (rebuild, ct) =>
            {
                var shard = rebuild.Shard;

                // Only for a plan whose seeding was interrupted, which is seeded again. Any other keeps its ceiling.
                long ceiling;
                if (shard.Name.TenantId != null)
                {
                    ceiling = await findRebuildCeilingAsync(shard.Name.TenantId).ConfigureAwait(false);
                }
                else
                {
                    await _highWater.CheckNowAsync().ConfigureAwait(false);
                    ceiling = Tracker.HighWaterMark;
                }

                var agent = buildAgentForShard(shard);
                Tracker.MarkAsRestarted(agent.Name);
                await rebuildAgent(agent, ceiling, shardTimeout, strategies[shard.Name.Identity], ct)
                    .ConfigureAwait(false);
                await drainRebuildAgentsAsync([agent], shardTimeout).ConfigureAwait(false);
            }).ConfigureAwait(false);

        // As a store-wide rebuild of an inline projection does
        if (source.Lifecycle == ProjectionLifecycle.Inline && tenantId == null)
        {
            await _store.DeleteProjectionProgressAsync(Database, source.Name, token).ConfigureAwait(false);
        }
    }

    public async Task AbandonRebuildAsync(string projectionName, string? tenantId, CancellationToken token)
    {
        var source = findProjectionForRebuild(projectionName);
        using var claim = claimRebuild(source.Name, tenantId);

        var unfinished = await findUnfinishedRebuildsAsync(source, tenantId, token).ConfigureAwait(false);
        if (unfinished.Count == 0) return;

        await stopForRebuildAsync(source.Name, tenantId).ConfigureAwait(false);

        var plans = _store.RebuildByIdentitySourceFor(Database);
        foreach (var (shard, _) in unfinished)
        {
            // The same order as before a rebuild, see resetForRebuildAsync
            await plans.BeginAbandonAsync(shard.Name, token).ConfigureAwait(false);

            if (shard.Name.TenantId != null)
            {
                await _store.DeleteProjectionProgressAsync(Database, source.Name, shard.Name.TenantId, token)
                    .ConfigureAwait(false);
            }
            else
            {
                await _store.TeardownExistingProjectionStateAsync(Database, source.Name, token).ConfigureAwait(false);
            }

            await plans.AbandonAsync(shard.Name, token).ConfigureAwait(false);

            Logger.LogWarning(
                "Abandoned the rebuild by identity of {Shard}. The projection is empty, and starts from the first event with side effects enabled if it is started now",
                shard.Name.Identity);
        }
    }

    private IProjectionSource<TOperations, TQuerySession> findProjectionForRebuild(string projectionName)
    {
        if (!_store.SupportsRebuildByIdentity)
        {
            throw new NotSupportedException(
                $"The event store {_store.GetType().FullName} does not rebuild projections by identity.");
        }

        return _projections.TryFindProjection(projectionName, out var source)
            ? source
            : throw new ArgumentOutOfRangeException(nameof(projectionName),
                $"No registered projection matches the name '{projectionName}'. Available names are {_projections.AllProjectionNames().Join(", ")}");
    }

    private Task stopForRebuildAsync(string projectionName, string? tenantId)
        => tenantId == null
            ? stopRunningAgents(projectionName)
            : stopRunningAgentsForTenant(projectionName, tenantId);

    private async Task<List<(AsyncShard<TOperations, TQuerySession> Shard, RebuildByIdentityStatus Status)>>
        findUnfinishedRebuildsAsync(IProjectionSource<TOperations, TQuerySession> source, string? tenantId,
            CancellationToken token)
    {
        await Database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        // The store-global shard too: under tenant partitioning that is where a rebuild runs before there are tenants
        var tenants = new List<string?> { tenantId };
        if (tenantId == null && _tenantHighWater != null && Database is ICrossTenantRebuildSource crossTenantSource)
        {
            tenants.AddRange(await crossTenantSource.FindRebuildTenantsAsync(source.Name, token).ConfigureAwait(false));
        }

        var unfinished = new List<(AsyncShard<TOperations, TQuerySession>, RebuildByIdentityStatus)>();
        foreach (var shard in source.Shards())
        {
            foreach (var tenant in tenants)
            {
                var name = tenant == null ? shard.Name : shard.Name.ForTenant(tenant);
                var status = await Database.ReadRebuildByIdentityStatusAsync(name, token).ConfigureAwait(false);
                if (status is { IsUnfinished: true }) unfinished.Add((shard with { Name = name }, status));
            }
        }

        return unfinished;
    }
}
