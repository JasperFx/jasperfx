using System.ComponentModel.DataAnnotations;
using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Descriptors;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;

namespace EventTests.EventModeling;

/// <summary>
/// jasperfx#1371. The events a stream holds and the documents a projection builds get field shapes, labels
/// included, like the commands and events a handler or a declaration names.
/// </summary>
public class StreamAndProjectionShapeTests
{
    [EventModelLabel("Konto eröffnet")]
    public record ShapedAccountOpened(
        [property: Generated] Guid Id,
        [EventModelLabel("Inhaber")] string Owner,
        [Pii] string Email,
        decimal? Limit);

    public record ShapedMoneyDeposited(Guid AccountId, decimal Amount, IReadOnlyList<string> Notes);

    [EventModelLabel("Kontostand")]
    public class ShapedAccountBalance
    {
        public Guid Id { get; set; }

        [EventModelLabel("Saldo")]
        public decimal Balance { get; set; }

        public required string Currency { get; set; }

        public string? Nickname { get; set; }

        [Key] public int LegacyNumber;

        public static int Instances;

        public const int Max = 10;

        public string this[int index] => index.ToString();
    }

    public class ShapedBalanceProjection;

    public record ShapedOpenAccount(Guid Id);

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    [Fact]
    public void a_document_is_reflected_with_the_generators_rules()
    {
        var shape = TypeShapes.Reflect(typeof(ShapedAccountBalance));

        shape.Provenance.ShouldBe(EventModelProvenance.Derived);
        shape.Type.ShouldBe(T<ShapedAccountBalance>());
        shape.Type.Label.ShouldBe("Kontostand");

        // public instance properties with a getter and public instance fields only: no static, const or indexer
        shape.Fields.Select(x => x.Name).ShouldBe(["Id", "Balance", "Currency", "Nickname", "LegacyNumber"]);

        shape.Find("Id")!.Identity.ShouldBeTrue();
        shape.Find("LegacyNumber")!.Identity.ShouldBeTrue();
        shape.Find("Balance")!.Label.ShouldBe("Saldo");
        shape.Find("Currency")!.Optional.ShouldBeFalse();
        shape.Find("Nickname")!.Optional.ShouldBeTrue();
        shape.Find("Balance")!.Type.ShouldBe(T<decimal>());
    }

    [Fact]
    public void an_event_record_carries_the_labels_and_flags_of_its_positional_parameters()
    {
        var shape = TypeShapes.Reflect(typeof(ShapedAccountOpened));

        shape.Type.Label.ShouldBe("Konto eröffnet");
        shape.Fields.Select(x => x.Name).ShouldBe(["Id", "Owner", "Email", "Limit"]);

        shape.Find("Id")!.Generated.ShouldBeTrue();
        shape.Find("Owner")!.Label.ShouldBe("Inhaber");
        shape.Find("Email")!.Pii.ShouldBeTrue();
        shape.Find("Limit")!.Optional.ShouldBeTrue();
        shape.Find("Limit")!.Type.ShouldBe(T<decimal>());
    }

    [Fact]
    public void a_collection_is_many_of_its_element_type()
    {
        var notes = TypeShapes.Reflect(typeof(ShapedMoneyDeposited)).Find("Notes")!;

        notes.Cardinality.ShouldBe(FieldCardinality.Many);
        notes.Type.ShouldBe(T<string>());
    }

    [Fact]
    public void an_unlabelled_type_reflects_no_labels()
    {
        var shape = TypeShapes.Reflect(typeof(ShapedMoneyDeposited));

        shape.Type.Label.ShouldBeNull();
        shape.Fields.ShouldAllBe(x => x.Label == null);
    }

    [Fact]
    public void framework_and_scalar_types_have_no_shape()
    {
        TypeShapes.IsShapeable(typeof(string)).ShouldBeFalse();
        TypeShapes.IsShapeable(typeof(Guid)).ShouldBeFalse();
        TypeShapes.IsShapeable(typeof(List<ShapedMoneyDeposited>)).ShouldBeFalse();
        TypeShapes.IsShapeable(typeof(IEvent)).ShouldBeFalse();
        TypeShapes.IsShapeable(typeof(ShapedMoneyDeposited)).ShouldBeTrue();

        TypeShapes.For(typeof(string)).ShouldBeNull();
        TypeShapes.For(T<string>()).ShouldBeNull();
    }

