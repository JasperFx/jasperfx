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
/// <param name="DeletionsTaken">The members among all of these whose deletions a later one of them takes</param>
/// <param name="DeletionsOfItsDocuments">
/// By the identity of a later member's shard: the deletions that it is told of, of documents that it is handed as well
/// </param>
internal sealed record CompositeRepairPlan(
    ShardName Member,
    IReadOnlyDictionary<string, ShardName> TakesFrom,
    IReadOnlyList<(ShardName Shard, IHasIdentitySources Member)> SliceIndexes,
    EventFilterable Filter,
    IReadOnlySet<string> DeletionsTaken,
    IReadOnlyDictionary<string, IReadOnlySet<Type>> DeletionsOfItsDocuments);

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

    /// <summary>
    /// Every document is folded a second time then, over copies, to find its last deletion. The copy goes on to the
    /// documents of later stages, which are folded twice themselves.
    /// </summary>
    public bool FindsDeletions => plan.DeletionsTaken.Count > 0;

    public bool TakesDeletionsOf(ShardName member) => plan.DeletionsTaken.Contains(member.Identity);

    public IReadOnlySet<Type> DeletionsOfItsDocuments(ShardName member)
        => plan.DeletionsOfItsDocuments.GetValueOrDefault(member.Identity) ?? new HashSet<Type>();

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
/// <param name="Told">What a later stage is handed now, in this order. Empty when the document's events never made one</param>
/// <param name="ChangedInThisBatch">Events of this very batch went into it, so later stages would have heard of it</param>
internal sealed record RepairedDocument(
    ShardName Member,
    string TenantId,
    string Identity,
    IEvent? Before,
    IReadOnlyList<ToldOutput> Told,
    bool ChangedInThisBatch);

/// <summary>jasperfx#1573: the document or its deletion, as a rebuild by identity would record it.</summary>
/// <param name="Output"></param>
/// <param name="Event">What the later stage folds</param>
/// <param name="Copy">
/// The same with nothing in it that the other one has as well, to find deletions with. Null when nobody needs them.
/// </param>
internal sealed record ToldOutput(RebuildOutput Output, IEvent Event, IEvent? Copy);

/// <summary>
/// jasperfx#1573: a document can't be rebuilt inside the batch. Some of it may be in the batch by now, so the composite
/// throws the batch away and builds it again without the request. A failing repair never stops the shard.
/// </summary>
internal sealed class CompositeRepairException(Exception innerException)
    : Exception(innerException.Message, innerException);
