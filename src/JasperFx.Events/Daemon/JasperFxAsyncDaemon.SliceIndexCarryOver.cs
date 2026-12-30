using JasperFx.Core;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

// jasperfx#1571: a new version of a projection takes the slice index of the version before it along, at the start of its
// first rebuild by identity. Until that rebuild starts, the new index is marked as interrupted, so nothing takes a part of
// it for the whole. The old version may go on running. An event is covered once in each case:
//   - up to the ceiling with rows in the old index: those rows are copied, and a row can only be there once
//   - up to the ceiling without rows, because the old version is behind, skipped it or commits it later: the rebuild
//     groups it before it reads the index, like it does for a projection's own index
//   - above the ceiling: not copied. The new version writes those rows itself when it runs.
public partial class JasperFxAsyncDaemon<TOperations, TQuerySession, TProjection>
{
    private const int SliceIndexRowsPerCopy = 50_000;

    private static IReadOnlyList<(ShardName Shard, IHasIdentitySources Projection)> indexesReadBy(object source,
        ShardName shard)
        => source switch
        {
            IRebuiltWithItsMembers composite => composite.MembersRebuiltFromSliceIndex(shard)
                .Select(x => (x.Shard, x.Member)).ToArray(),
            IHasIdentitySources { IdentitySources.SliceIndex: true } indexed => [(shard, indexed)],
            _ => []
        };

    private static bool carriesOver(IHasIdentitySources projection)
        => ((IProjectionSource<TOperations, TQuerySession>)projection).Options.SliceIndex is
            { CarriesOverFromPreviousVersion: true };

    // Never started, or a copy that was interrupted
    private async Task<bool> canCarryOverAsync(ShardName shard, long? start, CancellationToken token)
        => start == null || (start == SliceIndexMarks.Interrupted &&
                             await Database.FetchEventRangeMarkAsync(SliceIndexMarks.CarryOverKeyFor(shard),
                                 shard.TenantId, token).ConfigureAwait(false) != null);

    private async Task<Dictionary<string, SliceIndexCarryOver>> carryOverSliceIndexesAsync(
        IReadOnlyList<(ShardName Shard, IHasIdentitySources Projection)> indexes, long ceiling, CancellationToken token)
    {
        var results = new Dictionary<string, SliceIndexCarryOver>();
        var copies = new List<(ShardName Shard, uint From, long Grouping)>();

        // All of them first: one member of a composite that can't be rebuilt from its index makes the others' copies
        // useless
        var useless = false;
        foreach (var (shard, projection) in indexes)
        {
            var start = await Database.FetchEventRangeMarkAsync(SliceIndexMarks.KeyFor(shard), shard.TenantId, token)
                .ConfigureAwait(false);

            if (!carriesOver(projection) || !await canCarryOverAsync(shard, start, token).ConfigureAwait(false) ||
                (shard.TenantId != null && projection.IdentitySources.AcrossTenants))
            {
                var own = await RebuildStrategyDecision.AgainstSliceIndexAsync(
                    new RebuildStrategyDecision(RebuildStrategy.ByIdentity, RebuildStrategy.ByIdentity, string.Empty),
                    projection, shard, Database, token).ConfigureAwait(false);
                useless |= own.FellBack;
                continue;
            }

            var (version, reason) =
                await findSliceIndexToCarryOverAsync(shard, projection, token).ConfigureAwait(false);
            if (version is { } from && projection.TryGetGroupingCode(out var hash, out _))
            {
                copies.Add((shard, from, hash));
            }
            else
            {
                results[shard.Identity] = SliceIndexCarryOver.Refused(reason);
                useless = true;
            }
        }

        if (useless) return results;

        foreach (var (shard, from, grouping) in copies)
        {
            results[shard.Identity] =
                await carryOverSliceIndexAsync(shard, from, grouping, ceiling, token).ConfigureAwait(false);
            if (!results[shard.Identity].Done) return results;
        }

        return results;
    }

