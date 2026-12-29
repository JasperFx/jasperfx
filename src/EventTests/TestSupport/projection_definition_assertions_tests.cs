using EventTests.Projections.Definitions;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using JasperFx.Events.Subscriptions;
using JasperFx.Events.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;

namespace EventTests.TestSupport;

// jasperfx#1575: the check of `projections fingerprint --check`, from a unit test
public class projection_definition_assertions_tests : IDisposable
{
    private readonly string theDirectory = Path.Combine(Path.GetTempPath(), "jfx-lock-test-" + Guid.NewGuid().ToString("N"));
    private readonly string theLockFile;
    private readonly DefOrderSummaryProjection theProjection = DefinitionFixtures.Validated(new DefOrderSummaryProjection());
    private readonly IEventStore theStore = Substitute.For<IEventStore>();

    public projection_definition_assertions_tests()
    {
        Directory.CreateDirectory(theDirectory);
        theLockFile = Path.Combine(theDirectory, ProjectionDefinitionLock.DefaultFileName);

        theStore.Subject.Returns(new Uri("marten://main"));
        theStore.ProjectionDefinitions().Returns(_ => ProjectionDefinition.ForAll([(ISubscriptionSource)theProjection]));

        Environment.SetEnvironmentVariable(ProjectionDefinitionAssertions.UpdateEnvironmentVariable, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ProjectionDefinitionAssertions.UpdateEnvironmentVariable, null);
        Directory.Delete(theDirectory, true);
    }

    private void writeTheLockFile()
    {
        Environment.SetEnvironmentVariable(ProjectionDefinitionAssertions.UpdateEnvironmentVariable, "true");
        try
        {
            theStore.AssertProjectionDefinitionsMatch(theLockFile).HasDifferences.ShouldBeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable(ProjectionDefinitionAssertions.UpdateEnvironmentVariable, null);
        }
    }

    [Fact]
    public void without_a_lock_file_the_test_fails_and_says_how_to_write_one()
    {
        var ex = Should.Throw<ProjectionDefinitionMismatchException>(() => theStore.AssertProjectionDefinitionsMatch(theLockFile));

        ex.Message.ShouldContain("There is no projection lock file at");
        ex.Message.ShouldContain("JASPERFX_UPDATE_PROJECTION_LOCK=true");
        ex.Check.ShouldBeNull();
    }

    [Fact]
    public void the_environment_variable_writes_the_lock_file_and_the_check_then_passes()
    {
        writeTheLockFile();

        File.Exists(theLockFile).ShouldBeTrue();

        var check = theStore.AssertProjectionDefinitionsMatch(theLockFile);
        check.HasDifferences.ShouldBeFalse();
        check.Results.Single().Comparison.Name.ShouldBe("order-summary");
    }

    [Fact]
    public void a_changed_projection_fails_the_test_with_the_report()
    {
        writeTheLockFile();

        theProjection.IncludeArchivedEvents = true;

        var ex = Should.Throw<ProjectionDefinitionMismatchException>(() => theStore.AssertProjectionDefinitionsMatch(theLockFile));

        ex.Check!.WorstAnswer.ShouldBe(ProjectionChangeAnswer.Refold);
        ex.Message.ShouldContain("order-summary (version 3): Re-fold");
        ex.Message.ShouldContain("added    filter.includeArchived = true");
        ex.Message.ShouldContain(ProjectionDefinitionComparison.BlindSpots);
        ex.Message.ShouldContain($"Lock file: {theLockFile}");
        ex.Message.ShouldContain("JASPERFX_UPDATE_PROJECTION_LOCK=true");
    }

    [Fact]
    public void what_fails_can_be_relaxed()
    {
        writeTheLockFile();

        theProjection.Lifecycle = ProjectionLifecycle.Inline;

        Should.Throw<ProjectionDefinitionMismatchException>(() => theStore.AssertProjectionDefinitionsMatch(theLockFile));

        theStore.AssertProjectionDefinitionsMatch(theLockFile, ProjectionCheckFailOn.Refold).HasDifferences.ShouldBeTrue();
    }

    [Fact]
    public void a_relative_path_is_read_from_the_directory_of_the_calling_source_file()
    {
        writeTheLockFile();

        // The compiler supplies the caller's file. Here it is spelled out, to point at the temporary directory.
        theStore.AssertProjectionDefinitionsMatch(callerFilePath: Path.Combine(theDirectory, "OrderTests.cs"))
            .HasDifferences.ShouldBeFalse();

        Should.Throw<ProjectionDefinitionMismatchException>(() =>
            theStore.AssertProjectionDefinitionsMatch("other.lock.json", callerFilePath: Path.Combine(theDirectory, "OrderTests.cs")));
    }

    [Fact]
    public void every_event_store_of_a_host_is_checked()
    {
        writeTheLockFile();

        var services = new ServiceCollection().AddSingleton(theStore).BuildServiceProvider();

        services.AssertProjectionDefinitionsMatch(theLockFile).Results.Count.ShouldBe(1);
    }
}
