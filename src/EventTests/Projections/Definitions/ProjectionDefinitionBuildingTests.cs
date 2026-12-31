using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.ContainerScoped;
using JasperFx.Events.Projections.Definitions;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections.Definitions;

// jasperfx#1575 / marten#6006: a projection's definition is built from types, signatures and the code hashes the
// source generator emitted into this assembly. Nothing reads a method body.
public class ProjectionDefinitionBuildingTests
{
    private const string Ns = "EventTests.Projections.Definitions.";

    [Fact]
    public void a_self_aggregating_projection()
    {
        var definition = ProjectionDefinition.For(DefinitionFixtures.SelfAggregating());

        definition.Name.ShouldBe("orders");
        definition.Version.ShouldBe(1u);

        definition.Components[DefinitionKeys.Kind].ShouldBe("SingleStreamProjection");
        definition.Components[DefinitionKeys.Lifecycle].ShouldBe("Inline");
        definition.Components[DefinitionKeys.Document].ShouldBe(Ns + "DefOrder");
        definition.Components[DefinitionKeys.Identity].ShouldBe("System.Guid");
        definition.Components[DefinitionKeys.IdentityAccess].ShouldBe("SingleStream");
    }

    [Fact]
    public void the_document_members_with_their_types_walked_into_nested_types()
    {
        var members = ProjectionDefinition.For(DefinitionFixtures.SelfAggregating()).Components
            .Where(x => x.Key.StartsWith(DefinitionKeys.DocumentMember))
            .Select(x => $"{x.Key[DefinitionKeys.DocumentMember.Length..]} = {x.Value}")
            .ToArray();

        // In ordinal order of the key, as the definition holds them
        members.ShouldBe([
            "Id = System.Guid",
            $"Lines = System.Collections.Generic.List<{Ns}DefLine>",
            "Lines[].Quantity = int",
            "Lines[].Sku = string",
            "Priority = int?",
            $"ShipTo = {Ns}DefAddress",
            "ShipTo.City = string",
            "ShipTo.Zip = string",
            "Shipped = bool",
            "Tags = string[]",
            "Total = decimal"
        ]);
    }

    [Fact]
    public void the_handled_event_types_with_their_kinds_of_handler()
    {
        var definition = ProjectionDefinition.For(DefinitionFixtures.SelfAggregating());

        definition.Components[DefinitionKeys.Event + Ns + "DefOrderPlaced"].ShouldBe("Create");
        definition.Components[DefinitionKeys.Event + Ns + "DefOrderShipped"].ShouldBe("Apply");
        definition.Components[DefinitionKeys.Event + Ns + "DefOrderCancelled"].ShouldBe("ShouldDelete");
    }

    [Fact]
    public void the_code_of_a_self_aggregating_type_comes_from_the_source_generator()
    {
        var definition = ProjectionDefinition.For(DefinitionFixtures.SelfAggregating());

        definition.Code.ShouldBe(ProjectionCodeVisibility.Visible);
        definition.CodeNotes.ShouldBeEmpty();
        definition.Scheme.ShouldBe(ProjectionCodeHashAttribute.CurrentScheme);

        var code = definition.Components.Keys.Where(DefinitionKeys.IsCode).ToArray();

        code.ShouldContain($"code:{Ns}DefOrder:Apply(DefOrderShipped)");
        code.ShouldContain($"code:{Ns}DefOrder:Create(DefOrderPlaced)");
        code.ShouldContain($"code:{Ns}DefOrder:ShouldDelete(DefOrderCancelled)");
        code.ShouldContain($"code:{Ns}DefOrder:class");

        // The registered projection class is the test suite's own closed SingleStreamProjection<TDoc, TId>
        code.ShouldContain($"code:EventTests.Projections.SingleStreamProjection<{Ns}DefOrder, System.Guid>:class");

        definition.Components[$"code:{Ns}DefOrder:class"].ShouldMatch("^[0-9a-f]{16}$");
    }

    [Fact]
    public void a_projection_class_with_handlers_over_a_plain_document()
    {
        var definition = ProjectionDefinition.For(DefinitionFixtures.Validated(new DefOrderSummaryProjection()));

        definition.Name.ShouldBe("order-summary");
        definition.Version.ShouldBe(3u);
        definition.Code.ShouldBe(ProjectionCodeVisibility.Visible);

        definition.Components[DefinitionKeys.Event + Ns + "DefOrderPlaced"].ShouldBe("Create");
        definition.Components[DefinitionKeys.Event + Ns + "DefOrderShipped"].ShouldBe("Apply");
        definition.Components[DefinitionKeys.Event + Ns + "DefOrderCancelled"].ShouldBe("DeleteEvent");

        definition.Components.Keys.ShouldContain($"code:{Ns}DefOrderSummaryProjection:Create(DefOrderPlaced)");
        definition.Components.Keys.ShouldContain($"code:{Ns}DefOrderSummaryProjection:Apply(DefOrderShipped, DefOrderSummary)");
        definition.Components.Keys.ShouldContain($"code:{Ns}DefOrderSummaryProjection:class");

        // The document declares no handler, and its class can have code that a handler uses
        definition.Components.Keys.ShouldContain($"code:{Ns}DefOrderSummary:class");
    }

