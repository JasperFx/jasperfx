using System.Collections.Concurrent;
using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections;

// marten#6420: two versions of one projection next to each other. The daemon of a database reports how far it is, one
// loop per process brings that to the storage and draws the conclusion for the whole store.
public sealed partial class ProjectionRollouts : IAsyncDisposable
{
    // What still has to be brought to the storage. Every report is sent once: a daemon keeps reporting for as long as it
    // runs the agents of a database, and after that this process has nothing to say about it anymore.
    private readonly ConcurrentDictionary<(VersionKey Key, string Database), Report> _reports = new();
    private readonly Guid _nodeId = Guid.NewGuid();
    private readonly object _watchLock = new();
    private CancellationTokenSource? _watching;
    private Task _watch = Task.CompletedTask;
    private volatile bool _runsAgents;
    private long _registeredAt;
    private long _probedAt;
    private bool _settling;
    private volatile TaskCompletionSource _news = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _beating = new(1, 1);

    /// <summary>
    ///     How often a process tells the storage that it is there, and brings the reports that contain no news.
    /// </summary>
    internal TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     How often a process looks at the state while a version is on its way.
    /// </summary>
    internal TimeSpan PollingInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     A process that was not heard of for this long is gone.
    /// </summary>
    internal TimeSpan NodeExpiry { get; set; } = DefaultNodeExpiry;

    internal static readonly TimeSpan DefaultNodeExpiry = TimeSpan.FromSeconds(100);

    /// <summary>
    ///     The state of the version of <paramref name="name" /> as this process last read it, or null when nothing is
    ///     stored for it. Reads no database.
    /// </summary>
    public ProjectionRolloutState? StateOf(ShardName name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _snapshot.StateOf(new VersionKey(name.Name, name.Version)) is { } stored
            ? ProjectionRollout.ParseState(stored.State)
            : null;
    }

    /// <summary>
    ///     The versions of a projection that running applications register, this one included, as of the last time this
    ///     process looked. A version that nobody registers is not run by anything, nor read.
    /// </summary>
    public async Task<IReadOnlyList<uint>> LiveVersionsAsync(string projectionName, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        await readAsync(token).ConfigureAwait(false);
        return _snapshot.LiveNodes(NodeExpiry)
            .Where(x => x.ProjectionName.EqualsIgnoreCase(projectionName))
            .Select(x => x.Version)
            .Concat(registered().Where(x => x.Name.EqualsIgnoreCase(projectionName)).Select(x => x.Version))
            .Distinct().Order().ToArray();
    }

    /// <summary>
    ///     Give up on a version that is being built or was built. Its agents stop, the prior version gets the side effects
    ///     back if they had moved already, and the version is held until somebody releases it. After this a newer version
    ///     may take its place. What was built stays, so a later release continues from there.
    /// </summary>
    /// <returns>True when this call gave the version up, false when it was held already.</returns>
    /// <exception cref="InvalidOperationException">
    ///     The prior version is gone or is not kept up to date any more, so there is nothing to go back to.
    /// </exception>
    public Task<bool> AbandonAsync(string projectionName, uint? version = null, CancellationToken token = default)
        => AbandonAsync(projectionName, version, false, token);

