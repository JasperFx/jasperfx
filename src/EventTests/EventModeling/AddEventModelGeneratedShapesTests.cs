using System.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace EventTests.EventModeling;

/// <summary>
/// jasperfx#1365 — a definition registered one at a time gets the shapes the source generator wrote for it into its
/// assembly's manifest, as one registered through <c>AddDiscoveredEventModels</c> does. The generator-backed cases,
/// against a really generated manifest, are in JasperFx.SourceGenerator.Tests' AddEventModelShapesTests.
/// </summary>
public class AddEventModelGeneratedShapesTests
{
    [Fact]
    public async Task the_manifest_shapes_for_the_definition_are_attached()
    {
        var source = EventModelDefinitionSource.For<ShapedModel>()
            .WithGeneratedShapes(typeof(ShapedModel), new ManifestAssembly(typeof(ShapesManifest)));

        var descriptor = (await source.TryCreateAsync(new ServiceCollection().BuildServiceProvider(),
            TestContext.Current.CancellationToken))!;

        var shape = descriptor.Shapes.ShouldHaveSingleItem();
        shape.Type.Name.ShouldBe(nameof(PlaceOrder));
        shape.Find("Sku").ShouldNotBeNull();
        shape.Provenance.ShouldBe(EventModelProvenance.Derived);
    }

    [Fact]
    public async Task another_definitions_shapes_are_not()
    {
        var source = EventModelDefinitionSource.For<UnshapedModel>()
            .WithGeneratedShapes(typeof(UnshapedModel), new ManifestAssembly(typeof(ShapesManifest)));

        var descriptor = (await source.TryCreateAsync(new ServiceCollection().BuildServiceProvider(),
            TestContext.Current.CancellationToken))!;

        descriptor.Shapes.ShouldBeEmpty();
    }

    [Fact]
    public async Task an_assembly_without_a_manifest_attaches_nothing()
    {
        // EventTests is built without JasperFx.SourceGenerator, so AddEventModel<T>() has no shapes to find here
        using var services = new ServiceCollection().AddEventModel<ShapedModel>().BuildServiceProvider();

        var descriptor = (await services.GetServices<IEventModelDefinitionSource>().Single()
            .TryCreateAsync(services, TestContext.Current.CancellationToken))!;

        descriptor.Slices.Select(x => x.Name).ShouldBe(["PlaceOrder"]);
        descriptor.Shapes.ShouldBeEmpty();
    }

    public record PlaceOrder(string Sku);

    public class ShapedModel : EventModelDefinition
    {
        public override void Configure(EventModelBuilder model) => model.Command<PlaceOrder>();
    }

    public class UnshapedModel : EventModelDefinition
    {
        public override void Configure(EventModelBuilder model) => model.Command("Other");
    }

    /// <summary>The shape JasperFx.SourceGenerator emits, shapes included.</summary>
    private static class ShapesManifest
    {
        public static IReadOnlyList<Type> DefinitionTypes { get; } = [typeof(ShapedModel), typeof(UnshapedModel)];

        public static IReadOnlyDictionary<Type, IReadOnlyList<TypeShapeDescriptor>> Shapes { get; } =
            new Dictionary<Type, IReadOnlyList<TypeShapeDescriptor>>
            {
                [typeof(ShapedModel)] =
                [
                    new TypeShapeDescriptor(TypeDescriptor.For(typeof(PlaceOrder)),
                        [new FieldDescriptor("Sku", TypeDescriptor.For(typeof(string)))])
                ]
            };
    }

    private sealed class ManifestAssembly(Type manifest) : Assembly
    {
        public override string FullName => "WithShapes, Version=1.0.0.0";

        public override Type? GetType(string name, bool throwOnError, bool ignoreCase)
            => name == "JasperFx.Generated.DiscoveredEventModels" ? manifest : null;
    }
}
