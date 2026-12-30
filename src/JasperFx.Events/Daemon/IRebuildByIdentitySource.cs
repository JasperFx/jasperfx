using JasperFx.Events.Projections;

namespace JasperFx.Events.Daemon;

/// <summary>
/// jasperfx#1321: what a store implements so the daemon can rebuild a projection one identity at a time: the stored
/// plan and queue of a rebuild, and the reads that fill the queue and load an identity's events. A store returns one
/// for a database from <see cref="IEventStore.RebuildByIdentitySourceFor" />.
/// </summary>
/// <remarks>
/// <para>
/// The contract is the same for every way of finding identities. Only <see cref="PrepareAsync" />, where it fills the
/// queues, and <see cref="LoadEventsAsync" /> have to know which one it is, and the class of
/// <see cref="RebuildByIdentityRequest.IdentityAccess" /> tells them. An identity is a stream
/// (<see cref="IdentityAccessClass.SingleStream" />, <see cref="IdentityAccessClass.Stream" />), or a DCB tag value
/// (<see cref="IdentityAccessClass.Tag" />, jasperfx#1570) in a store that answers true for it in
/// <see cref="IEventStore.SupportsRebuildByIdentityFor" />. Nothing on the daemon's side takes an identity for a
/// stream.
/// </para>
/// <para>
/// For tags, an identity is a value of one of the <see cref="RebuildByIdentityRequest.TagTypes" />, whichever of them
/// carries it, and its events are those that carry it in the plan's tenant. One event with several values belongs to
/// each of them.
/// </para>
/// <para>
/// For a slice index (<see cref="IdentityAccessClass.SliceIndex" />, jasperfx#1571), an identity is one the index of
/// <see cref="RebuildByIdentityRequest.SliceIndexOf" /> has a row for, in the tenant of the row, and its events are the
/// ones those rows name, whatever tenant they are in themselves. The daemon has written the rows of every event up to
/// the ceiling before it calls <see cref="PrepareAsync" />.
/// </para>
/// <para>
/// A rebuild of a shard is stored as one plan per tenant. A plan has its own queue, numbered from 1, its own counts,
/// and one tenant's identities: every ticket of a plan has the plan's
/// <see cref="RebuildByIdentityPlan.TenantId" />. With conjoined tenancy one shard reads the events of every tenant,
/// so its rebuild has a plan for each tenant that has an identity to rebuild, and none for a tenant that has not.
/// Everywhere else a rebuild is a single plan: a store with one tenant has it under the default tenant, with
/// tenant-partitioned events each tenant has a shard of its own and the plan is that shard's
/// (<see cref="RebuildByIdentityRequest.Shard" /> carries the tenant), and with a database per tenant each database
/// has its own.
/// </para>
/// <para>
/// The plans of one rebuild belong together. They are made by one <see cref="PrepareAsync" /> with the same
/// <see cref="RebuildByIdentityStatus.Ceiling" /> and the same <see cref="RebuildByIdentityStatus.StartedAt" />, the
/// daemon works through them one after the other, never two at a time, and they are completed together by
/// <see cref="CompleteAsync" />, which is the only thing that moves the shard's progression. A tenant's plan with
/// nothing left in its queue stays <see cref="RebuildByIdentityState.Rebuilding" /> until then: its documents are
/// done, and the shard that keeps them up to date still doesn't run.
/// </para>
/// <para>
/// A plain rebuild replaces the plans of a shard with new ones, whose queues start at the same ordinals. Which plan
/// is meant is told by <see cref="RebuildByIdentityStatus.StartedAt" /> together with
/// <see cref="RebuildByIdentityStatus.Ceiling" />, see <see cref="RebuildByIdentityPlan.IsSamePlanAs" />. Every write
/// that takes a plan (<see cref="EnlistCompletion" />, <see cref="FailAsync" />, <see cref="CompleteAsync" />) applies
/// to the stored plan of that tenant only while it is still that plan, so a runner that was replaced can't write
/// into the rebuild that replaced it.
/// </para>
/// </remarks>
public partial interface IRebuildByIdentitySource
{
    /// <summary>
    /// The plans of the shard's unfinished rebuild exactly as they are stored, or new ones: one for each tenant, in
    /// the order the daemon is to work through them. Never empty. Calling it again never fills a queue twice and
    /// never moves the ceiling.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With stored plans that are all in state <see cref="RebuildByIdentityState.Rebuilding" />, return every one of
    /// them, also those with nothing left to do, with <see cref="RebuildByIdentityPlan.Resumed" /> true, and ignore
    /// the request's ceiling. Anything else (no plan, completed or abandoned ones, a seeding that was interrupted) is
    /// replaced by new plans.
    /// </para>
    /// <para>
    /// New plans store <see cref="RebuildByIdentityRequest.Ceiling" /> and queue every identity with at least one
    /// event the projection reads at or below it, each tenant's in its own plan and ordered by each identity's latest
    /// such event, newest first. Read the identities from the events themselves, by
    /// <see cref="RebuildByIdentityRequest.EventTypes" />: a stream's aggregate type says nothing about which
    /// projections read it. Leave archived events out unless
    /// <see cref="RebuildByIdentityRequest.IncludeArchivedEvents" /> is set.
    /// </para>
    /// <para>
    /// A tenant without such an identity gets no plan. When no tenant has one there is still a single plan, with an
    /// empty queue, under the shard's tenant or the default tenant, so that a rebuild with nothing to do is stored and
    /// completed like any other.
    /// </para>
    /// <para>
    /// No plan of a new rebuild may become <see cref="RebuildByIdentityState.Rebuilding" /> before the queue of every
    /// tenant is complete: all of them do in one transaction, or none. Seeding is one statement for all tenants where
    /// the store can write it that way, and must not cost a round trip per tenant either way.
    /// </para>
    /// <para>
    /// The <see cref="RebuildByIdentityStatus.StartedAt" /> of new plans is the same for all of them and later than
    /// that of the plans they replace, and the returned statuses carry it exactly as it is stored, at the store's own
    /// precision: it is compared with the stored value from then on.
    /// </para>
    /// </remarks>
    Task<IReadOnlyList<RebuildByIdentityPlan>> PrepareAsync(RebuildByIdentityRequest request,
        CancellationToken token);

