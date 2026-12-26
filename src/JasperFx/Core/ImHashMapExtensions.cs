using ImTools;

namespace JasperFx.Core;

/// <summary>
///     Safe operations on ImTools' <see cref="ImHashMap{K,V}" />.
/// </summary>
/// <remarks>
///     <para>
///         Never call <c>ImHashMap.Remove()</c> on a map that lives longer than one method. In ImTools 4.0.0 (and
///         5.0.0-preview-01) a <c>Remove()</c> on a map that has already absorbed an earlier <c>Remove()</c> can lose
///         OTHER keys: they are still counted, but <c>TryFind()</c> no longer finds them (dadhi/ImTools#66,
///         jasperfx#1517). <c>AddOrUpdate()</c> has never been seen to lose an entry, so <see cref="Without{TKey,TValue}" />
///         rebuilds the map from the survivors instead. <c>ImHashMapRemoveIsNotUsedTests</c> fails the build of any
///         JasperFx or JasperFx.Events code that calls <c>Remove()</c>.
///     </para>
///     <para>
///         Found and first written by Anne Erdtsieck-Wijnen (jasperfx#1513).
///     </para>
/// </remarks>
public static class ImHashMapExtensions
{
    /// <summary>
    ///     A map without <paramref name="key" /> that keeps every other entry. Use this instead of
    ///     <c>ImHashMap.Remove()</c>, which can lose other keys along with the one that is removed. Returns the same
    ///     map when <paramref name="key" /> is not in it.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         O(n): the map is rebuilt from its other entries with the same <c>AddOrUpdate</c> path that built it. It
    ///         is meant for maps that are read far more often than they are removed from, which is what an
    ///         <see cref="ImHashMap{K,V}" /> is for anyway.
    ///     </para>
    ///     <para>
    ///         Works for every key type, <see cref="int" /> keys included. ImTools gives a map that is built with
    ///         concrete <see cref="int" /> keys a different kind of entry (<c>VEntry</c>), which its generic
    ///         <c>Enumerate()</c> can't walk and its <c>int</c> overloads can't read once it is mixed with the generic
    ///         kind. This method walks the map with <c>ForEach()</c>, which reads both, and moves each surviving entry
    ///         over unchanged, so the rebuilt map holds the same kind of entry as the one it came from.
    ///     </para>
    /// </remarks>
    public static ImHashMap<TKey, TValue> Without<TKey, TValue>(this ImHashMap<TKey, TValue> map, TKey key)
        where TKey : notnull
    {
        if (!map.Contains(key)) return map;

        var rebuild = new Survivors<TKey, TValue>(key);
        map.ForEach(rebuild, static (entry, _, survivors) => survivors.Keep(entry));

        return rebuild.Map;
    }

    private sealed class Survivors<TKey, TValue>(TKey removed) where TKey : notnull
    {
        private static readonly EqualityComparer<TKey> Comparer = EqualityComparer<TKey>.Default;

        public ImHashMap<TKey, TValue> Map { get; private set; } = ImHashMap<TKey, TValue>.Empty;

        public void Keep(ImHashMapEntry<TKey, TValue> entry)
        {
            if (Comparer.Equals(entry.Key, removed)) return;
            Map = Map.AddOrUpdateEntry(entry);
        }
    }
}
