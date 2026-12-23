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

    // marten#6420: to catch up, the version with the side effects goes first, because the other one never passes it
    private IEnumerable<AsyncShard<TOperations, TQuerySession>> inOrderOfSideEffects(
        IReadOnlyList<AsyncShard<TOperations, TQuerySession>> shards)
        => shards.OrderBy(x => x switch
        {
            { PriorVersion: null, NextVersion: null } => 0,
            { PriorVersion: not null } => hasTakenOver(x.Name) ? 0 : 1,
            _ => hasTakenOver(ShardName.Compose(x.Name.Name, version: x.NextVersion!.Value)) ? 1 : 0
        });

    private bool hasTakenOver(ShardName next)
        => _store.ProjectionRollouts?.StateOf(next) is ProjectionRolloutState.Promoted or ProjectionRolloutState.Retired;

    // Only touched by the loop
    private readonly Dictionary<string, WatchedShard> _watchedShards = new();
    private readonly object _versionsLock = new();
    private CancellationTokenSource? _comparing;
    private Task _comparison = Task.CompletedTask;
    private volatile TaskCompletionSource _compareNow = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // One read serves all the tenant shards that start together
    private readonly ConcurrentDictionary<string, (long ReadAt, Task<IReadOnlyList<ProjectionPosition>> Positions)> _positions = new();

    private async Task<SideEffectStanding?> findSideEffectsAsync(ShardName name, CancellationToken token)
    {
        if (_store.ProjectionRollouts is not { } rollouts) return null;

        await rollouts.EnsureReadAsync(token).ConfigureAwait(false);
        if (rollouts.PairOf(name) is not { } pair) return null;

        var positions = await sharedPositionsAsync(name.Name).ConfigureAwait(false);
        var standing = pair.StandingOf(name, find(positions, pair.PriorOf(name)), find(positions, pair.NextOf(name)));

        var other = name.Version == pair.Next ? pair.PriorOf(name) : pair.NextOf(name);
        if (standing.Silent)
        {
            _followers[other.Identity] = name.Identity;
            _followers.TryRemove(name.Identity, out _);
        }
        else
        {
            _followers.TryRemove(other.Identity, out _);
        }

        return standing;
    }

    private static ProjectionPosition? find(IReadOnlyList<ProjectionPosition> positions, ShardName name)
        => positions.FirstOrDefault(x => x.Name.Identity == name.Identity);

    // Being a moment old does no harm: the position of the other version only goes up, and an epoch that has changed
    // since makes the first commit fail
    private Task<IReadOnlyList<ProjectionPosition>> sharedPositionsAsync(string projectionName)
        => _positions.AddOrUpdate(projectionName, readPositions,
            (name, last) => last.Positions.IsFaulted || last.Positions.IsCanceled
                                                     || Stopwatch.GetElapsedTime(last.ReadAt) > TimeSpan.FromSeconds(1)
                ? readPositions(name)
                : last).Positions;

    private (long, Task<IReadOnlyList<ProjectionPosition>>) readPositions(string projectionName)
        => (Stopwatch.GetTimestamp(), Database.FetchProjectionPositionsAsync(projectionName, _cancellation.Token));

    // The version with the side effects committed a page on this node, so the one that follows it hears it right away
    private void tellFollower(ShardState state)
    {
        if (_followers.IsEmpty || state.Action != ShardAction.Updated || state.Mode == ShardMode.rebuilding) return;

        if (_followers.TryGetValue(state.ShardName, out var follower)
            && _agents.TryFind(follower, out var agent) && agent is SubscriptionAgent silent)
        {
            silent.MarkOwnerPosition(state.Sequence);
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
    private async Task<TimeSpan> compareOnceAsync(CancellationToken token)
    {
        var rollouts = _store.ProjectionRollouts!;
        var slow = _projections.VersionComparisonTime * 6;
        var pause = slow;

        var pairs = CurrentAgents().Select(x => rollouts.PairOf(x.Name)).OfType<ProjectionVersionPair>().Distinct()
            .ToArray();
        foreach (var pair in pairs)
        {
            var state = rollouts.StateOf(ShardName.Compose(pair.ProjectionName, version: pair.Next)) ??
                        ProjectionRolloutState.Building;

            var positions = await Database.FetchProjectionPositionsAsync(pair.ProjectionName, token)
                .ConfigureAwait(false);

            var shards = new List<WatchedShard>();
            foreach (var (prior, next) in await shardsOfAsync(pair, positions, token).ConfigureAwait(false))
            {
                var shard = observe(pair, state, prior, next, rollouts);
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

            if (state != ProjectionRolloutState.Held && pair.RunsNext) report(pair, shards, rollouts);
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
        var (prior, next) = (shard.Situation.Prior, shard.Situation.Next);
        var (owner, silent) = shard.Situation.NextOwns ? (next, prior) : (prior, next);

        if (!_agents.TryFind(silent.Name.Identity, out var agent) || agent is not SubscriptionAgent follower)
        {
            return TimeSpan.MaxValue;
        }

        follower.MarkOwnerPosition(owner.Sequence);
        return _agents.TryFind(owner.Name.Identity, out _) || silent.Sequence < owner.Sequence
            ? TimeSpan.MaxValue
            : min(1.Seconds(), _projections.VersionComparisonTime);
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

        return names.Select(x => (at(pair.PriorOf(x)), at(x))).ToArray();

        ProjectionPosition at(ShardName name) => stored.GetValueOrDefault(name.Identity) ?? new ProjectionPosition(name, 0);
    }

    private WatchedShard observe(ProjectionVersionPair pair, ProjectionRolloutState state, ProjectionPosition prior,
        ProjectionPosition next, ProjectionRollouts rollouts)
    {
        var now = _store.TimeProvider.GetUtcNow();
        if (!_watchedShards.TryGetValue(next.Name.Identity, out var shard))
        {
            _watchedShards[next.Name.Identity] = shard = new WatchedShard { PriorBefore = prior.Sequence, BehindSince = now };
        }

        var nextOwns = ProjectionVersionPair.NextOwns(next);
        var owner = nextOwns ? next : prior;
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
        shard.Situation = new ProjectionVersionSituation(pair, state, prior, next)
        {
            PriorIsLocal = isRunning(prior.Name),
            NextIsLocal = isRunning(next.Name),
            PriorIsAlive = rollouts.IsAlive(pair.ProjectionName, pair.Prior),
            NextIsAlive = rollouts.IsAlive(pair.ProjectionName, pair.Next),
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
            _semaphore.Release();
        }

        if (moved)
        {
            Logger.LogInformation("The side effects of {From} in database {Database} are handed over to {To}",
                move.From.Identity, Database.Identifier, move.To.Identity);

            if (move.To.Version == situation.Pair.Prior && situation.Pair.RunsNext)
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

            var (from, to) = situation.NextOwns ? (situation.Next, situation.Prior) : (situation.Prior, situation.Next);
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
        if (source.PriorVersion is not { } prior || _store.ProjectionRollouts == null) return;

        var positions = await Database.FetchProjectionPositionsAsync(source.Name, token).ConfigureAwait(false);
        var pair = new ProjectionVersionPair(source.Name, prior, source.Version, true, true);
        foreach (var next in positions.Where(x => x.Name.Version == source.Version && x.Name.TenantId == tenantId)
                     .Where(ProjectionVersionPair.NextOwns))
        {
            var from = pair.PriorOf(next.Name);
            await Database.TryMoveSideEffectsAsync(new SideEffectMove(next.Name, from, next.SideEffects!.Epoch,
                find(positions, from)?.SideEffects?.Epoch), token).ConfigureAwait(false);
        }

        _positions.TryRemove(source.Name, out _);
        lock (_versionsLock) _compareNow.TrySetResult();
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

    private void report(ProjectionVersionPair pair, IReadOnlyList<WatchedShard> shards, ProjectionRollouts rollouts)
    {
        var state = ProjectionRolloutState.Promoted;
        var waiting = new List<(string Name, long Behind)>();
        foreach (var shard in shards)
        {
            var (prior, next) = (shard.Situation.Prior, shard.Situation.Next);
            if (shard.Situation.NextOwns || (prior.Sequence == 0 && next.Sequence == 0)) continue;

            // Once in a while a shard is a bit behind, which is no reason to go back
            shard.HasCaughtUp |= shard.Situation.NextHasCaughtUp && shard.Setbacks == 0;
            var reached = shard.HasCaughtUp ? ProjectionRolloutState.CaughtUp : ProjectionRolloutState.Building;
            if (reached < state) state = reached;

            waiting.Add((next.Name.TenantId ?? next.Name.Identity, Math.Max(0, prior.Sequence - next.Sequence)));
        }

        var worst = waiting.OrderByDescending(x => x.Behind).Take(5).Select(x => $"{x.Name} ({x.Behind})");
        rollouts.ReportDatabase(pair.ProjectionName, pair.Next, pair.Prior, Database.Identifier, state,
            waiting.Count == 0 ? 0 : waiting.Max(x => x.Behind),
            waiting.Count == 0 ? null : $"{waiting.Count} of {shards.Count} shards: {worst.Join(", ")}");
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
