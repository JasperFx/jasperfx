using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using JasperFx.Core;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections;

// marten#6420: which version of a projection this process serves. That is decided once, when it starts, from what the
// store went through and not from what the code expects: the same code runs in environments that are releases apart.
public sealed partial class ProjectionRollouts
{
    private readonly Func<IReadOnlyList<RegisteredVersion>> _registeredInCode;

    // Prior versions that this environment is done with, or never had. This process doesn't have them
    private readonly ConcurrentDictionary<VersionKey, bool> _dropped = new();

    // The state of the record of a process that has not decided yet
    private const string Starts = "Starts";

    private readonly object _startLock = new();
    private Task? _started;

    // What this process has, which is less than what the code registers when a prior version is not needed here
    private IReadOnlyList<RegisteredVersion> registered()
    {
        var all = _registeredInCode();
        return _dropped.IsEmpty
            ? all
            : all.Where(x => !_dropped.ContainsKey(new VersionKey(x.Name, x.Version)))
                .Select(x => x.PriorVersion is { } prior && _dropped.ContainsKey(new VersionKey(x.Name, prior))
                    ? x with { PriorVersion = null }
                    : x)
                .ToArray();
    }

    private bool isServed(string projectionName, uint version)
        => _started is { IsCompletedSuccessfully: true }
           && registered().Any(x => x.Name == projectionName && x.PriorVersion == version);

    // Without a prior version next to it. That can't change any more, so it has to be kept up to date here, also when it is
    // given up. The next process serves the prior version
    private bool isServedAlone(VersionKey key)
        => _started is { IsCompletedSuccessfully: true }
           && registered().Any(x => x.Name == key.Name && x.Version == key.Version && x is { PriorVersion: null, WaitsForRelease: false });

    /// <summary>
    ///     The version of a projection that this process serves: the prior version of a projection that keeps one, or
    ///     the version itself when the prior version is not needed in this environment. Null for a name that isn't
    ///     registered. Decided by <see cref="StartAsync" /> and the same from then on.
    /// </summary>
    public uint? ServedVersionOf(string projectionName)
        => registered().Where(x => x.Name.EqualsIgnoreCase(projectionName))
            .OrderByDescending(x => x.Version)
            .Select(x => (uint?)(x.PriorVersion ?? x.Version))
            .FirstOrDefault();

    /// <summary>
    ///     Decide which version of every projection this process serves, once. An event store calls this before the first
    ///     session and the first daemon. It is a fixed small number of queries, however many databases there are.
    /// </summary>
    /// <exception cref="ProjectionVersionNotServedException">
    ///     The versions in the code don't fit what is served here, so this application has to be stopped before it does any
    ///     harm.
    /// </exception>
    public Task StartAsync(CancellationToken token = default)
    {
        lock (_startLock)
        {
            if (_started is null or { IsFaulted: true } or { IsCanceled: true })
            {
                _started = Task.Run(startAsync, CancellationToken.None);
            }

            return _started.WaitAsync(token);
        }
    }

