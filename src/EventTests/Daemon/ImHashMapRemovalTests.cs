using ImTools;
using JasperFx.Events.Daemon;
using Shouldly;

namespace EventTests.Daemon;

// jasperfx#1517: the daemon removes agents from its registry with RebuiltWithout, because ImHashMap.Remove of
// ImTools 4.0.0 can lose other keys. Key is its own hash code, so this map has the same shape on every run. (A plain
// int key would pick ImTools' int-only overloads, whose maps the generic Enumerate can't walk.)
public class ImHashMapRemovalTests
{
    private readonly record struct Key(int Value)
    {
        public override int GetHashCode() => Value;
    }

    private static readonly Key[] Added = new[] { 11, 9, 1, 6, 3, 2, 8, 10, 7, 5, 4 }.Select(x => new Key(x)).ToArray();

    private static ImHashMap<Key, int> build()
        => Added.Aggregate(ImHashMap<Key, int>.Empty, (m, k) => m.AddOrUpdate(k, k.Value));

    [Fact]
    public void plain_remove_loses_other_keys_which_is_why_the_daemon_does_not_use_it()
    {
        var map = build().Remove(new Key(10)).Remove(new Key(11));

        Added.Count(k => map.TryFind(k, out _)).ShouldBeLessThan(9);
    }

    [Fact]
    public void removing_two_keys_keeps_every_other_key()
    {
        var map = build().RebuiltWithout(new Key(10)).RebuiltWithout(new Key(11));

        Added.Where(k => map.TryFind(k, out _)).Select(k => k.Value).Order().ShouldBe([1, 2, 3, 4, 5, 6, 7, 8, 9]);
        map.Count().ShouldBe(9);
    }

    [Fact]
    public void removing_every_key_one_by_one_keeps_the_rest_findable()
    {
        var map = build();
        var remaining = Added.ToList();

        foreach (var key in Added)
        {
            map = map.RebuiltWithout(key);
            remaining.Remove(key);

            map.TryFind(key, out _).ShouldBeFalse();
            remaining.Where(k => !map.TryFind(k, out _)).ShouldBeEmpty();
        }

        map.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public void removing_a_missing_key_returns_the_same_map()
    {
        var map = build();
        map.RebuiltWithout(new Key(42)).ShouldBeSameAs(map);
    }
}
