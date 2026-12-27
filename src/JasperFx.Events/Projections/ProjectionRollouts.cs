using System.Collections.Concurrent;
using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections;

/// <summary>
///     Releases the projection and subscription versions that were registered with
///     <see cref="AsyncOptions.StartWhenReleased" />, and reports which are still held (marten#6420). One instance
///     per event store, reached through <see cref="IEventStore.ProjectionRollouts" />.
/// </summary>
/// <remarks>
///     <para>
///     The state of a version is one decision for the whole store, stored in one place
///     (<see cref="IProjectionRolloutStorage" />). Reading it is one query, however many databases the store has, and a
///     database that is added later follows it without anything being stored for it.
///     </para>
///     <para>
///     Nothing is read or written for a projection that does not opt in, and nothing is stored for a version that was
///     never released, so a held version that is replaced by a newer one leaves nothing behind.
///     </para>
/// </remarks>
public sealed partial class ProjectionRollouts
{
    // How many databases are asked at the same time whether a waiting version ran before it was told to wait
    private const int ConcurrentProgressReads = 8;

    // How many databases to look at to find out which version is served. The first one with any progress settles it
    internal const int MaximumSampledDatabases = 8;

    private readonly Func<ValueTask<IReadOnlyList<IEventDatabase>>> _databases;
    private readonly IProjectionRolloutStorage _storage;
    private readonly ILogger _logger;

    // What the storage said last. Replaced as a whole, so a reader always sees one moment
    private volatile Snapshot _snapshot = Snapshot.Empty;

    // The versions whose progress was looked at, which only matters while nothing is stored for them
    private readonly ConcurrentDictionary<VersionKey, bool> _inspected = new();

    // Per waiting version, the databases that answered without progress of it, so a database that could not be read
    // is the only one asked again on the next refresh
    private readonly ConcurrentDictionary<VersionKey, ConcurrentDictionary<string, bool>> _answeredWithoutProgress = new();

    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private long _readAt;
    private int _heldReported;

    internal ProjectionRollouts(Func<IReadOnlyList<RegisteredVersion>> registered,
        Func<ValueTask<IReadOnlyList<IEventDatabase>>> databases, IProjectionRolloutStorage storage, ILogger logger)
    {
        _registeredInCode = registered;
        _databases = databases;
        _storage = storage;
        _logger = logger;
    }

    /// <summary>
    ///     The rollouts of <paramref name="store" />. An event store builds this once and returns it from
    ///     <see cref="IEventStore.ProjectionRollouts" />.
    /// </summary>
    public static ProjectionRollouts For<TOperations, TQuerySession>(IEventStore<TOperations, TQuerySession> store,
        IProjectionRolloutStorage storage, ILogger logger) where TOperations : TQuerySession, IStorageOperations
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(logger);

