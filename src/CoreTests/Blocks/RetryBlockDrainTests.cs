using JasperFx.Blocks;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace CoreTests.Blocks;

// jasperfx#1540: DrainAsync latches the block first, and a failed attempt's retry was a Post onto that block, which a
// latched block drops quietly. An item that failed during the drain got no further attempt and no "Discarding" line.
public class RetryBlockDrainTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly SpyLogger theLogger = new();

    private sealed class GatedHandler : IItemHandler<string>
    {
        private readonly int _failures;
        private int _attempts;

        public GatedHandler(int failures)
        {
            _failures = failures;
        }

        public TaskCompletionSource FirstAttemptStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Attempts => Volatile.Read(ref _attempts);
        public bool Delivered { get; private set; }

        public async Task ExecuteAsync(string message, CancellationToken cancellation)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            if (attempt == 1)
            {
                FirstAttemptStarted.TrySetResult();
                await ReleaseFirstAttempt.Task;
            }

            if (attempt <= _failures) throw new InvalidOperationException($"Attempt {attempt} failed");

            Delivered = true;
        }
    }

    // Leaves RetryWhileDraining at its default unless a test turns it off
    private RetryBlock<string> buildBlock(IItemHandler<string> handler) => new(handler, theLogger, CancellationToken.None)
    {
        MaximumAttempts = 3,
        Pauses = [1.Milliseconds(), 1.Milliseconds(), 1.Milliseconds()]
    };

    [Fact]
    public void retry_while_draining_is_on_by_default()
    {
        using var block = new RetryBlock<string>((_, _) => Task.CompletedTask, theLogger, CancellationToken.None);

        block.RetryWhileDraining.ShouldBeTrue();
    }

    [Fact]
    public async Task by_default_an_item_that_fails_once_during_the_drain_is_retried_in_place_and_delivered()
    {
        var handler = new GatedHandler(failures: 1);

        // RetryWhileDraining left at its default
        using var block = buildBlock(handler);

        block.Post("one");
        await handler.FirstAttemptStarted.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        // The drain latches the block while the first attempt is in flight, so its retry comes after the latch
        var drain = block.DrainAsync();
        handler.ReleaseFirstAttempt.SetResult();

        await drain.WaitAsync(Patience, TestContext.Current.CancellationToken);

        handler.Attempts.ShouldBe(2);
        handler.Delivered.ShouldBeTrue();
    }

    [Fact]
    public async Task an_item_that_always_fails_during_the_drain_is_tried_maximum_attempts_times_and_logged_as_discarded()
    {
        var handler = new GatedHandler(failures: int.MaxValue);
        using var block = buildBlock(handler);

        block.Post("one");
        await handler.FirstAttemptStarted.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        var drain = block.DrainAsync();
        handler.ReleaseFirstAttempt.SetResult();

        await drain.WaitAsync(Patience, TestContext.Current.CancellationToken);

        handler.Attempts.ShouldBe(3);
        handler.Delivered.ShouldBeFalse();
        theLogger.Messages[LogLevel.Information].ShouldContain("Discarding message one after 3 attempts");
    }

    [Fact]
    public async Task retry_while_draining_can_be_turned_off_so_a_failure_during_the_drain_is_given_up_and_logged()
    {
        // For a block with MaximumAttempts = int.MaxValue, which must not keep its drain waiting through an outage
        var handler = new GatedHandler(failures: 1);
        using var block = buildBlock(handler);
        block.RetryWhileDraining = false;

        block.Post("one");
        await handler.FirstAttemptStarted.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        var drain = block.DrainAsync();
        handler.ReleaseFirstAttempt.SetResult();

        await drain.WaitAsync(Patience, TestContext.Current.CancellationToken);

        handler.Attempts.ShouldBe(1);
        handler.Delivered.ShouldBeFalse();
        theLogger.Messages[LogLevel.Information].ShouldContain("Discarding message one after 1 attempts");
    }

    [Fact]
    public async Task post_async_on_a_drained_block_still_retries_a_failed_first_attempt()
    {
        var handler = new GatedHandler(failures: 1);
        handler.ReleaseFirstAttempt.SetResult();
        using var block = buildBlock(handler);

        await block.DrainAsync();

        await block.PostAsync("one");

        handler.Attempts.ShouldBe(2);
        handler.Delivered.ShouldBeTrue();
    }

    [Fact]
    public async Task a_retry_refused_by_a_disposed_block_is_logged_as_discarded()
    {
        var handler = new GatedHandler(failures: int.MaxValue);
        var block = buildBlock(handler);

        block.Post("one");
        await handler.FirstAttemptStarted.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);

        // Dispose() is Complete() alone: "stop now", so the item is given up rather than retried, but not in silence
        block.Dispose();
        handler.ReleaseFirstAttempt.SetResult();

        var tries = 0;
        while (tries++ < 100 && !theLogger.Messages[LogLevel.Information].Any())
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        handler.Attempts.ShouldBe(1);
        theLogger.Messages[LogLevel.Information].ShouldContain("Discarding message one after 1 attempts");
    }
}