    /// <summary>
    ///     Give up on a version, also when it replaced the prior version already. Nothing has kept the prior version up to
    ///     date since then, so whoever reads it after this gets old documents until it has caught up. It performs the side
    ///     effects from where the version that is given up stopped, so none is done twice and none is skipped.
    /// </summary>
    /// <remarks>
    ///     A process decides which version it serves when it starts. The ones that serve the version that is given up go on
    ///     with that until they start again.
    /// </remarks>
    /// <param name="projectionName">The projection name, without its version.</param>
    /// <param name="version">The version to give up, or null for the highest one that keeps a prior version.</param>
    /// <param name="acceptBehind">Go back to a prior version that is behind.</param>
    /// <param name="token">Cancels the call.</param>
    /// <returns>True when this call gave the version up, false when it was held already.</returns>
    /// <exception cref="InvalidOperationException">
    ///     The prior version is gone, or it is behind and <paramref name="acceptBehind" /> is false.
    /// </exception>
    public async Task<bool> AbandonAsync(string projectionName, uint? version, bool acceptBehind,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        await readAsync(token).ConfigureAwait(false);

        // Also a version of another release, such as the one that this application is waiting for to make room
        var known = knownPairs(findRegistered(projectionName, null)[0].Name)
            .Where(x => version == null || x.Pair.Next == version)
            .OrderByDescending(x => x.Pair.Next).ToArray();
        if (known.Length == 0)
        {
            throw new InvalidOperationException(
                $"There is no version{(version == null ? "" : $" {version}")} of '{projectionName}' that keeps a prior version, so there is no version to go back to.");
        }

        var pair = known[0].Pair;
        var key = new VersionKey(pair.ProjectionName, pair.Next);
        while (true)
        {
            var stored = _snapshot.StateOf(key);
            var state = stored == null ? (ProjectionRolloutState?)null : ProjectionRollout.ParseState(stored.State);

            if (state == ProjectionRolloutState.Held) return false;
            if (state == ProjectionRolloutState.Retired) await assertCanGoBackAsync(pair, acceptBehind, token).ConfigureAwait(false);

            var held = storeRecord(key, ProjectionRolloutState.Held, pair.Prior, stored);
            var changed = await _storage.TryChangeStateAsync(held, stored?.State, token).ConfigureAwait(false);
            if (changed) await forgetReportsAsync(key, token, true).ConfigureAwait(false);

            await readAsync(token).ConfigureAwait(false);
            if (changed) return true;
        }
    }

    private async Task assertCanGoBackAsync(ProjectionVersionPair pair, bool acceptBehind, CancellationToken token)
    {
        var (prior, name) = (pair.Prior, pair.ProjectionName);
        var positions = await sampleProgressAsync(name, token).ConfigureAwait(false)
                        ?? throw new InvalidOperationException(
                            $"Can't find out whether version {prior} of '{name}' is still there, because no database could be reached.");

        if (behindOf(pair, positions) is not { } behind)
        {
            throw new InvalidOperationException(
                $"Version {prior} of '{name}' is no longer there, or it was never built here, so version {pair.Next} can't be given up. Build a version {pair.Next + 1} instead.");
        }

        if (acceptBehind) return;

        throw new InvalidOperationException(
            $"Version {prior} of '{name}' was no longer kept up to date once version {pair.Next} replaced it. In one of the databases it is {behind} events behind. To go back all the same, use 'projections abandon {name} --version {pair.Next} --accept-behind'. Applications that start after that read version {prior}, with old documents until it has caught up.");
    }

    // Null when the prior version has no progress in the database that was read
    private static long? behindOf(ProjectionVersionPair pair, IReadOnlyList<ProjectionPosition> positions)
    {
        var stopped = positions.Where(x => x.Name.Version == pair.Prior).ToArray();
        return stopped.Length == 0
            ? null
            : Math.Max(0, stopped.Max(x => (positions.FirstOrDefault(y => y.Name.Identity == pair.NextOf(x.Name).Identity)?.Sequence ?? 0) - x.Sequence));
    }

    // What was reported about an earlier attempt says nothing about the next one
    private Task forgetReportsAsync(VersionKey key, CancellationToken token, bool isGivenUp = false)
    {
        foreach (var report in _reports.Keys.Where(x => x.Key == key).ToArray()) _reports.TryRemove(report, out _);

        var records = _snapshot.ReportsOf(key).ToList();
        if (isGivenUp) records.AddRange(_snapshot.ExemptionsOf(key));
        return records.Count == 0 ? Task.CompletedTask : _storage.DeleteAsync(records, token);
    }

