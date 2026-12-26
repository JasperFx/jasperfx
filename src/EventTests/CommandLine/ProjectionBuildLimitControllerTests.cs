using JasperFx.Events;
using JasperFx.Events.CommandLine;
using JasperFx.Events.Daemon;
using NSubstitute;
using Shouldly;

namespace EventTests.CommandLine;

/// <summary>marten#6420: <c>projections limits</c></summary>
public class ProjectionBuildLimitControllerTests : IProjectionRolloutView
{
    private readonly List<string> _errors = [];
    private readonly List<string> _messages = [];
    private readonly IProjectionBuildSlotStorage _slots = Substitute.For<IProjectionBuildSlotStorage>();
    private readonly IEventStore _store = Substitute.For<IEventStore>();

    public ProjectionBuildLimitControllerTests()
    {
        _store.Subject.Returns(new Uri("marten://main"));
        _store.ProjectionBuildSlots.Returns(_slots);
        _slots.FetchLimitsAsync(Arg.Any<CancellationToken>()).Returns(new ProjectionBuildLimits(null, 8));
    }

    void IProjectionRolloutView.WriteRollouts(IReadOnlyList<ProjectionRolloutRow> rows) => throw new NotSupportedException();
    void IProjectionRolloutView.WriteReport(ProjectionRolloutReport report) => throw new NotSupportedException();
    void IProjectionRolloutView.WriteMessage(string message) => _messages.Add(message);
    void IProjectionRolloutView.WriteError(string message) => _errors.Add(message);

    private Task<bool> run(ProjectionInput input) =>
        new ProjectionBuildLimitController([_store], this).ExecuteAsync(input, TestContext.Current.CancellationToken);

    private Task nothingWasSet() =>
        _slots.DidNotReceiveWithAnyArgs().SetLimitsAsync(null!, TestContext.Current.CancellationToken);

    [Fact]
    public async Task shows_the_limits()
    {
        (await run(new ProjectionInput())).ShouldBeTrue();

        _messages.ShouldBe(["marten://main/: per database as configured in the application, per database server 8."]);
        await nothingWasSet();
    }

    [Fact]
    public async Task changes_one_and_keeps_the_other()
    {
        (await run(new ProjectionInput { PerDatabaseFlag = 0 })).ShouldBeTrue();

        await _slots.Received().SetLimitsAsync(new ProjectionBuildLimits(0, 8), Arg.Any<CancellationToken>());
        _messages.ShouldBe(["marten://main/: per database no limit, per database server 8."]);
    }

    [Fact]
    public async Task goes_back_to_the_configuration()
    {
        (await run(new ProjectionInput { ResetFlag = true })).ShouldBeTrue();

        await _slots.Received().SetLimitsAsync(new ProjectionBuildLimits(null, null), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(-1, false, null, null)]
    [InlineData(1, true, null, null)]
    [InlineData(1, false, "one", null)]
    [InlineData(1, false, null, "Trips")]
    public async Task refuses_what_makes_no_sense(int perServer, bool reset, string? database, string? projection)
    {
        (await run(new ProjectionInput
        {
            PerServerFlag = perServer, ResetFlag = reset, DatabaseFlag = database, ProjectionFlag = projection
        })).ShouldBeFalse();

        _errors.ShouldHaveSingleItem();
        await nothingWasSet();
    }
}
