using System.Collections.Concurrent;
using ImTools;
using JasperFx.Core;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Switchovers;
using JasperFx.Events.Projections.Definitions;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

// jasperfx#1572: a projection's second set of tables, and the switch to it. The nodes agree through one record in the
// database. The daemon that was asked to run a live shard is the home of that shard, until it is asked to stop it, and it
// does the shard's part: it runs the copy's agent beside the live one, and holds the live one for the switch. Homes report
// what they did, and the first one that sees every shard ready calls the store's switch.
//
// Nothing here has to be on time to be safe. The live tables are only written by live agents until the store's switch
// commits, the store checks every position inside the switch, and a live agent that missed it is refused by the
// generation of its progression row.
public partial class JasperFxAsyncDaemon<TOperations, TQuerySession, TProjection>
{
    // After an attempt at a switch that a node started by itself and that failed
    private static readonly TimeSpan AfterFailedAttempt = TimeSpan.FromMinutes(1);

    private const int ShardsAtOnce = 8;

    // How long a build by identity may go without finishing a page of identities, as in RebuildProjectionAsync()
    private static readonly TimeSpan CopyPageTimeout = TimeSpan.FromMinutes(5);

    private sealed class CopyHome(AsyncShard<TOperations, TQuerySession> shard)
    {
        public AsyncShard<TOperations, TQuerySession> Shard { get; } = shard;
        public ShardName Name => Shard.Name;
        public volatile bool FollowInRebuildMode;

        // One at a time: starting and stopping the copy's agent, starting the live one again, and leaving
        public SemaphoreSlim Gate { get; } = new(1, 1);

        // This daemon was asked to stop the shard. Written under the gate.
        public bool Left;

        // The live shard is held for a switch: no start gets through
        public volatile bool Held;

        // The live shard was running, or was asked for, before something the daemon does by itself stopped it
        public volatile bool StartLive;

        // This process runs other code than the switched tables were written with, and missed the switch
        public volatile bool MissedSwitch;

        public Guid CopyId;
        public Guid? SwitchId;
        public volatile SubscriptionAgent? Copy;
        public ShardStateTracker? CopyTracker;

        // Instead of the agent above, while the documents are built by identity
        public IdentityReplay? Replay;
        public ProjectionCopyStage Stage;
        public long StoppedAt;
        public long CopyPosition;
        public bool HasCaughtUpOnce;
        public ProjectionCopyGapHistory Gaps { get; } = new();

        public ProjectionCopyProblem? Problem;
        public long FailedAt;
        public TimeSpan RetryDelay;
        public DateTimeOffset? NextTry;

        public ProjectionCopyShard? Reported;
        public DateTimeOffset ReportedAt;

        // On the home that decides for all of them
        public DateTimeOffset ConsideredAt;

        public void Reset(Guid copyId)
        {
            CopyId = copyId;
            SwitchId = null;
            Stage = ProjectionCopyStage.Waiting;
            CopyPosition = 0;
            HasCaughtUpOnce = false;
            Gaps.Clear();
            Problem = null;
            FailedAt = 0;
            RetryDelay = TimeSpan.Zero;
            NextTry = null;
            Reported = null;
        }
    }

    private sealed class IdentityReplay(SubscriptionAgent agent, CancellationTokenSource stopping)
    {
        public SubscriptionAgent Agent { get; } = agent;
        public CancellationTokenSource Stopping { get; } = stopping;
        public Task Work { get; set; } = Task.CompletedTask;
    }

    private readonly ConcurrentDictionary<string, CopyHome> _homes = new();
    private readonly object _copiesLock = new();
    private readonly SemaphoreSlim _copiesWake = new(0, 1);
    private CancellationTokenSource? _copiesStopping;
    private Task _copiesLoop = Task.CompletedTask;
    private bool _copiesUnreadable;
    private bool _isBuildingCopies;

    private readonly ConcurrentDictionary<(string, uint), ProjectionDefinition?> _runningDefinitions = new();
    private readonly ConcurrentDictionary<string, string> _reportedOtherDefinitions = new();
    private readonly ConcurrentDictionary<Guid, Task> _comparisons = new();

    private SwitchoverPolling CopyPolling => _projections.SwitchoverPolling;

    private static string CopyNode => $"{System.Environment.MachineName}/{System.Environment.ProcessId}";

    // ---- where the rest of the daemon comes in ----

    // Every start of a live shard comes through here, whether it works out or not
    private void registerCopyHome(AsyncShard<TOperations, TQuerySession> shard, bool followInRebuildMode)
    {
        if (!_store.SupportsProjectionSwitchovers || shard.Role != ShardRole.Projection || _disposed) return;

        lock (_copiesLock)
        {
            _homes.GetOrAdd(shard.Name.Identity, _ => new CopyHome(shard)).FollowInRebuildMode = followInRebuildMode;

            if (_copiesStopping != null) return;
            _copiesStopping = new CancellationTokenSource();
            var token = _copiesStopping.Token;
            _copiesLoop = Task.Run(() => runCopiesAsync(token), CancellationToken.None);
            Database.Tracker.CopiesChanged += wakeCopies;
        }
    }

