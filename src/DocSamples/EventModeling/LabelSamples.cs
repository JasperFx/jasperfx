using JasperFx;
using JasperFx.Events.EventModeling;

namespace DocSamples.EventModeling;

// The samples for Event Model labels: the code is written in English, and the model is read in the language of the
// people who own the domain. A claims team that speaks German stands in for any team whose words are not the code's.

#region sample_event_model_labels

// The card reads "Schaden melden". The type, the slice's name and every link keep ReportClaim
[EventModelLabel("Schaden melden")]
public record ReportClaim(
    // On a positional parameter the attribute stays on the parameter, and the shapes read it there...
    [EventModelLabel("Schadennummer")] Guid ClaimId,
    // ...or target the property, as for any other attribute that should land on the member
    [property: EventModelLabel("Versicherungsscheinnummer")] string PolicyNumber,
    DateOnly OccurredOn);

[EventModelLabel("Schaden gemeldet")]
public record ClaimReported(
    [EventModelLabel("Schadennummer")] Guid ClaimId,
    [EventModelLabel("Schadentag")] DateOnly OccurredOn);

[EventModelLabel("Offene Schäden")]
public class OpenClaims
{
    public Guid Id { get; set; }

    [EventModelLabel("Gemeldet am")]
    public DateOnly ReportedOn { get; set; }
}

#endregion

#region sample_declaring_field_labels

// Generated from the claims schema: an attribute written on a member is gone after the next generation
public partial record ClaimAssessed(Guid ClaimId, decimal Amount);

// A partial declaration of your own still gives the generated type its label
[EventModelLabel("Schaden bewertet")]
public partial record ClaimAssessed;

[EventModelLabel("Schaden bewerten")]
public record AssessClaim(Guid ClaimId, decimal Amount);

public class ClaimsModel : EventModelDefinition
{
    public override string Name => "Claims";

    public override void Configure(EventModelBuilder model)
    {
        // The header reads "Schaden melden": the slice is named after its command, which carries a label
        model.Command<ReportClaim>().Emits<ClaimReported>();

        // The header reads "Offene Schäden", after the slice's read model
        model.View<OpenClaims>().From<ClaimReported>();

        model.Command<AssessClaim>().Emits<ClaimAssessed>();

        // The generated members can't keep an attribute, so the board's words go on the declared fields. Each
        // label lands on the code's field of that name and wins over a different one from the code
        model.Shape<ClaimAssessed>()
            .Field("ClaimId").OfType<Guid>().Label("Schadennummer")
            .Field("Amount").OfType<decimal>().Label("Schadenhöhe");
    }
}

#endregion

#region sample_labelling_types_fluently

// Generated from the claims schema, or owned by a project that references no JasperFx: no attribute to write on
public record RejectClaim(Guid ClaimId, string Reason);

public record ClaimRejected(Guid ClaimId, string Reason);

public class ClaimRejectionModel : EventModelDefinition
{
    public override string Name => "Claims";

    public override void Configure(EventModelBuilder model)
    {
        model.Command<RejectClaim>().Emits<ClaimRejected>();

        // The board's words for the types, from the model definition instead of an attribute
        model.Label<RejectClaim>("Schaden ablehnen");
        model.Label<ClaimRejected>("Schaden abgelehnt");

        // A type that doesn't exist yet takes its label by name
        model.Command("ReopenClaim").Emits("ClaimReopened");
        model.Label("ClaimReopened", "Schaden wiedereröffnet");
    }
}

#endregion

public class LabelUsageSamples
{
    public void read_the_labels(EventModelDescriptor model)
    {
        #region sample_reading_event_model_labels

        foreach (var slice in model.Slices)
        {
            // The header: the label when the slice is named after a labelled type. Name stays the merge key
            Console.WriteLine(slice.Label ?? slice.Name);

            // A card: the type's label, else its short name. The id is built from the full name either way
            foreach (var element in slice.Elements)
            {
                Console.WriteLine($"  {element.Label} [{element.Id}]");
            }
        }

        foreach (var shape in model.Shapes)
        {
            Console.WriteLine(shape.Type.Label ?? shape.Type.Name);
            foreach (var field in shape.Fields)
            {
                Console.WriteLine($"  {field.Label ?? field.Name}: {field.Type.Name}");
            }
        }

        #endregion
    }
}
