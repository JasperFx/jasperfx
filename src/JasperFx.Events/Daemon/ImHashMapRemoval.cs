using ImTools;
using JasperFx.Core;

namespace JasperFx.Events.Daemon;

// jasperfx#1517, the same defect as gh-640 in RecentlyUsedCache: ImTools 4.0.0's ImHashMap.Remove can drop or
// misplace OTHER keys once the map has already absorbed an earlier Remove. They stay counted, but TryFind no longer
// finds them. The daemon's agent registry lost running agents that way: StopAgentAsync could not find them by name,
// so they kept projecting and nothing could stop them.
//
// The public ImHashMapExtensions.Without() in JasperFx.Core now does this for all of JasperFx, Marten and Wolverine.
// This stays as a thin alias so the daemon's call sites are untouched while other daemon PRs are open.
internal static class ImHashMapRemoval
{
    internal static ImHashMap<TKey, TValue> RebuiltWithout<TKey, TValue>(this ImHashMap<TKey, TValue> map, TKey key)
        where TKey : notnull
        => map.Without(key);
}
