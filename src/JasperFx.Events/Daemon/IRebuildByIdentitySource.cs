using JasperFx.Events.Projections;

namespace JasperFx.Events.Daemon;

/// <summary>
/// jasperfx#1321: what a store implements so the daemon can rebuild a projection one identity at a time: the stored
/// plan and queue of a rebuild, and the reads that fill the queue and load an identity's events. A store returns one
/// for a database from <see cref="IEventStore.RebuildByIdentitySourceFor" />.
/// </summary>
/// <remarks>
/// <para>
/// The contract is the same for every way of finding identities. How this one finds them follows from
/// <see cref="RebuildByIdentityRequest.IdentityAccess" />: today an identity is a stream, and a source for tags or the
/// slice index (jasperfx#1570) implements this same interface. Nothing on the daemon's side takes an identity for a
/// stream.
/// </para>
/// <para>
/// A plan belongs to one shard, <see cref="RebuildByIdentityRequest.Shard" />, tenant included. With conjoined tenancy
/// that is one plan whose queue holds every tenant's identities, each ticket with its own
/// <see cref="RebuildIdentityTicket.TenantId" />; with tenant-partitioned events each tenant's shard has its own plan;
/// with a database per tenant each database has its own.
/// </para>
/// </remarks>
public interface IRebuildByIdentitySource
{
    /// <summary>
    /// The shard's unfinished plan exactly as it is stored, or a new one. Calling it again never fills the queue twice
    /// and never moves the ceiling.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With a stored plan in state <see cref="RebuildByIdentityState.Rebuilding" />, return that plan with
    /// <see cref="RebuildByIdentityPlan.Resumed" /> true and ignore the request's ceiling. Anything else (no plan, a
    /// completed or an abandoned one, one whose seeding was interrupted) is replaced by a new plan.
    /// </para>
    /// <para>
    /// A new plan stores <see cref="RebuildByIdentityRequest.Ceiling" /> and queues every identity with at least one
    /// event the projection reads at or below it, ordered by each identity's latest such event, newest first. Read the
    /// identities from the events themselves, by <see cref="RebuildByIdentityRequest.EventTypes" />: a stream's
    /// aggregate type says nothing about which projections read it. Leave archived events out unless
    /// <see cref="RebuildByIdentityRequest.IncludeArchivedEvents" /> is set. The plan may only become
    /// <see cref="RebuildByIdentityState.Rebuilding" /> in the transaction that completes its queue.
    /// </para>
    /// </remarks>
    Task<RebuildByIdentityPlan> PrepareAsync(RebuildByIdentityRequest request, CancellationToken token);

    /// <summary>
    /// The next <paramref name="count" /> identities still pending, in queue order, without taking them off the queue.
    /// Empty when none are left.
    /// </summary>
    Task<IReadOnlyList<RebuildIdentityTicket>> NextIdentitiesAsync(RebuildByIdentityPlan plan, int count,
        CancellationToken token);

    /// <summary>
    /// The events of the identities in <paramref name="page" /> up to and including
    /// <see cref="RebuildByIdentityPlan.Ceiling" />, each identity's in sequence order, in one round trip.
    /// </summary>
    /// <remarks>
    /// One entry per ticket, in the page's order, including a ticket with no events. The events are grouped by ticket
    /// because one event may belong to several identities. A source may return fewer tickets than it was given, but
    /// always the first ones and at least one: the daemon asks for the rest again with the next page. That is how a
    /// source bounds the memory of a page of long streams. Apply the rules the daemon's event loader applies to the
    /// projection: its event types, archived events, and <see cref="RebuildByIdentityRequest.ErrorHandling" /> for an
    /// event that can't be read.
    /// </remarks>
    Task<IReadOnlyList<RebuildIdentityEvents>> LoadEventsAsync(RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page, CancellationToken token);

    /// <summary>
    /// Take these identities off the queue and add to the plan's counts, in the transaction of
    /// <paramref name="batch" />, which holds their documents. The batch must fail as a whole when one of the
    /// identities is no longer pending, so two runners can't both write a page.
    /// </summary>
    void EnlistCompletion(IProjectionBatch batch, RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityOutcome> outcomes);

    /// <summary>
    /// Record that folding this identity failed and the rebuild stops here: add one to its attempts and keep the
    /// error's text. The identity stays pending, so a resumed rebuild tries it again.
    /// </summary>
    Task FailAsync(RebuildByIdentityPlan plan, RebuildIdentityTicket ticket, Exception exception,
        CancellationToken token);

    /// <summary>
    /// In one transaction: set the shard's progression to <see cref="RebuildByIdentityPlan.Ceiling" />, inserting the
    /// row if it isn't there, set its mode to continuous where the store keeps one, and mark the plan
    /// <see cref="RebuildByIdentityState.Completed" />. Refuse while an identity is still pending.
    /// </summary>
    Task CompleteAsync(RebuildByIdentityPlan plan, CancellationToken token);

    /// <summary>
    /// Mark the shard's unfinished plan <see cref="RebuildByIdentityState.Abandoned" />, or do nothing when there is
    /// none. The daemon calls it before it removes the projection's documents. From here on the plan can't be resumed,
    /// because the documents of its finished identities may be gone, and it still keeps the shard from starting.
    /// </summary>
    Task BeginAbandonAsync(ShardName shard, CancellationToken token);

    /// <summary>
    /// Delete the shard's plan and queue, whatever state they are in. The daemon calls it after the projection's
    /// documents and progression were removed.
    /// </summary>
    Task AbandonAsync(ShardName shard, CancellationToken token);
}

