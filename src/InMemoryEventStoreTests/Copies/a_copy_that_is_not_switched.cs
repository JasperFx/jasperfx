using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Switchovers;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;

namespace InMemoryEventStoreTests.Copies;

/// <summary>jasperfx#1572: what stops a switch, and that the live shards go on as if nothing had happened.</summary>
public class a_copy_that_is_not_switched : CopiedTrips
{
    protected override void Configure(InMemoryProjectionGraph projections)
    {
        projections.Errors.ApplyErrors = ProjectionErrorAction.Park;
        base.Configure(projections);
    }

    private async Task aReadyCopyAsync(Action<SwitchoverOptions>? configure = null)
    {
        await StartNodeAndMoveAsync(4);
        await StartCopyAsync(configure);
        await WaitUntilReadyAsync();
    }

    [Fact]
    public async Task it_waits_for_a_person_by_default()
    {
        await aReadyCopyAsync();
        await Task.Delay(1500);

        (await RecordAsync())!.State.ShouldBe(ProjectionCopyState.Building);
        var status = await StatusAsync();
        status.ReadyFor!.Value.ShouldBeGreaterThan(1.Seconds());

        // The live shard has caught up, and the copy was never too far behind for minutes
        status.Shards.Single().LiveGap.ShouldBe(0);
        status.Shards.Single().EarlierGap.ShouldBeNull();
    }

