using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Subscriptions;

namespace JasperFx.Events.Projections;

// A composite, for code that holds one without its session pair
internal interface IHasProjectionMembers
{
    IEnumerable<(string Name, AsyncOptions Options)> MemberOptions();
}

// An aggregation, for code that holds one without its document and identity types
internal interface IHasIdentitySources
{
    IdentitySourcePlan IdentitySources { get; }

    /// <summary>jasperfx#1571: is this a multi-stream projection, which can keep a slice index?</summary>
    bool CanKeepSliceIndex { get; }

    /// <summary>
    /// jasperfx#1571: a hash of everything that decides which identities an event goes to, or why there is none.
    /// </summary>
    bool TryGetGroupingCode(out long hash, out string reason);
}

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
    /// identities the store can enumerate (<see cref="IEventStore.SupportsRebuildByIdentityFor" />); everything
    /// else rebuilds <see cref="BySequence" /> and reports why, see <see cref="RebuildStrategyDecision" />.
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

        // A composite runs its members in its own shard, so what a member's own options ask for is never read. It is
        // still somebody asking, and is told why not.
        var askingMembers = projection is IHasProjectionMembers composite
            ? composite.MemberOptions().Where(x => x.Options.RebuildStrategy == RebuildStrategy.ByIdentity)
                .Select(x => x.Name).ToArray()
            : [];
        if (askingMembers.Length > 0) requested = RebuildStrategy.ByIdentity;

        if (requested == RebuildStrategy.BySequence)
        {
            return new RebuildStrategyDecision(requested, RebuildStrategy.BySequence,
                "Rebuilding by sequence is what the projection, or the store's default, asks for.");
        }

        if (!store.SupportsRebuildByIdentity)
        {
            return fallBack($"The event store {store.GetType().FullNameInCode()} does not support rebuilding by identity.");
        }

        if (projection is IHasProjectionMembers)
        {
            var reason =
                "A composite projection is rebuilt as a whole and by sequence: its members run in stages over one pass of the events, and a later stage reads what the stages before it wrote for the same events.";
            return fallBack(askingMembers.Length == 0
                ? reason
                : $"{reason} {nameof(AsyncOptions.RebuildStrategy)} on the options of its member{(askingMembers.Length == 1 ? "" : "s")} {string.Join(", ", askingMembers.Select(x => $"'{x}'"))} has no effect.");
        }

        // An Inline projection is written with the events. Nothing stops it while the rebuild runs, or while an
        // unfinished one waits to be resumed, and nothing applies what came after the ceiling when the rebuild is
        // done. A resumed rebuild would write documents that end at the ceiling over ones that are newer.
        if (projection is ISubscriptionSource { Lifecycle: ProjectionLifecycle.Inline })
        {
            return fallBack(
                "An Inline projection is rebuilt by sequence in this version. It is written together with the events, so it has no shard to stop while a rebuild by identity is under way or waits to be resumed, and none to apply the events after the rebuild's ceiling.");
        }

        if (projection is not IHasIdentityAccess { IdentityAccess: { } access })
        {
            return fallBack(
                $"{projection.GetType().FullNameInCode()} does not say how one identity's events are found. Only an aggregation projection that is registered directly does, not one resolved from the application's container.");
        }

        // Streams come with SupportsRebuildByIdentity. Every other class is a capability of its own.
        if (access.Class == IdentityAccessClass.Tag)
        {
            if (!store.SupportsRebuildByIdentityFor(access.Class))
            {
                return fallBack(
                    $"The event store {store.GetType().FullNameInCode()} rebuilds by identity only where an identity is a stream, and this projection is {access}");
            }

            // Its identities are both tag values and streams, and the request has no way to say which events count by
            // their stream
            if (projection is IHasIdentitySources { IdentitySources.Stream: true })
            {
                return fallBack(
                    $"A projection grouped by stream as well as by tag is rebuilt by sequence in this version, and this projection is {access}");
            }
        }
        else if (access.Class is not (IdentityAccessClass.SingleStream or IdentityAccessClass.Stream))
        {
            return fallBack(
                $"Only identities that are streams or tag values can be rebuilt by identity so far, and this projection is {access}");
        }

        // marten#6005: a plan queues every stream, and a shard with a range of them would need a queue of its own streams
        if (options.ShardCount > 1)
        {
            return fallBack(
                $"A projection with {nameof(AsyncOptions.ShardCount)} = {options.ShardCount} is rebuilt by sequence in this version, with all of its shards at the same time.");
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
