using JasperFx.Core;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

// jasperfx#1571: the rows of a slice index for the events from before it was turned on. The projection goes on writing the
// rows of new events meanwhile. The two never write for the same event: this one stops at the sequence where the
// projection began to record.
public partial class JasperFxAsyncDaemon<TOperations, TQuerySession, TProjection>
{
    public async Task<long> FillSliceIndexAsync(string projectionName, string? tenantId, CancellationToken token)
    {
        if (!_store.SupportsRebuildByIdentityFor(IdentityAccessClass.SliceIndex))
        {
            throw new NotSupportedException(
                $"The event store {_store.GetType().FullName} does not rebuild projections from a slice index.");
        }

        var source = findProjectionForRebuild(projectionName);
        await assertReleasedAsync(source, token).ConfigureAwait(false);

        // Not next to a rebuild, which writes the index itself or reads it
        using var claim = claimRebuild(source.Name, tenantId);
        await Database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        var tenants = await tenantsWithAnIndexAsync(source, tenantId, token).ConfigureAwait(false);
        var filled = 0L;
        var found = false;
        SliceIndexFillRefusedException? notStarted = null;
        foreach (var shard in source.Shards())
        {
            foreach (var tenant in tenants)
            {
                var own = shard with { Name = tenant == null ? shard.Name : shard.Name.ForTenant(tenant) };
                if (await findUnfinishedRebuildAsync(own, token).ConfigureAwait(false) != null)
                {
                    throw new SliceIndexFillRefusedException(projectionName,
                        $"the rebuild by identity of '{own.Name.Identity}' isn't finished, and it reads the index.");
                }

                foreach (var (name, projection) in indexedProjectionsOf(source, own.Name))
                {
                    try
                    {
                        filled += await fillSliceIndexAsync(own, name, projection, token).ConfigureAwait(false);
                        found = true;
                    }
                    // Under tenant-partitioned events the store-global shard may never have run
                    catch (SliceIndexNotStartedException e) when (tenants.Count > 1)
                    {
                        notStarted = e;
                    }
                }
            }
        }

        if (!found)
        {
            throw notStarted ?? new SliceIndexFillRefusedException(projectionName,
                $"it has none. Turn it on with {nameof(AsyncOptions.UseSliceIndex)}({nameof(SliceIndexRetention)}.{nameof(SliceIndexRetention.Full)}).");
        }

        return filled;
    }

    public async Task<IReadOnlyList<SliceIndexStatus>> ReadSliceIndexStatusAsync(string projectionName,
        string? tenantId, CancellationToken token)
    {
        var source = findProjectionForRebuild(projectionName);
        if (!_store.SupportsIdentityEventSource(IdentityEventSource.SliceIndex)) return [];

        await Database.EnsureStorageExistsAsync(typeof(IEvent), token).ConfigureAwait(false);

        var statuses = new List<SliceIndexStatus>();
        var tenants = await tenantsWithAnIndexAsync(source, tenantId, token).ConfigureAwait(false);
        foreach (var shard in source.Shards())
        {
            foreach (var tenant in tenants)
            {
                var parent = tenant == null ? shard.Name : shard.Name.ForTenant(tenant);
                foreach (var (name, projection) in indexedProjectionsOf(source, parent))
                {
                    statuses.Add(await readSliceIndexStatusAsync(name, projection, token).ConfigureAwait(false));
                }
            }
        }

        // Under tenant-partitioned events the store-global shard may never have run
        return tenants.Count > 1 && statuses.Any(x => x.Shard.TenantId != null)
            ? statuses.Where(x => x.Shard.TenantId != null || x.State != SliceIndexState.NotStarted).ToList()
            : statuses;
    }

    private async Task<SliceIndexStatus> readSliceIndexStatusAsync(ShardName name,
        ICompositeMember<TOperations, TQuerySession> projection, CancellationToken token)
    {
        var retention = ((IProjectionSource<TOperations, TQuerySession>)projection).Options.SliceIndex!.Retention;
        var start = await Database.FetchEventRangeMarkAsync(SliceIndexMarks.KeyFor(name), name.TenantId, token)
            .ConfigureAwait(false);
        var options = ((IProjectionSource<TOperations, TQuerySession>)projection).Options.SliceIndex!;
        if (await canCarryOverAsync(name, start, token).ConfigureAwait(false))
        {
            return new SliceIndexStatus(name, SliceIndexState.NotStarted, null, retention)
            {
                CarriesOver = options.CarriesOverFromPreviousVersion,
                PreviousVersion = (await findSliceIndexToCarryOverAsync(name, (IHasIdentitySources)projection, token)
                    .ConfigureAwait(false)).Version
            };
        }

        if (start == SliceIndexMarks.Interrupted)
        {
            return new SliceIndexStatus(name, SliceIndexState.Interrupted, null, retention);
        }

        var writtenBy = await Database
            .FetchEventRangeMarkAsync(SliceIndexMarks.GroupingKeyFor(name), name.TenantId, token)
            .ConfigureAwait(false);
        if (!((IHasIdentitySources)projection).TryGetGroupingCode(out var hash, out _) || writtenBy != hash)
        {
            return new SliceIndexStatus(name, SliceIndexState.OtherGrouping, null, retention);
        }

        return start > 0
            ? new SliceIndexStatus(name, SliceIndexState.Partial, start, retention)
            : new SliceIndexStatus(name, SliceIndexState.Complete, null, retention);
    }

