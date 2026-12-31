using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.CommandLine;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;

namespace EventTests.CommandLine;

/// <summary>jasperfx#1571: <c>projections slice-index</c>.</summary>
public class SliceIndexControllerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly IProjectionDaemon theDaemon = Substitute.For<IProjectionDaemon>();
    private readonly RecordingView theView = new();
    private readonly SliceIndexController theController;

    public SliceIndexControllerTests()
    {
        var subject = new Uri("marten://main");
        var usage = new EventStoreUsage
        {
            SubjectUri = subject,
            Database = new DatabaseUsage
            {
                Cardinality = DatabaseCardinality.Single,
                MainDatabase = new DatabaseDescriptor { Identifier = "main" }
            }
        };

        usage.Subscriptions.Add(new SubscriptionDescriptor(SubscriptionType.MultiStreamProjection)
            { Name = "Trip", Lifecycle = ProjectionLifecycle.Async });
        usage.Subscriptions.Add(new SubscriptionDescriptor(SubscriptionType.Subscription)
            { Name = "Mailer", Lifecycle = ProjectionLifecycle.Async });

        var store = Substitute.For<IEventStore>();
        store.Subject.Returns(subject);
        store.TryCreateUsage(Arg.Any<CancellationToken>()).Returns(usage);
        store.BuildProjectionDaemonAsync("main").ReturnsForAnyArgs(new ValueTask<IProjectionDaemon>(theDaemon));

        indexIs(SliceIndexState.Partial, 40);
        theController = new SliceIndexController([store], theView);
    }

    private void indexIs(SliceIndexState state, long? startsAfter = null)
        => theDaemon.ReadSliceIndexStatusAsync("Trip", null, Arg.Any<CancellationToken>()).Returns(
            Task.FromResult<IReadOnlyList<SliceIndexStatus>>(
                [new SliceIndexStatus(new ShardName("Trip"), state, startsAfter, SliceIndexRetention.Full)]));

    [Fact]
    public async Task showing_changes_nothing()
    {
        (await theController.ExecuteAsync(new ProjectionInput(), Token)).ShouldBeTrue();

        var row = theView.Rows.ShouldHaveSingleItem();
        (row.Database, row.Status.Shard.Name, row.Status.StartsAfter).ShouldBe(("main", "Trip", 40L));
        SliceIndexController.Describe(row.Status).ShouldContain("--fill");
        await theDaemon.DidNotReceiveWithAnyArgs().FillSliceIndexAsync(default!, default, default);
    }

    [Fact]
    public async Task filling_needs_a_projection()
    {
        (await theController.ExecuteAsync(new ProjectionInput { FillFlag = true }, Token)).ShouldBeFalse();

        theView.Errors.ShouldHaveSingleItem().ShouldContain("slice-index Trip --fill");
        await theDaemon.DidNotReceiveWithAnyArgs().FillSliceIndexAsync(default!, default, default);
    }

    [Fact]
    public async Task filling_says_how_much_and_what_the_index_is_now()
    {
        theDaemon.FillSliceIndexAsync("Trip", null, Arg.Any<CancellationToken>()).Returns(12L);
        indexIs(SliceIndexState.Complete);

        (await theController.ExecuteAsync(new ProjectionInput { ProjectionFlag = "Trip", FillFlag = true }, Token))
            .ShouldBeTrue();

        theView.Messages.ShouldHaveSingleItem().ShouldContain("12 old events");
        theView.Rows.ShouldHaveSingleItem().Status.State.ShouldBe(SliceIndexState.Complete);
    }

    [Fact]
    public async Task a_refusal_fails_the_command_and_says_why()
    {
        theDaemon.FillSliceIndexAsync("Trip", null, Arg.Any<CancellationToken>())
            .ThrowsAsync(new SliceIndexFillRefusedException("Trip", "the projection has a custom grouping."));

        (await theController.ExecuteAsync(new ProjectionInput { ProjectionFlag = "Trip", FillFlag = true }, Token))
            .ShouldBeFalse();

        theView.Errors.ShouldHaveSingleItem().ShouldContain("custom grouping");
    }

    [Theory]
    [InlineData(null, false, "hasn't run with it yet")]
    [InlineData(3u, true, "takes the index of version 3 along")]
    [InlineData(3u, false, "CarryOverFromPreviousVersion()")]
    public void a_new_version_says_what_it_could_take_along(uint? previous, bool carriesOver, string expected)
        => SliceIndexController.Describe(new SliceIndexStatus(new ShardName("Trip"), SliceIndexState.NotStarted, null,
            SliceIndexRetention.Full) { PreviousVersion = previous, CarriesOver = carriesOver }).ShouldContain(expected);

    private class RecordingView : ISliceIndexView
    {
        public List<SliceIndexRow> Rows { get; } = [];
        public List<string> Messages { get; } = [];
        public List<string> Errors { get; } = [];

        public void WriteIndexes(IReadOnlyList<SliceIndexRow> rows) => Rows.AddRange(rows);
        public void WriteMessage(string message) => Messages.Add(message);
        public void WriteError(string message) => Errors.Add(message);
    }
}
