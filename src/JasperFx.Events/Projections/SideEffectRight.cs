namespace JasperFx.Events.Projections;

/// <summary>
///     The right of one version of a projection to raise events and publish messages for one shard, stored with the
///     progress of that shard (marten#6420). Of two versions that run next to each other, exactly one has it.
/// </summary>
/// <remarks>
///     <para>
///     The other version is silent, and never gets past the position of the one that has the right. So the right can move
///     at any moment, in one transaction over the progress of both and without the cooperation of any node: every
///     event up to the position of the one that had it is done, and everything after it is for the other one.
///     </para>
///     <para>
///     An agent repeats the <paramref name="Epoch" /> it started with in every update of its progress. Moving the right
///     raises it for both versions, so a page that was still on its way fails as a whole, with its messages.
///     </para>
/// </remarks>
/// <param name="Epoch">Goes up every time the right moves.</param>
/// <param name="After">
///     The version has the right, for every event after this one. Null when the version is silent.
/// </param>
public sealed record SideEffectRight(long Epoch, long? After);

/// <summary>
///     Move the right to perform side effects from one version of a shard to another (marten#6420). An event store applies
///     it with <see cref="IEventDatabase.TryMoveSideEffectsAsync" />.
/// </summary>
/// <param name="From">The shard that has the right.</param>
/// <param name="To">The same shard of the other version.</param>
/// <param name="FromEpoch">The epoch <paramref name="From" /> is expected to have, null for none.</param>
/// <param name="ToEpoch">The epoch <paramref name="To" /> is expected to have, null for none.</param>
public sealed record SideEffectMove(ShardName From, ShardName To, long? FromEpoch, long? ToEpoch)
{
    /// <summary>
    ///     Refuse while <see cref="To" /> is ahead of <see cref="From" />. The events in between were processed
    ///     silently and would never get their side effects. That only happens to a version that got ahead before the two
    ///     were tied together, or when <see cref="From" /> is being rebuilt.
    /// </summary>
    public bool OnlyWhenNotAhead { get; init; }

    /// <summary>
    ///     <see cref="From" /> was given up and <see cref="To" /> has the right already. Forget that it ever moved, so that
    ///     nothing in the progress of <see cref="To" /> is in the way of a node that knows nothing about it, such as one of
    ///     the release before. Refused until <see cref="To" /> is past everything that <see cref="From" /> has done.
    /// </summary>
    public bool Settle { get; init; }

    /// <summary>
    ///     What both have to become, or null when the move no longer applies. Call this with the positions as they are
    ///     under a lock on both, and store the answer in the same transaction.
    /// </summary>
    /// <param name="source">The stored position of <see cref="From" />, at 0 when it has none.</param>
    /// <param name="target">The stored position of <see cref="To" />, at 0 when it has none.</param>
    public (ProjectionPosition From, ProjectionPosition To)? Apply(ProjectionPosition source, ProjectionPosition target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        if (source.SideEffects?.Epoch != FromEpoch || target.SideEffects?.Epoch != ToEpoch) return null;

        var epoch = Math.Max(FromEpoch ?? 0, ToEpoch ?? 0) + 1;

        if (Settle)
        {
            return source.SideEffects is not { After: not null } && target.SideEffects?.After <= target.Sequence
                ? (source with { SideEffects = new SideEffectRight(epoch, null) }, target with { SideEffects = null })
                : null;
        }

        // Silent already, so somebody else moved it
        if (source.SideEffects is { After: null } || target.SideEffects is { After: not null }) return null;

        if (OnlyWhenNotAhead && target.Sequence > source.Sequence) return null;

        // Normally the position of the one that had the right. A rebuild sets that back, but not what was done before it
        var after = Math.Max(Math.Max(source.Sequence, target.Sequence), source.SideEffects?.After ?? 0);

        return (source with { SideEffects = new SideEffectRight(epoch, null) },
            target with { SideEffects = new SideEffectRight(epoch, after) });
    }
}

/// <summary>
///     What a running agent has to know about the side effects of its shard when two versions of its projection run next
///     to each other (marten#6420). An agent keeps it for its whole life: a change means a new agent.
/// </summary>
/// <param name="Epoch">
///     The epoch every update of the progress has to find in the row, null when the row has none.
/// </param>
/// <param name="Silent">The other version performs the side effects.</param>
/// <param name="After">This version performs the side effects, for the events after this one.</param>
/// <param name="OwnerPosition">
///     How far the other version was when the agent started, if this one is <paramref name="Silent" />. It loads no
///     events beyond that until it hears that the other version got further.
/// </param>
public sealed record SideEffectStanding(long? Epoch, bool Silent, long After, long OwnerPosition);
