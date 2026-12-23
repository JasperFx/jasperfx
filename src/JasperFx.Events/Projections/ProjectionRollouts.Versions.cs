using System.Collections.Concurrent;
using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections;

// marten#6420: two versions of one projection next to each other. The daemon of a database reports how far it is, one
// loop per process brings that to the storage and draws the conclusion for the whole store.
public sealed partial class ProjectionRollouts : IAsyncDisposable
{
    private readonly ConcurrentDictionary<(VersionKey Key, string Database), Report> _reports = new();
    private readonly Guid _nodeId = Guid.NewGuid();
    private readonly object _watchLock = new();
    private CancellationTokenSource? _watching;
    private Task _watch = Task.CompletedTask;
    private volatile bool _runsAgents;
    private long _registeredAt;
    private long _probedAt;

    /// <summary>
    ///     How often a process tells the storage that it is there, and repeats its reports.
    /// </summary>
    internal TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     How often a process looks at the state while a version is on its way.
    /// </summary>
    internal TimeSpan PollingInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     A process that was not heard of for this long is gone.
    /// </summary>
    internal TimeSpan NodeExpiry { get; set; } = TimeSpan.FromSeconds(100);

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
            .Concat(_registered().Where(x => x.Name.EqualsIgnoreCase(projectionName)).Select(x => x.Version))
            .Distinct().Order().ToArray();
    }

    /// <summary>
    ///     Give up on a version that is being built or was built. Its agents stop, the prior version gets the side effects
    ///     back if they had moved already, and the version is held until somebody releases it. After this a newer version
    ///     may take its place. What was built stays, so a later release continues from there.
    /// </summary>
    /// <returns>True when this call gave the version up, false when it was held already.</returns>
    /// <exception cref="InvalidOperationException">
    ///     The prior version is gone, so there is nothing to go back to.
    /// </exception>
    public async Task<bool> AbandonAsync(string projectionName, uint? version = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        var named = findRegistered(projectionName, version);
        var pair = named.Where(x => x.PriorVersion != null && (version == null || x.Version == version))
            .OrderByDescending(x => x.Version).FirstOrDefault();
        if (pair.Name == null)
        {
            throw new InvalidOperationException(
                $"'{named[0].Name}' keeps no prior version in this application, so there is no version to go back to.");
        }

        await readAsync(token).ConfigureAwait(false);

        var key = new VersionKey(pair.Name, pair.Version);
        while (true)
        {
            var stored = _snapshot.StateOf(key);
            var state = stored == null ? (ProjectionRolloutState?)null : ProjectionRollout.ParseState(stored.State);

            if (state == ProjectionRolloutState.Held) return false;
            if (state == ProjectionRolloutState.Retired)
            {
                throw new InvalidOperationException(
                    $"Version {pair.PriorVersion} of '{pair.Name}' was no longer kept up to date once version {pair.Version} replaced it, so version {pair.Version} can't be given up.");
            }

            var held = storeRecord(key, ProjectionRolloutState.Held, pair.PriorVersion);
            var changed = await _storage.TryChangeStateAsync(held, stored?.State, token).ConfigureAwait(false);
            if (changed) await forgetReportsAsync(key, token).ConfigureAwait(false);

            await readAsync(token).ConfigureAwait(false);
            if (changed) return true;
        }
    }

    // What was reported about an earlier attempt says nothing about the next one
    private Task forgetReportsAsync(VersionKey key, CancellationToken token)
    {
        foreach (var report in _reports.Keys.Where(x => x.Key == key).ToArray()) _reports.TryRemove(report, out _);

        var records = _snapshot.ReportsOf(key);
        return records.Count == 0 ? Task.CompletedTask : _storage.DeleteAsync(records, token);
    }

    private static ProjectionRolloutRecord storeRecord(VersionKey key, ProjectionRolloutState state, uint? prior)
        => new(key.Name, key.Version, ProjectionRolloutRecord.StoreScope, state.ToString()) { PriorVersion = prior };

    /// <summary>
    ///     The two versions between which the side effects of this shard are handed over, or null when its version is on
    ///     its own. Not only for a process that registers both: the release before the one that introduced the new version
    ///     and the one after it have to take part as well.
    /// </summary>
    internal ProjectionVersionPair? PairOf(ShardName name)
    {
        var registered = _registered().Where(x => x.Name == name.Name).ToArray();
        if (registered.FirstOrDefault(x => x.PriorVersion != null) is { Name: not null } both
            && (both.Version == name.Version || both.PriorVersion == name.Version))
        {
            return new ProjectionVersionPair(name.Name, both.PriorVersion!.Value, both.Version, true, true);
        }

        // Of several, the last one that involved this version
        return _snapshot.States
            .Where(x => x.ProjectionName == name.Name && x.PriorVersion != null)
            .Where(x => x.Version == name.Version || x.PriorVersion == name.Version)
            .OrderByDescending(x => x.Version)
            .Select(x => new ProjectionVersionPair(name.Name, x.PriorVersion!.Value, x.Version,
                x.PriorVersion == name.Version, x.Version == name.Version))
            .FirstOrDefault();
    }

    /// <summary>
    ///     Another process that is running registers this version.
    /// </summary>
    internal bool IsAlive(string projectionName, uint version)
        => _snapshot.LiveNodes(NodeExpiry).Any(x =>
            x.ProjectionName == projectionName && x.Version == version &&
            x.Scope != ProjectionRolloutRecord.NodeScope(_nodeId));

    /// <summary>
    ///     Make sure this process has read the state at least once. A failure is not the end: whatever starts without
    ///     knowing that it is one of two versions is stopped by the epoch in its progress row, and asks again.
    /// </summary>
    internal async Task EnsureReadAsync(CancellationToken token)
    {
        if (_readAt != 0) return;

        await _refreshing.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_readAt == 0) await readAsync(token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning(e, "Could not read the rollout state of the projection versions");
        }
        finally
        {
            _refreshing.Release();
        }
    }

    /// <summary>
    ///     What the daemon of a database knows about a new version there. Only remembered: the loop of this process brings
    ///     the reports of all its databases to the storage together.
    /// </summary>
    internal void ReportDatabase(string projectionName, uint version, uint prior, string database,
        ProjectionRolloutState state, long behind, string? detail)
    {
        var record = new ProjectionRolloutRecord(projectionName, version, ProjectionRolloutRecord.DatabaseScope(database),
            state.ToString()) { PriorVersion = prior, Behind = behind, Detail = detail };

        _reports.AddOrUpdate((new VersionKey(projectionName, version), database), _ => new Report(record, true),
            (_, last) => last.Record.State == record.State && !last.IsNews
                ? new Report(record, false)
                : new Report(record, true));
    }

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
            var mine = nodeRecords();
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

            var undecided = _reports.Values.Any(x => x.IsNews) || pairs().Any(x => _snapshot.StateOf(x.Key) is not { } state ||
                state.State is nameof(ProjectionRolloutState.Building) or nameof(ProjectionRolloutState.CaughtUp));

            try
            {
                var pause = undecided && PollingInterval < HeartbeatInterval ? PollingInterval : HeartbeatInterval;
                await Task.Delay(pause, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // Every version this process has a part in, with the one it follows up. Not only when it registers both.
    private IReadOnlyList<(VersionKey Key, uint Prior, bool RunsNext)> pairs()
        => _registered().Select(x => PairOf(ShardName.Compose(x.Name, version: x.Version)))
            .OfType<ProjectionVersionPair>()
            .Distinct()
            .Select(x => (new VersionKey(x.ProjectionName, x.Next), x.Prior, x.RunsNext))
            .ToArray();

    private IReadOnlyList<ProjectionRolloutRecord> nodeRecords()
    {
        var state = _runsAgents ? "Runs" : "Reads";
        return _registered().Select(x => ShardName.Compose(x.Name, version: x.Version))
            .Where(x => PairOf(x) != null)
            .Select(x => new ProjectionRolloutRecord(x.Name, x.Version, ProjectionRolloutRecord.NodeScope(_nodeId), state))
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
        if (_readAt == 0) await readAsync(token).ConfigureAwait(false);

        var heartbeat = _registeredAt == 0 || Stopwatch.GetElapsedTime(_registeredAt) >= HeartbeatInterval;
        var reports = _reports.Where(x => heartbeat || x.Value.IsNews).ToArray();
        var records = reports.Select(x => x.Value.Record).ToList();
        if (heartbeat) records.AddRange(nodeRecords());

        if (records.Count > 0)
        {
            await _storage.WriteAsync(records, token).ConfigureAwait(false);
            if (heartbeat) _registeredAt = Stopwatch.GetTimestamp();

            // Unless there is newer news by now
            foreach (var (key, report) in reports) _reports.TryUpdate(key, report with { IsNews = false }, report);
        }

        await readAsync(token).ConfigureAwait(false);

        var changed = false;
        foreach (var (key, prior, runsNext) in pairs())
        {
            changed |= await concludeAsync(key, prior, runsNext, token).ConfigureAwait(false);
        }

        if (changed) await readAsync(token).ConfigureAwait(false);
        if (heartbeat && isLeader()) await forgetGoneNodesAsync(token).ConfigureAwait(false);
    }

    private async Task<bool> concludeAsync(VersionKey key, uint prior, bool runsNext, CancellationToken token)
    {
        var stored = _snapshot.StateOf(key);
        if (stored == null)
        {
            // Nothing holds it, so it is being built from the moment it is there
            return runsNext && !isHeld(key) && await _storage
                .TryChangeStateAsync(storeRecord(key, ProjectionRolloutState.Building, prior), null, token)
                .ConfigureAwait(false);
        }

        var state = ProjectionRollout.ParseState(stored.State);
        if (state is ProjectionRolloutState.Held or ProjectionRolloutState.Retired) return false;

        var next = await stateOfAllDatabasesAsync(key, state, token).ConfigureAwait(false);
        if (next == ProjectionRolloutState.Promoted && state == ProjectionRolloutState.Promoted
            && stored.StateSince < _snapshot.Now - NodeExpiry
            && !_registered().Any(x => x.Name == key.Name && x.Version == prior)
            && !IsAlive(key.Name, prior))
        {
            next = ProjectionRolloutState.Retired;
        }

        if (next == state) return false;

        var changed = await _storage
            .TryChangeStateAsync(storeRecord(key, next, stored.PriorVersion ?? prior), stored.State, token)
            .ConfigureAwait(false);
        if (changed)
        {
            _logger.LogInformation("Version {Version} of {Projection} went from {From} to {To}", key.Version, key.Name,
                state, next);
        }

        return changed;
    }

    // The version is as far as the database that is the least far
    private async Task<ProjectionRolloutState> stateOfAllDatabasesAsync(VersionKey key, ProjectionRolloutState current,
        CancellationToken token)
    {
        var reports = _snapshot.ReportsOf(key)
            .ToDictionary(x => x.Database!, x => ProjectionRollout.ParseState(x.State), StringComparer.Ordinal);

        // The list of databases is only interesting when none of the ones that reported are in the way
        var lowest = reports.Count == 0 ? ProjectionRolloutState.Building : reports.Values.Min();
        if (lowest <= ProjectionRolloutState.Building && current == ProjectionRolloutState.Building) return current;

        var databases = await _databases().ConfigureAwait(false);
        var missing = databases.Where(x => !reports.ContainsKey(x.Identifier)).ToArray();
        if (missing.Length > 0)
        {
            await probeAsync(key, missing, token).ConfigureAwait(false);

            // A database that was just added has nothing to say yet, and takes nothing back
            return current;
        }

        return databases.Count == 0 ? current : databases.Min(x => reports[x.Identifier]);
    }

    // Nothing runs for a database without tenants, so nobody reports about it. One process looks at a few of those at a
    // time, which is the only time a process looks into a database that isn't its own.
    private async Task probeAsync(VersionKey key, IReadOnlyList<IEventDatabase> silent, CancellationToken token)
    {
        if (!_runsAgents || !isLeader()) return;
        if (_probedAt != 0 && Stopwatch.GetElapsedTime(_probedAt) < PollingInterval) return;

        foreach (var database in silent.Take(MaximumSampledDatabases))
        {
            try
            {
                var positions = await database.FetchProjectionPositionsAsync(key.Name, token).ConfigureAwait(false);
                var prior = _snapshot.StateOf(key)?.PriorVersion;
                if (positions.Any(x => x.Name.Version == prior && x.Sequence > 0)) continue;

                ReportDatabase(key.Name, key.Version, prior ?? 0, database.Identifier, ProjectionRolloutState.Promoted, 0,
                    "nothing to build");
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

    private sealed record Report(ProjectionRolloutRecord Record, bool IsNews);
}
