using EventTests.Projections;
using EventTests.Projections.Definitions;
using JasperFx.CommandLine;
using JasperFx.Events;
using JasperFx.Events.CommandLine;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;

namespace EventTests.CommandLine;

// jasperfx#1575: projections definitions, with --write and --check
public class ProjectionFingerprintControllerTests : IDisposable
{
    private readonly RecordingView theView = new();
    private readonly string theDirectory = Path.Combine(Path.GetTempPath(), "jfx-fingerprint-" + Guid.NewGuid().ToString("N"));
    private readonly string theLockFile;

    private readonly List<ProjectionBase> theProjections =
    [
        DefinitionFixtures.SelfAggregating(ProjectionLifecycle.Async),
        DefinitionFixtures.Validated(new DefOrderSummaryProjection()),
        DefinitionFixtures.Validated(new DefCustomerTotalsProjection())
    ];

    public ProjectionFingerprintControllerTests()
    {
        Directory.CreateDirectory(theDirectory);
        theLockFile = Path.Combine(theDirectory, "projections.lock.json");
    }

    public void Dispose()
    {
        Directory.Delete(theDirectory, true);
    }

    // The store answers from its registered projections and from nothing else. Any other member a substitute is
    // asked for would be a database call in a real store, and the last test asserts none was made.
    private IEventStore theStore(string subject = "marten://main")
    {
        var store = Substitute.For<IEventStore>();
        store.Subject.Returns(new Uri(subject));
        store.ProjectionDefinitions().Returns(_ => ProjectionDefinition.ForAll(theProjections.OfType<JasperFx.Events.Subscriptions.ISubscriptionSource>()));
        return store;
    }

    private static ProjectionInput parse(params string[] args)
    {
        var command = new ProjectionsCommand();
        var input = (ProjectionInput)command.Usages.BuildInput(new Queue<string>(args), new ActivatorCommandCreator());
        ProjectionsCommand.TryUseProjectionName(input).ShouldBeTrue();
        return input;
    }

    private bool execute(params string[] args) => executeAgainst([theStore()], args);

    // Through ExecuteAsync, as the command runs it. Only --accept waits on anything.
    private bool executeAgainst(IEventStore[] stores, params string[] args)
        => new ProjectionFingerprintController(stores, theView)
            .ExecuteAsync(parse(args), TestContext.Current.CancellationToken).GetAwaiter().GetResult();

    [Fact]
    public void the_command_line_of_the_issue()
    {
        var write = parse("definitions", "--write", "projections.lock.json");
        write.Action.ShouldBe(ProjectionAction.definitions);
        write.WriteFlag.ShouldBe("projections.lock.json");

        var check = parse("definitions", "--check", "projections.lock.json", "--fail-on", "Refold");
        check.CheckFlag.ShouldBe("projections.lock.json");
        check.FailOnFlag.ShouldBe(ProjectionCheckFailOn.Refold);

        parse("definitions", "--check", "projections.lock.json").FailOnFlag.ShouldBe(ProjectionCheckFailOn.Any);
    }

    [Fact]
    public void without_a_mode_it_prints_every_definition()
    {
        execute("definitions").ShouldBeTrue();

        theView.Definitions!.Entries.Select(x => x.Definition.Name).ShouldBe(["customer-totals", "order-summary", "orders"]);
        File.Exists(theLockFile).ShouldBeFalse();
    }

    [Fact]
    public void one_projection_can_be_printed()
    {
        execute("definitions", "orders").ShouldBeTrue();
        theView.Definitions!.Entries.Single().Definition.Name.ShouldBe("orders");

        execute("definitions", "--projection", "nothing").ShouldBeFalse();
        theView.Errors.Single().ShouldBe("No projection named 'nothing' is registered.");
    }

    [Fact]
    public void write_then_check_passes()
    {
        execute("definitions", "--write", theLockFile).ShouldBeTrue();
        theView.Messages.Single().ShouldBe($"Wrote the definitions of 3 projection(s) to {theLockFile}");

        execute("definitions", "--check", theLockFile).ShouldBeTrue();

        theView.Failed.ShouldBe(false);
        theView.Check!.HasDifferences.ShouldBeFalse();
        theView.Check.Results.Count.ShouldBe(3);
    }

