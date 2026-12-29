using EventTests.Projections;
using EventTests.Projections.Definitions;
using JasperFx.CommandLine;
using JasperFx.Events;
using JasperFx.Events.CommandLine;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using NSubstitute;
using Shouldly;

namespace EventTests.CommandLine;

// jasperfx#1575: projections fingerprint, with --write and --check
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

    private bool executeAgainst(IEventStore[] stores, params string[] args)
        => new ProjectionFingerprintController(stores, theView).Execute(parse(args));

    [Fact]
    public void the_command_line_of_the_issue()
    {
        var write = parse("fingerprint", "--write", "projections.lock.json");
        write.Action.ShouldBe(ProjectionAction.fingerprint);
        write.WriteFlag.ShouldBe("projections.lock.json");

        var check = parse("fingerprint", "--check", "projections.lock.json", "--fail-on", "Refold");
        check.CheckFlag.ShouldBe("projections.lock.json");
        check.FailOnFlag.ShouldBe(ProjectionCheckFailOn.Refold);

        parse("fingerprint", "--check", "projections.lock.json").FailOnFlag.ShouldBe(ProjectionCheckFailOn.Any);
    }

    [Fact]
    public void without_a_mode_it_prints_every_definition()
    {
        execute("fingerprint").ShouldBeTrue();

        theView.Definitions!.Entries.Select(x => x.Definition.Name).ShouldBe(["customer-totals", "order-summary", "orders"]);
        File.Exists(theLockFile).ShouldBeFalse();
    }

    [Fact]
    public void one_projection_can_be_printed()
    {
        execute("fingerprint", "orders").ShouldBeTrue();
        theView.Definitions!.Entries.Single().Definition.Name.ShouldBe("orders");

        execute("fingerprint", "--projection", "nothing").ShouldBeFalse();
        theView.Errors.Single().ShouldBe("No projection named 'nothing' is registered.");
    }

    [Fact]
    public void write_then_check_passes()
    {
        execute("fingerprint", "--write", theLockFile).ShouldBeTrue();
        theView.Messages.Single().ShouldBe($"Wrote the definitions of 3 projection(s) to {theLockFile}");

        execute("fingerprint", "--check", theLockFile).ShouldBeTrue();

        theView.Failed.ShouldBe(false);
        theView.Check!.HasDifferences.ShouldBeFalse();
        theView.Check.Results.Count.ShouldBe(3);
    }

    [Fact]
    public void the_written_file_is_the_same_text_every_time()
    {
        execute("fingerprint", "--write", theLockFile).ShouldBeTrue();
        var first = File.ReadAllText(theLockFile);

        theProjections.Reverse();
        execute("fingerprint", "--write", theLockFile).ShouldBeTrue();

        File.ReadAllText(theLockFile).ShouldBe(first);
        first.ShouldNotContain("\r");
        first.ShouldEndWith("}\n");
    }

    [Fact]
    public void a_projection_that_changed_since_the_lock_file_fails_the_check()
    {
        execute("fingerprint", "--write", theLockFile).ShouldBeTrue();

        // The stream type filter is structure: it changes which events every document is built from
        theProjections.OfType<DefOrderSummaryProjection>().Single().FilterIncomingEventsOnStreamType();

        execute("fingerprint", "--check", theLockFile).ShouldBeFalse();

        theView.Failed.ShouldBe(true);
        var difference = theView.Check!.Differences.Single().Comparison;
        difference.Name.ShouldBe("order-summary");
        difference.Answer.ShouldBe(ProjectionChangeAnswer.NewVersion);
        difference.Changes.Single().Key.ShouldBe(DefinitionKeys.StreamTypeFilter);

        theView.Messages.Last().ShouldContain($"projections fingerprint --write {theLockFile}");
    }

    [Fact]
    public void fail_on_relaxes_the_check_and_still_reports()
    {
        execute("fingerprint", "--write", theLockFile).ShouldBeTrue();

        theProjections.OfType<DefCustomerTotalsProjection>().Single().Lifecycle = ProjectionLifecycle.Inline;

        execute("fingerprint", "--check", theLockFile).ShouldBeFalse();
        execute("fingerprint", "--check", theLockFile, "--fail-on", "Refold").ShouldBeTrue();

        theView.Failed.ShouldBe(false);
        theView.Check!.HasDifferences.ShouldBeTrue();
    }

    [Fact]
    public void a_check_without_a_lock_file_fails_and_says_how_to_write_one()
    {
        execute("fingerprint", "--check", theLockFile).ShouldBeFalse();

        theView.Errors.Single().ShouldContain($"projections fingerprint --write {theLockFile}");
    }

    [Fact]
    public void a_file_that_is_not_a_lock_file_fails_the_check()
    {
        File.WriteAllText(theLockFile, "{ }");

        execute("fingerprint", "--check", theLockFile).ShouldBeFalse();
        theView.Errors.Single().ShouldContain("\"projections\" array");
    }

    [Fact]
    public void write_and_check_together_are_refused()
    {
        execute("fingerprint", "--write", theLockFile, "--check", theLockFile).ShouldBeFalse();

        theView.Errors.Single().ShouldBe("Use either --write or --check, not both.");
        File.Exists(theLockFile).ShouldBeFalse();
    }

    [Theory]
    [InlineData("--tenant", "t1")]
    [InlineData("--database", "db1")]
    public void tenant_and_database_do_not_apply(string flag, string value)
    {
        execute("fingerprint", flag, value).ShouldBeFalse();

        theView.Errors.Single().ShouldContain("--tenant and --database don't apply");
    }

    [Fact]
    public void a_lock_file_is_for_every_projection()
    {
        execute("fingerprint", "orders", "--write", theLockFile).ShouldBeFalse();

        theView.Errors.Single().ShouldContain("--projection and --store don't apply with --write or --check");
        File.Exists(theLockFile).ShouldBeFalse();
    }

    [Fact]
    public void every_store_of_the_application_is_in_the_lock_file()
    {
        executeAgainst([theStore(), theStore("marten://other")], "fingerprint", "--write", theLockFile).ShouldBeTrue();

        var written = ProjectionDefinitionLock.ReadFrom(theLockFile);
        written.Entries.Count.ShouldBe(6);
        written.Entries.Select(x => x.Store).Distinct().Count().ShouldBe(2);

        executeAgainst([theStore(), theStore("marten://other")], "fingerprint", "--check", theLockFile).ShouldBeTrue();
    }

    [Fact]
    public void a_store_that_cannot_list_its_definitions_is_an_error_and_not_an_empty_file()
    {
        var store = Substitute.For<IEventStore>();
        store.Subject.Returns(new Uri("custom://store"));
        store.ProjectionDefinitions().Returns(_ => throw new NotSupportedException("This store does not implement ProjectionDefinitions"));

        executeAgainst([store], "fingerprint", "--write", theLockFile).ShouldBeFalse();

        theView.Errors.Single().ShouldBe("This store does not implement ProjectionDefinitions");
        File.Exists(theLockFile).ShouldBeFalse();
    }

    [Fact]
    public void nothing_is_asked_of_a_store_but_its_subject_and_its_definitions()
    {
        // The point of the check is CI without a database. Every other member of IEventStore reaches one.
        var store = theStore();

        executeAgainst([store], "fingerprint", "--write", theLockFile).ShouldBeTrue();
        executeAgainst([store], "fingerprint", "--check", theLockFile).ShouldBeTrue();
        executeAgainst([store], "fingerprint").ShouldBeTrue();

        store.ReceivedCalls().Select(x => x.GetMethodInfo().Name).Distinct().OrderBy(x => x, StringComparer.Ordinal)
            .ShouldBe(["ProjectionDefinitions", "get_Subject"]);
    }

    private sealed class RecordingView : IProjectionFingerprintView
    {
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
