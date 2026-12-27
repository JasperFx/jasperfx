using System.Diagnostics;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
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
        private readonly long _startedAt = Stopwatch.GetTimestamp();

        // It goes on by itself, because which of two reports was first matters
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now + Stopwatch.GetElapsedTime(_startedAt);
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

    // Every process works out the time of the storage by itself, so two reports are only in order when there is more
    // between them than a pause of one of the processes
    private static void report(ProjectionRollouts rollouts, string database, ProjectionRolloutState state, long behind = 0,
        int secondsAgo = 0)
        => rollouts.ReportDatabase("claims", 53, 52, database, state, behind, null,
            Stopwatch.GetTimestamp() - secondsAgo * Stopwatch.Frequency);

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

        previous.PairsOf(Claims52).ShouldBe([new ProjectionVersionPair("claims", 52, 53, true, false)]);
        following.PairsOf(Claims53).ShouldBe([new ProjectionVersionPair("claims", 52, 53, false, true)]);
        following.PairsOf(new ShardName("invoices")).ShouldBeEmpty();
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
        built(52, 1000);
        await theStorage.TryChangeStateAsync(
            new ProjectionRolloutRecord("claims", 53, ProjectionRolloutRecord.StoreScope, "Retired") { PriorVersion = 52 },
            "Promoted", Token);

        (await Should.ThrowAsync<InvalidOperationException>(() => node.AbandonAsync("claims", token: Token)))
            .Message.ShouldContain("no longer kept up to date");
        await Should.ThrowAsync<InvalidOperationException>(() => start(OnlyNext).AbandonAsync("claims", token: Token));
    }

    // One database that can't be built would keep the new version from taking over for all the others
    [Fact]
    public async Task somebody_can_decide_to_go_on_without_a_database()
    {
        var node = start(Both);
        await node.BeatAsync(Token);
        report(node, "one", ProjectionRolloutState.Promoted);
        report(node, "two", ProjectionRolloutState.Building, 500);
        await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Building);

        (await node.ExemptAsync("claims", 53, null, "two", Token)).ShouldBeTrue();
        (await node.ExemptAsync("claims", 53, null, "two", Token)).ShouldBeFalse();
        await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Promoted);

        var rollout = (await node.AllAsync(Token)).Single(x => x.Version == 53);
        rollout.WaitingFor.ShouldBeEmpty();
        var exemption = rollout.Exemptions.ShouldHaveSingleItem();
        (exemption.Database, exemption.TenantId, exemption.Behind).ShouldBe(("two", null, 500L));

        (await node.EndExemptionAsync("claims", 53, null, "two", Token)).ShouldBeTrue();
        (await node.EndExemptionAsync("claims", 53, null, "two", Token)).ShouldBeFalse();
        await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Building);
    }

    [Fact]
    public async Task the_exemption_of_a_tenant_ends_when_it_has_caught_up()
    {
        var node = start(Both);
        await node.BeatAsync(Token);
        await node.ExemptAsync("claims", 53, "acme", null, Token);
        node.IsExempt("claims", 53, "acme").ShouldBeTrue();
        node.IsExempt("claims", 53, "other").ShouldBeFalse();
        node.IsExempt("claims", 53, null).ShouldBeFalse();

        async Task<ProjectionRolloutExemption?> exemption()
            => (await node.AllAsync(Token)).Single(x => x.Version == 53).Exemptions.SingleOrDefault();

        (await exemption()).ShouldNotBeNull().Behind.ShouldBeNull();
        node.ReportExemptTenant("claims", 53, "acme", "two", 700, false);
        await node.BeatAsync(Token);
        var reported = (await exemption()).ShouldNotBeNull();
        (reported.TenantId, reported.Database, reported.Behind).ShouldBe(("acme", "two", 700L));

        // Also seen from a release that has nothing but the new version
        (await start(OnlyNext).AllAsync(Token)).ShouldHaveSingleItem().Exemptions.ShouldHaveSingleItem().Behind.ShouldBe(700);

        node.ReportExemptTenant("claims", 53, "acme", "two", 0, true);
        await node.BeatAsync(Token);
        (await exemption()).ShouldBeNull();
    }

    [Fact]
    public async Task a_node_that_lost_an_exempt_tenant_does_not_repeat_how_far_it_was()
    {
        var (before, after) = (start(Both), start(Both));
        await before.BeatAsync(Token);
        await before.ExemptAsync("claims", 53, "acme", null, Token);
        before.ReportExemptTenant("claims", 53, "acme", "two", 700, false);
        await before.BeatAsync(Token);

        after.ReportExemptTenant("claims", 53, "acme", "two", 100, false);
        await after.BeatAsync(Token);
        await before.BeatAsync(Token);

        (await after.AllAsync(Token)).Single(x => x.Version == 53).Exemptions.ShouldHaveSingleItem().Behind.ShouldBe(100);
    }

    [Fact]
    public async Task a_late_report_does_not_bring_an_exemption_back()
    {
        var (node, other) = (start(Both), start(Both));
        await node.BeatAsync(Token);
        await node.ExemptAsync("claims", 53, "acme", null, Token);
        await other.ReadAgainAsync(Token);
        await node.EndExemptionAsync("claims", 53, "acme", null, Token);

        other.ReportExemptTenant("claims", 53, "acme", "two", 700, false);
        await other.BeatAsync(Token);
        await other.BeatAsync(Token);
        (await other.AllAsync(Token)).Single(x => x.Version == 53).Exemptions.ShouldBeEmpty();

        // Neither does a new attempt start with the exemptions of the one before
        await node.ExemptAsync("claims", 53, "acme", null, Token);
        await node.AbandonAsync("claims", 53, Token);
        await node.ReleaseAsync("claims", 53, Token);
        node.IsExempt("claims", 53, "acme").ShouldBeFalse();
    }

    [Fact]
    public async Task there_has_to_be_something_that_waits()
    {
        var node = start(Both);
        await Should.ThrowAsync<InvalidOperationException>(() => node.ExemptAsync("claims", 53, "acme", null, Token));
        await node.BeatAsync(Token);
        await Should.ThrowAsync<ArgumentException>(() => node.ExemptAsync("claims", 53, "acme", "two", Token));
        await Should.ThrowAsync<ArgumentException>(() => node.ExemptAsync("claims", 53, null, null, Token));
        await Should.ThrowAsync<ArgumentException>(() => node.ExemptAsync("clams", 53, "acme", null, Token));
        await Should.ThrowAsync<InvalidOperationException>(() => node.ExemptAsync("claims", 54, "acme", null, Token));
        (await Should.ThrowAsync<InvalidOperationException>(() => node.ExemptAsync("claims", 53, null, "three", Token)))
            .Message.ShouldContain("no database 'three'");

        await stored(53, "Retired", 52);
        await Should.ThrowAsync<InvalidOperationException>(() => node.ExemptAsync("claims", 53, "acme", null, Token));
    }

    // Its content turned out to be wrong, and the documents of the prior version are still there
    [Fact]
    public async Task somebody_can_decide_to_go_back_to_a_version_that_is_behind()
    {
        built(52, 900);
        built(53, 1000);
        await stored(53, "Retired", 52);
        await using var node = start(OnlyNext);
        await node.StartAsync(Token);

        (await Should.ThrowAsync<InvalidOperationException>(() => node.AbandonAsync("claims", 53, Token)))
            .Message.ShouldContain("100 events behind");
        (await node.AbandonAsync("claims", 53, true, Token)).ShouldBeTrue();
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Held);

        // Whoever reads version 53 goes on doing so until it starts again, so it has to be kept up to date there
        node.ServedVersionOf("claims").ShouldBe(53u);
        node.IsHeld(Claims53).ShouldBeFalse();

        await using var next = start(Both);
        await next.StartAsync(Token);
        next.ServedVersionOf("claims").ShouldBe(52u);
        next.IsHeld(Claims53).ShouldBeTrue();
        next.IsHeld(Claims52).ShouldBeFalse();
        (await refuses(OnlyNext)).ServedVersion.ShouldBe(52u);
    }

    [Fact]
    public async Task nothing_goes_back_to_a_version_that_is_not_there()
    {
        built(53, 1000);
        await stored(53, "Retired", 52);
        await using var node = start(OnlyNext);
        (await Should.ThrowAsync<InvalidOperationException>(() => node.AbandonAsync("claims", 53, true, Token)))
            .Message.ShouldContain("no longer there");
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Retired);
    }

    // Also while the state is Promoted, because the first process of the next release serves the new version on its own
    [Fact]
    public async Task a_version_that_is_given_up_goes_on_where_it_is_served()
    {
        await promotedAsync();
        await using var node = start(OnlyNext);
        await node.StartAsync(Token);

        await start(Both).AbandonAsync("claims", 53, Token);
        await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Held);
        node.IsHeld(Claims53).ShouldBeFalse();
    }

    // The release from before the new version is put back, and nothing runs the new version in the meantime
    [Theory]
    [InlineData("CaughtUp")]
    [InlineData("Promoted")]
    [InlineData("Retired")]
    public async Task the_new_version_has_to_catch_up_again_after_going_back(string state)
    {
        built(52, 1000);
        built(53, 1000);
        await stored(53, state, 52);
        await using (var previous = start(OnlyPrior))
        {
            await previous.StartAsync(Token);
            await previous.BeatAsync(Token);
            previous.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Building);
        }

        (await serves(Both)).ShouldBe(52u);
        (await refuses(OnlyNext)).Message.ShouldContain("Put KeepPriorVersion(52) back");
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

    // What a version is when the storage says nothing else about it
    private Task stored(uint version, string state, uint prior) => theStorage.WriteAsync(
        [new ProjectionRolloutRecord("claims", version, ProjectionRolloutRecord.StoreScope, state) { PriorVersion = prior }],
        Token);

    private void built(uint version, long sequence, string database = "one")
    {
        var progress = theDatabases.Single(x => x.Database.Identifier == database);
        progress.Progress.Add(new ShardState(ShardName.Compose("claims", version: version).Identity, sequence));
        progress.Database.FetchHighestEventSequenceNumber(Arg.Any<CancellationToken>()).Returns(sequence);
    }

    private static ProjectionRollouts.RegisteredVersion[] keeps(uint version, uint prior)
        => [new("claims", version, false, prior), new("claims", prior, false)];

    private static ProjectionRollouts.RegisteredVersion[] alone(uint version) => [new("claims", version, false)];

    private async Task<ProjectionVersionNotServedException> refuses(ProjectionRollouts.RegisteredVersion[] registered)
    {
        await using var node = start(registered);
        return await Should.ThrowAsync<ProjectionVersionNotServedException>(() => node.StartAsync(Token));
    }

    private async Task<uint?> serves(ProjectionRollouts.RegisteredVersion[] registered)
    {
        await using var node = start(registered);

        // Nobody drives this one, and its own loop would go round as often as it can until the process is gone
        node.PollingInterval = TimeSpan.FromMinutes(1);
        await node.StartAsync(Token);
        return node.ServedVersionOf("claims");
    }

    [Fact]
    public async Task the_prior_version_is_served_when_it_is_what_ran_here()
    {
        built(52, 1000);
        (await serves(Both)).ShouldBe(52u);

        var record = theStorage.Records.Single(x => x.Scope == ProjectionRolloutRecord.StoreScope);
        (record.State, record.PriorVersion).ShouldBe(("Building", 52u));
    }

    [Fact]
    public async Task a_prior_version_that_was_never_built_here_is_refused()
    {
        // This environment skipped a few releases
        built(51, 1000);
        var e = await refuses(keeps(54, 53));
        (e.Version, e.PriorVersion, e.ServedVersion).ShouldBe((54u, 53u, 51u));
        e.Message.ShouldContain("Use KeepPriorVersion(51)");
        theStorage.Records.ShouldNotContain(x => x.Scope == ProjectionRolloutRecord.StoreScope);

        (await serves(keeps(54, 51))).ShouldBe(51u);
    }

    [Fact]
    public async Task nor_is_it_built_where_nothing_was_ever_built()
    {
        theDatabases[0].Database.FetchHighestEventSequenceNumber(Arg.Any<CancellationToken>()).Returns(1000);

        await using var node = start(Both);
        await node.StartAsync(Token);
        node.ServedVersionOf("claims").ShouldBe(53u);
        node.IsHeld(Claims52).ShouldBeTrue();
        node.IsHeld(Claims53).ShouldBeFalse();
        (await node.LiveVersionsAsync("claims", Token)).ShouldBe([53u]);

        // Neither by a process that starts when there is progress
        built(53, 10);
        (await serves(Both)).ShouldBe(53u);
    }

    [Fact]
    public async Task an_empty_store_gets_both()
    {
        (await serves(Both)).ShouldBe(52u);
        (await serves(BothOnRelease)).ShouldBe(52u);
    }

    [Fact]
    public async Task in_an_empty_store_only_the_new_version_waits_for_its_release()
    {
        await using var node = start(BothOnRelease);
        await node.StartAsync(Token);
        node.IsHeld(Claims53).ShouldBeTrue();
        node.IsHeld(Claims52).ShouldBeFalse();
        node.ServedVersionOf("claims").ShouldBe(52u);
    }

    [Fact]
    public async Task a_newer_version_waits_for_the_one_that_is_being_built()
    {
        await stored(53, "Building", 52);

        var e = await refuses(keeps(54, 53));
        e.ServedVersion.ShouldBe(52u);
        e.Message.ShouldContain("projections abandon claims --version 53");
        (await refuses(alone(54))).ServedVersion.ShouldBe(52u);

        // Next to the version that both are to replace there is nothing against it
        await using (var node = start(keeps(54, 52)))
        {
            await node.StartAsync(Token);
            node.ServedVersionOf("claims").ShouldBe(52u);
            node.IsHeld(Claims52).ShouldBeFalse();
            node.IsHeld(ShardName.Compose("claims", version: 54)).ShouldBeTrue();

            // Given up from the build that has the newer one
            (await node.AbandonAsync("claims", 53, Token)).ShouldBeTrue();
        }

        (await serves(keeps(54, 52))).ShouldBe(52u);
        (await refuses(keeps(54, 53))).ServedVersion.ShouldBe(52u);
    }

    [Theory]
    [InlineData("Promoted")]
    [InlineData("Retired")]
    public async Task a_newer_version_follows_up_one_that_is_complete(string state)
    {
        await stored(53, state, 52);
        (await serves(keeps(54, 53))).ShouldBe(53u);
        (await refuses(keeps(55, 52))).ServedVersion.ShouldBe(53u);
        (await serves(keeps(55, 53))).ShouldBe(53u);
    }

    [Fact]
    public async Task the_new_version_is_served_when_the_prior_one_is_gone()
    {
        built(52, 1000);
        await stored(53, "Promoted", 52);
        (await serves(Both)).ShouldBe(52u);

        // This is a release that comes back
        await stored(53, "Retired", 52);
        (await serves(Both)).ShouldBe(53u);
    }

    [Fact]
    public async Task the_new_version_is_served_when_nothing_kept_the_prior_one_up_to_date()
    {
        built(52, 1000);
        await stored(53, "Promoted", 52);
        await using var old = start(Both);
        await old.StartAsync(Token);
        await old.BeatAsync(Token);

        // The next release, side by side with the one before
        await using var node = start(OnlyNext);
        await node.StartAsync(Token);
        await node.BeatAsync(Token);
        (await serves(Both)).ShouldBe(52u);

        // The last one that had both is gone, and has been for less time than it takes to notice
        await old.StopWatchingAsync();
        await theStorage.DeleteAsync(theStorage.Records.Where(x => x.Version == 52).ToArray(), Token);
        await theStorage.WriteAsync([new ProjectionRolloutRecord("claims", 52, ProjectionRolloutRecord.NodeScope(Guid.NewGuid()), "Starts")], Token);
        (await serves(Both)).ShouldBe(53u);
        theStorage.Records.Single(x => x.Scope == ProjectionRolloutRecord.StoreScope).State.ShouldBe("Retired");
    }

    [Theory]
    [InlineData("Building", true)]
    [InlineData("Held", true)]
    [InlineData("CaughtUp", false)]
    [InlineData("Promoted", false)]
    [InlineData("Retired", false)]
    public async Task the_prior_version_can_be_removed_once_the_new_one_has_caught_up(string state, bool refused)
    {
        await stored(53, state, 52);
        if (refused)
        {
            (await refuses(OnlyNext)).Message.ShouldContain("Put KeepPriorVersion(52) back");
        }
        else
        {
            (await serves(OnlyNext)).ShouldBe(53u);
        }

        // Going back always works
        (await serves(OnlyPrior)).ShouldBe(52u);
    }

    [Fact]
    public async Task the_wrong_prior_version_is_refused()
    {
        await stored(54, "Building", 52);
        (await refuses(keeps(54, 53))).ServedVersion.ShouldBe(52u);
    }

    [Fact]
    public async Task a_store_that_cannot_be_reached_does_not_guess()
    {
        theStorage.IsDown = true;
        await using var node = start(Both);
        await Should.ThrowAsync<InvalidOperationException>(() => node.StartAsync(Token));

        // And it is not the end of it
        theStorage.IsDown = false;
        built(52, 10);
        await node.StartAsync(Token);
        node.ServedVersionOf("claims").ShouldBe(52u);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(512)]
    public async Task starting_takes_the_same_few_queries_for_any_number_of_databases(int databases)
    {
        theDatabases.Clear();
        for (var i = 0; i < databases; i++) theDatabases.Add(new RolloutDatabase($"db{i}"));
        built(52, 1000, "db0");

        await serves(Both);
        theDatabases.Sum(x => x.Reads).ShouldBe(1);
        var (reads, writes) = (theStorage.Reads, theStorage.Writes);

        // The second one, and all that follow
        await serves(Both);
        theDatabases.Sum(x => x.Reads).ShouldBe(1);

        // With the first round of the loop that begins then, which may or may not be part of it
        (theStorage.Reads - reads).ShouldBeLessThanOrEqualTo(6);
        (theStorage.Writes - writes).ShouldBeLessThanOrEqualTo(6);
    }

    [Fact]
    public async Task a_process_that_still_serves_the_prior_version_keeps_it_going()
    {
        built(52, 1000);
        await using var node = start(Both);
        await node.StartAsync(Token);

        // It was out of reach for a while, and the others thought it was gone
        await stored(53, "Retired", 52);
        await node.BeatAsync(Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Promoted);
        node.ServedVersionOf("claims").ShouldBe(52u);
    }

    [Fact]
    public async Task a_rebuild_makes_the_new_version_incomplete_right_away()
    {
        var node = await promotedAsync();
        await node.StepBackAsync(node.PairsOf(Claims53).Single(), "two", Token);
        node.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Building);

        var other = start(Both);
        await other.BeatAsync(Token);
        other.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Building);
    }

    private string reported(string database)
        => theStorage.Records.Single(x => x.Scope == ProjectionRolloutRecord.DatabaseScope(database)).State;

    // A deployment moves the agents of a database to another node while the new version is built
    [Fact]
    public async Task a_node_that_lost_a_database_does_not_repeat_what_it_said_about_it()
    {
        var (before, after) = (start(Both), start(Both));
        report(after, "two", ProjectionRolloutState.Promoted);
        report(before, "one", ProjectionRolloutState.Building, 500, secondsAgo: 1);
        await before.BeatAsync(Token);

        report(after, "one", ProjectionRolloutState.Promoted);
        await after.BeatAsync(Token);
        after.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Promoted);

        // Nothing happened here, it only says that it is still there
        await before.BeatAsync(Token);
        reported("one").ShouldBe("Promoted");
        before.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Promoted);
    }

    // It was cut off, or just slow, and its agents were given to another node in the meantime
    [Fact]
    public async Task a_report_that_arrives_late_does_not_replace_a_newer_one()
    {
        var (before, after) = (start(Both), start(Both));
        await before.BeatAsync(Token);
        report(before, "one", ProjectionRolloutState.Building, 500, secondsAgo: 1);

        report(after, "one", ProjectionRolloutState.Promoted);
        report(after, "two", ProjectionRolloutState.Promoted);
        await after.BeatAsync(Token);

        await before.BeatAsync(Token);
        reported("one").ShouldBe("Promoted");
        before.StateOf(Claims53).ShouldBe(ProjectionRolloutState.Promoted);
    }

    [Fact]
    public async Task a_report_waits_for_the_heartbeat_unless_it_differs_from_what_is_stored()
    {
        var (one, other) = (start(Both), start(Both));
        report(one, "one", ProjectionRolloutState.CaughtUp, 5, secondsAgo: 2);
        await one.BeatAsync(Token);
        one.HeartbeatInterval = TimeSpan.FromHours(1);

        report(one, "one", ProjectionRolloutState.CaughtUp, 4);
        await one.BeatAsync(Token);
        theStorage.Records.Single(x => x.Database == "one").Behind.ShouldBe(5);

        // Two nodes share the shards of this database, and don't agree yet
        report(other, "one", ProjectionRolloutState.Building, 10, secondsAgo: 1);
        await other.BeatAsync(Token);
        await one.BeatAsync(Token);
        report(one, "one", ProjectionRolloutState.CaughtUp, 3);
        await one.BeatAsync(Token);
        reported("one").ShouldBe("CaughtUp");
    }
}
