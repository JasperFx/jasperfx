using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections;

/// <summary>
///     marten#6420: finds the prior version of a projection that keeps "the one that is being served", without a number. The
///     store knows it: from what is stored about the versions of the projection, or else from their progress. Only reads.
/// </summary>
internal sealed class ServedVersionFinder(
    IProjectionRolloutStorage storage,
    Func<ValueTask<IReadOnlyList<IEventDatabase>>> databases,
    ILogger logger)
{
    /// <summary>
    ///     The version to keep next to <paramref name="version" />, or null when <paramref name="version" /> is the one to
    ///     serve: it replaced the others here, or there was never another one.
    /// </summary>
    /// <exception cref="ProjectionVersionNotServedException">
    ///     Another version is still being built here, or it can't be told which one is complete.
    /// </exception>
    public async Task<uint?> FindAsync(string projectionName, uint version, CancellationToken token)
    {
        // There is no version before the first
        if (version <= 1) return null;

        var states = await fetchStatesAsync(projectionName, token).ConfigureAwait(false);
        if (isSettled(states, version, out var prior)) return prior;

        try
        {
            return await findServedAsync(projectionName, version, states, token).ConfigureAwait(false);
        }
        catch (ProjectionVersionNotServedException)
        {
            // Another process may have decided in the meantime, and its first progress looks like that of a version that
            // runs on its own
            states = await fetchStatesAsync(projectionName, token).ConfigureAwait(false);
            if (isSettled(states, version, out prior)) return prior;
            throw;
        }
    }

    // What is stored about the version itself says it all, for every process that starts after the first one
    private static bool isSettled(IReadOnlyList<ProjectionRolloutRecord> states, uint version, out uint? prior)
    {
        prior = null;
        if (states.FirstOrDefault(x => x.Version == version) is not { } stored) return false;

        var state = ProjectionRollout.ParseState(stored.State);
        if (stored.PriorVersion == null) return state == ProjectionRolloutState.Retired;

        // It is complete everywhere from Promoted on, also when an older process still keeps the prior version going
        if (state < ProjectionRolloutState.Promoted) prior = stored.PriorVersion;
        return true;
    }

    private async Task<uint?> findServedAsync(string projectionName, uint version,
        IReadOnlyList<ProjectionRolloutRecord> states, CancellationToken token)
    {
        var last = states.Where(x => x.Version < version && isServedOrReplaces(x)).MaxBy(x => x.Version);
        if (last is { PriorVersion: { } servedNow } &&
            ProjectionRollout.ParseState(last.State) is ProjectionRolloutState.Building or ProjectionRolloutState.CaughtUp)
        {
            throw new ProjectionVersionNotServedException(projectionName, version, null, servedNow,
                $"Version {last.Version} is being built to replace it. Wait until that is done, or give it up with 'projections abandon {projectionName} --version {last.Version}', and start this application again.");
        }

        var held = states.Where(x => ProjectionRollout.ParseState(x.State) == ProjectionRolloutState.Held)
            .Select(x => x.Version).ToHashSet();
        var (progress, isCertain) = await sampleAsync(projectionName, token).ConfigureAwait(false);
        var ran = progress.Where(x => x.Name.Version <= version && !held.Contains(x.Name.Version)).ToArray();

        // A version that was given up is no candidate, but the one it was meant to replace is
        var served = last == null ? 0
            : ProjectionRollout.ParseState(last.State) == ProjectionRolloutState.Held ? last.PriorVersion ?? 0
            : last.Version;

        // Later versions may have come without KeepPriorVersion(), and those leave no trace but their progress
        served = ran.Select(x => x.Name.Version).Append(served).Max();

        if (served == 0)
        {
            if (isCertain) return null;

            throw new InvalidOperationException(
                $"Can't find out which version of projection '{projectionName}' is served here. Nothing is stored about it, and the databases that were looked at have no progress for it, but there are others. Use KeepPriorVersion() with the number of that version for this release.");
        }

        assertIsAhead(projectionName, version, served, ran);
        return served == version ? null : served;
    }

    private static bool isServedOrReplaces(ProjectionRolloutRecord record)
        => record.PriorVersion != null || ProjectionRollout.ParseState(record.State) == ProjectionRolloutState.Retired;

    // The highest version is the served one, unless it is still on its way in a deployment of its own
    private static void assertIsAhead(string projectionName, uint version, uint served,
        IReadOnlyList<ProjectionPosition> ran)
    {
        var positions = ran.Where(x => x.Name.Version == served)
            .ToDictionary(x => (x.Name.ShardKey, x.Name.TenantId), x => x.Sequence);
        var ahead = ran.FirstOrDefault(x => x.Name.Version < served &&
                                            positions.TryGetValue((x.Name.ShardKey, x.Name.TenantId), out var position) &&
                                            position < x.Sequence);
        if (ahead == null) return;

        throw new ProjectionVersionNotServedException(projectionName, version, null, ahead.Name.Version,
            $"Version {served} has progress as well, but is behind it, so it can't be told which one to keep. Wait until version {served} has caught up and start this application again, or use KeepPriorVersion() with the number of the version to keep.");
    }

    private async Task<IReadOnlyList<ProjectionRolloutRecord>> fetchStatesAsync(string projectionName,
        CancellationToken token)
        => (await storage.FetchAsync(token).ConfigureAwait(false)).Records
            .Where(x => x.IsStore && x.ProjectionName == projectionName).ToArray();

    // The first database that knows the projection settles it, because every version runs in every database
    private async Task<(IReadOnlyList<ProjectionPosition> Progress, bool IsCertain)> sampleAsync(string projectionName,
        CancellationToken token)
    {
        var all = await databases().ConfigureAwait(false);
        var isCertain = all.Count <= ProjectionRollouts.MaximumSampledDatabases;
        foreach (var database in all.Take(ProjectionRollouts.MaximumSampledDatabases))
        {
            try
            {
                var positions = await database.FetchProjectionPositionsAsync(projectionName, token).ConfigureAwait(false);
                if (positions.Any(x => x.Sequence > 0)) return (positions.Where(x => x.Sequence > 0).ToArray(), true);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                isCertain = false;
                logger.LogWarning(e, "Could not read the progress of {Projection} from database {Database}",
                    projectionName, database.Identifier);
            }
        }

        return ([], isCertain);
    }
}
