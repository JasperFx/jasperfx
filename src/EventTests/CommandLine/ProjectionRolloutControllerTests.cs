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

    private class RecordingView : IProjectionRolloutView
    {
        public readonly List<string> Errors = [];
        public readonly List<string> Messages = [];
        public readonly List<ProjectionRolloutRow> Rows = [];

        public void WriteRollouts(IReadOnlyList<ProjectionRolloutRow> rows) => Rows.AddRange(rows);
        public void WriteMessage(string message) => Messages.Add(message);
        public void WriteError(string message) => Errors.Add(message);
    }
}