    [Fact]
    public async Task the_store_refuses()
    {
        await aReadyCopyAsync();
        theStore.DuringProjectionSwitch = (_, _) => throw new InvalidOperationException("no lock");

        var refused = await SwitchAsync();
        refused.Succeeded.ShouldBeFalse();
        refused.Problems.Single().Code.ShouldBe(ProjectionCopyCodes.Error);
        refused.State.ShouldBe(ProjectionCopyState.Building);

        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();

        theStore.DuringProjectionSwitch = null;
        await WaitUntilReadyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task every_node_is_down_until_the_time_is_up()
    {
        await aReadyCopyAsync(x =>
        {
            x.CatchUpTimeout = 100.Milliseconds();
            x.SwitchTimeout = 100.Milliseconds();
        });
        foreach (var node in Nodes) Crash(node);

        var record = (await RecordAsync())!;
        var now = (await TheStorage.FetchAsync(default)).Now;
        (await TheStorage.TryUpdateAsync(record.Begin(now, "a test"), default)).ShouldBeTrue();
        await Task.Delay(300);

        await StartNodeAsync();
        await WaitForStateAsync(ProjectionCopyState.Building);
        (await RecordAsync())!.LastAttempt!.Problems.Single().Code.ShouldBe(ProjectionCopyCodes.TimedOut);

        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task no_shard_starts_while_the_tables_are_switched()
    {
        await aReadyCopyAsync();
        var node = Nodes.Single();
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        theStore.DuringProjectionSwitch = async (_, isLast) =>
        {
            if (isLast) return;
            inside.TrySetResult();
            await goOn.Task;
        };

        // Before the store's gate is taken, because this store lets nobody read during a switch
        var switching = SwitchAsync();
        await inside.Task.WaitAsync(Timeout);

        var shard = new ShardName("Trips", ShardName.All, 1);
        node.IsRebuilding(shard).ShouldBeTrue();
        var refusal = await Should.ThrowAsync<ShardStartException>(() => node.StartAgentAsync(shard, default));
        refusal.Reason.ShouldBe(ShardStartFailureReason.Switching);

        goOn.SetResult();
        (await switching).Succeeded.ShouldBeTrue();
        await WaitForAsync(() => Task.FromResult(!node.IsRebuilding(shard) && node.CurrentAgents().Any()),
            "the live shard is back");

        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task an_abandoned_copy_leaves_nothing_behind()
    {
        await aReadyCopyAsync();
        ShouldHaveSucceeded(await TheCopies.AbandonAsync(TheName));
        await WaitForStateAsync(null);

        (await TheDatabase.FetchProjectionPositionsAsync("Trips~copy")).ShouldBeEmpty();
        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();

        // And another one can be started
        await StartCopyAsync();
        await WaitUntilReadyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task going_back_can_be_given_up()
    {
        await aReadyCopyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();

        // Held by a document that only the retired tables have
        var deleted = theTrips[0];
        await using (var session = theStore.LightweightSession())
        {
            session.Delete<CopiedTrip>(deleted);
            await session.SaveChangesAsync();
        }

        var back = (await TheCopies.SwitchBackAsync(TheName)).Single();
        back.Succeeded.ShouldBeFalse();
        back.Problems.Single().Code.ShouldBe(ProjectionCopyCodes.DocumentsOnlyInCopy);
        back.Problems.Single().Count.ShouldBe(1);

        ShouldHaveSucceeded(await TheCopies.AbandonAsync(TheName));
        var record = (await RecordAsync())!;
        record.State.ShouldBe(ProjectionCopyState.Switched);
        record.Direction.ShouldBe(ProjectionCopyDirection.Forward);
        (await LoadAsync<CopiedTrip>(deleted)).ShouldBeNull();
    }

    [Fact]
    public async Task a_switch_by_itself_waits_for_a_person_when_documents_would_come_back()
    {
        await StartNodeAndMoveAsync(4);
        await using (var session = theStore.LightweightSession())
        {
            session.Delete<CopiedTrip>(theTrips[0]);
            await session.SaveChangesAsync();
        }

        await StartCopyAsync(x => x.SwitchMode = ProjectionSwitchMode.WhenReady);
        await WaitUntilReadyAsync();
        await Task.Delay(1500);

        var status = await StatusAsync();
        status.State.ShouldBe(ProjectionCopyState.Building);
        status.Notices.Single(x => x.NeedsPerson).Code.ShouldBe(ProjectionCopyCodes.DocumentsOnlyInCopy);

        // The person knows better
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task parked_identities_stop_it_and_a_replay_makes_it_ready_again()
    {
        await aReadyCopyAsync();
        var trip = theTrips[0];
        theProjection.Poisoned[trip] = true;
        await AppendAsync(trip, new TripPoisoned());

        // The copy can't apply it either, and tries again
        await WaitForAsync(async () => (await StatusAsync()).NotReady.Any(x => x.Code == ProjectionCopyCodes.ParkedIdentities),
            "the parked identity is in the status");
        var status = await StatusAsync();
        status.Ready.ShouldBeFalse();
        status.Shards.Single().ParkedCount.ShouldBe(1);
        var problem = status.NotReady.First(x => x.Code == ProjectionCopyCodes.ParkedIdentities);
        problem.Count.ShouldBe(1);
        problem.Shard.ShouldBe(status.Shards.Single().Shard);
        problem.Message.ShouldContain("Replay or discard");

        var refused = await SwitchAsync();
        refused.Succeeded.ShouldBeFalse();
        refused.Problems.ShouldContain(x => x.Code == ProjectionCopyCodes.ParkedIdentities);
        (await RecordAsync())!.LastAttempt.ShouldBeNull();

        var copy = (await RecordAsync())!.CopyId;
        theProjection.Poisoned.Clear();
        await Nodes.Single().ReplayParkedIdentitiesAsync("Trips", null, ParkedSelection.All, default);

        await WaitUntilReadyAsync();
        (await RecordAsync())!.CopyId.ShouldBe(copy);
        await switchWhenTheCopyRunsAgainAsync();
        await AssertEveryEventCountedOnceAsync();
    }

    // The copy failed at the same event. Its node notices that at its next look, and a switch that comes before it is
    // given up because the copy doesn't run. The live shard goes on, and the copy is started again.
    private async Task switchWhenTheCopyRunsAgainAsync()
    {
        var result = await SwitchAsync();
        if (!result.Succeeded)
        {
            result.Problems.Select(x => x.Code).ShouldBe([ProjectionCopyCodes.CopyNotRunning]);
            await WaitForAsync(async () => (await StatusAsync()).Shards.Single().Gap == 0, "the copy is past the event");
            await WaitUntilReadyAsync();
            result = await SwitchAsync();
        }

        result.Succeeded.ShouldBeTrue(string.Join("; ", result.Problems));
    }

    [Fact]
    public async Task discarding_the_last_parked_identity_makes_it_ready_too()
    {
        await aReadyCopyAsync();
        var trip = theTrips[0];
        theProjection.Poisoned[trip] = true;
        await AppendAsync(trip, new TripPoisoned());
        await WaitForAsync(async () => (await StatusAsync()).NotReady.Any(x => x.Code == ProjectionCopyCodes.ParkedIdentities),
            "the parked identity is in the status");

        await Nodes.Single().DiscardParkedIdentityAsync("Trips", null, trip, default);
        theProjection.Poisoned.Clear();

        await WaitUntilReadyAsync();
        (await LoadAsync<CopiedTrip>(trip))!.Sequences.ShouldNotContain(SequencesOf(trip, typeof(TripPoisoned)).Single());
        await switchWhenTheCopyRunsAgainAsync();

        // The copy did not skip it, so now the document has it
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task the_health_checks_see_only_the_live_side()
    {
        await aReadyCopyAsync();
        theProjection.Poisoned[theTrips[0]] = true;
        await AppendAsync(theTrips[0], new TripPoisoned());
        await WaitForAsync(async () => (await StatusAsync()).NotReady.Any(x => x.Code == ProjectionCopyCodes.ParkedIdentities),
            "the parked identity is in the status");

        // The copy failed at the same event, or is about to
        var parked = await new ParkedIdentityHealthCheck(
                _ => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([TheDatabase]),
                _ => ValueTask.FromResult<IReadOnlyList<IProjectionDaemon>>([Nodes.Single()]))
            .CheckHealthAsync(new HealthCheckContext());
        parked.Status.ShouldBe(HealthStatus.Degraded);
        parked.Description!.ShouldStartWith("1 projection identity is parked");
        parked.Description!.ShouldNotContain("~copy");

        (await HighWaterMarkHealthCheck.ObserveFromProgressionAsync(TheDatabase, default))
            .Single().ShardName.ShouldBe(ShardState.HighWaterMark);
    }

    [Fact]
    public async Task an_identity_that_is_parked_between_the_check_and_the_pause()
    {
        await aReadyCopyAsync();
        var trip = theTrips[0];

        // The request is checked and written, and the shard parks before its home sees it
        theProjection.Poisoned[trip] = true;
        await AppendAsync(trip, new TripPoisoned());
        await WaitForAsync(async () => (await TheDatabase.FetchParkedCountsAsync(null)).Count == 1, "it is parked");
        await WaitForAsync(async () =>
        {
            var snapshot = await TheStorage.FetchAsync(default);
            return await TheStorage.TryUpdateAsync(snapshot.Find(TheName, 1)!.Begin(snapshot.Now, "a test"), default);
        }, "the switch began");

        await WaitForStateAsync(ProjectionCopyState.Building);
        var attempt = (await RecordAsync())!.LastAttempt!;
        attempt.Switched.ShouldBeFalse();
        attempt.Problems.ShouldContain(x => x.Code == ProjectionCopyCodes.ParkedIdentities && x.Count == 1);

        theProjection.Poisoned.Clear();
        await WaitForAsync(() => Task.FromResult(Nodes.Single().CurrentAgents().Any()), "the live shard is back");
        await Nodes.Single().ReplayParkedIdentitiesAsync("Trips", null, ParkedSelection.All, default);
        await MoveAsync();
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task a_rebuild_in_place_is_refused_while_it_is_built()
    {
        await aReadyCopyAsync();
        var refusal = await Should.ThrowAsync<InvalidOperationException>(() =>
            Nodes.Single().RebuildProjectionAsync("Trips", default));
        refusal.Message.ShouldContain("Abandon the switchover first");

        await MoveAsync();
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task nobody_waits_for_the_rows_of_retired_tables()
    {
        await aReadyCopyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();

        await TheDatabase.WaitForNonStaleProjectionDataAsync(5.Seconds());
        await Nodes.Single().WaitForNonStaleData(5.Seconds());
        (await TheDatabase.AllProjectionProgress()).ShouldNotContain(x => x.ShardName.Contains("~copy"));
        Nodes.Single().CurrentAgents().ShouldAllBe(x => !x.Name.IsCopy);

        var retired = (await TheDatabase.FetchProjectionPositionsAsync("Trips~copy")).Single();
        retired.Sequence.ShouldBeLessThan(theStore.HighestEventSequence());
    }

    [Fact]
    public async Task a_shard_that_nobody_runs_stops_it()
    {
        await aReadyCopyAsync();
        await Nodes.Single().StopAgentAsync("Trips:All");

        await WaitForAsync(async () => !(await StatusAsync()).Ready, "the shard is missed");
        (await StatusAsync()).NotReady.Single().Shard.ShouldBe("Trips:All");
        (await SwitchAsync()).Succeeded.ShouldBeFalse();
    }

    [Fact]
    public async Task a_node_that_missed_the_switch_starts_its_shard_again()
    {
        await MoveAsync(4);

        // This one looks for a copy once an hour
        var polling = theStore.Projections.SwitchoverPolling;
        polling.Idle = 1.Hours();
        var late = await StartNodeAsync();
        await WaitForTheLiveSideAsync();
        await Task.Delay(200);

        polling.Idle = 100.Milliseconds();
        (await TheStorage.CreateAsync(new ProjectionCopyRecord
        {
            ProjectionName = "Trips", Version = 1, CopyId = Guid.NewGuid(), SwitchMode = ProjectionSwitchMode.WhenReady,
            Definition = DefinitionJson()
        }, default)).Ok.ShouldBeTrue();
        await SpoilTheLiveDocumentsAsync<CopiedTrip>();

        await StartNodeAsync();
        await WaitForStateAsync(ProjectionCopyState.Switched);

        // Both run the shard now, as after a split brain. The late one has the old documents in its cache.
        await MoveAsync(4);
        await AssertEveryEventCountedOnceAsync();
        await AssertTheDocumentsAreAsync(old: false);
    }

    [Fact]
    public async Task events_that_the_copy_skips_need_a_person()
    {
        theStore.Projections.Errors.ApplyErrors = ProjectionErrorAction.Skip;
        await StartNodeAndMoveAsync(2);
        await AppendAsync(theTrips[0], new TripPoisoned());
        await WaitForTheLiveSideAsync();

        // It worked for the live side, and doesn't with the new code
        theProjection.Poisoned[theTrips[0]] = true;
        await StartCopyAsync(x => x.SwitchMode = ProjectionSwitchMode.WhenReady);
        await WaitUntilReadyAsync();
        await Task.Delay(1500);

        var status = await StatusAsync();
        status.State.ShouldBe(ProjectionCopyState.Building);
        status.Shards.Single().SkippedByCopy.ShouldBe(1);
        status.Shards.Single().SkippedByLive.ShouldBe(0);
        status.Notices.Single(x => x.NeedsPerson).Code.ShouldBe(ProjectionCopyCodes.SkippedEvents);

        (await SwitchAsync()).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public async Task a_build_with_another_definition_does_not_build_it()
    {
        await StartNodeAndMoveAsync(2);
        await StartCopyAsync();
        await WaitUntilReadyAsync();

        await WaitForAsync(async () => await TheStorage.TryUpdateAsync((await RecordAsync())! with
        {
            Definition = OtherDefinition()
        }, default), "the record asks for another definition");

        await WaitForAsync(async () => (await StatusAsync()).NotReady.Any(x => x.Code == ProjectionCopyCodes.DefinitionDiffers),
            "the node has another one");
        (await SwitchAsync()).Succeeded.ShouldBeFalse();

        ShouldHaveSucceeded(await TheCopies.AcceptDefinitionAsync(TheName));
        await WaitUntilReadyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await AssertEveryEventCountedOnceAsync();
    }
}
