using System.Runtime.ExceptionServices;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JasperFx.Events.Daemon;

// The hook that builds an executor has no logger to give it
internal interface IUsesLogger
{
    ILogger Logger { get; set; }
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
internal class RebuildByIdentityReplayExecutor<TDoc, TId, TOperations, TQuerySession> : IReplayExecutor, IUsesLogger
    where TOperations : TQuerySession, IStorageOperations where TId : notnull where TDoc : notnull
{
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

        try
        {
            await rebuildAsync(request, agent, cancellation).ConfigureAwait(false);
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            Logger.LogInformation(
                "The rebuild by identity of {Shard} was stopped before it finished. Its queue is kept, and ResumeRebuildAsync() carries on from there",
                agent.Name.Identity);

            // What a cancelled command surfaces as differs by driver
            cancellation.ThrowIfCancellationRequested();
        }
        catch (Exception e)
        {
            // Pauses the shard, and the agent's replay throws the failure to whoever asked for the rebuild
            Logger.LogError(e, "The rebuild by identity of {Shard} failed. Its queue is kept", agent.Name.Identity);
            await agent.ReportCriticalFailureAsync(e).ConfigureAwait(false);
        }
    }

    private async Task rebuildAsync(SubscriptionExecutionRequest request, ISubscriptionAgent agent,
        CancellationToken cancellation)
    {
        var source = _store.RebuildByIdentitySourceFor(_database);
        var ceiling = request.StartingHighWater ??
                      await _database.FetchHighestEventSequenceNumber(cancellation).ConfigureAwait(false);

        var plan = await source.PrepareAsync(new RebuildByIdentityRequest(agent.Name, ceiling,
            _projection.IdentityAccess)
        {
            IdentityType = typeof(TId),
            EventTypes = _projection.IncludedEventTypes.ToArray(),
            StreamType = _projection.StreamType,
            IncludeArchivedEvents = _projection.IncludeArchivedEvents,
            ErrorHandling = request.ErrorHandling
        }, cancellation).ConfigureAwait(false);

        var progress = plan.Status;
        Logger.LogInformation(
            "{Action} the rebuild by identity of {Shard} up to sequence {Ceiling}: {Remaining} of {Total} identities to do",
            plan.Resumed ? "Resuming" : "Starting", agent.Name.Identity, plan.Ceiling, progress.Remaining,
            progress.Total);
        await agent.MarkRebuildProgressAsync(progress).ConfigureAwait(false);

        await using var runner = new AggregationRunner<TDoc, TId, TOperations, TQuerySession>(_store, _database,
            _projection, SliceBehavior.None, new NulloEventSlicer(), Logger);

        var pageSize = _projection.Options.RebuildByIdentityPageSize;

        // Pages are finished strictly in queue order, so the last ticket of one is where the next begins. A run, new
        // or resumed, begins at the start of the queue.
        RebuildIdentityTicket? after = null;
        IReadOnlyList<RebuildIdentityOutcome> outcomes = [];
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();

            var tickets = await source.NextIdentitiesAsync(plan, after, pageSize, cancellation).ConfigureAwait(false);
            if (tickets.Count == 0) break;

            // A source that hands out what the page before finished would have this loop write that page forever
            if (tickets.FirstOrDefault(t => outcomes.Any(x => isSameIdentity(x.Ticket, t))) is { } repeated)
            {
                throw new InvalidOperationException(
                    $"{source.GetType().FullName} returned identity '{repeated.Identity}' (tenant '{repeated.TenantId}', ordinal {repeated.Ordinal}) of '{plan.Shard.Identity}' again after its page was committed, so the rebuild by identity can't make progress. A committed identity must leave the queue, and nothing at or before the ticket the page is asked after may come back.");
            }

            outcomes = await rebuildPageAsync(source, plan, progress, tickets, runner, request, agent, cancellation)
                .ConfigureAwait(false);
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
            await agent.MarkRebuildProgressAsync(progress).ConfigureAwait(false);
        }

        await source.CompleteAsync(plan, cancellation).ConfigureAwait(false);

        progress = progress with { State = RebuildByIdentityState.Completed };
        await agent.MarkRebuildProgressAsync(progress).ConfigureAwait(false);
        await agent.MarkSuccessAsync(plan.Ceiling).ConfigureAwait(false);

        Logger.LogInformation(
            "Finished the rebuild by identity of {Shard} at sequence {Ceiling}: {Completed} identities rebuilt, {Failed} parked",
            agent.Name.Identity, plan.Ceiling, progress.Completed, progress.Failed);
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
            var page = await source.LoadEventsAsync(plan, tickets, cancellation).ConfigureAwait(false);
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
