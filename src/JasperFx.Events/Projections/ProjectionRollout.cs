namespace JasperFx.Events.Projections;

/// <summary>
///     How far one version of a projection or subscription is in its rollout (marten#6420).
/// </summary>
public enum ProjectionRolloutState
{
    /// <summary>
    ///     Registered with <see cref="AsyncOptions.StartWhenReleased" /> and not released yet. Nothing runs for it:
    ///     no agents, no event loading, no writes.
    /// </summary>
    Held,

    /// <summary>
    ///     Released, so its agents run and build it like any other asynchronous projection.
    /// </summary>
    Building
}

/// <summary>
///     The rollout state of one version of a projection or subscription (marten#6420).
/// </summary>
/// <param name="ProjectionName">The projection or subscription name, without its version.</param>
/// <param name="Version">The version the state belongs to.</param>
/// <param name="State">The state.</param>
/// <param name="LastUpdated">When the state was stored. Null while nothing is stored, which is the case for a held version.</param>
public record ProjectionRollout(
    string ProjectionName,
    uint Version,
    ProjectionRolloutState State,
    DateTimeOffset? LastUpdated = null)
{
    /// <summary>
    ///     Read a state as an event store wrote it, which is by its name. A name this version of JasperFx does not
    ///     know was written by a newer one, and every state after <see cref="ProjectionRolloutState.Held" /> means
    ///     the version was released, so it reads as <see cref="ProjectionRolloutState.Building" />.
    /// </summary>
    public static ProjectionRolloutState ParseState(string state)
        => string.Equals(state, nameof(ProjectionRolloutState.Held), StringComparison.OrdinalIgnoreCase)
            ? ProjectionRolloutState.Held
            : ProjectionRolloutState.Building;
}
