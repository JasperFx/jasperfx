using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Switchovers;
using Shouldly;

namespace InMemoryEventStoreTests.Copies;

/// <summary>
/// jasperfx#1572: every event has its side effects exactly once, whether it was appended before the copy, while it was
/// built, during the pause or after the switch. The same facts for one shard, for four, and for a composite.
/// </summary>
public abstract class switching_to_a_copy : CopiedTrips
{
    [Fact]
    public async Task events_before_during_and_after()
    {
        await StartNodeAndMoveAsync(4);
        await SpoilTheLiveDocumentsAsync<CopiedTrip>();

        await StartCopyAsync();
        await MoveAsync(4);
        await WaitUntilReadyAsync();
        await WaitForTheLiveSideAsync();
        await AssertTheDocumentsAreAsync(old: true);

        // While the live shards are held
        theStore.DuringProjectionSwitch = async (request, isLast) =>
        {
            if (!isLast) return;
            foreach (var trip in theTrips)
            {
                // The gate is held here, so this one only gets in after the switch. It is another client's, which knows
                // nothing of the commit that this flow is in
                using (ExecutionContext.SuppressFlow()) _ = Task.Run(() => AppendAsync(trip, new TripMoved(1)));
            }

            await Task.Yield();
        };

        var result = await SwitchAsync();
        result.Succeeded.ShouldBeTrue(string.Join("; ", result.Problems));
        result.State.ShouldBe(ProjectionCopyState.Switched);

        await WaitForAsync(() => Task.FromResult(theTrips.All(x => SequencesOf(x, typeof(TripMoved)).Length == 9)),
            "the events of the pause are there");
        await MoveAsync(4);

        await AssertEveryEventCountedOnceAsync();
        await AssertTheDocumentsAreAsync(old: false);
    }

    [Fact]
    public async Task events_that_never_stop_and_a_switch_by_itself()
    {
        await StartNodeAndMoveAsync(4);

        await WhileAppendingAsync(async () =>
        {
            await StartCopyAsync(x => x.SwitchMode = ProjectionSwitchMode.WhenReady);
            await WaitForStateAsync(ProjectionCopyState.Switched);
            await Task.Delay(100);
        });

        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task there_and_back_while_events_never_stop()
    {
        await StartNodeAndMoveAsync(2);
        await SpoilTheLiveDocumentsAsync<CopiedTrip>();

        await WhileAppendingAsync(async () =>
        {
            await StartCopyAsync();
            await WaitUntilReadyAsync();
            (await SwitchAsync()).Succeeded.ShouldBeTrue();
            await Task.Delay(100);

            ShouldHaveSucceeded(await TheCopies.SwitchBackAsync(TheName));
            var record = (await RecordAsync())!;
            record.State.ShouldBe(ProjectionCopyState.Switched);
            record.Direction.ShouldBe(ProjectionCopyDirection.Back);
        });

        await AssertEveryEventCountedOnceAsync();
        await AssertTheDocumentsAreAsync(old: true);

        ShouldHaveSucceeded(await TheCopies.DropRetiredAsync(TheName));
        await WaitForStateAsync(null);
        await MoveAsync();
        await AssertEveryEventCountedOnceAsync();
    }

    public enum When
    {
        WhileItBuilds,
        BeforeTheSwitchChangesAnything,
        BeforeTheSwitchCommits,
        AfterTheSwitchCommitted
    }

    [Theory]
    [InlineData(When.WhileItBuilds)]
    [InlineData(When.BeforeTheSwitchChangesAnything)]
    [InlineData(When.BeforeTheSwitchCommits)]
    [InlineData(When.AfterTheSwitchCommitted)]
    public async Task the_node_crashes_and_another_one_goes_on(When when)
    {
        var node = await StartNodeAndMoveAsync(4);
        var crashed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void crash()
        {
            Crash(node);
            theStore.DuringProjectionSwitch = null;
            theStore.AfterProjectionSwitch = null;
            crashed.TrySetResult();
            throw new InvalidOperationException("The node is gone");
        }

        switch (when)
        {
            case When.BeforeTheSwitchChangesAnything:
                theStore.DuringProjectionSwitch = (_, isLast) =>
                {
                    if (!isLast) crash();
                    return Task.CompletedTask;
                };
                break;
            case When.BeforeTheSwitchCommits:
                theStore.DuringProjectionSwitch = (_, isLast) =>
                {
                    if (isLast) crash();
                    return Task.CompletedTask;
                };
                break;
            case When.AfterTheSwitchCommitted:
                theStore.AfterProjectionSwitch = _ =>
                {
                    crash();
                    return Task.CompletedTask;
                };
                break;
        }

        await StartCopyAsync(x => x.SwitchMode = ProjectionSwitchMode.WhenReady);
        if (when == When.WhileItBuilds)
        {
            Crash(node);
            crashed.SetResult();
        }

        await crashed.Task.WaitAsync(Timeout);
        await StartNodeAndMoveAsync(4);

        await WaitForStateAsync(ProjectionCopyState.Switched);
        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();
    }
}

public class switching_one_shard : switching_to_a_copy;

public class switching_four_shards : switching_to_a_copy
{
    protected override void Configure(InMemoryProjectionGraph projections)
    {
        theProjection.Options.ShardCount = 4;
        base.Configure(projections);
    }
}

/// <summary>The copy's documents are built one identity at a time, and from there it follows event by event.</summary>
public class switching_a_copy_that_is_built_by_identity : switching_to_a_copy
{
    protected override void Configure(InMemoryProjectionGraph projections)
    {
        theProjection.Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        theProjection.Options.RebuildByIdentityPageSize = 2;
        base.Configure(projections);
    }