    [Fact]
    public void a_descriptor_resolves_to_the_loaded_type()
    {
        TypeShapes.Resolve(T<ShapedAccountBalance>()).ShouldBe(typeof(ShapedAccountBalance));
        TypeShapes.Resolve(new TypeDescriptor("Nope", "App.Nope", "NoSuchAssembly")).ShouldBeNull();

        // A declaration with no assembly names no loaded type
        TypeShapes.Resolve(new TypeDescriptor(nameof(ShapedAccountBalance), typeof(ShapedAccountBalance).FullName!, ""))
            .ShouldBeNull();

        TypeShapes.For(T<ShapedAccountBalance>()).ShouldNotBeNull().Find("Balance")!.Label.ShouldBe("Saldo");
    }

    private static EventModelDescriptor modelNaming() => new("Accounts",
    [
        EventModelSliceDescriptor.Named("Open account") with
        {
            CommandType = T<ShapedOpenAccount>(),
            EmittedEvents = [T<ShapedAccountOpened>()],
        },
        EventModelSliceDescriptor.Named(nameof(ShapedAccountBalance)) with
        {
            Pattern = SlicePattern.View,
            ProjectionTypes = [T<ShapedBalanceProjection>()],
            ReadModelTypes = [T<ShapedAccountBalance>()],
            ConsumedEvents = [T<ShapedAccountOpened>(), T<ShapedMoneyDeposited>()],
        },
    ])
    {
        Aggregates =
        [
            new AggregateDescriptor(T<ShapedAccountBalance>(), AggregateKind.WriteAggregate,
                [T<ShapedAccountOpened>(), T<ShapedMoneyDeposited>(), T<Archived>()]),
        ],
    };

    [Fact]
    public void the_stream_and_projection_types_are_the_events_and_read_models_but_not_the_commands()
    {
        TypeShapes.StreamAndProjectionTypesOf(modelNaming()).ShouldBe(
        [
            T<ShapedAccountOpened>(),
            T<ShapedMoneyDeposited>(),
            T<ShapedAccountBalance>(),
        ]);
    }

    [Fact]
    public void missing_shapes_are_added_on_the_derived_rung()
    {
        var model = TypeShapes.WithMissingShapes(modelNaming());

        model.Shapes.Select(x => x.Type).ShouldBe(
            [T<ShapedAccountOpened>(), T<ShapedMoneyDeposited>(), T<ShapedAccountBalance>()]);
        model.Shapes.ShouldAllBe(x => x.Provenance == EventModelProvenance.Derived);

        // The labels travel with the shapes: the type's and the fields'
        var opened = model.Shapes.Single(x => x.Type == T<ShapedAccountOpened>());
        opened.Type.Label.ShouldBe("Konto eröffnet");
        opened.Find("Owner")!.Label.ShouldBe("Inhaber");
    }

    [Fact]
    public void a_shape_already_there_is_kept_untouched()
    {
        var declared = new TypeShapeDescriptor(T<ShapedAccountOpened>(),
            [new FieldDescriptor("Owner", T<string>()) { Label = "Kontoinhaber" }]);

        var model = TypeShapes.WithMissingShapes(modelNaming() with { Shapes = [declared] });

        model.Shapes.Count.ShouldBe(3);
        model.Shapes[0].ShouldBeSameAs(declared);
    }

    [Fact]
    public void a_shape_declared_by_name_counts_for_the_type_of_that_name()
    {
        var declared = new TypeShapeDescriptor(new TypeDescriptor(nameof(ShapedAccountOpened), "ShapedAccountOpened", ""),
            [new FieldDescriptor("Owner", T<string>())]) { Provenance = EventModelProvenance.Declared };

        var model = TypeShapes.WithMissingShapes(modelNaming() with { Shapes = [declared] });

        model.Shapes.Count(x => x.Type.Name == nameof(ShapedAccountOpened)).ShouldBe(1);
    }

