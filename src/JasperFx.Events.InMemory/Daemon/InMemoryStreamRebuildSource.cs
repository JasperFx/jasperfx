using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace JasperFx.Events.InMemory.Daemon;

/// <summary>
/// jasperfx#1321: rebuilds by identity over the in-memory store's streams.
/// </summary>
internal sealed class InMemoryStreamRebuildSource(InMemoryDocumentStore store) : IRebuildByIdentitySource
{
    public async Task<RebuildByIdentityPlan> PrepareAsync(RebuildByIdentityRequest request, CancellationToken token)
    {
        var resumed = false;
        InMemoryDocumentStore.RebuildPlanRow? row = null;

        // Seeding is one commit here, so no other process ever sees the Seeding state
        await store.WriteRebuildPlanAsync(request.Shard, existing =>
        {
            resumed = existing is { Status.State: RebuildByIdentityState.Rebuilding };
            if (resumed) return row = existing;

            var queue = store.QueueStreams(request);
            return row = new InMemoryDocumentStore.RebuildPlanRow(
                new RebuildByIdentityStatus(request.Shard, RebuildByIdentityState.Rebuilding, request.Ceiling,
                    queue.Count, 0, 0, store.NextRebuildPlanStart(), EventsApplied: 0), queue);
        }, token).ConfigureAwait(false);

        return new RebuildByIdentityPlan(request, row!.Status, resumed);
    }

    public Task<IReadOnlyList<RebuildIdentityTicket>> NextIdentitiesAsync(RebuildByIdentityPlan plan,
        RebuildIdentityTicket? after, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        // The queue is in ordinal order here, so the ordinal is all of the ticket this one needs
        var pending = store.RebuildPlanFor(plan.Shard)?.Pending.Values ?? [];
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
        => store.WriteRebuildPlanAsync(plan.Shard, row =>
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

    public Task CompleteAsync(RebuildByIdentityPlan plan, CancellationToken token)
        => store.CompleteRebuildAsync(plan, token);

    public Task BeginAbandonAsync(ShardName shard, CancellationToken token)
        => store.WriteRebuildPlanAsync(shard,
            row => row is { Status.IsUnfinished: true }
                ? row with
                {
                    // The queue goes with it: nothing reads it again
                    Status = row.Status with { State = RebuildByIdentityState.Abandoned },
                    Pending = new Dictionary<long, RebuildIdentityTicket>(),
                    Errors = new Dictionary<long, string>()
                }
                : row, token);

    public Task AbandonAsync(ShardName shard, CancellationToken token)
        => store.WriteRebuildPlanAsync(shard, _ => null, token);
}
