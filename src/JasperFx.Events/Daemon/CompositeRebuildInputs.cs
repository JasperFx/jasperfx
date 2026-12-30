using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Projections;

namespace JasperFx.Events.Daemon;

/// <summary>jasperfx#1573: a member read documents that its composite's rebuild by identity hasn't made yet.</summary>
internal sealed class UnfinishedDocumentException(string message) : InvalidOperationException(message);

/// <summary>
/// jasperfx#1573: the reads that were stopped. A projection may catch the exception, or a rebuild that skips failing
/// events may take it for one of those, and the documents would be wrong all the same. So whoever ran the projection
/// asks here before anything is written.
/// </summary>
internal sealed class RefusedReads
{
    private UnfinishedDocumentException? _first;

    public UnfinishedDocumentException Add(UnfinishedDocumentException refused)
    {
        Interlocked.CompareExchange(ref _first, refused, null);
        return refused;
    }

    public void ThrowIfAny()
    {
        if (Volatile.Read(ref _first) is { } refused) throw new UnfinishedDocumentException(refused.Message);
    }
}

/// <summary>
/// jasperfx#1573: what a member of a composite may see of the others while the composite is rebuilt by identity. The
/// documents of earlier stages are finished. Those of its own stage and of later ones are not there yet, and a member
/// that asks for them is stopped rather than told that there are none.
/// </summary>
internal sealed class CompositeRebuildView(string member, IReadOnlyCollection<Type> finished,
    IReadOnlyCollection<Type> unfinished, RefusedReads refused)
{
    private readonly Dictionary<(Type Document, Type Identity, string TenantId), object> _documents = new();

    /// <summary>
    /// Can documents of one type be found by reading the other? A base type finds its subclasses, and a subclass can be in
    /// what is written as its base type.
    /// </summary>
    public static bool Overlap(Type read, Type written)
        => read.IsAssignableFrom(written) || written.IsAssignableFrom(read);

    public void AssertFinished(Type document)
    {
        if (!unfinished.Any(x => Overlap(document, x))) return;

        throw refused.Add(new UnfinishedDocumentException(
            $"Projection '{member}' reads {document.FullNameInCode()}, which a member of its own or a later stage of the composite writes. A rebuild by identity finishes one stage after the other, so those documents aren't there yet. Declare the read with {nameof(AsyncOptions.ReadsDocumentsOf)}<{document.NameInCode()}>() on the projection's options, and rebuild the composite: it then goes by sequence."));
    }

    public void Add<TId, TDoc>(string tenantId, IReadOnlyDictionary<TId, TDoc> documents) where TId : notnull
        where TDoc : notnull
    {
        var cache = cacheFor<TId, TDoc>(tenantId);
        foreach (var (id, document) in documents) cache.Store(id, document);
    }

    // The documents a page was given, and what its enrichment loaded since. A document that isn't among them is a miss,
    // as it is for one that no longer is in the cache of a running composite.
    public bool TryFind<TId, TDoc>(string tenantId, [NotNullWhen(true)] out IAggregateCache<TId, TDoc>? cache)
        where TId : notnull where TDoc : notnull
    {
        AssertFinished(typeof(TDoc));

        cache = finished.Contains(typeof(TDoc)) ? cacheFor<TId, TDoc>(tenantId) : null;
        return cache != null;
    }

    private IAggregateCache<TId, TDoc> cacheFor<TId, TDoc>(string tenantId) where TId : notnull where TDoc : notnull
    {
        lock (_documents)
        {
            var key = (typeof(TDoc), typeof(TId), tenantId);
            if (_documents.TryGetValue(key, out var existing)) return (IAggregateCache<TId, TDoc>)existing;

            var cache = new PageCache<TId, TDoc>();
            _documents[key] = cache;
            return cache;
        }
    }

    // As long as the page, so it never drops anything
    private sealed class PageCache<TId, TDoc> : IAggregateCache<TId, TDoc> where TId : notnull where TDoc : notnull
    {
        private readonly ConcurrentDictionary<TId, TDoc> _items = new();

        public bool TryFind(TId key, [NotNullWhen(true)] out TDoc? item) => _items.TryGetValue(key, out item);

        public void Store(TId key, TDoc item) => _items[key] = item;

        public void CompactIfNecessary()
        {
        }

        public void TryRemove(TId key) => _items.TryRemove(key, out _);

        public bool Contains(TId key) => _items.ContainsKey(key);
    }
}
