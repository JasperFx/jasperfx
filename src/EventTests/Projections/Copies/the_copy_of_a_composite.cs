using EventTests.Projections.Composite;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections.Copies;

/// <summary>
/// jasperfx#1572: every member of a composite writes a progression row of its own. A copy that wrote the live ones would
/// move the live projection past events it has not seen.
/// </summary>
public class the_copy_of_a_composite
{
    private readonly CompositeProjection<FakeOperations, FakeSession> theComposite = new("Orders") { Version = 3 };
    private readonly List<string> theRecordedRows = [];
    private readonly List<EventRange> theRecordedRanges = [];
    private readonly ISubscriptionAgent theAgent = Substitute.For<ISubscriptionAgent>();

    private readonly IEventStore<FakeOperations, FakeSession> theStore =
        Substitute.For<IEventStore<FakeOperations, FakeSession>>();

    public the_copy_of_a_composite()
    {
        theComposite.StageFor(1).Add(new FakeReplayMember("Details", canParticipate: true));
        theComposite.StageFor(2).Add(new FakeReplayMember("Summary", canParticipate: true));

        var batch = Substitute.For<IProjectionBatch<FakeOperations, FakeSession>>();
        batch.RecordProgress(Arg.Any<EventRange>()).Returns(call =>
        {
            theRecordedRows.Add(call.Arg<EventRange>().ShardName.Identity);
            theRecordedRanges.Add(call.Arg<EventRange>());
            return ValueTask.CompletedTask;
        });

        theStore.StartProjectionBatchAsync(Arg.Any<EventRange>(), Arg.Any<IEventDatabase>(),
                Arg.Any<ShardExecutionMode>(), Arg.Any<AsyncOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                theRecordedRows.Add(call.Arg<EventRange>().ShardName.Identity);
                return new ValueTask<IProjectionBatch<FakeOperations, FakeSession>>(batch);
            });
        theStore.ErrorHandlingOptions(Arg.Any<ShardExecutionMode>()).Returns(new ErrorHandlingOptions());

        theAgent.Metrics.Returns(Substitute.For<ISubscriptionMetrics>());
        theAgent.Status.Returns(AgentStatus.Running);
        theAgent.StorageGeneration.Returns(7);
    }

    private async Task runAsync(ShardName shard)
    {
        theAgent.Name.Returns(shard);
        var execution = ((ISubscriptionFactory<FakeOperations, FakeSession>)theComposite)
            .BuildExecution(theStore, Substitute.For<IEventDatabase>(), NullLogger.Instance, shard);
        execution.Mode = ShardExecutionMode.Rebuild;

        await execution.ProcessRangeAsync(new EventRange(theAgent, 0, 1)
        {
            Events = [new Event<AEvent>(new AEvent()) { Sequence = 1 }]
        });

        await theAgent.DidNotReceive().ReportCriticalFailureAsync(Arg.Any<Exception>());
    }

    [Fact]
    public async Task writes_no_live_row_of_a_member()
    {
        await runAsync(ShardName.Compose("Orders", tenantId: "t1", version: 3).ForCopy());

        theRecordedRows.ShouldBe(["Orders~copy:V3:All:t1", "Details~copy:All:t1", "Summary~copy:All:t1"]);
    }

    [Fact]
    public async Task the_live_composite_writes_the_rows_it_always_did()
    {
        await runAsync(ShardName.Compose("Orders", tenantId: "t1", version: 3));

        theRecordedRows.ShouldBe(["Orders:V3:All:t1", "Details:All:t1", "Summary:All:t1"]);
    }

    [Fact]
    public void lists_the_rows_of_its_members()
    {
        theComposite.ConstituentShardNames(ShardName.Compose("Orders", tenantId: "t1", version: 3).ForCopy())
            .Select(x => x.Identity).ShouldBe(["Details~copy:All:t1", "Summary~copy:All:t1"]);
    }

    [Fact]
    public async Task members_record_their_progress_with_the_generation_of_the_agent()
    {
        await runAsync(ShardName.Compose("Orders", version: 3));

        theRecordedRanges.Count.ShouldBe(2);
        theRecordedRanges.ShouldAllBe(x => x.StorageGeneration == 7);
    }

    [Fact]
    public async Task a_kept_member_records_its_progress_with_the_generation_of_the_agent()
    {
        var member = Substitute.For<ISubscriptionExecution>();
        member.ShardName.Returns(ShardName.Compose("Details"));
        EventRange? processed = null;
        member.ProcessRangeAsync(Arg.Do<EventRange>(x => processed = x)).Returns(Task.CompletedTask);

        theAgent.Name.Returns(ShardName.Compose("Orders", version: 3));
        await new ExecutionStage([member]).ExecuteDownstreamAsync(new EventRange(theAgent, 0, 10)
        {
            Events = [],
            ActiveBatch = Substitute.For<IProjectionBatch>()
        }, new Dictionary<ISubscriptionExecution, long> { [member] = 5 });

        processed!.SequenceFloor.ShouldBe(5);
        processed.StorageGeneration.ShouldBe(7);
    }
}

public class shard_names_of_a_copy
{
    [Theory]
    [InlineData("Trip:All", "Trip~copy:All")]
    [InlineData("Trip:All:t1", "Trip~copy:All:t1")]
    [InlineData("Trip:V2:All", "Trip~copy:V2:All")]
    [InlineData("Trip:V2:0-511:t1", "Trip~copy:V2:0-511:t1")]
    public void there_and_back(string live, string copy)
    {
        ShardName.TryParse(live, out var name).ShouldBeTrue();

        name!.IsCopy.ShouldBeFalse();
        name.ForLive().ShouldBeSameAs(name);
        name.ForCopy().Identity.ShouldBe(copy);
        name.ForCopy().IsCopy.ShouldBeTrue();
        name.ForCopy().ForCopy().Identity.ShouldBe(copy);
        name.ForCopy().ForLive().Identity.ShouldBe(live);

        // What a store reads back from the progression table
        ShardName.TryParse(copy, out var parsed).ShouldBeTrue();
        parsed!.IsCopy.ShouldBeTrue();
        parsed.ForLive().Identity.ShouldBe(live);
    }
}
