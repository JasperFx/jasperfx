using JasperFx.Blocks;
using Shouldly;

namespace CoreTests.Blocks;

// jasperfx#1400: on the bounded (channel) path, WaitForCompletionAsync runs the items the readers left behind once the
// block is latched, but only decremented Count when an item threw. Every leftover that ran successfully stayed counted,
// so a drained block reported work forever.
public class BlockBoundedDrainCountTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task count_is_zero_after_the_leftovers_of_a_completed_bounded_block_run()
    {
        var processed = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var block = new Block<int>(1, 100, async (_, _) =>
        {
            started.TrySetResult();
            await gate.Task;
            Interlocked.Increment(ref processed);
        });

        // The one reader takes the first item and waits on the gate, so the other three are left in the channel
        block.Post(0);
        await started.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        block.Post(1);
        block.Post(2);
        block.Post(3);

        // Latches the block: the reader stops after its current item, and the drain runs the three left behind
        var completion = block.WaitForCompletionAsync();
        gate.SetResult();

        await completion.WaitAsync(Patience, TestContext.Current.CancellationToken);

        processed.ShouldBe(4);
        block.Count.ShouldBe(0u);
    }
}
