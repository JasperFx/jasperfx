using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory.Daemon;
using JasperFx.Events.Projections;

namespace JasperFx.Events.InMemory;

/// <summary>
/// The plan and queue of a rebuild by identity (jasperfx#1321) on the in-memory prototyping store: the reference
/// implementation of <see cref="IRebuildByIdentitySource" /> for identities that are streams or tag values
/// (jasperfx#1570), so the executor and the compliance suites run in this repository. A plan outlives the daemon that
/// made it, not the store.
/// </summary>
public partial class InMemoryDocumentStore
{
    // The plans of each shard's rebuild, by tenant. Guarded by the commit gate like the progression. A shard's plans
    // are one immutable value, so an undo puts the old one back.
    private readonly Dictionary<string, IReadOnlyDictionary<string, RebuildPlanRow>> _rebuildPlans = new();

    internal sealed record RebuildPlanRow(
        RebuildByIdentityStatus Status,
        IReadOnlyDictionary<long, RebuildIdentityTicket> Pending)
    {
        /// <summary>The text of each ticket's last failure, by ordinal.</summary>
        public IReadOnlyDictionary<long, string> Errors { get; init; } = new Dictionary<long, string>();
    }

    /// <summary>jasperfx#1321: the store implements the rebuild-by-identity seams.</summary>
    public bool SupportsRebuildByIdentity => true;

    /// <summary>
    /// jasperfx#1570, jasperfx#1571: identities that are streams, ones that are tag values, and ones in a slice index.
    /// </summary>
    public bool SupportsRebuildByIdentityFor(IdentityAccessClass access)
        => access is IdentityAccessClass.SingleStream or IdentityAccessClass.Stream or IdentityAccessClass.Tag
            or IdentityAccessClass.SliceIndex;

    /// <inheritdoc />
    public RebuildStrategy DefaultRebuildStrategy => Projections.DefaultRebuildStrategy;

    /// <inheritdoc />
    public IRebuildByIdentitySource RebuildByIdentitySourceFor(IEventDatabase database)
        => new InMemoryRebuildByIdentitySource(this);

    // The tenant of a shard's only plan when no tenant has identities, and of every plan of a tenant's own shard
    internal static string RebuildTenantOf(ShardName shard) => shard.TenantId ?? StorageConstants.DefaultTenantId;