    // This daemon was asked to stop the shard, so another node may run it from now on, and its copy
    private async Task leaveCopyHomeAsync(string identity)
    {
        if (!_homes.TryRemove(identity, out var home)) return;

        await home.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            home.Left = true;
            home.Held = false;
            await stopCopyAsync(home).ConfigureAwait(false);
        }
        finally
        {
            home.Gate.Release();
        }
    }

    private async Task stopCopiesAsync()
    {
        if (!cancelCopies(out var loop)) return;

        try
        {
            using var bound = stopAndDrainCancellation();
            await loop.WaitAsync(bound.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "The daemon's work on projection switchovers in database {DatabaseIdentifier} did not stop in time",
                Database.Identifier);
        }

        await Parallel.ForEachAsync(_homes.Keys.ToArray(),
            async (identity, _) => await leaveCopyHomeAsync(identity).ConfigureAwait(false)).ConfigureAwait(false);
        endBuildingCopies();
    }

    private bool cancelCopies(out Task loop)
    {
        lock (_copiesLock)
        {
            loop = _copiesLoop;
            if (_copiesStopping == null) return false;

            Database.Tracker.CopiesChanged -= wakeCopies;
            _copiesStopping.Cancel();
            _copiesStopping = null;
            return true;
        }
    }

    // From the synchronous Dispose(), where nothing can be awaited
    private void disposeCopies()
    {
        if (!cancelCopies(out _)) return;

        foreach (var home in _homes.Values)
        {
            home.Left = true;
            if (home.Copy is { } copy) _ = disposeAgentAsync(copy);
            home.Replay?.Stopping.Cancel();
        }

        _homes.Clear();
        endBuildingCopies();
    }

    private void wakeCopies()
    {
        try
        {
            if (_copiesWake.CurrentCount == 0) _copiesWake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Woken twice at the same time
        }
    }

    // The live shard committed, so its copy can go on without waiting for the timer
    private void pushToCopy(ShardState live)
    {
        if (_homes.IsEmpty) return;
        if (_homes.TryGetValue(live.ShardName, out var home) && !home.Held) home.Copy?.MarkHighWater(live.Sequence);
    }

    private bool isHeldForSwitch(ShardName shard)
    {
        if (_homes.IsEmpty) return false;
        if (_homes.TryGetValue(shard.Identity, out var home)) return home.Held;

        // Asked for the projection, or for one tenant of it
        return _homes.Values.Any(x => x.Held && x.Name.Name == shard.Name &&
                                      (x.Name.TenantId == null || x.Name.TenantId == shard.TenantId));
    }

    private Task<long> readGenerationAsync(ShardName shard, CancellationToken token)
        => _store.SupportsProjectionSwitchovers && !shard.IsCopy
            ? _store.ProjectionCopyStorageFor(Database).ReadGenerationAsync(shard, token)
            : Task.FromResult(0L);

    async Task<bool> IDaemonRuntime.WasStorageSwitchedAsync(ShardName shard, long generation)
    {
        if (!_store.SupportsProjectionSwitchovers || shard.IsCopy) return false;

        try
        {
            var stored = await readGenerationAsync(shard, _cancellation.Token).ConfigureAwait(false);
            if (stored <= generation) return false;

            var record = (await fetchCopiesAsync(_cancellation.Token).ConfigureAwait(false)).Records
                .FirstOrDefault(x => x.IsFor(shard));
            var difference = describeOtherDefinition(record);

            if (_homes.TryGetValue(shard.Identity, out var home))
            {
                home.MissedSwitch = difference != null;
                home.StartLive = true;
            }

            Logger.Log(record == null || difference != null ? LogLevel.Warning : LogLevel.Information,
                "Projection shard {Name} in database {DatabaseIdentifier} missed a switch of its tables, and the event store refused its next batch. {Next}",
                shard.Identity, Database.Identifier,
                difference != null
                    ? $"This process runs other code than the switched tables were written with, so the shard is not started again here. {difference}"
                    : "It starts again from its stored position");

            wakeCopies();
            return true;
        }
        catch (Exception e)
        {
            // Then it is an ordinary conflict on the progression row, which stops the shard as well
            Logger.LogWarning(e, "Could not find out whether the tables of projection shard {Name} were switched",
                shard.Identity);
            return false;
        }
    }

    // For the starts that report a failure through _lastStartFailures instead of throwing
    private async Task<bool> refuseDuringSwitchAsync(AsyncShard<TOperations, TQuerySession> shard)
    {
        if (!_store.SupportsProjectionSwitchovers || shard.Role != ShardRole.Projection) return false;

        try
        {
            var snapshot = await readCopiesForStartAsync().ConfigureAwait(false);
            var record = snapshot.Records.FirstOrDefault(x => x.IsFor(shard.Name));
            if (record == null) return false;

            if (record.State == ProjectionCopyState.Switching)
            {
                if (_homes.TryGetValue(shard.Name.Identity, out var home)) home.Held = true;

                Logger.LogInformation(
                    "Projection shard {Name} is not started: the projection's tables are being switched. It starts when that is done",
                    shard.Name.Identity);
                await recordStartFailureAsync(shard.Name.Identity, switchingRefusal(shard.Name)).ConfigureAwait(false);
                wakeCopies();
                return true;
            }

            if (describeOtherDefinition(record) is not { } difference)
            {
                if (_homes.TryGetValue(shard.Name.Identity, out var home)) home.MissedSwitch = false;
                return false;
            }

            if (_homes.TryGetValue(shard.Name.Identity, out var missed) && missed.MissedSwitch)
            {
                await recordStartFailureAsync(shard.Name.Identity, new ShardStartException(shard.Name.Identity,
                    $"It missed a switch of the projection's tables, and this process runs other code than they were written with. {difference}",
                    ShardStartFailureReason.DefinitionChanged)).ConfigureAwait(false);
                return true;
            }

            if (record.State == ProjectionCopyState.Switched &&
                (!_reportedOtherDefinitions.TryGetValue(shard.Name.Identity, out var before) || before != difference))
            {
                // Any deployment can do this, so nothing stops it
                _reportedOtherDefinitions[shard.Name.Identity] = difference;
                Logger.LogWarning(
                    "Projection shard {Name} in database {DatabaseIdentifier} starts with other code than the tables were written with that were switched in at {SwitchedAt}. {Difference}",
                    shard.Name.Identity, Database.Identifier, record.SwitchedAt, difference);
            }

            return false;
        }
        catch (Exception e)
        {
            Logger.LogError(e,
                "Error finding out whether the tables of projection shard {Name} are being switched. The shard is left stopped",
                shard.Name.Identity);
            await recordStartFailureAsync(shard.Name.Identity, e).ConfigureAwait(false);
            return true;
        }
    }

    private static ShardStartException switchingRefusal(ShardName name)
        => new(name.Identity,
            "The projection's tables are being switched right now, on this node or on another one. The shard starts by itself when that is done or given up.",
            ShardStartFailureReason.Switching);

    private async Task assertNotSwitchingAsync(AsyncShard<TOperations, TQuerySession> shard, CancellationToken token)
    {
        if (!_store.SupportsProjectionSwitchovers || shard.Role != ShardRole.Projection) return;

        var snapshot = await fetchCopiesAsync(token).ConfigureAwait(false);
        if (snapshot.Records.Any(x => x.State == ProjectionCopyState.Switching && x.IsFor(shard.Name)))
        {
            throw switchingRefusal(shard.Name);
        }
    }

    // A rebuild or a rewind of the live tables would take the live shards back behind the copy
    private async Task assertNoCopyIsBuiltAsync(string projectionName, uint? version, CancellationToken token)
    {
        if (!_store.SupportsProjectionSwitchovers) return;

        var snapshot = await fetchCopiesAsync(token).ConfigureAwait(false);
        var record = snapshot.Records.FirstOrDefault(x => x.RunsCopy && x.WithMembers().Any(m =>
            m.Name.EqualsIgnoreCase(projectionName) && (version == null || m.Version == version)));
        if (record == null) return;

        throw new InvalidOperationException(
            $"Projection '{projectionName}' can't be rebuilt or rewound in database {Database.Identifier} during its switchover, which is {record.State}. Abandon the switchover first, with {nameof(ProjectionSwitchovers)}.{nameof(ProjectionSwitchovers.AbandonAsync)}() or `projections switchover {projectionName} --abandon`.");
    }

    // ---- reading ----

    private (ProjectionCopySnapshot Snapshot, long At)? _copiesRead;
    private readonly SemaphoreSlim _copiesReading = new(1, 1);

    private async Task<ProjectionCopySnapshot> fetchCopiesAsync(CancellationToken token)
    {
        var snapshot = await _store.ProjectionCopyStorageFor(Database).FetchAsync(token).ConfigureAwait(false);
        _copiesRead = (snapshot, System.Environment.TickCount64);
        return snapshot;
    }

    // Read before every start, but hundreds of tenant shards that start together share one read. A switch that begins
    // right after it is no different from one that begins right after a read of one's own.
    private async Task<ProjectionCopySnapshot> readCopiesForStartAsync()
    {
        await _copiesReading.WaitAsync(_cancellation.Token).ConfigureAwait(false);
        try
        {
            if (_copiesRead is { } read && System.Environment.TickCount64 - read.At < 250) return read.Snapshot;
            return await fetchCopiesAsync(_cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            _copiesReading.Release();
        }
    }

    // What this process runs differently from the code the record asks for, or null
    private string? describeOtherDefinition(ProjectionCopyRecord? record)
        => record == null
            ? null
            : ProjectionSwitchovers.DescribeDifference(record.Definition, _runningDefinitions.GetOrAdd(
                (record.ProjectionName, record.Version),
                key => ProjectionSwitchovers.DefinitionOf(_store, key.Item1, key.Item2)));

    // ---- the loop ----

    private async Task runCopiesAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                delay = await lookAtCopiesAsync(token).ConfigureAwait(false);
                _copiesUnreadable = false;
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                Logger.Log(_copiesUnreadable ? LogLevel.Debug : LogLevel.Warning, e,
                    "Could not look for projection switchovers in database {DatabaseIdentifier}. Trying again",
                    Database.Identifier);
                _copiesUnreadable = true;
                delay = CopyPolling.Active;
            }

            // The databases of one node don't all ask at the same time
            if (delay >= CopyPolling.Idle) delay *= 0.8 + Random.Shared.NextDouble() * 0.2;

            try
            {
                await _copiesWake.WaitAsync(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<TimeSpan> lookAtCopiesAsync(CancellationToken token)
    {
        var homes = _homes.Values.ToArray();
        if (homes.Length == 0) return CopyPolling.Idle;

        var snapshot = await fetchCopiesAsync(token).ConfigureAwait(false);

        // At the same time, so that a store's switch, which can take most of a minute, holds up no other projection
        var delays = await Task.WhenAll(homes.GroupBy(x => (x.Name.Name, x.Name.Version)).Select(async group =>
        {
            var ours = group.OrderBy(x => x.Name.Identity, StringComparer.Ordinal).ToArray();
            var record = snapshot.Records.FirstOrDefault(x => x.IsFor(ours[0].Name));

            try
            {
                return await lookAtCopyAsync(record, ours, snapshot, token).ConfigureAwait(false);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Logger.LogWarning(e, "Error in the work on the switchover of projection {ProjectionName} in database {DatabaseIdentifier}. Trying again",
                    group.Key.Name, Database.Identifier);
                return CopyPolling.Active;
            }
        })).ConfigureAwait(false);

        if (!homes.Any(x => x.Replay != null || x is { Left: false, Copy: not null, HasCaughtUpOnce: false })) endBuildingCopies();

        var delay = delays.Min();
        if (!await startLiveAgainAsync(homes, token).ConfigureAwait(false) && delay > CopyPolling.Active)
        {
            delay = CopyPolling.Active;
        }

        return delay;
    }

    private async Task<TimeSpan> lookAtCopyAsync(ProjectionCopyRecord? record, CopyHome[] homes,
        ProjectionCopySnapshot snapshot, CancellationToken token)
    {
        if (record?.State != ProjectionCopyState.Switching)
        {
            foreach (var home in homes.Where(x => x.Held))
            {
                home.SwitchId = null;
                home.StartLive = true;
                home.Held = false;
            }
        }

        if (record != null)
        {
            foreach (var home in homes.Where(x => x.CopyId != record.CopyId))
            {
                await withGateAsync(home, () => stopCopyAsync(home)).ConfigureAwait(false);
                home.Reset(record.CopyId);
            }
        }

        switch (record?.State)
        {
            case ProjectionCopyState.Building:
                await buildAsync(record, homes, snapshot, token).ConfigureAwait(false);
                return await considerSwitchAsync(record, homes, snapshot, token).ConfigureAwait(false);

            case ProjectionCopyState.Switching:
                return await takePartInSwitchAsync(record, homes, snapshot, token).ConfigureAwait(false);

            case ProjectionCopyState.Removing:
                await eachAsync(homes, async home =>
                {
                    await withGateAsync(home, () => stopCopyAsync(home)).ConfigureAwait(false);
                    home.Stage = ProjectionCopyStage.Released;
                    home.Problem = null;
                }, token).ConfigureAwait(false);
                await reportAsync(record, homes, snapshot, token).ConfigureAwait(false);

                if (isFirstReporter(record, homes, snapshot) && ProjectionSwitch.CanRemove(record, snapshot))
                {
                    await _store.ProjectionCopyStorageFor(Database).RemoveAsync(record, token).ConfigureAwait(false);
                    return TimeSpan.Zero;
                }

                return CopyPolling.Active;

            default:
                foreach (var home in homes.Where(x => x.Copy != null || x.Replay != null))
                {
                    await withGateAsync(home, () => stopCopyAsync(home)).ConfigureAwait(false);
                }

                return CopyPolling.Idle;
        }
    }

    private static async Task withGateAsync(CopyHome home, Func<Task> action)
    {
        await home.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!home.Left) await action().ConfigureAwait(false);
        }
        finally
        {
            home.Gate.Release();
        }
    }

    private static Task eachAsync(IEnumerable<CopyHome> homes, Func<CopyHome, Task> action, CancellationToken token)
        => Parallel.ForEachAsync(homes,
            new ParallelOptions { MaxDegreeOfParallelism = ShardsAtOnce, CancellationToken = token },
            async (home, _) => await action(home).ConfigureAwait(false));

    // ---- building and following ----

    private async Task buildAsync(ProjectionCopyRecord record, CopyHome[] homes, ProjectionCopySnapshot snapshot,
        CancellationToken token)
    {
        if (describeOtherDefinition(record) is { } difference)
        {
            await eachAsync(homes, async home =>
            {
                await withGateAsync(home, () => stopCopyAsync(home)).ConfigureAwait(false);
                home.Stage = ProjectionCopyStage.Waiting;
                home.Problem = new ProjectionCopyProblem(ProjectionCopyCodes.DefinitionDiffers,
                        $"Node {CopyNode} runs other code than the switchover was started with. {difference} Finish the deployment, or accept the definition of this build.")
                    .On(home.Name);
            }, token).ConfigureAwait(false);
        }
        else
        {
            await eachAsync(homes, async home =>
            {
                var target = await livePositionAsync(home, token).ConfigureAwait(false);
                await withGateAsync(home, () => runCopyAsync(home, record, target, snapshot.Now, token))
                    .ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }

        await reportAsync(record, homes, snapshot, token).ConfigureAwait(false);
    }

    private async Task<long> livePositionAsync(CopyHome home, CancellationToken token)
        => _agents.TryFind(home.Name.Identity, out var agent) && agent.Status == AgentStatus.Running
            ? agent.Position
            : await Database.ProjectionProgressFor(home.Name, token).ConfigureAwait(false);

    // Under the home's gate
    private async Task runCopyAsync(CopyHome home, ProjectionCopyRecord record, long target, DateTimeOffset now,
        CancellationToken token)
    {
        if (home.Copy is { } copy)
        {
            home.CopyPosition = Math.Max(home.CopyPosition, copy.LastCommitted);

            if (copy.Status != AgentStatus.Running)
            {
                await stopCopyAsync(home).ConfigureAwait(false);
                noteCopyFailure(home, copy.Failure?.Message ?? copy.CriticalException?.Message ?? "Its agent stopped.",
                    now);
                return;
            }

            copy.MarkHighWater(target);

            if (target - home.CopyPosition <= record.MaxGap) home.HasCaughtUpOnce = true;
            home.Gaps.Add(now, target - home.CopyPosition, record.MaxGap);
            if (home.Problem != null && (home.CopyPosition > home.FailedAt || home.CopyPosition >= target))
            {
                home.Problem = null;
                home.RetryDelay = TimeSpan.Zero;
                home.NextTry = null;
            }

            home.Stage = ProjectionCopyStage.Following;
            return;
        }

        if (home.Replay is { } replay)
        {
            home.Stage = ProjectionCopyStage.BuildingByIdentity;
            if (!replay.Work.IsCompleted) return;

            await stopCopyAsync(home).ConfigureAwait(false);
            if (!replay.Work.IsCompletedSuccessfully)
            {
                noteCopyFailure(home, replay.Work.Exception?.GetBaseException().Message ?? "It was stopped.", now);
                return;
            }

            // Every identity is done, and the copy's row is where the live shard was when it began. From here it follows.
            home.Problem = null;
            home.RetryDelay = TimeSpan.Zero;
        }

        if (home.NextTry > now) return;

        var position = await Database.ProjectionProgressFor(home.Name.ForCopy(), token).ConfigureAwait(false);
        home.CopyPosition = position;
        home.HasCaughtUpOnce = target - position <= record.MaxGap;

        if (!home.HasCaughtUpOnce && record.State == ProjectionCopyState.Building && !beginBuildingCopies())
        {
            home.Stage = ProjectionCopyStage.Waiting;
            home.Problem = new ProjectionCopyProblem(ProjectionCopyCodes.WaitingForOtherDatabases,
                    $"Node {CopyNode} builds the new tables of switchovers in {_projections.MaxDatabasesBuildingSwitchovers} other databases already ({nameof(DaemonSettings.MaxDatabasesBuildingSwitchovers)}).")
                .On(home.Name);
            return;
        }

        try
        {
            var isByIdentity = position == 0 && target > 0 &&
                               await startByIdentityAsync(home, record, target, token).ConfigureAwait(false);
            if (!isByIdentity) await startCopyAsync(home, record, position, target, token).ConfigureAwait(false);

            if (home.Problem?.Code == ProjectionCopyCodes.WaitingForOtherDatabases || isByIdentity) home.Problem = null;
            home.NextTry = null;
            home.Stage = isByIdentity ? ProjectionCopyStage.BuildingByIdentity : ProjectionCopyStage.Following;
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Logger.LogWarning(e, "Could not start the agent for the copy of projection shard {Name} in database {DatabaseIdentifier}",
                home.Name.Identity, Database.Identifier);
            await stopCopyAsync(home).ConfigureAwait(false);
            noteCopyFailure(home, e.Message, now);
        }
    }

    private void noteCopyFailure(CopyHome home, string message, DateTimeOffset now)
    {
        home.RetryDelay = home.RetryDelay == TimeSpan.Zero ? CopyPolling.FirstRetry : home.RetryDelay * 2;
        if (home.RetryDelay > CopyPolling.LongestRetry) home.RetryDelay = CopyPolling.LongestRetry;

        home.FailedAt = home.CopyPosition;
        home.NextTry = now + home.RetryDelay;
        home.Stage = ProjectionCopyStage.Waiting;
        home.Problem = new ProjectionCopyProblem(ProjectionCopyCodes.CopyNotRunning, message).On(home.Name);

        Logger.LogWarning(
            "The agent for the copy of projection shard {Name} in database {DatabaseIdentifier} stopped at {Position} and is started again at {NextTry}. The live shard goes on. {Problem}",
            home.Name.Identity, Database.Identifier, home.CopyPosition, home.NextTry, message);
    }

    private async Task startCopyAsync(CopyHome home, ProjectionCopyRecord record, long position, long target,
        CancellationToken token)
    {
        var store = _store.StoreForCopy(Database, record);
        var shard = home.Shard with { Name = home.Name.ForCopy() };

        if (position == 0)
        {
            // A projection that doesn't start at the first event: the copy starts where a rebuild would
            position = await shard.Options.DetermineRebuildFloorAsync(home.Name, Database, token).ConfigureAwait(false);
            if (position > 0)
            {
                await _store.RewindSubscriptionProgressAsync(Database, shard.Name.Identity, token, position)
                    .ConfigureAwait(false);
            }
        }

        // A tracker of its own: nobody should wait for the copy's positions, monitor them or write them down
        home.CopyTracker = new ShardStateTracker(Logger);
        var agent = buildAgentForShard(shard, store, home.CopyTracker);
        home.Copy = agent;

        await agent.StartAsync(new SubscriptionExecutionRequest(position, ShardExecutionMode.Rebuild,
                store.ErrorHandlingOptions(ShardExecutionMode.Rebuild), this)
            { StartingHighWater = Math.Max(position, target) }).ConfigureAwait(false);

        Logger.LogInformation(
            "Started the agent for the copy of projection shard {Name} in database {DatabaseIdentifier} at {Position}, {Gap} events behind the live shard",
            home.Name.Identity, Database.Identifier, position, Math.Max(0, target - position));
    }

    // Under the home's gate. The same rebuild by identity as in place (jasperfx#1321), on the copy's shard: its plan and
    // queue are stored under the copy's name, so a crash or another home goes on where it stopped, and finishing it puts
    // the copy's own progression row to the plan's ceiling.
    private async Task<bool> startByIdentityAsync(CopyHome home, ProjectionCopyRecord record, long target,
        CancellationToken token)
    {
        if (!_store.SupportsRebuildByIdentity) return false;

        var source = _projections.All.FirstOrDefault(x => x.Name == home.Name.Name && x.Version == home.Name.Version);
        if (source == null) return false;

        var name = home.Name.ForCopy();
        var strategy = await decideRebuildStrategyAsync(source, home.Name, home.Shard.Options, token).ConfigureAwait(false);
        if (strategy.Effective != RebuildStrategy.ByIdentity)
        {
            // Another build of the application had it by identity. By sequence, the finished documents would get every
            // event a second time.
            var status = await Database.ReadRebuildByIdentityStatusAsync(name, token).ConfigureAwait(false);
            if (status is { IsUnfinished: true })
            {
                throw new InvalidOperationException(
                    $"The copy was begun by identity, and this projection is rebuilt by sequence now. {strategy.Reason} Abandon the copy and start a new one.");
            }

            if (strategy.FellBack)
            {
                Logger.LogInformation("The copy of projection shard {Shard} is built by sequence, not by identity. {Reason}",
                    home.Name.Identity, strategy.Reason);
            }

            return false;
        }

        var store = _store.StoreForCopy(Database, record);
        home.CopyTracker = new ShardStateTracker(Logger);
        var agent = buildAgentForShard(home.Shard with { Name = name }, store, home.CopyTracker);
        var replay = new IdentityReplay(agent, CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token));
        home.Replay = replay;

        var request = new SubscriptionExecutionRequest(0, ShardExecutionMode.Rebuild,
            store.ErrorHandlingOptions(ShardExecutionMode.Rebuild), this)
        {
            RebuildStrategy = strategy,

            // Never past the live shard. A plan that is resumed keeps its own.
            StartingHighWater = target,
            Cancellation = replay.Stopping.Token
        };

        Logger.LogInformation(
            "Building the copy of projection shard {Name} in database {DatabaseIdentifier} by identity, up to {Position}",
            home.Name.Identity, Database.Identifier, target);

        replay.Work = Task.Run(async () =>
        {
            try
            {
                await agent.ReplayAsync(request, target, CopyPageTimeout).ConfigureAwait(false);
            }
            finally
            {
                wakeCopies();
            }
        }, CancellationToken.None);
        return true;
    }

    // Under the home's gate. An agent that failed is stopped already, and is disposed here.
    private async Task stopCopyAsync(CopyHome home)
    {
        home.Gaps.Clear();

        if (home.Replay is { } replay)
        {
            home.Replay = null;
            await replay.Stopping.CancelAsync().ConfigureAwait(false);
            try
            {
                using var bound = stopAndDrainCancellation();
                await replay.Work.WaitAsync(bound.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // The caller looks at how it ended. What it had finished is stored.
                Logger.LogDebug(e, "The build by identity of the copy of projection shard {Name} ended before it was done",
                    home.Name.Identity);
            }

            await disposeAgentAsync(replay.Agent).ConfigureAwait(false);
            (home.CopyTracker as IDisposable)?.Dispose();
            home.CopyTracker = null;
            return;
        }

        if (home.Copy is not { } copy) return;
        home.Copy = null;

        if (copy.Status == AgentStatus.Running)
        {
            try
            {
                using var bound = stopAndDrainCancellation();
                await copy.StopAndDrainAsync(bound.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Logger.LogError(e, "Error trying to stop the agent for the copy of projection shard {Name}",
                    home.Name.Identity);
            }
        }

        await disposeAgentAsync(copy).ConfigureAwait(false);
        (home.CopyTracker as IDisposable)?.Dispose();
        home.CopyTracker = null;
    }

    private bool beginBuildingCopies()
    {
        lock (_copiesLock)
        {
            return _isBuildingCopies = _isBuildingCopies || _projections.TryBeginBuildingCopies();
        }
    }

    private void endBuildingCopies()
    {
        lock (_copiesLock)
        {
            if (!_isBuildingCopies) return;
            _isBuildingCopies = false;
            _projections.EndBuildingCopies();
        }
    }

    // ---- reports ----

    // More shards report less often, so that a node with thousands of tenants writes at most about 100 rows a second
    private TimeSpan reportInterval(int shards)
    {
        var paced = TimeSpan.FromMilliseconds(10 * shards);
        return paced > CopyPolling.Report ? paced : CopyPolling.Report;
    }

    private async Task reportAsync(ProjectionCopyRecord record, CopyHome[] homes, ProjectionCopySnapshot snapshot,
        CancellationToken token)
    {
        var interval = reportInterval(homes.Length);
        var due = homes.Where(x => !x.Left && (x.Reported == null || snapshot.Now - x.ReportedAt >= interval ||
                                               x.Reported.Stage != x.Stage || x.Reported.SwitchId != x.SwitchId ||
                                               x.Reported.Problem != x.Problem)).ToArray();
        if (due.Length == 0) return;

        var storage = _store.ProjectionCopyStorageFor(Database);
        var parked = await ProjectionCopyReadiness.ParkedCountsAsync(Database, record, token).ConfigureAwait(false);

        await eachAsync(due, async home =>
        {
            _agents.TryFind(home.Name.Identity, out var live);
            var isLiveRunning = live?.Status == AgentStatus.Running;

            var report = new ProjectionCopyShard
            {
                ProjectionName = record.ProjectionName,
                Version = record.Version,
                ShardIdentity = home.Name.Identity,
                CopyId = record.CopyId,
                SwitchId = home.SwitchId,
                Stage = home.Stage,
                LivePosition = home.SwitchId == null
                    ? await livePositionAsync(home, token).ConfigureAwait(false)
                    : home.StoppedAt,
                CopyPosition = home.CopyPosition,
                ValidFor = interval * 3,
                Node = CopyNode,
                Problem = home.Problem,
                ParkedCount = ProjectionCopyReadiness.ParkedOf(parked, home.Name),
                NextTry = home.NextTry,
                IdentitiesDone = home.Replay?.Agent.RebuildProgress is { } done ? done.Completed + done.Failed : null,
                IdentitiesTotal = home.Replay?.Agent.RebuildProgress?.Total,
                LiveGap = isLiveRunning ? Math.Max(0, live!.HighWaterMark - live.Position) : null,
                EarlierGap = home.Gaps.Earlier?.Gap,
                EarlierGapAt = home.Gaps.Earlier?.At,
                LiveProblem = home.SwitchId == null && live != null && !isLiveRunning
                    ? $"The live shard is {live.Status}. {live.Failure?.Message}".TrimEnd()
                    : null
            };

            await storage.ReportShardAsync(report, token).ConfigureAwait(false);
            home.Reported = report;
            home.ReportedAt = snapshot.Now;
        }, token).ConfigureAwait(false);
    }

    // What one node has to do for all of them is done by the home of the first shard that reports
    private static bool isFirstReporter(ProjectionCopyRecord record, CopyHome[] homes, ProjectionCopySnapshot snapshot)
    {
        var first = snapshot.Shards.Where(x => x.IsFor(record) && x.IsValidAt(snapshot.Now))
            .MinBy(x => x.ShardIdentity, StringComparer.Ordinal);
        return first != null && first.Node == CopyNode && homes.Any(x => x.Name.Identity == first.ShardIdentity);
    }

    // ---- ready or not ----

    private async Task<TimeSpan> considerSwitchAsync(ProjectionCopyRecord record, CopyHome[] homes,
        ProjectionCopySnapshot snapshot, CancellationToken token)
    {
        if (!isFirstReporter(record, homes, snapshot)) return CopyPolling.Active;
        if (snapshot.Now - homes[0].ConsideredAt < CopyPolling.Report) return CopyPolling.Active;
        homes[0].ConsideredAt = snapshot.Now;

        var storage = _store.ProjectionCopyStorageFor(Database);

        // The time for a switch by itself is up. The limit stays in the record, to say why it is held.
        if (record is { SwitchMode: ProjectionSwitchMode.WhenReady, WhenReadyUntil: { } until } && until <= snapshot.Now)
        {
            if (await storage.TryUpdateAsync(record with { SwitchMode = ProjectionSwitchMode.Held }, token)
                    .ConfigureAwait(false))
            {
                Logger.LogInformation(
                    "The switchover of projection {ProjectionName} in database {DatabaseIdentifier} waits for a person again: the nodes could switch by themselves only until {Until}",
                    record.ProjectionName, Database.Identifier, until);
            }

            homes[0].ConsideredAt = default;
            return CopyPolling.Active;
        }
        var shards = await ProjectionCopyReadiness.ReadShardsAsync(Database, record, snapshot, token)
            .ConfigureAwait(false);
        var isReady = ProjectionCopyReadiness.NotReady(record, shards, snapshot.Now).Count == 0;

        if (isReady != (record.ReadySince != null))
        {
            // When somebody else changed the record in between, the next look decides again
            await storage.TryUpdateAsync(record with { ReadySince = isReady ? snapshot.Now : null }, token)
                .ConfigureAwait(false);

            Logger.LogInformation("The switchover of projection {ProjectionName} in database {DatabaseIdentifier} is {Ready} for the switch",
                record.ProjectionName, Database.Identifier, isReady ? "ready" : "not ready");

            homes[0].ConsideredAt = default;
            return isReady ? TimeSpan.Zero : CopyPolling.Active;
        }

        if (!isReady) return CopyPolling.Active;

        var isAutomatic = record.SwitchesByItselfAt(snapshot.Now);
        if (record.LastComparison == null || (isAutomatic && record.NeedsComparison(snapshot.Now)))
        {
            compareDocuments(storage, record);
            return CopyPolling.Active;
        }

        if (!isAutomatic) return CopyPolling.Active;
        if (record.LastAttempt is { Switched: false } last && snapshot.Now - last.EndedAt < AfterFailedAttempt)
        {
            return CopyPolling.Active;
        }

        // The status has the notices that hold it
        if ((await ProjectionCopyReadiness.FindForPersonAsync(Database, record, token).ConfigureAwait(false)).Count > 0)
        {
            return CopyPolling.Active;
        }

        var check = await storage.CheckAsync(record.ProjectionName, record.Version, token).ConfigureAwait(false);
        var against = check.Ok ? check.Notices.Where(x => x.NeedsPerson).ToArray() : check.Problems.ToArray();
        if (against.Length == 0)
        {
            // The checks took a while. The time limit is compared with the database's clock once more, and the write
            // only goes through if nobody changed the record since: a person who holds it, or a later limit.
            var latest = await fetchCopiesAsync(token).ConfigureAwait(false);
            var current = latest.Find(record.ProjectionName, record.Version);
            if (current?.Revision == record.Revision && current.SwitchesByItselfAt(latest.Now))
            {
                await storage.TryUpdateAsync(current.Begin(latest.Now, CopyNode), token).ConfigureAwait(false);
            }

            return TimeSpan.Zero;
        }

        // Nothing was held, but the status should say why nothing happens
        await storage.TryUpdateAsync(record with
        {
            LastAttempt = new ProjectionSwitchAttempt
            {
                SwitchId = Guid.Empty,
                Direction = record.Direction,
                Switched = false,
                RequestedAt = snapshot.Now,
                EndedAt = snapshot.Now,
                Problems = against,
                Notices = check.Notices
            }
        }, token).ConfigureAwait(false);
        return CopyPolling.Active;
    }

    // It can take minutes, so it doesn't hold up the reports
    private void compareDocuments(IProjectionCopyStorage storage, ProjectionCopyRecord record)
    {
        CancellationToken token;
        lock (_copiesLock)
        {
            if (_copiesStopping == null) return;
            token = _copiesStopping.Token;
        }

        _comparisons.GetOrAdd(record.CopyId, copyId => Task.Run(async () =>
        {
            try
            {
                await ProjectionSwitchovers.CompareAsync(storage, record, token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                if (!token.IsCancellationRequested)
                {
                    Logger.LogWarning(e, "Could not compare the documents of the copy of projection {ProjectionName} in database {DatabaseIdentifier} with the live ones",
                        record.ProjectionName, Database.Identifier);
                }
            }
            finally
            {
                _comparisons.TryRemove(copyId, out _);
                wakeCopies();
            }
        }, CancellationToken.None));
    }

    // ---- the switch ----

    private async Task<TimeSpan> takePartInSwitchAsync(ProjectionCopyRecord record, CopyHome[] homes,
        ProjectionCopySnapshot snapshot, CancellationToken token)
    {
        var storage = _store.ProjectionCopyStorageFor(Database);

        if (snapshot.Now > record.SwitchDeadline)
        {
            return await giveUpAsync(storage, record, snapshot.Now, [timedOut(record)], token).ConfigureAwait(false);
        }

        if (describeOtherDefinition(record) is { } difference)
        {
            return await giveUpAsync(storage, record, snapshot.Now,
            [
                new ProjectionCopyProblem(ProjectionCopyCodes.DefinitionDiffers,
                    $"Node {CopyNode} runs other code than the copy was built with. {difference}")
            ], token).ConfigureAwait(false);
        }

        var arriving = homes.Where(x => x.SwitchId != record.SwitchId).ToArray();
        if (arriving.Length > 0)
        {
            await holdLiveAsync(record, arriving, token).ConfigureAwait(false);
            await reportAsync(record, homes, snapshot, token).ConfigureAwait(false);

            // The live shards are stopped, so nothing is parked any more after this
            var parked = await ProjectionCopyReadiness.ParkedCountsAsync(Database, record, token).ConfigureAwait(false);
            var problems = arriving.Select(x => (x.Name, Count: ProjectionCopyReadiness.ParkedOf(parked, x.Name)))
                .Where(x => x.Count > 0).Select(x => ProjectionCopyReadiness.Parked(x.Name, x.Count)).ToArray();
            if (problems.Length > 0)
            {
                return await giveUpAsync(storage, record, snapshot.Now, problems, token).ConfigureAwait(false);
            }
        }

        await eachAsync(homes.Where(x => x.Stage != ProjectionCopyStage.CaughtUp),
            home => withGateAsync(home, () => catchUpToLiveAsync(home, record, snapshot.Now, token)), token)
            .ConfigureAwait(false);

        if (homes.Any(x => x is { Left: false, Problem: not null }))
        {
            return await giveUpAsync(storage, record, snapshot.Now,
                homes.Where(x => !x.Left).Select(x => x.Problem).OfType<ProjectionCopyProblem>().ToArray(), token)
                .ConfigureAwait(false);
        }

        await reportAsync(record, homes, snapshot, token).ConfigureAwait(false);

        // A new look, with what the other nodes and this one have just written
        snapshot = await fetchCopiesAsync(token).ConfigureAwait(false);
        var current = snapshot.Find(record.ProjectionName, record.Version);
        if (current?.State != ProjectionCopyState.Switching || current.SwitchId != record.SwitchId) return TimeSpan.Zero;

        var expected = await ProjectionCopyReadiness.ReadExpectedAsync(Database, current, token).ConfigureAwait(false);
        var missing = ProjectionSwitch.NotCaughtUp(current, snapshot, expected.Positions, expected.IsRegistered);

        if (missing.Count > 0)
        {
            return snapshot.Now > current.CatchUpDeadline
                ? await giveUpAsync(storage, current, snapshot.Now, missing, token).ConfigureAwait(false)
                : CopyPolling.Switching;
        }

        return await switchAsync(storage, current, expected.Positions, snapshot.Now, token).ConfigureAwait(false);
    }

    private async Task holdLiveAsync(ProjectionCopyRecord record, CopyHome[] homes, CancellationToken token)
    {
        // Before the lock: a start that is waiting for it finds the shard held
        foreach (var home in homes) home.Held = true;

        await _semaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var agents = homes.Select(x => _agents.TryFind(x.Name.Identity, out var agent) ? agent : null)
                .OfType<ISubscriptionAgent>().ToArray();

            Logger.LogInformation(
                "Holding {Count} live shards of projection {ProjectionName} in database {DatabaseIdentifier} for the switch of its tables",
                homes.Length, record.ProjectionName, Database.Identifier);

            using var bound = stopAndDrainCancellation();
            await Task.WhenAll(agents.Select(async agent =>
            {
                try
                {
                    if (agent.Status == AgentStatus.Running)
                    {
                        await agent.StopAndDrainAsync(bound.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception e)
                {
                    // Whatever it still commits moves the position, and then the store refuses the switch
                    Logger.LogError(e, "Error trying to stop projection shard {Name} for the switch of its tables",
                        agent.Name.Identity);
                }
            })).ConfigureAwait(false);

            foreach (var agent in agents)
            {
                _agents = _agents.RebuiltWithout(agent.Name.Identity);
                await disposeAgentAsync(agent).ConfigureAwait(false);
            }

            syncTenantPolling();
        }
        finally
        {
            _semaphore.Release();
        }

        await eachAsync(homes, async home =>
        {
            home.StoppedAt = await Database.ProjectionProgressFor(home.Name, token).ConfigureAwait(false);
            home.Stage = ProjectionCopyStage.LiveStopped;
            home.Problem = null;
            home.NextTry = null;
            home.SwitchId = record.SwitchId;
        }, token).ConfigureAwait(false);
    }

    // Under the home's gate
    private async Task catchUpToLiveAsync(CopyHome home, ProjectionCopyRecord record, DateTimeOffset now,
        CancellationToken token)
    {
        if (home.Copy == null)
        {
            home.CopyPosition = await Database.ProjectionProgressFor(home.Name.ForCopy(), token).ConfigureAwait(false);
        }

        if (home.Copy != null || home.CopyPosition != home.StoppedAt)
        {
            await runCopyAsync(home, record, home.StoppedAt, now, token).ConfigureAwait(false);
            home.Stage = ProjectionCopyStage.LiveStopped;
            if (home.Copy == null || home.CopyPosition < home.StoppedAt) return;

            await stopCopyAsync(home).ConfigureAwait(false);
            home.CopyPosition = await Database.ProjectionProgressFor(home.Name.ForCopy(), token).ConfigureAwait(false);
        }

        if (home.CopyPosition == home.StoppedAt)
        {
            home.Stage = ProjectionCopyStage.CaughtUp;
        }
        else
        {
            home.Problem = new ProjectionCopyProblem(ProjectionCopyCodes.NotSamePosition,
                $"The copy is at {home.CopyPosition} and the live shard stopped at {home.StoppedAt}.").On(home.Name);
        }
    }

    private async Task<TimeSpan> switchAsync(IProjectionCopyStorage storage, ProjectionCopyRecord record,
        IReadOnlyList<ProjectionPosition> expected, DateTimeOffset now, CancellationToken token)
    {
        var limit = record.SwitchDeadline!.Value - now;
        if (limit > record.SwitchTimeout) limit = record.SwitchTimeout;

        ProjectionSwitchResult result;
        try
        {
            result = await storage
                .SwitchAsync(new ProjectionSwitchRequest(record, record.Complete(now), expected, limit), token)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Logger.LogError(e, "Error in the switch of the tables of projection {ProjectionName} in database {DatabaseIdentifier}",
                record.ProjectionName, Database.Identifier);

            // It can have gone through all the same, when the connection was lost during the commit. Then this changes
            // nothing, because the record is not at this revision any more.
            return await giveUpAsync(storage, record, now, [new ProjectionCopyProblem(ProjectionCopyCodes.Error, e.Message)],
                token).ConfigureAwait(false);
        }

        switch (result.Outcome)
        {
            case ProjectionSwitchOutcome.Switched:
                Logger.LogInformation(
                    "Switched the tables of projection {ProjectionName} in database {DatabaseIdentifier}, {Direction}, with {Count} shards",
                    record.ProjectionName, Database.Identifier, record.Direction, expected.Count);

                if (result.Notices.Count > 0)
                {
                    await addNoticesAsync(storage, record, result.Notices, token).ConfigureAwait(false);
                }

                if (record.Direction == ProjectionCopyDirection.Forward)
                {
                    await reportRebuiltAsync(record.ProjectionName, null, token).ConfigureAwait(false);
                }

                return TimeSpan.Zero;

            case ProjectionSwitchOutcome.Refused:
                return await giveUpAsync(storage, record, now, result.Problems, token, result.Notices)
                    .ConfigureAwait(false);

            case ProjectionSwitchOutcome.NotSwitching:
                return TimeSpan.Zero;

            default:
                return CopyPolling.Switching;
        }
    }

    // The store writes what it knew before the commit together with the switch. What it found out after that is added here.
    private async Task addNoticesAsync(IProjectionCopyStorage storage, ProjectionCopyRecord record,
        IReadOnlyList<ProjectionCopyProblem> notices, CancellationToken token)
    {
        Logger.LogWarning(
            "The switch of the tables of projection {ProjectionName} in database {DatabaseIdentifier} went through. {Notices}",
            record.ProjectionName, Database.Identifier, notices.Select(x => x.ToString()).Join("; "));

        try
        {
            var current = (await fetchCopiesAsync(token).ConfigureAwait(false)).Find(record.ProjectionName, record.Version);
            if (current?.LastAttempt is not { } attempt || attempt.SwitchId != record.SwitchId) return;

            var missing = notices.Except(attempt.Notices).ToArray();
            if (missing.Length == 0) return;

            await storage.TryUpdateAsync(
                current with { LastAttempt = attempt with { Notices = [..attempt.Notices, ..missing] } }, token)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            // The switch is done, and the notices are in the log
            Logger.LogError(e, "Could not store the notices of the switch of projection {ProjectionName}", record.ProjectionName);
        }
    }

    private static ProjectionCopyProblem timedOut(ProjectionCopyRecord record)
        => new(ProjectionCopyCodes.TimedOut,
            $"The switch was not done {record.CatchUpTimeout + record.SwitchTimeout} after it was asked for.");

    // Back to building. False from the store means that the record moved on without this node, or that a switch is in its
    // transaction, and the next look sees which.
    private async Task<TimeSpan> giveUpAsync(IProjectionCopyStorage storage, ProjectionCopyRecord record,
        DateTimeOffset now, IReadOnlyList<ProjectionCopyProblem> problems, CancellationToken token,
        IReadOnlyList<ProjectionCopyProblem>? notices = null)
    {
        if (!await storage.TryUpdateAsync(record.GiveUp(now, problems, notices), token).ConfigureAwait(false))
        {
            return CopyPolling.Switching;
        }

        Logger.LogWarning(
            "Gave up the switch of the tables of projection {ProjectionName} in database {DatabaseIdentifier}. The live shards go on, and so does the copy. {Problems}",
            record.ProjectionName, Database.Identifier, problems.Select(x => x.ToString()).Join("; "));
        return TimeSpan.Zero;
    }

    // ---- and on ----

    // Start the live shards again that a switch held or that missed one. False when one of them has to be tried again.
    private async Task<bool> startLiveAgainAsync(CopyHome[] homes, CancellationToken token)
    {
        var waiting = homes.Where(x => x is { StartLive: true, Held: false, Left: false }).ToArray();
        if (waiting.Length == 0) return true;

        await ensureHighWaterDetectionAsync().ConfigureAwait(false);

        // As a start by name does it: a tenant's high water has to be known before its shard starts
        var tenants = _tenantHighWater == null
            ? []
            : waiting.Select(x => x.Name.TenantId).OfType<string>().Distinct().ToArray();
        foreach (var tenant in tenants) _tenantHighWater!.PolledTenants.Pin(tenant);

        try
        {
            if (tenants.Length > 0) await pollTenantHighWaterAsync().ConfigureAwait(false);

            // Under the gate, so that a shard this daemon is asked to stop meanwhile doesn't come back
            await eachAsync(waiting, home => withGateAsync(home, async () =>
            {
                if (await startRegisteredShardAsync(home.Shard, home.FollowInRebuildMode).ConfigureAwait(false) ||
                    (_agents.TryFind(home.Name.Identity, out var agent) && agent.Status == AgentStatus.Running))
                {
                    home.StartLive = false;
                }
            }), token).ConfigureAwait(false);
        }
        finally
        {
            foreach (var tenant in tenants) _tenantHighWater!.PolledTenants.Unpin(tenant);
        }

        // One with other code than the switched tables is asked again at the slow pace, until the definitions match
        return waiting.All(x => !x.StartLive || x.MissedSwitch || x.Held);
    }
}
