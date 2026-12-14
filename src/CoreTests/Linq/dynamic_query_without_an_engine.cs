using JasperFx.Documents;
using JasperFx.Linq;
using Shouldly;

namespace CoreTests.Linq;

// The engine registry is process-wide, so these run on their own, after every parallel collection.
[CollectionDefinition(nameof(DynamicQueryEngineCollection), DisableParallelization = true)]
public class DynamicQueryEngineCollection;

/// <summary>
/// jasperfx#1417: core JasperFx ships no dynamic query engine. CoreTests does not deploy the JasperFx.DynamicLinq
/// package, which is the situation of every store and every application that has not asked for text criteria:
/// criteria report as unavailable and are refused, nothing throws on the way there, and a registered engine is used.
/// </summary>
[Collection(nameof(DynamicQueryEngineCollection))]
public class dynamic_query_without_an_engine
{
    public class Widget
    {
        public string Name { get; set; } = string.Empty;
    }

    private static readonly IQueryable<Widget> Widgets = new[] { new Widget { Name = "a" } }.AsQueryable();

    [Fact]
    public void there_is_no_engine_and_criteria_are_unavailable()
    {
        DynamicQuery.ResetEngine();

        // The by-name lookup finds no package: an answer, never an exception
        Should.NotThrow(() => DynamicQuery.IsAvailable).ShouldBeFalse();
        DynamicQuery.Engine.ShouldBeNull();
        DocumentQueryCriteria.IsAvailable.ShouldBeFalse();
        DynamicQuery.UnavailableReason.ShouldContain(DynamicQuery.EnginePackage);
    }

    [Fact]
    public void apply_and_validate_refuse_naming_the_package()
    {
        DynamicQuery.ResetEngine();

        Should.Throw<NotSupportedException>(() => DynamicQuery.Apply(Widgets, new DynamicQueryText("Name = \"a\"")))
            .Message.ShouldContain(DynamicQuery.EnginePackage);
        Should.Throw<NotSupportedException>(() => DynamicQuery.Apply((IQueryable)Widgets, new DynamicQueryText("Name = \"a\"")))
            .Message.ShouldContain(DynamicQuery.EnginePackage);
        Should.Throw<NotSupportedException>(() => DynamicQuery.Validate(typeof(Widget), new DynamicQueryText(null, "Name")))
            .Message.ShouldContain(DynamicQuery.EnginePackage);
    }

    [Fact]
    public void an_empty_query_needs_no_engine()
    {
        DynamicQuery.ResetEngine();

        DynamicQuery.Apply(Widgets, new DynamicQueryText(null)).ShouldBeSameAs(Widgets);
        Should.NotThrow(() => DynamicQuery.Validate(typeof(Widget), new DynamicQueryText(null)));
        new DocumentQueryOptions(1, 10).ApplyCriteriaTo(Widgets).ShouldBeSameAs(Widgets);
    }

    [Fact]
    public void document_criteria_are_refused_as_not_supported()
    {
        DynamicQuery.ResetEngine();

        var where = Should.Throw<DocumentCriteriaNotSupportedException>(
            () => new DocumentQueryOptions(1, 10) { Where = "Name = @0", Arguments = ["a"] }.ApplyCriteriaTo(Widgets));
        where.Criterion.ShouldBe(nameof(DocumentQueryOptions.Where));
        where.Message.ShouldContain(DynamicQuery.EnginePackage);

        Should.Throw<DocumentCriteriaNotSupportedException>(
                () => new DocumentQueryOptions(1, 10) { OrderBy = "Name" }.ApplyCriteriaTo(Widgets))
            .Criterion.ShouldBe(nameof(DocumentQueryOptions.OrderBy));
    }

    [Fact]
    public void a_registered_engine_is_used()
    {
        var engine = new PassThroughEngine();
        try
        {
            DynamicQuery.RegisterEngine(engine);

            DynamicQuery.IsAvailable.ShouldBeTrue();
            DocumentQueryCriteria.IsAvailable.ShouldBeTrue();
            new DocumentQueryOptions(1, 10) { Where = "Name = @0", Arguments = ["a"] }.ApplyCriteriaTo(Widgets)
                .ShouldBeSameAs(Widgets);
            engine.LastQuery!.Where.ShouldBe("Name = @0");
        }
        finally
        {
            DynamicQuery.ResetEngine();
        }
    }

    private sealed class PassThroughEngine : IDynamicQueryEngine
    {
        public DynamicQueryText? LastQuery { get; private set; }

        public IQueryable<T> Apply<T>(IQueryable<T> source, DynamicQueryText query, DynamicQueryPolicy policy)
        {
            LastQuery = query;
            return source;
        }

        public IQueryable Apply(IQueryable source, DynamicQueryText query, DynamicQueryPolicy policy)
        {
            LastQuery = query;
            return source;
        }

        public void Validate(Type elementType, DynamicQueryText query, DynamicQueryPolicy policy) => LastQuery = query;
    }
}