    /// <summary>Every tenant's plan of the shard's rebuild, in tenant order.</summary>
    internal IReadOnlyList<RebuildPlanRow> RebuildPlansFor(ShardName shard)
    {
        using (EnterReadGate())
        {
            return _rebuildPlans.TryGetValue(shard.Identity, out var plans)
                ? plans.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Value).ToList()
                : [];
        }
    }

    /// <summary>One tenant's plan, the shard's own tenant or the default tenant unless another is named.</summary>
    internal RebuildPlanRow? RebuildPlanFor(ShardName shard, string? tenantId = null)
    {
        using (EnterReadGate())
        {
            return _rebuildPlans.TryGetValue(shard.Identity, out var plans)
                ? plans.GetValueOrDefault(tenantId ?? RebuildTenantOf(shard))
                : null;
        }
    }

    internal Task WriteRebuildPlansAsync(ShardName shard,
        Func<IReadOnlyDictionary<string, RebuildPlanRow>, IReadOnlyDictionary<string, RebuildPlanRow>> change,
        CancellationToken token)
        => CommitAtomicallyAsync(changes =>
        {
            WriteRebuildPlans(shard, change, changes);
            return Task.CompletedTask;
        }, new InMemoryChangeSet(), token);

    private static readonly IReadOnlyDictionary<string, RebuildPlanRow> NoRebuildPlans =
        new Dictionary<string, RebuildPlanRow>();

    // Inside a commit. All plans of the shard at once: an empty result removes them.
    internal void WriteRebuildPlans(ShardName shard,
        Func<IReadOnlyDictionary<string, RebuildPlanRow>, IReadOnlyDictionary<string, RebuildPlanRow>> change,
        InMemoryChangeSet changes)
    {
        var previous = _rebuildPlans.GetValueOrDefault(shard.Identity);
        set(change(previous ?? NoRebuildPlans));
        changes.OnUndo(() => set(previous));

        void set(IReadOnlyDictionary<string, RebuildPlanRow>? plans)
        {
            if (plans == null || plans.Count == 0) _rebuildPlans.Remove(shard.Identity);
            else _rebuildPlans[shard.Identity] = plans;
        }
    }

    // Inside a commit. One tenant's plan: a null result removes it.
    internal void WriteRebuildPlan(ShardName shard, string tenantId, Func<RebuildPlanRow?, RebuildPlanRow?> change,
        InMemoryChangeSet changes)
        => WriteRebuildPlans(shard, plans =>
        {
            var changed = new Dictionary<string, RebuildPlanRow>(plans);
            if (change(plans.GetValueOrDefault(tenantId)) is { } row) changed[tenantId] = row;
            else changed.Remove(tenantId);
            return changed;
        }, changes);

    internal Task WriteRebuildPlanAsync(ShardName shard, string tenantId,
        Func<RebuildPlanRow?, RebuildPlanRow?> change, CancellationToken token)
        => CommitAtomicallyAsync(changes =>
        {
            WriteRebuildPlan(shard, tenantId, change, changes);
            return Task.CompletedTask;
        }, new InMemoryChangeSet(), token);

    // New plans start later than any plan this store made before them, also under a clock that stands still, because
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
        => WriteRebuildPlan(plan.Shard, plan.TenantId, row =>
        {
            var shard = plan.Shard;
            if (row is not { Status.State: RebuildByIdentityState.Rebuilding })
            {
                throw new InvalidOperationException(
                    $"Shard '{shard.Identity}' has no rebuild by identity in progress for tenant '{plan.TenantId}'.");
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
                // The ordinal alone would also take another tenant's identity for this one's
                if (outcome.Ticket.TenantId != plan.TenantId || !pending.Remove(outcome.Ticket.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Identity '{outcome.Ticket.Identity}' of tenant '{outcome.Ticket.TenantId}' is not pending in the plan of tenant '{plan.TenantId}' in the rebuild of '{shard.Identity}'. Another runner finished it, or it is another plan's.");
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

    // The whole rebuild at once: the shard has one progression, and it moves when every tenant's plan is done
    internal Task CompleteRebuildAsync(IReadOnlyList<RebuildByIdentityPlan> plans, CancellationToken token)
        => CommitAtomicallyAsync(changes =>
        {
            completeRebuild(plans, changes);
            return Task.CompletedTask;
        }, new InMemoryChangeSet(), token);

    // Inside a commit
    private void completeRebuild(IReadOnlyList<RebuildByIdentityPlan> plans, InMemoryChangeSet changes)
    {
        var rebuild = plans[0];
        WriteRebuildPlans(rebuild.Shard, stored =>
        {
            if (stored.Count == 0 || stored.Values.Any(x =>
                    x is not { Status.State: RebuildByIdentityState.Rebuilding, Pending.Count: 0 }))
            {
                throw new InvalidOperationException(
                    $"The rebuild by identity of '{rebuild.Shard.Identity}' is not at its end.");
            }

            // Every stored plan is one of this rebuild, which share their start and their ceiling
            if (stored.Values.Any(x => !rebuild.IsSamePlanAs(x.Status)))
            {
                throw new InvalidOperationException(
                    $"The rebuild by identity of '{rebuild.Shard.Identity}' that started at {rebuild.Status.StartedAt:O} was replaced by another one, which this run can't complete.");
            }

            return stored.ToDictionary(x => x.Key,
                x => x.Value with { Status = x.Value.Status with { State = RebuildByIdentityState.Completed } });
        }, changes);

        writeRebuiltProgression(rebuild.Shard, rebuild.Ceiling, changes);
    }

    // Inside a commit
    private void writeRebuiltProgression(ShardName shard, long ceiling, InMemoryChangeSet changes)
    {
        var key = shard.Identity;
        var existed = _progression.TryGetValue(key, out var previous);
        _progression[key] = (ceiling, Events.TimeProvider.GetUtcNow());
        changes.OnUndo(() =>
        {
            if (existed) _progression[key] = previous;
            else _progression.Remove(key);
        });
    }

    // Every identity with an event the projection reads, each tenant's in a queue of its own, by its latest such event,
    // newest first. From the events and never from the streams' aggregate types, so every projection over a stream
    // finds it. A tenant without such an identity is not in the result.
    internal IReadOnlyDictionary<string, IReadOnlyDictionary<long, RebuildIdentityTicket>> QueueIdentities(
        RebuildByIdentityRequest request)
        => queuedIn(request)
            .GroupBy(x => x.TenantId)
            .ToDictionary(tenant => tenant.Key, tenant => (IReadOnlyDictionary<long, RebuildIdentityTicket>)tenant
                .GroupBy(x => x.Identity)
                .OrderByDescending(x => x.Max(e => e.Position))
                .Select((x, i) => new RebuildIdentityTicket(tenant.Key, x.Key, i + 1))
                .ToDictionary(x => x.Ordinal));

    // What puts an identity in the queue, and where: its own events, and for a composite's member the documents of
    // earlier stages that go to it (jasperfx#1573). Inside a commit.
    private IEnumerable<(string TenantId, string Identity, long Position)> queuedIn(RebuildByIdentityRequest request)
    {
        var queued = Enumerable.Empty<(string TenantId, string Identity, long Position)>();
        if (request.ReadsStoredEvents)
        {
            queued = identitiesInRebuild(request, request.Ceiling)
                .Where(x => request.QueuedEventTypes.Count == 0 ||
                            request.QueuedEventTypes.Any(t => t.IsAssignableFrom(x.Event.EventType)))
                .Select(x => (x.TenantId, x.Identity, x.Event.Sequence));
        }

        if (request.QueuesInputs && _rebuildInputs.TryGetValue(request.Shard.Identity, out var inputs))
        {
            queued = queued.Concat(inputs.Select(x => (x.TenantId, x.Identity, x.Output.Position)));
        }

        return queued;
    }

    internal IReadOnlyList<RebuildIdentityEvents> EventsForRebuildPage(RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page)
    {
        ILookup<(string, string), IEvent> events;
        using (EnterReadGate())
        {
            var wanted = page.Select(x => (x.TenantId, x.Identity)).ToHashSet();
            events = identitiesInRebuild(plan.Request, plan.Ceiling)
                .Where(x => wanted.Contains((x.TenantId, x.Identity)))
                .ToLookup(x => (x.TenantId, x.Identity), x => x.Event);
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

    // Every (tenant, identity, event) the rebuild covers, in sequence order. Under the gate.
    private IEnumerable<(string TenantId, string Identity, IEvent Event)> identitiesInRebuild(
        RebuildByIdentityRequest request, long ceiling)
    {
        var events = _events.Where(x => isInRebuild(x, request, ceiling));
        if (request.IdentityAccess.Class != IdentityAccessClass.SliceIndex)
        {
            return events.SelectMany(x => identitiesOf(x, request), (e, identity) => (e.TenantId, identity, e));
        }

        // jasperfx#1571: what the index says, in the tenant it says
        var rows = _sliceIndex.TryGetValue((request.SliceIndexOf.Name, request.SliceIndexOf.Version), out var index)
            ? index.ToLookup(x => x.Sequence)
            : Array.Empty<(string Tenant, object Identity, long Sequence)>().ToLookup(x => x.Sequence);

        return events.SelectMany(x => rows[x.Sequence],
            (e, row) => (row.Tenant, ParkedIdentityText.Format(row.Identity), e));
    }

    private static bool isInRebuild(IEvent @event, RebuildByIdentityRequest request, long ceiling)
        => @event.Sequence <= ceiling &&
           (request.EventTypes.Count == 0 || request.EventTypes.Any(t => t.IsAssignableFrom(@event.EventType))) &&
           (request.IncludeArchivedEvents || !@event.IsArchived) &&
           (request.Shard.TenantId == null || @event.TenantId == request.Shard.TenantId);

    // The identities one event belongs to: its stream, or every value it carries of the projection's tag types. Events
    // keep their tags in this store, so there is nothing to read for them.
    private static IEnumerable<string> identitiesOf(IEvent @event, RebuildByIdentityRequest request)
        => request.IdentityAccess.Class == IdentityAccessClass.Tag
            ? (@event.Tags ?? []).Where(x => request.TagTypes.Contains(x.TagType))
                .Select(x => ParkedIdentityText.Format(x.Value)).Distinct()
            : [streamText(@event)];

    private static string streamText(IEvent @event)
        => @event.StreamId != Guid.Empty ? ParkedIdentityText.Format(@event.StreamId) : @event.StreamKey!;
}