    // The newest version before this one whose index is complete and from the same grouping
    private async Task<(uint? Version, string Reason)> findSliceIndexToCarryOverAsync(ShardName shard,
        IHasIdentitySources projection, CancellationToken token)
    {
        if (!Database.SupportsCopyingSliceIndex)
        {
            return (null, $"{Database.GetType().FullName} does not copy slice indexes.");
        }

        if (!projection.TryGetGroupingCode(out var hash, out var unseen))
        {
            return (null, $"nothing can tell whether the grouping is the same: {unseen}.");
        }

        // Two versions are never the same version, so the same hash says nothing then
        if (projection.GroupingMayReadVersion)
        {
            return (null,
                "the projection class reads its own version, or nothing can tell that it doesn't, so its grouping may differ between versions.");
        }

        var versions = (await Database.FetchProjectionPositionsAsync(shard.Name, token).ConfigureAwait(false))
            .Where(x => !x.Name.IsCopy && x.Name.Version < shard.Version && x.Name.TenantId == shard.TenantId)
            .Select(x => x.Name.Version).Distinct().OrderDescending().ToArray();
        if (versions.Length == 0) return (null, "no version before this one has run here.");

        string? newest = null;
        foreach (var version in versions)
        {
            var start = await Database
                .FetchEventRangeMarkAsync(SliceIndexMarks.KeyFor(shard.Name, version), shard.TenantId, token)
                .ConfigureAwait(false);
            var writtenBy = await Database
                .FetchEventRangeMarkAsync(SliceIndexMarks.GroupingKeyFor(shard.Name, version), shard.TenantId, token)
                .ConfigureAwait(false);

            if (start == 0 && writtenBy == hash) return (version, string.Empty);

            newest ??= start switch
            {
                null => $"version {version} has none.",
                SliceIndexMarks.Interrupted => $"version {version} ran without it for a while, so its index has a gap.",
                > 0 => $"the index of version {version} has no rows up to sequence {start}.",
                _ => $"the index of version {version} was written, or partly written, by another grouping."
            };
        }

        return (null, newest!);
    }

    private async Task<SliceIndexCarryOver> carryOverSliceIndexAsync(ShardName shard, uint from, long grouping,
        long ceiling, CancellationToken token)
    {
        var tenantId = shard.TenantId;
        var progressKey = SliceIndexMarks.CarryOverKeyFor(shard);
        var groupingKey = SliceIndexMarks.GroupingKeyFor(shard);

        var copied = await Database.FetchEventRangeMarkAsync(progressKey, tenantId, token).ConfigureAwait(false);
        if (copied == null || await Database.FetchEventRangeMarkAsync(groupingKey, tenantId, token)
                .ConfigureAwait(false) != grouping)
        {
            // In this order: whatever is interrupted, no row is trusted that this copy didn't write
            await Database.SetEventRangeMarkAsync(SliceIndexMarks.KeyFor(shard), tenantId, SliceIndexMarks.Interrupted,
                token).ConfigureAwait(false);
            await Database.SetEventRangeMarkAsync(progressKey, tenantId, null, token).ConfigureAwait(false);
            await Database.PruneSliceIndexAsync(new SliceIndexPruneRequest
            {
                ProjectionName = shard.Name,
                ProjectionVersion = shard.Version,
                TenantId = tenantId,
                DeleteThrough = long.MaxValue,
                OlderThan = DateTimeOffset.MaxValue
            }, token).ConfigureAwait(false);
            await Database.SetEventRangeMarkAsync(groupingKey, tenantId, grouping, token).ConfigureAwait(false);
            await Database.SetEventRangeMarkAsync(progressKey, tenantId, 0, token).ConfigureAwait(false);
            copied = 0;
        }

        Logger.LogInformation(
            "Copying the slice index of version {From} to {Shard}, from sequence {Copied} to {Ceiling}", from,
            shard.Identity, copied, ceiling);

        while (copied < ceiling)
        {
            token.ThrowIfCancellationRequested();

            var through = await Database.CopySliceIndexAsync(new SliceIndexCopyRequest
            {
                ProjectionName = shard.Name,
                FromVersion = from,
                ToVersion = shard.Version,
                TenantId = tenantId,
                Grouping = grouping,
                AfterSequence = copied.Value,
                Ceiling = ceiling,
                Limit = SliceIndexRowsPerCopy
            }, token).ConfigureAwait(false);

            if (through == null)
            {
                return SliceIndexCarryOver.Refused($"the grouping of version {from} changed during the copy.");
            }

            if (through <= copied)
            {
                throw new InvalidOperationException(
                    $"{Database.GetType().FullName} copied the slice index of '{shard.Identity}' through sequence {through}, which is not beyond {copied}.");
            }

            copied = through;
            await Database.SetEventRangeMarkAsync(progressKey, tenantId, copied, token).ConfigureAwait(false);
        }

        // Rows it dropped during the copy would be grouped again, and a custom grouping may answer differently today
        var start = await Database
            .FetchEventRangeMarkAsync(SliceIndexMarks.KeyFor(shard.Name, from), tenantId, token).ConfigureAwait(false);
        return start == 0
            ? SliceIndexCarryOver.Complete
            : SliceIndexCarryOver.Refused($"the index of version {from} did not stay complete during the copy.");
    }

    // Before a teardown that removes the rows
    private async Task forgetCarriedOverAsync(object source, IReadOnlyList<SubscriptionAgent> agents,
        CancellationToken token)
    {
        foreach (var (shard, projection) in agents.SelectMany(x => indexesReadBy(source, x.Name)))
        {
            if (!carriesOver(projection)) continue;

            await Database.SetEventRangeMarkAsync(SliceIndexMarks.CarryOverKeyFor(shard), shard.TenantId, null, token)
                .ConfigureAwait(false);
        }
    }
}
