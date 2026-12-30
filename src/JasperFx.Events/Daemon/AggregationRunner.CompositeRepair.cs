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
    private sealed record IdentityToRepair(
        string TenantId,
        TId Id,
        RepairedDocument? From,
        IReadOnlyList<ToldOutput> Told);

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
                        IdentityRebuildGuard.CoerceIdentity<TId>(Projection.Name, repair.Request.Identity), null, [])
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
        var identities = new Dictionary<(string TenantId, string Identity), (RepairedDocument From, HashSet<ToldOutput> Told)>();

        foreach (var tenant in documents.GroupBy(x => x.TenantId))
        {
            var session = batch.SessionForTenant(tenant.Key);
            var changed = tenant.ToArray();

            // The deletion of a document that exists again may go to another one than the document
            var now = changed.SelectMany(x => x.Told.Select(told => (From: x, Told: told)))
                .ToDictionary(x => x.Told.Output);
            foreach (var input in await member.GroupOutputsAsync(session,
                         now.Values.Select(x => (x.Told.Output, x.Told.Event)).ToArray()).ConfigureAwait(false))
            {
                var key = (input.TenantId, input.Identity);
                var (from, told) = now[input.Output];
                if (!identities.TryGetValue(key, out var known)) identities[key] = known = (from, []);
                if (!ReferenceEquals(known.From, from))
                {
                    throw hasSeveral(input.Identity, $"'{known.From.Identity}' and '{from.Identity}'");
                }

                known.Told.Add(told);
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

        return identities.Select(x => new IdentityToRepair(x.Key.TenantId, ParkedIdentityText.Parse<TId>(x.Key.Identity),
            x.Value.From, x.Value.From.Told.Where(x.Value.Told.Contains).ToArray())).ToArray();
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
            identities.Add((x, await identityToFoldAsync(repair, range, operations, x, cancellation)
                .ConfigureAwait(false)));
        }

        await sliceAndEnrichAsync(identities.Select(x => x.Page), group, operations, cancellation)
            .ConfigureAwait(false);

        // All of them before the first write, so a failure leaves as little behind as possible
        foreach (var (_, identity) in identities)
        {
            if (identity.Slice == null)
            {
                // Nothing goes to it any more
                identity.Result = new RefoldResult(ActionType.Nothing, default, null, false);
                continue;
            }

            // marten#6544: a deletion alone doesn't make a document that isn't there, here as in every batch
            if (deletionsOnly(identity) && !before.ContainsKey(identity.Id))
            {
                identity.Result = new RefoldResult(ActionType.Nothing, default, null, false);
                continue;
            }

            identity.Result = withStoredVersion(await foldSliceAsync(identity.Slice, null, false, operations, storage,
                cancellation).ConfigureAwait(false));
        }

        var copies = repair.FindsDeletions
            ? await foldCopiesAsync(repair, range, operations, storage, identities, cancellation).ConfigureAwait(false)
            : [];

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
            var ofThisBatch = old == null && deletionsOnly(identity) ? [] : eventsOfThisBatch(range, x, identity);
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

            var told = toldOf(repair, range.ShardName, identity, copies);
            if (old == null && told.Count == 0) continue;

            repair.Add(new RepairedDocument(range.ShardName, tenantId, identity.Ticket.Identity,
                old == null ? null : new Updated<TDoc>(tenantId, old, ActionType.Store).ToEvent(), told,
                ofThisBatch.Count > 0));
        }
    }

    private static bool deletionsOnly(PageIdentity identity)
        => identity.Candidates.Count == 0 && identity.Inputs.Count > 0 && identity.Inputs.All(x => x.Output.Deleted);

    private async Task sliceAndEnrichAsync(IEnumerable<PageIdentity> identities, SliceGroup<TDoc, TId> group,
        TOperations operations, CancellationToken cancellation)
    {
        foreach (var identity in identities)
        {
            if (identity.AllCandidates.Count == 0) continue;

            identity.Slice = await sliceIdentityAsync(operations, identity, identity.AllCandidates)
                .ConfigureAwait(false);
            if (identity.Slice != null) group.Slices.Fill(identity.Id, identity.Slice);
        }

        await Projection.EnrichEventsAsync(group, operations, cancellation).ConfigureAwait(false);
    }

    // Where each document came to be and went last. Over events and earlier documents that nobody else has, because a
    // fold may take over what they carry, and the documents of this batch are not written yet.
    private async Task<Dictionary<PageIdentity,
        JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession>.DocumentLife>> foldCopiesAsync(
        CompositeRepair repair, EventRange range, TOperations operations, IProjectionStorage<TDoc, TId> storage,
        IReadOnlyList<(IdentityToRepair Repair, PageIdentity Page)> identities, CancellationToken cancellation)
    {
        var group = new SliceGroup<TDoc, TId>(storage.TenantId) { Operations = operations, Upstream = range.Upstream };
        var ofThisBatch = await readBatchAgainAsync(repair, range, storage.TenantId,
            identities.SelectMany(x => x.Page.Candidates).Select(x => x.Sequence).Where(x => x > range.SequenceFloor)
                .ToHashSet(), cancellation).ConfigureAwait(false);

        var copies = new List<(PageIdentity Page, PageIdentity Copy)>();
        foreach (var (x, page) in identities)
        {
            if (page.Slice == null) continue;

            var events = await storedEventsAsync(repair, range, operations, x, cancellation).ConfigureAwait(false);
            events.AddRange(page.Candidates.Where(e => e.Sequence > range.SequenceFloor)
                .Select(e => ofThisBatch[e.Sequence]));

            var copy = new PageIdentity(page.Ticket, page.Id, events) { Inputs = page.Inputs };
            copy.AddInputs(x.Told.Select(told => (told.Output.Position, told.Copy ?? throw new InvalidOperationException(
                $"'{told.Output.Identity}' of projection '{told.Output.Member.Name}' came out differently when its events were folded a second time, so nothing can say when it was deleted. Rebuild the composite instead.")))
                .ToArray());
            copies.Add((page, copy));
        }

        await sliceAndEnrichAsync(copies.Select(x => x.Copy), group, operations, cancellation).ConfigureAwait(false);

        var lives = new Dictionary<PageIdentity,
            JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession>.DocumentLife>();
        foreach (var (page, copy) in copies)
        {
            copy.Slice?.FastForwardForCompacting();
            if (copy.Slice == null || copy.Slice.Events().Count != page.Slice!.Events().Count)
            {
                throw new InvalidOperationException(
                    $"'{copy.Ticket.Identity}' of projection '{Projection.Name}' got other events when they were grouped a second time, so nothing can say when it was deleted. Rebuild the composite instead.");
            }

            var life = await identityProjection!.FindLifeAsync(operations, copy.Id, storage, copy.Slice.Snapshot,
                positionsOf(copy).Min(), withPositions(copy), repair.DeletionsOfItsDocuments(range.ShardName),
                cancellation).ConfigureAwait(false);
            lives[page] = life with { Document = withMetadata(life.Document, copy, storage) };
        }

        return lives;
    }

    // The next stage may group by any member of the document. A fold doesn't set its identity, its version or what the
    // projection takes from the metadata of the events.
    private TDoc? withMetadata(TDoc? document, PageIdentity identity, IProjectionStorage<TDoc, TId> storage)
    {
        if (document == null) return default;

        var (last, complete) = Projection.TryApplyMetadata(identity.Slice!.Events(), document, identity.Id, storage);
        return withStoredVersion(new RefoldResult(ActionType.Store, complete, last, false) { Slice = identity.Slice })
            .Snapshot;
    }

    // By sequence. A slice index has no committed rows for them yet, so they are looked up among all events of the batch.
    private async Task<IReadOnlyDictionary<long, IEvent>> readBatchAgainAsync(CompositeRepair repair, EventRange range,
        string tenantId, IReadOnlySet<long> sequences, CancellationToken cancellation)
    {
        var events = new Dictionary<long, IEvent>();
        var after = range.SequenceFloor;
        while (events.Count < sequences.Count)
        {
            var limit = Math.Max(Projection.Options.BatchSize, 1);
            var loaded = await _store.LoadEventsForIdentityAsync(_database, new IdentityEventLoadRequest(
                IdentityEventSource.Scan, tenantId, null, after, range.SequenceCeiling, limit)
            {
                EventTypes = repair.Filter.IncludedEventTypes.ToArray(),
                IncludeArchivedEvents = repair.Filter.IncludeArchivedEvents,
                StreamType = repair.Filter.StreamType,
                IncludeTags = identityProjection!.IncludeEventTags || repair.Filter.IncludeEventTags,
                ProjectionName = Projection.Name,
                ProjectionVersion = identityProjection.Version
            }, cancellation).ConfigureAwait(false);

            foreach (var @event in loaded.Where(x => sequences.Contains(x.Sequence))) events[@event.Sequence] = @event;
            if (loaded.Count < limit) break;

            after = loaded[^1].Sequence;
        }

        if (events.Count == sequences.Count) return events;

        throw new InvalidOperationException(
            $"{sequences.Count - events.Count} events of the batch were not found when they were read a second time for projection '{Projection.Name}'.");
    }

    // What the later stages are handed: the last deletion, and the document if there is one
    private static IReadOnlyList<ToldOutput> toldOf(CompositeRepair repair, ShardName member, PageIdentity identity,
        Dictionary<PageIdentity, JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession>.DocumentLife> copies)
    {
        if (identity.Slice == null) return [];

        copies.TryGetValue(identity, out var life);

        // Without anybody who takes the deletions there is only the document to tell of
        if (!repair.TakesDeletionsOf(member)) life = life with { DeletedAt = null };
        if (!existsAfter(identity.Result!) && !repair.TakesDeletionsOf(member)) return [];

        var tenantId = identity.Ticket.TenantId;
        return outputOf(member, identity, life)?.Told().Select(output => output.Deleted
            ? new ToldOutput(output, new ProjectionDeleted<TDoc, TId>(identity.Id, tenantId).ToEvent(),
                new ProjectionDeleted<TDoc, TId>(identity.Id, tenantId).ToEvent())
            : new ToldOutput(output,
                new Updated<TDoc>(tenantId, identity.Result!.Snapshot!, ActionType.Store).ToEvent(),
                life.Document == null
                    ? null
                    : new Updated<TDoc>(tenantId, life.Document, ActionType.Store).ToEvent())).ToArray() ?? [];
    }

    // As the slice has them, that is enriched and fanned out. Of an earlier document that changed only what it is now: the
    // deletion of one that exists, or one from before this batch, is history.
    private static List<IEvent> eventsOfThisBatch(EventRange range, IdentityToRepair repair, PageIdentity identity)
    {
        if (identity.Slice == null) return [];

        var news = repair.From is { ChangedInThisBatch: true } from
            ? repair.Told.Where(x => !x.Output.Deleted ||
                                     (from.Told.Count == 1 && x.Output.Position > range.SequenceFloor))
                .Select(x => x.Event.Id).ToHashSet()
            : [];

        // What a fan-out makes of an event has its id
        return identity.Slice.Events()
            .Where(x => x.Sequence > range.SequenceFloor || x.Sequence == 0 && news.Contains(x.Id)).ToList();
    }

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
            Inputs = identity.Told.Select(x => new RebuildInput(identity.TenantId, text, x.Output)).ToArray()
        };
        page.AddInputs(identity.Told.Select(x => (x.Output.Position, x.Event)).ToArray());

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
