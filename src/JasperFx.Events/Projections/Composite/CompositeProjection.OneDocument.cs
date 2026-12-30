using JasperFx.Core.Reflection;
using JasperFx.Events.Daemon;

namespace JasperFx.Events.Projections.Composite;

// jasperfx#1573: one document of a member, rebuilt while the composite runs, together with every document of later stages
// that takes something from it. A later document is folded again from its own events and the one document it takes, so
// that has to be all there is. Its grouping can't be asked which other documents went to it, and that is a settled limit.
public partial class CompositeProjection<TOperations, TQuerySession>
{
    /// <summary>
    /// Why one document of the member can't be rebuilt, or null and what the rebuild reaches. Judged from the grouping
    /// rules and the declarations alone, so it is the same for all of the member's documents.
    /// </summary>
    internal string? WhyNotOneDocument(string memberName, IEventStore<TOperations, TQuerySession> store,
        ShardName composite,
        out CompositeRepairPlan plan)
    {
        plan = null!;

        // Each of its shards would need the documents of the others
        if (Options.ShardCount > 1) return $"The composite runs in {Options.ShardCount} shards.";

        if (whyStagesDontAllowIt() is { } order) return order;

        var all = stagesInOrder()
            .SelectMany(stage => stage.Projections.Select(x =>
                (Stage: stage.Order, Shard: stage.MemberShardName(x, composite), Source: x)))
            .ToArray();
        var members = all
            .Where(x => x.Source is ICompositeMember<TOperations, TQuerySession>)
            .Select(x => (x.Stage, x.Source.Name, Member: (ICompositeMember)x.Source, x.Source.Options))
            .ToList();
        var shards = all.ToDictionary(x => x.Source.Name, x => x.Shard);

        var target = members.FirstOrDefault(x => x.Name == memberName);
        if (target.Member == null)
        {
            return "It isn't an aggregation projection that is registered directly, and only one of those has identities to go by.";
        }

        if (target.Member.GroupsByItself ||
            members.Any(x => x.Stage < target.Stage && target.Member.TakesOutputOf(x.Member) != null))
        {
            return "Documents of an earlier stage go into its documents, or a custom grouping could put them there, and nothing can say which ones went into this one. Rebuild the document of the earlier stage instead. That rebuilds what is made from it as well.";
        }

        if (members.GroupBy(x => x.Member.DocumentType).FirstOrDefault(x => x.Count() > 1) is { } shared)
        {
            return $"The members {string.Join(" and ", shared.Select(x => $"'{x.Name}'"))} write the same documents ({shared.Key.ShortNameInCode()}).";
        }

        // Stage by stage, so everything a member takes from was looked at before it
        var takesFrom = new Dictionary<string, ShardName>();
        var changed = new List<(int Stage, string Name, ICompositeMember Member, AsyncOptions Options)> { target };
        foreach (var later in members.Where(x => x.Stage > target.Stage).OrderBy(x => x.Stage))
        {
            if (later.Member.GroupsByItself)
            {
                return $"'{later.Name}' has a custom grouping, which is given all documents of earlier stages. Only the grouping knows which of them it takes.";
            }

            var producers = members
                .Where(x => x.Stage < later.Stage && later.Member.TakesOutputOf(x.Member) != null)
                .ToArray();
            if (!producers.Any(x => changed.Any(c => c.Name == x.Name))) continue;

            if (producers.Length > 1)
            {
                return $"'{later.Name}' takes documents of {string.Join(" and ", producers.Select(x => $"'{x.Name}'"))}. Nothing can say which of the others went into the same document as the rebuilt one.";
            }

            if (!later.Options.HasOneUpstreamDocument)
            {
                return $"'{later.Name}' takes documents of '{producers[0].Name}'. Its own have to be made again from the rebuilt one alone, which is only right when each of them comes from exactly one. If that is so, say it with {nameof(AsyncOptions.HasOneUpstreamDocument)} on its options. Otherwise rebuild the composite.";
            }

            takesFrom[shards[later.Name].Identity] = shards[producers[0].Name];
            changed.Add(later);
        }

        foreach (var (stage, name, member, options) in changed)
        {
            // What they see of the others is the finished state, as in a rebuild of the whole composite
            if (whyReadsDontAllowIt(stage, name, member, options, members) is { } reads) return reads;

            var sources = member.SourcesInComposite;
            if (sources.Plan == null) continue;

            if (RebuildStrategyDecision.WhyNotFrom(sources.Access, sources.Plan, options, member, store) is { } reason)
            {
                return $"The events of one document of '{name}' can't be found: {reason}";
            }

            var unread = sources.Plan.Sources.Where(x => !store.SupportsIdentityEventSource(x)).ToArray();
            if (unread.Length > 0)
            {
                return $"The event store can't read the events of one document of '{name}' from the {string.Join(", ", unread)} source.";
            }
        }

        foreach (var (stage, _, source) in all)
        {
            var others = changed.Where(x => x.Name != source.Name).Select(x => (x.Name, x.Member)).ToArray();
            if (others.Length > 0 && whyItMayHaveReadThem(source, stage > target.Stage, others) is { } reader)
            {
                return reader;
            }
        }

        var deletionsTaken = new HashSet<string>();
        var deletionsOfItsDocuments = new Dictionary<string, IReadOnlySet<Type>>();
        foreach (var (_, name, member, _) in changed)
        {
            if (!takesFrom.TryGetValue(shards[name].Identity, out var producer)) continue;

            var from = changed.Single(x => shards[x.Name].Identity == producer.Identity).Member;
            if (member.TakesDeletionsOf(from)) deletionsTaken.Add(producer.Identity);
            if (member.TakesDocumentsOf(from))
            {
                deletionsOfItsDocuments[shards[name].Identity] = new HashSet<Type> { from.DeletionType };
            }
        }

        // The events of the batch are read once more, whoever they belong to
        if (deletionsTaken.Count > 0 && !store.SupportsIdentityEventSource(IdentityEventSource.Scan))
        {
            return $"The event store can't read a range of events ({nameof(IdentityEventSource)}.{nameof(IdentityEventSource.Scan)}), which it takes to find out when a document was deleted.";
        }

        plan = new CompositeRepairPlan(shards[memberName], takesFrom,
            changed.Where(x => x.Member.SourcesInComposite.Plan is { SliceIndex: true })
                .Select(x => (shards[x.Name], (IHasIdentitySources)x.Member)).ToArray(), this, deletionsTaken,
            deletionsOfItsDocuments);
        return null;
    }

