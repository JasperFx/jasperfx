using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections;

/// <summary>
/// marten#6420: KeepPriorVersion() without a number. The store knows which version is served, so every environment gets the
/// right one from the same code.
/// </summary>
public class KeepServedVersionTests
{
    private readonly RolloutStorage theStorage = new();
    private readonly List<RolloutDatabase> theDatabases = [new("one"), new("two")];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ValueTask<IReadOnlyList<IEventDatabase>> databases()
        => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>(theDatabases.Select(x => x.Database).ToArray());

    // What a process does before it runs anything
    private async Task<ProjectionRollouts> configure(uint version, bool waitsForRelease = false, string? release = null,
        uint? prior = null)
    {
        var projection = new ClaimsProjection { Version = version };
        if (prior.HasValue) projection.KeepPriorVersion(prior.Value);
        else projection.KeepPriorVersion();
        if (waitsForRelease) projection.Options.StartWhenReleased();

        var graph = new FakeGraph { ReleaseName = release };
        graph.Add(projection, ProjectionLifecycle.Async);
        await graph.FindPriorVersionsAsync(theStorage, databases, NullLogger.Instance, Token);
        return rolloutsOf(graph);
    }

    private ProjectionRollouts rolloutsOf(FakeGraph graph)
    {
        graph.AssertValidity("options");
        return new ProjectionRollouts(() => graph.AllShards().Select(x =>
                new ProjectionRollouts.RegisteredVersion(x.Name.Name, x.Name.Version, x.WaitsForRelease, x.PriorVersion)
                {
                    KeepsServedVersion = x.KeepsServedVersion, PriorVersionProblem = x.PriorVersionProblem, Release = x.Release
                }).ToArray(),
            databases, theStorage, NullLogger.Instance);
    }

    private async Task<(uint? Served, uint[] Runs)> start(uint version, bool waitsForRelease = false)
    {
        await using var rollouts = await configure(version, waitsForRelease);
        await rollouts.StartAsync(Token);
        return (rollouts.ServedVersionOf("claims"),
            new uint[] { 51, 52, 53, 54 }.Where(x => rollouts.Registers("claims", x)).ToArray());
    }

    private async Task<T> refuses<T>(uint version) where T : Exception
    {
        await using var rollouts = await configure(version);
        return await Should.ThrowAsync<T>(() => rollouts.StartAsync(Token));
    }

    private void ran(uint version, long sequence, string database = "one")
        => theDatabases.Single(x => x.Database.Identifier == database).Progress
            .Add(new ShardState(ShardName.Compose("claims", version: version).Identity, sequence));

    private Task stored(uint version, string state, uint? prior) => theStorage.WriteAsync(
        [new ProjectionRolloutRecord("claims", version, ProjectionRolloutRecord.StoreScope, state) { PriorVersion = prior }],
        Token);

    private ProjectionRolloutRecord? stateOf(uint version)
        => theStorage.Records.SingleOrDefault(x => x.IsStore && x.Version == version);

    private void manyDatabases(int count)
    {
        theDatabases.Clear();
        for (var i = 0; i < count; i++) theDatabases.Add(new RolloutDatabase($"db{i}"));
    }

    [Fact]
    public async Task the_version_that_ran_here_is_kept()
    {
        ran(52, 1000);

        var (served, runs) = await start(53);
        served.ShouldBe(52u);
        runs.ShouldBe([52u, 53u]);
        (stateOf(53)!.State, stateOf(53)!.PriorVersion).ShouldBe(("Building", 52u));

        // A pod that restarts in the middle of it
        ran(53, 10);
        (await start(53)).Served.ShouldBe(52u);
    }

    [Theory]
    [InlineData("Held", 52u)]
    [InlineData("Building", 52u)]
    [InlineData("CaughtUp", 52u)]
    [InlineData("Promoted", 53u)]
    [InlineData("Retired", 53u)]
    public async Task a_process_that_starts_serves_the_new_version_once_it_took_over(string state, uint expected)
    {
        await stored(53, state, 52);

        var (served, runs) = await start(53);
        served.ShouldBe(expected);
        runs.ShouldBe(expected == 52 ? [52u, 53u] : [53u]);
    }

    // A pod that restarts by accident. In a store with several databases one process runs everything of a database, so the
    // prior version would stand still wherever this one gets to do that, while the others still read it
    [Fact]
    public async Task what_is_served_changes_with_a_release_and_not_with_a_restart()
    {
        ran(52, 1000);
        await using var others = await configure(53, release: "2026.1");
        await others.StartAsync(Token);
        await stored(53, "Promoted", 52);

        await using var restarted = await configure(53, release: "2026.1");
        await restarted.StartAsync(Token);
        restarted.ServedVersionOf("claims").ShouldBe(52u);
        restarted.Registers("claims", 52).ShouldBeTrue();

        // Every process of the next release comes to the same answer, whatever else is still there
        await using var next = await configure(53, release: "2026.2");
        await next.StartAsync(Token);
        next.ServedVersionOf("claims").ShouldBe(53u);
        await using var nextToo = await configure(53, release: "2026.2");
        await nextToo.StartAsync(Token);
        nextToo.ServedVersionOf("claims").ShouldBe(53u);
    }