    private async Task<IReadOnlyList<string?>> tenantsWithAnIndexAsync(
        IProjectionSource<TOperations, TQuerySession> source, string? tenantId, CancellationToken token)
    {
        var tenants = new List<string?> { tenantId };
        if (tenantId == null && _tenantHighWater != null && Database is ICrossTenantRebuildSource crossTenantSource)
        {
            tenants.AddRange(await crossTenantSource.FindRebuildTenantsAsync(source.Name, token).ConfigureAwait(false));
        }

        return tenants;
    }

    private static IEnumerable<(ShardName Name, ICompositeMember<TOperations, TQuerySession> Projection)>
        indexedProjectionsOf(IProjectionSource<TOperations, TQuerySession> source, ShardName shard)
    {
        if (source is CompositeProjection<TOperations, TQuerySession> composite)
        {
            foreach (var (name, member) in composite.ConstituentMembers(shard))
            {
                if (member is ICompositeMember<TOperations, TQuerySession> indexed and
                    IHasIdentitySources { IdentitySources.SliceIndex: true })
                {
                    yield return (name, indexed);
                }
            }
        }
        else if (source is ICompositeMember<TOperations, TQuerySession> indexed and
                 IHasIdentitySources { IdentitySources.SliceIndex: true })
        {
            yield return (shard, indexed);
        }
    }

    private async Task<long> fillSliceIndexAsync(AsyncShard<TOperations, TQuerySession> running, ShardName name,
        ICompositeMember<TOperations, TQuerySession> projection, CancellationToken token)
    {
        var options = ((IProjectionSource<TOperations, TQuerySession>)projection).Options;
        var grouped = (IHasIdentitySources)projection;

        if (options.SliceIndex is not { Retention.IsFull: true })
        {
            throw refused(
                $"it only keeps rows for {options.SliceIndex?.Retention}, so those of old events would be deleted again. Use {nameof(AsyncOptions.UseSliceIndex)}({nameof(SliceIndexRetention)}.{nameof(SliceIndexRetention.Full)}).");
        }

        if (projection.GroupsByItself)
        {
            throw refused(
                "the projection has a custom grouping, which could give another answer today than it gave when the events were applied. Rebuild it by sequence.");
        }

        if (name.TenantId != null && grouped.IdentitySources.AcrossTenants)
        {
            throw refused("the projection groups across tenants, so one tenant's rows can't be told apart.");
        }

        if (!grouped.TryGetGroupingCode(out var hash, out var unseen))
        {
            throw refused($"nothing can tell whether its grouping stays the same: {unseen}.");
        }

        var start = await Database.FetchEventRangeMarkAsync(SliceIndexMarks.KeyFor(name), name.TenantId, token)
            .ConfigureAwait(false);
        if (start == 0) return 0;

        if (start is null or SliceIndexMarks.Interrupted)
        {
            throw new SliceIndexNotStartedException(name.Name,
                "the projection isn't recording yet. Start it with the index turned on, and fill it then.");
        }

        var written = false;
        await assertSameGroupingAsync().ConfigureAwait(false);

        // Only to describe the shard to the batches. It is never started.
        await using var agent = buildAgentForShard(running);

        Logger.LogInformation(
            "Filling the slice index of {Shard} for the events up to sequence {Start}, where recording began",
            name.Identity, start);

        var filled = await projection.BuildRebuild(_store, Database, Logger).FillSliceIndexAsync(agent, name,
            running.Filters, start.Value, _store.ErrorHandlingOptions(ShardExecutionMode.Rebuild), async () =>
            {
                await assertSameGroupingAsync().ConfigureAwait(false);
                written = true;
            }, token).ConfigureAwait(false);

        // Another node may have run the projection without the index, rebuilt it, or changed its grouping meanwhile
        await assertSameGroupingAsync().ConfigureAwait(false);
        var now = await Database.FetchEventRangeMarkAsync(SliceIndexMarks.KeyFor(name), name.TenantId, token)
            .ConfigureAwait(false);
        if (now != start)
        {
            throw refused("the projection's index was started again or interrupted while it was being filled. Try again.");
        }

        await Database.SetEventRangeMarkAsync(SliceIndexMarks.KeyFor(name), name.TenantId, 0, token)
            .ConfigureAwait(false);

        Logger.LogInformation(
            "The slice index of {Shard} is complete from the first event: {Count} old events got their rows",
            name.Identity, filled);
        return filled;

        async Task assertSameGroupingAsync()
        {
            var writtenBy = await Database
                .FetchEventRangeMarkAsync(SliceIndexMarks.GroupingKeyFor(name), name.TenantId, token)
                .ConfigureAwait(false);
            if (writtenBy != hash)
            {
                // The other grouping may have started over while a page of this one was on its way, and would take
                // these rows for its own
                if (written)
                {
                    await Database
                        .SetEventRangeMarkAsync(SliceIndexMarks.GroupingKeyFor(name), name.TenantId, 0, token)
                        .ConfigureAwait(false);
                }

                throw refused(
                    "its rows were written, or partly written, by another grouping. A rebuild by sequence writes all of them again.");
            }
        }

        SliceIndexFillRefusedException refused(string reason) => new(name.Name, reason);
    }

    private sealed class SliceIndexNotStartedException(string projectionName, string reason)
        : SliceIndexFillRefusedException(projectionName, reason);
}
