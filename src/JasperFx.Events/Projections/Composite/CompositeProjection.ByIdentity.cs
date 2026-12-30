using JasperFx.Core.Reflection;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections.Composite;

/// <summary>jasperfx#1573: a projection with members that may be rebuilt by identity as a whole.</summary>
internal interface IRebuiltWithItsMembers
{
    /// <summary>Why this composite can't be rebuilt by identity, naming the member, or null when it can.</summary>
    string? WhyNotByIdentity(IEventStore store);

    /// <summary>The members that keep a slice index the rebuild would read, with the shard each runs under.</summary>
    IReadOnlyList<(ShardName Shard, string Name, IHasIdentitySources Member)> MembersRebuiltFromSliceIndex(
        ShardName composite);
}

// jasperfx#1573: a composite is rebuilt by identity stage by stage: every document of the first stage, then every document
// of the second, and so on. So a member sees nothing of the documents of its own stage and of later ones, and those of
// earlier stages only as they are in the end. Whether that is right for a member is nowhere in its types, so it has to
// say so. Anything that isn't known to be right is refused here, before anything is torn down.
public partial class CompositeProjection<TOperations, TQuerySession> : IRebuiltWithItsMembers
{
    string? IRebuiltWithItsMembers.WhyNotByIdentity(IEventStore store)
    {
        if (KeepsUnchangedMembers)
        {
            return $"With {nameof(KeepUnchangedMembers)} some members stay as they are, and a rebuild by identity rebuilds all of them.";
        }

        if (whyStagesDontAllowIt() is { } order) return order;

        var members = new List<(int Stage, string Name, ICompositeMember Member, AsyncOptions Options)>();
        foreach (var stage in stagesInOrder())
        {
            foreach (var projection in stage.Projections)
            {
                if (projection is CompositeProjection<TOperations, TQuerySession>)
                {
                    return $"Its member '{projection.Name}' is a composite itself.";
                }

                if (projection is not ICompositeMember<TOperations, TQuerySession> member)
                {
                    return $"Its member '{projection.Name}' ({projection.ImplementationType.ShortNameInCode()}) has no identities to go by. Only an aggregation projection that is registered directly does, not one resolved from the application's container, an event projection or a flat table.";
                }

                members.Add((stage.Order, projection.Name, member, projection.Options));
            }
        }

        if (members.Count == 0) return "It has no members.";

        if (members.GroupBy(x => x.Member.DocumentType).FirstOrDefault(x => x.Count() > 1) is { } shared)
        {
            return $"Its members {string.Join(" and ", shared.Select(x => $"'{x.Name}'"))} write the same documents ({shared.Key.ShortNameInCode()}).";
        }

        foreach (var (stage, name, member, options) in members)
        {
            var sources = member.SourcesInComposite;
            if (sources.Plan != null &&
                RebuildStrategyDecision.WhyNotFrom(sources.Access, sources.Plan, options, member, store) is { } reason)
            {
                return $"Its member '{name}' can't be: {reason}";
            }

            if (whyReadsDontAllowIt(stage, name, member, options, members) is { } reads) return reads;
        }

        return null;
    }

    private static string? whyReadsDontAllowIt(int stage, string name, ICompositeMember member, AsyncOptions options,
        List<(int Stage, string Name, ICompositeMember Member, AsyncOptions Options)> members)
    {
        // Its own documents count too, so this goes for a member that is alone in its composite as well
        if (options.DocumentsRead.Any(x => CompositeRebuildView.Overlap(x, member.DocumentType)))
        {
            return $"Its member '{name}' reads documents of its own type ({member.DocumentType.ShortNameInCode()}), and those aren't complete before all of them are rebuilt.";
        }

        if (members.Count == 1) return null;

        if (!options.SaysWhatItReads && member.CanLoadDocuments() is { } how)
        {
            return $"Its member '{name}' could read documents of the other members, because {how}, and doesn't say whether it does. Say it on the member's options, with {nameof(AsyncOptions.ReadsDocumentsOf)}<T>() for each document type it reads that another member writes, or with {nameof(AsyncOptions.ReadsNoOtherMember)}().";
        }

        string? readsEarlier = null;
        foreach (var other in members)
        {
            if (ReferenceEquals(other.Member, member)) continue;

            var declared = options.DocumentsRead.Any(x => CompositeRebuildView.Overlap(x, other.Member.DocumentType));
            if (declared && other.Stage >= stage)
            {
                return $"Its member '{name}' in stage {stage} reads {other.Member.DocumentType.ShortNameInCode()}, which '{other.Name}' writes in stage {other.Stage}. A rebuild by identity finishes one stage after the other, so those documents wouldn't be there yet.";
            }

            // A rule for what a later stage hands over is never run, in a running composite either
            if (other.Stage >= stage) continue;

            if (declared)
            {
                readsEarlier ??= $"reads {other.Member.DocumentType.ShortNameInCode()}, which '{other.Name}' writes";
            }
            else if (member.TakesOutputOf(other.Member) is { } rule)
            {
                readsEarlier ??= $"takes documents of '{other.Name}' ({rule})";
            }
        }

        return readsEarlier == null || options.UpstreamStateIsEnough
            ? null
            : $"Its member '{name}' {readsEarlier}. In a rebuild by identity it sees each of those documents once and finished, not every state it went through. If that is enough for it, say so with {nameof(AsyncOptions.UpstreamStateIsEnough)} on the member's options.";
    }

