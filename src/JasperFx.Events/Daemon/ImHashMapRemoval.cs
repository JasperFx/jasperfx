using ImTools;

namespace JasperFx.Events.Daemon;

// jasperfx#1517, the same defect as gh-640 in RecentlyUsedCache: ImTools 4.0.0's ImHashMap.Remove can drop or
// misplace OTHER keys once the map has already absorbed an earlier Remove. They stay counted, but TryFind no longer
// finds them. The daemon's agent registry lost running agents that way: StopAgentAsync could not find them by name,
// so they kept projecting and nothing could stop them. ImTools 4.0.0 is the latest stable release, so instead of
// removing, rebuild the map from the survivors with AddOrUpdate, which has never been seen to lose an entry. O(n)
// per removal, where n is the number of agents in one daemon.
internal static class ImHashMapRemoval
{
    internal static ImHashMap<TKey, TValue> RebuiltWithout<TKey, TValue>(this ImHashMap<TKey, TValue> map, TKey key)
        where TKey : notnull
    {
        if (!map.Contains(key)) return map;

        var comparer = EqualityComparer<TKey>.Default;
        var rebuilt = ImHashMap<TKey, TValue>.Empty;
        foreach (var entry in map.Enumerate())
        {
            if (comparer.Equals(entry.Key, key)) continue;
            rebuilt = rebuilt.AddOrUpdate(entry.Key, entry.Value);
        }

        return rebuilt;
    }
}
