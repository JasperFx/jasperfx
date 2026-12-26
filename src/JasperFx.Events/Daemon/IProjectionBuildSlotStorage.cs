namespace JasperFx.Events.Daemon;

/// <summary>
///     How many shards may build a new version of a projection at the same time (marten#6420). Null means that the
///     <see cref="DaemonSettings" /> of the application decide, zero or less that there is no limit.
/// </summary>
/// <param name="PerDatabase">
///     Replaces <see cref="DaemonSettings.MaxConcurrentSideEffectGateWarmupsPerDatabase" />
/// </param>
/// <param name="PerDatabaseServer">Replaces <see cref="DaemonSettings.MaxConcurrentBuildsPerDatabaseServer" /></param>
public sealed record ProjectionBuildLimits(int? PerDatabase, int? PerDatabaseServer);

/// <summary>
///     What one node wants to build on one database server (marten#6420)
/// </summary>
/// <param name="Server">The database server, as in the authority of <see cref="IEventDatabase.DatabaseUri" /></param>
/// <param name="Owner">Identifies the node for as long as its process lives</param>
/// <param name="Running">How many shards the node is building there now</param>
/// <param name="Wanted">How many it would build there if it could, the running ones included. Zero ends the claim</param>
/// <param name="Granted">How many it was allowed to by its last claim</param>
public sealed record ProjectionBuildClaim(string Server, Guid Owner, int Running, int Wanted, int Granted = 0);

/// <summary>The answer to a <see cref="ProjectionBuildClaim" /></summary>
/// <param name="Slots">How many shards the node may build on the server. Null when there is no limit</param>
/// <param name="Limits">The limits that were set for the whole store, if any</param>
public sealed record ProjectionBuildGrant(int? Slots, ProjectionBuildLimits Limits)
{
    /// <summary>
    ///     Divide the slots of a server. Every node that has something to build gets an equal share, and what one node
    ///     doesn't use goes to the others. A node that already builds more than its share is told so, and the others get
    ///     those slots once it has given them back: together the nodes never get more than <paramref name="limit" />.
    /// </summary>
    /// <param name="limit">The limit for the server, null or not positive for none</param>
    /// <param name="claim">The claim to answer</param>
    /// <param name="others">The claims of the other nodes on the same server that are still alive</param>
    public static int? SlotsFor(int? limit, ProjectionBuildClaim claim, IReadOnlyCollection<ProjectionBuildClaim> others)
    {
        if (limit is not > 0) return null;
        if (claim.Wanted <= 0) return 0;

        var claims = others.Where(x => x.Wanted > 0).Append(claim).OrderBy(x => x.Owner).ToArray();
        var reserved = 0;
        for (var i = 0; i < claims.Length; i++)
        {
            var other = claims[i];
            if (ReferenceEquals(other, claim)) continue;

            var share = limit.Value / claims.Length + (i < limit.Value % claims.Length ? 1 : 0);
            reserved += Math.Max(other.Running, Math.Min(other.Wanted, Math.Max(other.Granted, share)));
        }

        // Never more than it wants: it would use the rest later, when another node may have been given those slots
        return Math.Clamp(limit.Value - reserved, 0, claim.Wanted);
    }
}

/// <summary>
///     Where an event store keeps which node builds how much on which database server, so that a limit holds for all nodes
///     together (marten#6420). It lives in one database, however many databases the store has.
/// </summary>
public interface IProjectionBuildSlotStorage
{
    /// <summary>
    ///     Store the claim of a node and answer it with <see cref="ProjectionBuildGrant.SlotsFor" />, one claim at a time
    ///     per server. A claim lasts for <paramref name="lease" />, so a node that is gone frees its slots.
    /// </summary>
    /// <param name="claim">What the node wants</param>
    /// <param name="defaultLimit">The limit when none was set with <see cref="SetLimitsAsync" /></param>
    /// <param name="lease">How long the claim counts without being repeated</param>
    /// <param name="token"></param>
    Task<ProjectionBuildGrant> ClaimAsync(ProjectionBuildClaim claim, int? defaultLimit, TimeSpan lease,
        CancellationToken token);

    /// <summary>The limits that were set for the whole store</summary>
    Task<ProjectionBuildLimits> FetchLimitsAsync(CancellationToken token);

    /// <summary>
    ///     Set the limits for the whole store. Every node follows within seconds, without a restart.
    /// </summary>
    Task SetLimitsAsync(ProjectionBuildLimits limits, CancellationToken token);
}
