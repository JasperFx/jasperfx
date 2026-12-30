using JasperFx.Events.Daemon;

namespace JasperFx.Events.Projections.Composite;

/// <summary>
/// jasperfx#1573: what the rebuild of one document of a composite's member reaches, worked out from the members'
/// grouping rules and declarations before anything is read.
/// </summary>
/// <param name="Member">The shard of the member whose document is rebuilt</param>
/// <param name="TakesFrom">
/// The later members it reaches, by the identity of their shard, each with the one member whose documents it takes
/// </param>
/// <param name="SliceIndexes">The members among all of these that find their events in a slice index</param>
/// <param name="Filter">The composite's own filter: a member is given all of the composite's events</param>
internal sealed record CompositeRepairPlan(
    ShardName Member,
    IReadOnlyDictionary<string, ShardName> TakesFrom,
    IReadOnlyList<(ShardName Shard, IHasIdentitySources Member)> SliceIndexes,
    EventFilterable Filter);

/// <summary>
/// jasperfx#1573: the rebuild of one document in one attempt at building a batch, and what it did to the stages so far.
/// </summary>
internal sealed class CompositeRepair(CompositeRepairPlan plan, IdentityRebuildRequest request)
{
    private readonly List<RepairedDocument> _documents = new();

    public IdentityRebuildRequest Request { get; } = request;
    public EventFilterable Filter { get; } = plan.Filter;

    /// <summary>What happened to the document that was asked for.</summary>
    public ActionType Action { get; set; } = ActionType.Nothing;

    public bool IsFor(ShardName member) => member.Identity == plan.Member.Identity;

    /// <summary>The rebuilt documents of an earlier stage that this member takes.</summary>
    public IReadOnlyList<RepairedDocument> DocumentsFor(ShardName member)
    {
        if (!plan.TakesFrom.TryGetValue(member.Identity, out var producer)) return [];

        lock (_documents)
        {
            return _documents.Where(x => x.Member.Identity == producer.Identity).ToArray();
        }
    }

    // The members of a stage run at the same time
    public void Add(RepairedDocument document)
    {
        lock (_documents) _documents.Add(document);
    }
}

/// <summary>
/// jasperfx#1573: a document that was folded again from nothing, as later stages need it: where the old one went, which is
/// where they have to take it away, and what they are handed now.
/// </summary>
/// <param name="Member">The member that writes it</param>
/// <param name="TenantId"></param>
/// <param name="Identity"></param>
/// <param name="Before">The stored document from before, or null when there was none</param>
/// <param name="Output">The document as a rebuild by identity records it, or null when its events never made one</param>
/// <param name="After">The document or its deletion, as the event that a later stage is handed</param>
/// <param name="ChangedInThisBatch">Events of this very batch went into it, so later stages would have heard of it</param>
internal sealed record RepairedDocument(
    ShardName Member,
    string TenantId,
    string Identity,
    IEvent? Before,
    RebuildOutput? Output,
    IEvent? After,
    bool ChangedInThisBatch);

/// <summary>
/// jasperfx#1573: a document can't be rebuilt inside the batch. Some of it may be in the batch by now, so the composite
/// throws the batch away and builds it again without the request. A failing repair never stops the shard.
/// </summary>
internal sealed class CompositeRepairException(Exception innerException)
    : Exception(innerException.Message, innerException);