    [Fact]
    public void a_caller_can_supply_the_shapes()
    {
        var asked = new List<TypeDescriptor>();

        var model = TypeShapes.WithMissingShapes(modelNaming(), type =>
        {
            asked.Add(type);
            return type == T<ShapedMoneyDeposited>() ? new TypeShapeDescriptor(type, []) : null;
        });

        asked.ShouldBe([T<ShapedAccountOpened>(), T<ShapedMoneyDeposited>(), T<ShapedAccountBalance>()]);

        // A supplied shape without a rung is put on the Derived one
        model.Shapes.ShouldHaveSingleItem().Provenance.ShouldBe(EventModelProvenance.Derived);
    }

    [Fact]
    public void a_model_with_nothing_missing_is_returned_as_it_is()
    {
        var model = new EventModelDescriptor("Empty", []);
        TypeShapes.WithMissingShapes(model).ShouldBeSameAs(model);
    }

    // ------------------------------------------------------------------ the store-derived rung

    private static IEventStore storeWith(params SubscriptionDescriptor[] subscriptions)
    {
        var usage = new EventStoreUsage { SubjectUri = new Uri("store://shapes") };
        usage.Subscriptions.AddRange(subscriptions);

        var store = Substitute.For<IEventStore>();
        store.TryCreateUsage(Arg.Any<CancellationToken>()).Returns(Task.FromResult<EventStoreUsage?>(usage));
        return store;
    }

    private static SubscriptionDescriptor balanceProjection() => new(SubscriptionType.SingleStreamProjection)
    {
        Name = nameof(ShapedAccountBalance),
        ImplementationType = T<ShapedBalanceProjection>(),
        AggregateType = T<ShapedAccountBalance>(),
        AppliedEvents = [T<ShapedAccountOpened>(), T<ShapedMoneyDeposited>(), T<Archived>()],
        ShardNames = [],
    };

    [Fact]
    public async Task a_projection_source_shapes_its_documents_and_the_events_they_apply()
    {
        var model = await new ProjectionEventModelSource(storeWith(balanceProjection()))
            .TryCreateAsync(new ServiceCollection().BuildServiceProvider(), TestContext.Current.CancellationToken);

        model.ShouldNotBeNull();
        model.Shapes.Select(x => x.Type.Name).ShouldBe(
            [nameof(ShapedAccountBalance), nameof(ShapedAccountOpened), nameof(ShapedMoneyDeposited)],
            ignoreOrder: true);

        var balance = model.Shapes.Single(x => x.Type == T<ShapedAccountBalance>());
        balance.Type.Label.ShouldBe("Kontostand");
        balance.Find("Balance")!.Label.ShouldBe("Saldo");

        // The projection class is plumbing, and the stream lifecycle events are the store's, not the application's
        model.Shapes.ShouldNotContain(x => x.Type == T<ShapedBalanceProjection>());
        model.Shapes.ShouldNotContain(x => x.Type == T<Archived>());
    }

    [Fact]
    public async Task the_projection_source_can_leave_the_shapes_out()
    {
        var model = await new ProjectionEventModelSource(storeWith(balanceProjection())) { IncludeShapes = false }
            .TryCreateAsync(new ServiceCollection().BuildServiceProvider(), TestContext.Current.CancellationToken);

        model.ShouldNotBeNull().Shapes.ShouldBeEmpty();
    }

    [Fact]
    public async Task the_shapes_survive_the_merge_with_a_declared_model()
    {
        var services = new ServiceCollection()
            .AddProjectionEventModelSource(_ => [storeWith(balanceProjection())], modelName: "Accounts")
            .AddEventModel("Accounts", model => model.View<ShapedAccountBalance>().From<ShapedAccountOpened>())
            .BuildServiceProvider();

        var model = (await EventModelDiscovery.AssembleAsync(services, TestContext.Current.CancellationToken)).Single();

        var balance = model.Shapes.Single(x => x.Type == T<ShapedAccountBalance>());
        balance.Fields.Select(x => x.Name).ShouldContain("Balance");
        balance.Find("Balance")!.Label.ShouldBe("Saldo");
    }
}