    [Fact]
    public void a_multi_stream_projection_records_the_kind_of_each_identity_rule()
    {
        var definition = ProjectionDefinition.For(DefinitionFixtures.Validated(new DefCustomerTotalsProjection()));

        definition.Components[DefinitionKeys.Kind].ShouldBe("MultiStreamProjection");
        definition.Components[DefinitionKeys.Identity].ShouldBe("string");
        definition.Components[DefinitionKeys.IdentityRule + Ns + "DefOrderPlaced"].ShouldBe("Identity");
        definition.Components[DefinitionKeys.IdentityRule + Ns + "DefOrderNoted"].ShouldBe("IdentityFromStream");
        definition.Components[DefinitionKeys.IdentityAccess].ShouldBe("ScanOnly");

        // The delegates are code: they are in the hash of the class, where the constructor is
        definition.Components.Keys.ShouldContain($"code:{Ns}DefCustomerTotalsProjection:class");
    }

    [Fact]
    public void an_event_projection()
    {
        var definition = ProjectionDefinition.For(DefinitionFixtures.Validated(new DefAuditProjection()));

        definition.Components[DefinitionKeys.Kind].ShouldBe("EventProjection");
        definition.Components[DefinitionKeys.Event + Ns + "DefOrderPlaced"].ShouldBe("Project");
        definition.Components[DefinitionKeys.Event + Ns + "DefOrderShipped"].ShouldBe("Project");
        definition.Components.Keys.ShouldContain($"code:{Ns}DefAuditProjection:Project(DefOrderPlaced, FakeOperations)");
        definition.Components.Keys.ShouldContain($"code:{Ns}DefAuditProjection:class");
        definition.Code.ShouldBe(ProjectionCodeVisibility.Visible);
    }

    // marten#6532: resolved from a scope for every page. What it handles, and its code, are the projection's own
    [Fact]
    public void an_event_projection_with_scoped_services()
    {
        using var services = new ServiceCollection().AddScoped<DefAuditProjection>().BuildServiceProvider();
        var wrapper = new ScopedProjectionWrapper<DefAuditProjection, FakeOperations, FakeSession>(services);
        var direct = ProjectionDefinition.For(DefinitionFixtures.Validated(new DefAuditProjection()));

        var definition = ProjectionDefinition.For(wrapper);

        definition.Code.ShouldBe(ProjectionCodeVisibility.Visible);
        definition.Components.ShouldBe(direct.Components, ignoreOrder: true);
    }

    [Fact]
    public void an_explicit_projection_with_scoped_services_still_says_its_code_is_not_visible()
    {
        using var services = new ServiceCollection().AddScoped<DefExplicitProjection>().BuildServiceProvider();
        var wrapper = new ScopedProjectionWrapper<DefExplicitProjection, FakeOperations, FakeSession>(services);

        var definition = ProjectionDefinition.For(wrapper);

        definition.Code.ShouldBe(ProjectionCodeVisibility.NotVisible);
        definition.CodeNotes.Single().ShouldBe(
            $"{Ns}DefExplicitProjection is not an aggregation or event projection the source generator hashes");
    }

    // Whoever keeps something from an earlier version by the hashes has to ask this too
    [Fact]
    public void says_whether_the_projection_reads_its_version()
    {
        ProjectionDefinition.For(DefinitionFixtures.Validated(new DefAuditProjection())).ReadsVersion.ShouldBe(false);
        ProjectionDefinition.For(DefinitionFixtures.Validated(new DefVersionedAuditProjection())).ReadsVersion.ShouldBe(true);

        // No class of its own, so nothing can read it
        ProjectionDefinition.For(DefinitionFixtures.SelfAggregating()).ReadsVersion.ShouldBe(false);

        // It can't be seen
        ProjectionDefinition.For(new ProjectionWrapper<FakeOperations, FakeSession>(new DefExplicitProjection(), ProjectionLifecycle.Async))
            .ReadsVersion.ShouldBe(true);

        var composite = DefinitionFixtures.Composite();
        ProjectionDefinition.For(composite).ReadsVersion.ShouldBe(false);
        composite.StageFor(1).Add(DefinitionFixtures.Validated(new DefVersionedAuditProjection()));
        ProjectionDefinition.For(composite).ReadsVersion.ShouldBe(true);
    }

