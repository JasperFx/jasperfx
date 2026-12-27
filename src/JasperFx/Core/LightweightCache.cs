using System.Collections;
using System.Diagnostics.CodeAnalysis;
using ImTools;

namespace JasperFx.Core;

/// <summary>
///     A dictionary that creates a missing value on first access. Lock-free: every write is a compare-and-swap
///     of the whole map, so no write is lost to a concurrent one, and when two threads miss the same key at once
///     the first value published is the one every caller gets (jasperfx#1415).
/// </summary>
/// <remarks>
///     The missing-value function runs outside any lock, so it may run more than once for one key under
///     contention. Only one of its results is ever kept or returned. Use <see cref="Cache{TKey,TValue}" /> when it
///     must run exactly once.
/// </remarks>
public class LightweightCache<TKey, TValue> : IEnumerable<TValue> where TKey : notnull
{
    private Func<TKey, TValue> _onMissing = delegate(TKey key)
    {
        var message = $"Key '{key}' could not be found";
        throw new KeyNotFoundException(message);
    };

    private ImHashMap<TKey, TValue> _values = ImHashMap<TKey, TValue>.Empty;

    public LightweightCache()
        : this(new Dictionary<TKey, TValue>())
    {
    }

    public LightweightCache(Func<TKey, TValue> onMissing)
        : this(new Dictionary<TKey, TValue>(), onMissing)
    {
    }

    public LightweightCache(IDictionary<TKey, TValue> dictionary, Func<TKey, TValue> onMissing)
        : this(dictionary)
    {
        _onMissing = onMissing;
    }

    public LightweightCache(IDictionary<TKey, TValue> dictionary)
    {
        foreach (var pair in dictionary) _values = _values.AddOrUpdate(pair.Key, pair.Value);
    }

    /// <summary>
    ///     Provide a function to create missing values
    /// </summary>
    public Func<TKey, TValue> OnMissing
    {
        set => _onMissing = value;
    }

    public int Count => _values.Count();

    /// <summary>
    ///     Access the value by key. This will create a new item if one does not already exist
    /// </summary>
    /// <param name="key"></param>
    public TValue this[TKey key]
    {
        get
        {
            if (_values.TryFind(key, out var value))
            {
                return value;
            }

            value = _onMissing(key);

            if (value == null) return value;

            while (true)
            {
                var current = Volatile.Read(ref _values);
                if (current.TryFind(key, out var winner)) return winner;

                if (tryPublish(current, current.AddOrUpdate(key, value))) return value;
            }
        }
        set => update(values => values.AddOrUpdate(key, value));
    }

    private bool tryPublish(ImHashMap<TKey, TValue> current, ImHashMap<TKey, TValue> next)
    {
        return ReferenceEquals(Interlocked.CompareExchange(ref _values, next, current), current);
    }

    private void update(Func<ImHashMap<TKey, TValue>, ImHashMap<TKey, TValue>> change)
    {
        while (true)
        {
            var current = Volatile.Read(ref _values);
            if (tryPublish(current, change(current))) return;
        }
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return ((IEnumerable<TValue>)this).GetEnumerator();
    }

    public IEnumerator<TValue> GetEnumerator()
    {
        return _values.Enumerate().Select(x => x.Value).GetEnumerator();
    }

    public IEnumerable<TKey> Keys()
    {
        return _values.Enumerate().Select(x => x.Key);
    }

    /// <summary>
    ///     Guarantees that the Cache has the default value for a given key.
    ///     If it does not already exist, it's created.
    /// </summary>
    /// <param name="key"></param>
    public void FillDefault(TKey key)
    {
        Fill(key, _onMissing(key));
    }

    /// <summary>
    ///     Fills in a value for this key *if* it does not already exist
    /// </summary>
    /// <param name="key"></param>
    /// <param name="value"></param>
    public void Fill(TKey key, TValue value)
    {
        while (true)
        {
            var current = Volatile.Read(ref _values);
            if (current.Contains(key)) return;

            if (tryPublish(current, current.AddOrUpdate(key, value))) return;
        }
    }

    /// <summary>
    ///     Return the item if it exists
    /// </summary>
    /// <param name="key"></param>
    /// <param name="value"></param>
    /// <returns></returns>
    public bool TryFind(TKey key, [MaybeNullWhen(false)] out TValue value)
    {
        value = default;

        if (_values.TryFind(key, out value))
        {
            return true;
        }

        return false;
    }

    public bool Contains(TKey key)
    {
        return _values.Contains(key);
    }

    /// <summary>
    ///     Remove a single item from this cache. O(n): the map is rebuilt without the key, because
    ///     <c>ImHashMap.Remove()</c> can lose other keys (see <see cref="ImHashMapExtensions.Without{TKey,TValue}" />).
    /// </summary>
    /// <param name="key"></param>
    public void Remove(TKey key)
    {
        update(values => values.Without(key));
    }

    /// <summary>
    ///     Remove all items from this cache
    /// </summary>
    public void Clear()
    {
        Volatile.Write(ref _values, ImHashMap<TKey, TValue>.Empty);
    }
}