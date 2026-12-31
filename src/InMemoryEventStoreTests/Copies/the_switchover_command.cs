using System.Text.Json;
using JasperFx;
using JasperFx.CommandLine;
using JasperFx.Events;
using JasperFx.Events.CommandLine;
using JasperFx.Events.InMemory;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Switchovers;
using Shouldly;

namespace InMemoryEventStoreTests.Copies;

/// <summary>jasperfx#1572: <c>projections switchover</c>, against a node that does the work.</summary>
public class the_switchover_command : CopiedTrips
{
    private readonly RecordingView theView = new();

    private Task<bool> run(params string[] args) => runAgainst([theStore], args);

    private Task<bool> runAgainst(IEventStore[] stores, params string[] args)
    {
        var input = (ProjectionInput)new ProjectionsCommand().Usages.BuildInput(
            new Queue<string>(args.Prepend("switchover")), new ActivatorCommandCreator());
        input.Action.ShouldBe(ProjectionAction.switchover);

        // As ProjectionsCommand does
        input.ProjectionFlag ??= input.ProjectionName;
        return new ProjectionSwitchoverController(stores, theView).ExecuteAsync(input);
    }

    [Fact]
    public async Task there_and_back_and_there_and_the_old_tables_go()
    {
        await StartNodeAndMoveAsync(2);

        (await run("Trips", "--start")).ShouldBeTrue();
        (await RecordAsync())!.SwitchMode.ShouldBe(ProjectionSwitchMode.Held);
        await WaitUntilReadyAsync();

        (await run("Trips", "--status")).ShouldBeTrue();
        theView.Statuses.Single().Ready.ShouldBeTrue();
        theView.Statuses.Single().Store.ShouldBe(((IEventStore)theStore).Subject);

        (await run("Trips", "--compare")).ShouldBeTrue();
        (await run("Trips", "--accept")).ShouldBeTrue();
        await WaitUntilReadyAsync();

        (await run("trips", "--switch")).ShouldBeTrue();
        theView.Results.Single().State.ShouldBe(ProjectionCopyState.Switched);
        await MoveAsync();
        await AssertEveryEventCountedOnceAsync();

        (await run("Trips", "--back")).ShouldBeTrue();
        (await RecordAsync())!.Direction.ShouldBe(ProjectionCopyDirection.Back);
        await MoveAsync();
        await AssertEveryEventCountedOnceAsync();

        theView.Questions.ShouldBeEmpty();
        (await run("Trips", "--drop-old")).ShouldBeTrue();
        theView.Questions.Single().ShouldContain("Drop the old tables of 'Trips' in every database");
        await WaitForStateAsync(null);
    }

