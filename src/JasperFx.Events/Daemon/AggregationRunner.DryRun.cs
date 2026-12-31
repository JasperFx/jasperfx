using JasperFx.Events.Aggregation;
using JasperFx.Events.Grouping;
using Microsoft.Extensions.Logging;
using JasperFx.Events.Projections;

namespace JasperFx.Events.Daemon;

// jasperfx#1573: run a member of a composite over a page of events the way its rebuild by identity will, and throw the
// result away. What it is after are reads that the member's declarations don't mention.
public partial class AggregationRunner<TDoc, TId, TOperations, TQuerySession>
{
    internal async Task<IReadOnlyList<IEvent>> DryRunAsync(IReadOnlyList<IEvent> events, long ceiling,
        ISubscriptionAgent agent, CancellationToken cancellation)
    {
        var member = CompositeMember!;
        var range = new EventRange(member.Shard, 0, ceiling, agent)
        {
            Events = events.ToList(), WritesProgression = false, ReadGuard = member.NewView().AssertFinished
        };

        // Only for its sessions. It is never executed.
        await using var batch = await _store.StartProjectionBatchAsync(range, _database, ShardExecutionMode.Rebuild,
            Projection.Options, cancellation).ConfigureAwait(false);

        var outputs = new List<IEvent>();
        try
        {
            await range.SliceAsync(identityProjection!.BuildSlicer(
                batch.SessionForTenant(member.Shard.TenantId ?? StorageConstants.DefaultTenantId))).ConfigureAwait(false);

            foreach (var group in range.Groups.OfType<SliceGroup<TDoc, TId>>())
            {
                var operations = batch.SessionForTenant(group.TenantId);
                var storage = await operations.FetchProjectionStorageAsync<TDoc, TId>(group.TenantId, cancellation)
                    .ConfigureAwait(false);

                group.Operations = operations;
                group.RebuildView = member.NewView();
                await Projection.EnrichEventsAsync(group, operations, cancellation).ConfigureAwait(false);

                foreach (var slice in group.Slices)
                {
                    if (await tryFoldAsync(slice, operations, storage, cancellation).ConfigureAwait(false) is { } output)
                    {
                        outputs.Add(output);
                    }
                }
            }
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested)
        {
            // A read that was stopped is thrown below. Anything else says nothing about the reads: the documents are
            // still those of the old code, and the page starts in the middle of the history.
            _logger.LogDebug(e, "The dry run of {Shard} stopped early, which the rebuild ignores", member.Shard.Identity);
        }

        member.RefusedReads.ThrowIfAny();
        return outputs;
    }

    private async Task<IEvent?> tryFoldAsync(EventSlice<TDoc, TId> slice, TOperations operations,
        IProjectionStorage<TDoc, TId> storage, CancellationToken cancellation)
    {
        try
        {
            var result = await foldSliceAsync(slice, null, false, operations, storage, cancellation)
                .ConfigureAwait(false);

            return result.Action switch
            {
                ActionType.Delete or ActionType.HardDelete =>
                    new ProjectionDeleted<TDoc, TId>(slice.Id, slice.TenantId).ToEvent(),
                ActionType.Nothing => null,
                _ when result.Snapshot == null => null,
                _ => new Updated<TDoc>(slice.TenantId, result.Snapshot, ActionType.Store).ToEvent()
            };
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested)
        {
            _logger.LogDebug(e, "The dry run of {Shard} could not fold {Identity}, which the rebuild ignores",
                CompositeMember!.Shard.Identity, slice.Id);
            return null;
        }
    }
}
