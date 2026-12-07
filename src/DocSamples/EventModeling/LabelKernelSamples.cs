// No JasperFx here on purpose: this file stands for a domain kernel that references no framework.
namespace DocSamples.EventModeling.ClaimsKernel;

#region sample_own_event_model_label_attribute

// Recognised by its name, in any namespace. The label is the constructor parameter named label (or the
// constructor's only string argument), or a named argument called Label
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Enum | AttributeTargets.Interface |
                AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter,
    Inherited = false)]
public sealed class EventModelLabelAttribute(string label) : Attribute
{
    public string Label { get; } = label;
}

[EventModelLabel("Schaden abgeschlossen")]
public record ClaimClosed([EventModelLabel("Schadennummer")] Guid ClaimId);

#endregion
