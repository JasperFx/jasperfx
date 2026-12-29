using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;

namespace JasperFx.Events.Projections;

/// <summary>
/// jasperfx#1321: the order a projection rebuild applies events in.
/// </summary>
public enum RebuildStrategy
{
    /// <summary>
    /// Read every event of the projection's types in sequence order, page by page. Works for every projection.
    /// </summary>
    BySequence,

    /// <summary>
    /// Rebuild one identity after the other, the most recently changed first: read an identity's events up to the
    /// rebuild's ceiling, fold them once, and write the document once. A rebuild that was interrupted can be resumed.
    /// Only for a store that answers <see cref="IEventStore.SupportsRebuildByIdentity" /> and a projection whose
    /// identities the store can enumerate; everything else rebuilds <see cref="BySequence" /> and reports why, see
    /// <see cref="RebuildStrategyDecision" />.
    /// </summary>
    ByIdentity
}

/// <summary>
/// jasperfx#1321: the strategy a rebuild was asked to use, the one it uses, and why. The daemon logs it and puts it on
/// <see cref="ShardState.RebuildStrategy" />.
/// </summary>
/// <param name="Requested">What the projection's options, or the store's default, ask for.</param>
/// <param name="Effective">What the rebuild does.</param>
/// <param name="Reason">Why <paramref name="Effective" /> was picked, readable in a log or a monitoring tool.</param>
public sealed record RebuildStrategyDecision(RebuildStrategy Requested, RebuildStrategy Effective, string Reason)
{
    /// <summary>The rebuild was asked to go by identity, and does not.</summary>
    public bool FellBack => Requested == RebuildStrategy.ByIdentity && Effective == RebuildStrategy.BySequence;

    /// <summary>
    /// Can <paramref name="projection" /> be rebuilt by identity on <paramref name="store" />, from
    /// <paramref name="floor" />? The one place that is decided: a new identity source widens the class check here.
    /// </summary>
    /// <param name="options">The projection's own options</param>
    /// <param name="projection">The registered projection source, a composite's or a wrapper's own</param>
    /// <param name="store"></param>
    /// <param name="floor">Where the rebuild starts. Only 0 can go by identity: an identity folded from the middle of
    /// its events is not the identity.</param>
    public static RebuildStrategyDecision For(AsyncOptions options, object projection, IEventStore store, long floor = 0)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(projection);
        ArgumentNullException.ThrowIfNull(store);

        var requested = options.RebuildStrategy ?? store.DefaultRebuildStrategy;
        if (requested == RebuildStrategy.BySequence)
        {
            return new RebuildStrategyDecision(requested, RebuildStrategy.BySequence,
                "Rebuilding by sequence is what the projection, or the store's default, asks for.");
        }

        if (!store.SupportsRebuildByIdentity)
        {
            return fallBack($"The event store {store.GetType().FullNameInCode()} does not support rebuilding by identity.");
        }

        if (projection is not IHasIdentityAccess { IdentityAccess: { } access })
        {
            return fallBack(
                $"{projection.GetType().FullNameInCode()} does not say how one identity's events are found. Only an aggregation projection that is registered directly does, not one resolved from the application's container.");
        }

        if (access.Class is not (IdentityAccessClass.SingleStream or IdentityAccessClass.Stream))
        {
            return fallBack($"Only identities that are streams can be rebuilt by identity so far, and this projection is {access}");
        }

        if (floor > 0)
        {
            return fallBack(
                $"The projection starts at sequence {floor}, and rebuilding by identity folds every identity from its first event.");
        }

        return new RebuildStrategyDecision(requested, RebuildStrategy.ByIdentity, access.ToString());

        RebuildStrategyDecision fallBack(string reason) => new(requested, RebuildStrategy.BySequence, reason);
    }
}
