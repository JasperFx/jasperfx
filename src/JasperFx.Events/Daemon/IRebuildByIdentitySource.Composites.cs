using JasperFx.Events.Projections;

namespace JasperFx.Events.Daemon;

// jasperfx#1573: what a store keeps besides the plans and queues so that a whole composite can be rebuilt by identity
public partial interface IRebuildByIdentitySource
{
    /// <summary>
    /// Add what became of a page's documents to the page's transaction, for the members of later stages to read: one
    /// entry for every document that exists now, and one for every document that existed and was deleted. Only called
    /// for a store that answers true to <see cref="IEventStore.SupportsRebuildByIdentityOfComposites" />.
    /// </summary>
    /// <param name="batch">The page's batch, as in <see cref="EnlistCompletion" /></param>
    /// <param name="plan">The plan of the member and tenant whose documents they are</param>
    /// <param name="outputs"></param>
    void EnlistOutputs(IProjectionBatch batch, RebuildByIdentityPlan plan, IReadOnlyList<RebuildOutput> outputs)
        => throw notForComposites();

    /// <summary>
    /// Does the store keep <see cref="RebuildOutput.DeletedBefore" />, on outputs and on inputs? Where it doesn't, the
    /// daemon stops a rebuild at the first document that needs it, because the later stage would be wrong without it.
    /// </summary>
    /// <remarks>
    /// A store that keeps it has to tell a row without a deletion from one that was written before the store could keep
    /// it, and refuse to read the latter: its rebuild has to start again.
    /// </remarks>
    bool KeepsDeletedBefore => false;

    /// <summary>
    /// The next <paramref name="count" /> outputs of a member after <paramref name="after" />, in the order of their
    /// tenant and identity, by any collation as long as it is the same for every call. Empty after the last one.
    /// </summary>
    Task<IReadOnlyList<RebuildOutput>> ReadOutputsAsync(ShardName member, RebuildOutput? after, int count,
        CancellationToken token)
        => throw notForComposites();

    /// <summary>
    /// Store which documents of <paramref name="reader" /> each of these outputs goes to. One that is there already
    /// stays as it is. <see cref="PrepareAsync" /> queues these identities, and
    /// <see cref="LoadInputsAsync" /> reads them back.
    /// </summary>
    Task AddInputsAsync(ShardName reader, IReadOnlyList<RebuildInput> inputs, CancellationToken token)
        => throw notForComposites();

    /// <summary>
    /// The inputs of the identities in <paramref name="page" />, of the tenant of <paramref name="plan" />.
    /// </summary>
    Task<IReadOnlyList<RebuildInput>> LoadInputsAsync(RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page, CancellationToken token)
        => throw notForComposites();

    /// <summary>
    /// Delete the outputs of these members, and the inputs of these readers. The daemon calls it before a composite's
    /// rebuild starts from nothing, and before it works out the inputs of a reader (again).
    /// </summary>
    Task DeleteInputsAndOutputsAsync(IReadOnlyList<ShardName> outputsOf, IReadOnlyList<ShardName> inputsOf,
        CancellationToken token)
        => throw notForComposites();

    /// <summary>
    /// Finish the rebuild of a composite: what <see cref="CompleteAsync" /> does for one shard, for all of its members
    /// together and in one transaction. The progression of every member and of the composite itself goes to the
    /// ceiling, every plan becomes <see cref="RebuildByIdentityState.Completed" />, and the members' inputs and outputs
    /// are deleted. Refuses as <see cref="CompleteAsync" /> does, for any of them.
    /// </summary>
    /// <param name="composite">The composite's own shard, which has no plan</param>
    /// <param name="members">The plans of each member, never empty. All of them have the same ceiling.</param>
    /// <param name="token"></param>
    Task CompleteCompositeAsync(ShardName composite, IReadOnlyList<IReadOnlyList<RebuildByIdentityPlan>> members,
        CancellationToken token)
        => throw notForComposites();

    private NotSupportedException notForComposites()
        => new($"{GetType().FullName} doesn't rebuild composite projections by identity.");
}

/// <summary>
/// jasperfx#1573: what a rebuild by identity made of one document of a composite's member.
/// </summary>
/// <param name="Member">The member's shard</param>
/// <param name="TenantId">The tenant of the document</param>
/// <param name="Identity">The document's identity, as in <see cref="RebuildIdentityTicket.Identity" /></param>
/// <param name="Position">Where a later stage is told: the sequence of the document's first event, or of the event that
/// deleted it.</param>
/// <param name="Deleted">It existed and was deleted</param>
public sealed record RebuildOutput(ShardName Member, string TenantId, string Identity, long Position, bool Deleted)
{
    /// <summary>
    /// For a document that exists again after it was deleted: the sequence of the event that deleted it last. The later
    /// stage is told of that first, and <see cref="Position" /> is then where the document was created again. Null
    /// for a document that was never deleted, and when no later stage takes the deletions of this member.
    /// </summary>
    public long? DeletedBefore { get; init; }

    // What a later stage is told, one by one. Neither of them has a DeletedBefore.
    internal IEnumerable<RebuildOutput> Told()
    {
        if (DeletedBefore is { } deletedAt) yield return new RebuildOutput(Member, TenantId, Identity, deletedAt, true);

        yield return DeletedBefore == null ? this : this with { DeletedBefore = null };
    }

    // Back together what one document of a later stage is told of one document
    internal static RebuildOutput Together(IEnumerable<RebuildOutput> told)
    {
        var outputs = told.Distinct().ToArray();
        if (outputs.Length == 1) return outputs[0];

        var deletion = outputs.Single(x => x.Deleted);
        return outputs.Single(x => !x.Deleted) with { DeletedBefore = deletion.Position };
    }
}

/// <summary>
/// jasperfx#1573: a document of a later stage, and one output of an earlier stage that goes to it.
/// </summary>
/// <param name="TenantId">The tenant of the reader's document</param>
/// <param name="Identity">The identity of the reader's document</param>
/// <param name="Output"></param>
public sealed record RebuildInput(string TenantId, string Identity, RebuildOutput Output);
