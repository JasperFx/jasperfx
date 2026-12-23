namespace JasperFx.Events.Projections;

/// <summary>
///     Two versions of a projection between which the side effects are handed over (marten#6420), seen from one process.
/// </summary>
/// <param name="ProjectionName">The projection name, without a version.</param>
/// <param name="Prior">The lower version, which has the side effects until they are handed over.</param>
/// <param name="Next">The version that replaces it.</param>
/// <param name="RunsPrior">This process registers <paramref name="Prior" />.</param>
/// <param name="RunsNext">This process registers <paramref name="Next" />.</param>
internal sealed record ProjectionVersionPair(string ProjectionName, uint Prior, uint Next, bool RunsPrior, bool RunsNext)
{
    public ShardName PriorOf(ShardName name) => ShardName.Compose(name.Name, name.ShardKey, name.TenantId, Prior);

    public ShardName NextOf(ShardName name) => ShardName.Compose(name.Name, name.ShardKey, name.TenantId, Next);

    /// <summary>
    ///     The new version has the side effects only once they were handed to it
    /// </summary>
    public static bool NextOwns(ProjectionPosition? next) => next?.SideEffects?.After != null;

    public SideEffectStanding StandingOf(ShardName name, ProjectionPosition? prior, ProjectionPosition? next)
    {
        var isNext = name.Version == Next;
        var (mine, other) = isNext ? (next, prior) : (prior, next);

        return NextOwns(next) == isNext
            ? new SideEffectStanding(mine?.SideEffects?.Epoch, false, mine?.SideEffects?.After ?? 0, 0)
            : new SideEffectStanding(mine?.SideEffects?.Epoch, true, 0, other?.Sequence ?? 0);
    }
}

/// <summary>
///     One shard of a <see cref="ProjectionVersionPair" />, as the daemon of its database sees it.
/// </summary>
internal sealed record ProjectionVersionSituation(ProjectionVersionPair Pair, ProjectionRolloutState State,
    ProjectionPosition Prior, ProjectionPosition Next)
{
    /// <summary>
    ///     This daemon runs the agent of the prior version, so what writes its progress knows about epochs.
    /// </summary>
    public bool PriorIsLocal { get; init; }

    public bool NextIsLocal { get; init; }

    /// <summary>
    ///     Another running application registers the version. Not proof that something runs this shard.
    /// </summary>
    public bool PriorIsAlive { get; init; }

    public bool NextIsAlive { get; init; }

    /// <summary>
    ///     The version with the side effects had events to process for a while, and did not get any further or did not
    ///     even get to where the prior version is already.
    /// </summary>
    public bool OwnerIsStuck { get; init; }

    /// <summary>
    ///     The new version is where the prior one was a moment ago. Measured in time, so it holds for a shard that
    ///     gets a million events an hour and for one that gets one a week.
    /// </summary>
    public bool NextHasCaughtUp { get; init; }

    public bool NextOwns => ProjectionVersionPair.NextOwns(Next);

    /// <summary>
    ///     Whether the side effects have to move now, and to which version. Wrong timing costs time, never a message:
    ///     what is sent twice or not at all does not depend on this, see <see cref="SideEffectRight" />.
    /// </summary>
    public SideEffectMove? Decide()
    {
        if (NextOwns)
        {
            var back = new SideEffectMove(Next.Name, Prior.Name, Next.SideEffects?.Epoch, Prior.SideEffects?.Epoch);

            // Only the version that this process runs can take over
            if (!Pair.RunsPrior || !PriorIsLocal) return null;

            // Given up
            if (State == ProjectionRolloutState.Held) return back;

            // The release that has the new version is gone, or the new version stopped working
            if (!Pair.RunsNext) return !NextIsAlive || OwnerIsStuck ? back : null;

            // The prior version may be what readers get, so it must not wait for one that gets nowhere
            return OwnerIsStuck ? back : null;
        }

        if (State == ProjectionRolloutState.Held || !Pair.RunsNext) return null;

        var forward = new SideEffectMove(Prior.Name, Next.Name, Prior.SideEffects?.Epoch, Next.SideEffects?.Epoch);

        if (!Pair.RunsPrior)
        {
            // This release dropped the prior version. The shard of a tenant it never saw is free to take as well
            return NextIsLocal && (!PriorIsAlive || OwnerIsStuck) ? forward : null;
        }

        // A shard that nothing has happened in yet, such as that of a new tenant, starts out with the version that has
        // all the others
        if (State is ProjectionRolloutState.Promoted or ProjectionRolloutState.Retired
            && Prior.Sequence == 0 && Next.Sequence == 0)
        {
            return forward;
        }

        return State >= ProjectionRolloutState.CaughtUp && NextHasCaughtUp && PriorIsLocal && NextIsLocal
            ? forward with { OnlyWhenNotAhead = true }
            : null;
    }
}
