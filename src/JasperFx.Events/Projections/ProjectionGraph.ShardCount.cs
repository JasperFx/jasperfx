using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Subscriptions;

namespace JasperFx.Events.Projections;

// marten#6005: which registrations can have an AsyncOptions.ShardCount
public abstract partial class ProjectionGraph<TProjection, TOperations, TQuerySession>
{
    private IEnumerable<string> findRefusedShardCounts(
        IReadOnlyList<IProjectionSource<TOperations, TQuerySession>> all,
        IReadOnlyList<ISubscriptionSource<TOperations, TQuerySession>> subscriptions)
    {
        foreach (var source in all)
        {
            if (source.Options.ShardCount > 1 && whyNotInShards(source) is { } reason)
            {
                yield return describeRefusedShardCount("Projection", source.Name, source.Options, reason);
            }
        }

        foreach (var composite in all.OfType<CompositeProjection<TOperations, TQuerySession>>())
        {
            foreach (var member in membersOf(composite).Where(x => x.Options.ShardCount > 1))
            {
                yield return describeRefusedShardCount("Projection", member.Name, member.Options,
                    $"it is a member of the composite projection '{composite.Name}', which runs all of its members in one shard");
            }
        }

        foreach (var subscription in subscriptions.Where(x => x.Options.ShardCount > 1))
        {
            yield return describeRefusedShardCount("Subscription", subscription.Name, subscription.Options,
                "a subscription gets every event in order, in one shard");
        }
    }

    private string? whyNotInShards(IProjectionSource<TOperations, TQuerySession> source)
    {
        if (ShardCountRefusal is { } refusal) return refusal;

        if (source is CompositeProjection<TOperations, TQuerySession>)
        {
            return "a composite projection runs its stages in order over the same events, in one shard";
        }

        if (source.Lifecycle != ProjectionLifecycle.Async)
        {
            return $"it is registered with the {source.Lifecycle} lifecycle, and only an asynchronous projection has shards";
        }

        if (source is not IHasIdentityAccess { IdentityAccess: { } access })
        {
            return "only an aggregation projection that is registered directly can be split by stream, not an event or flat table projection, and not a projection resolved from the application's container";
        }

        if (access.Class is not (IdentityAccessClass.SingleStream or IdentityAccessClass.Stream))
        {
            return $"only a projection whose identity is the stream can be split by stream, and this one is {access}";
        }

        // The mark is captured once for the projection, and every shard has its own prior progress
        if (source.Options.StartsFromPriorVersionMark)
        {
            return $"it calls {nameof(AsyncOptions.SubscribeFromPriorVersionMark)}(), and that mark is one position for the whole projection";
        }

        return null;
    }

    private static string describeRefusedShardCount(string kind, string name, AsyncOptions options, string reason)
        => $"{kind} '{name}' can't have {nameof(AsyncOptions.ShardCount)} = {options.ShardCount}: {reason}.";
}