        return new ProjectionRollouts(
            () => store.AllShards()
                .Select(x => new RegisteredVersion(x.Name.Name, x.Name.Version, x.WaitsForRelease, x.PriorVersion)
                {
                    KeepsServedVersion = x.KeepsServedVersion, ExpectedPriorVersion = x.ExpectedPriorVersion,
                    PriorVersionProblem = x.PriorVersionProblem,
                    Release = x.Release
                })
                .Distinct()
                .ToArray(),
            store.AllDatabases,
            storage,
            logger);
    }

    /// <summary>
    ///     Where the states are stored. For the event store that implements it and for tools: releasing a version goes
    ///     through <see cref="ReleaseAsync" />.
    /// </summary>
    public IProjectionRolloutStorage Storage => _storage;

    /// <summary>
    ///     How old an answer of the storage may be for the start of a shard. A node with hundreds of databases and
    ///     tenants asks the same thing for each of them, and that is one question.
    /// </summary>
    internal TimeSpan MaximumAgeAtStart { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    ///     Release a held version, so that its agents start. Running applications pick the release up by themselves,
    ///     and it survives restarts and deployments. Does nothing when the version is not held, so it is safe to
    ///     call twice or from a schedule.
    /// </summary>
    /// <param name="projectionName">The projection or subscription name, without its version.</param>
    /// <param name="version">
    ///     The version to release. Leave it out to release whichever version this application registers.
    /// </param>
    /// <returns>True when this call released the version, false when there was nothing to release.</returns>
    /// <exception cref="ArgumentException">
    ///     This application registers no asynchronous projection or subscription by that name, or not that version.
    ///     A held version that was replaced by a newer one can no longer be released.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The version waits for another one that is still being built, see <see cref="ProjectionRollout.WaitsForVersion" />.
    /// </exception>
    public async Task<bool> ReleaseAsync(string projectionName, uint? version = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        // An unknown name or version is a mistake, also when the storage can't be reached
        findRegistered(projectionName, version);

        await readAsync(token).ConfigureAwait(false);
        if (findHeld(projectionName, version) is not { } waiting) return false;
        if (waitsFor(waiting) != null) throw new InvalidOperationException(describeHeld(waiting));

        var stored = _snapshot.StateOf(waiting);
        var record = (stored ?? new ProjectionRolloutRecord(waiting.Name, waiting.Version,
            ProjectionRolloutRecord.StoreScope, "")) with
        {
            State = nameof(ProjectionRolloutState.Building),
            PriorVersion = registered().FirstOrDefault(x => x.Name == waiting.Name && x.Version == waiting.Version)
                .PriorVersion ?? stored?.PriorVersion
        };

        // From an earlier attempt, if there was one
        await forgetReportsAsync(waiting, token).ConfigureAwait(false);

        var released = await _storage.TryChangeStateAsync(record, stored?.State, token).ConfigureAwait(false);

        await readAsync(token).ConfigureAwait(false);
        return released;
    }

    /// <summary>
    ///     The state of every registered version that waits, or waited, for a release, and of every one that keeps a prior
    ///     version. Also of a version of the same projection that another release is still building, because this
    ///     application may have to wait for that one, and of one that is not complete for everybody. Read from the storage,
    ///     not from what this process remembers.
    /// </summary>
    public async Task<IReadOnlyList<ProjectionRollout>> AllAsync(CancellationToken token = default)
    {
        var all = _registeredInCode();

        // A first version replaced nothing, so there is nothing to read about it. A later one can have an exemption that
        // was made by a release that did keep the prior version.
        if (!all.Any(x => x.WaitsForRelease || x.PriorVersion != null || x.KeepsServedVersion || x.Version > 1)) return [];

        await readAsync(token).ConfigureAwait(false);

        var elsewhere = _snapshot.States
            .Where(x => x.PriorVersion != null && (ProjectionRollout.ParseState(x.State) != ProjectionRolloutState.Retired ||
                                                   _snapshot.ExemptionsOf(new VersionKey(x.ProjectionName, x.Version)).Any()))
            .Where(x => all.Any(y => y.Name == x.ProjectionName))
            .Select(x => new VersionKey(x.ProjectionName, x.Version));

        var rollouts = all.Where(x => x.WaitsForRelease || x.PriorVersion != null)
            .Select(x => new VersionKey(x.Name, x.Version))
            .Concat(all.Where(x => x.KeepsServedVersion).Select(x => new VersionKey(x.Name, x.Version))
                .Where(x => _snapshot.StateOf(x) != null))
            .Concat(elsewhere)
            .Distinct()
            .Select(rolloutOf)
            .OrderBy(x => x.ProjectionName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Version)
            .ToArray();

        // The names of the databases, not a look into them
        var databases = rollouts.Any(isUnderway) ? await _databases().ConfigureAwait(false) : [];
        return rollouts.Select(x => isUnderway(x) ? x with { WaitingFor = waitingFor(x, databases) } : x).ToArray();

        static bool isUnderway(ProjectionRollout rollout) => rollout is
        {
            PriorVersion: not null, State: ProjectionRolloutState.Building or ProjectionRolloutState.CaughtUp
        };
    }

    private IReadOnlyList<ProjectionRolloutDatabase> waitingFor(ProjectionRollout rollout,
        IReadOnlyList<IEventDatabase> databases)
    {
        var reports = _snapshot.ReportsOf(new VersionKey(rollout.ProjectionName, rollout.Version))
            .ToDictionary(x => x.Database!, StringComparer.Ordinal);

        var key = new VersionKey(rollout.ProjectionName, rollout.Version);
        return databases.Where(x => !isExemptDatabase(key, x.Identifier)).Select(x => reports.TryGetValue(x.Identifier, out var report)
                ? new ProjectionRolloutDatabase(x.Identifier, ProjectionRollout.ParseState(report.State), report.Behind,
                    report.Detail, report.LastUpdated)
                : new ProjectionRolloutDatabase(x.Identifier, ProjectionRolloutState.Building, null,
                    "nothing reported yet", null))
            .Where(x => x.State <= rollout.State)
            .OrderByDescending(x => x.Behind ?? long.MaxValue)
            .ThenBy(x => x.Database, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    ///     Whether <paramref name="name" /> is held, as far as this process knows. Reads no database:
    ///     <see cref="RefreshAsync" /> is what brings a release in, and until its first call a version that waits
    ///     for a release counts as held.
    /// </summary>
    public bool IsHeld(ShardName name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return isHeld(new VersionKey(name.Name, name.Version));
    }

    /// <summary>
    ///     Look for releases this process has not seen yet. Whatever starts agents calls this before it asks which
    ///     shards there are. It never throws for a database that can't be reached: a version stays held until its
    ///     release has been read.
    /// </summary>
    /// <remarks>
    ///     Costs nothing when no version waits for a release, and one query for the whole store while one does.
    /// </remarks>
    public Task RefreshAsync(CancellationToken token = default) => refreshAsync(TimeSpan.Zero, token);

    // Callers that arrive together share a read, as long as it began after they asked
    private async Task refreshAsync(TimeSpan maximumAge, CancellationToken token)
    {
        if (!needsRefresh()) return;

        var oldest = Stopwatch.GetTimestamp() - (long)(maximumAge.TotalSeconds * Stopwatch.Frequency);

        await _refreshing.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!needsRefresh() || (_readAt != 0 && _readAt >= oldest)) return;

            await readAsync(token).ConfigureAwait(false);
            reportHeld();
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning(e,
                "Could not read the rollout state of the projection versions. A version that waits for its release stays held until this succeeds");
        }
        finally
        {
            _refreshing.Release();
        }
    }

    internal bool IsReleased(ShardName name) => !isHeld(new VersionKey(name.Name, name.Version));

    /// <summary>
    ///     The daemon's question right before it runs a shard that waits for a release: may it run?
    /// </summary>
    internal async Task<bool> TryStartAsync(ShardName name, CancellationToken token)
    {
        if (!IsReleased(name)) await refreshAsync(MaximumAgeAtStart, token).ConfigureAwait(false);
        return IsReleased(name);
    }

    /// <summary>
    ///     What to tell somebody who tries to run a held version.
    /// </summary>
    internal string DescribeHeld(ShardName name) => describeHeld(new VersionKey(name.Name, name.Version));

    private string describeHeld(VersionKey key)
    {
        if (waitsFor(key) is not { } other)
        {
            return $"Version {key.Version} of '{key.Name}' is registered with {nameof(AsyncOptions.StartWhenReleased)}() and has not been released. Release it with 'projections release {key.Name} --version {key.Version}' on the command line, or with {nameof(ProjectionRollouts)}.{nameof(ReleaseAsync)}(\"{key.Name}\", {key.Version}).";
        }

        return isComplete(other)
            ? $"Version {key.Version} of '{key.Name}' waits, because version {other.Version} was completed after this application started. It is built next to version {other.Version} as soon as this application starts again."
            : $"Version {key.Version} of '{key.Name}' waits, because version {other.Version} is still being built to replace version {other.PriorVersion}. Deploy the release with version {other.Version} again to complete that one first, or give it up with 'projections abandon {key.Name} --version {other.Version}'. Version {key.Version} starts by itself after that.";
    }

    private VersionKey? findHeld(string projectionName, uint? version)
    {
        var named = findRegistered(projectionName, version);

        return named
            .Where(x => version == null || x.Version == version)
            .OrderByDescending(x => x.Version)
            .Select(x => new VersionKey(x.Name, x.Version))
            .Where(isHeld)
            .Select(x => (VersionKey?)x)
            .FirstOrDefault();
    }

    private IReadOnlyList<RegisteredVersion> findRegistered(string projectionName, uint? version)
    {
        var all = registered();
        var named = all.Where(x => x.Name.EqualsIgnoreCase(projectionName)).ToArray();
        if (named.Length == 0)
        {
            throw new ArgumentException(
                $"'{projectionName}' is not a registered asynchronous projection or subscription. Registered: [{all.Select(x => x.Name).Distinct().Join(", ")}]",
                nameof(projectionName));
        }

        if (version.HasValue && named.All(x => x.Version != version))
        {
            throw new ArgumentException(
                $"Version {version} of '{named[0].Name}' is not registered in this application, which has version {named.Select(x => x.Version.ToString()).Join(", ")}.",
                nameof(version));
        }

        return named;
    }

    private HashSet<VersionKey> waitingVersions()
        => registered().Where(x => x.WaitsForRelease).Select(x => new VersionKey(x.Name, x.Version)).ToHashSet();

    private bool isHeld(VersionKey key)
        => _dropped.ContainsKey(key) || (_snapshot.StateOf(key) is { } stored
                ? ProjectionRollout.ParseState(stored.State) == ProjectionRolloutState.Held && !isServedAlone(key)
                : waitingVersions().Contains(key) || waitsFor(key) != null);

    private static bool isComplete(ProjectionRolloutRecord record) => ProjectionRollout.ParseState(record.State) is
        ProjectionRolloutState.Promoted or ProjectionRolloutState.Retired;

    // A new version is built next to the one that is served, one at a time. So this one waits while the one before it is
    // still being built, and also when that was completed after this process started, because then it is that version that
    // it should be built next to. Nothing is stored for that: it follows from the state of the other one.
    private ProjectionRolloutRecord? waitsFor(VersionKey key)
    {
        if (_snapshot.StateOf(key) is { } stored && ProjectionRollout.ParseState(stored.State) != ProjectionRolloutState.Held) return null;

        var version = registered().FirstOrDefault(x => x.Name == key.Name && x.Version == key.Version);
        if (version.PriorVersion is not { } prior || lastBefore(version) is not { } last) return null;

        return isComplete(last)
            ? last.Version > prior ? last : null
            : ProjectionRollout.ParseState(last.State) != ProjectionRolloutState.Held ? last : null;
    }

    private bool needsRefresh()
        => registered().Any(x => (x.WaitsForRelease || x.PriorVersion != null) && isHeld(new VersionKey(x.Name, x.Version)));

    private ProjectionRollout rolloutOf(VersionKey key)
    {
        var rollout = _snapshot.StateOf(key) is { } stored
            ? new ProjectionRollout(key.Name, key.Version, ProjectionRollout.ParseState(stored.State),
                stored.PriorVersion, stored.StateSince)
            {
                IsPaused = stored.PriorVersion != null &&
                           ProjectionRollout.ParseState(stored.State) != ProjectionRolloutState.Held &&
                           !isComplete(stored) && _snapshot.LiveNodes(NodeExpiry)
                               .All(x => x.ProjectionName != key.Name || x.Version != key.Version)
            }
            : new ProjectionRollout(key.Name, key.Version,
                isHeld(key) ? ProjectionRolloutState.Held : ProjectionRolloutState.Building,
                registered().FirstOrDefault(x => x.Name == key.Name && x.Version == key.Version).PriorVersion);

        return rollout with { WaitsForVersion = waitsFor(key)?.Version, Exemptions = exemptionsOf(key) };
    }

    private async Task<Snapshot> fetchAsync(CancellationToken token)
        => new(await _storage.FetchAsync(token).ConfigureAwait(false), Stopwatch.GetTimestamp());

    // Always asks the storage, and fails when it can't be reached: an answer to a caller has to be based on something
    private async Task readAsync(CancellationToken token)
    {
        var before = _snapshot;
        var startedAt = Stopwatch.GetTimestamp();
        _snapshot = await fetchAsync(token).ConfigureAwait(false);

        foreach (var key in waitingVersions().Where(x => _snapshot.StateOf(x) == null && !_inspected.ContainsKey(x)))
        {
            await releaseIfItRunsAlreadyAsync(key, token).ConfigureAwait(false);
        }

        _readAt = startedAt;

        foreach (var key in waitingVersions().Where(x => before.StateOf(x) == null && !isHeld(x)))
        {
            _logger.LogInformation("Version {Version} of {Projection} is released", key.Version, key.Name);
        }
    }

    // A version that has progress was running before it was asked to wait. Holding it now would stop a projection that
    // may well be the serving one, so it counts as released. That is stored, because a rebuild deletes the progress it
    // is concluded from.
    private async Task releaseIfItRunsAlreadyAsync(VersionKey key, CancellationToken token)
    {
        var ran = await ranBeforeAsync(key, token).ConfigureAwait(false);

        // A database that could not be read may be the one with the progress: it is asked again on the next refresh,
        // and until then the version stays held
        if (ran == null) return;

        if (ran == true)
        {
            _logger.LogInformation(
                "Version {Version} of {Projection} already has progress, so StartWhenReleased() does not hold it",
                key.Version, key.Name);

            await _storage.TryChangeStateAsync(
                storeRecord(key, ProjectionRolloutState.Building,
                    registered().FirstOrDefault(x => x.Name == key.Name && x.Version == key.Version).PriorVersion, null),
                null, token).ConfigureAwait(false);
            _snapshot = await fetchAsync(token).ConfigureAwait(false);
        }

        _inspected.TryAdd(key, true);
        _answeredWithoutProgress.TryRemove(key, out _);
    }

    /// <summary>
    ///     Whether this version of the projection has progress in any database of the store. Every database is asked
    ///     until one has it, because a version may have run in only some of them: a database that was added later, or
    ///     one that was down while the others caught up. A database that answered without progress is not asked again.
    ///     Null when no database has progress of the version and at least one could not be read, so nothing can be
    ///     concluded yet.
    /// </summary>
    private async Task<bool?> ranBeforeAsync(VersionKey key, CancellationToken token)
    {
        var answered = _answeredWithoutProgress.GetOrAdd(key, _ => new ConcurrentDictionary<string, bool>());
        var databases = (await _databases().ConfigureAwait(false))
            .Where(x => !answered.ContainsKey(x.Identifier))
            .ToArray();

        var ran = 0;
        var unreadable = 0;

        using var found = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            await Parallel.ForEachAsync(databases,
                new ParallelOptions { MaxDegreeOfParallelism = ConcurrentProgressReads, CancellationToken = found.Token },
                async (database, ct) =>
                {
                    try
                    {
                        var positions = await database.FetchProjectionPositionsAsync(key.Name, ct)
                            .ConfigureAwait(false);

                        if (positions.Any(x => x.Name.Version == key.Version && x.Sequence > 0))
                        {
                            Interlocked.Exchange(ref ran, 1);
                            await found.CancelAsync().ConfigureAwait(false);
                            return;
                        }

                        answered.TryAdd(database.Identifier, true);
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref unreadable);
                        _logger.LogWarning(e, "Could not read the progress of {Projection} from database {Database}",
                            key.Name, database.Identifier);
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref ran) == 1 && !token.IsCancellationRequested)
        {
            // The version was found in one database, which settles it for all of them
        }

        if (Volatile.Read(ref ran) == 1) return true;

        return Volatile.Read(ref unreadable) == 0 ? false : null;
    }

    /// <summary>
    ///     How far the versions of a projection are in one database that has any progress for it, which is what tells the
    ///     versions that ever ran in this store. Every version runs in every database, so the first database that knows
    ///     the projection settles it, and a few that don't are enough to conclude that it never ran. Null when none of
    ///     the databases that were tried could be reached.
    /// </summary>
    private async Task<IReadOnlyList<ProjectionPosition>?> sampleProgressAsync(string projectionName,
        CancellationToken token)
        => (await sampleAsync(projectionName, token).ConfigureAwait(false)).Progress;

    private async Task<(IReadOnlyList<ProjectionPosition>? Progress, bool HasEvents)> sampleAsync(string projectionName,
        CancellationToken token)
    {
        var (reached, hasEvents) = (false, false);
        foreach (var database in (await _databases().ConfigureAwait(false)).Take(MaximumSampledDatabases))
        {
            try
            {
                var positions = await database.FetchProjectionPositionsAsync(projectionName, token)
                    .ConfigureAwait(false);
                reached = true;

                if (positions.Any(x => x.Sequence > 0)) return (positions.Where(x => x.Sequence > 0).ToArray(), true);

                hasEvents = hasEvents || await database.FetchHighestEventSequenceNumber(token).ConfigureAwait(false) > 0;
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                _logger.LogWarning(e, "Could not read the progress of {Projection} from database {Database}",
                    projectionName, database.Identifier);
            }
        }

        return (reached ? [] : null, hasEvents);
    }

    private void reportHeld()
    {
        if (Interlocked.Exchange(ref _heldReported, 1) == 1) return;

        foreach (var key in waitingVersions().Where(x => isHeld(x) && waitsFor(x) == null))
        {
            _logger.LogInformation("Version {Version} of {Projection} is held and does not run until it is released",
                key.Version, key.Name);
        }

        foreach (var key in registered().Select(x => new VersionKey(x.Name, x.Version)).Distinct())
        {
            if (waitsFor(key) is { } other)
            {
                _logger.LogInformation(
                    "Version {Version} of {Projection} waits, because version {Other} is still being built and this application doesn't have that one",
                    key.Version, key.Name, other.Version);
            }
        }
    }

    internal readonly record struct RegisteredVersion(string Name, uint Version, bool WaitsForRelease,
        uint? PriorVersion = null)
    {
        /// <summary>
        ///     The prior version was looked up when the event store started, and there may be none to keep
        /// </summary>
        public bool KeepsServedVersion { get; init; }

        /// <summary>
        ///     The number in the code
        /// </summary>
        public uint? ExpectedPriorVersion { get; init; }

        public Exception? PriorVersionProblem { get; init; }

        public string? Release { get; init; }
    }

    private readonly record struct VersionKey(string Name, uint Version);

    private sealed class Snapshot
    {
        public static readonly Snapshot Empty = new(new ProjectionRolloutSnapshot(default, []), 0);

        private readonly Dictionary<VersionKey, ProjectionRolloutRecord> _states;
        private readonly Dictionary<(VersionKey, string), ProjectionRolloutRecord> _reports;
        private readonly ProjectionRolloutSnapshot _stored;
        private readonly IReadOnlyList<ProjectionRolloutRecord> _exemptions;

        public Snapshot(ProjectionRolloutSnapshot stored, long readAt)
        {
            _stored = stored;
            ReadAt = readAt;
            _exemptions = stored.Records.Where(x => x.State == ProjectionRolloutRecord.Exempt).ToArray();
            _states = stored.Records.Where(x => x.IsStore)
                .ToDictionary(x => new VersionKey(x.ProjectionName, x.Version));
            _reports = stored.Records.Where(x => x.Database != null)
                .ToDictionary(x => (new VersionKey(x.ProjectionName, x.Version), x.Database!));
        }

        public DateTimeOffset Now => _stored.Now;

        /// <summary>
        ///     The <see cref="Stopwatch" /> timestamp of <see cref="Now" />, or a moment later.
        /// </summary>
        public long ReadAt { get; }

        public ProjectionRolloutRecord? ReportOf(VersionKey key, string database) => _reports.GetValueOrDefault((key, database));

        public IReadOnlyCollection<ProjectionRolloutRecord> States => _states.Values;

        public ProjectionRolloutRecord? StateOf(VersionKey key) => _states.GetValueOrDefault(key);

        public IReadOnlyList<ProjectionRolloutRecord> ReportsOf(VersionKey key)
            => _stored.Records.Where(x => x.Database != null && x.ProjectionName == key.Name && x.Version == key.Version)
                .ToArray();

        public IEnumerable<ProjectionRolloutRecord> ExemptionsOf(VersionKey key)
            => _exemptions.Where(x => x.ProjectionName == key.Name && x.Version == key.Version);

        public IEnumerable<ProjectionRolloutRecord> LiveNodes(TimeSpan expiry) => _stored.LiveNodes(expiry);

        public IReadOnlyList<ProjectionRolloutRecord> GoneNodes(TimeSpan expiry)
            => _stored.Records.Where(x => x.IsNode && x.LastUpdated < _stored.Now - expiry).ToArray();
    }
}
