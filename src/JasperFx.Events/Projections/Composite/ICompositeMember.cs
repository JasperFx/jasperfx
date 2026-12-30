using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections.Composite;

/// <summary>
/// jasperfx#1573: what a rebuild by identity needs of a member of a composite. Every aggregation projection of this
/// library is one. A projection resolved from the application's container isn't, and neither is one without identities.
/// </summary>
internal interface ICompositeMember
{
    /// <summary>The document this member writes.</summary>
    Type DocumentType { get; }

    /// <summary>What a later stage is handed when this member's documents change.</summary>
    IReadOnlyList<Type> OutputTypes { get; }

    /// <summary>
    /// How the identities of its documents and their stored events are found, leaving out the rules that only group
    /// what other members hand over.
    /// </summary>
    CompositeMemberSources SourcesInComposite { get; }

    /// <summary>The stored event types that can make a document of this member. Empty means every type.</summary>
    IReadOnlyList<Type> OwnEventTypes { get; }

    /// <summary>
    /// How this member could load documents of others, or null when nothing it is made of is ever given a session. That
    /// is judged by signatures: what the code does with a session, nobody can see.
    /// </summary>
    string? CanLoadDocuments();

    /// <summary>
    /// Does it have a custom grouping? One of those is handed everything, and only it knows what it takes.
    /// </summary>
    bool GroupsByItself { get; }

    /// <summary>The grouping rule that takes what the other member hands over, or null when there is none.</summary>
    string? TakesOutputOf(ICompositeMember other);

    /// <summary>What a later stage is handed when a document of this member is deleted.</summary>
    Type DeletionType { get; }

    /// <summary>Is there a grouping rule that takes this member's documents as they are after a change?</summary>
    bool TakesDocumentsOf(ICompositeMember other);

    /// <summary>Is there a grouping rule that takes the deletions of the other member's documents?</summary>
    bool TakesDeletionsOf(ICompositeMember other);
}

internal interface ICompositeMember<TOperations, TQuerySession> : ICompositeMember
    where TOperations : TQuerySession, IStorageOperations
{
    ICompositeMemberRebuild<TOperations, TQuerySession> BuildRebuild(IEventStore<TOperations, TQuerySession> store,
        IEventDatabase database, ILogger logger);
}

/// <summary>Rebuilds one member by identity, as a step of the composite's rebuild.</summary>
internal interface ICompositeMemberRebuild<TOperations, TQuerySession>
    where TOperations : TQuerySession, IStorageOperations
{
    /// <summary>
    /// jasperfx#1571: write the slice index rows of the events up to a sequence that have none.
    /// </summary>
    Task<long> FillSliceIndexAsync(ISubscriptionAgent agent, ShardName shard, EventFilterable filter,
        long ceiling, ErrorHandlingOptions errors, Func<Task> beforeWriting, CancellationToken token);

    /// <summary>The documents behind outputs of this member, as the events a later stage is handed.</summary>
    Task<IReadOnlyList<IEvent>> OutputEventsAsync(TOperations operations, string tenantId,
        IReadOnlyList<RebuildOutput> outputs, CompositeRebuildView? view, CancellationToken token);

    /// <summary>Which of this member's documents do these events go to?</summary>
    Task<IReadOnlyList<RebuildInput>> GroupOutputsAsync(TQuerySession session,
        IReadOnlyList<(RebuildOutput Output, IEvent Event)> outputs);

    /// <summary>
    /// Run the member over these events and write nothing. Answers what the later stages would be handed, and throws
    /// <see cref="UnfinishedDocumentException" /> when it reads documents that wouldn't be there.
    /// </summary>
    Task<IReadOnlyList<IEvent>> DryRunAsync(IReadOnlyList<IEvent> events, long ceiling, ISubscriptionAgent agent,
        CompositeMemberContext<TOperations, TQuerySession> context, CancellationToken token);

    /// <summary>Rebuild every document of the member up to the ceiling, or carry on with that.</summary>
    Task<IReadOnlyList<RebuildByIdentityPlan>> RunAsync(SubscriptionExecutionRequest request, long ceiling,
        ISubscriptionAgent agent, CompositeMemberContext<TOperations, TQuerySession> context,
        Func<RebuildByIdentityStatus, Task> onProgress, CancellationToken stopping, CancellationTokenSource idle,
        TimeSpan idleTimeout);
}