    /// <summary>
    /// The next <paramref name="count" /> identities of <paramref name="plan" /> still pending that come after
    /// <paramref name="after" /> in queue order, without taking them off the queue. Empty when the plan has none
    /// left. Never an identity of another tenant's plan.
    /// </summary>
    /// <param name="plan"></param>
    /// <param name="after">
    /// The last ticket of the page of this plan the daemon finished before this one, or null for the start of the
    /// plan's queue: its first page in a run, new or resumed. A ticket at or before it is never returned, pending or
    /// not.
    /// </param>
    /// <param name="count"></param>
    /// <param name="token"></param>
    /// <remarks>
    /// The daemon works through a queue in order and one page at a time, so within a run nothing pending is left
    /// behind <paramref name="after" />. It is there so the store can seek to the page by the queue's key, instead of
    /// passing over every finished identity from the start of the queue for each page. It is the whole ticket, not an
    /// ordinal, so it also works for a queue that is ordered by more than the ordinal. Asking twice with the same
    /// <paramref name="after" /> returns the same tickets as long as none of them was completed in between: the source
    /// keeps no cursor of its own.
    /// </remarks>
    Task<IReadOnlyList<RebuildIdentityTicket>> NextIdentitiesAsync(RebuildByIdentityPlan plan,
        RebuildIdentityTicket? after, int count, CancellationToken token);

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
    /// event that can't be read. With <see cref="RebuildByIdentityRequest.IncludeEventTags" />, which is always set for
    /// tag identities, return the events with every tag they carry: the projection groups by them, and an event without
    /// its tags is nobody's. An unreadable event that is skipped is returned on
    /// <see cref="RebuildIdentityEvents.Unreadable" /> and not recorded here: the daemon writes its dead letter once
    /// the page is committed, so a page that is loaded again doesn't record it again.
    /// </remarks>
    Task<IReadOnlyList<RebuildIdentityEvents>> LoadEventsAsync(RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page, CancellationToken token);

