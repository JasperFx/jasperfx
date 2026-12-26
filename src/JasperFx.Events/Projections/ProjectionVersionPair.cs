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
    /// <summary>
    ///     There was a time when nothing ran <see cref="Prior" />, whatever the state is now.
    /// </summary>
    public bool NextRanAlone { get; init; }

    public ShardName PriorOf(ShardName name) => ShardName.Compose(name.Name, name.ShardKey, name.TenantId, Prior);

    public ShardName NextOf(ShardName name) => ShardName.Compose(name.Name, name.ShardKey, name.TenantId, Next);

    /// <summary>
    ///     The version that performs the side effects of a shard, given the progress of all its versions. A projection
    ///     that changes often has more than two for a while: 52 to 53 is still going on in a previous release when 53 to
    ///     54 begins.
    /// </summary>
    /// <param name="name">Any of the versions of the shard.</param>
    /// <param name="pairs">Every pair of the projection that is known, with its state.</param>
    /// <param name="versions">The stored positions of this shard, at most one for each version.</param>
    public static uint OwnerOf(ShardName name,
        IReadOnlyList<(ProjectionVersionPair Pair, ProjectionRolloutState? State)> pairs,
        IReadOnlyList<ProjectionPosition> versions)
    {
        // Once the right has moved it is written down who has it
        if (versions.FirstOrDefault(x => x.SideEffects?.After != null) is { } owner) return owner.Name.Version;

        // Until then it is the version that was there first, as long as anything can still run it
        var version = name.Version;
        for (var i = 0; i < pairs.Count * 2; i++)
        {
            if (pairs.FirstOrDefault(x => x.Pair.Next == version && !isReplaced(x)).Pair is
                { } replacing)
            {
                version = replacing.Prior;
            }
            else if (pairs.FirstOrDefault(x => x.Pair.Prior == version && isReplaced(x)).Pair
                     is { } replaced)
            {
                version = replaced.Next;
            }
            else
            {
                break;
            }
        }

        return version;

        // A tenant that came when nothing ran the prior version any more started out with the new one. That stays so when
        // the state goes back, until the side effects are moved in so many words. An epoch without them says that they were
        bool isReplaced((ProjectionVersionPair Pair, ProjectionRolloutState? State) known)
            => known.State == ProjectionRolloutState.Retired || (known.Pair.NextRanAlone &&
                versions.All(x => x.Name.Version != known.Pair.Next || x.SideEffects == null));
    }

    public static SideEffectStanding StandingOf(ShardName name, uint owner, IReadOnlyList<ProjectionPosition> versions)
    {
        var mine = versions.FirstOrDefault(x => x.Name.Version == name.Version)?.SideEffects;
        return owner == name.Version
            ? new SideEffectStanding(mine?.Epoch, false, mine?.After ?? 0, 0)
            : new SideEffectStanding(mine?.Epoch, true, 0,
                versions.FirstOrDefault(x => x.Name.Version == owner)?.Sequence ?? 0);
    }
}

/// <summary>
///     One shard of a <see cref="ProjectionVersionPair" />, as the daemon of its database sees it.
/// </summary>
internal sealed record ProjectionVersionSituation(ProjectionVersionPair Pair, ProjectionRolloutState State,
    ProjectionPosition Prior, ProjectionPosition Next, ProjectionPosition Owner)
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
    ///     The prior version doesn't replace another one itself any more, so without an epoch it is still the one that has
    ///     the side effects.
    /// </summary>
    public bool PriorIsFirst { get; init; }

    /// <summary>
    ///     This or another running application registers the version with the side effects, whichever that is.
    /// </summary>
    public bool OwnerIsAlive { get; init; }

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

    public bool NextOwns => Owner.Name.Version == Pair.Next;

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

        if (Owner.Name.Version != Pair.Prior) return takeFromOutside();

        if (State == ProjectionRolloutState.Held)
        {
            // The release before this one may be of an older version of the event store, which can only go on with the
            // prior version when there is no epoch
            return PriorIsLocal && PriorIsFirst && Prior.SideEffects?.After <= Prior.Sequence
                ? new SideEffectMove(Next.Name, Prior.Name, Next.SideEffects?.Epoch, Prior.SideEffects?.Epoch) { Settle = true }
                : null;
        }

        if (!Pair.RunsNext) return null;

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

    // Neither of the two has them. Normally that is a matter of time, because versions hand them over one step at a time.
    // Unless releases were skipped, on the way back or on the way forward again, and nothing runs the version that has
    // them. Of the versions that this process does run, the one that is nearest takes them.
    private SideEffectMove? takeFromOutside()
    {
        if (OwnerIsAlive && !OwnerIsStuck) return null;

        var prior = Pair.RunsPrior && PriorIsLocal ? Prior : null;
        var next = Pair.RunsNext && NextIsLocal && State != ProjectionRolloutState.Held ? Next : null;
        var nearest = Owner.Name.Version > Pair.Next ? next ?? prior : prior ?? next;

        return nearest == null
            ? null
            : new SideEffectMove(Owner.Name, nearest.Name, Owner.SideEffects?.Epoch, nearest.SideEffects?.Epoch);
    }
}
