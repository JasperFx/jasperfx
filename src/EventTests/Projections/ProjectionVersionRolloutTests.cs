using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace EventTests.Projections;

// marten#6420: how far a version that keeps the prior one is, for the whole store
public class ProjectionVersionRolloutTests
{
    private static readonly ShardName Claims52 = ShardName.Compose("claims", version: 52);
    private static readonly ShardName Claims53 = ShardName.Compose("claims", version: 53);

    private static readonly ProjectionRollouts.RegisteredVersion[] Both =
        [new("claims", 53, false, 52), new("claims", 52, false)];

    private static readonly ProjectionRollouts.RegisteredVersion[] BothOnRelease =
        [new("claims", 53, true, 52), new("claims", 52, false)];

    private static readonly ProjectionRollouts.RegisteredVersion[] OnlyPrior = [new("claims", 52, false)];
    private static readonly ProjectionRollouts.RegisteredVersion[] OnlyNext = [new("claims", 53, false)];

    private readonly Clock theClock = new();
    private readonly RolloutStorage theStorage;
    private readonly List<RolloutDatabase> theDatabases = [new("one"), new("two")];
    private int _listed;

    public ProjectionVersionRolloutTests()
    {
        theStorage = new RolloutStorage(theClock);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Every call is another process. The loop is driven by hand, and always due
    private ProjectionRollouts start(ProjectionRollouts.RegisteredVersion[] registered, bool runsAgents = true)
    {
        var rollouts = new ProjectionRollouts(() => registered,
            () =>
            {
                _listed++;
                return ValueTask.FromResult<IReadOnlyList<IEventDatabase>>(theDatabases.Select(x => x.Database).ToArray());
            },
            theStorage, NullLogger.Instance)
        {
            MaximumAgeAtStart = TimeSpan.Zero, HeartbeatInterval = TimeSpan.Zero, PollingInterval = TimeSpan.Zero
        };
        rollouts.RunsAgents(runsAgents);
        return rollouts;
    }

    private static void report(ProjectionRollouts rollouts, string database, ProjectionRolloutState state, long behind = 0)
        => rollouts.ReportDatabase("claims", 53, 52, database, state, behind, null);

    [Fact]
    public async Task a_version_is_as_far_as_the_database_that_is_the_least_far()
    {
        var node = start(Both);
        await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Building);

        report(node, "one", ProjectionRolloutState.CaughtUp);
        report(node, "two", ProjectionRolloutState.Building, 500);
        await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Building);

