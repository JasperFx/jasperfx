using JasperFx.Documents;
using JasperFx.Events;
using JasperFx.Events.CommandLine;
using JasperFx.Linq;
using Shouldly;

namespace JasperFx.DynamicLinq.Tests;

/// <summary>
/// jasperfx#1417: System.Linq.Dynamic.Core added 179 ILC warnings and IL3000 to every Native AOT image, because the core
/// JasperFx package carried it. Only the JasperFx.DynamicLinq engine references it now; the API every store calls stays
/// in the core packages and reaches the engine through <see cref="IDynamicQueryEngine" />.
/// </summary>
public class packaging_tests
{
    private const string DynamicLinqCore = "System.Linq.Dynamic.Core";

    [Fact]
    public void the_core_jasperfx_assembly_does_not_reference_dynamic_linq()
    {
        typeof(DocumentQueryCriteria).Assembly.GetReferencedAssemblies()
            .Select(x => x.Name)
            .ShouldNotContain(DynamicLinqCore);
    }

    [Fact]
    public void the_jasperfx_events_assembly_does_not_reference_dynamic_linq()
    {
        typeof(IEvent).Assembly.GetReferencedAssemblies()
            .Select(x => x.Name)
            .ShouldNotContain(DynamicLinqCore);
    }

    [Fact]
    public void the_engine_is_the_only_thing_in_the_package()
    {
        typeof(DynamicLinqQueryEngine).Assembly.GetName().Name.ShouldBe(DynamicQuery.EnginePackage);
        typeof(DynamicLinqQueryEngine).Assembly.GetReferencedAssemblies().Select(x => x.Name).ShouldContain(DynamicLinqCore);
    }

    [Fact]
    public void the_api_the_stores_call_stays_in_the_core_packages()
    {
        var core = typeof(DocumentQueryCriteria).Assembly;

        typeof(DynamicQuery).Assembly.ShouldBe(core);
        typeof(IDynamicQueryEngine).Assembly.ShouldBe(core);
        typeof(DynamicQueryText).Assembly.ShouldBe(core);
        typeof(DynamicQueryPolicy).Assembly.ShouldBe(core);
        typeof(DynamicQueryShapeRules).Assembly.ShouldBe(core);
        typeof(DynamicQueryException).Assembly.ShouldBe(core);

        typeof(StreamQueryCommand).Assembly.ShouldBe(typeof(IEvent).Assembly);
    }
}