    /// <summary>
    /// Take these identities off the queue and add to the plan's counts, in the transaction of
    /// <paramref name="batch" />, which holds their documents. The batch must fail as a whole when the stored plan is
    /// not <paramref name="plan" /> any more, when it is not <see cref="RebuildByIdentityState.Rebuilding" />, or when
    /// one of the identities is no longer pending in it, so two runners can't both write a page. That includes a
    /// ticket of another tenant: its ordinal is in this plan's queue too, and stands for another identity there.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The ticket alone doesn't say which plan a page belongs to. A rebuild that starts over seeds its queue from the
    /// first ordinal again, so the tickets of the plan it replaced are pending in the new one too, up to another
    /// ceiling. A page of the old plan that committed there would leave a document short of the events between the
    /// two ceilings, with nothing to show for it. So the check is on the plan as well:
    /// <see cref="RebuildByIdentityPlan.IsSamePlanAs" /> against the stored row, in the same transaction.
    /// </para>
    /// <para>
    /// Cast <paramref name="batch" /> to the store's own batch class. It is always one that this store's
    /// <c>StartProjectionBatchAsync()</c> returned, so the cast is safe, and it is needed however the batch is typed
    /// here: adding a statement to its transaction is a member of the store's class, not of
    /// <see cref="IProjectionBatch{TOperations,TQuerySession}" />.
    /// </para>
    /// </remarks>
    void EnlistCompletion(IProjectionBatch batch, RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityOutcome> outcomes);

    /// <summary>
    /// Record that folding this identity failed and the rebuild stops here: add one to its attempts and keep the
    /// error's text. The identity stays pending, so a resumed rebuild tries it again. Does nothing when the stored
    /// plan is not <paramref name="plan" /> any more.
    /// </summary>
    Task FailAsync(RebuildByIdentityPlan plan, RebuildIdentityTicket ticket, Exception exception,
        CancellationToken token);

    /// <summary>
    /// Finish the rebuild these plans are, all the plans <see cref="PrepareAsync" /> returned. In one transaction:
    /// set the shard's progression to their <see cref="RebuildByIdentityPlan.Ceiling" />, inserting the row if it
    /// isn't there, set its mode to continuous where the store keeps one, and mark every plan of the shard
    /// <see cref="RebuildByIdentityState.Completed" />. Refuse while an identity is still pending in any plan of the
    /// shard, and when a stored plan of the shard is not one of this rebuild any more or is not
    /// <see cref="RebuildByIdentityState.Rebuilding" />.
    /// </summary>
    /// <remarks>
    /// Once for the shard and not once per tenant, because the shard has one progression. A store checks the shard's
    /// stored plans as a set: the plans of a rebuild share their ceiling and their start, so that is one statement
    /// over the shard, however many tenants it has.
    /// </remarks>
    Task CompleteAsync(IReadOnlyList<RebuildByIdentityPlan> plans, CancellationToken token);

    /// <summary>
    /// Mark every unfinished plan of the shard <see cref="RebuildByIdentityState.Abandoned" />, or do nothing when
    /// there is none. The daemon calls it before it removes the projection's documents. From here on the plans can't
    /// be resumed, because the documents of their finished identities may be gone, and they still keep the shard from
    /// starting.
    /// </summary>
    /// <remarks>
    /// Delete the plans' queues in the same transaction. Nothing reads them again, and the abandoned plans themselves
    /// stay for as long as the projection isn't rebuilt: <see cref="IProjectionDaemon.AbandonRebuildAsync" /> ends
    /// here, so that the shard doesn't start from the first event.
    /// </remarks>
    Task BeginAbandonAsync(ShardName shard, CancellationToken token);

    /// <summary>
    /// Delete every plan of the shard and their queues, whatever state they are in. The daemon calls it after the
    /// projection's documents and progression were removed, when the rebuild that follows goes by sequence and so
    /// replaces neither.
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

    /// <summary>
    /// For <see cref="IdentityAccessClass.Tag" />, the registered tag types whose values are the identities: one for
    /// each <c>IdentityFromTag&lt;TTag&gt;()</c>, nearly always a single one. With more than one, the identities are the
    /// values of all of them taken together, each value once. Empty for the other classes.
    /// </summary>
    public IReadOnlyList<Type> TagTypes { get; init; } = [];

    /// <summary>
    /// jasperfx#1571: for <see cref="IdentityAccessClass.SliceIndex" />, the projection whose index to read, by
    /// <see cref="ShardName.Name" /> and <see cref="ShardName.Version" />. The shard itself unless it says otherwise.
    /// </summary>
    public ShardName SliceIndexOf { get; init; } = Shard;

    /// <summary>The event types the projection reads. Empty means all of them.</summary>
    public IReadOnlyList<Type> EventTypes { get; init; } = [];

