using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections.Composite;

/// <summary>
/// jasperfx#1573: rebuilds a composite by identity. One member after the other, in the order of the stages, each as a
/// projection on its own is rebuilt, and up to one ceiling. Between them the outputs of the finished members are stored,
/// and with the last one the progression of all members and of the composite moves in one step.
/// </summary>
/// <remarks>
/// Until then every member's plan stays unfinished, which is what keeps the composite from starting, and what
/// <see cref="IProjectionDaemon.ResumeRebuildAsync(string,string?,CancellationToken)" /> finds. A resumed rebuild passes
/// over the members whose queues are empty.
/// </remarks>
internal sealed class CompositeByIdentityReplayExecutor<TOperations, TQuerySession>(
    CompositeProjection<TOperations, TQuerySession> composite,
    IEventStore<TOperations, TQuerySession> store,
    IEventDatabase database,
    ILogger logger,
    Func<IReplayExecutor?> bySequence) : IReplayExecutor, IHasIdleTimeout, IRebuildsByIdentity
    where TOperations : TQuerySession, IStorageOperations
{
    public TimeSpan IdleTimeout { get; set; } = Timeout.InfiniteTimeSpan;

    public IReplayExecutor? BySequence => bySequence();

    public async Task StartAsync(SubscriptionExecutionRequest request, ISubscriptionController controller,
        CancellationToken cancellation)
    {
        if (controller is not ISubscriptionAgent agent)
        {
            throw new ArgumentException(
                $"A rebuild by identity requires the controller to also be an {nameof(ISubscriptionAgent)}",
                nameof(controller));
        }

        if (request.Floor != 0 || request.Mode != ShardExecutionMode.Rebuild ||
            request.StartingHighWater is not { } highWater)
        {
            throw new InvalidOperationException(
                $"Composite '{agent.Name.Identity}' can only be rebuilt by identity from sequence 0, in {ShardExecutionMode.Rebuild} mode and up to a high water mark that is given.");
        }

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        try
        {
            await rebuildAsync(request, highWater, agent, cancellation, idle).ConfigureAwait(false);
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            logger.LogInformation(
                "The rebuild by identity of composite {Shard} was stopped before it finished. Its queues are kept, and ResumeRebuildAsync() carries on from there",
                agent.Name.Identity);

            cancellation.ThrowIfCancellationRequested();
        }
        catch (Exception e) when (idle.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The rebuild by identity of composite '{agent.Name.Identity}' committed no page of identities for {IdleTimeout} and was stopped. Its queues are kept: {nameof(IProjectionDaemon.ResumeRebuildAsync)}() carries on from where it stopped. The timeout of a rebuild by identity is for one page and not for the whole rebuild.",
                e);
        }
        catch (Exception e)
        {
            logger.LogError(e, "The rebuild by identity of composite {Shard} failed. Its queues are kept",
                agent.Name.Identity);
            await agent.ReportCriticalFailureAsync(e).ConfigureAwait(false);
        }
    }

    private async Task rebuildAsync(SubscriptionExecutionRequest request, long highWater, ISubscriptionAgent agent,
        CancellationToken stopping, CancellationTokenSource idle)
    {
        var source = store.RebuildByIdentitySourceFor(database);
        var members = composite.BuildMemberRebuilds(store, database, logger, agent.Name);

        // What an interrupted rebuild has done was done up to its own ceiling, and the rest has to go as far
        var ceiling = highWater;
        var stored = new List<RebuildByIdentityStatus>();
        foreach (var (_, context) in members)
        {
            var status = await database.ReadRebuildByIdentityStatusAsync(context.Shard, stopping).ConfigureAwait(false);
            if (status is { State: RebuildByIdentityState.Rebuilding }) stored.Add(status);
        }

        if (stored.Count == 0)
        {
            var shards = members.Select(x => x.Context.Shard).ToArray();
            await source.DeleteInputsAndOutputsAsync(shards, shards, stopping).ConfigureAwait(false);
        }
        else
        {
            ceiling = stored[0].Ceiling;
            if (stored.FirstOrDefault(x => x.Ceiling != ceiling) is { } odd)
            {
                throw new InvalidOperationException(
                    $"The members of composite '{agent.Name.Identity}' have unfinished rebuilds up to different sequences, {ceiling} ('{stored[0].Shard.Identity}') and {odd.Ceiling} ('{odd.Shard.Identity}'), so they are not one rebuild. Start over with {nameof(IProjectionDaemon.RebuildProjectionAsync)}().");
            }
        }

        logger.LogInformation(
            "{Action} the rebuild by identity of composite {Shard} up to sequence {Ceiling}: {Members} members",
            stored.Count == 0 ? "Starting" : "Resuming", agent.Name.Identity, ceiling, members.Count);

        var plans = new List<IReadOnlyList<RebuildByIdentityPlan>>();
        var finished = new List<RebuildByIdentityStatus>();
        foreach (var (member, context) in members)
        {
            var last = default(RebuildByIdentityStatus);

            // The members that are still to come aren't counted, because how many documents they have depends on the
            // ones before them
            Task report(RebuildByIdentityStatus status)
            {
                last = status;
                return agent.MarkRebuildProgressAsync(together(agent.Name, finished.Append(status))).AsTask();
            }

            plans.Add(await member.RunAsync(request, ceiling, agent, context, report, stopping, idle, IdleTimeout)
                .ConfigureAwait(false));
            if (last != null) finished.Add(last);
        }

        idle.CancelAfter(Timeout.InfiniteTimeSpan);
        await source.CompleteCompositeAsync(agent.Name, plans, stopping).ConfigureAwait(false);

        var progress = together(agent.Name, finished) with { State = RebuildByIdentityState.Completed };
        await agent.MarkRebuildProgressAsync(progress).ConfigureAwait(false);
        await agent.MarkSuccessAsync(ceiling).ConfigureAwait(false);

        logger.LogInformation(
            "Finished the rebuild by identity of composite {Shard} at sequence {Ceiling}: {Completed} identities of {Members} members rebuilt",
            agent.Name.Identity, ceiling, progress.Completed, members.Count);
    }

    private static RebuildByIdentityStatus together(ShardName shard, IEnumerable<RebuildByIdentityStatus> members)
        => RebuildByIdentityStatus.RollUp(shard, members.ToArray())! with { Shard = shard, TenantId = shard.TenantId };
}
