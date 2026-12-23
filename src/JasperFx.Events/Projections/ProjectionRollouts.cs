using System.Collections.Concurrent;
using JasperFx.Core;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections;

/// <summary>
///     Releases the projection and subscription versions that were registered with
///     <see cref="AsyncOptions.StartWhenReleased" />, and reports which are still held (marten#6420). One instance
///     per event store, reached through <see cref="IEventStore.ProjectionRollouts" />.
/// </summary>
/// <remarks>
///     <para>
///     A release is one decision for the whole store. Every database keeps a copy of it next to its own progression
///     rows, and <b>one copy is enough</b>: a database that was unreachable during the release, or is added later,
///     follows the others and gets its copy when the version first starts there.
///     </para>
///     <para>
///     Only a release is stored. A version that is held has no row, so a held version that is replaced by a newer
///     one leaves nothing behind. Nothing is read or written for a projection that does not opt in.
///     </para>
/// </remarks>
public sealed class ProjectionRollouts
{
    private const int MaximumParallelDatabases = 8;

    private readonly Func<ValueTask<IReadOnlyList<IEventDatabase>>> _databases;
    private readonly ILogger _logger;
    private readonly Func<IReadOnlyList<RegisteredVersion>> _registered;

    // A release is final, so what this process has once seen released never has to be read again
    private readonly ConcurrentDictionary<VersionKey, ProjectionRollout> _released = new();

    // The databases known to hold their own copy of a release
    private readonly ConcurrentDictionary<(VersionKey Version, string Database), bool> _copies = new();

    // Databases that were read at least once, successfully or not, and those whose progression was looked at too
    private readonly ConcurrentDictionary<string, bool> _visited = new();
    private readonly ConcurrentDictionary<string, bool> _inspected = new();

    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private int _heldReported;
    private int _rotation;

    internal ProjectionRollouts(Func<IReadOnlyList<RegisteredVersion>> registered,
        Func<ValueTask<IReadOnlyList<IEventDatabase>>> databases, ILogger logger)
    {
        _registered = registered;
        _databases = databases;
        _logger = logger;
    }

