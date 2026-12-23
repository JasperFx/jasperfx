using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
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
            NullLogger.Instance);
    }

    [Fact]
    public async Task a_version_that_waits_is_held_and_nothing_is_stored_for_it()
    {
        var rollouts = start();
        await rollouts.RefreshAsync(Token);

        rollouts.IsHeld(Claims53).ShouldBeTrue();
        rollouts.IsHeld(new ShardName("invoices")).ShouldBeFalse();
        theDatabases.ShouldAllBe(x => x.Writes == 0);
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
        theDatabases.ShouldAllBe(x => x.Reads == 0);
    }

    [Fact]
    public async Task a_release_is_stored_in_every_database()
    {
        var rollouts = start();

        (await rollouts.ReleaseAsync("claims", 53, Token)).ShouldBeTrue();

        rollouts.IsHeld(Claims53).ShouldBeFalse();
        theDatabases.ShouldAllBe(x => x.Rollouts[new("claims", 53)].State == ProjectionRolloutState.Building);
    }

    [Fact]
    public async Task releasing_twice_does_nothing_the_second_time()
    {
        (await start().ReleaseAsync("claims", 53, Token)).ShouldBeTrue();
        var stored = one.Rollouts[new("claims", 53)];

        (await start().ReleaseAsync("claims", 53, Token)).ShouldBeFalse();
        one.Rollouts[new("claims", 53)].ShouldBe(stored);
    }

    [Fact]
    public async Task the_version_can_be_left_out_and_the_name_is_not_case_sensitive()
    {
        (await start().ReleaseAsync("Claims", token: Token)).ShouldBeTrue();

        one.Rollouts.Keys.ShouldHaveSingleItem().ShouldBe(("claims", 53u));
    }

    [Fact]
    public async Task releasing_a_projection_that_does_not_wait_does_nothing()
    {
        (await start().ReleaseAsync("invoices", token: Token)).ShouldBeFalse();

        theDatabases.ShouldAllBe(x => x.Writes == 0);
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

    [Fact]
    public async Task a_refresh_reads_every_database_once_and_then_one_at_a_time()
    {
        var rollouts = start();

        await rollouts.RefreshAsync(Token);
        theDatabases.Select(x => x.Reads).ShouldBe([1, 1, 1]);

        await rollouts.RefreshAsync(Token);
        theDatabases.Sum(x => x.Reads).ShouldBe(4);

        await rollouts.RefreshAsync(Token);
        await rollouts.RefreshAsync(Token);
        theDatabases.Select(x => x.Reads).ShouldBe([2, 2, 2]);
    }

    [Fact]
    public async Task nothing_is_read_any_more_once_everything_is_released()
    {
        var rollouts = start();
        await rollouts.ReleaseAsync("claims", 53, Token);
        var reads = theDatabases.Sum(x => x.Reads);

        await rollouts.RefreshAsync(Token);

        theDatabases.Sum(x => x.Reads).ShouldBe(reads);
    }

    [Fact]
    public async Task a_database_that_is_down_does_not_stop_a_release_and_catches_up_when_the_version_starts_there()
    {
        two.IsDown = true;
        (await start().ReleaseAsync("claims", 53, Token)).ShouldBeTrue();
        two.Rollouts.ShouldBeEmpty();
        two.IsDown = false;

        // The database that missed the release follows the others
        (await start().TryStartAsync(Claims53, two.Database, Token)).ShouldBeTrue();
        two.Rollouts.Keys.ShouldHaveSingleItem().ShouldBe(("claims", 53u));
    }

    [Fact]
    public async Task a_release_that_could_not_be_stored_anywhere_fails()
    {
        theDatabases.Each(x => x.IsDown = true);
        var rollouts = start();

        await Should.ThrowAsync<AggregateException>(() => rollouts.ReleaseAsync("claims", 53, Token));
        rollouts.IsHeld(Claims53).ShouldBeTrue();

        theDatabases.Clear();
        await Should.ThrowAsync<InvalidOperationException>(() => rollouts.ReleaseAsync("claims", 53, Token));
    }

    [Fact]
    public async Task a_refresh_never_fails_on_a_database_that_is_down()
    {
        await start().ReleaseAsync("claims", 53, Token);
        one.IsDown = true;

        var rollouts = start();
        await rollouts.RefreshAsync(Token);
        rollouts.IsHeld(Claims53).ShouldBeFalse();

        theDatabases.Each(x => x.IsDown = true);
        rollouts = start();
        await rollouts.RefreshAsync(Token);
        rollouts.IsHeld(Claims53).ShouldBeTrue();
    }

    [Fact]
    public async Task a_database_that_is_added_after_the_release_follows_it()
    {
        var running = start();
        await running.ReleaseAsync("claims", 53, Token);

        var added = new RolloutDatabase("four");
        theDatabases.Add(added);

        (await running.TryStartAsync(Claims53, added.Database, Token)).ShouldBeTrue();
        added.Rollouts.Keys.ShouldHaveSingleItem().ShouldBe(("claims", 53u));

        // Stored once, however many tenant shards start there
        (await running.TryStartAsync(Claims53.ForTenant("t1"), added.Database, Token)).ShouldBeTrue();
        added.Writes.ShouldBe(1);
    }

    [Fact]
    public async Task a_held_version_may_not_start()
    {
        (await start().TryStartAsync(Claims53, one.Database, Token)).ShouldBeFalse();
        one.Writes.ShouldBe(0);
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
        all[0].LastUpdated.ShouldBeNull();
        all[1].LastUpdated.ShouldNotBeNull();
    }

    [Fact]
    public async Task concurrent_releases_of_one_database_have_one_winner()
    {
        theDatabases.RemoveRange(1, 2);

        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => start().ReleaseAsync("claims", 53, Token))));

        results.Count(x => x).ShouldBe(1);
    }

    [Theory]
    [InlineData("Held", ProjectionRolloutState.Held)]
    [InlineData("Building", ProjectionRolloutState.Building)]
    [InlineData("Promoted", ProjectionRolloutState.Building)]
    public void a_state_from_a_newer_version_reads_as_released(string stored, ProjectionRolloutState expected)
    {
        ProjectionRollout.ParseState(stored).ShouldBe(expected);
    }
}
