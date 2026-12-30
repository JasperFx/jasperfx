using System.Text.Json;
using EventTests.Projections;
using EventTests.Projections.Definitions;
using JasperFx.CommandLine;
using JasperFx.Events;
using JasperFx.Events.CommandLine;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Definitions;
using JasperFx.Events.Subscriptions;
using NSubstitute;
using Shouldly;

namespace EventTests.CommandLine;

// marten#5247: projections definitions --keep-report
public class CompositeKeepReportControllerTests : IDisposable
{
    private readonly RecordingView theView = new();
    private readonly string theDirectory = Path.Combine(Path.GetTempPath(), "jfx-keep-report-" + Guid.NewGuid().ToString("N"));
    private readonly string theLockFile;
    private readonly string theJsonFile;
    private uint theVersion = 3;

    public CompositeKeepReportControllerTests()
    {
        Directory.CreateDirectory(theDirectory);
        theLockFile = Path.Combine(theDirectory, "projections.lock.json");
        theJsonFile = Path.Combine(theDirectory, "report.json");
    }

    public void Dispose() => Directory.Delete(theDirectory, true);

    private ISubscriptionSource[] theProjections()
    {
        var composite = new CompositeProjection<FakeOperations, FakeSession>("Orders") { Version = theVersion };
        composite.StageFor(1).Add(DefinitionFixtures.Validated(new KeepOrderProjection()));
        composite.StageFor(1).Add(DefinitionFixtures.Validated(new KeepReturnProjection()));
        return [composite, DefinitionFixtures.SelfAggregating(ProjectionLifecycle.Async)];
    }

    private IEventStore theStore(string subject = "marten://main")
    {
        var store = Substitute.For<IEventStore>();
        store.Subject.Returns(new Uri(subject));
        store.ProjectionDefinitions().Returns(_ => ProjectionDefinition.ForAll(theProjections()));
        store.CompositeKeepReports(Arg.Any<IEnumerable<ProjectionDefinition>>()).Returns(x =>
            CompositeKeepReport.ForAll(theProjections(), x.Arg<IEnumerable<ProjectionDefinition>>())
                .Select(r => r with { Store = subject }).ToArray());
        return store;
    }

    private static ProjectionInput parse(params string[] args)
    {
        var input = (ProjectionInput)new ProjectionsCommand().Usages.BuildInput(new Queue<string>(args), new ActivatorCommandCreator());
        ProjectionsCommand.TryUseProjectionName(input).ShouldBeTrue();
        return input;
    }

    private Task<bool> executeAsync(IEventStore store, params string[] args)
        => new CompositeKeepReportController([store], theView).ExecuteAsync(parse(args), TestContext.Current.CancellationToken);

    private void writeTheLockFile() => new ProjectionDefinitionLock(ProjectionDefinition.ForAll(theProjections())
        .Select(x => new ProjectionDefinitionLock.Entry(new Uri("marten://main").ToString(), x))).WriteTo(theLockFile);

    [Fact]
    public async Task compares_the_build_with_a_lock_file()
    {
        writeTheLockFile();
        theVersion = 4;
        var store = theStore();

        (await executeAsync(store, "definitions", "--keep-report", "--against", theLockFile, "--json", theJsonFile)).ShouldBeTrue();

        theView.Reports.Single().ShouldStartWith("Orders 3 -> 4: 2 of 2 members could keep their documents.");
        theView.Reports.Single().ShouldContain(CompositeKeepReport.NothingIsKept);

        var composite = JsonDocument.Parse(await File.ReadAllTextAsync(theJsonFile, TestContext.Current.CancellationToken))
            .RootElement.GetProperty("composites")[0];
        composite.GetProperty("store").GetString().ShouldBe("marten://main");
        composite.GetProperty("fromVersion").GetInt32().ShouldBe(3);
        composite.GetProperty("members").GetArrayLength().ShouldBe(2);

        await store.DidNotReceive().CompositeKeepReportsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task without_a_lock_file_it_asks_the_databases()
    {
        writeTheLockFile();
        var recorded = theStore().CompositeKeepReports(ProjectionDefinitionLock.ReadFrom(theLockFile).Entries.Select(x => x.Definition));
        var store = theStore();
        store.CompositeKeepReportsAsync("one", Arg.Any<CancellationToken>())
            .Returns(recorded.Select(x => x with { Database = "one" }).ToArray());

        (await executeAsync(store, "definitions", "orders", "--keep-report", "--database", "one")).ShouldBeTrue();
        theView.Reports.Single().ShouldContain("in database one");
    }

    [Fact]
    public async Task no_report_is_a_failure_and_leaves_no_old_report_behind()
    {
        await File.WriteAllTextAsync(theJsonFile, "an earlier report", TestContext.Current.CancellationToken);
        writeTheLockFile();

        (await executeAsync(theStore(), "definitions", "nothing", "--keep-report", "--against", theLockFile, "--json", theJsonFile))
            .ShouldBeFalse();

        theView.Errors.Single().ShouldStartWith("Nothing to report");
        JsonDocument.Parse(await File.ReadAllTextAsync(theJsonFile, TestContext.Current.CancellationToken)).RootElement
            .GetProperty("composites").GetArrayLength().ShouldBe(0);
    }

    [Theory]
    [InlineData("--check", "x.json")]
    [InlineData("--write", "x.json")]
    [InlineData("--accept", "Orders")]
    [InlineData("--tenant", "one")]
    public async Task refuses_what_does_not_go_together(string flag, string value)
    {
        (await executeAsync(theStore(), "definitions", "--keep-report", flag, value)).ShouldBeFalse();
        theView.Errors.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_lock_file_that_is_not_there_and_a_store_that_records_nothing()
    {
        (await executeAsync(theStore(), "definitions", "--keep-report", "--against", theLockFile)).ShouldBeFalse();
        theView.Errors.Single().ShouldContain(theLockFile);
        theView.Errors.Clear();

        var store = theStore();
        store.CompositeKeepReportsAsync(null, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<CompositeKeepReport>>(_ => throw new NotSupportedException("does not track"));
        (await executeAsync(store, "definitions", "--keep-report")).ShouldBeFalse();
        theView.Errors.Single().ShouldBe("does not track");
    }

    private sealed class RecordingView : ICompositeKeepReportView
    {
        public List<string> Reports { get; } = new();
        public List<string> Errors { get; } = new();
        public void WriteReport(string text) => Reports.Add(text);
        public void WriteError(string message) => Errors.Add(message);
    }
}
