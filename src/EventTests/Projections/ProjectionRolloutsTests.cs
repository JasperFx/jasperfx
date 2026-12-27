using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections;

// marten#6420: releasing a version that was registered with StartWhenReleased()
public class ProjectionRolloutsTests
{
    private static readonly ShardName Claims53 = ShardName.Compose("claims", version: 53);

    private readonly RolloutDatabase one = new("one");
    private readonly RolloutDatabase two = new("two");
    private readonly RolloutDatabase three = new("three");
    private readonly List<RolloutDatabase> theDatabases;
    private readonly RolloutStorage theStorage = new();

    public ProjectionRolloutsTests()
    {
        theDatabases = [one, two, three];
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Every call is another process over the same databases
    private ProjectionRollouts start(params ProjectionRollouts.RegisteredVersion[] registered)
    {
        if (registered.Length == 0)
        {
            registered = [new("claims", 53, true), new("invoices", 1, false)];
        }

        return new ProjectionRollouts(() => registered,
            () => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>(theDatabases.Select(x => x.Database).ToArray()),
            theStorage, NullLogger.Instance) { MaximumAgeAtStart = TimeSpan.Zero };
    }

    private ProjectionRolloutRecord theRecord => theStorage.Records.ShouldHaveSingleItem();

    // The tables of a store are decided while it is being configured, before its shards exist
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void a_version_that_waits_is_known_before_the_shards_are_built(bool waits)
    {
        var options = new AsyncOptions();
        if (waits) options.StartWhenReleased();

        var source = Substitute.For<IProjectionSource<FakeOperations, FakeSession>>();
        source.Name.Returns("claims");
        source.Options.Returns(options);
        var graph = new Daemon.CrossProductRebuildCapTests.FakeProjectionGraph();
        graph.Add(source, ProjectionLifecycle.Async);

        graph.HasAnyWaitingForRelease().ShouldBe(waits);
    }

    [Fact]
    public async Task a_version_that_waits_is_held_and_nothing_is_stored_for_it()
    {
        var rollouts = start();
        await rollouts.RefreshAsync(Token);

        rollouts.IsHeld(Claims53).ShouldBeTrue();
        rollouts.IsHeld(new ShardName("invoices")).ShouldBeFalse();
        theStorage.Writes.ShouldBe(0);
    }

    [Fact]
    public void it_is_held_before_anything_was_read()
    {
        start().IsHeld(Claims53).ShouldBeTrue();
    }

    [Fact]
    public async Task no_database_is_touched_when_nothing_waits_for_a_release()
    {
        var rollouts = start(new ProjectionRollouts.RegisteredVersion("invoices", 1, false));
        await rollouts.RefreshAsync(Token);

        (await rollouts.AllAsync(Token)).ShouldBeEmpty();
        theStorage.Reads.ShouldBe(0);
        theDatabases.ShouldAllBe(x => x.Reads == 0);
    }

    [Fact]
    public async Task a_release_is_stored_once_for_the_whole_store()
    {
        var rollouts = start();

        (await rollouts.ReleaseAsync("claims", 53, Token)).ShouldBeTrue();

        rollouts.IsHeld(Claims53).ShouldBeFalse();
        theRecord.ShouldSatisfyAllConditions(
            x => (x.ProjectionName, x.Version).ShouldBe(("claims", 53u)),
            x => x.Scope.ShouldBe(ProjectionRolloutRecord.StoreScope),
            x => x.State.ShouldBe("Building"));
    }

    [Fact]
    public async Task releasing_twice_does_nothing_the_second_time()
    {
        (await start().ReleaseAsync("claims", 53, Token)).ShouldBeTrue();
        var stored = theRecord;

        (await start().ReleaseAsync("claims", 53, Token)).ShouldBeFalse();
        theRecord.ShouldBe(stored);
    }

    [Fact]
    public async Task the_version_can_be_left_out_and_the_name_is_not_case_sensitive()
    {
        (await start().ReleaseAsync("Claims", token: Token)).ShouldBeTrue();

        (theRecord.ProjectionName, theRecord.Version).ShouldBe(("claims", 53u));
    }

    [Fact]
    public async Task releasing_a_projection_that_does_not_wait_does_nothing()
    {
        (await start().ReleaseAsync("invoices", token: Token)).ShouldBeFalse();

        theStorage.Writes.ShouldBe(0);
    }

    [Fact]
    public async Task an_unknown_name_or_a_replaced_version_is_refused()
    {
        (await Should.ThrowAsync<ArgumentException>(() => start().ReleaseAsync("clams", token: Token)))
            .Message.ShouldContain("claims, invoices");

        // 52 was held and 53 replaced it
        (await Should.ThrowAsync<ArgumentException>(() => start().ReleaseAsync("claims", 52, Token)))
            .Message.ShouldContain("which has version 53");
    }

    [Fact]
    public async Task another_process_sees_the_release_without_a_restart()
    {
        var running = start();
        await running.RefreshAsync(Token);
        running.IsHeld(Claims53).ShouldBeTrue();

        await start().ReleaseAsync("claims", 53, Token);

        running.IsHeld(Claims53).ShouldBeTrue();
        await running.RefreshAsync(Token);
        running.IsHeld(Claims53).ShouldBeFalse();
    }

    [Fact]
    public async Task a_release_survives_a_restart()
    {
        await start().ReleaseAsync("claims", 53, Token);

        var restarted = start();
        await restarted.RefreshAsync(Token);
        restarted.IsHeld(Claims53).ShouldBeFalse();
    }

    [Fact]
    public async Task a_newer_version_starts_out_held_again()
    {
        await start().ReleaseAsync("claims", 53, Token);

        var next = start(new ProjectionRollouts.RegisteredVersion("claims", 54, true));
        await next.RefreshAsync(Token);
        next.IsHeld(ShardName.Compose("claims", version: 54)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(512)]
    public async Task a_refresh_is_one_query_however_many_databases_there_are(int databases)
    {
        theDatabases.Clear();
        theDatabases.AddRange(Enumerable.Range(0, databases).Select(i => new RolloutDatabase("db" + i)));
        var rollouts = start();

        await rollouts.RefreshAsync(Token);
        theStorage.Reads.ShouldBe(1);

        // Only the first look asks whether the version ran before it was told to wait, and it asks every database once
        theDatabases.ShouldAllBe(x => x.Reads == 1);

        await rollouts.RefreshAsync(Token);
        theStorage.Reads.ShouldBe(2);
        theDatabases.Sum(x => x.Reads).ShouldBe(databases);
    }

    // jasperfx#1504 follow-up: the version may have run in only some databases, so looking at the first eight wasn't enough
    [Fact]
    public async Task a_version_with_progress_in_only_one_database_far_down_the_list_is_not_held()
    {
        theDatabases.Clear();
        theDatabases.AddRange(Enumerable.Range(0, 40).Select(i => new RolloutDatabase("db" + i)));
        theDatabases[37].Progress.Add(new ShardState(Claims53.ForTenant("t1").Identity, 100));

        var rollouts = start();
        await rollouts.RefreshAsync(Token);

        rollouts.IsHeld(Claims53).ShouldBeFalse();
    }

    [Fact]
    public async Task a_database_that_could_not_be_read_keeps_the_version_held_and_is_the_only_one_asked_again()
    {
        two.IsDown = true;

        var rollouts = start();
        await rollouts.RefreshAsync(Token);
        rollouts.IsHeld(Claims53).ShouldBeTrue();
        (one.Reads, two.Reads, three.Reads).ShouldBe((1, 1, 1));

        // Back up, and it is where the version ran
        two.IsDown = false;
        two.Progress.Add(new ShardState(Claims53.ForTenant("t1").Identity, 100));
        await rollouts.RefreshAsync(Token);

        rollouts.IsHeld(Claims53).ShouldBeFalse();
        (one.Reads, two.Reads, three.Reads).ShouldBe((1, 2, 1));
    }

    [Fact]
    public async Task a_database_that_comes_back_without_progress_settles_it_and_nothing_is_asked_any_more()
    {
        two.IsDown = true;

        var rollouts = start();
        await rollouts.RefreshAsync(Token);

        two.IsDown = false;
        await rollouts.RefreshAsync(Token);
        await rollouts.RefreshAsync(Token);

        rollouts.IsHeld(Claims53).ShouldBeTrue();
        (one.Reads, two.Reads, three.Reads).ShouldBe((1, 2, 1));
    }

    [Fact]
    public async Task many_daemons_that_start_at_once_ask_once()
    {
        var rollouts = start();
        rollouts.MaximumAgeAtStart = TimeSpan.FromMinutes(1);

        await Task.WhenAll(Enumerable.Range(0, 512).Select(_ => rollouts.TryStartAsync(Claims53, Token)));

        theStorage.Reads.ShouldBe(1);

        // But somebody who asks for news gets it
        await start().ReleaseAsync("claims", 53, Token);
        await rollouts.RefreshAsync(Token);
        rollouts.IsHeld(Claims53).ShouldBeFalse();
    }

    [Fact]
    public async Task nothing_is_read_any_more_once_everything_is_released()
    {
        var rollouts = start();
        await rollouts.ReleaseAsync("claims", 53, Token);
        var reads = theStorage.Reads;

        await rollouts.RefreshAsync(Token);

        theStorage.Reads.ShouldBe(reads);
    }

    [Fact]
    public async Task a_release_that_could_not_be_stored_fails()
    {
        theStorage.IsDown = true;
        var rollouts = start();

        await Should.ThrowAsync<InvalidOperationException>(() => rollouts.ReleaseAsync("claims", 53, Token));
        rollouts.IsHeld(Claims53).ShouldBeTrue();
    }

    [Fact]
    public async Task a_refresh_never_fails_and_a_version_stays_held_until_its_release_was_read()
    {
        await start().ReleaseAsync("claims", 53, Token);
        theStorage.IsDown = true;

        var rollouts = start();
        await rollouts.RefreshAsync(Token);
        rollouts.IsHeld(Claims53).ShouldBeTrue();

        theStorage.IsDown = false;
        await rollouts.RefreshAsync(Token);
        rollouts.IsHeld(Claims53).ShouldBeFalse();
    }

    [Fact]
    public async Task a_database_that_is_added_or_down_does_not_matter_to_a_release()
    {
        theDatabases.Each(x => x.IsDown = true);
        var running = start();
        (await running.ReleaseAsync("claims", 53, Token)).ShouldBeTrue();

        theDatabases.Add(new RolloutDatabase("four"));

        (await running.TryStartAsync(Claims53, Token)).ShouldBeTrue();
        (await start().TryStartAsync(Claims53.ForTenant("t1"), Token)).ShouldBeTrue();
        theStorage.Writes.ShouldBe(1);
    }

    [Fact]
    public async Task a_held_version_may_not_start()
    {
        (await start().TryStartAsync(Claims53, Token)).ShouldBeFalse();
        theStorage.Writes.ShouldBe(0);
    }

    [Fact]
    public async Task a_version_that_already_has_progress_is_not_held()
    {
        // Somebody adds StartWhenReleased() to the version that is serving
        two.Progress.Add(new ShardState(Claims53.ForTenant("t1").Identity, 100));

        var rollouts = start();
        await rollouts.RefreshAsync(Token);
        rollouts.IsHeld(Claims53).ShouldBeFalse();

        // Stored, because a rebuild deletes the progress
        two.Progress.Clear();
        var restarted = start();
        await restarted.RefreshAsync(Token);
        restarted.IsHeld(Claims53).ShouldBeFalse();
    }

    [Fact]
    public async Task progress_of_another_version_does_not_count()
    {
        one.Progress.Add(new ShardState(ShardName.Compose("claims", version: 52).Identity, 100));

        var rollouts = start();
        await rollouts.RefreshAsync(Token);
        rollouts.IsHeld(Claims53).ShouldBeTrue();
    }

    [Fact]
    public async Task the_status_lists_every_version_that_waits_or_waited()
    {
        var rollouts = start(new("claims", 53, true), new("audit", 2, true), new("invoices", 1, false));
        await start().ReleaseAsync("claims", 53, Token);

        var all = await rollouts.AllAsync(Token);

        all.Select(x => (x.ProjectionName, x.Version, x.State)).ShouldBe([
            ("audit", 2u, ProjectionRolloutState.Held),
            ("claims", 53u, ProjectionRolloutState.Building)
        ]);
        all[0].Since.ShouldBeNull();
        all[1].Since.ShouldNotBeNull();
    }

    [Fact]
    public async Task concurrent_releases_have_one_winner()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => start().ReleaseAsync("claims", 53, Token))));

        results.Count(x => x).ShouldBe(1);
    }

    [Theory]
    [InlineData("Held", ProjectionRolloutState.Held)]
    [InlineData("Building", ProjectionRolloutState.Building)]
    [InlineData("Retired", ProjectionRolloutState.Retired)]
    [InlineData("SomethingNew", ProjectionRolloutState.Building)]
    [InlineData("17", ProjectionRolloutState.Building)]
    public void a_state_from_a_newer_version_reads_as_released(string stored, ProjectionRolloutState expected)
    {
        ProjectionRollout.ParseState(stored).ShouldBe(expected);
    }
}