    [Fact]
    public void whether_it_reads_its_version_is_not_part_of_the_definition()
    {
        var definition = ProjectionDefinition.For(DefinitionFixtures.Validated(new DefVersionedAuditProjection()));

        definition.ToJson().ShouldNotContain("readsVersion", Case.Insensitive);

        var recorded = new ProjectionDefinition(definition.Name, definition.Version, definition.Scheme, definition.Code,
            definition.CodeNotes, definition.Components);
        recorded.ReadsVersion.ShouldBeNull();
        recorded.ShouldBe(definition);
        ProjectionDefinitionComparison.Compare(recorded, definition).Status.ShouldBe(ProjectionDefinitionStatus.Same);
    }

    [Fact]
    public void filters_are_recorded_only_when_they_are_set()
    {
        var plain = ProjectionDefinition.For(DefinitionFixtures.SelfAggregating());
        plain.Components.Keys.ShouldNotContain(DefinitionKeys.IncludeArchived);
        plain.Components.Keys.ShouldNotContain(DefinitionKeys.StreamTypeFilter);

        var projection = DefinitionFixtures.SelfAggregating();
        projection.IncludeArchivedEvents = true;
        projection.FilterIncomingEventsOnStreamType();

        var filtered = ProjectionDefinition.For(projection);
        filtered.Components[DefinitionKeys.IncludeArchived].ShouldBe("true");
        filtered.Components[DefinitionKeys.StreamTypeFilter].ShouldBe(Ns + "DefOrder");
    }

    [Fact]
    public void a_composite_records_its_stages_and_one_definition_per_member()
    {
        var definition = ProjectionDefinition.For(DefinitionFixtures.Composite());

        definition.Name.ShouldBe("reporting");
        definition.Components[DefinitionKeys.Kind].ShouldBe("CompositeProjection");
        definition.Components[DefinitionKeys.CompositeStage + "1"].ShouldBe("order-summary");
        definition.Components[DefinitionKeys.CompositeStage + "2"].ShouldBe("customer-totals");

        definition.Members.Select(x => x.Name).ShouldBe(["customer-totals", "order-summary"]);
        definition.Members.Single(x => x.Name == "order-summary").Components.Keys
            .ShouldContain($"code:{Ns}DefOrderSummaryProjection:class");
    }

    [Fact]
    public void an_explicit_projection_gets_structure_and_a_stated_code_not_visible()
    {
        var wrapper = new ProjectionWrapper<FakeOperations, FakeSession>(new DefExplicitProjection(), ProjectionLifecycle.Async);

        var definition = ProjectionDefinition.For(wrapper);

        definition.Code.ShouldBe(ProjectionCodeVisibility.NotVisible);
        definition.HasCode.ShouldBeFalse();
        definition.Scheme.ShouldBe(0);
        definition.CodeNotes.Single().ShouldContain("is not an aggregation or event projection the source generator hashes");
        definition.Components[DefinitionKeys.Lifecycle].ShouldBe("Async");
    }

    // An explicit projection registered through ProjectionWrapper, such as a store's EF Core projection, can
    // describe itself. The wrapper is what was registered, so the name, version and lifecycle stay its own.
    [Fact]
    public void an_explicit_projection_that_describes_itself_is_asked_through_its_wrapper()
    {
        var wrapper = new ProjectionWrapper<FakeOperations, FakeSession>(new DefDescribedProjection(), ProjectionLifecycle.Inline);

        var definition = ProjectionDefinition.For(wrapper);

        definition.Name.ShouldBe(wrapper.Name);
        definition.Components[DefinitionKeys.Lifecycle].ShouldBe("Inline");
        definition.Components["table"].ShouldBe("order_rows");
        definition.Components[DefinitionKeys.Event + Ns + "DefOrderPlaced"].ShouldBe("handled");

        // It is a class, written in C#, with nothing the generator hashes, and it says so itself
        definition.Code.ShouldBe(ProjectionCodeVisibility.NotVisible);
        definition.CodeNotes.Single().ShouldBe("DefDescribedProjection maps events to rows in code the generator does not hash");
    }

    [Fact]
    public void handlers_the_source_generator_did_not_see_are_stated()
    {
        var builder = new ProjectionDefinitionBuilder("unseen", 1);
        builder.CodeOfAggregate(typeof(DefUnseenAggregate));

        var definition = builder.Build();

        definition.Code.ShouldBe(ProjectionCodeVisibility.NotVisible);
        definition.CodeNotes.Single().ShouldContain($"the handlers on {Ns}DefUnseenAggregate were not seen by the source generator");
    }

    [Fact]
    public void a_projection_class_the_source_generator_did_not_see_makes_the_code_partly_visible()
    {
        var builder = new ProjectionDefinitionBuilder("partial", 1);
        builder.CodeOfAggregate(typeof(DefOrder));
        builder.CodeOfProjection(typeof(DefUnseenProjectionClass));

        var definition = builder.Build();

        definition.Code.ShouldBe(ProjectionCodeVisibility.Partial);
        definition.HasCode.ShouldBeTrue();
        definition.CodeNotes.Single().ShouldContain($"{Ns}DefUnseenProjectionClass was not seen by the source generator");
    }