        report(node, "two", ProjectionRolloutState.CaughtUp);
        await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.CaughtUp);

        report(node, "one", ProjectionRolloutState.Promoted);
        await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.CaughtUp);

        report(node, "two", ProjectionRolloutState.Promoted);
        await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Promoted);
        theStorage.Records.Single(x => x.Scope == ProjectionRolloutRecord.StoreScope).PriorVersion.ShouldBe(52u);
    }

    [Fact]
    public async Task nodes_that_each_have_some_of_the_databases_come_to_the_same_answer()
    {
        var (first, second) = (start(Both), start(Both));
        report(first, "one", ProjectionRolloutState.Promoted);
        report(second, "two", ProjectionRolloutState.CaughtUp);

        await first.BeatAsync(Token);
        await second.BeatAsync(Token);
        await first.BeatAsync(Token);
        await second.BeatAsync(Token);

        first.StateOf(Claims53).ShouldBe(ProjectionRolloutState.CaughtUp);
        second.StateOf(Claims53).ShouldBe(ProjectionRolloutState.CaughtUp);
    }

    [Fact]
    public async Task a_database_where_nothing_was_ever_built_holds_up_nothing()
    {
        theDatabases.Add(new RolloutDatabase("empty"));
        var node = start(Both);
        await node.BeatAsync(Token);
        report(node, "one", ProjectionRolloutState.Promoted);
        report(node, "two", ProjectionRolloutState.Promoted);

        for (var i = 0; i < 3; i++) await node.BeatAsync(Token);

        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Promoted);
        theDatabases[2].Reads.ShouldBe(1);
    }

    [Fact]
    public async Task a_database_with_history_that_nobody_reports_about_does()
    {
        var behind = new RolloutDatabase("not running anywhere");
        behind.Progress.Add(new ShardState(Claims52.Identity, 1000));
        theDatabases.Add(behind);

        var node = start(Both);
        await node.BeatAsync(Token);
        report(node, "one", ProjectionRolloutState.Promoted);
        report(node, "two", ProjectionRolloutState.Promoted);
        for (var i = 0; i < 3; i++) await node.BeatAsync(Token);

        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Building);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(512)]
    public async Task while_it_is_being_built_the_number_of_databases_makes_no_difference(int databases)
    {
        while (theDatabases.Count < databases) theDatabases.Add(new RolloutDatabase($"db{theDatabases.Count}"));

        var node = start(Both);
        await node.BeatAsync(Token);
        for (var i = 0; i < databases; i++) report(node, i < 2 ? new[] { "one", "two" }[i] : $"db{i}", ProjectionRolloutState.Building);

        var (reads, writes) = (theStorage.Reads, theStorage.Writes);
        await node.BeatAsync(Token);

        (theStorage.Reads - reads).ShouldBe(1);
        (theStorage.Writes - writes).ShouldBe(1);
        _listed.ShouldBe(0);
        theDatabases.ShouldAllBe(x => x.Reads == 0);
    }

    [Fact]
    public async Task a_reader_looks_into_no_database_at_all()
    {
        var reader = start(Both, runsAgents: false);
        for (var i = 0; i < 5; i++) await reader.BeatAsync(Token);

        theDatabases.ShouldAllBe(x => x.Reads == 0);
        (await reader.LiveVersionsAsync("claims", Token)).ShouldBe([52u, 53u]);
    }

    private async Task<ProjectionRollouts> promotedAsync()
    {
        var node = start(Both);
        await node.BeatAsync(Token);
        report(node, "one", ProjectionRolloutState.Promoted);
        report(node, "two", ProjectionRolloutState.Promoted);
        await node.BeatAsync(Token);
        await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Promoted);
        return node;
    }

    [Fact]
    public async Task the_prior_version_is_retired_once_no_process_has_it_anymore()
    {
        var old = await promotedAsync();
        await old.BeatAsync(Token);

        // The release without the prior version comes up, next to a node of the one before
        var node = start(OnlyNext);
        await node.BeatAsync(Token);
        theClock.Now += 60.Seconds();
        await old.BeatAsync(Token);
        await node.BeatAsync(Token);
        theClock.Now += 60.Seconds();
        await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Promoted);
        (await node.LiveVersionsAsync("claims", Token)).ShouldBe([52u, 53u]);

        // It is gone without having said so
        theClock.Now += 60.Seconds();
        await node.BeatAsync(Token);
        await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Retired);
        (await node.LiveVersionsAsync("claims", Token)).ShouldBe([53u]);
    }

    [Fact]
    public async Task a_release_with_one_of_the_two_versions_still_takes_part()
    {
        await promotedAsync();

        var (previous, following) = (start(OnlyPrior), start(OnlyNext));
        await previous.EnsureReadAsync(Token);
        await following.EnsureReadAsync(Token);

        previous.PairOf(Claims52).ShouldBe(new ProjectionVersionPair("claims", 52, 53, true, false));
        following.PairOf(Claims53).ShouldBe(new ProjectionVersionPair("claims", 52, 53, false, true));
        following.PairOf(new ShardName("invoices")).ShouldBeNull();
    }

    [Fact]
    public async Task a_version_is_given_up_and_released_again()
    {
        var node = await promotedAsync();

        (await node.AbandonAsync("claims", token: Token)).ShouldBeTrue();
        (await node.AbandonAsync("claims", token: Token)).ShouldBeFalse();
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Held);
        node.IsHeld(Claims53).ShouldBeTrue();
        node.IsHeld(Claims52).ShouldBeFalse();

        // Nothing that was reported before brings it back
        for (var i = 0; i < 3; i++) await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Held);

        (await node.ReleaseAsync("claims", 53, Token)).ShouldBeTrue();
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Building);
        node.IsHeld(Claims53).ShouldBeFalse();
    }

    [Fact]
    public async Task nothing_goes_back_to_a_version_that_is_no_longer_built()
    {
        var node = await promotedAsync();
        await theStorage.TryChangeStateAsync(
            new ProjectionRolloutRecord("claims", 53, ProjectionRolloutRecord.StoreScope, "Retired") { PriorVersion = 52 },
            "Promoted", Token);

        (await Should.ThrowAsync<InvalidOperationException>(() => node.AbandonAsync("claims", token: Token)))
            .Message.ShouldContain("no longer kept up to date");
        await Should.ThrowAsync<InvalidOperationException>(() => start(OnlyNext).AbandonAsync("claims", token: Token));
    }

    [Fact]
    public async Task a_version_that_waits_for_a_release_is_not_started_by_the_loop()
    {
        var node = start(BothOnRelease);
        for (var i = 0; i < 3; i++) await node.BeatAsync(Token);

        node.IsHeld(Claims53).ShouldBeTrue();
        node.IsHeld(Claims52).ShouldBeFalse();
        node.StateOf(Claims53).ShouldBeNull();

        await node.ReleaseAsync("claims", 53, Token);
        node.IsHeld(Claims53).ShouldBeFalse();
        theStorage.Records.Single(x => x.Scope == ProjectionRolloutRecord.StoreScope).PriorVersion.ShouldBe(52u);
    }

    [Fact]
    public async Task the_loop_says_goodbye()
    {
        var node = start(Both);
        node.Watch(true);
        for (var i = 0; i < 200 && theStorage.Records.Count < 3; i++) await Task.Delay(10, Token);
        theStorage.Records.Count(x => x.Scope.StartsWith("node:")).ShouldBe(2);

        await node.DisposeAsync();
        theStorage.Records.ShouldAllBe(x => !x.Scope.StartsWith("node:"));
    }
}