    /// <summary>
    ///     The rollouts of <paramref name="store" />. An event store builds this once and returns it from
    ///     <see cref="IEventStore.ProjectionRollouts" />.
    /// </summary>
    public static ProjectionRollouts For<TOperations, TQuerySession>(IEventStore<TOperations, TQuerySession> store,
        ILogger logger) where TOperations : TQuerySession, IStorageOperations
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);

        return new ProjectionRollouts(
            () => store.AllShards()
                .Select(x => new RegisteredVersion(x.Name.Name, x.Name.Version, x.Options.WaitsForRelease))
                .Distinct()
                .ToArray(),
            store.AllDatabases,
            logger);
    }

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

        var databases = await _databases().ConfigureAwait(false);
        if (databases.Count == 0)
        {
            throw new InvalidOperationException(
                $"The release of '{waiting.Name}' version {waiting.Version} can't be stored, because this event store has no databases yet.");
        }

        await readAllAsync(databases, token).ConfigureAwait(false);
        var alreadyReleased = _released.ContainsKey(waiting);

        // Written everywhere even when it was released before: that puts back a copy an earlier release couldn't write
        var stored = 0;
        var failures = new ConcurrentBag<(string Database, Exception Exception)>();
        await forEachAsync(databases, async database =>
        {
            try
            {
                if (await storeCopyAsync(waiting, database, token).ConfigureAwait(false))
                {
                    Interlocked.Increment(ref stored);
                }
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                failures.Add((database.Identifier, e));
            }
        }, token).ConfigureAwait(false);

        if (failures.Count == databases.Count)
        {
            throw new AggregateException(
                $"The release of '{waiting.Name}' version {waiting.Version} could not be stored in any database.",
                failures.Select(x => x.Exception));
        }

        foreach (var (database, exception) in failures)
        {
            _logger.LogWarning(exception,
                "The release of {Projection} version {Version} could not be stored in database {Database}. It is released there too: the database gets its copy when the version starts on it",
                waiting.Name, waiting.Version, database);
        }

        markReleased(new ProjectionRollout(waiting.Name, waiting.Version, ProjectionRolloutState.Building,
            DateTimeOffset.UtcNow));

        return !alreadyReleased && stored > 0;
    }

    /// <summary>
    ///     The state of every registered version that waits, or waited, for a release: those registered with
    ///     <see cref="AsyncOptions.StartWhenReleased" />. Read from the databases, not from what this process
    ///     remembers.
    /// </summary>
    public async Task<IReadOnlyList<ProjectionRollout>> AllAsync(CancellationToken token = default)
    {
        var waiting = waitingVersions();
        if (waiting.Count == 0) return [];

        await readAllAsync(await _databases().ConfigureAwait(false), token).ConfigureAwait(false);

        return waiting
            .Select(x => _released.TryGetValue(x, out var rollout)
                ? rollout
                : new ProjectionRollout(x.Name, x.Version, ProjectionRolloutState.Held))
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
        return waitingVersions().Contains(new VersionKey(name.Name, name.Version)) && !IsReleased(name);
    }

    /// <summary>
    ///     Look for releases this process has not seen yet. Whatever starts agents calls this before it asks which
    ///     shards there are. It never throws for an unreachable database: a version stays held until its release has
    ///     been read.
    /// </summary>
    /// <remarks>
    ///     Costs nothing when no version waits for a release. While one does, the first call reads every database and
    ///     each later call reads the next one in turn, because every database gets a copy of a release.
    /// </remarks>
    public async Task RefreshAsync(CancellationToken token = default)
    {
        if (!anyUndecided()) return;

        await _refreshing.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Somebody else may have read the release while this call was waiting
            if (!anyUndecided()) return;

            var databases = await _databases().ConfigureAwait(false);
            if (databases.Count == 0) return;

            var unvisited = databases.Where(x => !_visited.ContainsKey(x.Identifier)).ToArray();
            IReadOnlyList<IEventDatabase> next = unvisited.Length > 0
                ? unvisited
                : [databases[(int)((uint)_rotation++ % (uint)databases.Count)]];

            await tryReadAsync(next, token).ConfigureAwait(false);
            reportHeld();
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning(e,
                "Could not look for released projection versions. A version that waits for its release stays held until this succeeds");
        }
        finally
        {
            _refreshing.Release();
        }
    }

    internal bool IsReleased(ShardName name) => _released.ContainsKey(new VersionKey(name.Name, name.Version));

    /// <summary>
    ///     The daemon's question right before it runs a shard that waits for a release: may it run on
    ///     <paramref name="database" />? Makes sure the database has its own copy of the release when it may.
    /// </summary>
    internal async Task<bool> TryStartAsync(ShardName name, IEventDatabase database, CancellationToken token)
    {
        var key = new VersionKey(name.Name, name.Version);

        if (!_released.ContainsKey(key)) await RefreshAsync(token).ConfigureAwait(false);

        // The refresh reads one database at a time, and this may not have been its turn
        if (!_released.ContainsKey(key)) await readAsync(database, token).ConfigureAwait(false);

        if (!_released.ContainsKey(key)) return false;

        try
        {
            await storeCopyAsync(key, database, token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            // Another database holds the release, so this one can go without until the next start
            _logger.LogWarning(e,
                "Could not store the release of {Projection} version {Version} in database {Database}",
                key.Name, key.Version, database.Identifier);
        }

        return true;
    }

    /// <summary>
    ///     What to tell somebody who tries to run a held version.
    /// </summary>
    internal static string DescribeHeld(ShardName name)
        => $"Version {name.Version} of '{name.Name}' is registered with {nameof(AsyncOptions.StartWhenReleased)}() and has not been released. Release it with 'projections release {name.Name} --version {name.Version}' on the command line, or with {nameof(ProjectionRollouts)}.{nameof(ReleaseAsync)}(\"{name.Name}\", {name.Version}).";

    private VersionKey? findWaiting(string projectionName, uint? version)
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

        return named
            .Where(x => x.WaitsForRelease && (version == null || x.Version == version))
            .OrderByDescending(x => x.Version)
            .Select(x => (VersionKey?)new VersionKey(x.Name, x.Version))
            .FirstOrDefault();
    }

    private HashSet<VersionKey> waitingVersions()
        => _registered().Where(x => x.WaitsForRelease).Select(x => new VersionKey(x.Name, x.Version)).ToHashSet();

    private bool anyUndecided() => waitingVersions().Any(x => !_released.ContainsKey(x));

    // For an answer to a caller, so it fails when there is nothing to base the answer on
    private async Task readAllAsync(IReadOnlyList<IEventDatabase> databases, CancellationToken token)
    {
        var failures = await tryReadAsync(databases, token).ConfigureAwait(false);
        if (databases.Count > 0 && failures.Count == databases.Count)
        {
            throw new AggregateException("The projection rollout state could not be read from any database.", failures);
        }
    }

    private async Task<IReadOnlyCollection<Exception>> tryReadAsync(IReadOnlyList<IEventDatabase> databases,
        CancellationToken token)
    {
        var failures = new ConcurrentBag<Exception>();
        await forEachAsync(databases, async database =>
        {
            try
            {
                await readAsync(database, token).ConfigureAwait(false);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                failures.Add(e);
                _logger.LogWarning(e, "Could not read the projection rollout state from database {Database}",
                    database.Identifier);
            }
            finally
            {
                _visited.TryAdd(database.Identifier, true);
            }
        }, token).ConfigureAwait(false);

        return failures;
    }

    private async Task readAsync(IEventDatabase database, CancellationToken token)
    {
        var waiting = waitingVersions();

        foreach (var rollout in await database.FetchProjectionRolloutsAsync(token).ConfigureAwait(false))
        {
            var key = new VersionKey(rollout.ProjectionName, rollout.Version);
            if (rollout.State == ProjectionRolloutState.Held || !waiting.Contains(key)) continue;

            _copies.TryAdd((key, database.Identifier), true);
            markReleased(rollout);
        }

        if (_inspected.ContainsKey(database.Identifier)) return;

        // A version that has progress was running before it was asked to wait. Holding it now would stop a projection
        // that may well be the serving one, so it counts as released. That is stored, because a rebuild deletes the
        // progress it is concluded from.
        if (waiting.Any(x => !_released.ContainsKey(x)))
        {
            var progress = await database.AllProjectionProgress(token).ConfigureAwait(false);
            var started = progress
                .Select(x => ShardName.TryParse(x.ShardName, out var name) ? name : null)
                .Where(x => x != null)
                .Select(x => new VersionKey(x!.Name, x.Version))
                .Where(x => waiting.Contains(x) && !_released.ContainsKey(x))
                .ToHashSet();

            foreach (var key in started)
            {
                _logger.LogInformation(
                    "Version {Version} of {Projection} already has progress in database {Database}, so StartWhenReleased() does not hold it",
                    key.Version, key.Name, database.Identifier);

                await storeCopyAsync(key, database, token).ConfigureAwait(false);
                markReleased(new ProjectionRollout(key.Name, key.Version, ProjectionRolloutState.Building,
                    DateTimeOffset.UtcNow));
            }
        }

        _inspected.TryAdd(database.Identifier, true);
    }

    // True when this call stored it, false when the database already had its copy
    private async Task<bool> storeCopyAsync(VersionKey key, IEventDatabase database, CancellationToken token)
    {
        if (_copies.ContainsKey((key, database.Identifier))) return false;

        var stored = await database
            .TryAddProjectionRolloutAsync(key.Name, key.Version, ProjectionRolloutState.Building, token)
            .ConfigureAwait(false);

        _copies.TryAdd((key, database.Identifier), true);
        return stored;
    }

    private void markReleased(ProjectionRollout rollout)
    {
        if (_released.TryAdd(new VersionKey(rollout.ProjectionName, rollout.Version), rollout))
        {
            _logger.LogInformation("Version {Version} of {Projection} is released", rollout.Version,
                rollout.ProjectionName);
        }
    }

    private void reportHeld()
    {
        if (Interlocked.Exchange(ref _heldReported, 1) == 1) return;

        foreach (var key in waitingVersions().Where(x => !_released.ContainsKey(x)))
        {
            _logger.LogInformation("Version {Version} of {Projection} is held and does not run until it is released",
                key.Version, key.Name);
        }
    }

    private static Task forEachAsync(IReadOnlyList<IEventDatabase> databases, Func<IEventDatabase, Task> action,
        CancellationToken token)
        => Parallel.ForEachAsync(databases,
            new ParallelOptions { MaxDegreeOfParallelism = MaximumParallelDatabases, CancellationToken = token },
            async (database, _) => await action(database).ConfigureAwait(false));

    internal readonly record struct RegisteredVersion(string Name, uint Version, bool WaitsForRelease);

    private readonly record struct VersionKey(string Name, uint Version);
}
