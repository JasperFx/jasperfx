using System.Collections;
using ImTools;

namespace JasperFx.Core;

/// <summary>
///     Wraps an ImTools ImHashMap with synchronized locking on "misses" and on every write. Reads are lock-free.
/// </summary>
/// <typeparam name="TKey"></typeparam>
/// <typeparam name="TValue"></typeparam>
public class Cache<TKey, TValue> : IEnumerable<TValue> where TKey : notnull
{
    private readonly object _locker = new();

    private Action<TValue> _onAddition = _ => { };

    private Func<TKey, TValue> _onMissing = delegate(TKey key)
    {
        var message = $"Key '{key}' could not be found";
        throw new KeyNotFoundException(message);
    };

    private ImHashMap<TKey, TValue> _values = ImHashMap<TKey, TValue>.Empty;

    public Cache()
        : this(new Dictionary<TKey, TValue>())
    {
    }

    public Cache(Func<TKey, TValue> onMissing)
    {
        _onMissing = onMissing;
    }

    public Cache(IDictionary<TKey, TValue> dictionary, Func<TKey, TValue> onMissing)
        : this(dictionary)
    {
        _onMissing = onMissing;
    }

    public Cache(IDictionary<TKey, TValue> dictionary)
    {
        foreach (var pair in dictionary) _values = _values.AddOrUpdate(pair.Key, pair.Value);
    }

    public Action<TValue> OnAddition
    {
        set => _onAddition = value;
    }

    public Func<TKey, TValue> OnMissing
    {
        set => _onMissing = value;
    }

    public int Count => _values.Enumerate().Count();


    public TValue this[TKey key]
    {
        get
        {
            if (_values.TryFind(key, out var value))
            {
                return value;
            }

            lock (_locker)
            {
                if (_values.TryFind(key, out value))
                {
                    return value;
                }

                value = _onMissing(key);
                _onAddition(value);
                Volatile.Write(ref _values, _values.AddOrUpdate(key, value));
            }

            return value;
        }
        set
        {
            lock (_locker)
            {
                Volatile.Write(ref _values, _values.AddOrUpdate(key, value));
            }

            // ReSharper disable once InconsistentlySynchronizedField
            _onAddition(value);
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
        Fill(key, _onMissing);
    }

    public void Fill(TKey key, Func<TKey, TValue> onMissing)
    {
        if (_values.Contains(key)) return;

        lock (_locker)
        {
            // jasperfx#1415: again under the lock, or two concurrent fills both run onMissing and both add
            if (_values.Contains(key)) return;

            var value = onMissing(key);
            _onAddition(value);
            Volatile.Write(ref _values, _values.AddOrUpdate(key, value));
        }
    }

    public void Fill(TKey key, TValue value)
    {
        if (_values.Contains(key)) return;

        lock (_locker)
        {
            if (_values.Contains(key)) return;

            _onAddition(value);
            Volatile.Write(ref _values, _values.AddOrUpdate(key, value));
        }
    }


    public bool TryFind(TKey key, out TValue value)
    {
        return _values.TryFind(key, out value);
    }

    public TKey[] GetAllKeys()
    {
        return _values.Enumerate().Select(x => x.Key).ToArray();
    }

    /// <summary>
    ///     Remove a single item from this cache. O(n): the map is rebuilt without the key, because
    ///     <c>ImHashMap.Remove()</c> can lose other keys (see <see cref="ImHashMapExtensions.Without{TKey,TValue}" />).
    /// </summary>
    public void Remove(TKey key)
    {
        lock (_locker)
        {
            Volatile.Write(ref _values, _values.Without(key));
        }
    }

    public void ClearAll()
    {
        lock (_locker)
        {
            Volatile.Write(ref _values, ImHashMap<TKey, TValue>.Empty);
        }
    }

    public IDictionary<TKey, TValue> ToDictionary()
    {
        var dict = new Dictionary<TKey, TValue>();

        foreach (var pair in _values.Enumerate()) dict.Add(pair.Key, pair.Value);

        return dict;
    }
}