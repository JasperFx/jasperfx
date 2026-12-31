using JasperFx.Core;
using JasperFx.Events.Projections.Switchovers;
using Shouldly;

namespace InMemoryEventStoreTests.Copies;

/// <summary>
///     jasperfx#1572: who started, switched and set the mode of a switchover, a time limit for a switch by itself, and a
///     change of the mode while a switch is under way.
/// </summary>
public class who_switches_and_until_when : CopiedTrips
{
    // Holds the copy's agent after the batch it is in, while the live shards go on
    private TaskCompletionSource? _copyHeld;

    public override async ValueTask DisposeAsync()
    {
        releaseTheCopy();
        await base.DisposeAsync();
    }

    private void holdTheCopy()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _copyHeld = held;
        theStore.CopyBatchCommitted = () => held.Task;
    }

    private void releaseTheCopy()
    {
        theStore.CopyBatchCommitted = null;
        _copyHeld?.TrySetResult();
    }

    private async Task aReadyCopyAsync(Action<SwitchoverOptions>? configure = null)
    {
        await StartNodeAndMoveAsync(4);
        await StartCopyAsync(configure);
        await WaitUntilReadyAsync();
    }

    [Fact]
    public async Task the_status_says_who_did_what()
    {
        await aReadyCopyAsync(x => x.Caller = "ann");

        var status = await StatusAsync();
        status.StartedBy.ShouldBe("ann");
        status.SwitchModeSetBy.ShouldBe("ann");
        status.SwitchModeSetAt.ShouldNotBeNull();

        ShouldHaveSucceeded(await TheCopies.SwitchAsync(TheName, caller: "bob"));
        status = await StatusAsync();
        status.SwitchedBy.ShouldBe("bob");
        status.LastAttempt!.RequestedBy.ShouldBe("bob");

        // Going back is a switch by itself, so a node asks for it
        ShouldHaveSucceeded(await TheCopies.SwitchBackAsync(TheName, caller: "carol"));
        status = await StatusAsync();
        status.StartedBy.ShouldBe("carol");
        status.SwitchModeSetBy.ShouldBe("carol");
        status.SwitchedBy.ShouldNotBeNull();
        status.SwitchedBy.ShouldNotBe("carol");
        status.LastAttempt!.RequestedBy.ShouldBe(status.SwitchedBy);
    }

    [Fact]
    public async Task without_a_name_it_is_the_machine_and_process()
    {
        await aReadyCopyAsync();
        (await StatusAsync()).StartedBy.ShouldBe($"{Environment.MachineName}/{Environment.ProcessId}");
    }

    [Fact]
    public async Task a_switch_by_itself_until_a_time_in_the_future()
    {
        await aReadyCopyAsync();

        ShouldHaveSucceeded(await TheCopies.SetSwitchModeAsync(TheName, ProjectionSwitchMode.WhenReady,
            until: DateTimeOffset.UtcNow.AddHours(1), caller: "dave"));
        await WaitForStateAsync(ProjectionCopyState.Switched);

        var record = (await RecordAsync())!;
        record.SwitchModeSetBy.ShouldBe("dave");
        record.SwitchedBy.ShouldNotBeNull();
        record.SwitchedBy.ShouldNotBe("dave");
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task after_the_time_it_waits_for_a_person_again()
    {
        await StartNodeAndMoveAsync(4);

        // Not ready while the time runs out
        holdTheCopy();
        await StartCopyAsync();
        var until = DateTimeOffset.UtcNow.AddSeconds(1);
        ShouldHaveSucceeded(await TheCopies.SetSwitchModeAsync(TheName, ProjectionSwitchMode.WhenReady, until: until,
            caller: "erin"));
        (await RecordAsync())!.WhenReadyUntil.ShouldBe(until);

        await WaitForAsync(async () => (await RecordAsync())!.SwitchMode == ProjectionSwitchMode.Held,
            "a node sets the mode back");

        releaseTheCopy();
        await WaitUntilReadyAsync();
        await Task.Delay(500);

        var status = await StatusAsync();
        status.State.ShouldBe(ProjectionCopyState.Building);
        status.SwitchMode.ShouldBe(ProjectionSwitchMode.Held);
        status.WhenReadyUntil.ShouldBe(until);
        status.SwitchModeSetBy.ShouldBe("erin");

        // A person can still switch
        ShouldHaveSucceeded(await TheCopies.SwitchAsync(TheName));
    }

    [Fact]
    public async Task a_start_with_a_time_limit()
    {
        await StartNodeAndMoveAsync(4);

        // The time has passed by the start: nothing is created
        var refused = (await TheCopies.StartAsync(TheName, new SwitchoverOptions
        {
            SwitchMode = ProjectionSwitchMode.WhenReady, WhenReadyUntil = DateTimeOffset.UtcNow.AddMinutes(-1)
        })).Single();
        refused.Succeeded.ShouldBeFalse();
        refused.Problems.Single().Code.ShouldBe(ProjectionCopyCodes.DeadlinePassed);
        (await RecordAsync()).ShouldBeNull();

        await Should.ThrowAsync<ArgumentException>(() => TheCopies.StartAsync(TheName,
            new SwitchoverOptions { WhenReadyUntil = DateTimeOffset.UtcNow.AddHours(1) }));

        var until = DateTimeOffset.UtcNow.AddHours(1);
        await StartCopyAsync(x =>
        {
            x.SwitchMode = ProjectionSwitchMode.WhenReady;
            x.WhenReadyUntil = until;
            x.Caller = "gina";
        });
        (await RecordAsync())!.WhenReadyUntil.ShouldBe(until);
        await WaitForStateAsync(ProjectionCopyState.Switched);
        (await RecordAsync())!.SwitchModeSetBy.ShouldBe("gina");
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task a_start_whose_time_runs_out_before_it_is_ready()
    {
        await StartNodeAndMoveAsync(4);
        holdTheCopy();
        var until = DateTimeOffset.UtcNow.AddSeconds(1);
        await StartCopyAsync(x =>
        {
            x.SwitchMode = ProjectionSwitchMode.WhenReady;
            x.WhenReadyUntil = until;
        });

        await WaitForAsync(async () => (await RecordAsync())!.SwitchMode == ProjectionSwitchMode.Held,
            "a node sets the mode back");
        releaseTheCopy();
        await WaitUntilReadyAsync();
        await Task.Delay(500);
        (await RecordAsync())!.State.ShouldBe(ProjectionCopyState.Building);
    }

    [Fact]
    public async Task a_time_that_has_passed_is_refused()
    {
        await aReadyCopyAsync();

        var result = (await TheCopies.SetSwitchModeAsync(TheName, ProjectionSwitchMode.WhenReady,
            until: DateTimeOffset.UtcNow.AddMinutes(-1))).Single();
        result.Succeeded.ShouldBeFalse();
        result.Problems.Single().Code.ShouldBe(ProjectionCopyCodes.DeadlinePassed);

        var record = (await RecordAsync())!;
        record.SwitchMode.ShouldBe(ProjectionSwitchMode.Held);
        record.WhenReadyUntil.ShouldBeNull();

        await Should.ThrowAsync<ArgumentException>(() => TheCopies.SetSwitchModeAsync(TheName, ProjectionSwitchMode.Held,
            until: DateTimeOffset.UtcNow.AddHours(1)));
    }

    public enum WhoSwitches { APerson, TheNodes }

    [Theory]
    [InlineData(WhoSwitches.APerson)]
    [InlineData(WhoSwitches.TheNodes)]
    public async Task a_change_of_the_mode_during_the_switch_does_not_stop_it(WhoSwitches who)
    {
        var before = who == WhoSwitches.APerson ? ProjectionSwitchMode.Held : ProjectionSwitchMode.WhenReady;
        var after = who == WhoSwitches.APerson ? ProjectionSwitchMode.WhenReady : ProjectionSwitchMode.Held;

        await StartNodeAndMoveAsync(4);

        var changed = new TaskCompletionSource<ProjectionSwitchoverResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        theStore.BeforeProjectionSwitch = async _ =>
        {
            theStore.BeforeProjectionSwitch = null;
            try
            {
                (await RecordAsync())!.State.ShouldBe(ProjectionCopyState.Switching);
                changed.SetResult((await TheCopies.SetSwitchModeAsync(TheName, after, caller: "frank")).Single());
            }
            catch (Exception e)
            {
                changed.SetException(e);
            }
        };

        await StartCopyAsync(x => x.SwitchMode = before);
        if (who == WhoSwitches.APerson)
        {
            await WaitUntilReadyAsync();
            ShouldHaveSucceeded(await TheCopies.SwitchAsync(TheName));
        }
        else
        {
            await WaitForStateAsync(ProjectionCopyState.Switched);
        }

        var change = await changed.Task.WaitAsync(Timeout);
        change.Succeeded.ShouldBeTrue(string.Join("; ", change.Problems));

        var record = (await RecordAsync())!;
        record.State.ShouldBe(ProjectionCopyState.Switched);
        record.SwitchMode.ShouldBe(after);
        record.SwitchModeSetBy.ShouldBe("frank");
        record.LastAttempt!.Switched.ShouldBeTrue();

        await MoveAsync();
        await WaitForTheLiveSideAsync();
        await AssertEveryEventCountedOnceAsync();
    }

    private sealed class ShiftedClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }

    [Fact]
    public async Task a_copy_that_does_not_catch_up_says_so()
    {
        var clock = new ShiftedClock();
        theStore.Events.TimeProvider = clock;
        await aReadyCopyAsync(x => x.MaxGap = 5);

        // The copy commits the batch it is in, and then stands still
        holdTheCopy();
        await MoveAsync();
        await WaitForTheLiveSideAsync();
        await MoveAsync(3);
        await WaitForTheLiveSideAsync();

        ProjectionCopyProblem? behind = null;
        await WaitForAsync(async () =>
        {
            behind = (await StatusAsync()).NotReady.SingleOrDefault(x => x.Code == ProjectionCopyCodes.Behind);
            return behind?.Count >= 15;
        }, "the copy is too far behind", () => behind?.Message ?? "");
        behind!.Message.ShouldBe($"The copy is {behind.Count} events behind, and 5 is the most for a switch.");

        // Some minutes later, and it is still as far behind
        clock.Offset = 6.Minutes();
        await WaitForAsync(async () =>
        {
            behind = (await StatusAsync()).NotReady.SingleOrDefault(x => x.Code == ProjectionCopyCodes.Behind);
            return behind?.Message.Contains("minutes ago") == true;
        }, "the status says how far behind it was", () => behind?.Message ?? "");

        behind!.Message.ShouldEndWith("minutes ago, so it isn't catching up.");
        var shard = (await StatusAsync()).Shards.Single();
        shard.EarlierGap.ShouldNotBeNull();
        shard.IsCatchingUp.ShouldBe(false);
        shard.LiveGap.ShouldBe(0);

        releaseTheCopy();
        await WaitUntilReadyAsync();
        (await StatusAsync()).Shards.Single().EarlierGap.ShouldBeNull();

        ShouldHaveSucceeded(await TheCopies.SwitchAsync(TheName));
        await AssertEveryEventCountedOnceAsync();
    }
}
