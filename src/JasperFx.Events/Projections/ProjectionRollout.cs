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
    ///     Read a state as an event store wrote it, which is by its name. A name this version of JasperFx does not
    ///     know was written by a newer one, and every state after <see cref="ProjectionRolloutState.Held" /> means
    ///     the version was released, so it reads as <see cref="ProjectionRolloutState.Building" />.
    /// </summary>
    public static ProjectionRolloutState ParseState(string state)
        => Enum.TryParse<ProjectionRolloutState>(state, true, out var known) && Enum.IsDefined(known)
            ? known
            : ProjectionRolloutState.Building;
}