    [Fact]
    public void a_document_without_handlers_is_not_a_gap()
    {
        var builder = new ProjectionDefinitionBuilder("plain", 1);
        builder.CodeOfAggregate(typeof(DefOrderSummary));

        builder.Build().Code.ShouldBe(ProjectionCodeVisibility.Visible);
    }

    [Fact]
    public void the_framework_base_classes_are_not_part_of_the_code()
    {
        var definition = ProjectionDefinition.For(DefinitionFixtures.Validated(new DefCustomerTotalsProjection()));

        definition.Components.Keys.Where(DefinitionKeys.IsCode).ShouldAllBe(x => !x.Contains("JasperFx.Events."));
        ProjectionDefinition.IsFrameworkAssembly(typeof(IEvent).Assembly).ShouldBeTrue();
        ProjectionDefinition.IsFrameworkAssembly(GetType().Assembly).ShouldBeFalse();
    }

    [Fact]
    public void building_a_definition_twice_gives_equal_definitions()
    {
        var one = ProjectionDefinition.For(DefinitionFixtures.Validated(new DefCustomerTotalsProjection()));
        var two = ProjectionDefinition.For(DefinitionFixtures.Validated(new DefCustomerTotalsProjection()));

        two.ShouldBe(one);
        two.GetHashCode().ShouldBe(one.GetHashCode());
        two.ToJson().ShouldBe(one.ToJson());
    }

    [Fact]
    public void subscriptions_and_live_aggregations_have_no_definition()
    {
        var subscription = Substitute.For<ISubscriptionSource>();
        subscription.Type.Returns(JasperFx.Events.Descriptors.SubscriptionType.Subscription);
        subscription.Lifecycle.Returns(ProjectionLifecycle.Async);

        ProjectionDefinition.HasDefinition(subscription).ShouldBeFalse();
        ProjectionDefinition.HasDefinition(DefinitionFixtures.SelfAggregating(ProjectionLifecycle.Live)).ShouldBeFalse();
        ProjectionDefinition.HasDefinition(DefinitionFixtures.SelfAggregating(ProjectionLifecycle.Async)).ShouldBeTrue();

        ProjectionDefinition.ForAll([
            DefinitionFixtures.SelfAggregating(ProjectionLifecycle.Live),
            DefinitionFixtures.Validated(new DefOrderSummaryProjection()),
            DefinitionFixtures.Validated(new DefCustomerTotalsProjection())
        ]).Select(x => x.Name).ShouldBe(["customer-totals", "order-summary"]);
    }

    [Fact]
    public void a_projection_graph_lists_every_registered_projection_inline_and_async()
    {
        var graph = new DefinitionGraph();
        graph.All.Add(DefinitionFixtures.SelfAggregating(ProjectionLifecycle.Inline));
        graph.All.Add(DefinitionFixtures.Validated(new DefCustomerTotalsProjection()));
        graph.All.Add(DefinitionFixtures.SelfAggregating(ProjectionLifecycle.Live));

        graph.ProjectionDefinitions().Select(x => $"{x.Name} {x.Components[DefinitionKeys.Lifecycle]}")
            .ShouldBe(["customer-totals Async", "orders Inline"]);
    }

    private sealed class DefinitionGraph : ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession>
    {
        public DefinitionGraph() : base(Substitute.For<IEventRegistry>(), "tests")
        {
        }

        protected override void onAddProjection(object projection)
        {
        }
    }

    [Theory]
    [InlineData(typeof(string), "string")]
    [InlineData(typeof(int?), "int?")]
    [InlineData(typeof(Guid[]), "System.Guid[]")]
    [InlineData(typeof(Dictionary<string, List<int>>), "System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<int>>")]
    [InlineData(typeof(Outer.Inner), "EventTests.Projections.Definitions.Outer.Inner")]
    [InlineData(typeof(Outer.Generic<int>.Leaf<string>), "EventTests.Projections.Definitions.Outer.Generic<int>.Leaf<string>")]
    public void type_names(Type type, string expected)
    {
        DefinitionTypeNames.For(type).ShouldBe(expected);
    }

    [Fact]
    public void a_file_scoped_type_is_named_without_the_prefix_of_its_file()
    {
        DefinitionTypeNames.For(typeof(FileScoped)).ShouldBe(Ns + "FileScoped");
        typeof(FileScoped).Name.ShouldNotBe("FileScoped");
    }
}

public class Outer
{
    public class Inner;

    public class Generic<T>
    {
        public class Leaf<TLeaf>;
    }
}

file class FileScoped;
