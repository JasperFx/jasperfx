using System.Diagnostics;
using JasperFx.Events.Daemon;

namespace JasperFx.Events.Projections.Composite;

public record ExecutionStage(ISubscriptionExecution[] Executions)
{
    public Task ExecuteDownstreamAsync(EventRange range) => ExecuteDownstreamAsync(range, null);

    /// <summary>
    /// jasperfx#684: run this stage over the range, skipping each kept member up to the position it kept. A member kept
    /// through the whole range does nothing, not even record progress, so its row stays where it was. A member kept
    /// through part of it gets only the events after its position, with its floor set to that position.
    /// </summary>
    /// <param name="range">The composite's range</param>
    /// <param name="keptThrough">The position each kept member skips to. Null or empty when no member is kept.</param>
    public async Task ExecuteDownstreamAsync(EventRange range, IReadOnlyDictionary<ISubscriptionExecution, long>? keptThrough)
    {
        // Let's get some parallelization!!!
        var tasks = Executions.Select(execution =>
        {
            return Task.Run(async () =>
            {
                var keptTo = keptThrough != null && keptThrough.TryGetValue(execution, out var position) ? position : 0;
                if (keptTo >= range.SequenceCeiling)
                {
                    return (execution, recorded: (EventRange?)null);
                }

                var cloned = keptTo > range.SequenceFloor
                    ? new EventRange(execution.ShardName, keptTo, range.SequenceCeiling, range.Agent)
                    {
                        Events = range.Events?.Where(x => x.Sequence > keptTo).ToList()!,
                        BatchBehavior = range.BatchBehavior,
                        ActiveBatch = range.ActiveBatch,
                        Upstream = range.Upstream
                    }
                    : range.CloneForExecutionLeaf(execution.ShardName);
                cloned.BatchBehavior = BatchBehavior.Composite;

                // What the member failed on in an earlier attempt at this range, when failing events are skipped
                if (range.CompositeBuild != null && cloned.Events != null)
                {
                    cloned.Events = range.CompositeBuild.EventsFor(execution.ShardName, cloned.Events);
                }

                // marten#6544
                cloned.TellsOfBriefDocuments = range.CompositeBuild?.TakesDeletionsOf(execution.ShardName) ?? false;
                cloned.BriefDeletions = range.BriefDeletions.Where(x =>
                    x.Position > keptTo && range.CompositeBuild?.Skips(execution.ShardName, x.Event) != true).ToArray();

                // #4751 guard: a composite member MUST record its progress and accumulate its read-model
                // writes into the SAME ProjectionBatch as the parent composite, so that the member's
                // progression and its writes commit atomically together with the composite shard's own
                // progression in the single batch.ExecuteAsync(). If a future change ever gave a member its
                // own batch, the composite shard's progression could advance ahead of the member read
                // models — which is exactly the premature "non-stale" hazard behind #4751. This is an
                // invariant assertion, not a behavior change: CloneForExecutionLeaf already shares the
                // parent's ActiveBatch instance.
                if (!ReferenceEquals(cloned.ActiveBatch, range.ActiveBatch))
                {
                    throw new InvalidOperationException(
                        $"Composite member '{execution.ShardName.Identity}' is not writing into the shared composite batch; " +
                        "its progression could commit ahead of its read-model writes (#4751).");
                }

                // Need to record the individual progress even though it's locked together
                await cloned.ActiveBatch!.RecordProgress(cloned);

                await execution.ProcessRangeAsync(cloned);

                return (execution, recorded: (EventRange?)cloned);
            });
        }).ToArray();

        var results = await Task.WhenAll(tasks);

        // Propagate aggregate cache data to downstream aggregations.
        // This must happen sequentially after Task.WhenAll to avoid
        // a race condition on the shared Upstream list (GH-4151).
        foreach (var (execution, recorded) in results)
        {
            if (recorded != null) range.Upstream.Add(execution);
        }

        // This propagates changes from upstream to downstream stages
        var updates = new List<IEvent>();
        var brief = new List<BriefDeletion>();
        var deletions = new List<(IEvent Event, long Position)>();
        foreach (var (execution, recorded) in results)
        {
            if (recorded == null) continue;

            // marten#6552: deleted and made again within the page
            var cameBack = recorded.CameBack.Count == 0
                ? null
                : recorded.CameBack.ToDictionary(x => (x.TenantId, x.Identity));

            var actions = recorded.AllRecordedActions();
            for (var i = 0; i < actions.Count; i++)
            {
                var identity = recorded.RecordedIdentities[i];
                var @event = range.CompositeBuild?.ForLaterStages(execution.ShardName, actions[i], identity) ??
                             actions[i].ToEvent();

                if (actions[i] is ProjectionDeleted &&
                    recorded.DeletedAt.TryGetValue((@event.TenantId, identity), out var position))
                {
                    deletions.Add((@event, position));
                }
                else if (actions[i] is IUpdatedEntity && cameBack != null &&
                         cameBack.TryGetValue((@event.TenantId, identity), out var back))
                {
                    // The deletion where its event stands, and the update with the final state right behind that event. One
                    // that was never stored is handed on as a brief document's (marten#6544): only what has something to lose
                    // hears of it.
                    var deletion = range.CompositeBuild?.ForLaterStages(execution.ShardName, back.Deletion, identity) ??
                                   back.Deletion.ToEvent();
                    if (back.Stored) deletions.Add((deletion, back.Position));
                    else brief.Add(new BriefDeletion(deletion, back.Position, back.Document));

                    deletions.Add((@event, back.Position + 1));
                }
                else
                {
                    updates.Add(@event);
                }
            }
        }

        foreach (var (execution, recorded) in results)
        {
            if (recorded == null) continue;

            brief.AddRange(recorded.BriefDocuments.Select(x => new BriefDeletion(
                range.CompositeBuild?.ForLaterStages(execution.ShardName, x.Deletion, x.Identity) ??
                x.Deletion.ToEvent(), x.Position, x.Document)));
        }

        range.Events.InsertRange(0, updates);

        // marten#6550: an update carries the final state of its document and goes first. A deletion takes effect where
        // its event stands, or what came before it would make the later documents again.
        if (deletions.Count > 0)
        {
            var places = range.DeletionPlaces.ToDictionary();
            foreach (var (@event, position) in deletions) places[@event.Id] = position;
            range.DeletionPlaces = places;
            EventRange.Place(range.Events, deletions);
        }

        if (brief.Count > 0) range.BriefDeletions = [.. range.BriefDeletions, .. brief];
    }
}