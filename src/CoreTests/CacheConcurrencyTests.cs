using JasperFx.Core;
using Shouldly;

namespace CoreTests;

// jasperfx#1415: the miss paths of LightweightCache (no lock) and Cache.Fill (a lock, but no second look inside it).
// Each race is held open by a gate rather than left to timing.
public class CacheConcurrencyTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task lightweight_cache_first_readers_that_overlap_all_get_the_value_that_was_kept()
    {
        using var gate = new Barrier(2);

        var cache = new LightweightCache<string, object>(_ =>
        {
            // Both readers have missed before either builds its value
            gate.SignalAndWait(Timeout).ShouldBeTrue();
            return new object();
        });

        var values = await Task.WhenAll(
                Task.Run(() => cache["key"], TestContext.Current.CancellationToken),
                Task.Run(() => cache["key"], TestContext.Current.CancellationToken))
            .WaitAsync(Timeout, TestContext.Current.CancellationToken);

        values[0].ShouldBeSameAs(values[1]);
        cache["key"].ShouldBeSameAs(values[0]);
        cache.Count.ShouldBe(1);
    }

    [Fact]
    public async Task lightweight_cache_fill_never_replaces_a_value_a_reader_was_given()
    {
        using var gate = new Barrier(2);
        var filled = new object();

        var cache = new LightweightCache<string, object>(_ =>
        {
            gate.SignalAndWait(Timeout).ShouldBeTrue();
            gate.SignalAndWait(Timeout).ShouldBeTrue();
            return new object();
        });

        var read = Task.Run(() => cache["key"], TestContext.Current.CancellationToken);

        // The reader has missed and is building its value; the fill lands first
        gate.SignalAndWait(Timeout, TestContext.Current.CancellationToken).ShouldBeTrue();
        cache.Fill("key", filled);
        gate.SignalAndWait(Timeout, TestContext.Current.CancellationToken).ShouldBeTrue();

        (await read.WaitAsync(Timeout, TestContext.Current.CancellationToken)).ShouldBeSameAs(filled);
        cache["key"].ShouldBeSameAs(filled);
    }

    [Fact]
    public void cache_fill_runs_the_missing_value_function_once_when_two_fills_overlap()
    {
        var cache = new Cache<string, int>();
        var calls = 0;

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        var first = new Thread(() => cache.Fill("key", _ =>
        {
            Interlocked.Increment(ref calls);
            entered.Set();
            release.Wait(Timeout);
            return 1;
        }));
        first.Start();
        entered.Wait(Timeout, TestContext.Current.CancellationToken).ShouldBeTrue();

        // The second fill missed too, and is now waiting for the first one's lock
        var second = new Thread(() => cache.Fill("key", _ =>
        {
            Interlocked.Increment(ref calls);
            return 2;
        }));
        second.Start();
        waitUntilBlocked(second);

        release.Set();
        first.Join(Timeout).ShouldBeTrue();
        second.Join(Timeout).ShouldBeTrue();

        calls.ShouldBe(1);
        cache["key"].ShouldBe(1);
    }

    [Fact]
    public void cache_fill_with_a_value_does_not_replace_one_filled_while_it_waited()
    {
        var additions = new List<int>();
        var cache = new Cache<string, int> { OnAddition = additions.Add };

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        var first = new Thread(() => cache.Fill("key", _ =>
        {
            entered.Set();
            release.Wait(Timeout);
            return 1;
        }));
        first.Start();
        entered.Wait(Timeout, TestContext.Current.CancellationToken).ShouldBeTrue();

        var second = new Thread(() => cache.Fill("key", 2));
        second.Start();
        waitUntilBlocked(second);

        release.Set();
        first.Join(Timeout).ShouldBeTrue();
        second.Join(Timeout).ShouldBeTrue();

        cache["key"].ShouldBe(1);
        additions.ShouldBe([1]);
    }

    private static void waitUntilBlocked(Thread thread)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while ((thread.ThreadState & ThreadState.WaitSleepJoin) == 0)
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, "the second fill never blocked on the first one's lock");
            Thread.Sleep(1);
        }
    }
}
