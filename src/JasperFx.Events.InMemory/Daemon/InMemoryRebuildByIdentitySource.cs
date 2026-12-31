using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace JasperFx.Events.InMemory.Daemon;

/// <summary>
/// jasperfx#1321: rebuilds by identity over the in-memory store's streams, or its events' tag values (jasperfx#1570),
/// one plan for each tenant that has any. What an identity is, only the store's two reads know:
/// <see cref="InMemoryDocumentStore.QueueIdentities" /> and <see cref="InMemoryDocumentStore.EventsForRebuildPage" />.
/// </summary>
internal sealed class InMemoryRebuildByIdentitySource(InMemoryDocumentStore store) : IRebuildByIdentitySource
{
    public async Task<IReadOnlyList<RebuildByIdentityPlan>> PrepareAsync(RebuildByIdentityRequest request,
        CancellationToken token)
    {
        var resumed = false;
        IReadOnlyDictionary<string, InMemoryDocumentStore.RebuildPlanRow> plans = null!;

        // Seeding every tenant is one commit here, so no other process ever sees the Seeding state
        await store.WriteRebuildPlansAsync(request.Shard, existing =>
        {
            resumed = existing.Count > 0 &&
                      existing.Values.All(x => x.Status.State == RebuildByIdentityState.Rebuilding);
            if (resumed) return plans = existing;

            // One start for all of them: together they are one rebuild
            var startedAt = store.NextRebuildPlanStart();
            InMemoryDocumentStore.RebuildPlanRow planOf(string tenantId,
                IReadOnlyDictionary<long, RebuildIdentityTicket> queue)
                => new(new RebuildByIdentityStatus(request.Shard, RebuildByIdentityState.Rebuilding, request.Ceiling,
                    queue.Count, 0, 0, startedAt, EventsApplied: 0) { TenantId = tenantId }, queue);

            var seeded = store.QueueIdentities(request).ToDictionary(x => x.Key, x => planOf(x.Key, x.Value));

            // Nothing to rebuild is still a rebuild, with one empty plan
            if (seeded.Count == 0)
            {
                var tenantId = InMemoryDocumentStore.RebuildTenantOf(request.Shard);
                seeded[tenantId] = planOf(tenantId, new Dictionary<long, RebuildIdentityTicket>());
            }

            return plans = seeded;
        }, token).ConfigureAwait(false);

        return plans.OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => new RebuildByIdentityPlan(request, x.Value.Status, resumed))
            .ToList();
    }

    public Task<IReadOnlyList<RebuildIdentityTicket>> NextIdentitiesAsync(RebuildByIdentityPlan plan,
        RebuildIdentityTicket? after, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        // A plan's queue is in ordinal order, so the ordinal is all of the ticket this one needs
        var pending = store.RebuildPlanFor(plan.Shard, plan.TenantId)?.Pending.Values ?? [];
        return Task.FromResult<IReadOnlyList<RebuildIdentityTicket>>(pending
            .Where(x => after == null || x.Ordinal > after.Ordinal)
            .OrderBy(x => x.Ordinal)
            .Take(count)
            .ToList());
    }

    public Task<IReadOnlyList<RebuildIdentityEvents>> LoadEventsAsync(RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(store.EventsForRebuildPage(plan, page));
    }

    public void EnlistCompletion(IProjectionBatch batch, RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityOutcome> outcomes)
        => ((InMemoryProjectionBatch)batch).CompleteRebuildIdentities(plan, outcomes);

    public Task FailAsync(RebuildByIdentityPlan plan, RebuildIdentityTicket ticket, Exception exception,
        CancellationToken token)
        => store.WriteRebuildPlanAsync(plan.Shard, plan.TenantId, row =>
        {
            // Not into the queue of a plan that replaced this one
            if (row == null || !plan.IsSamePlanAs(row.Status) ||
                !row.Pending.TryGetValue(ticket.Ordinal, out var pending))
            {
                return row;
            }

            return row with
            {
                Pending = new Dictionary<long, RebuildIdentityTicket>(row.Pending)
                {
                    [ticket.Ordinal] = pending with { Attempts = pending.Attempts + 1 }
                },
                Errors = new Dictionary<long, string>(row.Errors) { [ticket.Ordinal] = exception.ToString() }
            };
        }, token);

    public bool KeepsDeletedBefore => store.KeepsDeletedBefore;

    public void EnlistOutputs(IProjectionBatch batch, RebuildByIdentityPlan plan, IReadOnlyList<RebuildOutput> outputs)
        => ((InMemoryProjectionBatch)batch).WriteRebuildOutputs(plan, outputs);

    public Task<IReadOnlyList<RebuildOutput>> ReadOutputsAsync(ShardName member, RebuildOutput? after, int count,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(store.RebuildOutputsOf(member, after, count));
    }

    public Task AddInputsAsync(ShardName reader, IReadOnlyList<RebuildInput> inputs, CancellationToken token)
        => store.AddRebuildInputsAsync(reader, inputs, token);

    public Task<IReadOnlyList<RebuildInput>> LoadInputsAsync(RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(store.RebuildInputsFor(plan, page));
    }

    public Task DeleteInputsAndOutputsAsync(IReadOnlyList<ShardName> outputsOf, IReadOnlyList<ShardName> inputsOf,
        CancellationToken token)
        => store.DeleteRebuildInputsAndOutputsAsync(outputsOf, inputsOf, token);

    public Task CompleteCompositeAsync(ShardName composite,
        IReadOnlyList<IReadOnlyList<RebuildByIdentityPlan>> members, CancellationToken token)
        => store.CompleteCompositeRebuildAsync(composite, members, token);

    public Task CompleteAsync(IReadOnlyList<RebuildByIdentityPlan> plans, CancellationToken token)
        => store.CompleteRebuildAsync(plans, token);

    public Task BeginAbandonAsync(ShardName shard, CancellationToken token)
        => store.WriteRebuildPlansAsync(shard, plans => plans.ToDictionary(x => x.Key,
            x => x.Value is { Status.IsUnfinished: true } row
                ? row with
                {
                    // The queue goes with it: nothing reads it again
                    Status = row.Status with { State = RebuildByIdentityState.Abandoned },
                    Pending = new Dictionary<long, RebuildIdentityTicket>(),
                    Errors = new Dictionary<long, string>()
                }
                : x.Value), token);

    public Task AbandonAsync(ShardName shard, CancellationToken token)
        => store.WriteRebuildPlansAsync(shard,
            _ => new Dictionary<string, InMemoryDocumentStore.RebuildPlanRow>(), token);
}
