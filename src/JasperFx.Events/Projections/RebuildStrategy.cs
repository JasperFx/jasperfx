using JasperFx.Core.Reflection;
using JasperFx.Events.Projections.Composite;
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
    /// jasperfx#1571: does it have a custom grouping that is to run again over what the slice index recorded
    /// (<see cref="SliceIndexOptions.RerunCustomGroupingOnReplay" />)?
    /// </summary>
    bool RerunsCustomGrouping { get; }

    /// <summary>
    /// jasperfx#1571: a hash of everything that decides which identities an event goes to, or why there is none.
    /// </summary>
    bool TryGetGroupingCode(out long hash, out string reason);

    /// <summary>
    /// jasperfx#1571: can the grouping depend on the projection's version? Two versions with the same hash may then group
    /// differently. True unless the source generator saw that the code never reads the version.
    /// </summary>
    bool GroupingMayReadVersion { get; }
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

        if (projection is IRebuiltWithItsMembers members && store.SupportsRebuildByIdentityOfComposites)
        {
            if ((options.RebuildStrategy ?? store.DefaultRebuildStrategy) != RebuildStrategy.ByIdentity)
            {
                return fallBack(
                    $"A composite projection is rebuilt as a whole. {nameof(AsyncOptions.RebuildStrategy)} on the options of its member{(askingMembers.Length == 1 ? "" : "s")} {string.Join(", ", askingMembers.Select(x => $"'{x}'"))} has no effect: set it on the options of the composite.");
            }

            if (members.WhyNotByIdentity(store) is { } why)
            {
                return fallBack($"A composite projection is rebuilt by identity only as a whole. {why}");
            }

            return floor > 0
                ? fallBack($"The projection starts at sequence {floor}, and rebuilding by identity folds every identity from its first event.")
                : new RebuildStrategyDecision(requested, RebuildStrategy.ByIdentity,
                    "Every member of the composite can be rebuilt by identity, one stage after the other.");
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

        if (WhyNotFrom(access, (projection as IHasIdentitySources)?.IdentitySources, options, projection, store) is
            { } notFrom)
        {
            return fallBack(notFrom);
        }

        if (floor > 0)
        {
            return fallBack(
                $"The projection starts at sequence {floor}, and rebuilding by identity folds every identity from its first event.");
        }

        return new RebuildStrategyDecision(requested, RebuildStrategy.ByIdentity, access.ToString());

        RebuildStrategyDecision fallBack(string reason) => new(requested, RebuildStrategy.BySequence, reason);
    }

    // Can the identities, and the events of each, be found this way for a rebuild? For a projection on its own as well as
    // for a member of a composite (jasperfx#1573), which may find them in another way there.
    internal static string? WhyNotFrom(IdentityAccess access, IdentitySourcePlan? plan, AsyncOptions options,
        object projection, IEventStore store)
    {
        // Streams come with SupportsRebuildByIdentity. Every other class is a capability of its own.
        if (access.Class == IdentityAccessClass.Tag)
        {
            if (!store.SupportsRebuildByIdentityFor(access.Class))
            {
                return
                    $"The event store {store.GetType().FullNameInCode()} rebuilds by identity only where an identity is a stream, and this projection is {access}";
            }

            // Its identities are both tag values and streams, and the request has no way to say which events count by
            // their stream
            if (plan is { Stream: true })
            {
                return
                    $"A projection grouped by stream as well as by tag is rebuilt by sequence in this version, and this projection is {access}";
            }
        }
        else if (access.Class == IdentityAccessClass.SliceIndex)
        {
            if (!store.SupportsRebuildByIdentityFor(access.Class))
            {
                return
                    $"The event store {store.GetType().FullNameInCode()} does not rebuild from a slice index, and this projection is {access}";
            }

            // jasperfx#1571: rows that were pruned would all have to be written again first, which is a rebuild by
            // sequence and then some
            if (options.SliceIndex is { Retention.IsFull: false } index)
            {
                return
                    $"The projection's slice index only keeps rows for {index.Retention}, and a rebuild by identity needs all of them. Use UseSliceIndex({nameof(SliceIndexRetention)}.{nameof(SliceIndexRetention.Full)}).";
            }

            // An identity that gets an event only by today's answer has no row for it
            if (projection is IHasIdentitySources { RerunsCustomGrouping: true })
            {
                return
                    "The projection's custom grouping is to run again (RerunCustomGroupingOnReplay()), and may give an event to an identity that the slice index doesn't have it for. Only reading all events in sequence finds those.";
            }

            var unseen = "it is not an aggregation of this library";
            if (projection is not IHasIdentitySources sources || !sources.TryGetGroupingCode(out _, out unseen))
            {
                return
                    $"Nothing can tell whether the projection's grouping is still the one that wrote its slice index: {unseen}. The rows of another grouping would give identities the wrong events.";
            }
        }
        else if (access.Class is not (IdentityAccessClass.SingleStream or IdentityAccessClass.Stream))
        {
            var reason =
                $"Only identities that are streams, tag values or in a slice index can be rebuilt by identity, and this projection is {access}";

            // The advice in the reason is the one for parking, where an index of any retention will do
            return access.NeedsSliceIndex && store.SupportsRebuildByIdentityFor(IdentityAccessClass.SliceIndex)
                ? $"{reason} For a rebuild the index has to be complete: UseSliceIndex({nameof(SliceIndexRetention)}.{nameof(SliceIndexRetention.Full)})."
                : reason;
        }

        // marten#6005: a plan queues every stream, and a shard with a range of them would need a queue of its own streams
        if (options.ShardCount > 1)
        {
            return
                $"A projection with {nameof(AsyncOptions.ShardCount)} = {options.ShardCount} is rebuilt by sequence in this version, with all of its shards at the same time.";
        }

        return null;
    }

    /// <summary>
    /// jasperfx#1571: does this rebuild take the identities and their events from the projection's slice index?
    /// </summary>
    internal bool FromSliceIndex { get; init; }

    /// <summary>
    /// jasperfx#1571: the shards whose slice index was taken from the version before for this rebuild. Their marks are
    /// only set when the rebuild starts.
    /// </summary>
    internal IReadOnlyList<ShardName> CarriedOver { get; init; } = [];

    // A slice index is only good for a rebuild when it is whole and every row in it is what the grouping of today would
    // answer. Whole means that recording began with the first event: the odd event without a row is grouped before the
    // rebuild, but an index that began in the middle of history would have most of it grouped first and read again after.
    internal static async Task<RebuildStrategyDecision> AgainstSliceIndexAsync(RebuildStrategyDecision decision,
        IHasIdentitySources projection, ShardName shard, IEventDatabase database, CancellationToken token,
        SliceIndexCarryOver? carryOver = null)
    {
        // Its rows are in the default tenant, together with those of every other tenant
        if (shard.TenantId != null && projection.IdentitySources is { AcrossTenants: true })
        {
            return fallBack(
                "The projection groups across tenants, so the slice index can't tell which rows belong to one tenant's rebuild.");
        }

        if (carryOver is { Done: true })
        {
            return decision with { FromSliceIndex = true, CarriedOver = [..decision.CarriedOver, shard] };
        }

        if (carryOver != null)
        {
            return fallBack(
                $"The slice index of the version before can't be taken along: {carryOver.Reason} This rebuild writes the new version's index from the first event, so the next one can go by identity.");
        }

        var start = await database.FetchEventRangeMarkAsync(SliceIndexMarks.KeyFor(shard), shard.TenantId, token)
            .ConfigureAwait(false);

        switch (start)
        {
            case null:
                return fallBack("The projection's slice index has not been started yet. This rebuild writes it.");
            case SliceIndexMarks.Interrupted:
                return fallBack(
                    "The projection ran without UseSliceIndex() for a while, so its slice index has a gap. This rebuild writes it again.");
            case > 0:
                return fallBack(
                    $"The projection's slice index starts at sequence {start}, after events that were already there when it was turned on. This rebuild writes all of it.");
        }

        var writtenBy = await database
            .FetchEventRangeMarkAsync(SliceIndexMarks.GroupingKeyFor(shard), shard.TenantId, token)
            .ConfigureAwait(false);
        if (!projection.TryGetGroupingCode(out var hash, out _) || writtenBy != hash)
        {
            return fallBack(
                "The projection's slice index was written, or partly written, by another grouping: the identity rules, the event types or the code of the projection class outside its handlers changed since, or the index is from before that was recorded. This rebuild writes it again.");
        }

        return decision with { FromSliceIndex = true };

        RebuildStrategyDecision fallBack(string reason)
            => new(decision.Requested, RebuildStrategy.BySequence, reason);
    }
}

/// <summary>jasperfx#1571: what came of taking the slice index of the version before along.</summary>
internal sealed record SliceIndexCarryOver(bool Done, string Reason)
{
    public static SliceIndexCarryOver Complete { get; } = new(true, string.Empty);

    public static SliceIndexCarryOver Refused(string reason) => new(false, reason);
}
