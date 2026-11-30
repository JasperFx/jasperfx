using System.Text.Json.Serialization;
using JasperFx.Descriptors;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// One hint of a slice that its author marked as a guess rather than a decision (jasperfx#1308): which aggregate a
/// command decides against, whether it starts the stream, its pattern, its trigger, its decider model. See
/// <see cref="EventModelSliceDescriptor.InferredHints"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Written by <c>Inferred()</c></b>, which marks the hint declared just before it:
/// <c>.Against&lt;Appointment&gt;().Inferred()</c>. A board import has to guess some Critter Stack hints, and
/// without the marker nothing in the compiled model says so, so a forward step (a scaffold, a spec writer) would
/// treat the guess as a decision. Deleting the marker is how the author says "decided".
/// </para>
/// <para>
/// <b>Named by role.</b> <see cref="Role"/> is the <see cref="EventModelRole"/> the hint fills, which is the
/// stable name a tool keys on: <see cref="EventModelRole.AggregateTypes"/> for <c>Against</c>,
/// <see cref="EventModelRole.StartsStream"/>, <see cref="EventModelRole.Pattern"/>,
/// <see cref="EventModelRole.TriggerKind"/> (or <see cref="EventModelRole.TriggerLabel"/> for a label alone) for
/// <c>TriggeredBy</c>, and <see cref="EventModelRole.DeciderModel"/> for <c>Decides</c>. Where a slice has several
/// hints of one role (two <c>Against</c>), <see cref="Type"/> says which one.
/// </para>
/// <para>
/// <b>It belongs to the declared claim</b> and travels with it: a merge unions the markers and never drops one,
/// whatever a higher rung says about the role. There is no <see cref="EventModelRole"/> for it and no entry in
/// <see cref="EventModelSliceDescriptor.ClaimedBy"/>, for the reason <see cref="RuleDescriptor.Provenance"/> gives.
/// </para>
/// </remarks>
/// <param name="Role">The role the guessed hint fills.</param>
/// <param name="Value">
///     What was guessed, for display and for comparing with what a higher rung says: the type's simple name for a
///     typed hint, the member's name for <see cref="EventModelRole.Pattern"/> and
///     <see cref="EventModelRole.TriggerKind"/>, the label for <see cref="EventModelRole.TriggerLabel"/>.
/// </param>
public sealed record InferredHintDescriptor(EventModelRole Role, string Value)
{
    /// <summary>
    /// The type the hint names, when it names one: the aggregate of an <c>Against</c> or a <c>StartsStream</c>, the
    /// model of a <c>Decides</c>. Null for a pattern or a trigger. What tells two hints of one role apart.
    /// </summary>
    public TypeDescriptor? Type { get; init; }

    /// <summary>
    /// The builder verb the hint was written with: <c>Against</c>, <c>StartsStream</c>, <c>Decides</c>,
    /// <c>Pattern</c> or <c>TriggeredBy</c>. Display only; key on <see cref="Role"/>.
    /// </summary>
    [JsonIgnore]
    public string Verb => Role switch
    {
        EventModelRole.AggregateTypes => "Against",
        EventModelRole.StartsStream => "StartsStream",
        EventModelRole.DeciderModel => "Decides",
        EventModelRole.Pattern => "Pattern",
        EventModelRole.TriggerKind or EventModelRole.TriggerLabel => "TriggeredBy",
        _ => Role.ToString(),
    };

    /// <summary>Whether <paramref name="other"/> marks the same hint: the same role, and the same type or value.</summary>
    public bool SameHint(InferredHintDescriptor other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Role != other.Role) return false;

        return Type is not null && other.Type is not null
            ? EventModelSliceDescriptor.SameType(Type, other.Type)
            : string.Equals(Value, other.Value, StringComparison.Ordinal);
    }

    /// <summary>The hint as it was written, without its marker: <c>Against Appointment</c>, <c>Pattern Automation</c>.</summary>
    public override string ToString() => $"{Verb} {Value}";
}
