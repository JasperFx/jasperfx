using ImTools;
using JasperFx.Core;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Definitions;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

// jasperfx#1321: what a rebuild by identity needs of the daemon beyond replaying it: picking the strategy, replacing an
// unfinished plan safely, resuming and abandoning one, and keeping its shard from starting meanwhile.
public partial class JasperFxAsyncDaemon<TOperations, TQuerySession, TProjection>
{
    private const string describeUnfinishedRebuild =
        "A rebuild by identity of this shard was started and has not finished. Finish it with ResumeRebuildAsync(), start over with RebuildProjectionAsync(), or give it up with AbandonRebuildAsync().";

    // An abandoned rebuild left the projection empty at sequence 0. Started there, the shard would read every event
    // as if it were new, side effects included, so only a rebuild gets it going again.
    private const string describeAbandonedRebuild =
        "The rebuild by identity of this shard was abandoned, and what it had written was removed. Started now, the shard would apply every event again from the first one with side effects enabled. Rebuild the projection with RebuildProjectionAsync() instead, which runs no side effects.";

    private static string describeRebuild(RebuildByIdentityStatus status)
        => status.State == RebuildByIdentityState.Abandoned ? describeAbandonedRebuild : describeUnfinishedRebuild;

    // The refusals already logged at Warning, by shard. A coordinator asks for every shard without an agent on every
    // pass, and a rebuild can stay unfinished for a long time.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (RebuildByIdentityState State,
        DateTimeOffset StartedAt, long Ceiling)> _reportedRebuildRefusals = new();

    // Remove a projection's state before it is rebuilt from nothing. An unfinished plan is closed first and dropped, or
    // replaced, only after the documents are gone. Whatever is interrupted in between, nobody can resume a queue whose
    // finished documents were removed, and nobody can start the shard over the documents of half a rebuild.
    private async Task<IReadOnlyDictionary<string, RebuildStrategyDecision>> resetForRebuildAsync(
        IProjectionSource<TOperations, TQuerySession> source, IReadOnlyList<SubscriptionAgent> agents,
        Func<bool, Task> teardown, long ceiling, CancellationToken token)
    {
        var strategies = new Dictionary<string, RebuildStrategyDecision>();
        foreach (var agent in agents)
        {
            var strategy = await decideRebuildStrategyAsync(source, agent.Name, agent.Options, token, ceiling)
                .ConfigureAwait(false);

            // jasperfx#1573: while the old documents are still there
            if (strategy.Effective == RebuildStrategy.ByIdentity &&
                source is CompositeProjection<TOperations, TQuerySession> composite &&
                await composite.DryRunByIdentityAsync(_store, Database, Logger, agent, this, ceiling, token)
                    .ConfigureAwait(false) is { } refused)
            {
                strategy = new RebuildStrategyDecision(strategy.Requested, RebuildStrategy.BySequence,
                    $"A dry run over the newest events was stopped, before anything was removed. {refused}");
            }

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
            await teardown(false).ConfigureAwait(false);
            return strategies;
        }

        var plans = _store.RebuildByIdentitySourceFor(Database);
        foreach (var shard in agents.SelectMany(x => planShardsOf(source, x.Name)))
        {
            await plans.BeginAbandonAsync(shard, token).ConfigureAwait(false);
        }

        // marten#6005: a projection in ranges has no plans, but its one shard can have left one before it was split
        var unsliced = agents.Select(x => unslicedShardOf(x.Name)).FirstOrDefault(x => x != null);
        if (unsliced != null) await plans.BeginAbandonAsync(unsliced, token).ConfigureAwait(false);

        // jasperfx#1571: with the slice index, unless the rebuild reads its identities from it
        var keepSliceIndex = strategies.Values.Any(x => x.FromSliceIndex);
        if (!keepSliceIndex) await forgetCarriedOverAsync(source, agents, token).ConfigureAwait(false);
        await teardown(keepSliceIndex).ConfigureAwait(false);

        if (unsliced != null) await plans.AbandonAsync(unsliced, token).ConfigureAwait(false);

        foreach (var agent in agents)
        {
            var shards = planShardsOf(source, agent.Name);

            // A rebuild by identity replaces the plan itself. Of a composite's members the first one is the first to do
            // that, so its closed plan is what keeps the composite from starting until then.
            var replaced = strategies.TryGetValue(agent.Name.Identity, out var strategy) &&
                           strategy.Effective == RebuildStrategy.ByIdentity
                ? 1
                : 0;

            foreach (var shard in shards.Skip(replaced))
            {
                await plans.AbandonAsync(shard, token).ConfigureAwait(false);
            }

            if (replaced == 0 && isRebuiltWithMembers(source))
            {
                await plans.DeleteInputsAndOutputsAsync(shards, shards, token).ConfigureAwait(false);
            }
        }

        return strategies;
    }

    private async Task<RebuildStrategyDecision> decideRebuildStrategyAsync(
        IProjectionSource<TOperations, TQuerySession> source, ShardName shard, AsyncOptions options,
        CancellationToken token, long? carryOverThrough = null)
    {
        var strategy = RebuildStrategyDecision.For(options, source, _store);
        if (strategy.Effective != RebuildStrategy.ByIdentity) return strategy;

        // The floor is stored, so it is only read when it can matter
        var floor = await options.DetermineRebuildFloorAsync(shard, Database, token).ConfigureAwait(false);
        strategy = RebuildStrategyDecision.For(options, source, _store, floor);

        // jasperfx#1571: before a new rebuild, not when one is resumed
        var carried = strategy.Effective == RebuildStrategy.ByIdentity && carryOverThrough is { } ceiling
            ? await carryOverSliceIndexesAsync(indexesReadBy(source, shard), ceiling, token).ConfigureAwait(false)
            : [];

        // jasperfx#1573: the index of every member that reads one has to be good
        if (strategy.Effective == RebuildStrategy.ByIdentity && source is IRebuiltWithItsMembers composite)
        {
            foreach (var (member, name, grouped) in composite.MembersRebuiltFromSliceIndex(shard))
            {
                var own = await RebuildStrategyDecision.AgainstSliceIndexAsync(strategy, grouped, member, Database, token,
                    carried.GetValueOrDefault(member.Identity)).ConfigureAwait(false);
                if (own.FellBack)
                {
                    return own with { Reason = $"Its member '{name}' can't be rebuilt by identity: {own.Reason}" };
                }

                strategy = own;
            }

            return strategy;
        }

        return strategy.Effective == RebuildStrategy.ByIdentity &&
               source is IHasIdentitySources { IdentitySources.SliceIndex: true } indexed
            ? await RebuildStrategyDecision.AgainstSliceIndexAsync(strategy, indexed, shard, Database, token,
                carried.GetValueOrDefault(shard.Identity)).ConfigureAwait(false)
            : strategy;
    }

    private bool isRebuiltWithMembers(object? source)
        => source is CompositeProjection<TOperations, TQuerySession> && _store.SupportsRebuildByIdentityOfComposites;

    // The shards that have the plans of this shard's rebuild: itself, or a composite's members in the order they are
    // rebuilt (jasperfx#1573)
    private IReadOnlyList<ShardName> planShardsOf(object? source, ShardName shard)
        => isRebuiltWithMembers(source)
            ? ((CompositeProjection<TOperations, TQuerySession>)source!).ConstituentShardNames(shard)
            : [shard];

    // A composite is unfinished as long as one of its members is, and abandoned when one of them is
    private async Task<RebuildByIdentityStatus?> readRebuildStatusAsync(object? source, ShardName shard,
        CancellationToken token)
    {
        if (!isRebuiltWithMembers(source))
        {
            return await Database.ReadRebuildByIdentityStatusAsync(shard, token).ConfigureAwait(false);
        }

        var members = new List<RebuildByIdentityStatus>();
        foreach (var name in planShardsOf(source, shard))
        {
            // One that is done belongs to an earlier rebuild. All members finish together.
            if (await Database.ReadRebuildByIdentityStatusAsync(name, token).ConfigureAwait(false) is
                { IsUnfinished: true } status)
            {
                members.Add(status);
            }
        }

        return RebuildByIdentityStatus.RollUp(shard, members) is { } together ? together with { Shard = shard } : null;
    }

    // Starting a shard over an unfinished rebuild would apply events a second time to every document that is done,
    // because the shard's progression is still at 0. The plan is stored, so this holds after a crash, and on another
    // node while this one rebuilds.
    private async Task<RebuildByIdentityStatus?> findUnfinishedRebuildAsync(
        AsyncShard<TOperations, TQuerySession> shard, CancellationToken token)
    {
        if (shard.Role != ShardRole.Projection || !_store.SupportsRebuildByIdentity) return null;

        // marten#6005: a shard with a range has no plan of its own. An unfinished one of the projection's one shard, from
        // before it was split, leaves the same half-built documents.
        _projections.TryFindProjection(shard.Name.Name, out var source);
        var status = await readRebuildStatusAsync(source, unslicedShardOf(shard.Name) ?? shard.Name, token)
            .ConfigureAwait(false);
        return status is { IsUnfinished: true } ? status : null;
    }

    private async Task assertNoUnfinishedRebuildAsync(AsyncShard<TOperations, TQuerySession> shard,
        CancellationToken token)
    {
        if (await findUnfinishedRebuildAsync(shard, token).ConfigureAwait(false) is { } status)
        {
            throw new ShardStartException(shard.Name.Identity, describeRebuild(status),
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
            // Read on every start. Another node can finish, start over or abandon the rebuild, and this one only
            // learns of it from the stored plan.
            var status = await findUnfinishedRebuildAsync(shard, _cancellation.Token).ConfigureAwait(false);
            if (status == null)
            {
                if (!_reportedRebuildRefusals.IsEmpty) _reportedRebuildRefusals.TryRemove(shard.Name.Identity, out _);
                return false;
            }

            // A Warning once for each state the plan is found in, and Debug for every later pass over the same one
            var reported = (status.State, status.StartedAt, status.Ceiling);
            var again = _reportedRebuildRefusals.TryGetValue(shard.Name.Identity, out var before) &&
                        before == reported;
            _reportedRebuildRefusals[shard.Name.Identity] = reported;

            Logger.Log(again ? LogLevel.Debug : LogLevel.Warning,
                "Projection shard {Name} is not started: its rebuild by identity is {State} with {Completed} of {Total} identities done. {Reason}",
                shard.Name.Identity, status.State, status.Completed + status.Failed, status.Total,
                describeRebuild(status));

            await recordStartFailureAsync(shard.Name.Identity, new ShardStartException(shard.Name.Identity,
                describeRebuild(status), ShardStartFailureReason.RebuildIncomplete)).ConfigureAwait(false);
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

    // After a start that left no agent: throw when it was refused on purpose. Every start by name comes through here,
    // whether it asked with a ShardName or with its text. A shard that has an agent, or that this daemon is rebuilding
    // right now, is no refusal, and what is recorded for it may be older.
    private void throwIfRefused(ShardName name)
    {
        if (_agents.TryFind(name.Identity, out _)) return;
        if (isHeldForSwitch(name)) throw switchingRefusal(name);
        if (IsRebuilding(name)) return;
        if (!_lastStartFailures.TryFind(name.Identity, out var cause) ||
            cause is not ShardStartException { WasReportedByDaemon: true } refusal)
        {
            return;
        }

        // A new exception for every caller, as for any other failed start
        if (refusal.InnerException is ProjectionDefinitionChangedException changed)
        {
            throw new ShardStartException(name.Identity, changed.Message, refusal.Reason, changed);
        }

        // jasperfx#1572
        if (refusal.Reason is ShardStartFailureReason.Switching or ShardStartFailureReason.DefinitionChanged)
        {
            throw new ShardStartException(name.Identity, refusal.Description, refusal.Reason);
        }

        if (_reportedLayoutRefusals.TryGetValue(name.Identity, out var layout) && layout == refusal.Description)
        {
            throw refusal.InnerException == null
                ? new ShardStartException(name.Identity, layout, refusal.Reason)
                : new ShardStartException(name.Identity, layout, refusal.Reason, refusal.InnerException);
        }

        var abandoned = _reportedRebuildRefusals.TryGetValue(name.Identity, out var reported) &&
                        reported.State == RebuildByIdentityState.Abandoned;
        throw new ShardStartException(name.Identity, abandoned ? describeAbandonedRebuild : describeUnfinishedRebuild,
            ShardStartFailureReason.RebuildIncomplete);
    }

    // marten#6006: what each shard was last refused with by a store that tracks definitions, logged at Warning once.
    // Like an unfinished rebuild it can stay that way for days while a coordinator keeps asking.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _reportedDefinitionRefusals =
        new();

    // Under the registry lock, like everything that writes _lastStartFailures
    private void recordDefinitionRefusal(ShardName name, ProjectionDefinitionChangedException refusal)
    {
        var again = _reportedDefinitionRefusals.TryGetValue(name.Identity, out var before) &&
                    before == refusal.Description;
        _reportedDefinitionRefusals[name.Identity] = refusal.Description;

        Logger.Log(again ? LogLevel.Debug : LogLevel.Warning,
            "Projection shard {Name} is not started: the event store refused it. {Reason}", name.Identity,
            refusal.Message);

        _lastStartFailures = _lastStartFailures.AddOrUpdate(name.Identity,
            new ShardStartException(name.Identity, refusal.Message, ShardStartFailureReason.DefinitionChanged,
                refusal));
    }

    public Task ResumeRebuildAsync(string projectionName, string? tenantId, CancellationToken token)
        => ResumeRebuildAsync(projectionName, tenantId, 5.Minutes(), token);

    public async Task ResumeRebuildAsync(string projectionName, string? tenantId, TimeSpan shardTimeout,
        CancellationToken token)
    {
        var source = findProjectionForRebuild(projectionName);
        await assertReleasedAsync(source, token).ConfigureAwait(false);

        await assertNoCopyIsBuiltAsync(source.Name, source.Version, token).ConfigureAwait(false);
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
                    $"The rebuild by identity of '{shard.Name.Identity}' was abandoned and can't be resumed: what it had written was removed. Start over with {nameof(RebuildProjectionAsync)}().");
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

        // marten#6006: every plan that was unfinished is done now, or the replay above threw. Reported for each
        // tenant slot that was resumed, and with no tenant for the store-global shard. Under per-tenant partitioning
        // a resume cannot say that the whole store was rebuilt: the rebuild that was interrupted may never have
        // reached the tenants after the one it stopped at.
        foreach (var tenant in unfinished.Select(x => x.Shard.Name.TenantId).Distinct().ToArray())
        {
            await reportRebuiltAsync(source.Name, tenant, token).ConfigureAwait(false);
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
            var shards = planShardsOf(source, shard.Name);
            foreach (var name in shards) await plans.BeginAbandonAsync(name, token).ConfigureAwait(false);

            if (isRebuiltWithMembers(source))
            {
                await plans.DeleteInputsAndOutputsAsync(shards, shards, token).ConfigureAwait(false);
            }

            // jasperfx#1571: the slice index is still what the projection's events were grouped into, and it is what the
            // next rebuild may want to go by
            if ((source is IHasIdentitySources { IdentitySources.SliceIndex: true } ||
                 source is IRebuiltWithItsMembers composite && isRebuiltWithMembers(source) &&
                 composite.MembersRebuiltFromSliceIndex(shard.Name).Count > 0) &&
                _store.SupportsRebuildByIdentityFor(IdentityAccessClass.SliceIndex))
            {
                await _store.TeardownKeepingSliceIndexAsync(Database, source.Name, shard.Name.TenantId, token)
                    .ConfigureAwait(false);
            }
            else if (shard.Name.TenantId != null)
            {
                await _store.DeleteProjectionProgressAsync(Database, source.Name, shard.Name.TenantId, token)
                    .ConfigureAwait(false);
            }
            else
            {
                await _store.TeardownExistingProjectionStateAsync(Database, source.Name, token).ConfigureAwait(false);
            }

            // The plan stays, abandoned, and keeps the shard from starting until the projection is rebuilt. Without
            // it the next start, which a coordinator makes within seconds, would read every event from the first
            // one in continuous mode and run every side effect again.
            Logger.LogWarning(
                "Abandoned the rebuild by identity of {Shard}. The projection is empty, and its shard does not start until the projection is rebuilt with RebuildProjectionAsync()",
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
                var status = await readRebuildStatusAsync(source, name, token).ConfigureAwait(false);
                if (status is { IsUnfinished: true }) unfinished.Add((shard with { Name = name }, status));
            }
        }

        return unfinished;
    }
}
