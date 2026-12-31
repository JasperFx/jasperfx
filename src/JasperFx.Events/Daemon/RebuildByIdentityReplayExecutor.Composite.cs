using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

// jasperfx#1573: the same rebuild for a projection that is a member of a composite, one step of the composite's
internal partial class RebuildByIdentityReplayExecutor<TDoc, TId, TOperations, TQuerySession>
    : ICompositeMemberRebuild<TOperations, TQuerySession>
{
    private const int InputPageSize = 500;

    async Task<IReadOnlyList<RebuildByIdentityPlan>> ICompositeMemberRebuild<TOperations, TQuerySession>.RunAsync(
        SubscriptionExecutionRequest request, long ceiling, ISubscriptionAgent agent,
        CompositeMemberContext<TOperations, TQuerySession> context, Func<RebuildByIdentityStatus, Task> onProgress,
        CancellationToken stopping, CancellationTokenSource idle, TimeSpan idleTimeout)
    {
        // Getting a member ready is not under the clock of a page, see IdleTimeout
        idle.CancelAfter(Timeout.InfiniteTimeSpan);

        var (plans, _) = await rebuildDocumentsAsync(_store.RebuildByIdentitySourceFor(_database), request, ceiling,
            agent, context, onProgress, stopping, idle, idleTimeout).ConfigureAwait(false);
        return plans;
    }

    async Task<IReadOnlyList<IEvent>> ICompositeMemberRebuild<TOperations, TQuerySession>.DryRunAsync(
        IReadOnlyList<IEvent> events, long ceiling, ISubscriptionAgent agent,
        CompositeMemberContext<TOperations, TQuerySession> context, CancellationToken token)
    {
        await using var runner = new AggregationRunner<TDoc, TId, TOperations, TQuerySession>(_store, _database,
            _projection, SliceBehavior.None, new NulloEventSlicer(), Logger) { CompositeMember = context };
        return await runner.DryRunAsync(events, ceiling, agent, token).ConfigureAwait(false);
    }

    async Task<long> ICompositeMemberRebuild<TOperations, TQuerySession>.FillSliceIndexAsync(ISubscriptionAgent agent,
        ShardName shard, EventFilterable filter, long ceiling, ErrorHandlingOptions errors,
        Func<Task> beforeWriting, CancellationToken token)
    {
        await using var runner = new AggregationRunner<TDoc, TId, TOperations, TQuerySession>(_store, _database,
            _projection, SliceBehavior.None, new NulloEventSlicer(), Logger);
        return await runner.FillSliceIndexAsync(agent, shard, filter, ceiling, errors, token, beforeWriting)
            .ConfigureAwait(false);
    }

    async Task<IReadOnlyList<IEvent>> ICompositeMemberRebuild<TOperations, TQuerySession>.OutputEventsAsync(
        TOperations operations, string tenantId, IReadOnlyList<RebuildOutput> outputs, CompositeRebuildView? view,
        CancellationToken token)
    {
        var ids = outputs.Select(x => ParkedIdentityText.Parse<TId>(x.Identity)).ToArray();

        IReadOnlyDictionary<TId, TDoc> documents = new Dictionary<TId, TDoc>();
        var existing = ids.Where((_, i) => !outputs[i].Deleted).Distinct().ToArray();
        if (existing.Length > 0)
        {
            var storage = await operations.FetchProjectionStorageAsync<TDoc, TId>(tenantId, token)
                .ConfigureAwait(false);
            documents = await storage.LoadManyAsync(existing, token).ConfigureAwait(false);
            view?.Add(tenantId, documents);
        }

        var events = new List<IEvent>(outputs.Count);
        for (var i = 0; i < outputs.Count; i++)
        {
            if (outputs[i].Deleted)
            {
                events.Add(new ProjectionDeleted<TDoc, TId>(ids[i], tenantId).ToEvent());
                continue;
            }

            if (!documents.TryGetValue(ids[i], out var document))
            {
                throw new InvalidOperationException(
                    $"The rebuild of '{outputs[i].Member.Identity}' wrote {typeof(TDoc).FullNameInCode()} '{outputs[i].Identity}' (tenant '{tenantId}'), and now it isn't there for the later stages of the composite. Something else deleted it, or it is stored in a way that can't be loaded by its identity. Rebuild the composite again.");
            }

            events.Add(new Updated<TDoc>(tenantId, document, ActionType.Store).ToEvent());
        }

        return events;
    }

    async Task<IReadOnlyList<RebuildInput>> ICompositeMemberRebuild<TOperations, TQuerySession>.GroupOutputsAsync(
        TQuerySession session, IReadOnlyList<(RebuildOutput Output, IEvent Event)> outputs)
    {
        var byEvent = new Dictionary<IEvent, RebuildOutput>(ReferenceEqualityComparer.Instance);
        foreach (var (output, @event) in outputs) byEvent[@event] = output;

        var inputs = new HashSet<RebuildInput>();
        if (await groupAsync(outputs.Select(x => x.Event).ToList(), e => byEvent.GetValueOrDefault(e))
                .ConfigureAwait(false))
        {
            return inputs.ToList();
        }

        // A fan-out before the grouping replaced events with ones of its own, and those are only told apart one
        // output at a time
        inputs.Clear();
        foreach (var (output, @event) in outputs)
        {
            await groupAsync([@event], _ => output).ConfigureAwait(false);
        }

        return inputs.ToList();

        async Task<bool> groupAsync(List<IEvent> events, Func<IEvent, RebuildOutput?> outputOf)
        {
            var groups = await _projection.BuildSlicer(session).SliceAsync(events).ConfigureAwait(false);
            foreach (var group in groups.OfType<SliceGroup<TDoc, TId>>())
            {
                foreach (var slice in group.Slices)
                {
                    var identity = ParkedIdentityText.Format(slice.Id);
                    foreach (var @event in slice.Events())
                    {
                        if (outputOf(@event) is not { } output) return false;
                        inputs.Add(new RebuildInput(group.TenantId, identity, output));
                    }
                }
            }

            return true;
        }
    }

    // Ask this member's own grouping where each document of the finished stages goes. Stored, because the pages go by this
    // member's documents, and a grouping can't be asked the other way round. Whatever an interrupted attempt left is
    // worked out again.
    private async Task findInputsAsync(IRebuildByIdentitySource source,
        CompositeMemberContext<TOperations, TQuerySession> member, ISubscriptionAgent agent, long ceiling,
        CancellationToken token)
    {
        await source.DeleteInputsAndOutputsAsync([], [member.Shard], token).ConfigureAwait(false);

        var count = 0;
        foreach (var (_, producer) in member.Earlier)
        {
            RebuildOutput? after = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();

                var outputs = await source.ReadOutputsAsync(producer.Shard, after, InputPageSize, token)
                    .ConfigureAwait(false);
                if (outputs.Count == 0) break;
                after = outputs[^1];

                // Only for its sessions. Nothing is written through it.
                var range = new EventRange(member.Shard, 0, ceiling, agent)
                {
                    Events = [], WritesProgression = false, ReadGuard = member.NewView().AssertFinished
                };
                await using var batch = await _store.StartProjectionBatchAsync(range, _database,
                    ShardExecutionMode.Rebuild, _projection.Options, token).ConfigureAwait(false);

                foreach (var tenant in outputs.GroupBy(x => x.TenantId))
                {
                    var operations = batch.SessionForTenant(tenant.Key);
                    var own = tenant.SelectMany(x => x.Told()).ToArray();
                    var events = await producer.Member.OutputEventsAsync(operations, tenant.Key, own, null, token)
                        .ConfigureAwait(false);
                    var told = await this.As<ICompositeMemberRebuild<TOperations, TQuerySession>>()
                        .GroupOutputsAsync(operations, own.Select((x, i) => (x, events[i])).ToArray())
                        .ConfigureAwait(false);

                    // A deletion may go to another document than the one that exists again
                    var inputs = told.GroupBy(x => (x.TenantId, x.Identity, From: (x.Output.TenantId, x.Output.Identity)))
                        .Select(x => x.First() with { Output = RebuildOutput.Together(x.Select(i => i.Output)) })
                        .ToArray();
                    member.RefusedReads.ThrowIfAny();

                    if (inputs.Length == 0) continue;

                    await source.AddInputsAsync(member.Shard, inputs, token).ConfigureAwait(false);
                    count += inputs.Length;
                }
            }
        }

        Logger.LogInformation(
            "The finished documents of the stages before {Shard} go to its documents {Count} times", member.Shard.Identity,
            count);
    }
}