    /// <summary>
    /// Set only for a projection that itself filters on the stream's aggregate type
    /// (<c>FilterIncomingEventsOnStreamType()</c>). Apply it the way the store's event loader does.
    /// </summary>
    public Type? StreamType { get; init; }

    /// <summary>
    /// jasperfx#1573: the event types that put an identity in the queue, when they are fewer than
    /// <see cref="EventTypes" />. A composite gives each member all of its events, and only the ones a member has a use
    /// for make a document. Empty means the same as <see cref="EventTypes" />.
    /// </summary>
    public IReadOnlyList<Type> QueuedEventTypes { get; init; } = [];

    /// <summary>
    /// jasperfx#1573: queue the identities that <see cref="IRebuildByIdentitySource.AddInputsAsync" /> stored for the
    /// shard as well, each once, by the later of its last event and the last <see cref="RebuildOutput.Position" />.
    /// </summary>
    public bool QueuesInputs { get; init; }

    /// <summary>
    /// jasperfx#1573: false for a member that is only given documents of earlier stages. It has no stored events, so
    /// only its inputs are queued and <see cref="IRebuildByIdentitySource.LoadEventsAsync" /> isn't called.
    /// </summary>
    public bool ReadsStoredEvents { get; init; } = true;

    /// <summary>The projection reads archived events too.</summary>
    public bool IncludeArchivedEvents { get; init; }

    /// <summary>
    /// The projection reads the events' DCB tags (<see cref="EventFilterable.IncludeEventTags" />), so
    /// <see cref="IRebuildByIdentitySource.LoadEventsAsync" /> returns the events with their tags, as the store's event
    /// loader does for the shard.
    /// </summary>
    public bool IncludeEventTags { get; init; }

    /// <summary>
    /// The store's rebuild error handling, for events that can't be read: skipped and reported on
    /// <see cref="RebuildIdentityEvents.Unreadable" /> when <see cref="ErrorHandlingOptions.SkipSerializationErrors" />
    /// or <see cref="ErrorHandlingOptions.SkipUnknownEvents" /> says so, and thrown otherwise.
    /// </summary>
    public ErrorHandlingOptions ErrorHandling { get; init; } = new();
}

/// <summary>
/// jasperfx#1321: the stored plan of one tenant in a rebuild by identity. A rebuild is one or more of them, see
/// <see cref="IRebuildByIdentitySource" />.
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

    /// <summary>
    /// The tenant whose identities this plan queues. The default tenant in a store that isn't multi-tenanted.
    /// </summary>
    public string TenantId => Status.TenantId ?? Shard.TenantId ?? StorageConstants.DefaultTenantId;

    /// <summary>The last sequence the rebuild covers. It never changes over the life of a plan.</summary>
    public long Ceiling => Status.Ceiling;

    /// <summary>
    /// Is <paramref name="stored" />, this tenant's plan as the store holds it now, still this plan? A plan is told
    /// from the one that replaced it by when it started and by its ceiling, neither of which changes over its life.
    /// </summary>
    /// <remarks>
    /// A source checks this, inside the transaction, wherever it writes for a plan. See
    /// <see cref="IRebuildByIdentitySource.EnlistCompletion" />.
    /// </remarks>
    public bool IsSamePlanAs(RebuildByIdentityStatus? stored)
        => stored != null && stored.StartedAt == Status.StartedAt && stored.Ceiling == Status.Ceiling;
}

/// <summary>
/// jasperfx#1321: one identity in the queue of a rebuild.
/// </summary>
/// <param name="TenantId">The tenant of the identity's document, which is the tenant of the plan it is queued in.
/// Never null: the default tenant when the store isn't multi-tenanted.</param>
/// <param name="Identity">The identity as <see cref="ParkedIdentityText.Format" /> writes it. For a tag that is the
/// value inside it, the same text as <see cref="Tags.TagValueCodec.Format" />.</param>
/// <param name="Ordinal">Its place in the queue of its plan. Every plan numbers its own.</param>
/// <param name="Attempts">How often <see cref="IRebuildByIdentitySource.FailAsync" /> was called for it.</param>
public sealed record RebuildIdentityTicket(string TenantId, string Identity, long Ordinal, int Attempts = 0);