    [Fact]
    public void the_written_file_is_the_same_text_every_time()
    {
        execute("definitions", "--write", theLockFile).ShouldBeTrue();
        var first = File.ReadAllText(theLockFile);

        theProjections.Reverse();
        execute("definitions", "--write", theLockFile).ShouldBeTrue();

        File.ReadAllText(theLockFile).ShouldBe(first);
        first.ShouldNotContain("\r");
        first.ShouldEndWith("}\n");
    }

    [Fact]
    public void a_projection_that_changed_since_the_lock_file_fails_the_check()
    {
        execute("definitions", "--write", theLockFile).ShouldBeTrue();

        // The stream type filter is structure: it changes which events every document is built from
        theProjections.OfType<DefOrderSummaryProjection>().Single().FilterIncomingEventsOnStreamType();

        execute("definitions", "--check", theLockFile).ShouldBeFalse();

        theView.Failed.ShouldBe(true);
        var difference = theView.Check!.Differences.Single().Comparison;
        difference.Name.ShouldBe("order-summary");
        difference.Answer.ShouldBe(ProjectionChangeAnswer.NewVersion);
        difference.Changes.Single().Key.ShouldBe(DefinitionKeys.StreamTypeFilter);

        theView.Messages.Last().ShouldContain($"projections definitions --write {theLockFile}");
    }

    [Fact]
    public void fail_on_relaxes_the_check_and_still_reports()
    {
        execute("definitions", "--write", theLockFile).ShouldBeTrue();

        theProjections.OfType<DefCustomerTotalsProjection>().Single().Lifecycle = ProjectionLifecycle.Inline;

        execute("definitions", "--check", theLockFile).ShouldBeFalse();
        execute("definitions", "--check", theLockFile, "--fail-on", "Refold").ShouldBeTrue();

        theView.Failed.ShouldBe(false);
        theView.Check!.HasDifferences.ShouldBeTrue();
    }

    [Fact]
    public void a_check_without_a_lock_file_fails_and_says_how_to_write_one()
    {
        execute("definitions", "--check", theLockFile).ShouldBeFalse();

        theView.Errors.Single().ShouldContain($"projections definitions --write {theLockFile}");
    }

    [Fact]
    public void a_file_that_is_not_a_lock_file_fails_the_check()
    {
        File.WriteAllText(theLockFile, "{ }");

        execute("definitions", "--check", theLockFile).ShouldBeFalse();
        theView.Errors.Single().ShouldContain("\"projections\" array");
    }

    [Fact]
    public void write_and_check_together_are_refused()
    {
        execute("definitions", "--write", theLockFile, "--check", theLockFile).ShouldBeFalse();

        theView.Errors.Single().ShouldBe("Use either --write or --check, not both.");
        File.Exists(theLockFile).ShouldBeFalse();
    }

    [Theory]
    [InlineData("--tenant", "t1")]
    [InlineData("--database", "db1")]
    public void tenant_and_database_do_not_apply(string flag, string value)
    {
        execute("definitions", flag, value).ShouldBeFalse();

        theView.Errors.Single().ShouldContain("--tenant and --database don't apply");
    }

    [Fact]
    public void a_lock_file_is_for_every_projection()
    {
        execute("definitions", "orders", "--write", theLockFile).ShouldBeFalse();

        theView.Errors.Single().ShouldContain("--projection and --store don't apply with --write or --check");
        File.Exists(theLockFile).ShouldBeFalse();
    }

    [Fact]
    public void every_store_of_the_application_is_in_the_lock_file()
    {
        executeAgainst([theStore(), theStore("marten://other")], "definitions", "--write", theLockFile).ShouldBeTrue();

        var written = ProjectionDefinitionLock.ReadFrom(theLockFile);
        written.Entries.Count.ShouldBe(6);
        written.Entries.Select(x => x.Store).Distinct().Count().ShouldBe(2);

        executeAgainst([theStore(), theStore("marten://other")], "definitions", "--check", theLockFile).ShouldBeTrue();
    }

    [Fact]
    public void a_store_that_cannot_list_its_definitions_is_an_error_and_not_an_empty_file()
    {
        var store = Substitute.For<IEventStore>();
        store.Subject.Returns(new Uri("custom://store"));
        store.ProjectionDefinitions().Returns(_ => throw new NotSupportedException("This store does not implement ProjectionDefinitions"));

        executeAgainst([store], "definitions", "--write", theLockFile).ShouldBeFalse();

        theView.Errors.Single().ShouldBe("This store does not implement ProjectionDefinitions");
        File.Exists(theLockFile).ShouldBeFalse();
    }

