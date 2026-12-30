using System.Runtime.ExceptionServices;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JasperFx.Events.Daemon;

// The hook that builds an executor has no logger to give it
internal interface IUsesLogger
{
    ILogger Logger { get; set; }
}

// A replay that takes the timeout it is given as the longest it may go without progress, and watches that itself,
// instead of having the agent cut it off after that time as a whole
internal interface IHasIdleTimeout
{
    TimeSpan IdleTimeout { get; set; }
}

// jasperfx#1571: what a projection's options and code say about a rebuild by identity isn't all. The daemon also looks at
// what is stored, and when that rules it out this is what runs instead: null for one page of events after the other.
internal interface IRebuildsByIdentity
{
    IReplayExecutor? BySequence { get; }
}

/// <summary>
/// jasperfx#1321: rebuilds an aggregation projection one identity at a time over a store's
/// <see cref="IRebuildByIdentitySource" />: take a page of queued identities, load their events up to the plan's
/// ceiling, fold each one from nothing with side effects suppressed, and commit the documents with the identities'
/// completion. After the last page the shard's progression goes to the ceiling in one step.
/// </summary>
/// <remarks>
/// It knows identities only as the source's tickets. Whether an identity is a stream is between the source and the
/// projection's own grouping, which the runner applies to what the source loaded.
/// </remarks>
internal partial class RebuildByIdentityReplayExecutor<TDoc, TId, TOperations, TQuerySession> : IReplayExecutor, IUsesLogger,
    IHasIdleTimeout, IRebuildsByIdentity
    where TOperations : TQuerySession, IStorageOperations where TId : notnull where TDoc : notnull
{
    IReplayExecutor? IRebuildsByIdentity.BySequence => null;

    private readonly IEventDatabase _database;
    private readonly JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession> _projection;
    private readonly IEventStore<TOperations, TQuerySession> _store;

    public RebuildByIdentityReplayExecutor(IEventStore<TOperations, TQuerySession> store, IEventDatabase database,
        JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession> projection)
    {
        _store = store;
        _database = database;
        _projection = projection;
    }

    public ILogger Logger { get; set; } = NullLogger.Instance;

    /// <summary>
    /// How long the rebuild may go without committing a page before it is stopped with a
    /// <see cref="TimeoutException" />. The clock starts when the queue is ready and starts again with every page, so
    /// it bounds one page and not the rebuild. Filling the queue is not under it: a seeding that was cut short is
    /// seeded again from the start, so a timeout there could never be got past by resuming.
    /// </summary>
    public TimeSpan IdleTimeout { get; set; } = Timeout.InfiniteTimeSpan;

    public async Task StartAsync(SubscriptionExecutionRequest request, ISubscriptionController controller,
        CancellationToken cancellation)
    {
        if (controller is not ISubscriptionAgent agent)
        {
            throw new ArgumentException(
                $"A rebuild by identity requires the controller to also be an {nameof(ISubscriptionAgent)}",
                nameof(controller));
        }

        // Both are the caller's to rule out: a floor by RebuildStrategyDecision, the mode by the execution
        if (request.Floor != 0 || request.Mode != ShardExecutionMode.Rebuild)
        {
            throw new InvalidOperationException(
                $"Shard '{agent.Name.Identity}' can only be rebuilt by identity from sequence 0 and in {ShardExecutionMode.Rebuild} mode, not from {request.Floor} in {request.Mode} mode.");
        }

        // The ceiling is the high water mark the daemon read for this shard. The highest sequence in the store is no
        // stand-in for it: events below it may still be in flight, and under tenant-partitioned events it is another
        // tenant's number.
        if (request.StartingHighWater is not { } ceiling)
        {
            throw new InvalidOperationException(
                $"Shard '{agent.Name.Identity}' can't be rebuilt by identity without the high water mark to rebuild up to ({nameof(SubscriptionExecutionRequest)}.{nameof(SubscriptionExecutionRequest.StartingHighWater)}).");
        }

        // The caller's token stops the rebuild. The idle clock is this run's own, so the two can be told apart.
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellation);

        try
        {
            await rebuildAsync(request, ceiling, agent, cancellation, idle).ConfigureAwait(false);
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            Logger.LogInformation(
                "The rebuild by identity of {Shard} was stopped before it finished. Its queue is kept, and ResumeRebuildAsync() carries on from there",
                agent.Name.Identity);

            // What a cancelled command surfaces as differs by driver
            cancellation.ThrowIfCancellationRequested();
        }
        catch (Exception e) when (idle.IsCancellationRequested)
        {
            Logger.LogWarning(
                "The rebuild by identity of {Shard} committed no page of identities for {IdleTimeout} and was stopped. Its queue is kept, and ResumeRebuildAsync() carries on from there",
                agent.Name.Identity, IdleTimeout);

            throw new TimeoutException(
                $"The rebuild by identity of '{agent.Name.Identity}' committed no page of identities for {IdleTimeout} and was stopped. Its queue is kept: {nameof(IProjectionDaemon.ResumeRebuildAsync)}() carries on from where it stopped. The timeout of a rebuild by identity is for one page and not for the whole rebuild, so give it a longer one if a page of this projection takes that long.",
                e);
        }
        catch (Exception e)
        {
            // Pauses the shard, and the agent's replay throws the failure to whoever asked for the rebuild
            Logger.LogError(e, "The rebuild by identity of {Shard} failed. Its queue is kept", agent.Name.Identity);
            await agent.ReportCriticalFailureAsync(e).ConfigureAwait(false);
        }
    }

    private async Task rebuildAsync(SubscriptionExecutionRequest request, long ceiling, ISubscriptionAgent agent,
        CancellationToken stopping, CancellationTokenSource idle)
    {
        var source = _store.RebuildByIdentitySourceFor(_database);
        var (plans, progress) = await rebuildDocumentsAsync(source, request, ceiling, agent, null,
            x => agent.MarkRebuildProgressAsync(x).AsTask(), stopping, idle, IdleTimeout).ConfigureAwait(false);
        var first = plans[0];

        // Every tenant's queue is empty. Only now does the shard's progression move, once, for all of them.
        await source.CompleteAsync(plans, idle.Token).ConfigureAwait(false);
        idle.CancelAfter(Timeout.InfiniteTimeSpan);

        progress = progress with { State = RebuildByIdentityState.Completed };
        await agent.MarkRebuildProgressAsync(progress).ConfigureAwait(false);
        await agent.MarkSuccessAsync(first.Ceiling).ConfigureAwait(false);

        if (progress.Failed > 0)
        {
            // The rebuild is done and the caller is told so, but these identities are not
            Logger.LogWarning(
                "Finished the rebuild by identity of {Shard} at sequence {Ceiling} with {Failed} identities parked: they have no document until they are replayed or discarded. {Completed} identities were rebuilt",
                agent.Name.Identity, first.Ceiling, progress.Failed, progress.Completed);
        }
        else
        {
            Logger.LogInformation(
                "Finished the rebuild by identity of {Shard} at sequence {Ceiling}: {Completed} identities rebuilt",
                agent.Name.Identity, first.Ceiling, progress.Completed);
        }
    }

    // Everything but the end, which a composite has once for all of its members (jasperfx#1573)
    private async Task<(IReadOnlyList<RebuildByIdentityPlan> Plans, RebuildByIdentityStatus Progress)>
        rebuildDocumentsAsync(IRebuildByIdentitySource source, SubscriptionExecutionRequest request, long ceiling,
            ISubscriptionAgent agent, CompositeMemberContext<TOperations, TQuerySession>? member,
            Func<RebuildByIdentityStatus, Task> onProgress, CancellationToken stopping, CancellationTokenSource idle,
            TimeSpan idleTimeout)
    {
        var shard = member?.Shard ?? agent.Name;
        EventFilterable filter = member?.Filter ?? _projection;
        var identities = member == null ? CompositeMemberSources.Stored(_projection.IdentitySources) : member.Sources;

        await using var runner = new AggregationRunner<TDoc, TId, TOperations, TQuerySession>(_store, _database,
            _projection, SliceBehavior.None, new NulloEventSlicer(), Logger) { CompositeMember = member };

        var stored = await _database.ReadRebuildByIdentityStatusAsync(shard, stopping).ConfigureAwait(false);
        var resumes = stored is { State: RebuildByIdentityState.Rebuilding };

        // jasperfx#1571: a slice index is the list of identities, so it has to be whole before the queue is filled. A
        // rebuild that is resumed has its queue.
        if (!resumes && identities.Plan is { SliceIndex: true })
        {
            var filled = await runner.FillSliceIndexAsync(agent, shard, filter, ceiling, request.ErrorHandling, stopping)
                .ConfigureAwait(false);
            if (filled > 0)
            {
                Logger.LogInformation(
                    "The slice index of {Shard} had no row for {Count} events up to sequence {Ceiling}, which were grouped before the rebuild",
                    shard.Identity, filled, ceiling);
            }
        }

        // What the finished stages hand to this member is worked out before its queue is filled, for the same reason
        if (!resumes && member is { ReadsInputs: true })
        {
            await findInputsAsync(source, member, agent, ceiling, stopping).ConfigureAwait(false);
        }

        // One plan for each tenant with identities to rebuild. That is a single plan everywhere but under conjoined
        // tenancy, where this one shard reads every tenant's events.
        var plans = await source.PrepareAsync(new RebuildByIdentityRequest(shard, ceiling, identities.Access)
        {
            IdentityType = typeof(TId),
            TagTypes = identities.Plan?.TagTypes ?? [],
            EventTypes = filter.IncludedEventTypes.ToArray(),
            StreamType = filter.StreamType,
            IncludeArchivedEvents = filter.IncludeArchivedEvents,
            IncludeEventTags = filter.IncludeEventTags || _projection.IncludeEventTags ||
                               identities.Plan is { TagTypes.Count: > 0 },
            ErrorHandling = request.ErrorHandling,
            QueuedEventTypes = member != null && identities.Plan is { SliceIndex: false }
                ? _projection.OwnStoredEventTypes()
                : [],
            QueuesInputs = member is { ReadsInputs: true },
            ReadsStoredEvents = identities.Plan != null
        }, stopping).ConfigureAwait(false);

        if (plans.Count == 0)
        {
            throw new InvalidOperationException(
                $"{source.GetType().FullName} prepared no plan for the rebuild by identity of '{shard.Identity}'. A rebuild with nothing to do still has one, with an empty queue.");
        }

        // They are finished together, by moving the shard's one progression to the one ceiling they share
        var first = plans[0];
        if (plans.FirstOrDefault(x => x.Ceiling != first.Ceiling || x.Resumed != first.Resumed) is { } odd)
        {
            throw new InvalidOperationException(
                $"{source.GetType().FullName} prepared plans for the rebuild by identity of '{shard.Identity}' that are not one rebuild: tenant '{first.TenantId}' up to sequence {first.Ceiling} ({(first.Resumed ? "resumed" : "new")}) and tenant '{odd.TenantId}' up to sequence {odd.Ceiling} ({(odd.Resumed ? "resumed" : "new")}).");
        }

        // From here on a page has to be committed every so often
        idle.CancelAfter(idleTimeout);
        var cancellation = idle.Token;

        // What is published is the shard's rebuild: its plans taken together. A store that keeps no count of the
        // events answers null. New plans have applied none yet, so this run can count them all the same. What resumed
        // ones applied before isn't known.
        var progress = RebuildByIdentityStatus.RollUp(shard, plans.Select(x => x.Status).ToArray())!;
        if (!first.Resumed && progress.EventsApplied == null) progress = progress with { EventsApplied = 0 };

        Logger.LogInformation(
            "{Action} the rebuild by identity of {Shard} up to sequence {Ceiling}: {Remaining} of {Total} identities to do, in {Plans} tenant plan(s)",
            first.Resumed ? "Resuming" : "Starting", shard.Identity, first.Ceiling, progress.Remaining,
            progress.Total, plans.Count);
        await onProgress(progress).ConfigureAwait(false);

        var pageSize = _projection.Options.RebuildByIdentityPageSize;

        // One tenant's plan after the other, in the order the source gave them: a rebuild has one runner
        foreach (var plan in plans)
        {
            // Nothing queued, or finished by the run this one resumes. Were that wrong, completing refuses.
            if (plan.Status.Remaining == 0) continue;

            // Pages are finished strictly in queue order, so the last ticket of one is where the next begins. A run,
            // new or resumed, begins at the start of each plan's queue.
            RebuildIdentityTicket? after = null;
            IReadOnlyList<RebuildIdentityOutcome> outcomes = [];
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();

                var tickets = await source.NextIdentitiesAsync(plan, after, pageSize, cancellation)
                    .ConfigureAwait(false);
                if (tickets.Count == 0) break;

                // A source that hands out what the page before finished would have this loop write that page forever
                if (tickets.FirstOrDefault(t => outcomes.Any(x => isSameIdentity(x.Ticket, t))) is { } repeated)
                {
                    throw new InvalidOperationException(
                        $"{source.GetType().FullName} returned identity '{repeated.Identity}' (tenant '{repeated.TenantId}', ordinal {repeated.Ordinal}) of '{plan.Shard.Identity}' again after its page was committed, so the rebuild by identity can't make progress. A committed identity must leave the queue, and nothing at or before the ticket the page is asked after may come back.");
                }

                // The fold takes a ticket's tenant for the tenant of its document
                if (tickets.FirstOrDefault(t => t.TenantId != plan.TenantId) is { } stray)
                {
                    throw new InvalidOperationException(
                        $"{source.GetType().FullName} returned identity '{stray.Identity}' of tenant '{stray.TenantId}' for the plan of tenant '{plan.TenantId}' in the rebuild by identity of '{plan.Shard.Identity}'. A plan queues one tenant's identities.");
                }

                outcomes = await rebuildPageAsync(source, plan, progress, tickets, runner, request, agent,
                    cancellation).ConfigureAwait(false);
                after = outcomes[^1].Ticket;

                var applied = outcomes.Sum(x => x.EventsApplied);
                progress = progress with
                {
                    Completed = progress.Completed + outcomes.Count(x => !x.Parked),
                    Failed = progress.Failed + outcomes.Count(x => x.Parked),
                    EventsApplied = progress.EventsApplied + applied,
                    LastPageAt = _store.TimeProvider.GetUtcNow()
                };

                agent.Metrics.UpdateProcessed(applied);
                await onProgress(progress).ConfigureAwait(false);

                // A page is done: the idle clock starts again
                idle.CancelAfter(idleTimeout);
            }
        }

        return (plans, progress);
    }

    private static bool isSameIdentity(RebuildIdentityTicket one, RebuildIdentityTicket other)
        => one.Ordinal == other.Ordinal && one.TenantId == other.TenantId && one.Identity == other.Identity;

    private static async Task<IReadOnlyList<RebuildIdentityOutcome>> rebuildPageAsync(IRebuildByIdentitySource source,
        RebuildByIdentityPlan plan, RebuildByIdentityStatus progress, IReadOnlyList<RebuildIdentityTicket> tickets,
        AggregationRunner<TDoc, TId, TOperations, TQuerySession> runner, SubscriptionExecutionRequest request,
        ISubscriptionAgent agent, CancellationToken cancellation)
    {
        // Under a tenant load budget, a page holds an ordinary page's worth of it from its load until it is committed.
        // How many events it has isn't known before it is loaded.
        var governor = agent.TenantLoadGovernor;
        var reserved = agent.Options.BatchSize;
        if (governor != null && !await governor.ReserveAsync(reserved, cancellation).ConfigureAwait(false))
        {
            // Only a cancelled wait comes back without a reservation
            throw new OperationCanceledException(cancellation);
        }

        try
        {
            // A member that is only handed documents of earlier stages has no stored events to load
            var page = plan.Request.ReadsStoredEvents
                ? await source.LoadEventsAsync(plan, tickets, cancellation).ConfigureAwait(false)
                : tickets.Select(x => new RebuildIdentityEvents(x, [])).ToList();
            if (page.Count == 0)
            {
                throw new InvalidOperationException(
                    $"{source.GetType().FullName} loaded no identity of a page of {tickets.Count}, so the rebuild by identity of '{plan.Shard.Identity}' can't make progress.");
            }

            IReadOnlyList<RebuildIdentityOutcome> outcomes = [];

            async Task rebuild() => outcomes = await runner
                .RebuildIdentityPageAsync(source, plan, progress, page, request.ErrorHandling, agent, cancellation)
                .ConfigureAwait(false);

            // A tenant's shard takes its turn among the node's tenant batches like any other batch does
            if (agent.TenantBatchQueue is { } queue)
            {
                if (!await queue.RunAsync(rebuild, cancellation).ConfigureAwait(false))
                {
                    throw new OperationCanceledException(cancellation);
                }
            }
            else
            {
                await rebuild().ConfigureAwait(false);
            }

            return outcomes;
        }
        catch (RebuildIdentityFailedException e) when (!cancellation.IsCancellationRequested)
        {
            await source.FailAsync(plan, e.Ticket, e.InnerException!, cancellation).ConfigureAwait(false);
            ExceptionDispatchInfo.Capture(e.InnerException!).Throw();
            throw;
        }
        finally
        {
            governor?.Release(reserved);
        }
    }
}

// Carries which identity of a page failed to the executor, and no further
internal sealed class RebuildIdentityFailedException(RebuildIdentityTicket ticket, Exception exception)
    : Exception(exception.Message, exception)
{
    public RebuildIdentityTicket Ticket { get; } = ticket;
}