/// <summary>jasperfx#1321: the events of one queued identity.</summary>
public sealed record RebuildIdentityEvents(RebuildIdentityTicket Ticket, IReadOnlyList<IEvent> Events)
{
    /// <summary>
    /// The identity's events that could not be read and were skipped, because
    /// <see cref="RebuildByIdentityRequest.ErrorHandling" /> says so. They are not among <see cref="Events" />. The
    /// source only reports them; the daemon records a dead letter for each after the page is committed.
    /// </summary>
    public IReadOnlyList<UnreadableEvent> Unreadable { get; init; } = [];
}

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

    /// <summary>
    /// Given up, and what it had written was removed. It can't be resumed, and it keeps the shard from starting until
    /// a new rebuild replaces it.
    /// </summary>
    Abandoned
}

/// <summary>
/// jasperfx#1321: how far a rebuild by identity is: one tenant's plan, or the plans of a shard taken together
/// (<see cref="RollUp" />). Read a shard's from the store with
/// <see cref="IEventDatabase.ReadRebuildByIdentityStatusAsync" /> and its tenants' with
/// <see cref="IEventDatabase.ReadRebuildByIdentityPlansAsync" />, also while no node runs the rebuild, or take the
/// shard's from <see cref="ShardState.RebuildProgress" />, which the daemon publishes for each page.
/// </summary>
/// <param name="Shard"></param>
/// <param name="State"></param>
/// <param name="Ceiling">The last sequence the rebuild covers.</param>
/// <param name="Total">How many identities were queued.</param>
/// <param name="Completed">How many are done, without the failed ones.</param>
/// <param name="Failed">How many failed and were parked.</param>
/// <param name="StartedAt">When the plan was made. With <paramref name="Ceiling" /> it is what tells this plan from one
/// that replaced it, so a store returns it exactly as it is stored and never changes it.</param>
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
    /// The rebuild started and did not finish. The shard does not run until the rebuild is resumed or started again,
    /// because its documents and its progression don't agree. An abandoned one is unfinished too: only a new rebuild
    /// lets the shard run.
    /// </summary>
    public bool IsUnfinished => State != RebuildByIdentityState.Completed;

    /// <summary>How many identities are still to do.</summary>
    public long Remaining => Math.Max(Total - Completed - Failed, 0);

    /// <summary>
    /// The tenant whose plan this is. Null for the plans of several tenants taken together, see
    /// <see cref="RollUp" />.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>How many tenants' plans this status covers: 1 for a plan.</summary>
    public int Plans { get; init; } = 1;

    /// <summary>
    /// The plans of one shard as one status, or null when there are none. This is what
    /// <see cref="IEventDatabase.ReadRebuildByIdentityStatusAsync" /> answers and what the daemon publishes, so every
    /// store and the daemon mean the same by it. A store may compute it in the database instead, by these rules.
    /// </summary>
    /// <remarks>
    /// A single plan is returned as it is. For more, the counts are added up, <see cref="EventsApplied" /> only when
    /// every plan has one, and the rebuild is as far as its plan that is least far: <see cref="RebuildByIdentityState.Seeding" />
    /// when any plan is, else <see cref="RebuildByIdentityState.Abandoned" /> when any is, else
    /// <see cref="RebuildByIdentityState.Completed" /> when all are, else
    /// <see cref="RebuildByIdentityState.Rebuilding" />.
    /// </remarks>
    public static RebuildByIdentityStatus? RollUp(ShardName shard, IReadOnlyCollection<RebuildByIdentityStatus> plans)
    {
        ArgumentNullException.ThrowIfNull(shard);
        ArgumentNullException.ThrowIfNull(plans);

        if (plans.Count == 0) return null;
        if (plans.Count == 1) return plans.First();

        var state = plans.Any(x => x.State == RebuildByIdentityState.Seeding) ? RebuildByIdentityState.Seeding
            : plans.Any(x => x.State == RebuildByIdentityState.Abandoned) ? RebuildByIdentityState.Abandoned
            : plans.All(x => x.State == RebuildByIdentityState.Completed) ? RebuildByIdentityState.Completed
            : RebuildByIdentityState.Rebuilding;

        return new RebuildByIdentityStatus(shard, state, plans.Max(x => x.Ceiling), plans.Sum(x => x.Total),
            plans.Sum(x => x.Completed), plans.Sum(x => x.Failed), plans.Min(x => x.StartedAt),
            plans.Max(x => x.LastPageAt),
            plans.All(x => x.EventsApplied != null) ? plans.Sum(x => x.EventsApplied) : null)
        {
            Plans = plans.Sum(x => x.Plans)
        };
    }
}