    private async Task startAsync()
    {
        var all = _registeredInCode();
        if (all.Count == 0) return;

        // Before the storage is read, because that is likely to fail for the same reason and says less about it
        foreach (var version in newest()) assertIsKnown(version);

        // Before the state is read, so that nobody concludes that these versions are gone right after that
        var keeps = all.Any(x => x.PriorVersion != null);
        if (keeps) await _storage.WriteAsync(nodeRecords(Starts), CancellationToken.None).ConfigureAwait(false);

        await ReadAgainAsync(CancellationToken.None).ConfigureAwait(false);
        foreach (var version in newest())
        {
            await applyAsync(version, await decideAsync(version, CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
        }

        if (!_dropped.IsEmpty)
        {
            await _storage.DeleteAsync(_dropped.Keys
                    .Select(x => new ProjectionRolloutRecord(x.Name, x.Version, ProjectionRolloutRecord.NodeScope(_nodeId), ""))
                    .ToArray(), CancellationToken.None).ConfigureAwait(false);
        }

        warnAboutExemptions();
        if (nodeRecords(Starts).Count > 0) Watch(false);
    }

    /// <summary>
    ///     What <see cref="StartAsync" /> would refuse, without starting anything and without storing anything. This is how
    ///     a pipeline asks beforehand whether a release fits the environment it is about to go to.
    /// </summary>
    /// <returns>One exception for each projection that doesn't fit, none when this application can be deployed.</returns>
    public async Task<IReadOnlyList<ProjectionVersionNotServedException>> FindConflictsAsync(
        CancellationToken token = default)
    {
        await ReadAgainAsync(token).ConfigureAwait(false);

        var conflicts = new List<ProjectionVersionNotServedException>();
        foreach (var version in newest())
        {
            try
            {
                await decideAsync(version, token).ConfigureAwait(false);
            }
            catch (ProjectionVersionNotServedException e)
            {
                conflicts.Add(e);
            }
        }

        return conflicts;
    }

    /// <summary>
    ///     The versions that this application would serve although they are behind, because a newer version replaced them
    ///     here. <see cref="StartAsync" /> doesn't refuse them: putting an older release back can be the best thing to do.
    ///     This is how a pipeline finds out beforehand that a deployment goes back. Nothing is started and nothing is
    ///     stored.
    /// </summary>
    /// <returns>
    ///     One for each projection that goes back. A projection that <see cref="FindConflictsAsync" /> reports is not in
    ///     here, because it isn't served at all.
    /// </returns>
    public async Task<IReadOnlyList<ProjectionVersionBehind>> FindVersionsBehindAsync(CancellationToken token = default)
    {
        await ReadAgainAsync(token).ConfigureAwait(false);

        var behind = new List<ProjectionVersionBehind>();
        foreach (var next in newest())
        {
            Decision decision;
            try
            {
                decision = await decideAsync(next, token).ConfigureAwait(false);
            }
            catch (ProjectionVersionNotServedException)
            {
                continue;
            }

            // A prior version that is not needed here is not served either
            var served = decision.Store == ProjectionRolloutState.Retired ? next.Version : next.PriorVersion ?? next.Version;
            var replacement = _snapshot.States.Where(x => x.ProjectionName == next.Name && hasReplaced(x, served)).MaxBy(x => x.Version);
            if (replacement == null) continue;

            behind.Add(await describeBehindAsync(new ProjectionVersionPair(next.Name, served, replacement.Version, false, false), token).ConfigureAwait(false));
        }

        return behind;
    }

    private async Task<ProjectionVersionBehind> describeBehindAsync(ProjectionVersionPair pair, CancellationToken token)
    {
        var (prior, name) = (pair.Prior, pair.ProjectionName);
        var start = $"This application serves version {prior} of '{name}', and version {pair.Next} replaced that here.";
        var positions = await sampleProgressAsync(name, token).ConfigureAwait(false);
        var behind = positions == null ? null : behindOf(pair, positions);
        if (positions != null && behind == null)
        {
            return new ProjectionVersionBehind(name, prior, pair.Next, true,
                $"{start} Version {prior} is no longer there, or it was never built here, so it would be built from the first event. Build a version {pair.Next + 1} instead.");
        }

        var howFar = behind == null
            ? "How far it is behind is not known, because no database could be reached."
            : $"In one of the databases it is {behind} events behind.";
        return new ProjectionVersionBehind(name, prior, pair.Next, false,
            $"{start} Nothing has kept version {prior} up to date since then. {howFar} It can be deployed, but readers get old documents until it has caught up. Add --accept-behind to go back all the same.");
    }

    // Every projection once, with the version that the code moves to
    private IReadOnlyList<RegisteredVersion> newest()
    {
        var all = _registeredInCode();
        return all.Where(x => all.All(y => y.Name != x.Name || y.PriorVersion != x.Version)).ToArray();
    }

    // What to store about the new version, and why the prior one is not needed if that is Retired
    private readonly record struct Decision(ProjectionRolloutState? Store, string? Reason = null);

    // Only reads
    private async Task<Decision> decideAsync(RegisteredVersion next, CancellationToken token)
    {
        assertIsKnown(next);

        var key = new VersionKey(next.Name, next.Version);
        var stored = _snapshot.StateOf(key);

        if (next.PriorVersion is not { } prior)
        {
            assertNothingIsDropped(next);

            // So that the next version finds this one, also in a store where most databases have no events
            return next.KeepsServedVersion && stored == null && !isHeld(key)
                ? new Decision(ProjectionRolloutState.Retired)
                : default;
        }

        if (stored is { PriorVersion: { } servedNext } && stored.State != nameof(ProjectionRolloutState.Held))
        {
            if (stored.State == nameof(ProjectionRolloutState.Retired))
            {
                return new Decision(ProjectionRolloutState.Retired, $"version {next.Version} replaced it");
            }

            if (servedNext != prior)
            {
                throw new ProjectionVersionNotServedException(next.Name, next.Version, prior, servedNext,
                    $"Use KeepPriorVersion({servedNext}).");
            }

            // A release that comes back, while the one after it is still running. The new version is complete
            return hasReplaced(stored, prior)
                ? new Decision(ProjectionRolloutState.Retired, $"version {next.Version} has gone on without it")
                : default;
        }

        // The prior version was found, and is on its own here
        var priorIsAlone = _snapshot.StateOf(new VersionKey(next.Name, prior)) is
            { PriorVersion: null, State: nameof(ProjectionRolloutState.Retired) };

        if (lastBefore(next) is { } last && !(priorIsAlone && last.Version < prior))
        {
            var state = ProjectionRollout.ParseState(last.State);
            if (state is ProjectionRolloutState.Building or ProjectionRolloutState.CaughtUp)
            {
                // Both are to replace the same version. This one waits, see waitsFor()
                if (last.PriorVersion == prior) return default;

                throw new ProjectionVersionNotServedException(next.Name, next.Version, prior, last.PriorVersion!.Value,
                    $"Version {last.Version} is being built to replace it. Wait until that is done and use KeepPriorVersion({last.Version}), or give it up with 'projections abandon {next.Name} --version {last.Version}' and use KeepPriorVersion({last.PriorVersion}).");
            }

            var served = state == ProjectionRolloutState.Held ? last.PriorVersion!.Value : last.Version;
            if (served != prior && !await runsAsync(next.Name, prior, served, token).ConfigureAwait(false))
            {
                // Then it was found when the event store was built, and is something else by now
                var isFound = next.KeepsServedVersion || next.ExpectedPriorVersion == served;
                throw new ProjectionVersionNotServedException(next.Name, next.Version, prior, served,
                    isFound
                        ? "That changed while this application started. Start it again."
                        : $"Use KeepPriorVersion({served}).");
            }
        }
        else if (!priorIsAlone && !await isNeededAsync(next, prior, token).ConfigureAwait(false) && !isHeld(key))
        {
            return new Decision(ProjectionRolloutState.Retired, "nothing was ever built for it here");
        }

        // From now on it is known what is served next to this version
        return isHeld(key) ? default : new Decision(ProjectionRolloutState.Building);
    }

    // Nothing keeps the prior version up to date any more. That is so before the state says it, as soon as the only
    // processes that are left are of the release after it
    private bool hasReplaced(ProjectionRolloutRecord stored, uint prior)
        => stored.PriorVersion == prior
           && (stored.State == nameof(ProjectionRolloutState.Retired)
               || (stored.State == nameof(ProjectionRolloutState.Promoted)
                   && IsAlive(stored.ProjectionName, stored.Version, true) && !IsAlive(stored.ProjectionName, prior, true)));

    private static void assertIsKnown(RegisteredVersion version)
    {
        if (version.PriorVersionProblem is not { } problem) return;

        if (problem is ProjectionVersionNotServedException) ExceptionDispatchInfo.Throw(problem);
        throw new InvalidOperationException(
            $"It is not known which version of projection '{version.Name}' is served here, so this application can't start. That is looked up once, when the event store is built, so start the application again. {problem.Message}",
            problem);
    }

    // Stored so that every other process, and every one after this, comes to the same answer. Whoever stores something
    // else in the meantime is right, and what is stored after that is what counts.
    private async Task applyAsync(RegisteredVersion next, Decision decision)
    {
        if (decision.Store is not { } state) return;

        var key = new VersionKey(next.Name, next.Version);
        var stored = _snapshot.StateOf(key);
        if (stored?.State != state.ToString())
        {
            await _storage.TryChangeStateAsync(storeRecord(key, state, next.PriorVersion, stored), stored?.State,
                CancellationToken.None).ConfigureAwait(false);
            await ReadAgainAsync(CancellationToken.None).ConfigureAwait(false);
        }

        if (next.PriorVersion is { } prior && _snapshot.StateOf(key)?.State == nameof(ProjectionRolloutState.Retired))
        {
            drop(next.Name, prior, decision.Reason ?? $"version {next.Version} replaced it");
        }
    }

    private void drop(string projectionName, uint version, string reason)
    {
        _dropped[new VersionKey(projectionName, version)] = true;
        _logger.LogInformation(
            "Version {Version} of {Projection} is registered as the prior version, but doesn't run because {Reason}",
            version, projectionName, reason);
    }

    // What this store went through last before the version in the code. A later one is of a release that was rolled back
    // to this one
    private ProjectionRolloutRecord? lastBefore(RegisteredVersion version)
        => _snapshot.States
            .Where(x => x.ProjectionName == version.Name && x.Version < version.Version && x.PriorVersion != null)
            .MaxBy(x => x.Version);

    // The version in the code was replaced once without KeepPriorVersion(), which leaves no trace but its progress
    private async Task<bool> runsAsync(string projectionName, uint version, uint after,
        CancellationToken token)
        => version > after && await sampleProgressAsync(projectionName, token).ConfigureAwait(false) is
            { } progress && progress.Any(x => x.Name.Version == version);

    // Nothing is known about any version of the projection. A few databases tell whether the prior version is the one
    // that was running here until now
    private async Task<bool> isNeededAsync(RegisteredVersion next, uint prior, CancellationToken token)
    {
        var (progress, hasEvents) = await sampleAsync(next.Name, token).ConfigureAwait(false);
        if (progress == null)
        {
            throw new InvalidOperationException(
                $"Can't find out whether version {prior} of '{next.Name}' is the version that is served here, because no database could be reached");
        }

        if (progress.Any(x => x.Name.Version == prior)) return true;

        if (progress.Where(x => x.Name.Version < next.Version).MaxBy(x => x.Name.Version) is { } other)
        {
            throw new ProjectionVersionNotServedException(next.Name, next.Version, prior, other.Name.Version,
                $"Version {prior} was never built here, so there is nothing to serve while version {next.Version} is built. Use KeepPriorVersion({other.Name.Version}), or deploy version {prior} here first.");
        }

        // An empty database serves either version equally well, and doesn't tell what the other databases have
        return progress.Count == 0 && !hasEvents;
    }

    private void assertNothingIsDropped(RegisteredVersion version)
    {
        var stored = _snapshot.StateOf(new VersionKey(version.Name, version.Version));
        if (stored is not { PriorVersion: not null }) stored = null;

        var incomplete = stored ?? lastBefore(version);
        if (incomplete == null) return;

        // The release before the one that is being built
        if (_snapshot.States.Any(x => x.ProjectionName == version.Name && x.PriorVersion == version.Version)) return;

        var state = ProjectionRollout.ParseState(incomplete.State);
        var isMissing = state == ProjectionRolloutState.Building
                        || (stored != null && state == ProjectionRolloutState.Held)
                        || (stored == null && state == ProjectionRolloutState.CaughtUp);
        if (isMissing)
        {
            throw new ProjectionVersionNotServedException(version.Name, version.Version, null,
                incomplete.PriorVersion!.Value,
                version.KeepsServedVersion
                    ? $"Version {incomplete.Version} went back to being built while this application started. Start it again."
                    : $"Version {incomplete.Version} has not caught up with it yet. Put KeepPriorVersion({incomplete.PriorVersion}) back until 'projections rollouts' says that version {incomplete.Version} is {ProjectionRolloutState.Promoted}.");
        }
    }
}
