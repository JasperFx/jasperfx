using JasperFx.Events.Aggregation;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;

namespace JasperFx.Events.Daemon;

// jasperfx#1573: this projection's part in rebuilding one document of a composite's member, inside the batch (F, C] that
// the composite is building anyway.
//
// For the member that was asked it is one identity. For a member of a later stage it is every identity that a rebuilt
// document goes to, by its own grouping. Each of them is folded from nothing up to C: its stored events up to F, its
// events of this batch, and the document it takes from the earlier stage, put where a rebuild of the whole composite by
// identity would put it. The folding is the one that rebuild does.
//
// An identity that the old document went to and the new one doesn't is the one case that can't be done: some other
// document may go there, and only the grouping the other way round could say which.
//
// The identities are taken out of the batch's own slices, so nothing is applied twice, and the batch moves the
// composite's progress as always, so nothing is lost.
public partial class AggregationRunner<TDoc, TId, TOperations, TQuerySession>
{
    private sealed record IdentityToRepair(string TenantId, TId Id, RepairedDocument? From);

    private async Task repairDocumentsAsync(CompositeRepair repair, EventRange range,
        IProjectionBatch<TOperations, TQuerySession> batch, ShardExecutionMode applyMode,
        CancellationToken cancellation)
    {
        try
        {
            var identities = repair.IsFor(range.ShardName)
                ?
                [
                    new IdentityToRepair(repair.Request.TenantId,
                        IdentityRebuildGuard.CoerceIdentity<TId>(Projection.Name, repair.Request.Identity), null)
                ]
                : await identitiesTakingAsync(repair.DocumentsFor(range.ShardName), batch).ConfigureAwait(false);

            foreach (var tenant in identities.GroupBy(x => x.TenantId))
            {
                await repairTenantAsync(repair, range, batch, tenant.Key, tenant.ToArray(), applyMode, cancellation)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested)
        {
            // Not this projection's failure to handle: its writes are in the batch that all members share
            throw new CompositeRepairException(e);
        }
    }

    // Where the new documents go, as long as that is everywhere the old ones went
    private async Task<IReadOnlyList<IdentityToRepair>> identitiesTakingAsync(
        IReadOnlyList<RepairedDocument> documents, IProjectionBatch<TOperations, TQuerySession> batch)
    {
        var member = ((ICompositeMember<TOperations, TQuerySession>)identityProjection!).BuildRebuild(_store, _database,
            _logger);
        var identities = new Dictionary<(string TenantId, string Identity), RepairedDocument>();

        foreach (var tenant in documents.GroupBy(x => x.TenantId))
        {
            var session = batch.SessionForTenant(tenant.Key);
            var changed = tenant.ToArray();

            var now = changed.Where(x => x.After != null).ToDictionary(x => x.Output!);
            foreach (var input in await member.GroupOutputsAsync(session,
                         now.Values.Select(x => (x.Output!, x.After!)).ToArray()).ConfigureAwait(false))
            {
                var key = (input.TenantId, input.Identity);
                var from = now[input.Output];
                if (identities.TryGetValue(key, out var other) && !ReferenceEquals(other, from))
                {
                    throw hasSeveral(input.Identity, $"'{other.Identity}' and '{from.Identity}'");
                }

                identities[key] = from;
            }

            // Their position and whether they are deleted don't matter for the grouping
            var before = changed.Where(x => x.Before != null)
                .Select(x => (new RebuildOutput(x.Member, x.TenantId, x.Identity, 0, false), x.Before!)).ToArray();
            foreach (var input in await member.GroupOutputsAsync(session, before).ConfigureAwait(false))
            {
                if (identities.ContainsKey((input.TenantId, input.Identity))) continue;

                throw new InvalidOperationException(
                    $"'{input.Identity}' of projection '{Projection.Name}' was made from '{input.Output.Identity}' of '{input.Output.Member.Name}', and after the rebuild that no longer goes there. Whether another document does can't be found. Rebuild the composite instead.");
            }
        }

        return identities.Select(x =>
            new IdentityToRepair(x.Key.TenantId, ParkedIdentityText.Parse<TId>(x.Key.Identity), x.Value)).ToArray();
    }

    private InvalidOperationException hasSeveral(string identity, string documents)
        => new(
            $"'{identity}' of projection '{Projection.Name}' takes several documents of an earlier stage ({documents}), but the projection says with {nameof(AsyncOptions.HasOneUpstreamDocument)} that each of its documents comes from one. Turn that off, and rebuild the composite instead.");

    private async Task repairTenantAsync(CompositeRepair repair, EventRange range,
        IProjectionBatch<TOperations, TQuerySession> batch, string tenantId, IdentityToRepair[] repairs,
        ShardExecutionMode applyMode, CancellationToken cancellation)
    {
        var operations = batch.SessionForTenant(tenantId);
        var storage = await operations.FetchProjectionStorageAsync<TDoc, TId>(tenantId, cancellation)
            .ConfigureAwait(false);
        var before = await storage.LoadManyAsync(repairs.Select(x => x.Id).ToArray(), cancellation)
            .ConfigureAwait(false);

        // Reads of documents that others of an earlier stage wrote in this batch go to their caches, as in every batch
        var group = new SliceGroup<TDoc, TId>(tenantId) { Operations = operations, Upstream = range.Upstream };
        var identities = new List<(IdentityToRepair Repair, PageIdentity Page)>();
        foreach (var x in repairs)
        {
            var identity = await identityToFoldAsync(repair, range, operations, x, cancellation).ConfigureAwait(false);
            identities.Add((x, identity));

            if (identity.AllCandidates.Count == 0) continue;

            identity.Slice = await sliceIdentityAsync(operations, tenantId, x.Id, identity.AllCandidates)
                .ConfigureAwait(false);
            if (identity.Slice != null) group.Slices.Fill(x.Id, identity.Slice);
        }

        await Projection.EnrichEventsAsync(group, operations, cancellation).ConfigureAwait(false);

        // All of them before the first write, so a failure leaves as little behind as possible
        foreach (var (_, identity) in identities)
        {
            if (identity.Slice == null)
            {
                // Nothing goes to it any more
                identity.Result = new RefoldResult(ActionType.Nothing, default, null, false);
                continue;
            }

            identity.Result = await foldSliceAsync(identity.Slice, null, false, operations, storage, cancellation)
                .ConfigureAwait(false);
            identity.Output = await outputOfAsync(range.ShardName, identity, identity.Result, operations, storage,
                cancellation).ConfigureAwait(false);
        }

        // What a failed attempt put into the cache goes with the attempt
        _lastBuild = [.. _lastBuild, (tenantId, repairs.Select(x => x.Id).ToArray())];

        foreach (var (x, identity) in identities)
        {
            foreach (var slices in range.Groups.OfType<SliceGroup<TDoc, TId>>().Where(g => g.TenantId == tenantId))
            {
                slices.Slices.Remove(x.Id);
            }

            before.TryGetValue(x.Id, out var old);
            var result = identity.Result!;
            var ofThisBatch = eventsOfThisBatch(range, x, identity);
            if (ofThisBatch.Count > 0 && applyMode == ShardExecutionMode.Continuous)
            {
                // They never ran their side effects, and no other batch will. The history before them did.
                await processPossibleSideEffects(batch, operations, new EventSlice<TDoc, TId>(x.Id, tenantId, ofThisBatch)
                {
                    Snapshot = identity.Slice!.Snapshot ?? old
                }).ConfigureAwait(false);
            }

            applyRefold(result, x.Id, tenantId, storage);
            if (repair.IsFor(range.ShardName)) repair.Action = result.Action;

            if (old == null && identity.Output == null) continue;

            repair.Add(new RepairedDocument(range.ShardName, tenantId, identity.Ticket.Identity,
                old == null ? null : new Updated<TDoc>(tenantId, old, ActionType.Store).ToEvent(), identity.Output,
                identity.Output switch
                {
                    null => null,
                    { Deleted: true } => new ProjectionDeleted<TDoc, TId>(x.Id, tenantId).ToEvent(),
                    _ => new Updated<TDoc>(tenantId, result.Snapshot!, ActionType.Store).ToEvent()
                }, ofThisBatch.Count > 0));
        }
    }

    // As the slice has them, that is enriched and fanned out
    private static List<IEvent> eventsOfThisBatch(EventRange range, IdentityToRepair repair, PageIdentity identity)
        => identity.Slice == null
            ? []
            : identity.Slice.Events()
                .Where(x => x.Sequence > range.SequenceFloor ||
                            repair.From is { ChangedInThisBatch: true } && UpstreamTypes.Is(x.EventType))
                .ToList();

    private async Task<PageIdentity> identityToFoldAsync(CompositeRepair repair, EventRange range, TOperations operations,
        IdentityToRepair identity, CancellationToken cancellation)
    {
        var text = ParkedIdentityText.Format(identity.Id);
        var events = await storedEventsAsync(repair, range, operations, identity, cancellation).ConfigureAwait(false);

        // This batch's events from its own grouping: a slice index has no committed rows for them yet
        var ofThisBatch = new HashSet<long>();
        foreach (var slices in range.Groups.OfType<SliceGroup<TDoc, TId>>().Where(x => x.TenantId == identity.TenantId))
        {
            if (!slices.Slices.TryFind(identity.Id, out var slice)) continue;

            foreach (var @event in slice.Events())
            {
                // The rebuilt document isn't among them, because its own update was taken out of the batch
                if (UpstreamTypes.Is(@event.EventType))
                {
                    throw hasSeveral(text, $"'{repair.Request.Identity}' and another one that changed in the same batch");
                }

                ofThisBatch.Add(@event.Sequence);
            }
        }

        events.AddRange(range.Events.Where(x => x.Sequence > 0 && ofThisBatch.Contains(x.Sequence)));

        // The attempts and the place in a queue are those of a rebuild of all documents
        var page = new PageIdentity(new RebuildIdentityTicket(identity.TenantId, text, 0), identity.Id, events)
        {
            Inputs = identity.From == null ? [] : [new RebuildInput(identity.TenantId, text, identity.From.Output!)]
        };

        if (identity.From != null)
        {
            page.AllCandidates = withInputs(events, [(identity.From.Output!.Position, identity.From.After!)]);
        }

        return page;
    }

    private async Task<List<IEvent>> storedEventsAsync(CompositeRepair repair, EventRange range, TOperations operations,
        IdentityToRepair identity, CancellationToken cancellation)
    {
        var events = new List<IEvent>();

        // No plan for a projection that is only given documents of earlier stages
        if (((ICompositeMember)identityProjection!).SourcesInComposite.Plan is not { } plan) return events;

        var after = 0L;
        while (after < range.SequenceFloor)
        {
            var chunk = await identityProjection.ReadIdentityChunkAsync(_store, _database, operations,
                identity.TenantId, identity.Id, after, range.SequenceFloor, Math.Max(Projection.Options.BatchSize, 1),
                false, false, cancellation, plan, repair.Filter).ConfigureAwait(false);

            events.AddRange(chunk.Stored);
            if (!chunk.More) break;

            after = chunk.NextAfter;
        }

        return events;
    }
}
