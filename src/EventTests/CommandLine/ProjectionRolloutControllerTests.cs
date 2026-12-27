using System.Text.Json;
using EventTests.Projections;
using JasperFx.CommandLine;
using JasperFx.Events;
using JasperFx.Events.CommandLine;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Spectre.Console;

namespace EventTests.CommandLine;

// marten#6420: projections release and projections rollouts
public class ProjectionRolloutControllerTests
{
    private readonly RolloutStorage theStorage = new();
    private readonly RecordingView theView = new();
    private readonly IEventStore theStore;

    public ProjectionRolloutControllerTests()
    {
        theStore = storeFor("marten://main", theStorage, new("claims", 53, true), new("invoices", 1, false));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static IEventStore storeFor(string subject, RolloutStorage storage,
        params ProjectionRollouts.RegisteredVersion[] registered)
    {
        var store = Substitute.For<IEventStore>();
        store.Subject.Returns(new Uri(subject));
        store.RegisteredShardNames(true)
            .Returns(registered.Select(x => ShardName.Compose(x.Name, version: x.Version)).ToArray());
        store.ProjectionRollouts.Returns(new ProjectionRollouts(() => registered,
            () => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([new RolloutDatabase("main").Database]), storage, NullLogger.Instance));
        return store;
    }

    private static ProjectionInput parse(params string[] args)
    {
        var command = new ProjectionsCommand();
        var input = (ProjectionInput)command.Usages.BuildInput(new Queue<string>(args), new ActivatorCommandCreator());
        ProjectionsCommand.TryUseProjectionName(input).ShouldBeTrue();
        return input;
    }

    private Task<bool> execute(params string[] args) => executeAgainst([theStore], args);

    private Task<bool> executeAgainst(IEventStore[] stores, params string[] args)
        => new ProjectionRolloutController(stores, theView).ExecuteAsync(parse(args), Token);

    [Fact]
    public void the_command_line_of_the_design()
    {
        var input = parse("release", "claims", "--version", "53");

        input.Action.ShouldBe(ProjectionAction.release);
        input.ProjectionFlag.ShouldBe("claims");
        input.VersionFlag.ShouldBe(53u);

        parse("rollouts").Action.ShouldBe(ProjectionAction.rollouts);
    }

    [Fact]
    public void the_projection_can_be_named_as_an_argument_with_every_action()
    {
        // Ignoring it would rebuild every projection
        parse("rebuild", "claims").ProjectionFlag.ShouldBe("claims");
        parse("rebuild").ProjectionFlag.ShouldBeNull();
        parse().Action.ShouldBe(ProjectionAction.run);

        ProjectionsCommand.TryUseProjectionName(new ProjectionInput
            { ProjectionName = "claims", ProjectionFlag = "invoices" }).ShouldBeFalse();
    }

    [Fact]
    public async Task release_a_version()
    {
        (await execute("release", "claims", "--version", "53")).ShouldBeTrue();

        theStorage.Records.Select(x => (x.ProjectionName, x.Version)).ShouldBe([("claims", 53u)]);
        theView.Messages.ShouldHaveSingleItem().ShouldStartWith("Released claims");
    }

    [Fact]
    public async Task releasing_what_is_not_held_succeeds_so_a_schedule_can_do_it()
    {
        await execute("release", "claims");
        theView.Messages.Clear();

        (await execute("release", "claims")).ShouldBeTrue();
        theView.Messages.ShouldHaveSingleItem().ShouldContain("not held");
    }

    [Theory]
    [InlineData("release")]
    [InlineData("release", "clams")]
    [InlineData("release", "claims", "--version", "52")]
    [InlineData("release", "claims", "--tenant", "one")]
    public async Task a_release_that_can_have_no_effect_is_an_error(params string[] args)
    {
        (await execute(args)).ShouldBeFalse();

        theView.Errors.ShouldHaveSingleItem();
        theStorage.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task only_the_stores_that_know_the_projection_release_it()
    {
        var other = new RolloutStorage();
        var otherStore = storeFor("marten://other", other, new ProjectionRollouts.RegisteredVersion("audit", 1, true));

        (await executeAgainst([theStore, otherStore], "release", "claims")).ShouldBeTrue();

        theView.Errors.ShouldBeEmpty();
        theStorage.Records.Count.ShouldBe(1);
        other.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task list_the_rollouts()
    {
        (await execute("rollouts")).ShouldBeTrue();

        theView.Rows.ShouldHaveSingleItem().Rollout
            .ShouldBe(new ProjectionRollout("claims", 53, ProjectionRolloutState.Held));
    }

    [Fact]
    public async Task run_and_rebuild_leave_held_versions_out()
    {
        var names = await ProjectionHost.WithoutHeldAsync(theStore, ["claims", "invoices"], AnsiConsole.Console, Token);
        names.ShouldBe(["invoices"]);

        await execute("release", "claims");

        names = await ProjectionHost.WithoutHeldAsync(theStore, ["claims", "invoices"], AnsiConsole.Console, Token);
        names.ShouldBe(["claims", "invoices"]);
    }

    // Version 53 next to 52, in two databases
    private IEventStore keeping(uint version = 53, uint prior = 52, string subject = "marten://main")
    {
        var registered = new ProjectionRollouts.RegisteredVersion[] { new("claims", version, false, prior), new("claims", prior, false) };
        var databases = new[] { new RolloutDatabase("one"), new RolloutDatabase("two") };
        foreach (var database in databases) database.Progress.Add(new ShardState(ShardName.Compose("claims", version: 52).Identity, 1000));
        var store = Substitute.For<IEventStore>();
        store.Subject.Returns(new Uri(subject));
        store.RegisteredShardNames(true)
            .Returns(registered.Select(x => ShardName.Compose(x.Name, version: x.Version)).ToArray());
        store.ProjectionRollouts.Returns(new ProjectionRollouts(() => registered,
            () => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>(databases.Select(x => x.Database).ToArray()),
            theStorage, NullLogger.Instance));
        return store;
    }

    // A release that has an older version than the one that is served here
    private IEventStore goingBackTo(ProjectionRollouts.RegisteredVersion version, long behind = 100)
    {
        var database = new RolloutDatabase("main");
        database.Progress.Add(new ShardState(ShardName.Compose("claims", version: 53).Identity, 1000));
        if (behind < 1000) database.Progress.Add(new ShardState(ShardName.Compose("claims", version: 52).Identity, 1000 - behind));

        var registered = version.PriorVersion is { } prior
            ? new[] { version, new ProjectionRollouts.RegisteredVersion("claims", prior, false) }
            : [version];
        var store = storeFor("marten://main", theStorage, registered);
        store.ProjectionRollouts.Returns(new ProjectionRollouts(() => registered,
            () => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([database.Database]), theStorage, NullLogger.Instance));
        return store;
    }

    private Task stored(string state, string? database = null, long? behind = null, string? detail = null)
        => theStorage.WriteAsync([new ProjectionRolloutRecord("claims", 53,
                database == null ? ProjectionRolloutRecord.StoreScope : ProjectionRolloutRecord.DatabaseScope(database), state)
            { PriorVersion = 52, Behind = behind, Detail = detail }], Token);

    [Fact]
    public async Task which_databases_a_version_waits_for()
    {
        await stored("Building");
        await stored("CaughtUp", "one");
        (await executeAgainst([keeping()], "rollouts")).ShouldBeTrue();
        var rollout = theView.Rows.ShouldHaveSingleItem().Rollout;
        (rollout.State, rollout.PriorVersion, rollout.Behind).ShouldBe((ProjectionRolloutState.Building, 52u, null));
        rollout.WaitingFor.ShouldHaveSingleItem().Detail.ShouldBe("nothing reported yet");

        await stored("Building", "two", 500, "1 of 3 shards: acme (500)");
        await executeAgainst([keeping()], "rollouts");
        rollout = theView.Rows.Last().Rollout;
        rollout.Behind.ShouldBe(500);
        var database = rollout.WaitingFor.ShouldHaveSingleItem();
        (database.Database, database.State, database.Detail).ShouldBe(("two", ProjectionRolloutState.Building, "1 of 3 shards: acme (500)"));
        database.ReportedAt.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("Held", false)]
    [InlineData("Building", false)]
    [InlineData("CaughtUp", false)]
    [InlineData("Promoted", true)]
    [InlineData("Retired", true)]
    public async Task a_pipeline_can_wait_until_the_new_version_is_there(string state, bool passes)
    {
        await stored(state);
        (await executeAgainst([keeping()], "rollouts", "claims", "--assert-promoted")).ShouldBe(passes);
        theView.Errors.Count.ShouldBe(passes ? 0 : 1);

        // Which says nothing about another projection
        (await executeAgainst([keeping()], "rollouts", "invoices", "--assert-promoted")).ShouldBeTrue();
    }

    [Fact]
    public async Task a_version_that_was_only_released_has_nothing_to_catch_up_with()
    {
        (await execute("rollouts", "--assert-promoted")).ShouldBeFalse();
        await execute("release", "claims");
        (await execute("rollouts", "--assert-promoted")).ShouldBeTrue();
    }

    [Theory]
    [InlineData("Building", 54, 53, false)]
    [InlineData("Building", 54, 52, true)]
    [InlineData("Building", 53, 52, true)]
    [InlineData("Promoted", 54, 53, true)]
    [InlineData("Promoted", 54, 52, false)]
    [InlineData("Held", 54, 52, true)]
    public async Task a_pipeline_can_ask_whether_a_release_fits(string state, uint version, uint prior, bool fits)
    {
        await stored(state);
        var before = theStorage.Writes;
        (await executeAgainst([keeping(version, prior)], "rollouts", "--assert-deployable")).ShouldBe(fits);
        theView.Errors.Count.ShouldBe(fits ? 0 : 1);
        theStorage.Writes.ShouldBe(before);
    }

    [Fact]
    public async Task going_on_without_a_tenant()
    {
        await stored("Building");
        (await executeAgainst([keeping()], "exempt", "claims", "--version", "53", "--tenant", "acme")).ShouldBeTrue();
        theView.Messages.ShouldHaveSingleItem().ShouldContain("doesn't wait for tenant acme any more");
        (await executeAgainst([keeping()], "exempt", "claims", "--version", "53", "--tenant", "acme", "--undo")).ShouldBeTrue();
        theView.Messages.Last().ShouldBe("Version 53 of claims waits for tenant acme again.");

        // Not for everybody by accident
        (await executeAgainst([keeping()], "exempt", "claims", "--version", "53")).ShouldBeFalse();
        (await executeAgainst([keeping()], "exempt", "claims", "--tenant", "acme")).ShouldBeFalse();
    }

    // The release from before version 53 is put back. It starts, but nothing has kept version 52 up to date since version
    // 53 replaced it, so a pipeline has to be told
    [Theory]
    [InlineData("Building", true)]
    [InlineData("Promoted", true)]
    [InlineData("Held", true)]
    [InlineData("Retired", false)]
    public async Task a_pipeline_is_told_that_a_release_goes_back_to_a_version_that_is_behind(string state, bool fits)
    {
        await stored(state);
        var before = theStorage.Writes;
        var previous = goingBackTo(new ProjectionRollouts.RegisteredVersion("claims", 52, false));

        (await executeAgainst([previous], "rollouts", "--assert-deployable")).ShouldBe(fits);
        theView.Errors.Count.ShouldBe(fits ? 0 : 1);
        theStorage.Writes.ShouldBe(before);
        if (fits) return;

        theView.Errors[0].ShouldContain("100 events behind");
        theView.Errors[0].ShouldContain("--accept-behind");

        (await executeAgainst([previous], "rollouts", "--assert-deployable", "--json")).ShouldBeFalse();
        var conflict = theView.Reports.ShouldHaveSingleItem().Conflicts.ShouldNotBeNull().ShouldHaveSingleItem();
        (conflict.Projection, conflict.Version, conflict.PriorVersion, conflict.ServedVersion).ShouldBe(("claims", 52u, null, 53u));

        // Somebody decided that old documents are better than wrong ones
        (await executeAgainst([previous], "rollouts", "--assert-deployable", "--accept-behind")).ShouldBeTrue();

        // Which this check doesn't stop, and nobody asked for it here
        (await executeAgainst([previous], "rollouts")).ShouldBeTrue();
        await previous.ProjectionRollouts!.StartAsync(Token);
        previous.ProjectionRollouts.ServedVersionOf("claims").ShouldBe(52u);
    }

    [Fact]
    public async Task a_pipeline_is_told_about_a_prior_version_that_is_behind()
    {
        await theStorage.WriteAsync([
            new ProjectionRolloutRecord("claims", 53, ProjectionRolloutRecord.StoreScope, "Retired") { PriorVersion = 52 },
            new ProjectionRolloutRecord("claims", 52, ProjectionRolloutRecord.StoreScope, "Retired") { PriorVersion = 51 }
        ], Token);

        // It serves version 52, because version 51 was replaced already
        (await executeAgainst([goingBackTo(new ProjectionRollouts.RegisteredVersion("claims", 52, false, 51))], "rollouts", "--assert-deployable")).ShouldBeFalse();
        theView.Errors.ShouldHaveSingleItem().ShouldContain("100 events behind");

        // And the release that is running already is fine
        (await executeAgainst([goingBackTo(new ProjectionRollouts.RegisteredVersion("claims", 53, false, 52))], "rollouts", "--assert-deployable")).ShouldBeTrue();
        (await executeAgainst([goingBackTo(new ProjectionRollouts.RegisteredVersion("claims", 53, false))], "rollouts", "--assert-deployable")).ShouldBeTrue();
    }

    // Accepting old documents doesn't bring back documents that were removed
    [Fact]
    public async Task a_pipeline_is_told_about_a_version_that_is_gone_either_way()
    {
        await stored("Retired");
        var previous = goingBackTo(new ProjectionRollouts.RegisteredVersion("claims", 52, false), 1000);
        (await executeAgainst([previous], "rollouts", "--assert-deployable", "--accept-behind")).ShouldBeFalse();
        theView.Errors.ShouldHaveSingleItem().ShouldContain("no longer there");
    }

    // It can be deployed, but a pipeline that rather waits until the other one is done can tell
    [Fact]
    public async Task a_pipeline_can_ask_whether_a_new_version_has_to_wait()
    {
        await stored("Building");
        (await executeAgainst([keeping(54, 52)], "rollouts", "--assert-deployable")).ShouldBeTrue();
        (await executeAgainst([keeping(54, 52)], "rollouts", "--assert-deployable", "--assert-not-waiting")).ShouldBeFalse();
        theView.Errors.ShouldHaveSingleItem().ShouldContain("waits for version 53");
        (await executeAgainst([keeping(53, 52)], "rollouts", "--assert-not-waiting")).ShouldBeTrue();

        await executeAgainst([keeping(54, 52)], "rollouts", "--json");
        using var json = JsonDocument.Parse(ProjectionRolloutView.ToJson(theView.Reports.ShouldHaveSingleItem()));
        var rollouts = json.RootElement.GetProperty("rollouts").EnumerateArray().Select(x => x.GetProperty("rollout")).ToArray();
        rollouts[0].GetProperty("isPaused").GetBoolean().ShouldBeTrue();
        rollouts[1].GetProperty("waitsForVersion").GetUInt32().ShouldBe(53u);

        (await executeAgainst([keeping(54, 52)], "release", "claims")).ShouldBeFalse();
    }

    [Fact]
    public async Task a_script_gets_all_of_it()
    {
        await stored("Building");
        (await executeAgainst([keeping(54, 53)], "rollouts", "--json", "--assert-deployable")).ShouldBeFalse();

        // The version that is in the way is in there, although this application doesn't have it
        var report = theView.Reports.ShouldHaveSingleItem();
        report.Rollouts.Select(x => x.Rollout.Version).ShouldBe([53u, 54u]);
        report.Conflicts.ShouldNotBeNull().ShouldHaveSingleItem().ServedVersion.ShouldBe(52u);

        using var json = JsonDocument.Parse(ProjectionRolloutView.ToJson(report));
        var first = json.RootElement.GetProperty("rollouts")[0].GetProperty("rollout");
        first.GetProperty("state").GetString().ShouldBe("Building");
        first.GetProperty("waitingFor")[0].GetProperty("database").GetString().ShouldBe("one");
        json.RootElement.GetProperty("conflicts")[0].GetProperty("message").GetString().ShouldNotBeNull().ShouldContain("projections abandon claims --version 53");
        theView.Rows.ShouldBeEmpty();
    }

    [Fact]
    public async Task giving_up_makes_room_for_another_version()
    {
        await stored("Building");

        // From the release that has to wait for it
        (await executeAgainst([keeping(54, 52)], "abandon", "claims", "--version", "53")).ShouldBeTrue();
        theView.Messages.ShouldHaveSingleItem().ShouldStartWith("Gave up");
        (await executeAgainst([keeping(54, 52)], "rollouts", "--assert-deployable")).ShouldBeTrue();

        (await executeAgainst([keeping()], "abandon", "claims")).ShouldBeTrue();
        theView.Messages.Last().ShouldContain("held already");

        await stored("Retired");
        (await executeAgainst([keeping()], "abandon", "claims")).ShouldBeFalse();
        theView.Errors.ShouldHaveSingleItem().ShouldContain("no longer kept up to date");
        (await executeAgainst([keeping()], "abandon", "claims", "--accept-behind")).ShouldBeTrue();
    }

    private class RecordingView : IProjectionRolloutView
    {
        public readonly List<string> Errors = [];
        public readonly List<string> Messages = [];
        public readonly List<ProjectionRolloutRow> Rows = [];

        public void WriteRollouts(IReadOnlyList<ProjectionRolloutRow> rows) => Rows.AddRange(rows);
        public readonly List<ProjectionRolloutReport> Reports = [];

        public void WriteReport(ProjectionRolloutReport report) => Reports.Add(report);
        public void WriteMessage(string message) => Messages.Add(message);
        public void WriteError(string message) => Errors.Add(message);
    }
}
