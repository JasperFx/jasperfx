using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory.Daemon;
using JasperFx.Events.Projections;

namespace JasperFx.Events.InMemory;

/// <summary>
/// The plan and queue of a rebuild by identity (jasperfx#1321) on the in-memory prototyping store: the reference
/// implementation of <see cref="IRebuildByIdentitySource" /> for identities that are streams, so the executor and the
/// compliance suite run in this repository. A plan outlives the daemon that made it, not the store.
/// </summary>
public partial class InMemoryDocumentStore
{
    // Guarded by the commit gate like the progression. Both are immutable values, so an undo puts the old one back.
    private readonly Dictionary<string, RebuildPlanRow> _rebuildPlans = new();

    internal sealed record RebuildPlanRow(
        RebuildByIdentityStatus Status,
        IReadOnlyDictionary<long, RebuildIdentityTicket> Pending)
    {
        /// <summary>The text of each ticket's last failure, by ordinal.</summary>
        public IReadOnlyDictionary<long, string> Errors { get; init; } = new Dictionary<long, string>();
    }

    /// <summary>jasperfx#1321: the store implements the rebuild-by-identity seams.</summary>
    public bool SupportsRebuildByIdentity => true;

    /// <inheritdoc />
    public RebuildStrategy DefaultRebuildStrategy => Projections.DefaultRebuildStrategy;

    /// <inheritdoc />
    public IRebuildByIdentitySource RebuildByIdentitySourceFor(IEventDatabase database)
        => new InMemoryStreamRebuildSource(this);

    internal RebuildPlanRow? RebuildPlanFor(ShardName shard)
    {
        using (EnterReadGate())
        {
            return _rebuildPlans.GetValueOrDefault(shard.Identity);
        }
    }

    internal Task WriteRebuildPlanAsync(ShardName shard, Func<RebuildPlanRow?, RebuildPlanRow?> change,
        CancellationToken token)
        => CommitAtomicallyAsync(changes =>
        {
            WriteRebuildPlan(shard, change, changes);
            return Task.CompletedTask;
        }, new InMemoryChangeSet(), token);

    // Inside a commit. A null result removes the plan.
    internal void WriteRebuildPlan(ShardName shard, Func<RebuildPlanRow?, RebuildPlanRow?> change,
        InMemoryChangeSet changes)
    {
        var previous = _rebuildPlans.GetValueOrDefault(shard.Identity);
        set(change(previous));
        changes.OnUndo(() => set(previous));

        void set(RebuildPlanRow? row)
        {
            if (row == null) _rebuildPlans.Remove(shard.Identity);
            else _rebuildPlans[shard.Identity] = row;
        }
    }

    // A new plan starts later than any plan this store made before it, also under a clock that stands still, because
    // that is what tells a plan from the one it replaces. Inside a commit.
    private DateTimeOffset _lastRebuildPlanStart = DateTimeOffset.MinValue;

    internal DateTimeOffset NextRebuildPlanStart()
    {
        var now = Events.TimeProvider.GetUtcNow();
        if (now <= _lastRebuildPlanStart) now = _lastRebuildPlanStart.AddTicks(1);
        return _lastRebuildPlanStart = now;
    }