    [Fact]
    public async Task a_release_that_starts_before_the_new_version_takes_over_stays_with_the_prior_one()
    {
        await stored(53, "CaughtUp", 52);
        await using var first = await configure(53, release: "2026.2");
        await first.StartAsync(Token);
        await stored(53, "Promoted", 52);

        await using var second = await configure(53, release: "2026.2");
        await second.StartAsync(Token);
        second.ServedVersionOf("claims").ShouldBe(52u);
    }

    [Fact]
    public async Task nobody_has_to_name_a_release()
    {
        ran(52, 1000);
        await using (var others = await configure(53))
        {
            await others.StartAsync(Token);
            await stored(53, "Promoted", 52);
            theStorage.Records.Where(x => x.IsNode).ShouldAllBe(x => x.Detail!.Length > 0);

            // The same build
            await using var restarted = await configure(53);
            await restarted.StartAsync(Token);
            restarted.ServedVersionOf("claims").ShouldBe(52u);
        }

        // All of them stopped, so nobody reads the prior version anymore
        (await start(53)).Served.ShouldBe(53u);
    }

    [Theory]
    [InlineData("Promoted", 53u)]
    [InlineData("Retired", 53u)]
    [InlineData("Held", 52u)]
    public async Task the_next_version_follows_the_one_that_is_served(string state, uint expected)
    {
        await stored(53, state, 52);
        ran(52, 1000);
        ran(53, state == "Held" ? 100 : 1000);

        (await start(54)).Served.ShouldBe(expected);
        stateOf(54)!.PriorVersion.ShouldBe(expected);
    }

    // A release with something else in it must be able to go out, whatever is still being built
    [Theory]
    [InlineData("Building", null)]
    [InlineData("CaughtUp", null)]
    [InlineData("Building", 53u)]
    [InlineData("CaughtUp", 53u)]
    [InlineData("Building", 52u)]
    public async Task the_next_version_waits_while_another_one_is_being_built(string state, uint? prior)
    {
        ran(52, 1000);
        ran(53, 100);
        await stored(53, state, 52);

        await using var rollouts = await configure(54, prior: prior);
        await rollouts.StartAsync(Token);
        rollouts.ServedVersionOf("claims").ShouldBe(52u);
        rollouts.IsHeld(Claims54).ShouldBeTrue();
        rollouts.IsHeld(ShardName.Compose("claims", version: 52)).ShouldBeFalse();

        // Version 53 is not given up, so the release that has it can come back and go on
        await rollouts.BeatAsync(Token);
        stateOf(53)!.State.ShouldBe("Building");
        stateOf(54).ShouldBeNull();
        (await rollouts.FindConflictsAsync(Token)).ShouldBeEmpty();

        // A pipeline can tell this from a version that is on its way
        var waiting = (await rollouts.AllAsync(Token)).Single(x => x.Version == 54);
        (waiting.State, waiting.PriorVersion, waiting.WaitsForVersion).ShouldBe((ProjectionRolloutState.Held, 52u, 53u));

        // Not by accident either
        (await Should.ThrowAsync<InvalidOperationException>(() => rollouts.ReleaseAsync("claims", 54, Token)))
            .Message.ShouldContain("projections abandon claims --version 53");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(53u)]
    public async Task it_goes_on_by_itself_once_the_other_one_is_given_up(uint? prior)
    {
        ran(52, 1000);
        ran(53, 100);
        await stored(53, "Building", 52);
        await using var rollouts = await configure(54, prior: prior);
        await rollouts.StartAsync(Token);

        await rollouts.AbandonAsync("claims", 53, Token);
        await rollouts.RefreshAsync(Token);
        rollouts.IsHeld(Claims54).ShouldBeFalse();
        await rollouts.BeatAsync(Token);
        (stateOf(54)!.State, stateOf(54)!.PriorVersion).ShouldBe(("Building", 52u));

        // And a process that restarts then finds the same, also when the code has the number of the version that was
        // given up
        await using var restarted = await configure(54, prior: prior);
        await restarted.StartAsync(Token);
        restarted.ServedVersionOf("claims").ShouldBe(52u);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(53u)]
    public async Task the_release_after_the_other_one_is_done_goes_on_from_there(uint? prior)
    {
        await stored(53, "Building", 52);
        await using var rollouts = await configure(54, prior: prior);
        await rollouts.StartAsync(Token);

        // The release with version 53 came back for that. Version 54 can't follow up version 52 any more
        await using var other = await configure(53, prior: 52);
        await other.StartAsync(Token);
        await other.BeatAsync(Token);
        await stored(53, "Promoted", 52);
        await rollouts.RefreshAsync(Token);
        rollouts.IsHeld(Claims54).ShouldBeTrue();
        rollouts.ServedVersionOf("claims").ShouldBe(52u);

        await using var next = await configure(54, prior: prior, release: "2026.2");
        await next.StartAsync(Token);
        next.ServedVersionOf("claims").ShouldBe(53u);
        next.IsHeld(Claims54).ShouldBeFalse();
        stateOf(54)!.PriorVersion.ShouldBe(53u);
    }

