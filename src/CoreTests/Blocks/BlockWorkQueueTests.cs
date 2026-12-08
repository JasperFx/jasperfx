using JasperFx.Blocks;
using Shouldly;

namespace CoreTests.Blocks;

// wolverine#6183. An unbounded block with several readers hands items over through its own queue: at most one reader
// searches at a time, a write wakes a parked reader only when nobody is searching, and readers pass wakes along. These
// pin down what that must never cost: an item stranded while a reader is parked, a slow item holding up the rest, or an
// item that waits on another item of the same block deadlocking.
public class BlockWorkQueueTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task items_posted_after_the_readers_park_are_all_processed()
    {
        var processed = 0;
        await using var block = new Block<int>(4, Block<int>.Unbounded, (_, _) =>
        {
            Interlocked.Increment(ref processed);
            return Task.CompletedTask;
        });

        for (var burst = 1; burst <= 20; burst++)
        {
            for (var i = 0; i < burst; i++)
            {
                block.Post(i);
            }

            var expected = burst * (burst + 1) / 2;
            await waitFor(() => Volatile.Read(ref processed) == expected);

            // Long enough for the searching reader to give up and every reader to park before the next burst
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        block.Count.ShouldBe(0u);
    }

    [Fact]
    public async Task a_slow_item_does_not_hold_up_the_items_behind_it()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var block = new Block<string>(4, Block<string>.Unbounded, async (item, _) =>
        {
            if (item == "slow")
            {
                slowStarted.TrySetResult();
                await release.Task;
            }
            else
            {
                fastDone.TrySetResult();
            }
        });

        block.Post("slow");
        await slowStarted.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        // Every other reader has had time to park
        await Task.Delay(50, TestContext.Current.CancellationToken);

        block.Post("fast");
        await fastDone.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        release.SetResult();
    }

    [Fact]
    public async Task an_item_that_waits_on_a_later_item_of_the_same_block_completes()
    {
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var block = new Block<string>(2, Block<string>.Unbounded, async (item, _) =>
        {
            if (item == "first")
            {
                await second.Task;
                firstDone.TrySetResult();
            }
            else
            {
                second.TrySetResult();
            }
        });

        block.Post("first");

        // The other reader parks while the first item waits
        await Task.Delay(20, TestContext.Current.CancellationToken);
        block.Post("second");

        await firstDone.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task every_item_from_many_writers_is_processed_once()
    {
        const int writers = 8;
        const int perWriter = 20_000;
        var seen = new int[writers * perWriter];

        await using var block = new Block<int>(6, Block<int>.Unbounded, (item, _) =>
        {
            Interlocked.Increment(ref seen[item]);
            return Task.CompletedTask;
        });

        await Task.WhenAll(Enumerable.Range(0, writers).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < perWriter; i++)
            {
                if (i % 2 == 0)
                {
                    block.Post(w * perWriter + i);
                }
                else
                {
                    await block.PostAsync(w * perWriter + i);
                }

                // Let the readers run dry now and then, so they park and have to be woken
                if (i % 5_000 == 0)
                {
                    await Task.Delay(2);
                }
            }
        }, TestContext.Current.CancellationToken)));

        await waitFor(() => block.Count == 0);

        seen.ShouldAllBe(x => x == 1);
    }

    [Fact]
    public async Task completing_releases_parked_readers()
    {
        var block = new Block<int>(4, Block<int>.Unbounded, (_, _) => Task.CompletedTask);
        block.Post(1);
        await waitFor(() => block.Count == 0);

        // Every reader parked
        await Task.Delay(50, TestContext.Current.CancellationToken);

        await block.WaitForCompletionAsync().WaitAsync(Patience, TestContext.Current.CancellationToken);
        await block.DisposeAsync();
    }

    [Fact]
    public async Task wait_for_completion_drains_what_the_readers_left()
    {
        var processed = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var block = new Block<int>(2, Block<int>.Unbounded, async (_, _) =>
        {
            await gate.Task;
            Interlocked.Increment(ref processed);
        });

        for (var i = 0; i < 10; i++)
        {
            block.Post(i);
        }

        var completion = block.WaitForCompletionAsync();
        gate.SetResult();

        await completion.WaitAsync(Patience, TestContext.Current.CancellationToken);

        processed.ShouldBe(10);
        block.Count.ShouldBe(0u);
    }

    private static async Task waitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The block did not get there in time");
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }
}
