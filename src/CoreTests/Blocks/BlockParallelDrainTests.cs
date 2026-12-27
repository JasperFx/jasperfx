using JasperFx.Blocks;
using Shouldly;

namespace CoreTests.Blocks;

// jasperfx#1539: Complete() stopped every reader at the latch, and WaitForCompletionAsync ran whatever was still queued
// in a loop of its own, one item at a time, whatever the block's worker count. A second caller ran that loop beside
// the first, so a one-worker block ran two items at once and out of order.
public class BlockParallelDrainTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private sealed class ConcurrencyProbe
    {
        private int _inFlight;
        private int _max;

        public int Max => Volatile.Read(ref _max);

        public async Task RunAsync(TimeSpan duration)
        {
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, now, seen) != seen)
            {
            }

            try
            {
                await Task.Delay(duration);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    [Theory]
    [InlineData(Block<int>.DefaultBoundedCapacity, false)]
    [InlineData(Block<int>.Unbounded, false)]
    [InlineData(Block<int>.DefaultBoundedCapacity, true)]
    [InlineData(Block<int>.Unbounded, true)]
    public async Task a_ten_worker_block_drains_its_waiting_items_in_parallel(int capacity, bool completeFirst)
    {
        const int workers = 10;
        var started = 0;
        var allBusy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new ConcurrencyProbe();
        var processed = 0;

        await using var block = new Block<int>(workers, capacity, async (item, _) =>
        {
            if (item < workers)
            {
                // Hold every worker on one of the first ten items, so the other ninety are still waiting at the latch
                if (Interlocked.Increment(ref started) == workers) allBusy.TrySetResult();
                await gate.Task;
            }
            else
            {
                await drained.RunAsync(TimeSpan.FromMilliseconds(20));
            }

            Interlocked.Increment(ref processed);
        });

        for (var i = 0; i < workers; i++) block.Post(i);
        await allBusy.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        for (var i = workers; i < 100; i++) block.Post(i);

        // The daemon's StopAndDrainAsync calls Complete() before WaitForCompletionAsync, AggregationRunner does not
        if (completeFirst) block.Complete();
        var completion = block.WaitForCompletionAsync();
        gate.SetResult();

        await completion.WaitAsync(Patience, TestContext.Current.CancellationToken);

        processed.ShouldBe(100);
        block.Count.ShouldBe(0u);

        // One at a time is what the old drain loop did
        drained.Max.ShouldBeGreaterThan(1);
    }

    [Theory]
    [InlineData(Block<int>.DefaultBoundedCapacity)]
    [InlineData(Block<int>.Unbounded)]
    public async Task two_callers_of_wait_for_completion_keep_a_one_worker_blocks_order(int capacity)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new ConcurrencyProbe();
        var order = new List<int>();

        await using var block = new Block<int>(1, capacity, async (item, _) =>
        {
            if (item == 0)
            {
                started.TrySetResult();
                await gate.Task;
            }

            await probe.RunAsync(TimeSpan.FromMilliseconds(1));
            lock (order) order.Add(item);
        });

        block.Post(0);
        await started.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        for (var i = 1; i < 50; i++) block.Post(i);

        var both = Task.WhenAll(block.WaitForCompletionAsync(), block.WaitForCompletionAsync());
        gate.SetResult();

        await both.WaitAsync(Patience, TestContext.Current.CancellationToken);

        probe.Max.ShouldBe(1);
        order.ShouldBe(Enumerable.Range(0, 50));
        block.Count.ShouldBe(0u);
    }

    [Fact]
    public async Task complete_alone_still_stops_the_readers_at_the_latch()
    {
        // Unchanged by jasperfx#1539: RetryBlock.Dispose() and WatchedObservable.Dispose() call only Complete(), as
        // "stop now". Only WaitForCompletionAsync runs what is left.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processed = 0;

        await using var block = new Block<int>(1, async (item, _) =>
        {
            if (item == 0)
            {
                started.TrySetResult();
                await gate.Task;
            }

            Interlocked.Increment(ref processed);
        });

        for (var i = 0; i < 20; i++) block.Post(i);
        await started.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        block.Complete();
        gate.SetResult();

        await Task.Delay(250, TestContext.Current.CancellationToken);

        processed.ShouldBe(1);
        block.Count.ShouldBe(19u);
    }
}