    // Nothing keeps it up to date in the meantime, so what it had caught up with doesn't count any more
    [Theory]
    [InlineData("CaughtUp")]
    [InlineData("Promoted")]
    public async Task a_version_that_nothing_runs_any_more_is_not_complete(string state)
    {
        await stored(53, state, 52);
        await using var previous = await configure(52, prior: 51);
        previous.RunsAgents(true);
        await stored(52, "Retired", 51);
        await previous.StartAsync(Token);
        await previous.BeatAsync(Token);

        stateOf(53)!.State.ShouldBe("Building");
        (await start(53)).Served.ShouldBe(52u);
    }

    private static readonly ShardName Claims54 = ShardName.Compose("claims", version: 54);

    [Fact]
    public async Task nothing_happens_for_as_long_as_the_version_is_not_raised()
    {
        ran(52, 900);
        ran(53, 1000);

        var (served, runs) = await start(53);
        served.ShouldBe(53u);
        runs.ShouldBe([53u]);
        theStorage.Records.ShouldAllBe(x => x.IsStore && x.Version == 53 && x.State == "Retired" && x.PriorVersion == null);
    }

    [Fact]
    public async Task what_was_served_is_known_when_the_version_is_raised_also_without_any_events_nearby()
    {
        manyDatabases(512);
        ran(53, 1000, "db3");
        (await start(53)).Served.ShouldBe(53u);

        // The databases that are looked at may have been emptied, or be others
        theDatabases[3].Progress.Clear();
        theDatabases[0].Database.FetchHighestEventSequenceNumber(Arg.Any<CancellationToken>()).Returns(10L);
        (await start(54)).Served.ShouldBe(53u);
        stateOf(54)!.State.ShouldBe("Building");
    }

    [Fact]
    public async Task a_version_that_came_without_keeping_the_one_before_it_counts_too()
    {
        await stored(52, "Retired", 51);
        ran(52, 900);
        ran(53, 1000);

        (await start(54)).Served.ShouldBe(53u);
    }

