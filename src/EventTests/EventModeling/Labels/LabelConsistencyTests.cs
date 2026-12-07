using System.Collections;
using System.Reflection;
using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Labels;

/// <summary>
/// One label per type across the canvas: once a model is assembled, a type labelled anywhere in it carries its
/// label everywhere it appears, even where its source sent no label (an older producer, a declaration by name).
/// </summary>
public class LabelConsistencyTests
{
    [EventModelLabel("Schaden gemeldet")]
    public record ClaimReported;

    [EventModelLabel("Schadenfall")]
    public class Claim;

    [EventModelLabel("Schadenübersicht")]
    public class ClaimSummary;

    public record ReportClaim;

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));
    private static TypeDescriptor Bare<TType>() => T<TType>() with { Label = null };

    // A declaration: the type does not exist yet, so there is no namespace and no assembly
    private static TypeDescriptor Declared(string name) => new(name, name, "");

    [Fact]
    public void a_card_from_a_source_without_labels_shows_the_label_the_model_knows()
    {
        // Wolverine derives the command slice with the label; a store built on an older JasperFx sends the view
        var command = EventModelSliceDescriptor.Named("ReportClaim") with
        {
            Pattern = SlicePattern.Command,
            CommandType = T<ReportClaim>(),
            EmittedEvents = [T<ClaimReported>()],
            Provenance = EventModelProvenance.Derived,
        };
        var view = EventModelSliceDescriptor.Named("ClaimSummary") with
        {
            Pattern = SlicePattern.View,
            ConsumedEvents = [Bare<ClaimReported>()],
            ReadModelTypes = [Bare<ClaimSummary>()],
            Provenance = EventModelProvenance.Derived,
        };
        var summary = new EventModelDescriptor("Claims", []) { Shapes = [new TypeShapeDescriptor(T<ClaimSummary>(), [])] };

        var merged = EventModelDescriptor.Merge("Claims", [new EventModelDescriptor("Claims", [command, view]), summary]);

        var mergedView = merged.Slices.Single(x => x.Name == "ClaimSummary");
        mergedView.Elements.Single(x => x.Kind == EventModelElementKind.Event).Label.ShouldBe("Schaden gemeldet");
        mergedView.Elements.Single(x => x.Kind == EventModelElementKind.ReadModel).Label.ShouldBe("Schadenübersicht");
        mergedView.Label.ShouldBe("Schadenübersicht");
        merged.Links.Single().Via.Label.ShouldBe("Schaden gemeldet");
    }

    [Fact]
    public void a_type_declared_by_name_shows_the_real_types_label()
    {
        var declared = EventModelSliceDescriptor.Named("ClaimSummary") with { ConsumedEvents = [Declared("ClaimReported")] };
        var derived = EventModelSliceDescriptor.Named("ReportClaim") with
        {
            EmittedEvents = [T<ClaimReported>()], Provenance = EventModelProvenance.Derived,
        };

        var merged = EventModelDescriptor.Merge("Claims", [new EventModelDescriptor("Claims", [declared, derived])]);

        merged.Slices.Single(x => x.Name == "ClaimSummary").ConsumedEvents.Single().Label.ShouldBe("Schaden gemeldet");
    }

    [Fact]
    public void a_label_declared_by_name_reaches_the_real_type()
    {
        var declared = EventModelSliceDescriptor.Named("ClaimSummary") with
        {
            ConsumedEvents = [Declared("ClaimReported") with { Label = "Schaden gemeldet" }],
        };
        var derived = EventModelSliceDescriptor.Named("ReportClaim") with
        {
            EmittedEvents = [Bare<ClaimReported>()], Provenance = EventModelProvenance.Derived,
        };

        var merged = EventModelDescriptor.Merge("Claims", [new EventModelDescriptor("Claims", [declared, derived])]);

        merged.Slices.Single(x => x.Name == "ReportClaim").EmittedEvents.Single().Label.ShouldBe("Schaden gemeldet");
    }

    [Fact]
    public void two_real_types_with_one_simple_name_keep_their_own_labels_and_a_declaration_takes_neither()
    {
        var claims = new TypeDescriptor("ClaimReported", "Claims.ClaimReported", "Claims") { Label = "Schaden gemeldet" };
        var legacy = new TypeDescriptor("ClaimReported", "Legacy.ClaimReported", "Legacy") { Label = "Altschaden gemeldet" };

        var merged = EventModelDescriptor.Merge("Claims",
        [
            new EventModelDescriptor("Claims",
            [
                EventModelSliceDescriptor.Named("ReportClaim") with { EmittedEvents = [claims] },
                EventModelSliceDescriptor.Named("ImportClaim") with { EmittedEvents = [legacy] },
                EventModelSliceDescriptor.Named("ClaimSummary") with { ConsumedEvents = [Declared("ClaimReported")] },
            ]),
        ]);

        merged.Slices.Single(x => x.Name == "ReportClaim").EmittedEvents.Single().Label.ShouldBe("Schaden gemeldet");
        merged.Slices.Single(x => x.Name == "ImportClaim").EmittedEvents.Single().Label.ShouldBe("Altschaden gemeldet");
        merged.Slices.Single(x => x.Name == "ClaimSummary").ConsumedEvents.Single().Label.ShouldBeNull();
        merged.Hotspots.ShouldBeEmpty();
    }

    [Fact]
    public void an_unlabelled_model_comes_out_of_a_merge_without_a_label_anywhere()
    {
        var model = EventModelWireRoundTripTests.fullModel();

        var merged = EventModelDescriptor.Merge(model.Name, [model]);

        typesIn(merged).ShouldAllBe(x => x.Type.Label == null);
        merged.Slices.ShouldAllBe(x => x.Label == null);
        merged.Shapes.SelectMany(x => x.Fields).ShouldAllBe(x => x.Label == null);
        merged.Hotspots.ShouldNotContain(x => x.Text.StartsWith("Label of"));
    }

    // ---- every place a model holds a type --------------------------------------------------------

    /// <summary>
    /// Guards the label pass against new members: every stored member of the model that holds a type is filled
    /// with an unlabelled <see cref="Claim"/>, one slice carries the labelled one, and after the merge every copy
    /// must carry the label. When this fails because a path is missing from the fixture, a member that holds a
    /// type was added: put it in the fixture, and in the type map the label pass walks.
    /// </summary>
    [Fact]
    public void every_place_a_model_holds_a_type_gets_the_label()
    {
        var claim = Bare<Claim>();

        var everywhere = EventModelSliceDescriptor.Named("Everywhere") with
        {
            TriggerType = claim,
            CommandType = claim,
            HandlerType = claim,
            EmittedEvents = [claim],
            ProjectionTypes = [claim],
            ReadModelTypes = [claim],
            AdditionalEntryPoints = [new EventModelEntryPoint(TriggerKind.MessageHandler, claim, "Handle", null)],
            TriggerOrigin = new PublisherOrigin { ProjectionType = claim },
            AggregateTypes = [claim],
            PublishedMessages = [claim],
            Specifications = [new SpecificationDescriptor("Claims/Report", [claim])],
            ConsumedEvents = [claim],
            ReadsFrom = [claim],
            StartsStream = claim,
            EmittedEventStreams = [new EmittedEventStream(claim, claim)],
            DeciderModel = claim,
            EventTags = [new EmittedEventTags(claim, ["ClaimId"])],
            Reads = [new BoundaryReadDescriptor(BoundaryReadKind.Model, claim, "ClaimId")],
            UntaggedProjections = [claim],
            InferredHints = [new InferredHintDescriptor(EventModelRole.AggregateTypes, "Claim") { Type = claim }],
            ExternalEvents = [new ExternalEventDescriptor(claim, "Gutachterportal")],
            ElementDescriptions = [new ElementDescription(claim, "Der Schadenfall")],
        };

        var model = new EventModelDescriptor("Claims",
        [
            everywhere,
            EventModelSliceDescriptor.Named("Labelled") with { CommandType = T<Claim>() },
        ])
        {
            Aggregates = [new AggregateDescriptor(claim, AggregateKind.WriteAggregate, [claim]) { IdentityType = claim }],
            Tags = [new EventTagDescriptor("ClaimId", claim) { InnerType = claim }],
            Shapes =
            [
                new TypeShapeDescriptor(claim,
                [
                    new FieldDescriptor("Claim", claim) { Mapping = new FieldMappingDescriptor(claim, "Claim") },
                ]),
            ],
        };

        var stored = storedTypePaths(typeof(EventModelDescriptor), "Model");
        var filled = typesIn(model).Select(x => x.Path).ToHashSet();
        stored.Except(filled).ShouldBeEmpty("members that hold a type but are missing from this fixture");

        var merged = EventModelDescriptor.Merge("Claims", [model]);

        var claims = typesIn(merged).Where(x => x.Type.FullName == typeof(Claim).FullName).ToList();
        claims.Select(x => x.Path).ToHashSet().ShouldBe(filled, ignoreOrder: true);
        claims.Where(x => x.Type.Label != "Schadenfall").Select(x => x.Path).ShouldBeEmpty();
    }

    // ---- reflection over the descriptors -------------------------------------------------------

    // Stored members only: a member with a setter (init included). Computed ones such as Elements and Links are
    // recomputed from the stored ones on every read.
    private static IEnumerable<PropertyInfo> storedMembers(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(x => x.GetIndexParameters().Length == 0 && x.SetMethod is not null && x.Name != "EqualityContract");

    private static Type itemTypeOf(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string) || !typeof(IEnumerable).IsAssignableFrom(type)) return type;

        var enumerable = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            ? type
            : type.GetInterfaces().First(x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IEnumerable<>));
        return enumerable.GetGenericArguments()[0];
    }

    private static bool isDescriptor(Type type) =>
        type.IsClass && type != typeof(string) && type.Namespace?.StartsWith("JasperFx", StringComparison.Ordinal) == true;

    private static HashSet<string> storedTypePaths(Type type, string path, int depth = 0)
    {
        var paths = new HashSet<string>();
        if (depth > 6) return paths;

        foreach (var member in storedMembers(type))
        {
            var item = itemTypeOf(member.PropertyType);
            var many = item != (Nullable.GetUnderlyingType(member.PropertyType) ?? member.PropertyType) ? "[]" : "";
            var here = $"{path}.{member.Name}{many}";

            if (item == typeof(TypeDescriptor)) paths.Add(here);
            else if (isDescriptor(item)) paths.UnionWith(storedTypePaths(item, here, depth + 1));
        }

        return paths;
    }

    private static List<(string Path, TypeDescriptor Type)> typesIn(object root)
    {
        var found = new List<(string, TypeDescriptor)>();

        void walk(object value, string path)
        {
            foreach (var member in storedMembers(value.GetType()))
            {
                var item = itemTypeOf(member.PropertyType);
                if (item != typeof(TypeDescriptor) && !isDescriptor(item)) continue;

                var content = member.GetValue(value);
                if (content is null) continue;

                if (content is IEnumerable many and not string)
                {
                    foreach (var entry in many) visit(entry, $"{path}.{member.Name}[]");
                }
                else
                {
                    visit(content, $"{path}.{member.Name}");
                }
            }
        }

        void visit(object? value, string path)
        {
            if (value is TypeDescriptor type) found.Add((path, type));
            else if (value is not null) walk(value, path);
        }

        walk(root, "Model");
        return found;
    }
}
