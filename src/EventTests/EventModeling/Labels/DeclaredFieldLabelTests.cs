using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Labels;

/// <summary>
/// A declared field can carry a label too, so a model declared before its code exists, or imported from a board,
/// shows the domain's words: <c>Shape&lt;ClaimReported&gt;().Field("ClaimId").Label("Schadennummer")</c>.
/// </summary>
public class DeclaredFieldLabelTests
{
    public record ReportClaim;
    public record ClaimReported;

    public class ClaimShapes : EventModelDefinition
    {
        public override void Configure(EventModelBuilder model)
        {
            model.Command<ReportClaim>().Emits<ClaimReported>();

            model.Shape<ClaimReported>()
                .Field("ClaimId").OfType<Guid>().Identity().Label("Schadennummer")
                .Field("PolicyNumber").Label("Versicherungsscheinnummer")
                .Field("OccurredOn").OfType<DateOnly>();
        }
    }

    private static EventModelDescriptor build()
    {
        var model = new EventModelBuilder();
        new ClaimShapes().Configure(model);
        return model.Build("Claims");
    }

    [Fact]
    public void a_declared_field_carries_its_label()
    {
        var shape = build().ShapeOf(TypeDescriptor.For(typeof(ClaimReported)))!;

        shape.Fields.Select(x => x.Label).ShouldBe(new string?[] { "Schadennummer", "Versicherungsscheinnummer", null });
        shape.Find("ClaimId")!.Identity.ShouldBeTrue();
        shape.Find("ClaimId")!.ToString().ShouldBe("ClaimId: Guid");
    }

    [Fact]
    public void a_declared_label_is_trimmed()
    {
        var model = new EventModelBuilder();
        model.Shape<ClaimReported>().Field("ClaimId").Label("  Schadennummer  ");

        model.Build("Claims").Shapes.Single().Fields.Single().Label.ShouldBe("Schadennummer");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void a_declared_label_needs_text(string label)
    {
        var field = new EventModelBuilder().Shape<ClaimReported>().Field("ClaimId");

        Should.Throw<ArgumentException>(() => field.Label(label));
        Should.Throw<ArgumentException>(() => field.Label(null!));
    }
}
