using System.Collections.Concurrent;
using System.Diagnostics;
using ImTools;
using JasperFx.Core;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

// marten#6420: two versions of one projection in this database. Exactly one of them performs the side effects of a shard,
// which is stored with the progress of both (SideEffectRight). This decides when that moves, and it is the only thing
// that compares the two: it looks at no other database than its own.
public partial class JasperFxAsyncDaemon<TOperations, TQuerySession, TProjection>
{
    // The shard that performs the side effects -> the one that follows it on this node
    private readonly ConcurrentDictionary<string, string> _followers = new();

    // A caller that catches up runs every shard to the end by itself, without any agent that keeps running
    private bool _catchingUp;

    // marten#6420: to catch up, the version with the side effects goes first, because the other one never passes it. It
    // may hand them over at the end of that, and then the one that waited can go on.
    private async Task catchUpVersionsAsync(Func<IReadOnlyList<AsyncShard<TOperations, TQuerySession>>, Task> catchUp,
        CancellationToken token)
    {
        var shards = await releasedShardsAsync(token).ConfigureAwait(false);
        if (_store.ProjectionRollouts is not { } rollouts)
        {
            await catchUp(shards).ConfigureAwait(false);
            return;
        }

        await rollouts.EnsureReadAsync(token).ConfigureAwait(false);
        await catchUp(shards.OrderBy(x => x.PriorVersion == null ? 0 : 1).ToArray()).ConfigureAwait(false);

        var versions = shards.Where(x => rollouts.PairsOf(x.Name).Count > 0).ToArray();
        if (versions.Length == 0) return;

        _catchingUp = true;
        try
        {
            for (var i = 0; i < 2; i++)
            {
                // One that waited for the other, or one that has the side effects from now on
                for (var j = 0; j < 2; j++)
                {
                    await compareOnceAsync(token, versions.Select(x => x.Name)).ConfigureAwait(false);
                    await rollouts.SettleAsync(token).ConfigureAwait(false);
                }

                if (i == 0) await catchUp(versions).ConfigureAwait(false);
            }
        }
        finally
        {
            _catchingUp = false;
        }
    }

    private readonly SemaphoreSlim _comparingOnce = new(1, 1);
    private readonly Dictionary<string, WatchedShard> _watchedShards = new();
    private readonly object _versionsLock = new();
    private CancellationTokenSource? _comparing;
    private Task _comparison = Task.CompletedTask;
    private volatile TaskCompletionSource _compareNow = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // One read serves all the tenant shards that start together
    private readonly ConcurrentDictionary<string, (long ReadAt, Task<IReadOnlyList<ProjectionPosition>> Positions)> _positions = new();

    private async Task<SideEffectStanding?> findSideEffectsAsync(ShardName name, CancellationToken token,
        bool mayShare = false)
    {
        if (_store.ProjectionRollouts is not { } rollouts) return null;

        if (!await rollouts.EnsureReadAsync(token).ConfigureAwait(false))
        {
            // Whoever commits next to another version is stopped by the epoch in its progress row, and asks again. That
            // needs a row. Without one it could be the version that everybody else has left behind.
            var stored = await sharedPositionsAsync(name.Name).ConfigureAwait(false);
            if (find(stored, name) is not { Sequence: > 0 })
            {
                throw new InvalidOperationException(
                    $"{name.Identity} has no progress in database {Database.Identifier}, and the rollout state of the store, which tells whether another version has the side effects, can't be read");
            }
        }

        if (rollouts.PairsOf(name).Count == 0) return null;

        if (!mayShare) _positions.TryRemove(name.Name, out _);
        var versions = versionsOf(name, await sharedPositionsAsync(name.Name).ConfigureAwait(false));
        var owner = rollouts.OwnerOf(name, versions);
        var standing = ProjectionVersionPair.StandingOf(name, owner, versions);

        if (standing.Silent) _followers[at(name, owner).Identity] = name.Identity;
        _followers.TryRemove(name.Identity, out var follower);
        if (!standing.Silent && follower != null) _followers[name.Identity] = follower;

        return standing;
    }

    private static ShardName at(ShardName name, uint version)
        => ShardName.Compose(name.Name, name.ShardKey, name.TenantId, version);

    private static ProjectionPosition? find(IReadOnlyList<ProjectionPosition> positions, ShardName name)
        => positions.FirstOrDefault(x => x.Name.Identity == name.Identity);

