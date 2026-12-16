using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Tasks;
using JasperFx.Events.EventModeling;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;

namespace JasperFx.SourceGenerator.Tests;

/// <summary>
/// jasperfx#1299 — the field shapes the <c>DiscoveredEventModels</c> manifest carries for the types a
/// definition names, read off the code at compile time so the console path stays AOT-clean.
/// </summary>
public class EventModelShapesGeneratorTests
{
    private const string ManifestFile = "DiscoveredEventModels.g.cs";

    private static List<MetadataReference> References()
    {
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Runtime.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.Collections.dll")),
            MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "System.ComponentModel.Annotations.dll")),
            MetadataReference.CreateFromFile(typeof(EventModelDefinition).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(IJasperFxExtension).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection).Assembly.Location),
        ];
    }

    private static (string manifest, Compilation output, string[] errors) Run(string source)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName: "ShapesTestAssembly",
            syntaxTrees: [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(documentationMode: DocumentationMode.Parse))],
            references: References(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new EventModelDiscoveryGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        var manifest = driver.GetRunResult().GeneratedTrees
            .First(t => Path.GetFileName(t.FilePath) == ManifestFile)
            .GetText().ToString();

        var errors = output.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToArray();

        return (manifest, output, errors);
    }

    /// <summary>Compile the generated assembly and read its manifest the way AddDiscoveredEventModels does.</summary>
    private static IReadOnlyDictionary<Type, IReadOnlyList<TypeShapeDescriptor>> LoadShapes(Compilation output)
    {
        using var stream = new MemoryStream();
        var emitted = output.Emit(stream);
        emitted.Success.ShouldBeTrue(string.Join("\n", emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error)));

        stream.Position = 0;
        var assembly = new AssemblyLoadContext("shapes-" + Guid.NewGuid(), isCollectible: true).LoadFromStream(stream);
        var manifest = assembly.GetType("JasperFx.Generated.DiscoveredEventModels")!;
        var shapes = manifest.GetProperty("Shapes", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)
            as IReadOnlyDictionary<Type, IReadOnlyList<TypeShapeDescriptor>>;

        return shapes.ShouldNotBeNull();
    }

    private const string Preamble = """
        using System;
        using System.Collections.Generic;
        using System.ComponentModel.DataAnnotations;
        using JasperFx;
        using JasperFx.Events.EventModeling;

        namespace App;

        """;

    private const string Orders = Preamble + """
        public record OrderId(Guid Value);
        public record OrderLine(string Sku, int Quantity);

        public record PlaceOrder(Guid CustomerId, List<OrderLine> Lines, string? Note);

        /// <summary>An order was placed.</summary>
        /// <param name="CustomerId">Who placed it.</param>
        public record OrderPlaced(
            [property: Generated] Guid OrderId,
            [Pii] Guid CustomerId,
            decimal OrderTotal,
            OrderLine[] Lines,
            DateTimeOffset? ShippedAt);

        public class Order
        {
            [Identity] public OrderId Number { get; set; } = null!;
            public int Version { get; set; }
            public required string Status { get; set; }
            public static int Instances;
            public string Internal => "x";
        }

        public class OrderSummary
        {
            [Key] public Guid Key { get; set; }
            public decimal Total { get; set; }
            public IReadOnlyList<string> Skus { get; set; } = [];
        }

        public class OrderHandler { public string Service { get; set; } = ""; }

        public class OrdersModel : EventModelDefinition
        {
            public override void Configure(EventModelBuilder model)
            {
                model.Command<PlaceOrder>()
                    .HandledBy<OrderHandler>()
                    .StartsStream<Order>()
                    .Emits<OrderPlaced>().TaggedBy<OrderId>();

                model.View<OrderSummary>().From<OrderPlaced>();
            }
        }
        """;

    [Fact]
    public void the_manifest_carries_a_shape_per_type_a_definition_names_keyed_by_definition()
    {
        var (manifest, output, errors) = Run(Orders);

        errors.ShouldBeEmpty();
        manifest.ShouldContain("public static IReadOnlyDictionary<Type, IReadOnlyList<global::JasperFx.Events.EventModeling.TypeShapeDescriptor>> Shapes");
        manifest.ShouldContain("TypeDescriptor.For(typeof(global::App.OrderPlaced))");

        var shapes = LoadShapes(output);
        var definition = shapes.Keys.ShouldHaveSingleItem();
        definition.FullName.ShouldBe("App.OrdersModel");

        shapes[definition].Select(x => x.Type.Name).ShouldBe(["Order", "OrderPlaced", "OrderSummary", "PlaceOrder"]);
        shapes[definition].ShouldAllBe(x => x.Provenance == EventModelProvenance.Derived);
    }

    [Fact]
    public void a_type_named_only_by_AccumulatedFrom_gets_a_shape()
    {
        // jasperfx#1431: a field built up from an event the definition names nowhere else
        var (_, output, errors) = Run(Preamble + """
            public record ItemAdded(Guid ItemId, decimal Price);
            public class CartItems { public List<Guid> Items { get; set; } = []; }

            public class CartModel : EventModelDefinition
            {
                public override void Configure(EventModelBuilder model)
                {
                    model.View<CartItems>();
                    model.Shape<CartItems>().Field("Items").Many().AccumulatedFrom<ItemAdded>();
                }
            }
            """);

        errors.ShouldBeEmpty();
        LoadShapes(output).Values.Single().Select(x => x.Type.Name).ShouldBe(["CartItems", "ItemAdded"]);
    }

    [Fact]
    public void handler_and_tag_types_get_no_shape()
    {
        var (manifest, output, _) = Run(Orders);

        manifest.ShouldNotContain("typeof(global::App.OrderHandler)");

        // OrderId is a field TYPE on Order, so it is named there, but it gets no shape of its own
        var shapes = LoadShapes(output).Values.Single();
        shapes.ShouldNotContain(x => x.Type.Name == "OrderId");
        shapes.ShouldNotContain(x => x.Type.Name == "OrderHandler");
    }

    [Fact]
    public void a_records_positional_parameters_become_fields_with_their_attributes_and_doc_comments()
    {
        var (_, output, _) = Run(Orders);
        var placed = LoadShapes(output).Values.Single().Single(x => x.Type.Name == "OrderPlaced");

        placed.Fields.Select(x => x.ToString()).ShouldBe([
            "OrderId: Guid", "CustomerId: Guid", "OrderTotal: Decimal", "Lines: OrderLine[]", "ShippedAt: DateTimeOffset?",
        ]);

        var orderId = placed.Find("OrderId")!;
        orderId.Identity.ShouldBeFalse();  // the convention is a member named Id, nothing looser
        orderId.Generated.ShouldBeTrue();  // [property: Generated]

        var customer = placed.Find("CustomerId")!;
        customer.Pii.ShouldBeTrue();       // [Pii] on the parameter
        customer.Description.ShouldBe("Who placed it.");

        placed.Find("Lines")!.Cardinality.ShouldBe(FieldCardinality.Many);
        placed.Find("Lines")!.Type.Name.ShouldBe("OrderLine");
        placed.Find("ShippedAt")!.Optional.ShouldBeTrue();
        placed.Find("OrderTotal")!.Optional.ShouldBeFalse();
    }

    [Fact]
    public void nullable_reference_types_and_collections_are_read_off_the_command()
    {
        var (_, output, _) = Run(Orders);
        var command = LoadShapes(output).Values.Single().Single(x => x.Type.Name == "PlaceOrder");

        command.Find("Note")!.Optional.ShouldBeTrue();
        command.Find("Note")!.Type.Name.ShouldBe("String");
        command.Find("Lines")!.Cardinality.ShouldBe(FieldCardinality.Many);
        command.Find("Lines")!.Type.Name.ShouldBe("OrderLine");
        command.Find("CustomerId")!.Identity.ShouldBeFalse();
    }

    [Fact]
    public void identity_key_and_required_are_honoured_and_statics_and_getter_only_computed_members_are_not_fields()
    {
        var (_, output, _) = Run(Orders);
        var shapes = LoadShapes(output).Values.Single();

        var order = shapes.Single(x => x.Type.Name == "Order");
        order.Fields.Select(x => x.Name).ShouldBe(["Number", "Version", "Status", "Internal"]);
        order.Find("Number")!.Identity.ShouldBeTrue();          // [Identity]
        order.Find("Number")!.Type.Name.ShouldBe("OrderId");     // a strong-typed id is a reference to another type
        order.Find("Status")!.Optional.ShouldBeFalse();          // required

        var summary = shapes.Single(x => x.Type.Name == "OrderSummary");
        summary.Find("Key")!.Identity.ShouldBeTrue();           // [Key]
        summary.Find("Skus")!.Cardinality.ShouldBe(FieldCardinality.Many);
        summary.Find("Skus")!.Type.Name.ShouldBe("String");
    }

    [Fact]
    public void a_definition_naming_no_types_contributes_no_shapes_and_the_manifest_still_compiles()
    {
        var (manifest, output, errors) = Run(Preamble + """
            public class EmptyModel : EventModelDefinition
            {
                public override void Configure(EventModelBuilder model)
                {
                    model.Slice("ByName").Emits("Something");
                }
            }
            """);

        errors.ShouldBeEmpty();
        manifest.ShouldContain("Shapes");
        LoadShapes(output).ShouldBeEmpty();
    }

    [Fact]
    public void a_private_nested_type_is_skipped_rather_than_breaking_the_manifest()
    {
        var (_, output, errors) = Run(Preamble + """
            public class Holder
            {
                private record Hidden(int X);
                public record Visible(int Y);

                public class Model : EventModelDefinition
                {
                    public override void Configure(EventModelBuilder model)
                    {
                        model.Command<Hidden>().Emits<Visible>();
                    }
                }
            }
            """);

        errors.ShouldBeEmpty();
        var shapes = LoadShapes(output).Values.Single();

        // The private Hidden cannot be named from the manifest, so it gets no shape; Visible does
        var visible = shapes.ShouldHaveSingleItem();
        visible.Type.Name.ShouldBe("Visible");
        visible.Find("Y")!.Type.Name.ShouldBe("Int32");
    }

    [Fact]
    public async Task shapes_are_read_by_the_registration_path()
    {
        var (_, output, _) = Run(Orders);

        using var stream = new MemoryStream();
        output.Emit(stream).Success.ShouldBeTrue();
        stream.Position = 0;
        var assembly = new AssemblyLoadContext("shapes-reg-" + Guid.NewGuid(), isCollectible: true).LoadFromStream(stream);

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddDiscoveredEventModels(assembly);

        var source = services.Select(x => x.ImplementationInstance).OfType<IEventModelDefinitionSource>().ShouldHaveSingleItem();
        var descriptor = (await source.TryCreateAsync(
            Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services),
            TestContext.Current.CancellationToken))!;

        descriptor.Shapes.Select(x => x.Type.Name).ShouldBe(["Order", "OrderPlaced", "OrderSummary", "PlaceOrder"], ignoreOrder: true);
        descriptor.Shapes.ShouldAllBe(x => x.Provenance == EventModelProvenance.Derived);
    }

    // ------------------------------------------------------------------ labels

    private const string Claims = Preamble + """
        [EventModelLabel("Schaden melden")]
        public record ReportClaim(Guid ClaimId);

        [EventModelLabel("Schaden gemeldet")]
        public record ClaimReported(
            [EventModelLabel("Schadennummer")] Guid ClaimId,
            [property: EventModelLabel("Gemeldet am")] DateTimeOffset ReportedAt,
            [EventModelLabel("Vom Parameter")][property: EventModelLabel("Von der Eigenschaft")] string Channel,
            string Note)
        {
            [EventModelLabel("Schadenhöhe")] public decimal Amount { get; init; }
            [EventModelLabel("  Bearbeiter  ")] public string? Handler;
        }

        public class ClaimsModel : EventModelDefinition
        {
            public override void Configure(EventModelBuilder model)
            {
                model.Command<ReportClaim>().Emits<ClaimReported>();
            }
        }
        """;

    /// <summary>The generated line of the field named <paramref name="field"/> in the shape of <paramref name="type"/>.</summary>
    private static string ManifestLineOf(string manifest, string type, string field)
        => manifest.Split('\n')
            .SkipWhile(x => !x.Contains($"typeof(global::App.{type}))"))
            .TakeWhile(x => !x.Contains("Provenance ="))
            .Single(x => x.Contains($"FieldDescriptor(\"{field}\""));

    [Fact]
    public void a_labelled_property_field_or_positional_parameter_gives_its_field_a_label()
    {
        var (manifest, output, errors) = Run(Claims);

        errors.ShouldBeEmpty();
        var reported = LoadShapes(output).Values.Single().Single(x => x.Type.Name == "ClaimReported");

        reported.Find("ClaimId")!.Label.ShouldBe("Schadennummer");      // on the positional parameter
        reported.Find("ReportedAt")!.Label.ShouldBe("Gemeldet am");     // [property: …]
        reported.Find("Amount")!.Label.ShouldBe("Schadenhöhe");         // on a property
        reported.Find("Handler")!.Label.ShouldBe("Bearbeiter");         // on a field, trimmed
        reported.Find("Note")!.Label.ShouldBeNull();

        // The generated code says it in so many words: no reflection over members when the manifest is read
        ManifestLineOf(manifest, "ClaimReported", "ClaimId").ShouldContain("Label = \"Schadennummer\"");
        ManifestLineOf(manifest, "ClaimReported", "Note").ShouldNotContain("Label");
        ManifestLineOf(manifest, "ReportClaim", "ClaimId").ShouldNotContain("Label");
    }

    [Fact]
    public void the_propertys_label_wins_over_its_positional_parameters_as_when_reading_the_type()
    {
        var (_, output, _) = Run(Claims);
        var reported = LoadShapes(output).Values.Single().Single(x => x.Type.Name == "ClaimReported");

        reported.Find("Channel")!.Label.ShouldBe("Von der Eigenschaft");
    }

    [Fact]
    public void a_labelled_type_shows_its_label_on_its_shape()
    {
        var (_, output, _) = Run(Claims);
        var shapes = LoadShapes(output).Values.Single();

        shapes.Single(x => x.Type.Name == "ClaimReported").Type.Label.ShouldBe("Schaden gemeldet");
        shapes.Single(x => x.Type.Name == "ReportClaim").Type.Label.ShouldBe("Schaden melden");
    }

    [Fact]
    public void the_manifest_of_an_unlabelled_model_has_no_label_in_it()
    {
        var (manifest, output, _) = Run(Orders);

        manifest.ShouldNotContain("Label");
        LoadShapes(output).Values.Single().SelectMany(x => x.Fields).ShouldAllBe(x => x.Label == null);
    }

    [Fact]
    public void an_attribute_of_the_same_name_in_the_domains_own_namespace_counts_by_constructor_argument_or_Label()
    {
        var (_, output, errors) = Run("""
            using System;
            using JasperFx.Events.EventModeling;

            namespace Domain;

            // A domain project that references no framework declares its own
            [AttributeUsage(AttributeTargets.All)]
            public sealed class EventModelLabelAttribute : Attribute
            {
                public EventModelLabelAttribute() { }
                public EventModelLabelAttribute(string label) => Label = label;
                public string? Label { get; set; }
            }

            [AttributeUsage(AttributeTargets.All)]
            public sealed class LabelAttribute(string text) : Attribute
            {
                public string Text { get; } = text;
            }

            public record PlaceOrder(Guid CustomerId);

            [EventModelLabel("Bestellung aufgegeben")]
            public record OrderPlaced(
                [EventModelLabel("Kunde")] Guid CustomerId,
                [EventModelLabel(Label = "Betrag")] decimal Amount,
                [EventModelLabel("  Notiz  ")] string Note,
                [EventModelLabel("   ")] string Blank,
                [EventModelLabel] string Empty,
                [Label("Nicht diese")] string Other);

            public class OrdersModel : EventModelDefinition
            {
                public override void Configure(EventModelBuilder model)
                {
                    model.Command<PlaceOrder>().Emits<OrderPlaced>();
                }
            }
            """);

        errors.ShouldBeEmpty();
        var placed = LoadShapes(output).Values.Single().Single(x => x.Type.Name == "OrderPlaced");

        placed.Type.Label.ShouldBe("Bestellung aufgegeben");
        placed.Find("CustomerId")!.Label.ShouldBe("Kunde");
        placed.Find("Amount")!.Label.ShouldBe("Betrag");
        placed.Find("Note")!.Label.ShouldBe("Notiz");
        placed.Find("Blank")!.Label.ShouldBeNull();   // no text is no label
        placed.Find("Empty")!.Label.ShouldBeNull();
        placed.Find("Other")!.Label.ShouldBeNull();   // another attribute's name
    }

    [Fact]
    public void a_home_made_attribute_taking_a_culture_and_a_label_gives_the_label_not_the_culture()
    {
        var (_, output, errors) = Run("""
            using System;
            using JasperFx.Events.EventModeling;

            namespace Domain.Cultured
            {
                [AttributeUsage(AttributeTargets.All)]
                public sealed class EventModelLabelAttribute(string culture, string label) : Attribute
                {
                    public string Culture { get; } = culture;
                    public string Label { get; } = label;
                }
            }

            namespace Domain.TwoTexts
            {
                // Two strings, neither named label: neither is taken
                [AttributeUsage(AttributeTargets.All)]
                public sealed class EventModelLabelAttribute(string culture, string text) : Attribute
                {
                    public string Culture { get; } = culture;
                    public string Text { get; } = text;
                }
            }

            namespace Domain.Ordered
            {
                // One string among other arguments: it is the label
                [AttributeUsage(AttributeTargets.All)]
                public sealed class EventModelLabelAttribute(int order, string text) : Attribute
                {
                    public int Order { get; } = order;
                    public string Text { get; } = text;
                }
            }

            namespace Domain
            {
                public record PlaceOrder(Guid CustomerId);

                [Cultured.EventModelLabel("de-DE", "Bestellung aufgegeben")]
                public record OrderPlaced(
                    [Cultured.EventModelLabel("de-DE", "Kunde")] Guid CustomerId,
                    [TwoTexts.EventModelLabel("de-DE", "Betrag")] decimal Amount,
                    [Ordered.EventModelLabel(1, "Notiz")] string Note);

                public class OrdersModel : EventModelDefinition
                {
                    public override void Configure(EventModelBuilder model)
                    {
                        model.Command<PlaceOrder>().Emits<OrderPlaced>();
                    }
                }
            }
            """);

        errors.ShouldBeEmpty();
        var placed = LoadShapes(output).Values.Single().Single(x => x.Type.Name == "OrderPlaced");

        placed.Type.Label.ShouldBe("Bestellung aufgegeben");
        placed.Find("CustomerId")!.Label.ShouldBe("Kunde");
        placed.Find("Amount")!.Label.ShouldBeNull();
        placed.Find("Note")!.Label.ShouldBe("Notiz");
    }

    [Fact]
    public void any_label_text_compiles_and_reads_back_as_written()
    {
        var (manifest, output, errors) = Run(Preamble + """
            public record Odd(
                [EventModelLabel("Sagt \"Hallo\"")] int Quote,
                [EventModelLabel(@"C:\Pfad\Datei")] int Backslash,
                [EventModelLabel("Zeile eins\r\nZeile zwei")] int NewLine,
                [EventModelLabel("Spalte\tSpalte")] int Tab,
                [EventModelLabel("Absatz\u2028Absatz\u2029Ende\u0085Schluss")] int Separators,
                [EventModelLabel("Null\0Zeichen")] int Nul,
                [EventModelLabel("Halb\uD800Paar")] int LoneSurrogate,
                [EventModelLabel("Größe Straße Café Año 😀")] int Accents);

            public class OddModel : EventModelDefinition
            {
                public override void Configure(EventModelBuilder model)
                {
                    model.Slice("Odd").Emits<Odd>();
                }
            }
            """);

        errors.ShouldBeEmpty();
        var odd = LoadShapes(output).Values.Single().Single(x => x.Type.Name == "Odd");

        odd.Find("Quote")!.Label.ShouldBe("Sagt \"Hallo\"");
        odd.Find("Backslash")!.Label.ShouldBe(@"C:\Pfad\Datei");
        odd.Find("NewLine")!.Label.ShouldBe("Zeile eins\r\nZeile zwei");
        odd.Find("Tab")!.Label.ShouldBe("Spalte\tSpalte");
        odd.Find("Separators")!.Label.ShouldBe("Absatz\u2028Absatz\u2029Ende\u0085Schluss");
        odd.Find("Nul")!.Label.ShouldBe("Null\0Zeichen");
        odd.Find("LoneSurrogate")!.Label.ShouldBe("Halb\uD800Paar");
        odd.Find("Accents")!.Label.ShouldBe("Größe Straße Café Año 😀");

        // Letters of any language stay readable in the generated code
        ManifestLineOf(manifest, "Odd", "Accents").ShouldContain("Label = \"Größe Straße Café Año 😀\"");
    }

    [Fact]
    public void a_field_type_the_manifest_cannot_name_carries_its_label_by_name()
    {
        var (manifest, output, errors) = Run(Preamble + """
            public class Outer
            {
                // The manifest names only public and internal types with typeof, so this one goes by name
                [EventModelLabel("Geheimnis")]
                protected internal record Secret(int Code);

                protected internal record Plain(int Code);

                internal record Carrier(Secret Inner, Plain Other);

                public class Model : EventModelDefinition
                {
                    public override void Configure(EventModelBuilder model)
                    {
                        model.Slice("Carry").Emits<Carrier>();
                    }
                }
            }
            """);

        errors.ShouldBeEmpty();
        var carrier = LoadShapes(output).Values.Single().Single(x => x.Type.Name == "Carrier");

        var inner = carrier.Find("Inner")!.Type;
        inner.AssemblyName.ShouldBe("");   // a type by name, as a declaration names it
        inner.Name.ShouldBe("Secret");
        inner.Label.ShouldBe("Geheimnis");

        carrier.Find("Other")!.Type.Label.ShouldBeNull();
        manifest.ShouldContain("new global::JasperFx.Descriptors.TypeDescriptor(\"Secret\", \"App.Outer.Secret\", \"\") { Label = \"Geheimnis\" }");
    }

    [Fact]
    public void an_enum_field_type_carries_its_member_labels_whether_named_by_typeof_or_by_name()
    {
        var (manifest, output, errors) = Run(Preamble + """
            [EventModelLabel("Schadenstatus")]
            public enum ClaimStatus
            {
                [EventModelLabel("Offen")] Open,
                [EventModelLabel("  Geschlossen  ")] Closed,
                Archived,
            }

            public enum Plain { One, Two }

            public class Outer
            {
                // Goes by name: the member labels are written into the manifest
                protected internal enum Priority
                {
                    [EventModelLabel("Hoch")] High,
                    [EventModelLabel("Sagt \"Niedrig\"")] Low,
                }

                internal record ClaimFiled(ClaimStatus Status, Priority Priority, Plain Plain, ClaimStatus? Maybe);

                public class Model : EventModelDefinition
                {
                    public override void Configure(EventModelBuilder model)
                    {
                        model.Slice("File").Emits<ClaimFiled>();
                    }
                }
            }
            """);

        errors.ShouldBeEmpty();
        var filed = LoadShapes(output).Values.Single().Single(x => x.Type.Name == "ClaimFiled");

        var status = filed.Find("Status")!.Type;
        status.Label.ShouldBe("Schadenstatus");
        status.MemberLabels!.ShouldBe(new Dictionary<string, string> { ["Open"] = "Offen", ["Closed"] = "Geschlossen" }, ignoreOrder: true);
        filed.Find("Maybe")!.Type.MemberLabels!.Count.ShouldBe(2);

        var priority = filed.Find("Priority")!.Type;
        priority.AssemblyName.ShouldBe("");
        priority.MemberLabels!.ShouldBe(new Dictionary<string, string> { ["High"] = "Hoch", ["Low"] = "Sagt \"Niedrig\"" }, ignoreOrder: true);
        manifest.ShouldContain("MemberLabels = new global::System.Collections.Generic.Dictionary<string, string> { [\"High\"] = \"Hoch\", [\"Low\"] = \"Sagt \\\"Niedrig\\\"\" }");

        filed.Find("Plain")!.Type.MemberLabels.ShouldBeNull();
    }

    [Fact]
    public async Task labels_reach_the_described_model_through_the_registration_path()
    {
        var (_, output, _) = Run(Claims);

        using var stream = new MemoryStream();
        output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken).Success.ShouldBeTrue();
        stream.Position = 0;
        var assembly = new AssemblyLoadContext("shapes-labels-" + Guid.NewGuid(), isCollectible: true).LoadFromStream(stream);

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddDiscoveredEventModels(assembly);

        var source = services.Select(x => x.ImplementationInstance).OfType<IEventModelDefinitionSource>().ShouldHaveSingleItem();
        var descriptor = (await source.TryCreateAsync(
            Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services),
            TestContext.Current.CancellationToken))!;

        var slice = descriptor.Slices.ShouldHaveSingleItem();
        slice.Label.ShouldBe("Schaden melden");
        slice.Elements.Where(x => x.Type is not null).Select(x => x.Label).ShouldBe(["Schaden melden", "Schaden gemeldet"]);

        var reported = descriptor.Shapes.Single(x => x.Type.Name == "ClaimReported");
        reported.Find("ClaimId")!.Label.ShouldBe("Schadennummer");
    }
}
