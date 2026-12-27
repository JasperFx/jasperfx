using ImTools;
using JasperFx.Core;
using Shouldly;

namespace CoreTests.Core;

// ImHashMap.Remove() of ImTools 4.0.0 can lose other keys once a map has absorbed an earlier Remove (dadhi/ImTools#66,
// jasperfx#1517). First written by Anne Erdtsieck-Wijnen in jasperfx#1513.
public class ImHashMapExtensionsTests
{
    private delegate ImHashMap<Guid, Guid> Removal(ImHashMap<Guid, Guid> map, Guid key);

    // erdtsieck's reproduction: in each of 1,000 maps of the given size, removes every key once, in random order, and
    // adds it back. Counts the maps in which a key that was NOT removed could no longer be found. With raw Remove()
    // that is 3 maps of 10 keys, 12 of 30 and 102 of 120.
    private static int mapsThatLostAKey(int size, Removal remove)
    {
        var lost = 0;
        for (var seed = 0; seed < 1000; seed++)
        {
            var random = new Random(seed);
            var keys = Enumerable.Range(0, size).Select(_ => newId(random)).ToHashSet();
            var map = keys.Aggregate(ImHashMap<Guid, Guid>.Empty, (x, key) => x.AddOrUpdate(key, key));

            foreach (var key in keys.ToArray().OrderBy(_ => random.Next()))
            {
                map = remove(map, key);

                if (map.TryFind(key, out _) || keys.Any(x => !x.Equals(key) && !map.TryFind(x, out _)))
                {
                    lost++;
                    break;
                }

                map = map.AddOrUpdate(key, key);
            }
        }

        return lost;
    }

    [Theory]
    [InlineData(10)]
    [InlineData(30)]
    [InlineData(120)]
    public void raw_remove_loses_keys_which_is_why_nothing_in_jasperfx_calls_it(int size)
    {
        // If this ever fails, ImTools has fixed Remove(). Without() is still correct, just slower than it needs to be.
        mapsThatLostAKey(size, (map, key) => map.Remove(key)).ShouldBeGreaterThan(0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(30)]
    [InlineData(120)]
    public void without_never_loses_a_key(int size)
    {
        mapsThatLostAKey(size, (map, key) => map.Without(key)).ShouldBe(0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(30)]
    [InlineData(120)]
    public void only_the_key_that_is_removed_is_gone(int size)
    {
        for (var seed = 0; seed < 1000; seed++)
        {
            var random = new Random(seed);
            var keys = Enumerable.Range(0, size).Select(_ => newId(random)).ToHashSet();

            var map = keys.Aggregate(ImHashMap<Guid, Guid>.Empty, (x, key) => x.AddOrUpdate(key, key));
            foreach (var key in keys.ToArray().OrderBy(_ => random.Next()))
            {
                map = map.Without(key);
                keys.Remove(key);

                map.Enumerate().Select(x => x.Key).ShouldBe(keys, ignoreOrder: true, $"seed {seed} without {key}");
                if (keys.Count < size - 10) break;
            }

            foreach (var key in keys)
            {
                map.TryFind(key, out var value).ShouldBeTrue($"seed {seed}, {key}");
                value.ShouldBe(key);
            }
        }
    }

    // With a hash that is the same in every run, which a string doesn't have
    private static Guid newId(Random random)
    {
        var bytes = new byte[16];
        random.NextBytes(bytes);
        return new Guid(bytes);
    }

    [Fact]
    public void a_key_that_is_not_there_changes_nothing()
    {
        var map = ImHashMap<string, int>.Empty.AddOrUpdate("one", 1);

        map.Without("two").ShouldBeSameAs(map);
        map.Without("one").IsEmpty.ShouldBeTrue();
        ImHashMap<string, int>.Empty.Without("one").IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public void int_keys_of_a_map_built_with_concrete_int_keys()
    {
        // With a concrete int key, C# picks ImTools' int overloads, which store a different kind of entry than the
        // generic ones. The generic Enumerate() can't walk those, so a Without() that enumerates throws here.
        var map = ImHashMap<int, string>.Empty;
        for (var i = 0; i < 40; i++) map = map.AddOrUpdate(i, i.ToString());

        for (var i = 0; i < 40; i += 3) map = map.Without(i);

        var expected = Enumerable.Range(0, 40).Where(x => x % 3 != 0).ToArray();

        // The int overloads still read the map that Without() built
        foreach (var i in expected)
        {
            map.TryFind(i, out var value).ShouldBeTrue();
            value.ShouldBe(i.ToString());
        }

        map.TryFind(3, out _).ShouldBeFalse();
        map.Enumerate().Select(x => x.Key).Order().ShouldBe(expected);
    }

    [Fact]
    public void int_keys_of_a_map_built_in_generic_code()
    {
        // In generic code, an int key goes through the generic overloads, as in Cache<int, TValue>
        var map = build<int>(Enumerable.Range(0, 40));

        for (var i = 0; i < 40; i += 3) map = map.Without(i);

        var expected = Enumerable.Range(0, 40).Where(x => x % 3 != 0).ToArray();
        expected.Where(x => !findGenerically(map, x)).ShouldBeEmpty();
        findGenerically(map, 3).ShouldBeFalse();
    }

    private static ImHashMap<TKey, string> build<TKey>(IEnumerable<TKey> keys) where TKey : notnull
        => keys.Aggregate(ImHashMap<TKey, string>.Empty, (map, key) => map.AddOrUpdate(key, key.ToString()!));

    private static bool findGenerically<TKey>(ImHashMap<TKey, string> map, TKey key) where TKey : notnull
        => map.TryFind(key, out _);

    private readonly record struct Colliding(int Value)
    {
        // Three hash codes for every key, so most keys share one
        public override int GetHashCode() => Value % 3;
    }

    [Fact]
    public void keys_with_the_same_hash_code()
    {
        var keys = Enumerable.Range(0, 30).Select(x => new Colliding(x)).ToList();
        var map = keys.Aggregate(ImHashMap<Colliding, int>.Empty, (m, key) => m.AddOrUpdate(key, key.Value));

        foreach (var key in keys.Where(x => x.Value % 2 == 0).ToArray())
        {
            map = map.Without(key);
            keys.Remove(key);

            map.TryFind(key, out _).ShouldBeFalse();
            keys.Where(x => !map.TryFind(x, out _)).ShouldBeEmpty();
        }

        map.Count().ShouldBe(15);
    }
}