    // The same shard, in every version
    private static IReadOnlyList<ProjectionPosition> versionsOf(ShardName name, IReadOnlyList<ProjectionPosition> positions)
        => positions.Where(x => x.Name.ShardKey == name.ShardKey && x.Name.TenantId == name.TenantId).ToArray();

    // Being a moment old does no harm: the position of the other version only goes up, and an epoch that has changed
    // since makes the first commit fail
    private Task<IReadOnlyList<ProjectionPosition>> sharedPositionsAsync(string projectionName)
        => _positions.AddOrUpdate(projectionName, readPositions,
            (name, last) => last.Positions.IsFaulted || last.Positions.IsCanceled
                                                     || Stopwatch.GetElapsedTime(last.ReadAt) > TimeSpan.FromSeconds(1)
                ? readPositions(name)
                : last).Positions;

    // A shard that is about to start with what was read before has to ask again
    private void forgetPositions(string projectionName)
    {
        _positions.TryRemove(projectionName, out _);
        Interlocked.Increment(ref _sideEffectMoves);
    }

    private (long, Task<IReadOnlyList<ProjectionPosition>>) readPositions(string projectionName)
        => (Stopwatch.GetTimestamp(), Database.FetchProjectionPositionsAsync(projectionName, _cancellation.Token));

    private int _sideEffectMoves;

    // The version with the side effects committed a page on this node, so the one that follows it hears it right away
    private void tellFollower(ShardState state)
    {
        if (state.Action == ShardAction.Stopped && _comparing == null
                                                && state.Failure?.Category == ShardFailureCategory.ProgressionOutOfOrder)
        {
            _ = noticeVersionsAsync();
            return;
        }

        if (_followers.IsEmpty || state.Action != ShardAction.Updated || state.Mode == ShardMode.rebuilding) return;

        if (_followers.TryGetValue(state.ShardName, out var follower)
            && _agents.TryFind(follower, out var agent) && agent is SubscriptionAgent silent)
        {
            silent.MarkOwnerPosition(state.Sequence);
        }
    }

    // The version with the side effects goes on elsewhere, and nobody here tells its follower how far it is any more
    private void lookForStoppedOwner(string shardIdentity)
    {
        if (!_followers.ContainsKey(shardIdentity)) return;

        lock (_versionsLock) _compareNow.TrySetResult();
    }

