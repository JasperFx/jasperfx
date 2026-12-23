namespace JasperFx.Events.Projections;

/// <summary>
///     How far one version of a projection or subscription is in its rollout (marten#6420).
/// </summary>
public enum ProjectionRolloutState
{
    /// <summary>
    ///     Not released yet, or given up. Nothing runs for it: no agents, no event loading, no writes.
    /// </summary>
    Held,

    /// <summary>
    ///     Its agents run and process history. If a prior version is kept, that one is served and performs the side
    ///     effects.
    /// </summary>
    Building,

    /// <summary>
    ///     Within a small distance of the prior version for every shard, in every database. The prior version still
    ///     performs the side effects, and hands them over from here.
    /// </summary>
    CaughtUp,

    /// <summary>
    ///     This version performs the side effects, in every database. A deployment may drop the prior version.
    /// </summary>
    Promoted,

    /// <summary>
    ///     No running application registers the prior version any more, so nothing keeps its documents up to date.
    /// </summary>
    Retired
}

/// <summary>
///     The rollout state of one version of a projection or subscription, for the whole event store (marten#6420).
/// </summary>
/// <param name="ProjectionName">The projection or subscription name, without its version.</param>
/// <param name="Version">The version the state belongs to.</param>
/// <param name="State">The state.</param>
/// <param name="PriorVersion">The version that is served while this one is built, if one is kept.</param>
/// <param name="Since">When the version got this state. Null while nothing is stored, as for a version that was never released.</param>
public record ProjectionRollout(
    string ProjectionName,
    uint Version,
    ProjectionRolloutState State,
    uint? PriorVersion = null,
    DateTimeOffset? Since = null)
{
    /// <summary>
    ///     The version that this one waits for, because it came along while that one was still being built. It is
    ///     <see cref="ProjectionRolloutState.Held" /> then, and goes on by itself when the other one is given up. Null for a
    ///     version that waits for nothing, or for its own release.
    /// </summary>
    public uint? WaitsForVersion { get; init; }

    /// <summary>
    ///     No running application has this version, while it is not complete yet. It goes on when a release that has it
    ///     comes back.
    /// </summary>
    public bool IsPaused { get; init; }

    /// <summary>
    ///     The databases that are in the way of the next state, the one that is furthest behind first. Empty for a version
    ///     that is <see cref="ProjectionRolloutState.Promoted" /> and for one that keeps no prior version.
    /// </summary>
    public IReadOnlyList<ProjectionRolloutDatabase> WaitingFor { get; init; } = [];

    /// <summary>
    ///     The tenants and databases that this version goes on without, see <see cref="ProjectionRollouts.ExemptAsync" />.
    /// </summary>
    public IReadOnlyList<ProjectionRolloutExemption> Exemptions { get; init; } = [];

    /// <summary>
    ///     How many events the database that is the least far is behind on the prior version. Null when no database
    ///     has reported anything.
    /// </summary>
    public long? Behind => WaitingFor.Max(x => x.Behind);

    /// <summary>
    ///     Read a state as an event store wrote it, which is by its name. A name this version of JasperFx does not
    ///     know was written by a newer one, and every state after <see cref="ProjectionRolloutState.Held" /> means
    ///     the version was released, so it reads as <see cref="ProjectionRolloutState.Building" />.
    /// </summary>
    public static ProjectionRolloutState ParseState(string state)
        => Enum.TryParse<ProjectionRolloutState>(state, true, out var known) && Enum.IsDefined(known)
            ? known
            : ProjectionRolloutState.Building;
}

/// <summary>
///     A tenant or a database that a version doesn't wait for any more (marten#6420), because somebody decided so. What
///     the version has for it is incomplete until it has caught up, and that ends the exemption of a tenant.
/// </summary>
/// <param name="TenantId">The tenant, or null when it is about a whole database.</param>
/// <param name="Database">The database, or null as long as no daemon has reported where the tenant is.</param>
/// <param name="Behind">How many events it is behind on the prior version. Null when nothing was reported.</param>
/// <param name="Since">When somebody decided so.</param>
public record ProjectionRolloutExemption(string? TenantId, string? Database, long? Behind, DateTimeOffset? Since);

/// <summary>
///     How far a version is in one database (marten#6420), as the daemon of that database last reported it.
/// </summary>
/// <param name="Database">The identifier of the database.</param>
/// <param name="State">How far the version is there.</param>
/// <param name="Behind">How many events the shard that is the least far is behind on the prior version. Null when nothing was reported.</param>
/// <param name="Detail">Which shards or tenants it is about.</param>
/// <param name="ReportedAt">When the daemon said so. Null when it never did.</param>
public record ProjectionRolloutDatabase(string Database, ProjectionRolloutState State, long? Behind, string? Detail,
    DateTimeOffset? ReportedAt);