    private static ProjectionRolloutRecord storeRecord(VersionKey key, ProjectionRolloutState state, uint? prior,
        ProjectionRolloutRecord? before)
        => new(key.Name, key.Version, ProjectionRolloutRecord.StoreScope, state.ToString())
        {
            PriorVersion = prior,
            Detail = state == ProjectionRolloutState.Retired && prior != null ? ProjectionRolloutRecord.RanAlone : before?.Detail
        };

    /// <summary>
    ///     Every two versions between which the side effects of this shard can be handed over, none when its version is on
    ///     its own. Not only the ones this process registers: the release before the one that introduced a version and
    ///     the one after it have to take part as well.
    /// </summary>
    internal IReadOnlyList<ProjectionVersionPair> PairsOf(ShardName name)
        => knownPairs(name.Name).Select(x => x.Pair).Where(x => x.Prior == name.Version || x.Next == name.Version)
            .ToArray();

    /// <summary>
    ///     The version that performs the side effects of a shard, given the stored progress of its versions.
    /// </summary>
    internal uint OwnerOf(ShardName name, IReadOnlyList<ProjectionPosition> versions)
        => ProjectionVersionPair.OwnerOf(name, knownPairs(name.Name), versions);

    /// <summary>
    ///     The version doesn't replace another one, or is done with that.
    /// </summary>
    internal bool IsFirst(string projectionName, uint version)
        => knownPairs(projectionName).All(x => x.Pair.Next != version || x.State == ProjectionRolloutState.Retired);

    private IReadOnlyList<(ProjectionVersionPair Pair, ProjectionRolloutState? State)> knownPairs(string projectionName)
    {
        var registered = this.registered().Where(x => x.Name == projectionName).ToArray();
        var stored = _snapshot.States.Where(x => x.ProjectionName == projectionName && x.PriorVersion != null)
            .Select(x => (x.Version, Prior: x.PriorVersion!.Value, State: (ProjectionRolloutState?)ProjectionRollout.ParseState(x.State)))
            .ToArray();

        // What is stored about a version goes before what the code says about it
        return registered.Where(x => x.PriorVersion != null && stored.All(y => y.Version != x.Version))
            .Select(x => (x.Version, Prior: x.PriorVersion!.Value, State: (ProjectionRolloutState?)null))
            .Concat(stored)
            .Select(x => (new ProjectionVersionPair(projectionName, x.Prior, x.Version, registers(x.Prior), registers(x.Version))
            {
                NextRanAlone = _snapshot.StateOf(new VersionKey(projectionName, x.Version))?.Detail == ProjectionRolloutRecord.RanAlone
            }, x.State))
            .ToArray();

        bool registers(uint version) => registered.Any(x => x.Version == version);
    }

    /// <summary>
    ///     This process has the version.
    /// </summary>
    internal bool Registers(string projectionName, uint version)
        => registered().Any(x => x.Name == projectionName && x.Version == version);

    /// <summary>
    ///     Another process that is running registers this version.
    /// </summary>
    /// <param name="projectionName">The projection name, without a version.</param>
    /// <param name="version">The version.</param>
    /// <param name="decided">
    ///     Leave out a process that is starting and may still find out that it doesn't need the version.
    /// </param>
    internal bool IsAlive(string projectionName, uint version, bool decided = false)
        => _snapshot.LiveNodes(NodeExpiry).Any(x =>
            x.ProjectionName == projectionName && x.Version == version && (!decided || x.State != Starts) &&
            x.Scope != ProjectionRolloutRecord.NodeScope(_nodeId));

