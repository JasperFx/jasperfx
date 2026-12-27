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

    private readonly Func<ValueTask<IReadOnlyList<IEventDatabase>>> _databases;
    private readonly IProjectionRolloutStorage _storage;
    private readonly ILogger _logger;
    private readonly Func<IReadOnlyList<RegisteredVersion>> _registered;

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
        _registered = registered;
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
                .Select(x => new RegisteredVersion(x.Name.Name, x.Name.Version, x.Options.WaitsForRelease))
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
    public async Task<bool> ReleaseAsync(string projectionName, uint? version = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        if (findWaiting(projectionName, version) is not { } waiting) return false;

        await readAsync(token).ConfigureAwait(false);
        if (!isHeld(waiting)) return false;

        var stored = _snapshot.StateOf(waiting);
        var record = (stored ?? new ProjectionRolloutRecord(waiting.Name, waiting.Version,
            ProjectionRolloutRecord.StoreScope, "")) with { State = nameof(ProjectionRolloutState.Building) };

        var released = await _storage.TryChangeStateAsync(record, stored?.State, token).ConfigureAwait(false);

        await readAsync(token).ConfigureAwait(false);
        return released;
    }

    /// <summary>
    ///     The state of every registered version that waits, or waited, for a release: those registered with
    ///     <see cref="AsyncOptions.StartWhenReleased" />. Read from the storage, not from what this process remembers.
    /// </summary>
    public async Task<IReadOnlyList<ProjectionRollout>> AllAsync(CancellationToken token = default)
    {
        var waiting = waitingVersions();
        if (waiting.Count == 0) return [];

        await readAsync(token).ConfigureAwait(false);

        return waiting
            .Select(rolloutOf)
            .OrderBy(x => x.ProjectionName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Version)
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
    internal static string DescribeHeld(ShardName name)
        => $"Version {name.Version} of '{name.Name}' is registered with {nameof(AsyncOptions.StartWhenReleased)}() and has not been released. Release it with 'projections release {name.Name} --version {name.Version}' on the command line, or with {nameof(ProjectionRollouts)}.{nameof(ReleaseAsync)}(\"{name.Name}\", {name.Version}).";

    private VersionKey? findWaiting(string projectionName, uint? version)
    {
        var named = findRegistered(projectionName, version);

        return named
            .Where(x => x.WaitsForRelease && (version == null || x.Version == version))
            .OrderByDescending(x => x.Version)
            .Select(x => (VersionKey?)new VersionKey(x.Name, x.Version))
            .FirstOrDefault();
    }

    private IReadOnlyList<RegisteredVersion> findRegistered(string projectionName, uint? version)
    {
        var registered = _registered();
        var named = registered.Where(x => x.Name.EqualsIgnoreCase(projectionName)).ToArray();
        if (named.Length == 0)
        {
            throw new ArgumentException(
                $"'{projectionName}' is not a registered asynchronous projection or subscription. Registered: [{registered.Select(x => x.Name).Distinct().Join(", ")}]",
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
        => _registered().Where(x => x.WaitsForRelease).Select(x => new VersionKey(x.Name, x.Version)).ToHashSet();

    private bool isHeld(VersionKey key)
        => _snapshot.StateOf(key) is { } stored
            ? ProjectionRollout.ParseState(stored.State) == ProjectionRolloutState.Held
            : waitingVersions().Contains(key);

    private bool needsRefresh() => waitingVersions().Any(isHeld);

    private ProjectionRollout rolloutOf(VersionKey key)
        => _snapshot.StateOf(key) is { } stored
            ? new ProjectionRollout(key.Name, key.Version, ProjectionRollout.ParseState(stored.State),
                stored.PriorVersion, stored.StateSince)
            : new ProjectionRollout(key.Name, key.Version,
                isHeld(key) ? ProjectionRolloutState.Held : ProjectionRolloutState.Building);

    // Always asks the storage, and fails when it can't be reached: an answer to a caller has to be based on something
    private async Task readAsync(CancellationToken token)
    {
        var before = _snapshot;
        var startedAt = Stopwatch.GetTimestamp();
        _snapshot = new Snapshot(await _storage.FetchAsync(token).ConfigureAwait(false));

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
                new ProjectionRolloutRecord(key.Name, key.Version, ProjectionRolloutRecord.StoreScope,
                    nameof(ProjectionRolloutState.Building)), null, token).ConfigureAwait(false);
            _snapshot = new Snapshot(await _storage.FetchAsync(token).ConfigureAwait(false));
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

    private void reportHeld()
    {
        if (Interlocked.Exchange(ref _heldReported, 1) == 1) return;

        foreach (var key in waitingVersions().Where(isHeld))
        {
            _logger.LogInformation("Version {Version} of {Projection} is held and does not run until it is released",
                key.Version, key.Name);
        }
    }

    internal readonly record struct RegisteredVersion(string Name, uint Version, bool WaitsForRelease);

    private readonly record struct VersionKey(string Name, uint Version);

    private sealed class Snapshot
    {
        public static readonly Snapshot Empty = new(new ProjectionRolloutSnapshot(default, []));

        private readonly Dictionary<VersionKey, ProjectionRolloutRecord> _states;

        public Snapshot(ProjectionRolloutSnapshot stored)
        {
            _states = stored.Records.Where(x => x.IsStore)
                .ToDictionary(x => new VersionKey(x.ProjectionName, x.Version));
        }

        public ProjectionRolloutRecord? StateOf(VersionKey key) => _states.GetValueOrDefault(key);
    }
}
