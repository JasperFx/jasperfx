using JasperFx.Core;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

// marten#6544: documents of a composite that are created and deleted within one page. The member never stores them, so
// by itself nothing tells the later stages, and a document that one of those made from the same events would stay. With
// the creation and the deletion in two pages it goes.
//
// A document of a later stage hears of such a deletion when it is stored, or when it has other events in the page. The
// deletion alone never makes a document (jasperfx#886), and only aggregations hear of it: an event projection has no
// document that could be looked for.
public partial class AggregationRunner<TDoc, TId, TOperations, TQuerySession>
{
    // Before anything else looks at the grouping
    private async Task addBriefDeletionsAsync(EventRange range, IProjectionBatch<TOperations, TQuerySession> batch,
        CancellationToken cancellation)
    {
        if (range.BriefDeletions.Count == 0 || Projection.Scope != AggregationScope.MultiStream) return;

        var deletions = range.BriefDeletions.OrderBy(x => x.Position).ToArray();
        var positions = deletions.ToDictionary(x => x.Event.Id);

        // The projection's own grouping says where they go, and it never sees them among the other events
        var page = new EventRange(range.ShardName, range.SequenceFloor, range.SequenceCeiling, range.Agent)
        {
            Events = deletions.Select(x => x.Event).ToList(),
            BatchBehavior = range.BatchBehavior,
            ActiveBatch = range.ActiveBatch,
            Upstream = range.Upstream
        };
        await page.SliceAsync(Slicer).ConfigureAwait(false);

        foreach (var group in page.Groups.OfType<SliceGroup<TDoc, TId>>())
        {
            var own = range.Groups.OfType<SliceGroup<TDoc, TId>>().FirstOrDefault(x => x.TenantId == group.TenantId);
            var alone = new List<EventSlice<TDoc, TId>>();
            foreach (var slice in group.Slices)
            {
                if (slice.Count == 0) continue;

                if (own != null && own.Slices.TryFind(slice.Id, out var others) && others.Count > 0)
                {
                    foreach (var @event in slice.Events())
                    {
                        others.InsertUpstreamEvent(@event,
                            positions.TryGetValue(@event.Id, out var known) ? known.Position : range.SequenceCeiling);
                    }
                }
                else
                {
                    alone.Add(slice);
                }
            }

            if (alone.Count == 0) continue;

            var stored = await storedAmongAsync(group.TenantId, alone, batch, cancellation).ConfigureAwait(false);
            foreach (var slice in alone)
            {
                if (stored.Contains(slice.Id))
                {
                    if (own == null)
                    {
                        own = new SliceGroup<TDoc, TId>(group.TenantId) { Upstream = range.Upstream };
                        range.AddGroup(own);
                    }

                    own.Slices.Fill(slice.Id, slice);
                    continue;
                }

                // It would have come and gone with the earlier one, which may matter to the stage after this one
                var last = slice.Events().Select(x => positions.GetValueOrDefault(x.Id))
                    .LastOrDefault(x => x != null && takesDocument(x));
                if (last != null) addBriefDocument(range, group.TenantId, slice.Id, last.Position);
            }
        }
    }

    private async Task<IReadOnlySet<TId>> storedAmongAsync(string tenantId, IReadOnlyList<EventSlice<TDoc, TId>> slices,
        IProjectionBatch<TOperations, TQuerySession> batch, CancellationToken cancellation)
    {
        var cache = CacheFor(tenantId);
        var stored = slices.Select(x => x.Id).Where(x => cache.TryFind(x, out _)).ToHashSet();
        var unknown = slices.Select(x => x.Id).Where(x => !stored.Contains(x)).ToArray();
        if (unknown.Length == 0) return stored;

        var storage = await batch.SessionForTenant(tenantId)
            .FetchProjectionStorageAsync<TDoc, TId>(tenantId, cancellation).ConfigureAwait(false);
        stored.UnionWith((await storage.LoadManyAsync(unknown, cancellation).ConfigureAwait(false)).Keys);
        return stored;
    }

