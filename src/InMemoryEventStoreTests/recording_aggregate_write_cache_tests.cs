using System;
using System.Threading.Tasks;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Fetching;
using Shouldly;

namespace InMemoryEventStoreTests;

// jasperfx#1530: the two seams AggregateWriteCacheCompliance's fetch-path facts lean on. The in-memory store has no
// aggregate write cache, so these are the only parts of that work that run in this repository.
public class recording_aggregate_write_cache_tests
{
    private static readonly AggregateCacheKey Key = new(typeof(WriteCacheLiveTally), "db", "tenant", Guid.NewGuid());

    [Fact]
    public void peeking_leaves_the_entry_and_the_counters_alone()
    {
        var cache = new RecordingAggregateWriteCache();
        var tally = new WriteCacheLiveTally { Ticks = 3 };
        cache.Store(Key, tally, 4);

        cache.TryPeek(Key, out var peeked, out var version).ShouldBeTrue();
        peeked.ShouldBeSameAs(tally);
        version.ShouldBe(4);
        cache.Hits.ShouldBe(0);
        cache.Misses.ShouldBe(0);

        cache.TryTake(Key, out var taken, out _).ShouldBeTrue();
        taken.ShouldBeSameAs(tally);
        cache.Hits.ShouldBe(1);
    }

    [Fact]
    public void peeking_a_missing_entry_finds_nothing()
    {
        new RecordingAggregateWriteCache().TryPeek(Key, out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void before_next_take_runs_once_before_the_take_and_is_cleared()
    {
        var cache = new RecordingAggregateWriteCache();
        var runs = 0;
        cache.BeforeNextTake = () =>
        {
            runs++;
            cache.Store(Key, new WriteCacheLiveTally { Ticks = 7 }, 2);
            return Task.CompletedTask;
        };

        // The entry the hook stores is visible to the take it runs ahead of
        cache.TryTake(Key, out var taken, out var version).ShouldBeTrue();
        ((WriteCacheLiveTally)taken).Ticks.ShouldBe(7);
        version.ShouldBe(2);
        cache.BeforeNextTake.ShouldBeNull();

        cache.TryTake(Key, out _, out _).ShouldBeFalse();
        runs.ShouldBe(1);
    }

    [Fact]
    public void reset_clears_a_pending_hook()
    {
        var cache = new RecordingAggregateWriteCache { BeforeNextTake = () => Task.CompletedTask };
        cache.Reset();
        cache.BeforeNextTake.ShouldBeNull();
    }
}
