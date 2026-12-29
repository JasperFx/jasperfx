using JasperFx.Events;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using JasperFx.Events.TestSupport;
using Shouldly;

namespace InMemoryEventStoreTests;

/// <summary>
/// jasperfx#1575: a real event store answers <see cref="IEventStore.ProjectionDefinitions" /> from its
/// projection graph, inline projections included, and the lock file check runs over it.
/// </summary>
public class projection_definitions_of_a_store : IDisposable
{
    private readonly InMemoryDocumentStore theStore = new();
    private readonly string theDirectory = Path.Combine(Path.GetTempPath(), "jfx-inmemory-lock-" + Guid.NewGuid().ToString("N"));

    public projection_definitions_of_a_store()
    {
        Directory.CreateDirectory(theDirectory);

        theStore.Projections.Snapshot<DefinedTally>(SnapshotLifecycle.Inline);
        theStore.Projections.Add(new SingleStreamProjection<DefinedLedger, Guid> { Name = "ledger" },
            ProjectionLifecycle.Async);
        theStore.Projections.AssertValidity(theStore);
    }

    public void Dispose()
    {
        Directory.Delete(theDirectory, true);
    }

    [Fact]
    public void the_store_lists_its_inline_and_its_async_projections()
    {
        var definitions = ((IEventStore)theStore).ProjectionDefinitions();

        definitions.Select(x => $"{x.Name} {x.Components[DefinitionKeys.Lifecycle]}")
            .ShouldBe(["DefinedTally Inline", "ledger Async"]);

        var tally = definitions[0];
        tally.Code.ShouldBe(ProjectionCodeVisibility.Visible);
        tally.Components.Keys.ShouldContain("code:InMemoryEventStoreTests.DefinedTally:Apply(DefinedCounted)");
        tally.Components["event:InMemoryEventStoreTests.DefinedCounted"].ShouldBe("Apply");
    }

    [Fact]
    public void the_lock_file_check_runs_over_the_store()
    {
        var path = Path.Combine(theDirectory, ProjectionDefinitionLock.DefaultFileName);
        ProjectionDefinitionLock.For(theStore).WriteTo(path);

        theStore.AssertProjectionDefinitionsMatch(path).HasDifferences.ShouldBeFalse();

        // Another build of the application, with one more member on a document
        var changed = ProjectionDefinitionLock.Parse(File.ReadAllText(path).Replace(
            "\"document.member:Count\": \"int\",", "\"document.member:Count\": \"long\","));

        var check = ProjectionDefinitionLock.For(theStore).CheckAgainst(changed);
        check.WorstAnswer.ShouldBe(ProjectionChangeAnswer.NewVersion);
        check.Differences.Count().ShouldBe(2);
    }
}

public record DefinedCounted;

public class DefinedTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(DefinedCounted e) => Count++;
}

public class DefinedLedger
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(DefinedCounted e) => Count++;
}