/// <summary>What the composite tells the rebuild of one of its members.</summary>
internal sealed record CompositeMemberContext<TOperations, TQuerySession>(ShardName Shard)
    where TOperations : TQuerySession, IStorageOperations
{
    public required int Stage { get; init; }

    /// <summary>The composite's own filter: a member is given all of the composite's events, as when it runs.</summary>
    public required EventFilterable Filter { get; init; }

    public required CompositeMemberSources Sources { get; init; }

    /// <summary>Later stages read its documents.</summary>
    public required bool RecordsOutputs { get; init; }

    /// <summary>Later stages are told of its deletions too.</summary>
    public required bool RecordsDeletions { get; init; }

    /// <summary>
    /// The members of earlier stages that may hand this one something, by the identity of their shard.
    /// </summary>
    public required IReadOnlyDictionary<string, FinishedMember<TOperations, TQuerySession>> Earlier { get; init; }

    /// <summary>
    /// The deletions that this member is told of, of documents that it is handed as well while they exist.
    /// </summary>
    public required IReadOnlySet<Type> DeletionsOfItsDocuments { get; init; }

    public required Func<CompositeRebuildView> NewView { get; init; }

    /// <summary>The reads that a view of this member stopped.</summary>
    public required RefusedReads RefusedReads { get; init; }

    public bool ReadsInputs => Earlier.Count > 0;
}

/// <summary>A member whose documents are finished.</summary>
internal sealed record FinishedMember<TOperations, TQuerySession>(
    ShardName Shard,
    int Stage,
    ICompositeMemberRebuild<TOperations, TQuerySession> Member) where TOperations : TQuerySession, IStorageOperations;

/// <summary>
/// How a composite's member finds its documents. <paramref name="Plan" /> is null for one that is only given documents of
/// earlier stages.
/// </summary>
internal sealed record CompositeMemberSources(IdentityAccess Access, IdentitySourcePlan? Plan)
{
    public static CompositeMemberSources Stored(IdentitySourcePlan plan) => new(plan.Access, plan);

    public static readonly CompositeMemberSources OnlyInputs = new(new IdentityAccess(IdentityAccessClass.Stream,
        "Every grouping rule takes documents of earlier stages."), null);
}

/// <summary>The stand-in events that one stage of a composite hands to the next ones.</summary>
internal static class UpstreamTypes
{
    /// <summary>Is this an event that only another member of a composite can raise?</summary>
    public static bool Is(Type type)
    {
        type = unwrapped(type);
        if (type == typeof(ICanWrapEvent) || type == typeof(IUpdatedEntity) || type == typeof(ISyntheticEvent) ||
            type == typeof(ProjectionDeleted))
        {
            return true;
        }

        if (!type.IsGenericType) return false;

        var definition = type.GetGenericTypeDefinition();
        return definition == typeof(Updated<>) || definition == typeof(ProjectionDeleted<,>) ||
               definition == typeof(ProjectionDeleted<>) || definition == typeof(DeletedIdentity<>) ||
               definition == typeof(References<>);
    }

    /// <summary>Would a rule or a handler for <paramref name="subject" /> be given this output?</summary>
    public static bool Takes(Type subject, Type output)
    {
        subject = unwrapped(subject);
        return subject == typeof(IEvent) || subject.IsAssignableFrom(output);
    }

    private static Type unwrapped(Type type) => type.Closes(typeof(IEvent<>)) && type.IsGenericType
        ? type.GetGenericArguments()[0]
        : type;
}
