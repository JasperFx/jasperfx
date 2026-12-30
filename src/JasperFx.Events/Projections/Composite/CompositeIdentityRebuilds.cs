using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections.Composite;

/// <summary>
/// jasperfx#1573: the requests to rebuild one document of a member of this composite. Each is carried by the next batch
/// that the composite builds, like those of a projection on its own (jasperfx#1201). One batch carries one request, because
/// two that reach the same document of a later stage couldn't be told apart.
/// </summary>
internal sealed class CompositeIdentityRebuilds<TOperations, TQuerySession>(
    CompositeProjection<TOperations, TQuerySession> composite,
    IEventStore<TOperations, TQuerySession> store,
    IEventDatabase database,
    ShardName shard,
    ILogger logger) : IIdentityRebuilder where TOperations : TQuerySession, IStorageOperations
{
    private sealed record Entry(IdentityRebuildTicket Ticket, CompositeRepairPlan Plan);

    private readonly object _lock = new();
    private readonly List<Entry> _preparing = new();
    private readonly List<Entry> _ready = new();
    private Entry? _bound;

    // Ready plus bound, read for every batch
    private volatile int _work;

    public IdentityRebuildRefusal? CanRebuildIdentities => null;

    public IdentityRebuildRefusedException? Refuse(IdentityRebuildTicket ticket) => refuse(ticket, out _);

    private IdentityRebuildRefusedException? refuse(IdentityRebuildTicket ticket, out CompositeRepairPlan plan)
    {
        plan = null!;
        var request = ticket.Request;

        // The composite has no documents of its own
        if (request.Member == null) return ticket.Refusal(IdentityRebuildRefusal.NotASingleStreamProjection);

        if (!store.SupportsIdentityRebuildInComposites)
        {
            return ticket.Refusal(IdentityRebuildRefusal.NotSupportedByStore,
                "It doesn't rebuild one document of a composite's member.");
        }

        string? reason;
        if (request.ByScan)
        {
            reason = "A document can't be rebuilt by scan inside a composite.";
        }
        else if (request.SkipFailingEvents)
        {
            reason = "Failing events can't be left out of the rebuild of one document inside a composite.";
        }
        else
        {
            reason = composite.WhyNotOneDocument(request.Member, store, shard, out plan);
        }

        return reason == null ? null : ticket.Refusal(IdentityRebuildRefusal.NotPossibleInComposite, reason);
    }

    public void Submit(IdentityRebuildTicket ticket, long committedPosition, Func<Task> whenReady)
    {
        if (refuse(ticket, out var plan) is { } refusal)
        {
            ticket.TryFault(refusal);
            return;
        }

        var entry = new Entry(ticket, plan);
        lock (_lock) _preparing.Add(entry);

        // Off the command loop, because it asks the database
        _ = Task.Run(async () =>
        {
            Exception? failure;
            try
            {
                failure = await refuseSliceIndexesAsync(entry).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                failure = e;
            }

            lock (_lock)
            {
                // Abandoned in the meantime
                if (!_preparing.Remove(entry) || ticket.IsFinished) return;

                if (failure == null)
                {
                    _ready.Add(entry);
                    recount();
                }
            }

            if (failure != null)
            {
                ticket.TryFault(failure);
                return;
            }

            try
            {
                await whenReady().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                logger.LogDebug(e, "Could not wake {Shard} for the rebuild of {Identity} in {Projection}",
                    shard.Identity, ticket.Request.Identity, ticket.ProjectionName);
            }
        });
    }

    // The same test as before a rebuild by identity: complete, and written by the grouping of today
    private async Task<Exception?> refuseSliceIndexesAsync(Entry entry)
    {
        foreach (var (member, sources) in entry.Plan.SliceIndexes)
        {
            var decision = await RebuildStrategyDecision.AgainstSliceIndexAsync(
                new RebuildStrategyDecision(RebuildStrategy.ByIdentity, RebuildStrategy.ByIdentity, string.Empty), sources,
                member, database, CancellationToken.None).ConfigureAwait(false);

            if (decision.Effective != RebuildStrategy.ByIdentity)
            {
                return entry.Ticket.Refusal(IdentityRebuildRefusal.SliceIndexIncomplete,
                    $"The slice index of '{member.Name}' can't be used: {decision.Reason.Replace("This rebuild", "A rebuild of the composite", StringComparison.Ordinal)}");
            }
        }

        return null;
    }

    public bool HasUnboundRequests
    {
        get
        {
            if (_work == 0) return false;
            lock (_lock) return _ready.Count > 0;
        }
    }

    /// <summary>
    /// The request that the batch about to be built carries. A batch that is built again carries the same one.
    /// </summary>
    public CompositeRepair? Take()
    {
        if (_work == 0) return null;

        lock (_lock)
        {
            if (_bound is { Ticket.IsFinished: true }) _bound = null;

            while (_bound == null && _ready.Count > 0)
            {
                var next = _ready[0];
                _ready.RemoveAt(0);
                if (!next.Ticket.IsFinished) _bound = next;
            }

            recount();
            return _bound == null ? null : new CompositeRepair(_bound.Plan, _bound.Ticket.Request);
        }
    }

    /// <summary>The batch is committed, and the next one isn't built yet.</summary>
    public void Complete(CompositeRepair repair, long ceiling)
    {
        if (takeBound() is not { } entry) return;

        entry.Ticket.BoundCeiling = ceiling;
        entry.Ticket.Action = repair.Action;
        entry.Ticket.TryComplete();
    }

    public void FaultBound(Exception exception) => takeBound()?.Ticket.TryFault(exception);

    private Entry? takeBound()
    {
        if (_work == 0) return null;

        lock (_lock)
        {
            var entry = _bound;
            _bound = null;
            recount();
            return entry;
        }
    }

    public void AbandonAll()
    {
        Entry[] all;
        lock (_lock)
        {
            all = _bound == null ? [.. _preparing, .. _ready] : [_bound, .. _preparing, .. _ready];
            _preparing.Clear();
            _ready.Clear();
            _bound = null;
            recount();
        }

        foreach (var entry in all) entry.Ticket.TryFault(entry.Ticket.Refusal(IdentityRebuildRefusal.ShardStopped));
    }

    // Only under the lock
    private void recount() => _work = _ready.Count + (_bound == null ? 0 : 1);
}
