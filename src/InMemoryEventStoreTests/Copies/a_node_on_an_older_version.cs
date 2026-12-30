using JasperFx;
using JasperFx.Core;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.Projections.Switchovers;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace InMemoryEventStoreTests.Copies;

/// <summary>
/// jasperfx#1572: a node on a version from before switchovers, or with the feature off, that runs the same projection in
/// the same database. It never reads the record of a switchover, so nothing can ask it to stop.
/// </summary>
public class a_node_on_an_older_version : CopiedTrips
{
    private readonly List<IProjectionDaemon> _oldNodes = [];

    private async Task<IProjectionDaemon> startOldNodeAsync()
    {
        var node = await theStore.ForOlderVersion().BuildProjectionDaemonAsync(logger: NullLogger.Instance);
        _oldNodes.Add(node);
        await node.StartAllAsync();
        return node;
    }

    private static async Task stopOldNodeAsync(IProjectionDaemon node)
    {
        await node.StopAllAsync();
        node.Dispose();
    }

    private async Task aReadyCopyAsync()
    {
        await StartNodeAndMoveAsync(4);
        await SpoilTheLiveDocumentsAsync<CopiedTrip>();
        await StartCopyAsync();
        await WaitUntilReadyAsync();
    }

    [Fact]
    public async Task it_goes_on_while_nobody_builds_the_copy()
    {
        var old = await startOldNodeAsync();
        await MoveAsync();
        await WaitForTheLiveSideAsync();
        await StartCopyAsync();
        await MoveAsync(3);

        await AssertEveryEventCountedOnceAsync();
        (await StatusAsync()).NotReady.ShouldContain(x => x.Code == ProjectionCopyCodes.NotReported);
        var refused = await SwitchAsync();
        refused.Succeeded.ShouldBeFalse();
        refused.Problems.ShouldContain(x => x.Code == ProjectionCopyCodes.NotReported && x.Shard == "Trips:All");

        // The deployment goes on, and the new node takes the shard over
        await stopOldNodeAsync(old);
        await StartNodeAsync();
        await WaitUntilReadyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task it_takes_the_shard_over_when_the_copy_is_ready()
    {
        await aReadyCopyAsync();
        await StopNodeAsync(Nodes.Single());
        var old = await startOldNodeAsync();
        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();
        await AssertTheDocumentsAreAsync(old: true);

        await WaitForAsync(async () => !(await StatusAsync()).Ready, "the reports of the stopped node are too old");
        (await SwitchAsync()).Succeeded.ShouldBeFalse();
        await MoveAsync();
        await AssertEveryEventCountedOnceAsync();

        await stopOldNodeAsync(old);
        await StartNodeAsync();
        await WaitUntilReadyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await AssertTheDocumentsAreAsync(old: false);
        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task it_stands_still_through_the_switch_and_then_writes()
    {
        await aReadyCopyAsync();

        // Two nodes that both believe they run the shard. This one has read its position and waits for events.
        var old = await startOldNodeAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await StopNodeAsync(Nodes.Single());
        var position = theStore.ProgressionFor("Trips:All");
        var sent = theOutbox.Sent.Count;

        await MoveAsync(2);
        await WaitForAsync(() => Task.FromResult(old.CurrentAgents().All(x => x.Status != AgentStatus.Running)),
            "the old node was refused");

        // It wrote nothing, had no side effects, and doesn't get any further when it is started again
        await old.StartAllAsync();
        await Task.Delay(300);
        theStore.ProgressionFor("Trips:All").ShouldBe(position);
        theOutbox.Sent.Count.ShouldBe(sent);
        await AssertTheDocumentsAreAsync(old: false);

        // The events wait for a node that knows of the switch
        await stopOldNodeAsync(old);
        await StartNodeAsync();
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task it_can_take_over_after_the_protection_was_removed()
    {
        await aReadyCopyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await MoveAsync();

        var refused = (await TheCopies.RemoveProtectionAsync()).Single();
        refused.IsProtected.ShouldBe(true);
        refused.Problems.Single().Projection.ShouldBe("Trips");

        ShouldHaveSucceeded(await TheCopies.DropRetiredAsync(TheName));
        await WaitForStateAsync(null);
        (await TheCopies.ReadProtectionAsync()).Single().IsProtected.ShouldBe(true);
        var removed = (await TheCopies.RemoveProtectionAsync()).Single();
        removed.Problems.ShouldBeEmpty();
        removed.IsProtected.ShouldBe(false);
        await StopNodeAsync(Nodes.Single());

        // The rollback, with events from before it and after
        await MoveAsync();
        var old = await startOldNodeAsync();
        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();
        await stopOldNodeAsync(old);

        // And the next switch brings it back
        await StartNodeAsync();
        await StartCopyAsync();
        await WaitUntilReadyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        (await TheCopies.ReadProtectionAsync()).Single().IsProtected.ShouldBe(true);
        await MoveAsync();
        await AssertEveryEventCountedOnceAsync();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task it_writes_during_the_switch(int _)
    {
        await aReadyCopyAsync();
        var old = await startOldNodeAsync();

        // Either one of the two gets each batch in, and the switch comes in between or is refused
        await WhileAppendingAsync(async () =>
        {
            await SwitchAsync();
            await Task.Delay(100);
        });

        await stopOldNodeAsync(old);
        await StopNodeAsync(Nodes.Single());
        await StartNodeAsync();
        await AssertEveryEventCountedOnceAsync();

        if ((await RecordAsync())!.State == ProjectionCopyState.Building)
        {
            await WaitUntilReadyAsync();
            (await SwitchAsync()).Succeeded.ShouldBeTrue();
        }

        await AssertTheDocumentsAreAsync(old: false);
        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task it_rebuilds_in_place_while_the_copy_is_built()
    {
        await aReadyCopyAsync();
        await StopNodeAsync(Nodes.Single());

        // Nothing tells it that this is refused elsewhere
        var old = await startOldNodeAsync();
        await old.RebuildProjectionAsync("Trips", default);
        await stopOldNodeAsync(old);
        await SpoilTheLiveDocumentsAsync<CopiedTrip>();

        await StartNodeAsync();
        await MoveAsync();
        await AssertEveryEventCountedOnceAsync();
        await WaitUntilReadyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await AssertTheDocumentsAreAsync(old: false);
        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public void the_report_of_a_later_version_can_be_read()
    {
        var report = new ProjectionCopyShard
        {
            ProjectionName = "Trips", Version = 1, ShardIdentity = "Trips:All", Stage = ProjectionCopyStage.BuildingByIdentity
        };
        ProjectionCopyShard.FromJson(report.ToJson()).Stage.ShouldBe(ProjectionCopyStage.BuildingByIdentity);

        var later = report.ToJson().Replace("\"BuildingByIdentity\"", "\"SomethingNew\"").Replace("{", "{\"extra\":1,");
        ProjectionCopyShard.FromJson(later).Stage.ShouldBe(ProjectionCopyStage.Waiting);
    }
}
