using ImTools;

namespace JasperFx.Core;

public static class ImHashMapExtensions
{
    /// <summary>
    /// A map without <paramref name="key"/>, and with everything else that was in it. Use this instead of
    /// <c>ImHashMap.Remove()</c>, which in ImTools 4.0.0 and 5.0.0-preview-01 can lose other keys along with the one that is
    /// removed, from about ten entries on. It copies the map, so it is meant for a map from which little is removed. Not for
    /// keys of type <see cref="int"/>: ImTools can't enumerate those.
    /// </summary>
    public static ImHashMap<TKey, TValue> Without<TKey, TValue>(this ImHashMap<TKey, TValue> map, TKey key)
    {
        if (!map.TryFind(key, out _)) return map;

        var others = ImHashMap<TKey, TValue>.Empty;
        foreach (var entry in map.Enumerate())
        {
            if (!EqualityComparer<TKey>.Default.Equals(entry.Key, key)) others = others.AddOrUpdate(entry.Key, entry.Value);
        }

        return others;
    }
}