    [Fact]
    public async Task an_empty_store_has_no_prior_version()
    {
        (await start(53)).Runs.ShouldBe([53u]);
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public async Task no_progress_in_some_of_the_databases_is_not_an_answer(int databases, bool isCertain)
    {
        manyDatabases(databases);

        if (isCertain) (await start(53)).Served.ShouldBe(53u);
        else (await refuses<InvalidOperationException>(53)).Message.ShouldContain("Use KeepPriorVersion() with the number");
    }

    [Fact]
    public async Task nor_is_a_database_that_is_down()
    {
        theDatabases[1].IsDown = true;
        await refuses<InvalidOperationException>(53);

        // The other one knows it
        ran(52, 10);
        (await start(53)).Served.ShouldBe(52u);
    }

    [Fact]
    public async Task two_versions_that_run_in_deployments_of_their_own_are_not_guessed_about()
    {
        ran(52, 1000);
        ran(53, 10);

        var e = await refuses<ProjectionVersionNotServedException>(54);
        e.ServedVersion.ShouldBe(52u);
        e.Message.ShouldContain("Version 53 has progress as well, but is behind it");
    }

    [Fact]
    public async Task another_process_that_was_a_moment_earlier_is_followed()
    {
        ran(52, 1000);
        ran(53, 10);

        // It stored its decision after this one looked for it, and before this one saw its progress
        theDatabases[0].Database.When(x => x.FetchProjectionPositionsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(_ => stored(53, "Building", 52).GetAwaiter().GetResult());

        (await start(53)).Served.ShouldBe(52u);
    }

    [Fact]
    public async Task a_store_that_cannot_be_reached_can_be_configured_but_not_started()
    {
        theStorage.IsDown = true;
        await using var rollouts = await configure(53);
        (await Should.ThrowAsync<InvalidOperationException>(() => rollouts.StartAsync(Token)))
            .Message.ShouldContain("It is not known which version of projection 'claims' is served here");
        theStorage.IsDown = false;

        // Also not when the storage is back, because by then everything was configured without a prior version
        (await Should.ThrowAsync<InvalidOperationException>(() => rollouts.StartAsync(Token)))
            .Message.ShouldContain("start the application again");
        theStorage.Writes.ShouldBe(0);
    }

    [Fact]
    public async Task nor_can_a_store_that_never_looked()
    {
        var projection = new ClaimsProjection { Version = 53 };
        projection.KeepPriorVersion();
        var graph = new FakeGraph();
        graph.Add(projection, ProjectionLifecycle.Async);
        graph.SkipPriorVersions("Generating code");

        await using var rollouts = rolloutsOf(graph);
        (await Should.ThrowAsync<InvalidOperationException>(() => rollouts.StartAsync(Token)))
            .Message.ShouldContain("Generating code");
        theStorage.Writes.ShouldBe(0);
    }

    [Fact]
    public async Task a_new_version_can_wait_for_its_release()
    {
        ran(52, 1000);
        (await start(53, true)).Served.ShouldBe(52u);
        (await start(53, true)).Served.ShouldBe(52u);

        await using var rollouts = await configure(53, true);
        (await rollouts.ReleaseAsync("claims", token: Token)).ShouldBeTrue();
        (stateOf(53)!.State, stateOf(53)!.PriorVersion).ShouldBe(("Building", 52u));
    }

    [Fact]
    public async Task the_first_version_that_waits_for_a_release_is_not_released_by_this()
    {
        (await start(53, true)).Served.ShouldBe(53u);
        stateOf(53).ShouldBeNull();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(512)]
    public async Task looking_for_it_takes_as_much_for_any_number_of_databases(int databases)
    {
        manyDatabases(databases);
        ran(52, 1000, "db0");

        await configure(53);
        (theStorage.Reads, theStorage.Writes, theDatabases.Sum(x => x.Reads)).ShouldBe((1, 0, 1));

        await stored(53, "Building", 52);
        await configure(53);
        (theStorage.Reads, theDatabases.Sum(x => x.Reads)).ShouldBe((2, 1));
    }

    [Fact]
    public async Task there_is_nothing_to_look_for_before_the_first_version()
    {
        manyDatabases(512);
        await configure(1);
        (theStorage.Reads, theDatabases.Sum(x => x.Reads)).ShouldBe((0, 0));
    }

    [Fact]
    public void the_last_call_counts()
    {
        var projection = new ClaimsProjection { Version = 53 };
        projection.KeepPriorVersion();
        projection.KeepPriorVersion(51);
        (projection.PriorVersion, projection.KeepsServedVersion).ShouldBe((51u, false));

        projection.KeepPriorVersion();
        (projection.PriorVersion, projection.KeepsServedVersion).ShouldBe((null, true));
    }

    [Fact]
    public void only_for_asynchronous_projections_that_are_registered_on_their_own()
    {
        var projection = new ClaimsProjection { Version = 53 };
        projection.KeepPriorVersion();

        var inline = new FakeGraph();
        inline.Add(projection, ProjectionLifecycle.Inline);
        Should.Throw<InvalidProjectionException>(() => inline.AssertValidity("options"))
            .Message.ShouldContain("keeps its prior version, but its lifecycle is Inline");

        var composite = new CompositeProjection<FakeOperations, FakeSession>("Everything");
        composite.StageFor(1).Add(projection);
        var graph = new FakeGraph();
        graph.All.Add(composite);
        Should.Throw<InvalidProjectionException>(() => graph.AssertValidity("options"))
            .Message.ShouldContain("keeps its prior version, but it is a member of the composite projection 'Everything'");
    }

    // The projection of a snapshot is a type of the event store itself, and then a release that only changes the document
    // would look like the one before it
    [Fact]
    public void a_release_is_told_by_the_document_too()
    {
        var release = new FakeGraph().ReleaseOf(new SingleStreamProjection<ShouldAssertException, Guid>());
        release.ShouldContain(typeof(ShouldAssertException).Module.ModuleVersionId.ToString("N"));
        release.ShouldContain(GetType().Module.ModuleVersionId.ToString("N"));
    }

    public record Claims(Guid Id, int Count);

    private sealed class ClaimsProjection : SingleStreamProjection<Claims, Guid>
    {
        public ClaimsProjection() => ((ProjectionBase)this).Name = "claims";

        public override Claims? Evolve(Claims? snapshot, Guid id, IEvent e) => new(id, (snapshot?.Count ?? 0) + 1);
    }

    private sealed class FakeGraph() : ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession>(
        Substitute.For<IEventRegistry>(), "tests")
    {
        protected override bool CanKeepPriorVersions => true;

        protected override bool CanStoreRollouts => true;

        protected override void onAddProjection(object projection)
        {
            // Nothing
        }
    }
}
