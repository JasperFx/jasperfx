using JasperFx.Core;
using Shouldly;

namespace CoreTests;

// Cache.Remove() and LightweightCache.Remove() used ImHashMap.Remove() of ImTools 4.0.0, which can lose other keys
// once a map has absorbed an earlier Remove (dadhi/ImTools#66). A lost key was still counted, but TryFind and the
// indexer no longer found it, so the indexer built a second value for it. Marten and Wolverine keep tenants, stores,
// listeners and agents in these caches.
public class CacheRemovalTests
{
    public interface IRemovable
    {
        void Fill(Guid key, Guid value);
        void Remove(Guid key);
        bool TryFind(Guid key, out Guid value);
        int Count { get; }
    }

    private class CacheUnderTest : IRemovable
    {
        private readonly Cache<Guid, Guid> _cache = new();
        public void Fill(Guid key, Guid value) => _cache.Fill(key, value);
        public void Remove(Guid key) => _cache.Remove(key);
        public bool TryFind(Guid key, out Guid value) => _cache.TryFind(key, out value);
        public int Count => _cache.Count;
    }

    private class LightweightCacheUnderTest : IRemovable
    {
        private readonly LightweightCache<Guid, Guid> _cache = new();
        public void Fill(Guid key, Guid value) => _cache.Fill(key, value);
        public void Remove(Guid key) => _cache.Remove(key);
        public bool TryFind(Guid key, out Guid value) => _cache.TryFind(key, out value);
        public int Count => _cache.Count;
    }

    public static IEnumerable<object[]> Cases()
    {
        foreach (var size in new[] { 10, 30, 120 })
        {
            yield return ["Cache", size];
            yield return ["LightweightCache", size];
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void removing_a_key_keeps_every_other_key(string cacheType, int size)
    {
        // erdtsieck's reproduction from jasperfx#1513: remove every key once, in random order, and add it back. With
        // ImHashMap.Remove() underneath, 3 of these 1,000 caches of 10 keys lost another key, 12 of 30 and 102 of 120.
        for (var seed = 0; seed < 1000; seed++)
        {
            IRemovable cache = cacheType == "Cache" ? new CacheUnderTest() : new LightweightCacheUnderTest();
            var random = new Random(seed);
            var keys = Enumerable.Range(0, size).Select(_ => newId(random)).ToHashSet();
            foreach (var key in keys) cache.Fill(key, key);

            foreach (var key in keys.ToArray().OrderBy(_ => random.Next()))
            {
                cache.Remove(key);

                cache.TryFind(key, out _).ShouldBeFalse($"seed {seed}, {key} was removed");
                foreach (var other in keys.Where(x => !x.Equals(key)))
                {
                    cache.TryFind(other, out var value).ShouldBeTrue($"{cacheType} of {size}, seed {seed}: lost {other} when {key} was removed");
                    value.ShouldBe(other);
                }

                cache.Count.ShouldBe(keys.Count - 1);
                cache.Fill(key, key);
            }
        }
    }

    [Fact]
    public void cache_with_int_keys_removes_one_key_and_keeps_the_rest()
    {
        var cache = new Cache<int, string>();
        for (var i = 0; i < 50; i++) cache.Fill(i, i.ToString());

        for (var i = 0; i < 50; i += 2) cache.Remove(i);

        cache.GetAllKeys().Order().ShouldBe(Enumerable.Range(0, 50).Where(x => x % 2 == 1));
        cache[7].ShouldBe("7");
    }

    [Fact]
    public void lightweight_cache_with_int_keys_removes_one_key_and_keeps_the_rest()
    {
        var cache = new LightweightCache<int, string>();
        for (var i = 0; i < 50; i++) cache.Fill(i, i.ToString());

        for (var i = 0; i < 50; i += 2) cache.Remove(i);

        cache.Keys().Order().ShouldBe(Enumerable.Range(0, 50).Where(x => x % 2 == 1));
        cache[7].ShouldBe("7");
    }

    // With a hash that is the same in every run, which a string doesn't have
    private static Guid newId(Random random)
    {
        var bytes = new byte[16];
        random.NextBytes(bytes);
        return new Guid(bytes);
    }
}