/// <summary>
/// jasperfx#1321: what to rebuild by identity. See <see cref="IRebuildByIdentitySource.PrepareAsync" />.
/// </summary>
/// <param name="Shard">The shard being rebuilt, with its tenant under tenant-partitioned events.</param>
/// <param name="Ceiling">The last sequence a new plan covers: the high water when the rebuild started.</param>
/// <param name="IdentityAccess">How the projection's identities are found.</param>
public sealed record RebuildByIdentityRequest(ShardName Shard, long Ceiling, IdentityAccess IdentityAccess)
{
    /// <summary>The projection's identity type, which may be a strong-typed identifier.</summary>
    public required Type IdentityType { get; init; }

    /// <summary>The event types the projection reads. Empty means all of them.</summary>
    public IReadOnlyList<Type> EventTypes { get; init; } = [];

    /// <summary>
    /// Set only for a projection that itself filters on the stream's aggregate type
    /// (<c>FilterIncomingEventsOnStreamType()</c>). Apply it the way the store's event loader does.
    /// </summary>
    public Type? StreamType { get; init; }

    /// <summary>The projection reads archived events too.</summary>
    public bool IncludeArchivedEvents { get; init; }

    /// <summary>
    /// The store's rebuild error handling, for events that can't be read: skipped and dead-lettered when
    /// <see cref="ErrorHandlingOptions.SkipSerializationErrors" /> or
    /// <see cref="ErrorHandlingOptions.SkipUnknownEvents" /> says so, and thrown otherwise.
    /// </summary>
    public ErrorHandlingOptions ErrorHandling { get; init; } = new();
}

/// <summary>
/// jasperfx#1321: the stored plan of one rebuild by identity.
/// </summary>
/// <param name="Request">What this run was asked for. Its ceiling is not the plan's when the plan was resumed.</param>
/// <param name="Status">The plan as it was stored when <see cref="IRebuildByIdentitySource.PrepareAsync" /> returned.</param>
/// <param name="Resumed">The plan was already there, from a run that did not finish.</param>
public sealed record RebuildByIdentityPlan(
    RebuildByIdentityRequest Request,
    RebuildByIdentityStatus Status,
    bool Resumed)
{
    public ShardName Shard => Status.Shard;

    /// <summary>The last sequence the rebuild covers. It never changes over the life of a plan.</summary>
    public long Ceiling => Status.Ceiling;
}

/// <summary>
/// jasperfx#1321: one identity in the queue of a rebuild.
/// </summary>
/// <param name="TenantId">The tenant of the identity's document. Never null: the default tenant when the store isn't
/// multi-tenanted.</param>
/// <param name="Identity">The identity as <see cref="ParkedIdentityText.Format" /> writes it.</param>
/// <param name="Ordinal">Its place in the queue.</param>
/// <param name="Attempts">How often <see cref="IRebuildByIdentitySource.FailAsync" /> was called for it.</param>
public sealed record RebuildIdentityTicket(string TenantId, string Identity, long Ordinal, int Attempts = 0);

/// <summary>jasperfx#1321: the events of one queued identity.</summary>
public sealed record RebuildIdentityEvents(RebuildIdentityTicket Ticket, IReadOnlyList<IEvent> Events);

/// <summary>
/// jasperfx#1321: how one identity of a page ended.
/// </summary>
/// <param name="Ticket"></param>
/// <param name="EventsApplied">How many events went into its document.</param>
/// <param name="Parked">True when the identity failed and the same batch parks it (marten#6003). It counts as
/// <see cref="RebuildByIdentityStatus.Failed" /> and is done as far as the rebuild goes.</param>
public sealed record RebuildIdentityOutcome(RebuildIdentityTicket Ticket, long EventsApplied, bool Parked = false);

/// <summary>jasperfx#1321: where the stored plan of a rebuild by identity stands.</summary>
public enum RebuildByIdentityState
{
    /// <summary>The queue is being filled. Interrupted here, the plan is seeded again from the start.</summary>
    Seeding,

    /// <summary>The queue is complete and being worked through. Interrupted here, the plan can be resumed.</summary>
    Rebuilding,

    /// <summary>Every identity is done and the shard's progression is at the ceiling.</summary>
    Completed,

    /// <summary>Given up. It can't be resumed; a new rebuild replaces it.</summary>
    Abandoned
}

/// <summary>
/// jasperfx#1321: how far a rebuild by identity is. Read it from the store with
/// <see cref="IEventDatabase.ReadRebuildByIdentityStatusAsync" />, also while no node runs the rebuild, or take it from
/// <see cref="ShardState.RebuildProgress" />, which the daemon publishes for each page.
/// </summary>
/// <param name="Shard"></param>
/// <param name="State"></param>
/// <param name="Ceiling">The last sequence the rebuild covers.</param>
/// <param name="Total">How many identities were queued.</param>
/// <param name="Completed">How many are done, without the failed ones.</param>
/// <param name="Failed">How many failed and were parked.</param>
/// <param name="StartedAt"></param>
/// <param name="LastPageAt">When the last page was committed, or null before the first.</param>
/// <param name="EventsApplied">How many events went into the finished documents, or null when it isn't known. A store
/// that doesn't keep the count answers null, and so does a resumed rebuild on such a store.</param>
public sealed record RebuildByIdentityStatus(
    ShardName Shard,
    RebuildByIdentityState State,
    long Ceiling,
    long Total,
    long Completed,
    long Failed,
    DateTimeOffset StartedAt,
    DateTimeOffset? LastPageAt = null,
    long? EventsApplied = null)
{
    /// <summary>
    /// The rebuild started and did not finish. The shard does not run until the rebuild is resumed, started again or
    /// abandoned, because its documents and its progression don't agree.
    /// </summary>
    public bool IsUnfinished => State != RebuildByIdentityState.Completed;

    /// <summary>How many identities are still to do.</summary>
    public long Remaining => Math.Max(Total - Completed - Failed, 0);
}