    [Fact]
    public void nothing_is_asked_of_a_store_but_its_subject_and_its_definitions()
    {
        // The point of the check is CI without a database. Every other member of IEventStore reaches one.
        var store = theStore();

        executeAgainst([store], "definitions", "--write", theLockFile).ShouldBeTrue();
        executeAgainst([store], "definitions", "--check", theLockFile).ShouldBeTrue();
        executeAgainst([store], "definitions").ShouldBeTrue();

        store.ReceivedCalls().Select(x => x.GetMethodInfo().Name).Distinct().OrderBy(x => x, StringComparer.Ordinal)
            .ShouldBe(["ProjectionDefinitions", "get_Subject"]);
    }

    // ---- --accept (marten#6006): the one mode that writes to a database ----

    [Fact]
    public void the_command_line_of_accept()
    {
        var input = parse("definitions", "--accept", "orders", "--database", "db1", "--yes");

        input.Action.ShouldBe(ProjectionAction.definitions);
        input.AcceptFlag.ShouldBeTrue();
        input.ProjectionFlag.ShouldBe("orders");
        input.DatabaseFlag.ShouldBe("db1");
        input.YesFlag.ShouldBeTrue();
    }

    [Fact]
    public async Task accept_needs_the_name_of_a_projection()
    {
        var store = theStore();

        executeAgainst([store], "definitions", "--accept", "--yes").ShouldBeFalse();

        theView.Errors.Single().ShouldBe("Name the projection whose definition to accept.");
        await store.DidNotReceiveWithAnyArgs().AcceptProjectionDefinitionAsync(default!, default, default);
    }

    [Fact]
    public async Task accept_asks_first_and_then_tells_the_store()
    {
        var store = theStore();
        theView.Answer = true;

        executeAgainst([store], "definitions", "--accept", "ORDERS").ShouldBeTrue();

        theView.Questions.Single().ShouldContain("Accept the definition that projection 'orders' runs under now, in every database of marten://main");

        // By the name as it is registered, and for every database
        await store.Received(1).AcceptProjectionDefinitionAsync("orders", null, Arg.Any<CancellationToken>());
        theView.Messages.Single().ShouldStartWith("Accepted the current definition of projection 'orders' in every database of");
    }

