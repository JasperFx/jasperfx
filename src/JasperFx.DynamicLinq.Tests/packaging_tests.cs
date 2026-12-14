using JasperFx.Documents;
using JasperFx.Events;
using JasperFx.Events.CommandLine;
using JasperFx.Linq;
using Shouldly;

namespace JasperFx.DynamicLinq.Tests;

/// <summary>
/// jasperfx#1417: System.Linq.Dynamic.Core added 179 ILC warnings and IL3000 to every Native AOT image, because the core
/// JasperFx package carried it. It lives in JasperFx.DynamicLinq now, and neither core package may reference it again.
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
    public void dynamic_query_and_the_stream_query_command_live_in_jasperfx_dynamic_linq()
    {
        typeof(DynamicQuery).Assembly.GetName().Name.ShouldBe("JasperFx.DynamicLinq");
        typeof(DynamicDocumentQueryCriteria).Assembly.GetName().Name.ShouldBe("JasperFx.DynamicLinq");
        typeof(StreamQueryCommand).Assembly.GetName().Name.ShouldBe("JasperFx.DynamicLinq");
        typeof(StreamQueryInput).Assembly.GetName().Name.ShouldBe("JasperFx.DynamicLinq");

        // Namespaces are unchanged, so consumers add the package and change no code.
        typeof(DynamicQuery).Namespace.ShouldBe("JasperFx.Linq");
        typeof(DynamicDocumentQueryCriteria).Namespace.ShouldBe("JasperFx.Documents");
        typeof(StreamQueryCommand).Namespace.ShouldBe("JasperFx.Events.CommandLine");
    }

    [Fact]
    public void the_contract_types_stay_in_the_core_package()
    {
        var core = typeof(DocumentQueryCriteria).Assembly;

        typeof(DynamicQueryText).Assembly.ShouldBe(core);
        typeof(DynamicQueryPolicy).Assembly.ShouldBe(core);
        typeof(DynamicQueryShapeRules).Assembly.ShouldBe(core);
        typeof(DynamicQueryException).Assembly.ShouldBe(core);
    }
}
