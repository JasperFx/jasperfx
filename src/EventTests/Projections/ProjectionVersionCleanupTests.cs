using JasperFx.CommandLine;
using JasperFx.Events;
using JasperFx.Events.CommandLine;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections;

// marten#6420: remove a projection version that is not used any more
public class ProjectionVersionCleanupTests
{
    private readonly RolloutStorage theStorage = new();
    private readonly List<RolloutDatabase> theDatabases = [];
    private readonly List<ShardName> theShards = [];
    private readonly IEventStore theStore = Substitute.For<IEventStore, IProjectionVersionCleaner>();
    private readonly Dictionary<string, ProjectionVersionRemains> theRemains = new();
    private readonly List<string> theRemoved = [];
    private readonly RecordingView theView = new();
    private Exception? theFailure;

    private IProjectionVersionCleaner theCleaner => (IProjectionVersionCleaner)theStore;

    public ProjectionVersionCleanupTests()
    {
        theStore.Subject.Returns(new Uri("marten://main"));
        theStore.RegisteredShardNames(true).Returns(_ => theShards.ToArray());
        theStore.AllDatabases().Returns(_ => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>(theDatabases.Select(x => x.Database).ToArray()));
        var rollouts = new ProjectionRollouts(() => [], () => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([]),
            theStorage, NullLogger.Instance);
        theStore.ProjectionRollouts.Returns(rollouts);

        theCleaner.DescribeKeptVersions().Returns([]);
        theCleaner.DescribeVersion(Arg.Any<string>(), Arg.Any<uint>())
            .Returns(x => new ProjectionVersionContents(x.ArgAt<string>(0), x.ArgAt<uint>(1)) { MemberNames = ["Order"], Tables = ["s.order_" + x.ArgAt<uint>(1)] });
        theCleaner.FindRemainsAsync(Arg.Any<IEventDatabase>(), Arg.Any<ProjectionVersionContents>(), Arg.Any<CancellationToken>())
            .Returns(x => theRemains[x.ArgAt<IEventDatabase>(0).Identifier]);
        theCleaner.RemoveAsync(Arg.Any<IEventDatabase>(), Arg.Any<ProjectionVersionContents>(), Arg.Any<CancellationToken>())
            .Returns(x =>
            {
                var identifier = x.ArgAt<IEventDatabase>(0).Identifier;
                if (theFailure != null && identifier == "two") throw theFailure;
                theRemoved.Add(identifier);
                theRemains[identifier] = new ProjectionVersionRemains(identifier, []);
                return Task.CompletedTask;
            });

        registers(54, 53);
        hasLeft("one", 100);
        hasLeft("two", 100);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private void registers(params uint[] versions)
    {
        theShards.Clear();
        theShards.AddRange(versions.Select(x => ShardName.Compose("claims", version: x)));
    }

    private void hasLeft(string identifier, long sequence)
    {
        theDatabases.Add(new RolloutDatabase(identifier) { Progress = { new ShardState("claims:V54:All", 100) } });
        theRemains[identifier] = new ProjectionVersionRemains(identifier, [new("table", "s.order_52", "1 MB")])
        {
            Positions = [new ProjectionPosition(ShardName.Compose("claims", version: 52), sequence)],
            SilentFor = TimeSpan.FromDays(1)
        };
    }

    private ProjectionVersionCleanup theCleanup => ProjectionVersionCleanup.For(theStore)!;

    private Task<bool> execute(params string[] args)
    {
        var input = (ProjectionInput)new ProjectionsCommand().Usages.BuildInput(new Queue<string>(args), new ActivatorCommandCreator());
        ProjectionsCommand.TryUseProjectionName(input).ShouldBeTrue();
        return new ProjectionCleanupController([theStore], theView).ExecuteAsync(input, Token);
    }

    [Fact]
    public async Task removes_from_every_database_and_forgets_the_version()
    {
        await theStorage.WriteAsync([
            new("claims", 52, ProjectionRolloutRecord.StoreScope, "Promoted"),
            new("claims", 53, ProjectionRolloutRecord.StoreScope, "Retired") { PriorVersion = 52 }
        ], Token);

        (await execute("cleanup", "claims", "--version", "52", "--yes")).ShouldBeTrue();

        theRemoved.ShouldBe(["one", "two"]);
        theStorage.Records.ShouldHaveSingleItem().Version.ShouldBe(53u);
    }

    [Fact]
    public async Task shows_what_it_would_do_and_does_nothing_without_a_yes()
    {
        (await execute("cleanup", "claims", "--version", "52")).ShouldBeFalse();

        theView.Plans.ShouldHaveSingleItem().Databases.Count.ShouldBe(2);
        theRemoved.ShouldBeEmpty();
        theStorage.Writes.ShouldBe(0);
    }

    [Theory]
    [InlineData("54", "current version")]
    [InlineData("53", "is served")]
    [InlineData("55", "newer")]
    public async Task never_a_version_that_this_application_has(string version, string message)
    {
        (await execute("cleanup", "claims", "--version", version, "--yes")).ShouldBeFalse();

        theView.Errors.ShouldHaveSingleItem().ShouldContain(message);
        theRemoved.ShouldBeEmpty();
    }

    [Fact]
    public async Task not_without_a_version()
    {
        (await execute("cleanup", "claims", "--yes")).ShouldBeFalse();
        theRemoved.ShouldBeEmpty();
    }

    [Fact]
    public async Task not_while_the_successor_has_not_taken_over()
    {
        await theStorage.WriteAsync([new("claims", 53, ProjectionRolloutRecord.StoreScope, "CaughtUp") { PriorVersion = 52 }], Token);

        (await execute("cleanup", "claims", "--version", "52", "--yes")).ShouldBeFalse();

        theView.Errors.ShouldHaveSingleItem().ShouldContain("CaughtUp");
        theRemoved.ShouldBeEmpty();
    }

    // No application runs it at the moment, and what was built of it is all that is needed to go on
    [Theory]
    [InlineData("Building")]
    [InlineData("CaughtUp")]
    public async Task not_while_it_is_being_built(string state)
    {
        registers(55, 53);
        await theStorage.WriteAsync([
            new("claims", 54, ProjectionRolloutRecord.StoreScope, state) { PriorVersion = 53 }
        ], Token);

        (await execute("cleanup", "claims", "--version", "54", "--yes")).ShouldBeFalse();

        theView.Plans.ShouldHaveSingleItem().Objections.ShouldHaveSingleItem().ShouldContain("projections abandon claims --version 54");
        theRemoved.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_version_that_was_given_up()
    {
        registers(55, 53);
        await theStorage.WriteAsync([
            new("claims", 54, ProjectionRolloutRecord.StoreScope, "Held") { PriorVersion = 53 }
        ], Token);

        (await execute("cleanup", "claims", "--version", "54", "--yes")).ShouldBeTrue();

        theRemoved.ShouldBe(["one", "two"]);
    }

    [Fact]
    public async Task not_while_a_node_has_it()
    {
        await theStorage.WriteAsync([new("claims", 52, ProjectionRolloutRecord.NodeScope(Guid.NewGuid()), "Reads")], Token);

        (await execute("cleanup", "claims", "--version", "52", "--yes")).ShouldBeFalse();
        theRemoved.ShouldBeEmpty();

        // A node that was gone without a word does not hold it back forever
        (await ProjectionVersionCleanup.For(theStore, TimeSpan.Zero)!.PlanAsync("claims", 52, null, Token))
            .Objections.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_node_that_starts_after_the_plan_was_made()
    {
        var plan = await theCleanup.PlanAsync("claims", 52, null, Token);
        plan.Objections.ShouldBeEmpty();
        await theStorage.WriteAsync([new("claims", 52, ProjectionRolloutRecord.NodeScope(Guid.NewGuid()), "Runs")], Token);

        await Should.ThrowAsync<InvalidOperationException>(() => theCleanup.ExecuteAsync(plan, null, Token));
        theRemoved.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_database_where_something_still_runs_it_is_left_alone()
    {
        theRemains["one"] = theRemains["one"] with { SilentFor = TimeSpan.FromSeconds(10) };

        (await execute("cleanup", "claims", "--version", "52", "--yes")).ShouldBeFalse();

        theRemoved.ShouldBe(["two"]);
        theView.Results.Single(x => x.Problem != null).Remains.Database.ShouldBe("one");
    }

    [Fact]
    public async Task without_a_prior_version_the_current_one_has_to_be_as_far()
    {
        registers(54);
        theDatabases[1].Progress[0] = new ShardState("claims:V54:All", 99);

        (await execute("cleanup", "claims", "--version", "52", "--yes")).ShouldBeFalse();

        theRemoved.ShouldBe(["one"]);
        theView.Results.Single(x => x.Problem != null).Problem!.ShouldContain("has not caught up");
    }

    [Fact]
    public async Task goes_on_where_it_stopped()
    {
        await theStorage.WriteAsync([new("claims", 52, "contents", "Recorded")], Token);
        theFailure = new TimeoutException("the database is gone");

        (await execute("cleanup", "claims", "--version", "52", "--yes")).ShouldBeFalse();
        theRemoved.ShouldBe(["one"]);

        // What is known about the version is still needed
        theStorage.Records.Count.ShouldBe(1);

        theFailure = null;
        (await execute("cleanup", "claims", "--version", "52", "--yes")).ShouldBeTrue();
        theRemains["two"].Items.ShouldBeEmpty();
        theStorage.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task one_database()
    {
        await theStorage.WriteAsync([new("claims", 52, "contents", "Recorded")], Token);

        (await execute("cleanup", "claims", "--version", "52", "--database", "two", "--yes")).ShouldBeTrue();

        theRemoved.ShouldBe(["two"]);
        theStorage.Records.Count.ShouldBe(1);
    }

    [Fact]
    public async Task knows_the_members_a_later_release_does_not_have()
    {
        theCleaner.DescribeKeptVersions().Returns([
            new ProjectionVersionContents("claims", 52) { MemberNames = ["Order", "Dropped"], Tables = ["s.order_52", "s.dropped_52"] }
        ]);
        await theCleanup.RecordContentsAsync(Token);

        // The same again is nothing new, and a release that knows less does not take anything away
        theCleaner.DescribeKeptVersions().Returns([new ProjectionVersionContents("claims", 52) { MemberNames = ["Order"] }]);
        await theCleanup.RecordContentsAsync(Token);
        theStorage.Writes.ShouldBe(1);

        var plan = await theCleanup.PlanAsync("claims", 52, null, Token);
        plan.Contents.AllNames().ShouldBe(["claims", "Order", "Dropped"]);
        plan.Contents.Tables.ShouldBe(["s.order_52", "s.dropped_52"]);
    }

    [Fact]
    public async Task a_projection_that_nobody_knows()
    {
        (await execute("cleanup", "claim", "--version", "52", "--yes")).ShouldBeFalse();
        await Should.ThrowAsync<ArgumentException>(() => theCleanup.PlanAsync("claim", 52, null, Token));
    }

    private class RecordingView : IProjectionCleanupView
    {
        public List<ProjectionCleanupPlan> Plans { get; } = [];
        public List<DatabaseCleanupPlan> Results { get; } = [];
        public List<string> Errors { get; } = [];

        public void WritePlan(Uri store, ProjectionCleanupPlan plan) => Plans.Add(plan);
        public void WriteResult(DatabaseCleanupPlan result) => Results.Add(result);
        public void WriteMessage(string message) { }
        public void WriteError(string message) => Errors.Add(message);
        public bool Confirm(string question) => false;
    }
}