    [Fact]
    public async Task accept_for_one_database_without_a_question()
    {
        var store = theStore();

        executeAgainst([store], "definitions", "--accept", "orders", "--database", "db1", "--yes").ShouldBeTrue();

        theView.Questions.ShouldBeEmpty();
        await store.Received(1).AcceptProjectionDefinitionAsync("orders", "db1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task an_accept_that_is_not_confirmed_changes_nothing()
    {
        var store = theStore();
        theView.Answer = false;

        executeAgainst([store], "definitions", "--accept", "orders").ShouldBeFalse();

        await store.DidNotReceiveWithAnyArgs().AcceptProjectionDefinitionAsync(default!, default, default);
    }

    [Fact]
    public async Task accept_of_a_projection_that_is_not_registered_is_refused()
    {
        var store = theStore();

        executeAgainst([store], "definitions", "--accept", "nothing", "--yes").ShouldBeFalse();

        theView.Errors.Single().ShouldBe("No projection named 'nothing' is registered.");
        await store.DidNotReceiveWithAnyArgs().AcceptProjectionDefinitionAsync(default!, default, default);
    }

    [Fact]
    public void accept_on_a_store_that_does_not_track_definitions_says_so()
    {
        var store = theStore();
        store.AcceptProjectionDefinitionAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new NotSupportedException("This store does not track projection definitions"));

        executeAgainst([store], "definitions", "--accept", "orders", "--yes").ShouldBeFalse();

        theView.Errors.Single().ShouldBe("This store does not track projection definitions");
        theView.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task accept_goes_to_every_store_that_registers_the_projection_unless_one_is_named()
    {
        var main = theStore();
        var other = theStore("marten://other");

        executeAgainst([main, other], "definitions", "--accept", "orders", "--yes").ShouldBeTrue();
        await main.Received(1).AcceptProjectionDefinitionAsync("orders", null, Arg.Any<CancellationToken>());
        await other.Received(1).AcceptProjectionDefinitionAsync("orders", null, Arg.Any<CancellationToken>());

        executeAgainst([main, other], "definitions", "--accept", "orders", "--store", "marten://other", "--yes").ShouldBeTrue();
        await main.Received(1).AcceptProjectionDefinitionAsync("orders", null, Arg.Any<CancellationToken>());
        await other.Received(2).AcceptProjectionDefinitionAsync("orders", null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("--write")]
    [InlineData("--check")]
    public async Task accept_stands_alone(string flag)
    {
        var store = theStore();

        executeAgainst([store], "definitions", "--accept", "orders", flag, theLockFile, "--yes").ShouldBeFalse();

        theView.Errors.Single().ShouldBe("Use --accept by itself, without --write or --check.");
        File.Exists(theLockFile).ShouldBeFalse();
        await store.DidNotReceiveWithAnyArgs().AcceptProjectionDefinitionAsync(default!, default, default);
    }

    [Fact]
    public void accept_is_for_a_database_and_not_for_a_tenant()
    {
        executeAgainst([theStore()], "definitions", "--accept", "orders", "--tenant", "t1", "--yes").ShouldBeFalse();

        theView.Errors.Single().ShouldContain("--tenant doesn't apply");
    }

    [Fact]
    public void the_synchronous_entry_point_never_accepts()
    {
        var store = theStore();

        new ProjectionFingerprintController([store], theView).Execute(parse("definitions", "--accept", "orders", "--yes"))
            .ShouldBeFalse();

        store.ReceivedCalls().Select(x => x.GetMethodInfo().Name).ShouldNotContain("AcceptProjectionDefinitionAsync");
    }

    [Fact]
    public void the_help_shows_the_new_name_only()
    {
        var usage = new ProjectionsCommand().Usages.Arguments.First().ToUsageDescription().Split('|');
        usage.ShouldContain("definitions");
        usage.ShouldNotContain("fingerprint");
    }

    // Build scripts call the action by the name it had until 3.44
    [Fact]
    public async Task the_earlier_name_does_the_same()
    {
        var token = TestContext.Current.CancellationToken;
        var written = new List<string>();

        foreach (var name in new[] { "fingerprint", "definitions" })
        {
            var file = Path.Combine(theDirectory, name + ".json");
            (await run(name)).ShouldBeTrue();
            (await run(name, "--write", file)).ShouldBeTrue();
            (await run(name, "--check", file)).ShouldBeTrue();
            written.Add(await File.ReadAllTextAsync(file, token));
        }

        written[1].ShouldBe(written[0]);

        theProjections.OfType<DefOrderSummaryProjection>().Single().FilterIncomingEventsOnStreamType();
        foreach (var name in new[] { "fingerprint", "definitions" })
        {
            (await run(name, "--check", Path.Combine(theDirectory, name + ".json"))).ShouldBeFalse();
            (await run(name, "--check", Path.Combine(theDirectory, name + ".json"), "--fail-on", "NewVersion")).ShouldBeFalse();
        }

        // --accept takes the projection as the argument of the action, before it or after it
        foreach (var name in new[] { "fingerprint", "definitions" })
        {
            foreach (var args in new[]
                     {
                         new[] { name, "--accept", "orders" }, [name, "orders", "--accept"], [name, "--accept", "--projection", "orders"]
                     })
            {
                var input = parse(args);
                input.AcceptFlag.ShouldBeTrue();
                input.ProjectionFlag.ShouldBe("orders");
            }
        }

        // The whole command, as the application's Main() runs it
        Task<bool> run(params string[] args)
        {
            var input = parse(args);
            input.HostBuilder = Host.CreateDefaultBuilder().ConfigureServices(x => x.AddSingleton(theStore()));
            return new ProjectionsCommand().Execute(input);
        }
    }

    private sealed class RecordingView : IProjectionFingerprintView
    {
        public bool Answer { get; set; }
        public List<string> Questions { get; } = new();

        public bool Confirm(string question)
        {
            Questions.Add(question);
            return Answer;
        }

        public ProjectionDefinitionLock? Definitions { get; private set; }
        public ProjectionDefinitionCheck? Check { get; private set; }
        public bool? Failed { get; private set; }
        public List<string> Messages { get; } = new();
        public List<string> Errors { get; } = new();

        public void WriteDefinitions(ProjectionDefinitionLock definitions) => Definitions = definitions;

        public void WriteCheck(ProjectionDefinitionCheck check, bool failed)
        {
            Check = check;
            Failed = failed;
        }

        public void WriteMessage(string message) => Messages.Add(message);
        public void WriteError(string message) => Errors.Add(message);
    }
}