    // Not known of a projection from the application's container
    private bool takesDocument(BriefDeletion deletion)
        => identityProjection is ICompositeMember member &&
           (member.GroupsByItself || identityProjection.describeOutputUse(deletion.Document) != null);

    private static void addBriefDocument(EventRange range, string tenantId, TId id, long position)
    {
        if (!range.TellsOfBriefDocuments) return;

        range.BriefDocuments.Add(new BriefDocument(new ProjectionDeleted<TDoc, TId>(id, tenantId), id!, position,
            typeof(Updated<TDoc>)));
    }

    // Folding a page says how a document ends, not whether there was one in between. That takes a second look, one event
    // after the other, at the few that ended without a document and began without one. Nothing is written by it.
    private async Task findBriefDocumentsAsync(EventRange range, IReadOnlyList<SliceGroup<TDoc, TId>> groups,
        IProjectionBatch<TOperations, TQuerySession> batch, CancellationToken cancellation)
    {
        if (!range.TellsOfBriefDocuments) return;

        var heard = range.BriefDeletions.ToDictionary(x => x.Event.Id);
        foreach (var group in groups)
        {
            var candidates = group.Slices
                .Where(x => x.Snapshot == null && x.ResultingAction is not (ActionType.Delete or ActionType.HardDelete))
                .Select(x => (Slice: x, Events: withPositions(x.Events(), heard)))
                .Where(x => x.Events.Any(e => heard.ContainsKey(e.Event.Id)) ||
                            x.Events.Select(e => e.Position).Distinct().Skip(1).Any())
                .ToArray();
            if (candidates.Length == 0) continue;

            TQuerySession session = batch.SessionForTenant(group.TenantId);
            var storage = await batch.SessionForTenant(group.TenantId)
                .FetchProjectionStorageAsync<TDoc, TId>(group.TenantId, cancellation).ConfigureAwait(false);

            foreach (var (slice, events) in candidates)
            {
                try
                {
                    var life = await JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession>
                        .FindLifeAsync(Projection, session, slice.Id, storage, default, 0, events,
                            e => heard.TryGetValue(e.Id, out var deletion) && takesDocument(deletion), cancellation)
                        .ConfigureAwait(false);

                    if (life is { ExistsSince: null, DeletedAt: { } position })
                    {
                        addBriefDocument(range, group.TenantId, slice.Id, position);
                    }
                }
                catch (Exception e) when (!cancellation.IsCancellationRequested)
                {
                    // The page itself was fine. A projection that only works on whole pages must not stop here.
                    _logger.LogWarning(e,
                        "Could not find out whether {Document} {Identity} of projection {Projection} was created and deleted between sequence {Floor} and {Ceiling}. If it was, the later stages of the composite are not told",
                        typeof(TDoc).Name, slice.Id, Projection.Name, range.SequenceFloor, range.SequenceCeiling);
                }
            }
        }
    }

    // A page hands over the changes of earlier stages in front of its events, so nothing says which event made them. What
    // a grouping or an enrichment made up itself is at the event after it.
    private static IReadOnlyList<(IEvent Event, long Position)> withPositions(IReadOnlyList<IEvent> events,
        IReadOnlyDictionary<Guid, BriefDeletion> heard)
    {
        var positioned = new (IEvent, long)[events.Count];
        var next = events.Count == 0 ? 0 : events.Max(x => x.Sequence);
        for (var i = events.Count - 1; i >= 0; i--)
        {
            var @event = events[i];
            if (@event.Sequence > 0) next = @event.Sequence;
            else if (heard.TryGetValue(@event.Id, out var deletion)) next = deletion.Position;
            else if (@event.Data is IUpdatedEntity or ProjectionDeleted) next = 0;

            positioned[i] = (@event, next);
        }

        return positioned;
    }
}
