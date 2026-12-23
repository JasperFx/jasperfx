using ImTools;
using JasperFx.Core;
using Shouldly;

namespace CoreTests.Core;

public class ImHashMapExtensionsTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(30)]
    [InlineData(120)]
    public void only_the_key_that_is_removed_is_gone(int size)
    {
        // ImHashMap.Remove() loses other keys in about 1 of 100 of these maps of 30, and 7 of 100 of 120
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

            foreach (var key in keys) map.TryFind(key, out _).ShouldBeTrue($"seed {seed}, {key}");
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
    }
}
