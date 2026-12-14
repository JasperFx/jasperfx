using JasperFx.Events.CommandLine;
using JasperFx.Linq;
using Shouldly;

namespace EventTests.CommandLine;

/// <summary>
/// jasperfx#1417: stream-query stays in JasperFx.Events, and its --where / --order-by go through the dynamic query
/// engine JasperFx finds at runtime. EventTests does not deploy the JasperFx.DynamicLinq package, so the flags are
/// refused up front by name, while the rest of the command is unaffected.
/// </summary>
public class stream_query_without_a_dynamic_query_engine
{
    [Fact]
    public void where_is_refused_and_names_the_package()
    {
        DynamicQuery.IsAvailable.ShouldBeFalse();

        new StreamQueryInput { WhereFlag = "Version > 10" }.Validate()
            .ShouldBe($"--where and --order-by are not available: {DynamicQuery.UnavailableReason}");
    }

    [Fact]
    public void order_by_is_refused()
    {
        new StreamQueryInput { OrderByFlag = "Version desc" }.Validate().ShouldNotBeNull().ShouldContain(DynamicQuery.EnginePackage);
    }

    [Fact]
    public void the_other_filters_need_no_engine()
    {
        new StreamQueryInput { MinVersionFlag = 3, ArchivedFlag = false }.Validate().ShouldBeNull();
    }
}
