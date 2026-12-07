namespace JasperFx;

/// <summary>
///     The text an Event Model shows for a type or a field, in the domain's own language, when the code is written
///     in another one: <c>[EventModelLabel("Schaden gemeldet")] public record ClaimReported(...)</c>.
/// </summary>
/// <remarks>
///     <para>
///         Display only. A canvas draws the label on the type's card, in the header of a slice named after the type,
///         and beside the field in a shape. The type's name stays its identity: slice names, element ids, merge keys
///         and links all keep using it, so labelling a type changes nothing that joins on a name.
///     </para>
///     <para>
///         On an enum member, the label is what a specification body shows for that value
///         (<see cref="Descriptors.TypeDescriptor.MemberLabels" />).
///     </para>
///     <para>
///         Read by <see cref="Events.EventModeling.EventModelLabels" />, which
///         <see cref="Descriptors.TypeDescriptor.For(System.Type)" /> and the field shapes use. A label names the type it
///         is written on, not the types derived from it. On a positional record parameter it stays on the parameter
///         unless targeted with <c>property:</c>; the field shapes read both.
///     </para>
///     <para>
///         A project that references no JasperFx, such as a domain kernel kept free of frameworks, can declare an
///         attribute of its own with this name. It counts when it takes the label as a constructor parameter named
///         <c>label</c>, as its constructor's only string argument, or as a named argument called <c>Label</c>.
///     </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Enum | AttributeTargets.Interface |
                AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter,
    Inherited = false)]
public sealed class EventModelLabelAttribute : Attribute
{
    /// <param name="label">
    ///     The text to show, in the language of the people who read the model. Blank or whitespace text is no label:
    ///     the type or field keeps its name, as if it carried no attribute.
    /// </param>
    /// <remarks>
    ///     Never throws. An attribute is constructed by anything that reads a type's attributes without a filter, so
    ///     refusing blank text here would crash every such read of a labelled type, not just the Event Model's.
    /// </remarks>
    public EventModelLabelAttribute(string label)
    {
        Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
    }

    /// <summary>The text to show, trimmed, or null when the attribute was given blank text and so is no label.</summary>
    public string? Label { get; }
}
