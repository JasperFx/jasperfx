using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace JasperFx.Events.InMemory;

/// <summary>
/// The rows of a store's documents. In the store that a projection's copy is written to (jasperfx#1572), the rows of the
/// projection's own document types are the copy's, and those of every other type are the live ones.
/// </summary>
internal sealed class InMemoryRows<TKey, TValue> : IEnumerable<KeyValuePair<TKey, TValue>> where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, TValue> _own = new();
    private readonly InMemoryRows<TKey, TValue>? _live;
    private readonly Func<TKey, bool> _isOwn = _ => true;

    public InMemoryRows()
    {
    }

    public InMemoryRows(InMemoryRows<TKey, TValue> live, Func<TKey, bool> isOwn)
    {
        _live = live;
        _isOwn = isOwn;
    }

    private ConcurrentDictionary<TKey, TValue> rowsFor(TKey key) => _live == null || _isOwn(key) ? _own : _live.rowsFor(key);

    public TValue this[TKey key]
    {
        set => rowsFor(key)[key] = value;
    }

    public IEnumerable<TKey> Keys => this.Select(x => x.Key);

    public bool TryGetValue(TKey key, [MaybeNullWhen(false)] out TValue value) => rowsFor(key).TryGetValue(key, out value);

    public bool TryRemove(TKey key, [MaybeNullWhen(false)] out TValue value) => rowsFor(key).TryRemove(key, out value);

    public TValue GetOrAdd(TKey key, Func<TKey, TValue> factory) => rowsFor(key).GetOrAdd(key, factory);

    public TValue AddOrUpdate(TKey key, Func<TKey, TValue> add, Func<TKey, TValue, TValue> update)
        => rowsFor(key).AddOrUpdate(key, add, update);

    // Everything that enumerating gives, so that a snapshot can be put back
    public void Clear()
    {
        foreach (var key in Keys.ToArray()) TryRemove(key, out _);
    }

    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
        => (_live == null ? _own : _own.Concat(_live.Where(x => !_isOwn(x.Key)))).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