    [Fact]
    public async Task by_itself_when_ready()
    {
        await StartNodeAndMoveAsync(2);
        (await run("Trips", "--start", "--when-ready")).ShouldBeTrue();
        await WaitForStateAsync(ProjectionCopyState.Switched);
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task who_starts_the_switch_can_be_changed_later()
    {
        await StartNodeAndMoveAsync(2);
        (await run("Trips", "--start", "--hold")).ShouldBeTrue();
        await WaitUntilReadyAsync();
        (await run("Trips", "--hold")).ShouldBeTrue();
        (await RecordAsync())!.State.ShouldBe(ProjectionCopyState.Building);

        (await run("Trips", "--when-ready")).ShouldBeTrue();
        await WaitForStateAsync(ProjectionCopyState.Switched);
    }

    [Fact]
    public async Task who_asks_and_until_when()
    {
        await StartNodeAndMoveAsync(2);
        (await run("Trips", "--start", "--caller", "ann")).ShouldBeTrue();
        await WaitUntilReadyAsync();

        (await run("Trips", "--when-ready", "--until", "2001-01-01T00:00Z")).ShouldBeFalse();
        theView.Results.Single().Problems.Single().Code.ShouldBe(ProjectionCopyCodes.DeadlinePassed);

        var until = DateTimeOffset.UtcNow.AddHours(1);
        (await run("Trips", "--when-ready", "--until", until.ToString("O"), "--caller", "bob")).ShouldBeTrue();
        await WaitForStateAsync(ProjectionCopyState.Switched);

        (await run("Trips", "--status")).ShouldBeTrue();
        var status = theView.Statuses.Single();
        status.StartedBy.ShouldBe("ann");
        status.SwitchModeSetBy.ShouldBe("bob");
        status.WhenReadyUntil.ShouldBe(until);
        ProjectionSwitchoverView.DescribeMode(status).ShouldStartWith($"The nodes switch when everything is ready, until {until:u}. Set by bob");

        // In one step with the start
        (await run("Trips", "--drop-old", "--yes")).ShouldBeTrue();
        await WaitForStateAsync(null);
        (await run("Trips", "--start", "--when-ready", "--until", "2001-01-01T00:00Z")).ShouldBeFalse();
        theView.Results.Single().Problems.Single().Code.ShouldBe(ProjectionCopyCodes.DeadlinePassed);
        (await RecordAsync()).ShouldBeNull();

        var later = DateTimeOffset.UtcNow.AddHours(2);
        (await run("Trips", "--start", "--when-ready", "--until", later.ToString("O"))).ShouldBeTrue();
        (await RecordAsync())!.WhenReadyUntil.ShouldBe(later);
        await WaitForStateAsync(ProjectionCopyState.Switched);
        (await RecordAsync())!.SwitchedBy.ShouldNotBeNull();
    }

    [Fact]
    public async Task giving_up_asks_first()
    {
        await StartNodeAndMoveAsync(2);
        (await run("Trips", "--start")).ShouldBeTrue();

        theView.Answer = false;
        (await run("Trips", "--abandon")).ShouldBeFalse();
        theView.Questions.Single().ShouldContain("Give up the switchover of 'Trips' in every database");
        (await RecordAsync()).ShouldNotBeNull();

        (await run("Trips", "--abandon", "--yes")).ShouldBeTrue();
        theView.Questions.Count.ShouldBe(1);
        (await RecordAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task a_refusal_fails_the_command_with_the_reasons()
    {
        // Nobody runs the projection
        await MoveAsync();
        (await run("Trips", "--start")).ShouldBeTrue();

        (await run("Trips", "--switch")).ShouldBeFalse();
        theView.Results.Single().Problems.Select(x => x.Code).ShouldContain(ProjectionCopyCodes.NotReported);

        (await run("Trips", "--start")).ShouldBeFalse();
        theView.Results.Single().Problems.Single().Code.ShouldBe(ProjectionCopyCodes.CopyExists);
    }

    [Fact]
    public async Task removing_the_protection()
    {
        await StartNodeAndMoveAsync(2);
        (await run("Trips", "--start", "--when-ready")).ShouldBeTrue();
        await WaitForStateAsync(ProjectionCopyState.Switched);
        (await run("--remove-protection", "--yes")).ShouldBeFalse();
        theView.Databases.Single().Problems.Single().Projection.ShouldBe("Trips");
        theView.Messages.ShouldNotContain(x => x.StartsWith("Before the next switchover"));

        (await run("Trips", "--drop-old", "--yes")).ShouldBeTrue();
        await WaitForStateAsync(null);
        (await run("--status")).ShouldBeTrue();
        theView.Databases.Single().IsProtected.ShouldBe(true);

        theView.Answer = false;
        (await run("--remove-protection")).ShouldBeFalse();
        theView.Questions.Single().ShouldContain("can write to these projections again. The next switch turns the protection on again.");
        (await run("--status")).ShouldBeTrue();
        theView.Databases.Single().IsProtected.ShouldBe(true);

        var file = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
        try
        {
            theView.Answer = true;
            (await run("--remove-protection", "--json", file)).ShouldBeTrue();
            theView.Databases.Single().IsProtected.ShouldBe(false);
            theView.Messages.Last().ShouldStartWith("Before the next switchover, stop every node on an older version");
            var json = JsonDocument.Parse(await File.ReadAllTextAsync(file)).RootElement[0];
            json.GetProperty("isProtected").GetBoolean().ShouldBeFalse();
            json.GetProperty("database").GetString().ShouldBe(TheDatabase.Identifier);
        }
        finally
        {
            File.Delete(file);
        }

        var other = new InMemoryDocumentStore { SupportsProjectionSwitchovers = true };
        (await runAgainst([other, theStore], "--remove-protection", "--yes")).ShouldBeFalse();
        theView.Errors.Last().ShouldContain("Name the store with --store");
    }

    [Fact]
    public async Task the_status_of_every_projection_and_of_none()
    {
        (await run("--status")).ShouldBeTrue();
        theView.Messages.Single().ShouldBe("There are no switchovers.");
        theView.Databases.Single().IsProtected.ShouldBe(false);

        await MoveAsync();
        (await run("Trips", "--start")).ShouldBeTrue();
        (await run("--status")).ShouldBeTrue();
        theView.Statuses.Single().ProjectionName.ShouldBe("Trips");
    }

    [Fact]
    public async Task the_same_as_json_as_the_api_answers()
    {
        var file = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
        try
        {
            await MoveAsync();
            (await run("Trips", "--start", "--json", file)).ShouldBeTrue();
            var result = JsonDocument.Parse(await File.ReadAllTextAsync(file)).RootElement[0];
            result.GetProperty("succeeded").GetBoolean().ShouldBeTrue();
            result.GetProperty("projectionName").GetString().ShouldBe("Trips");
            result.GetProperty("state").GetString().ShouldBe("Building");
            result.GetProperty("store").GetString().ShouldBe(((IEventStore)theStore).Subject.OriginalString);

            (await run("Trips", "--status", "--json", file)).ShouldBeTrue();
            var status = JsonDocument.Parse(await File.ReadAllTextAsync(file)).RootElement[0];
            status.GetProperty("ready").GetBoolean().ShouldBeFalse();
            status.GetProperty("notReady")[0].GetProperty("code").GetString().ShouldBe(ProjectionCopyCodes.NotReported);

            // Not what the call before has written
            (await run("Unknown", "--switch", "--json", file)).ShouldBeFalse();
            (await File.ReadAllTextAsync(file)).ShouldBe("[]");
            theView.Errors.Single().ShouldContain("'Unknown' is not a registered asynchronous projection");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("Say what to do", "Trips")]
    [InlineData("One action at a time", "Trips", "--start", "--switch")]
    [InlineData("One action at a time", "Trips", "--switch", "--when-ready")]
    [InlineData("either --when-ready or --hold", "Trips", "--start", "--when-ready", "--hold")]
    [InlineData("Name the projection", "--start")]
    [InlineData("takes no projection", "Trips", "--remove-protection")]
    [InlineData("One action at a time", "--remove-protection", "--status")]
    [InlineData("--tenant doesn't apply", "Trips", "--start", "--tenant", "t1")]
    [InlineData("no database 'other'", "Trips", "--start", "--database", "other")]
    [InlineData("version 7", "Trips", "--start", "--version", "7")]
    [InlineData("--until goes with --when-ready", "Trips", "--hold", "--until", "2030-01-01T00:00Z")]
    [InlineData("--until goes with --when-ready", "Trips", "--start", "--until", "2030-01-01T00:00Z")]
    [InlineData("is not a time", "Trips", "--when-ready", "--until", "tomorrow")]
    public async Task what_it_does_not_understand_changes_nothing(string reason, params string[] args)
    {
        (await run(args)).ShouldBeFalse();
        theView.Errors.Single().ShouldContain(reason);
        (await RecordAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task a_store_that_has_not_turned_it_on()
    {
        theStore.SupportsProjectionSwitchovers = false;
        (await run("Trips", "--start")).ShouldBeFalse();
        theView.Errors.Single().ShouldContain("not turned on");
    }

    [Fact]
    public async Task of_several_stores_the_one_that_has_the_projection()
    {
        var other = new InMemoryDocumentStore { SupportsProjectionSwitchovers = true };
        (await runAgainst([other, theStore], "Trips", "--start")).ShouldBeTrue();
        (await RecordAsync()).ShouldNotBeNull();

        (await runAgainst([other, theStore], "Unknown", "--start")).ShouldBeFalse();
        theView.Errors.Single().ShouldContain("No event store registers 'Unknown'");

        (await runAgainst([theStore, theStore], "Trips", "--switch")).ShouldBeFalse();
        theView.Errors.Last().ShouldContain("Several event stores register 'Trips'");
    }

    private sealed class RecordingView : IProjectionSwitchoverView
    {
        public bool Answer { get; set; } = true;
        public List<string> Questions { get; } = [];
        public List<string> Messages { get; } = [];
        public List<string> Errors { get; } = [];
        public IReadOnlyList<ProjectionSwitchoverStatus> Statuses { get; private set; } = [];
        public IReadOnlyList<ProjectionSwitchoverResult> Results { get; private set; } = [];

        public void WriteStatus(IReadOnlyList<ProjectionSwitchoverStatus> statuses) => Statuses = statuses;
        public void WriteResults(IReadOnlyList<ProjectionSwitchoverResult> results) => Results = results;
        public IReadOnlyList<ProjectionSwitchoverProtection> Databases { get; private set; } = [];
        public void WriteProtection(IReadOnlyList<ProjectionSwitchoverProtection> databases) => Databases = databases;
        public void WriteMessage(string message) => Messages.Add(message);
        public void WriteError(string message) => Errors.Add(message);

        public bool Confirm(string question)
        {
            Questions.Add(question);
            return Answer;
        }
    }
}
