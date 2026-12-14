using JasperFx.Documents;
using JasperFx.Linq;
using Shouldly;

namespace JasperFx.DynamicLinq.Tests;

// The engine registry is process-wide, so the test that clears it runs on its own, after every parallel collection.
[CollectionDefinition(nameof(EngineRegistryCollection), DisableParallelization = true)]
public class EngineRegistryCollection;

/// <summary>
/// jasperfx#1417: with the package deployed, <see cref="DynamicQuery" /> finds the engine by the package's name on
/// first use, so a store, or the application, needs no reference to it and no registration call.
/// </summary>
[Collection(nameof(EngineRegistryCollection))]
public class engine_registration_tests
{
    public class Widget
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Weight { get; set; }
    }

    private static readonly Widget[] Widgets =
    [
        new() { Id = Guid.NewGuid(), Name = "a", Weight = 1 },
        new() { Id = Guid.NewGuid(), Name = "b", Weight = 5 },
        new() { Id = Guid.NewGuid(), Name = "c", Weight = 9 }
    ];

    [Fact]
    public void the_engine_is_found_by_name_from_a_cold_start()
    {
        DynamicQuery.ResetEngine();

        DynamicQuery.IsAvailable.ShouldBeTrue();
        DocumentQueryCriteria.IsAvailable.ShouldBeTrue();
        DynamicQuery.Engine.ShouldBeOfType<DynamicLinqQueryEngine>();
    }

    [Fact]
    public void dynamic_query_applies_text_through_the_found_engine()
    {
        DynamicQuery.ResetEngine();

        DynamicQuery.Apply(Widgets.AsQueryable(), new DynamicQueryText("Weight > @0", "Weight desc", [2]))
            .Select(x => x.Name)
            .ToArray()
            .ShouldBe(["c", "b"]);
    }

    [Fact]
    public void document_criteria_apply_through_the_found_engine()
    {
        DynamicQuery.ResetEngine();

        new DocumentQueryOptions(1, 10) { Where = "Name = @0", Arguments = ["b"] }
            .ApplyCriteriaTo(Widgets.AsQueryable(), tieBreaker: "Id")
            .Single().Weight.ShouldBe(5);
    }

    [Fact]
    public void a_registered_engine_replaces_the_one_found()
    {
        var replacement = new CountingEngine();
        try
        {
            DynamicQuery.RegisterEngine(replacement);

            DynamicQuery.Engine.ShouldBeSameAs(replacement);
            DynamicQuery.Apply(Widgets.AsQueryable(), new DynamicQueryText("Weight > 2")).Count().ShouldBe(3);
            replacement.Calls.ShouldBe(1);
        }
        finally
        {
            DynamicQuery.ResetEngine();
        }
    }

    private sealed class CountingEngine : IDynamicQueryEngine
    {
        public int Calls { get; private set; }

        public IQueryable<T> Apply<T>(IQueryable<T> source, DynamicQueryText query, DynamicQueryPolicy policy)
        {
            Calls++;
            return source;
        }

        public IQueryable Apply(IQueryable source, DynamicQueryText query, DynamicQueryPolicy policy)
        {
            Calls++;
            return source;
        }

        public void Validate(Type elementType, DynamicQueryText query, DynamicQueryPolicy policy) => Calls++;
    }
}