    private static readonly ShardName _copy = new ShardName("Trips", ShardName.All, 1).ForCopy();

    [Fact]
    public async Task the_plan_is_the_copys_and_goes_with_it()
    {
        await StartNodeAndMoveAsync(4);
        var position = theStore.HighestEventSequence();

        await StartCopyAsync();
        await WaitUntilReadyAsync();

        var plan = (await TheDatabase.ReadRebuildByIdentityStatusAsync(_copy, default)).ShouldNotBeNull();
        plan.State.ShouldBe(RebuildByIdentityState.Completed);
        plan.Completed.ShouldBe(5);
        plan.Ceiling.ShouldBe(position);
        (await TheDatabase.ReadRebuildByIdentityStatusAsync(_copy.ForLive(), default)).ShouldBeNull();

        ShouldHaveSucceeded(await TheCopies.AbandonAsync(TheName));
        await WaitForStateAsync(null);
        (await TheDatabase.ReadRebuildByIdentityStatusAsync(_copy, default)).ShouldBeNull();
    }

    [Fact]
    public async Task an_identity_that_fails_stops_it_and_it_goes_on_from_there()
    {
        await StartNodeAndMoveAsync(2);
        await AppendAsync(theTrips[2], new TripPoisoned());
        await WaitForTheLiveSideAsync();
        theProjection.Poisoned[theTrips[2]] = true;

        await StartCopyAsync();
        await WaitForAsync(async () => (await StatusAsync()).Shards.SingleOrDefault()?.Problem != null, "the copy failed");

        // Not ready for a switch, and the live shard goes on
        (await StatusAsync()).Ready.ShouldBeFalse();
        await MoveAsync(2);
        await WaitForTheLiveSideAsync();

        theProjection.Poisoned.Clear();
        await WaitUntilReadyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();
    }
}

public class switching_a_composite : switching_to_a_copy
{
    protected override string TheName => "Everything";

    protected override void Configure(InMemoryProjectionGraph projections)
    {
        var composite = new CompositeProjection<IInMemoryDocumentSession, IInMemoryQuerySession>("Everything") { Version = 1 };
        theProjection.Lifecycle = ProjectionLifecycle.Async;
        composite.StageFor(1).Add(theProjection);
        composite.StageFor(2).Add(new CopiedTotalProjection { Lifecycle = ProjectionLifecycle.Async });
        projections.Add(composite, ProjectionLifecycle.Async);
    }

    [Fact]
    public async Task every_member_is_switched_at_once_and_has_its_own_side_effects()
    {
        await StartNodeAndMoveAsync(4);
        await SpoilTheLiveDocumentsAsync<CopiedTrip>();
        await SpoilTheLiveDocumentsAsync<CopiedTotal>();

        await StartCopyAsync();
        (await RecordAsync())!.Members.Select(x => x.Name).ShouldBe(["Trips", "Totals"], ignoreOrder: true);
        await WaitUntilReadyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await MoveAsync(4);

        await AssertEveryEventCountedOnceAsync();
        await AssertTheDocumentsAreAsync(old: false);
        Reported("Totals").ShouldBe(Reported("Trips"));
        foreach (var trip in theTrips)
        {
            var total = (await LoadAsync<CopiedTotal>(trip))!;
            total.IsOld.ShouldBeFalse();
            total.Sequences.ShouldBe(SequencesOf(trip, typeof(TripMoved)));
        }

        // One generation for the composite and its members
        var shard = new ShardName("Everything", ShardName.All, 1);
        (await TheStorage.ReadGenerationAsync(shard, default)).ShouldBe(1);
        (await TheStorage.ReadGenerationAsync(new ShardName("Totals", ShardName.All, 1), default)).ShouldBe(1);
    }
}