    // Whoever read one of the documents that change would have to be rebuilt too, and what it read isn't recorded
    private static string? whyItMayHaveReadThem(IProjectionSource<TOperations, TQuerySession> reader, bool isLater,
        IReadOnlyList<(string Name, ICompositeMember Member)> changed)
    {
        foreach (var (name, member) in changed)
        {
            if (reader.Options.DocumentsRead.Any(x => CompositeRebuildView.Overlap(x, member.DocumentType)))
            {
                return $"'{reader.Name}' reads {member.DocumentType.ShortNameInCode()}, which '{name}' writes, and nothing says which of its documents read the one that changes.";
            }
        }

        var names = string.Join(" and ", changed.Select(x => $"'{x.Name}'"));
        if (reader is ICompositeMember<TOperations, TQuerySession> known)
        {
            return !reader.Options.SaysWhatItReads && known.CanLoadDocuments() is { } how
                ? $"'{reader.Name}' could read documents of {names}, because {how}, and doesn't say whether it does. Say it on its options, with {nameof(AsyncOptions.ReadsDocumentsOf)}<T>() or {nameof(AsyncOptions.ReadsNoOtherMember)}()."
                : null;
        }

        // An event projection, a flat table, a projection from the container or a nested composite. Only a later stage is
        // handed documents, so in the others there is only what it reads by itself.
        var kind = reader.ImplementationType.ShortNameInCode();
        if (isLater)
        {
            return $"'{reader.Name}' ({kind}) is in a later stage and may have used documents of {names}. What it made of them can't be found.";
        }

        return reader.Options.SaysWhatItReads
            ? null
            : $"'{reader.Name}' ({kind}) could read documents of {names} and doesn't say whether it does. Say it on its options, with {nameof(AsyncOptions.ReadsNoOtherMember)}().";
    }
}