    // This application started when there was only one version. Another one came along since, and took over
    private async Task noticeVersionsAsync()
    {
        if (_store.ProjectionRollouts is not { } rollouts) return;

        try
        {
            await rollouts.ReadAgainAsync(_cancellation.Token).ConfigureAwait(false);
            if (CurrentAgents().Any(x => rollouts.PairsOf(x.Name).Count > 0)) compareVersions();
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "Could not find out whether database {Database} has other versions of its projections",
                Database.Identifier);
        }
    }

    // From the moment an agent of one of two versions runs here
    private void compareVersions()
    {
        lock (_versionsLock)
        {
            if (_disposed) return;

            _store.ProjectionRollouts!.Watch(true);
            if (_comparing == null)
            {
                _comparing = new CancellationTokenSource();
                var token = _comparing.Token;
                _comparison = Task.Run(() => compareVersionsAsync(token), CancellationToken.None);
            }

            _compareNow.TrySetResult();
        }
    }

    private async Task stopComparingVersionsAsync()
    {
        Task comparison;
        lock (_versionsLock)
        {
            if (_comparing == null) return;

            _comparing.Cancel();
            _comparing.Dispose();
            _comparing = null;
            comparison = _comparison;
        }

        await comparison.ConfigureAwait(false);
    }

    private async Task compareVersionsAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                // Agents start in numbers, so let the others come along
                await Task.Delay(100.Milliseconds(), token).ConfigureAwait(false);
                _compareNow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                var pause = _projections.VersionComparisonTime;
                try
                {
                    pause = await compareOnceAsync(token).ConfigureAwait(false);
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    Logger.LogWarning(e, "Could not compare the versions of the projections in database {Database}",
                        Database.Identifier);
                }

                await Task.WhenAny(_compareNow.Task, Task.Delay(pause, token)).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (token.IsCancellationRequested)
        {
            Logger.LogDebug(e, "Stopped comparing the versions of the projections in database {Database}",
                Database.Identifier);
        }
    }

    // One query for each projection that has two versions
    private async Task<TimeSpan> compareOnceAsync(CancellationToken token, IEnumerable<ShardName>? among = null)
    {
        await _comparingOnce.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await compareAsync(among ?? CurrentAgents().Select(x => x.Name), token).ConfigureAwait(false);
        }
        finally
        {
            _comparingOnce.Release();
        }
    }

    private async Task<TimeSpan> compareAsync(IEnumerable<ShardName> among, CancellationToken token)
    {
        var rollouts = _store.ProjectionRollouts!;
        var slow = _projections.VersionComparisonTime * 6;
        var pause = slow;

        var pairs = among.SelectMany(rollouts.PairsOf).Distinct().ToArray();
        foreach (var pair in pairs)
        {
            var stored = rollouts.StateOf(ShardName.Compose(pair.ProjectionName, version: pair.Next));

            // Waits for something, so there is nothing of it yet
            if (stored == null && rollouts.IsHeld(ShardName.Compose(pair.ProjectionName, version: pair.Next))) continue;

            var state = stored ?? ProjectionRolloutState.Building;

            var readAt = Stopwatch.GetTimestamp();
            var positions = await Database.FetchProjectionPositionsAsync(pair.ProjectionName, token)
                .ConfigureAwait(false);

            var shards = new List<WatchedShard>();
            foreach (var (prior, next) in await shardsOfAsync(pair, positions, token).ConfigureAwait(false))
            {
                var version = rollouts.OwnerOf(next.Name, versionsOf(next.Name, positions));
                var owner = find(positions, at(next.Name, version)) ?? new ProjectionPosition(at(next.Name, version), 0);
                var shard = observe(pair, state, prior, next, owner, rollouts);
                shards.Add(shard);

                if (IsRebuilding(prior.Name) || IsRebuilding(next.Name)) continue;

                if (shard.Situation.Decide() is { } move && mayMove(shard, move))
                {
                    await moveSideEffectsAsync(shard, move, token).ConfigureAwait(false);
                    pause = min(pause, 1.Seconds());
                }
                else
                {
                    await restartIfOutdatedAsync(prior, state, token).ConfigureAwait(false);
                    await restartIfOutdatedAsync(next, state, token).ConfigureAwait(false);
                    pause = min(pause, keepUp(shard));
                }
            }

            if (state != ProjectionRolloutState.Held && pair.RunsNext) report(pair, shards, rollouts, readAt);
            if (state is ProjectionRolloutState.Building or ProjectionRolloutState.CaughtUp)
            {
                pause = min(pause, _projections.VersionComparisonTime);
            }
        }

        return pause;
    }

    private static TimeSpan min(TimeSpan one, TimeSpan other) => one < other ? one : other;

    // The other version may run on another node, and then the progress row is the only thing that tells how far it is
    private TimeSpan keepUp(WatchedShard shard)
    {
        var owner = shard.Situation.Owner;
        var pause = TimeSpan.MaxValue;
        foreach (var silent in new[] { shard.Situation.Prior, shard.Situation.Next })
        {
            if (silent.Name.Version == owner.Name.Version
                || !_agents.TryFind(silent.Name.Identity, out var agent) || agent is not SubscriptionAgent follower)
            {
                continue;
            }

            follower.MarkOwnerPosition(owner.Sequence);
            if (!_agents.TryFind(owner.Name.Identity, out _))
            {
                pause = min(1.Seconds(), _projections.VersionComparisonTime);
            }
        }

        return pause;
    }

    // What there is to compare: every shard with progress in one of the versions, and every one that runs here. The rows
    // of a tenant that is gone stay behind, and no version will ever get further there.
    private async Task<IReadOnlyList<(ProjectionPosition Prior, ProjectionPosition Next)>> shardsOfAsync(
        ProjectionVersionPair pair, IReadOnlyList<ProjectionPosition> positions, CancellationToken token)
    {
        var stored = positions.ToDictionary(x => x.Name.Identity);
        var local = CurrentAgents().Select(x => x.Name).Where(x => x.Name == pair.ProjectionName)
            .Where(x => x.Version == pair.Prior || x.Version == pair.Next)
            .Select(pair.NextOf).ToArray();
        var names = positions.Select(x => x.Name).Where(x => x.Version == pair.Prior || x.Version == pair.Next)
            .Select(pair.NextOf)
            .Concat(local)
            .DistinctBy(x => x.Identity)
            .ToArray();

        if (_tenantHighWater != null && Database is ICrossTenantRebuildSource tenanted
                                     && names.Any(x => local.All(y => y.Identity != x.Identity)))
        {
            var tenants = (await tenanted.FindRebuildTenantsAsync(pair.ProjectionName, token).ConfigureAwait(false))
                .ToHashSet();

            // Without tenants the store-global shard is the one that runs
            names = names.Where(x => local.Any(y => y.Identity == x.Identity)
                                     || (x.TenantId == null ? tenants.Count == 0 : tenants.Contains(x.TenantId)))
                .ToArray();
        }

        return names.Select(x => (positionOf(pair.PriorOf(x)), positionOf(x))).ToArray();

        ProjectionPosition positionOf(ShardName name) => stored.GetValueOrDefault(name.Identity) ?? new ProjectionPosition(name, 0);
    }

    private WatchedShard observe(ProjectionVersionPair pair, ProjectionRolloutState state, ProjectionPosition prior,
        ProjectionPosition next, ProjectionPosition owner, ProjectionRollouts rollouts)
    {
        var now = _store.TimeProvider.GetUtcNow();
        var key = $"{prior.Name.Identity} {next.Name.Identity}";
        if (!_watchedShards.TryGetValue(key, out var shard))
        {
            _watchedShards[key] = shard = new WatchedShard { PriorBefore = prior.Sequence, BehindSince = now };
        }

        var nextOwns = owner.Name.Version == pair.Next;
        var highWater = highWaterOf(owner.Name);
        if (shard.Owner != owner.Name.Identity || shard.OwnerPosition != owner.Sequence || owner.Sequence >= highWater)
        {
            shard.Owner = owner.Name.Identity;
            shard.OwnerPosition = owner.Sequence;
            shard.StuckSince = now;
        }

        // It takes over a moment behind the prior version, but should be past it right after that
        if (!nextOwns || next.Sequence >= prior.Sequence) shard.BehindSince = now;

        var patience = now - _projections.VersionTakeoverTime;
        shard.Situation = new ProjectionVersionSituation(pair, state, prior, next, owner)
        {
            PriorIsLocal = _catchingUp ? pair.RunsPrior : isRunning(prior.Name),
            NextIsLocal = _catchingUp ? pair.RunsNext : isRunning(next.Name),
            PriorIsAlive = rollouts.IsAlive(pair.ProjectionName, pair.Prior),
            NextIsAlive = rollouts.IsAlive(pair.ProjectionName, pair.Next),
            PriorIsFirst = rollouts.IsFirst(pair.ProjectionName, pair.Prior),
            OwnerIsAlive = rollouts.Registers(pair.ProjectionName, owner.Name.Version) ||
                           rollouts.IsAlive(pair.ProjectionName, owner.Name.Version),
            OwnerIsStuck = shard.StuckSince <= patience || shard.BehindSince <= patience,
            NextHasCaughtUp = next.Sequence >= Math.Min(shard.PriorBefore, prior.Sequence)
        };
        shard.PriorBefore = prior.Sequence;

        return shard;
    }

    // An agent whose page was refused stops itself, and is still the one that has this shard
    private bool isRunning(ShardName name)
        => _agents.TryFind(name.Identity, out var agent)
           && (agent.Status == AgentStatus.Running || agent.Failure?.Category == ShardFailureCategory.ProgressionOutOfOrder);

    private long highWaterOf(ShardName name)
        => _tenantHighWater != null && name.TenantId != null
            ? _tenantHighWater.CeilingFor(name.TenantId) ?? 0
            : HighWaterMark();

    // A new version that keeps failing where it has to perform the side effects would hold up the prior one, and its
    // readers, every time it gets them back. So it gets them back less and less often.
    private bool mayMove(WatchedShard shard, SideEffectMove move)
        => move.To.Version != shard.Situation.Pair.Next || !shard.Situation.Pair.RunsPrior
                                                        || _store.TimeProvider.GetUtcNow() >= shard.NotBefore;

    private async Task moveSideEffectsAsync(WatchedShard shard, SideEffectMove move, CancellationToken token)
    {
        var situation = shard.Situation;
        var restart = new List<ShardName>();
        bool moved;

        await _semaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Not needed to get it right, but a page that is on its way now would be refused and done again
            foreach (var name in new[] { move.From, move.To })
            {
                if (!_agents.TryFind(name.Identity, out _)) continue;

                restart.Add(name);
                await stopIfRunningAsync(name.Identity).ConfigureAwait(false);
            }

            moved = await Database.TryMoveSideEffectsAsync(move, token).ConfigureAwait(false);
        }
        finally
        {
            // Also when it failed, because then it is anybody's guess
            forgetPositions(move.From.Name);
            _semaphore.Release();
        }

        if (moved && move.Settle)
        {
            Logger.LogInformation("{Name} in database {Database} goes on as if {Next} was never there",
                move.To.Identity, Database.Identifier, move.From.Identity);
        }
        else if (moved)
        {
            Logger.LogInformation("The side effects of {From} in database {Database} are handed over to {To}",
                move.From.Identity, Database.Identifier, move.To.Identity);

            if (situation.NextOwns && situation.Pair.RunsNext)
            {
                shard.Setbacks = Math.Min(shard.Setbacks + 1, 6);
                shard.NotBefore = _store.TimeProvider.GetUtcNow() +
                                  _projections.VersionTakeoverTime * Math.Pow(2, shard.Setbacks);

                if (situation.OwnerIsStuck)
                {
                    Logger.LogWarning(
                        "{Name} in database {Database} did not get past event {Position}, so the prior version performs the side effects again. The new version gets another chance after {NotBefore}",
                        move.From.Identity, Database.Identifier, situation.Next.Sequence, shard.NotBefore);
                }
            }

            var from = situation.Owner;
            var to = move.To.Version == situation.Pair.Next ? situation.Next : situation.Prior;
            if (to.Sequence > from.Sequence && from.SideEffects == null)
            {
                Logger.LogWarning(
                    "{To} in database {Database} was already past {From}. The events from {After} up to and including {Until} were processed without side effects by the one and not at all by the other",
                    move.To.Identity, Database.Identifier, move.From.Identity, from.Sequence + 1, to.Sequence);
            }
        }

        foreach (var name in restart) await restartAsync(name, situation.State, token).ConfigureAwait(false);
    }

    // A version that is rebuilt has nothing to say for a while, so the prior one, if this application still has it, takes
    // the side effects back first and readers of it notice nothing. The new version gets them again when it is done.
    private async Task handBackBeforeRebuildAsync(ISubscriptionSource source, string? tenantId, CancellationToken token)
    {
        if (_store.ProjectionRollouts is not { } rollouts) return;

        await rollouts.EnsureReadAsync(token).ConfigureAwait(false);
        var pair = rollouts.PairsOf(ShardName.Compose(source.Name, version: source.Version))
            .FirstOrDefault(x => x.Next == source.Version && x.RunsPrior);
        if (pair == null) return;

        // From here on nobody should start to read it
        await rollouts.StepBackAsync(pair, Database.Identifier, token).ConfigureAwait(false);

        var positions = await Database.FetchProjectionPositionsAsync(source.Name, token).ConfigureAwait(false);
        foreach (var next in positions.Where(x => x.Name.Version == source.Version && x.Name.TenantId == tenantId)
                     .Where(x => x.SideEffects?.After != null))
        {
            var from = pair.PriorOf(next.Name);
            await Database.TryMoveSideEffectsAsync(new SideEffectMove(next.Name, from, next.SideEffects!.Epoch,
                find(positions, from)?.SideEffects?.Epoch), token).ConfigureAwait(false);
        }

        forgetPositions(source.Name);
        lock (_versionsLock) _compareNow.TrySetResult();
    }

    // The rebuild is what the state of the version waits for. In an application that runs its agents, the comparison
    // finds out. This is for one that only rebuilds.
    private async Task reportRebuildAsync(ISubscriptionSource source, CancellationToken token)
    {
        if (_comparing != null || _store.ProjectionRollouts is not { } rollouts) return;
        if (!rollouts.PairsOf(ShardName.Compose(source.Name, version: source.Version)).Any(x => x.Next == source.Version && x.RunsPrior)) return;

        try
        {
            await compareOnceAsync(token, _store.AllShards().Select(x => x.Name).Where(x => x.Name == source.Name)).ConfigureAwait(false);
            await rollouts.SettleAsync(token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Logger.LogWarning(e, "Could not store that {Projection} was rebuilt in database {Database}", source.Name,
                Database.Identifier);
        }
    }

    // The side effects were moved from elsewhere, or a page was refused because they were
    private async Task restartIfOutdatedAsync(ProjectionPosition position, ProjectionRolloutState state,
        CancellationToken token)
    {
        if (!_agents.TryFind(position.Name.Identity, out var agent)) return;

        var refused = agent.Status == AgentStatus.Stopped &&
                      agent.Failure?.Category == ShardFailureCategory.ProgressionOutOfOrder;
        var outdated = agent is { Status: AgentStatus.Running, SideEffects: { } known } &&
                       known.Epoch != position.SideEffects?.Epoch;

        // An agent that started before anybody knew that there are two versions
        var unaware = agent is { Status: AgentStatus.Running, SideEffects: null, Mode: ShardExecutionMode.Continuous };
        if (!refused && !outdated && !unaware) return;

        await _semaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await stopIfRunningAsync(position.Name.Identity).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }

        await restartAsync(position.Name, state, token).ConfigureAwait(false);
    }

    private async Task restartAsync(ShardName name, ProjectionRolloutState state, CancellationToken token)
    {
        // Given up, so it doesn't come back
        if (_store.ProjectionRollouts!.IsHeld(name)) return;

        _positions.TryRemove(name.Name, out _);
        try
        {
            await startAgentAsync(name.Identity, false, token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Logger.LogError(e, "Could not start {Name} again in database {Database} after its side effects moved, in state {State}",
                name.Identity, Database.Identifier, state);
        }
    }

    private void report(ProjectionVersionPair pair, IReadOnlyList<WatchedShard> shards, ProjectionRollouts rollouts,
        long readAt)
    {
        var state = ProjectionRolloutState.Promoted;
        var shardsThatWait = new List<(string Name, long Behind, ProjectionRolloutState State)>();
        var exempt = new Dictionary<string, (long Behind, bool HasCaughtUp)>();
        foreach (var shard in shards)
        {
            var (prior, next) = (shard.Situation.Prior, shard.Situation.Next);
            // Or a version after that has them already, and that only gets them from this one
            if (next.Name.TenantId is { } tenant && rollouts.IsExempt(pair.ProjectionName, pair.Next, tenant))
            {
                var isDone = shard.Situation.Owner.Name.Version >= pair.Next && next.Sequence >= (next.SideEffects?.After ?? 0);
                var before = exempt.GetValueOrDefault(tenant, (0, true));
                exempt[tenant] = (Math.Max(before.Item1, Math.Max(0, shard.Situation.Owner.Sequence - next.Sequence)), before.Item2 && isDone);
                continue;
            }

            if (shard.Situation.Owner.Name.Version >= pair.Next || (prior.Sequence == 0 && next.Sequence == 0)) continue;

            // Once in a while a shard is a bit behind, which is no reason to go back
            shard.HasCaughtUp |= shard.Situation.NextHasCaughtUp && shard.Setbacks == 0;
            var reached = shard.HasCaughtUp ? ProjectionRolloutState.CaughtUp : ProjectionRolloutState.Building;
            if (reached < state) state = reached;

            var behind = Math.Max(0, prior.Sequence - next.Sequence);
            shardsThatWait.Add((shard.Situation.NextIsLocal
                ? $"{next.Name.Identity} ({behind} behind)"
                : $"{next.Name.Identity} ({behind} behind, not running)", behind, reached));
        }

        foreach (var (tenant, (behind, hasCaughtUp)) in exempt)
        {
            rollouts.ReportExemptTenant(pair.ProjectionName, pair.Next, tenant, Database.Identifier, behind, hasCaughtUp);
        }

        // As long as one is still being built, those that have caught up are not in the way
        var waiting = shardsThatWait.Where(x => x.State == state).ToArray();
        var worst = waiting.OrderByDescending(x => x.Behind).Take(5).Select(x => x.Name).ToList();
        if (waiting.Length > worst.Count) worst.Add($"and {waiting.Length - worst.Count} more");
        rollouts.ReportDatabase(pair.ProjectionName, pair.Next, pair.Prior, Database.Identifier, state,
            waiting.Length == 0 ? 0 : waiting.Max(x => x.Behind),
            waiting.Length == 0 ? null : $"{waiting.Length} of {shards.Count} shards: {worst.Join(", ")}", readAt);
    }

    private sealed class WatchedShard
    {
        public ProjectionVersionSituation Situation { get; set; } = null!;
        public long PriorBefore { get; set; }
        public string? Owner { get; set; }
        public long OwnerPosition { get; set; }
        public DateTimeOffset StuckSince { get; set; }
        public DateTimeOffset BehindSince { get; set; }
        public DateTimeOffset NotBefore { get; set; }
        public int Setbacks { get; set; }
        public bool HasCaughtUp { get; set; }
    }
}