    /// <summary>
    ///     Make sure this process has read the state at least once.
    /// </summary>
    /// <returns>False when the storage can't be reached.</returns>
    internal async Task<bool> EnsureReadAsync(CancellationToken token)
    {
        if (_readAt != 0) return true;

        await _refreshing.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_readAt == 0) await readAsync(token).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning(e, "Could not read the rollout state of the projection versions");
            return false;
        }
        finally
        {
            _refreshing.Release();
        }
    }

    /// <summary>
    ///     The state of a version as it is stored right now, or null when nothing is stored for it. One query.
    /// </summary>
    public async Task<ProjectionRolloutState?> FetchStateAsync(string projectionName, uint version,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        await ReadAgainAsync(token).ConfigureAwait(false);
        return StateOf(ShardName.Compose(projectionName, version: version));
    }

    /// <summary>
    ///     Whether the side effects of this shard are, or were, handed over between versions. The right to perform them
    ///     is stored with the progress of the shard then, and has to outlive a reset of that progress.
    /// </summary>
    public async Task<bool> HandsOverSideEffectsAsync(ShardName name, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (_readAt == 0) await ReadAgainAsync(token).ConfigureAwait(false);
        return PairsOf(name).Count > 0;
    }

    /// <summary>
    ///     Read the state, also when no version of this application waits for anything.
    /// </summary>
    internal async Task ReadAgainAsync(CancellationToken token)
    {
        await _refreshing.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await readAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _refreshing.Release();
        }
    }

    /// <summary>
    ///     The new version is about to be built again in a database, so it is incomplete there from now on. Stored
    ///     before anything is deleted.
    /// </summary>
    internal async Task StepBackAsync(ProjectionVersionPair pair, string database, CancellationToken token)
    {
        await readAsync(token).ConfigureAwait(false);

        var key = new VersionKey(pair.ProjectionName, pair.Next);
        if (_snapshot.StateOf(key) is not { State: not (nameof(ProjectionRolloutState.Held) or nameof(ProjectionRolloutState.Retired)) } stored) return;

        // As of now, so whatever was seen before this doesn't count anymore
        _reports.TryRemove((key, database), out _);
        await _storage.WriteAsync([databaseRecord(key, pair.Prior, database, ProjectionRolloutState.Building, 0, "rebuilding")],
            token).ConfigureAwait(false);

        if (stored.State != nameof(ProjectionRolloutState.Building))
        {
            await _storage.TryChangeStateAsync(storeRecord(key, ProjectionRolloutState.Building, pair.Prior, stored), stored.State,
                token).ConfigureAwait(false);
        }

        await readAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    ///     What the daemon of a database knows about a new version there. Only remembered: the loop of this process brings
    ///     the reports of all its databases to the storage together.
    /// </summary>
    /// <param name="readAt">
    ///     The <see cref="Stopwatch" /> timestamp from right before the progress was read, now if it is left out. A
    ///     report never replaces one of another node that looked later.
    /// </param>
    internal void ReportDatabase(string projectionName, uint version, uint prior, string database,
        ProjectionRolloutState state, long behind, string? detail, long? readAt = null)
    {
        var key = new VersionKey(projectionName, version);

        // The state is news if the others don't know it yet, the rest can wait for the heartbeat
        var isNews = _snapshot.ReportOf(key, database)?.State != state.ToString();
        _reports[(key, database)] = new Report(databaseRecord(key, prior, database, state, behind, detail), isNews,
            readAt ?? Stopwatch.GetTimestamp());

        if (isNews) _news.TrySetResult();
    }

    private static ProjectionRolloutRecord databaseRecord(VersionKey key, uint prior, string database,
        ProjectionRolloutState state, long behind, string? detail)
        => new(key.Name, key.Version, ProjectionRolloutRecord.DatabaseScope(database), state.ToString())
        {
            PriorVersion = prior, Behind = behind, Detail = detail
        };

    /// <summary>
    ///     Keep telling the storage which versions this process has, and keep up with what the others do, until
    ///     <see cref="StopWatchingAsync" />. The event store starts this once per process if a projection runs or reads
    ///     one of two versions. It is one loop, however many databases there are.
    /// </summary>
    /// <param name="runsAgents">This process builds projections, as opposed to only reading them.</param>
    public void Watch(bool runsAgents)
    {
        lock (_watchLock)
        {
            if (runsAgents && !_runsAgents)
            {
                _runsAgents = true;
                _registeredAt = 0;
            }

            if (_watching != null) return;

            _watching = new CancellationTokenSource();
            var token = _watching.Token;
            _watch = Task.Run(() => watchAsync(token), CancellationToken.None);
        }
    }

    /// <summary>
    ///     Stop the loop of <see cref="Watch" />, and say that this process is gone.
    /// </summary>
    public async Task StopWatchingAsync()
    {
        Task watch;
        lock (_watchLock)
        {
            if (_watching == null) return;

            _watching.Cancel();
            _watching.Dispose();
            _watching = null;
            _runsAgents = false;
            watch = _watch;
        }

        await watch.ConfigureAwait(false);

        try
        {
            var mine = nodeRecords(Starts);
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (mine.Count > 0) await _storage.DeleteAsync(mine, patience.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // It expires by itself
            _logger.LogDebug(e, "Could not remove this process from the rollout state");
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await StopWatchingAsync().ConfigureAwait(false);

    private async Task watchAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            _news = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await BeatAsync(token).ConfigureAwait(false);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                _logger.LogWarning(e, "Could not bring the rollout state of the projection versions up to date");
            }
            catch (Exception)
            {
                return;
            }

            try
            {
                // Whoever waits for the version hears it soon, and databases that arrive together share a write
                await Task.WhenAny(_news.Task, Task.Delay(PollingInterval, token)).ConfigureAwait(false);
                await Task.Delay(PollingInterval / 20, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // Also of versions that this process doesn't have, as long as it has the projection: nobody else may be left to
    // conclude anything about those
    private IEnumerable<ProjectionVersionPair> pairs()
        => registered().Select(x => x.Name).Distinct().SelectMany(knownPairs).Select(x => x.Pair);

    private IReadOnlyList<ProjectionRolloutRecord> nodeRecords(string state)
    {
        return registered().Where(x => PairsOf(ShardName.Compose(x.Name, version: x.Version)).Count > 0)
            .Select(x => new ProjectionRolloutRecord(x.Name, x.Version, ProjectionRolloutRecord.NodeScope(_nodeId), state)
            {
                Detail = x.Release
            })
            .Distinct()
            .ToArray();
    }

    // What Watch() says, for a caller that does the rounds itself
    internal void RunsAgents(bool runsAgents) => _runsAgents = runsAgents;

    /// <summary>
    ///     One round of <see cref="Watch" />: at most one write and one read, and a change of state now and then.
    /// </summary>
    internal async Task BeatAsync(CancellationToken token)
    {
        await _beating.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await beatAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _beating.Release();
        }
    }

    /// <summary>
    ///     Bring the reports of this process to the storage and draw the conclusions, for a caller that catches up and is
    ///     done after that. It doesn't count as a process that runs.
    /// </summary>
    internal async Task SettleAsync(CancellationToken token)
    {
        await _beating.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_readAt == 0) await readAsync(token).ConfigureAwait(false);
            await writeAsync(_reports.ToArray(), [], token).ConfigureAwait(false);

            _settling = true;
            var goesOn = true;
            for (var i = 0; goesOn && i < 5; i++)
            {
                await readAsync(token).ConfigureAwait(false);
                goesOn = await concludeAsync(token).ConfigureAwait(false);
            }

            if (goesOn) await readAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _settling = false;
            _beating.Release();
        }
    }

    private async Task<bool> concludeAsync(CancellationToken token)
    {
        var changed = false;
        foreach (var pair in pairs().ToArray()) changed |= await concludeAsync(pair, token).ConfigureAwait(false);
        return changed;
    }

    private async Task beatAsync(CancellationToken token)
    {
        if (_readAt == 0) await readAsync(token).ConfigureAwait(false);

        var heartbeat = _registeredAt == 0 || Stopwatch.GetElapsedTime(_registeredAt) >= HeartbeatInterval;
        var reports = _reports.Where(x => heartbeat || x.Value.IsNews).ToArray();
        await writeAsync(reports, heartbeat ? nodeRecords(_runsAgents ? "Runs" : "Reads") : [], token).ConfigureAwait(false);
        if (heartbeat) _registeredAt = Stopwatch.GetTimestamp();

        await readAsync(token).ConfigureAwait(false);

        await writeExemptTenantsAsync(heartbeat, token).ConfigureAwait(false);
        if (await concludeAsync(token).ConfigureAwait(false)) await readAsync(token).ConfigureAwait(false);
        if (heartbeat && isLeader()) await forgetGoneNodesAsync(token).ConfigureAwait(false);
    }

    private async Task writeAsync(IReadOnlyList<KeyValuePair<(VersionKey, string), Report>> reports,
        IReadOnlyList<ProjectionRolloutRecord> nodes, CancellationToken token)
    {
        if (reports.Count + nodes.Count == 0) return;

        // In the time of the storage, because that is the only clock that all nodes share
        var records = reports.Select(x => x.Value.Record with
        {
            ObservedAt = _snapshot.Now + Stopwatch.GetElapsedTime(_snapshot.ReadAt, x.Value.ReadAt)
        });
        await _storage.WriteAsync(records.Concat(nodes).ToArray(), token).ConfigureAwait(false);

        // Unless there is a newer one by now
        foreach (var report in reports) _reports.TryRemove(report);
    }

    private async Task<bool> concludeAsync(ProjectionVersionPair pair, CancellationToken token)
    {
        var (prior, runsNext) = (pair.Prior, pair.RunsNext);
        var key = new VersionKey(pair.ProjectionName, pair.Next);
        var stored = _snapshot.StateOf(key);
        if (stored == null)
        {
            // Nothing holds it, so it is being built from the moment it is there
            return runsNext && !isHeld(key) && await _storage
                .TryChangeStateAsync(storeRecord(key, ProjectionRolloutState.Building, prior, null), null, token)
                .ConfigureAwait(false);
        }

        var state = ProjectionRollout.ParseState(stored.State);
        if (state == ProjectionRolloutState.Retired && isServed(key.Name, prior))
        {
            // This process was out of reach for so long that the others thought it was gone, but it still serves the
            // prior version, which has to be kept up to date for that
            _logger.LogWarning(
                "Version {Prior} of {Projection} was considered to be gone, but this process still uses it", prior, key.Name);
            return await _storage
                .TryChangeStateAsync(storeRecord(key, ProjectionRolloutState.Promoted, prior, stored), stored.State, token)
                .ConfigureAwait(false);
        }

        if (state == ProjectionRolloutState.Held) return false;
        if (!runsNext && pair.RunsPrior && !IsAlive(key.Name, pair.Next)) return await pauseAsync(key, stored, token).ConfigureAwait(false);
        if (state == ProjectionRolloutState.Retired) return false;

        var next = await stateOfAllDatabasesAsync(key, state, token).ConfigureAwait(false);
        if (next == ProjectionRolloutState.Promoted && state == ProjectionRolloutState.Promoted
            && !pair.RunsPrior
            && !IsAlive(key.Name, prior))
        {
            next = ProjectionRolloutState.Retired;
        }

        if (next == state) return false;

        var changed = await _storage
            .TryChangeStateAsync(storeRecord(key, next, stored.PriorVersion ?? prior, stored), stored.State, token)
            .ConfigureAwait(false);
        if (changed)
        {
            _logger.LogInformation("Version {Version} of {Projection} went from {From} to {To}", key.Version, key.Name,
                state, next);
        }

        return changed;
    }

    // The release with this version was replaced or put back, and the prior version goes on. What this version had caught
    // up with doesn't count any more when it comes back, or it would be served before it is up to date.
    private async Task<bool> pauseAsync(VersionKey key, ProjectionRolloutRecord stored, CancellationToken token)
    {
        if (stored.State != nameof(ProjectionRolloutState.Building))
        {
            if (!await _storage
                    .TryChangeStateAsync(storeRecord(key, ProjectionRolloutState.Building, stored.PriorVersion, stored), stored.State, token)
                    .ConfigureAwait(false))
            {
                return false;
            }

            _logger.LogInformation(
                "Version {Version} of {Projection} was {State}, but no application has it any more. It goes on from where it is when it comes back",
                key.Version, key.Name, stored.State);
        }
        else if (_snapshot.ReportsOf(key).All(x => ProjectionRollout.ParseState(x.State) <= ProjectionRolloutState.Building))
        {
            return false;
        }

        await forgetReportsAsync(key, token).ConfigureAwait(false);
        return true;
    }

    // The version is as far as the database that is the least far
    private async Task<ProjectionRolloutState> stateOfAllDatabasesAsync(VersionKey key, ProjectionRolloutState current,
        CancellationToken token)
    {
        var reports = _snapshot.ReportsOf(key).Where(x => !isExemptDatabase(key, x.Database!))
            .ToDictionary(x => x.Database!, x => ProjectionRollout.ParseState(x.State), StringComparer.Ordinal);

        // The list of databases is only interesting when none of the ones that reported are in the way
        var lowest = reports.Count == 0 ? ProjectionRolloutState.Building : reports.Values.Min();
        if (lowest <= ProjectionRolloutState.Building && current == ProjectionRolloutState.Building) return current;

        var databases = (await _databases().ConfigureAwait(false)).Where(x => !isExemptDatabase(key, x.Identifier)).ToArray();
        var missing = databases.Where(x => !reports.ContainsKey(x.Identifier)).ToArray();
        if (missing.Length > 0)
        {
            await probeAsync(key, missing, token).ConfigureAwait(false);

            // A database that was just added has nothing to say yet, and takes nothing back
            return current;
        }

        return databases.Length == 0 ? current : databases.Min(x => reports[x.Identifier]);
    }

    // Nothing runs for a database without tenants, so nobody reports about it. One process looks at a few of those at a
    // time, which is the only time a process looks into a database that isn't its own.
    private async Task probeAsync(VersionKey key, IReadOnlyList<IEventDatabase> silent, CancellationToken token)
    {
        if (!_settling && (!_runsAgents || !isLeader())) return;
        if (!_settling && _probedAt != 0 && Stopwatch.GetElapsedTime(_probedAt) < PollingInterval) return;

        foreach (var database in silent.Take(MaximumSampledDatabases))
        {
            try
            {
                var readAt = Stopwatch.GetTimestamp();
                var positions = await database.FetchProjectionPositionsAsync(key.Name, token).ConfigureAwait(false);
                var prior = _snapshot.StateOf(key)?.PriorVersion;
                if (positions.Any(x => x.Name.Version == prior && x.Sequence > 0)) continue;

                ReportDatabase(key.Name, key.Version, prior ?? 0, database.Identifier, ProjectionRolloutState.Promoted, 0,
                    "nothing to build", readAt);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                _logger.LogWarning(e, "Could not read the progress of {Projection} from database {Database}", key.Name,
                    database.Identifier);
            }
        }

        _probedAt = Stopwatch.GetTimestamp();
    }

    // Good enough to keep all the others from doing the same work. Nothing goes wrong when two of them do.
    private bool isLeader()
    {
        var first = _snapshot.LiveNodes(NodeExpiry).Where(x => x.State == "Runs").Min(x => x.Scope);
        return first == null || first == ProjectionRolloutRecord.NodeScope(_nodeId);
    }

    private async Task forgetGoneNodesAsync(CancellationToken token)
    {
        var gone = _snapshot.GoneNodes(NodeExpiry * 10);
        if (gone.Count > 0) await _storage.DeleteAsync(gone, token).ConfigureAwait(false);
    }

    private sealed record Report(ProjectionRolloutRecord Record, bool IsNews, long ReadAt);
}
