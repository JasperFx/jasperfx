using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Switchovers;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections.Copies;

/// <summary>jasperfx#1572: what keeps a copy from being switched to, worked out from the rows and reports of a database.</summary>
public class when_a_copy_is_ready
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly IEventDatabase theDatabase = Substitute.For<IEventDatabase, ICrossTenantRebuildSource>();
    private readonly List<ProjectionPosition> theLiveRows = [];
    private readonly List<ProjectionPosition> theCopyRows = [];
    private readonly List<ProjectionCopyShard> theReports = [];
    private readonly List<ParkedShardCount> theParked = [];
    private readonly List<DeadLetterShardCount> theDeadLetters = [];

    private ProjectionCopyRecord theRecord = new()
    {
        ProjectionName = "Orders", Version = 3, CopyId = Guid.NewGuid(), State = ProjectionCopyState.Building,
        Members = [new ProjectionCopyMember("Lines", 1), new ProjectionCopyMember("Totals", 2)]
    };

    public when_a_copy_is_ready()
    {
        theDatabase.FetchProjectionPositionsAsync("Orders", Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<ProjectionPosition>>(theLiveRows.ToArray()));
        theDatabase.FetchProjectionPositionsAsync("Orders~copy", Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<ProjectionPosition>>(theCopyRows.ToArray()));
        theDatabase.FetchParkedCountsAsync(null, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<ParkedShardCount>>(theParked.ToArray()));
        theDatabase.FetchDeadLetterCountsAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<DeadLetterShardCount>>(theDeadLetters.ToArray()));
        ((ICrossTenantRebuildSource)theDatabase).FindRebuildTenantsAsync("Orders", Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<string>>(["red", "blue"]));

        aShard("red", 100, 100);
        aShard("blue", 50, 40);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ShardName shard(string tenant) => new("Orders", ShardName.All, 3, tenant);

    private void aShard(string tenant, long live, long copy, ProjectionCopyStage? stage = ProjectionCopyStage.Following)
    {
        theLiveRows.Add(new ProjectionPosition(shard(tenant), live));
        theCopyRows.Add(new ProjectionPosition(shard(tenant).ForCopy(), copy));
        if (stage == null) return;
        theReports.Add(new ProjectionCopyShard
        {
            ProjectionName = "Orders", Version = 3, CopyId = theRecord.CopyId, SwitchId = theRecord.SwitchId,
            ShardIdentity = shard(tenant).Identity, ReportedAt = Now, Stage = stage.Value, LivePosition = live,
            CopyPosition = copy
        });
    }

    private ProjectionCopySnapshot theSnapshot => new(Now, [theRecord], theReports.ToArray());

    private Task<IReadOnlyList<ProjectionCopyShardStatus>> readAsync()
        => ProjectionCopyReadiness.ReadShardsAsync(theDatabase, theRecord, theSnapshot, Token);

    private async Task<string[]> reasonsAsync()
        => ProjectionCopyReadiness.NotReady(theRecord, await readAsync(), Now).Select(x => $"{x.Tenant}: {x.Code}").ToArray();

    [Fact]
    public async Task every_tenant_is_close_enough()
    {
        (await reasonsAsync()).ShouldBeEmpty();
        (await readAsync()).Select(x => (x.Tenant, x.Gap)).ShouldBe([("blue", 10), ("red", 0)]);
    }

    [Fact]
    public async Task one_tenant_is_too_far_behind()
    {
        theRecord = theRecord with { MaxGap = 9 };
        (await reasonsAsync()).ShouldBe(["blue: behind"]);
    }

    private async Task<string> gapMessageAsync(Func<ProjectionCopyShard, ProjectionCopyShard> change)
    {
        theRecord = theRecord with { MaxGap = 9 };
        theReports[1] = change(theReports[1]);
        var problem = ProjectionCopyReadiness.NotReady(theRecord, await readAsync(), Now).ShouldHaveSingleItem();
        problem.Code.ShouldBe(ProjectionCopyCodes.Behind);
        problem.Count.ShouldBe(10);
        return problem.Message;
    }

    [Fact]
    public async Task a_copy_that_is_behind_and_nothing_else_is_known()
        => (await gapMessageAsync(x => x)).ShouldBe("The copy is 10 events behind, and 9 is the most for a switch.");

    [Fact]
    public async Task a_copy_that_is_catching_up()
        => (await gapMessageAsync(x => x with { EarlierGap = 11, EarlierGapAt = Now.AddMinutes(-5), LiveGap = 9 }))
            .ShouldBe("The copy is 10 events behind, and 9 is the most for a switch. It was 11 events behind 5 minutes ago.");

    [Fact]
    public async Task a_copy_that_is_not_catching_up()
        => (await gapMessageAsync(x => x with { EarlierGap = 10, EarlierGapAt = Now.AddMinutes(-6), LiveGap = 0 }))
            .ShouldBe("The copy is 10 events behind, and 9 is the most for a switch. It was 10 events behind 6 minutes ago, so it isn't catching up.");

    [Fact]
    public async Task whether_it_catches_up_is_seen_by_the_node_that_runs_it()
    {
        // The rows say 10, and the node, whose copy has not seen its last commit yet, 12
        var message = await gapMessageAsync(x => x with
        {
            CopyPosition = 38, EarlierGap = 11, EarlierGapAt = Now.AddMinutes(-5)
        });
        message.ShouldEndWith("It was 11 events behind 5 minutes ago, so it isn't catching up.");
        (await readAsync()).Single(x => x.Tenant == "blue").IsCatchingUp.ShouldBe(false);
    }

    [Fact]
    public async Task a_copy_without_time_to_catch_up()
        => (await gapMessageAsync(x => x with { EarlierGap = 8, EarlierGapAt = Now.AddMinutes(-5), LiveGap = 4386 }))
            .ShouldEndWith("so it isn't catching up. The live shard itself is 4386 events behind the last one, so there is no time to spare for the copy. It catches up when fewer events are appended.");

    [Fact]
    public async Task the_live_shard_is_behind_too()
        => (await gapMessageAsync(x => x with { LiveGap = 4386 }))
            .ShouldEndWith("for a switch. The live shard itself is 4386 events behind the last one.");

    [Fact]
    public void a_report_of_a_node_that_does_not_write_the_gaps()
    {
        var report = ProjectionCopyShard.FromJson(
            """{"projectionName":"Orders","version":3,"shardIdentity":"Orders:V3:All","stage":"Following"}""");
        report.LiveGap.ShouldBeNull();
        report.EarlierGap.ShouldBeNull();
        report.EarlierGapAt.ShouldBeNull();

        report = report with { LiveGap = 5, EarlierGap = 6, EarlierGapAt = Now };
        ProjectionCopyShard.FromJson(report.ToJson()).ShouldBe(report);
    }

    [Fact]
    public void the_gap_five_minutes_ago()
    {
        var history = new ProjectionCopyGapHistory();
        void look(int second, long gap) => history.Add(Now.AddSeconds(second), gap, maxGap: 1000);

        // A node looks every two seconds
        for (var second = 0; second < 300; second += 2) look(second, 5000 - second);
        history.Earlier.ShouldBeNull();

        look(300, 4700);
        history.Earlier.ShouldBe((Now, 5000));
        look(354, 4650);
        history.Earlier.ShouldBe((Now, 5000));
        look(360, 4640);
        history.Earlier.ShouldBe((Now.AddMinutes(1), 4940));

        // Close enough once, so it starts again
        look(366, 1000);
        history.Earlier.ShouldBeNull();
        look(372, 1001);
        look(666, 1002);
        history.Earlier.ShouldBeNull();
        look(672, 1003);
        history.Earlier.ShouldBe((Now.AddSeconds(372), 1001));

        history.Clear();
        history.Earlier.ShouldBeNull();
    }

    [Fact]
    public async Task a_tenant_that_nobody_runs()
    {
        theReports.RemoveAll(x => x.ShardIdentity == shard("red").Identity);
        (await reasonsAsync()).ShouldBe(["red: not-reported"]);
    }

    [Fact]
    public async Task a_report_that_is_too_old_does_not_count()
    {
        theReports[0] = theReports[0] with { ReportedAt = Now - theReports[0].ValidFor - TimeSpan.FromSeconds(1) };
        (await reasonsAsync()).ShouldBe(["red: not-reported"]);
    }

    [Fact]
    public async Task the_report_of_a_former_copy_does_not_count()
    {
        theReports[0] = theReports[0] with { CopyId = Guid.NewGuid() };
        (await reasonsAsync()).ShouldBe(["red: not-reported"]);
    }

    [Fact]
    public async Task a_removed_tenant_is_left_out_everywhere()
    {
        // Its rows are still there, and nobody runs them
        aShard("gone", 70, 0, stage: null);

        (await reasonsAsync()).ShouldBeEmpty();
        var (positions, isRegistered) = await ProjectionCopyReadiness.ReadExpectedAsync(theDatabase, theRecord, Token);
        positions.Select(x => x.Name.TenantId).ShouldBe(["red", "blue"]);
        isRegistered("gone").ShouldBeFalse();
        isRegistered(null).ShouldBeTrue();
    }

    [Fact]
    public async Task what_a_switch_expects()
    {
        theLiveRows.Add(new ProjectionPosition(new ShardName("Orders", ShardName.All, 2, "red"), 90));
        theLiveRows.Add(new ProjectionPosition(new ShardName("Orders", ShardName.All, 3), ShardLayout.Fence));
        theLiveRows.Add(new ProjectionPosition(new ShardName("Orders", "other", 3, "red"), 0));

        // Not another version, not the fence, and not a shard without progress
        (await ProjectionCopyReadiness.ReadExpectedAsync(theDatabase, theRecord, Token)).Positions
            .ShouldBe([new ProjectionPosition(shard("red"), 100), new ProjectionPosition(shard("blue"), 50)]);
    }

    [Fact]
    public async Task parked_identities_of_a_member_count()
    {
        theParked.Add(new ParkedShardCount("Totals", 2, ShardName.All, "blue", 7));
        theParked.Add(new ParkedShardCount("Totals", 1, ShardName.All, "red", 5));
        theParked.Add(new ParkedShardCount("Unrelated", 1, ShardName.All, "red", 5));

        (await reasonsAsync()).ShouldBe(["blue: parked-identities"]);
        ProjectionCopyReadiness.NotReady(theRecord, await readAsync(), Now).Single().Count.ShouldBe(7);
    }

    [Fact]
    public async Task events_that_a_member_of_the_copy_skipped_need_a_person()
    {
        theDeadLetters.Add(new DeadLetterShardCount("Totals~copy", ShardName.All, 4, "blue"));
        theDeadLetters.Add(new DeadLetterShardCount("Totals", ShardName.All, 9, "red"));

        // It doesn't keep a person from switching
        (await reasonsAsync()).ShouldBeEmpty();
        var status = (await readAsync()).ToDictionary(x => x.Tenant!);
        status["blue"].SkippedByCopy.ShouldBe(4);
        status["blue"].SkippedByLive.ShouldBe(0);
        status["red"].SkippedByLive.ShouldBe(9);

        var notice = (await ProjectionCopyReadiness.FindForPersonAsync(theDatabase, theRecord, Token)).ShouldHaveSingleItem();
        notice.Code.ShouldBe(ProjectionCopyCodes.SkippedEvents);
        notice.Member.ShouldBe("Totals");
        notice.Tenant.ShouldBe("blue");
        notice.Count.ShouldBe(4);

        // On the way back those are from before, and belong to the tables that are live now
        var back = theRecord with { Direction = ProjectionCopyDirection.Back, SkippedBefore = 4 };
        (await ProjectionCopyReadiness.FindForPersonAsync(theDatabase, back, Token)).ShouldBeEmpty();
        (await ProjectionCopyReadiness.FindNoticesAsync(theDatabase, back, Token)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_composite_without_a_version_of_its_own()
    {
        // It has version 0. Its rows are read back by name, which gives them version 1.
        theRecord = theRecord with { Version = 0 };
        theLiveRows.Clear();
        theCopyRows.Clear();
        theReports.Clear();
        ShardName.TryParse(new ShardName("Orders", ShardName.All, 0, "red").Identity, out var name).ShouldBeTrue();
        theLiveRows.Add(new ProjectionPosition(name!, 100));

        (await reasonsAsync()).ShouldBe(["red: not-reported"]);
        (await ProjectionCopyReadiness.ReadExpectedAsync(theDatabase, theRecord, Token)).Positions.Single().Sequence.ShouldBe(100);
        theRecord.IsFor(name!).ShouldBeTrue();
        theSnapshot.Find("Orders", 1).ShouldBe(theRecord);
        theSnapshot.Find("Orders", 2).ShouldBeNull();
    }

    [Fact]
    public async Task a_live_shard_that_was_set_back()
    {
        theCopyRows[0] = theCopyRows[0] with { Sequence = 101 };
        (await reasonsAsync()).ShouldBe(["red: not-same-position"]);
    }

    private IReadOnlyList<ProjectionCopyProblem> notCaughtUp()
        => ProjectionSwitch.NotCaughtUp(theRecord, theSnapshot, theLiveRows, tenant => tenant is null or "red" or "blue");

    private void switching(ProjectionCopyStage red, ProjectionCopyStage blue)
    {
        theRecord = theRecord.Begin(Now, "test");
        theReports.Clear();
        theLiveRows.Clear();
        theCopyRows.Clear();
        aShard("red", 100, 100, red);
        aShard("blue", 50, 50, blue);
    }

    [Fact]
    public void every_shard_has_caught_up()
    {
        switching(ProjectionCopyStage.CaughtUp, ProjectionCopyStage.CaughtUp);
        notCaughtUp().ShouldBeEmpty();
    }

    [Fact]
    public void one_shard_has_not()
    {
        switching(ProjectionCopyStage.CaughtUp, ProjectionCopyStage.LiveStopped);
        var problem = notCaughtUp().ShouldHaveSingleItem();
        problem.Code.ShouldBe(ProjectionCopyCodes.NotCaughtUp);
        problem.Tenant.ShouldBe("blue");
    }

    [Fact]
    public void the_answer_to_an_earlier_switch_does_not_count()
    {
        switching(ProjectionCopyStage.CaughtUp, ProjectionCopyStage.CaughtUp);
        theReports[0] = theReports[0] with { SwitchId = Guid.NewGuid() };
        notCaughtUp().Select(x => x.Code).ShouldBe([ProjectionCopyCodes.NotReported]);
    }

    [Fact]
    public void something_moved_the_live_shard_after_it_stopped()
    {
        switching(ProjectionCopyStage.CaughtUp, ProjectionCopyStage.CaughtUp);
        theLiveRows[0] = theLiveRows[0] with { Sequence = 101 };
        notCaughtUp().Select(x => x.Code).ShouldBe([ProjectionCopyCodes.NotSamePosition]);
    }

    [Fact]
    public void a_shard_without_progress_has_to_be_stopped_too()
    {
        switching(ProjectionCopyStage.CaughtUp, ProjectionCopyStage.Following);
        theLiveRows.RemoveAll(x => x.Name.TenantId == "blue");
        notCaughtUp().Select(x => x.Code).ShouldBe([ProjectionCopyCodes.NotCaughtUp]);
    }
}