    // What is an earlier stage, here and in everything that follows, is the number of the stage. This makes sure that the
    // number says when it runs.
    private string? whyStagesDontAllowIt()
        => StagesRunOutOfOrder() is { } stages
            ? $"Its stages run in the order they were registered in ({string.Join(", ", stages)}), which isn't the order of their numbers. Register them in the order of their numbers, and then rebuild the composite if the documents of a member depend on the order."
            : null;

    // The order the composite runs them in
    private IEnumerable<ProjectionStage<TOperations, TQuerySession>> stagesInOrder()
        => Stages.Where(x => x.Projections.Count > 0);

    IReadOnlyList<(ShardName Shard, string Name, IHasIdentitySources Member)> IRebuiltWithItsMembers.
        MembersRebuiltFromSliceIndex(ShardName composite)
        => ConstituentMembers(composite)
            .Where(x => x.Member is ICompositeMember { SourcesInComposite.Plan.SliceIndex: true })
            .Select(x => (x.Name, x.Member.Name, (IHasIdentitySources)x.Member))
            .ToList();

    /// <summary>The members with what each needs to know for a rebuild by identity, in the order they are rebuilt.</summary>
    internal IReadOnlyList<(ICompositeMemberRebuild<TOperations, TQuerySession> Rebuild,
        CompositeMemberContext<TOperations, TQuerySession> Context)> BuildMemberRebuilds(
            IEventStore<TOperations, TQuerySession> store, IEventDatabase database, ILogger logger, ShardName shard)
    {
        var members = stagesInOrder().SelectMany(stage => stage.Projections.Select(x =>
        {
            var member = (ICompositeMember<TOperations, TQuerySession>)x;
            return (Source: x, Member: member, Finished: new FinishedMember<TOperations, TQuerySession>(
                stage.MemberShardName(x, shard), stage.Order, member.BuildRebuild(store, database, logger)));
        })).ToArray();

        var rebuilds = new List<(ICompositeMemberRebuild<TOperations, TQuerySession>,
            CompositeMemberContext<TOperations, TQuerySession>)>();
        foreach (var (source, member, own) in members)
        {
            var finished = members.Where(x => x.Finished.Stage < own.Stage).Select(x => x.Member.DocumentType)
                .ToArray();
            var unfinished = members.Where(x => x.Finished.Stage >= own.Stage).Select(x => x.Member.DocumentType)
                .ToArray();

            var refused = new RefusedReads();
            rebuilds.Add((own.Member, new CompositeMemberContext<TOperations, TQuerySession>(own.Shard)
            {
                Filter = this,
                Stage = own.Stage,
                Sources = member.SourcesInComposite,
                RecordsOutputs = members.Any(x => x.Finished.Stage > own.Stage && mightTake(x.Member, member)),
                RecordsDeletions = members.Any(x => x.Finished.Stage > own.Stage &&
                                                    (x.Member.GroupsByItself || x.Member.TakesDeletionsOf(member))),
                Earlier = members.Where(x => x.Finished.Stage < own.Stage && mightTake(member, x.Member))
                    .ToDictionary(x => x.Finished.Shard.Identity, x => x.Finished),
                DeletionsOfItsDocuments = members
                    .Where(x => x.Finished.Stage < own.Stage &&
                                (member.GroupsByItself || member.TakesDocumentsOf(x.Member)))
                    .Select(x => x.Member.DeletionType).ToHashSet(),
                RefusedReads = refused,
                NewView = () => new CompositeRebuildView(source.Name, finished, unfinished, refused)
            }));
        }

        return rebuilds;

        // A custom grouping is handed everything, and only it knows what it takes
        static bool mightTake(ICompositeMember reader, ICompositeMember producer)
            => reader.GroupsByItself || reader.TakesOutputOf(producer) != null;
    }
}