    // Inside a projection batch's commit
    internal void CompleteRebuildIdentities(RebuildByIdentityPlan plan, IReadOnlyList<RebuildIdentityOutcome> outcomes,
        InMemoryChangeSet changes)
        => WriteRebuildPlan(plan.Shard, row =>
        {
            var shard = plan.Shard;
            if (row is not { Status.State: RebuildByIdentityState.Rebuilding })
            {
                throw new InvalidOperationException($"Shard '{shard.Identity}' has no rebuild by identity in progress.");
            }

            // The tickets of a plan that was replaced are pending in the new one too, up to another ceiling
            if (!plan.IsSamePlanAs(row.Status))
            {
                throw new InvalidOperationException(
                    $"The rebuild by identity of '{shard.Identity}' that started at {plan.Status.StartedAt:O} up to sequence {plan.Ceiling} was replaced by one that started at {row.Status.StartedAt:O} up to sequence {row.Status.Ceiling}. This page belongs to the old one and is not written.");
            }

            var pending = new Dictionary<long, RebuildIdentityTicket>(row.Pending);
            foreach (var outcome in outcomes)
            {
                if (!pending.Remove(outcome.Ticket.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Identity '{outcome.Ticket.Identity}' is no longer pending in the rebuild of '{shard.Identity}'. Another runner finished it.");
                }
            }

            return row with
            {
                Pending = pending,
                Status = row.Status with
                {
                    Completed = row.Status.Completed + outcomes.Count(x => !x.Parked),
                    Failed = row.Status.Failed + outcomes.Count(x => x.Parked),
                    EventsApplied = row.Status.EventsApplied + outcomes.Sum(x => x.EventsApplied),
                    LastPageAt = Events.TimeProvider.GetUtcNow()
                }
            };
        }, changes);

    internal Task CompleteRebuildAsync(RebuildByIdentityPlan plan, CancellationToken token)
        => CommitAtomicallyAsync(changes =>
        {
            WriteRebuildPlan(plan.Shard, row =>
            {
                if (row is not { Status.State: RebuildByIdentityState.Rebuilding, Pending.Count: 0 })
                {
                    throw new InvalidOperationException(
                        $"The rebuild by identity of '{plan.Shard.Identity}' is not at its end.");
                }

                if (!plan.IsSamePlanAs(row.Status))
                {
                    throw new InvalidOperationException(
                        $"The rebuild by identity of '{plan.Shard.Identity}' that started at {plan.Status.StartedAt:O} was replaced by another one, which this run can't complete.");
                }

                return row with { Status = row.Status with { State = RebuildByIdentityState.Completed } };
            }, changes);

            var key = plan.Shard.Identity;
            var existed = _progression.TryGetValue(key, out var previous);
            _progression[key] = (plan.Ceiling, Events.TimeProvider.GetUtcNow());
            changes.OnUndo(() =>
            {
                if (existed) _progression[key] = previous;
                else _progression.Remove(key);
            });

            return Task.CompletedTask;
        }, new InMemoryChangeSet(), token);

    // Every stream with an event the projection reads, by its latest such event, newest first. From the events and
    // never from the streams' aggregate types, so every projection over a stream finds it.
    internal IReadOnlyDictionary<long, RebuildIdentityTicket> QueueStreams(RebuildByIdentityRequest request)
        => _events
            .Where(x => isInRebuild(x, request, request.Ceiling))
            .GroupBy(x => (x.TenantId, Identity: streamText(x)))
            .OrderByDescending(x => x.Max(e => e.Sequence))
            .Select((x, i) => new RebuildIdentityTicket(x.Key.TenantId, x.Key.Identity, i + 1))
            .ToDictionary(x => x.Ordinal);

    internal IReadOnlyList<RebuildIdentityEvents> EventsForRebuildPage(RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page)
    {
        ILookup<(string, string), IEvent> events;
        using (EnterReadGate())
        {
            var wanted = page.Select(x => (x.TenantId, x.Identity)).ToHashSet();
            events = _events
                .Where(x => isInRebuild(x, plan.Request, plan.Ceiling))
                .Where(x => wanted.Contains((x.TenantId, streamText(x))))
                .ToLookup(x => (x.TenantId, streamText(x)));
        }

        var loaded = new List<RebuildIdentityEvents>();
        foreach (var ticket in page)
        {
            var own = new List<IEvent>();
            var unreadable = new List<UnreadableEvent>();
            foreach (var @event in events[(ticket.TenantId, ticket.Identity)])
            {
                if (!IsUnreadable(@event.Sequence))
                {
                    own.Add(@event);
                    continue;
                }

                // Thrown or skipped as the shard's loader does. A skipped one is only reported: the daemon records
                // its dead letter when the page is committed.
                var failure = UnreadableFailure(@event);
                if (!plan.Request.ErrorHandling.SkipSerializationErrors) throw failure;
                unreadable.Add(new UnreadableEvent(@event.Sequence,
                    @event.StreamId == Guid.Empty ? null : @event.StreamId, @event.StreamKey, @event.TenantId,
                    @event.EventTypeName, failure));
            }

            loaded.Add(new RebuildIdentityEvents(ticket, own) { Unreadable = unreadable });
        }

        return loaded;
    }

    private static bool isInRebuild(IEvent @event, RebuildByIdentityRequest request, long ceiling)
        => @event.Sequence <= ceiling &&
           (request.EventTypes.Count == 0 || request.EventTypes.Any(t => t.IsAssignableFrom(@event.EventType))) &&
           (request.IncludeArchivedEvents || !@event.IsArchived) &&
           (request.Shard.TenantId == null || @event.TenantId == request.Shard.TenantId);

    private static string streamText(IEvent @event)
        => @event.StreamId != Guid.Empty ? ParkedIdentityText.Format(@event.StreamId) : @event.StreamKey!;
}
