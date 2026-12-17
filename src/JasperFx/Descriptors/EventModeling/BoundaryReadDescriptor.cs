using System.Text.Json.Serialization;
using JasperFx.Descriptors;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// What kind of thing a command slice reads before it decides (jasperfx#1297).
/// </summary>
/// <remarks>
/// Goes over the wire as an integer under the STJ defaults, so append new members; never renumber.
/// </remarks>
public enum BoundaryReadKind
{
    /// <summary>A decider model or aggregate, folded over the events the tag selects.</summary>
    Model = 0,

    /// <summary>A projection's read model, consulted by tag.</summary>
    Projection = 1,
}

/// <summary>
/// One declared read of a command slice: a model or a projection, selected by one tag whose value comes
/// from a member of the command (jasperfx#1297). See <see cref="EventModelSliceDescriptor.Reads"/>.
/// </summary>
/// <remarks>
/// <b>Reads are declared, the boundary is derived.</b> A command never declares its own consistency
/// boundary; the query and the append condition are computed from what it reads
/// (<see cref="EventModelSliceDescriptor.BoundaryQuery"/>). This is the dcb.events rule, and how Axon's
/// <c>@EventCriteriaBuilder</c> and ESDM's <c>consults</c> work.
/// </remarks>
/// <param name="Kind">Whether <paramref name="Type"/> is a model or a projection.</param>
/// <param name="Type">What is read.</param>
/// <param name="Tag">The tag the read selects by, as the model's <see cref="EventModelDescriptor.Tags"/> name it.</param>
/// <param name="Member">The command member whose value is the tag's value, or null when bound by convention.</param>
public sealed record BoundaryReadDescriptor(BoundaryReadKind Kind, TypeDescriptor Type, string Tag, string? Member = null)
{
    private IReadOnlyList<TypeDescriptor> _eventTypes = Array.Empty<TypeDescriptor>();

    /// <summary>
    /// The event types this read selects under <see cref="Tag"/>, when the read narrows them itself (jasperfx#1382):
    /// the declared narrowing of <c>Decides&lt;T&gt;().ByTag&lt;TTag&gt;(…).Of&lt;E1, E2&gt;()</c> or <c>.Of("E1", "E2")</c>
    /// (jasperfx#1445), or an import that knows which events a boundary read selects. Empty, the default, when the
    /// read does not say; the boundary then takes the events <see cref="Type"/> folds. Never null.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When present it wins over the folded set for this read in
    /// <see cref="EventModelDescriptor.BoundaryQueryFor"/>: the read said which events it selects, so the
    /// model does not guess from what the read model applies.
    /// </para>
    /// <para>
    /// A merge keeps it when a higher rung's read of the same type by the same tag replaces this one without saying
    /// which events it selects, so the declared narrowing survives beside <see cref="DerivedEventTypes"/>, and
    /// <see cref="EventModelSliceDescriptor.BoundaryDisagreements"/> can compare the two (jasperfx#1445).
    /// </para>
    /// </remarks>
    public IReadOnlyList<TypeDescriptor> EventTypes
    {
        get => _eventTypes;

        // A payload that spells the field null, or one written before it existed, reads as "not declared"
        init => _eventTypes = value ?? Array.Empty<TypeDescriptor>();
    }

    /// <summary>
    /// The event types the code reads through this boundary, as a derived source sees them (jasperfx#1445). Wolverine
    /// fills it with the event types the handler's <c>[DcbModel]</c>/<c>[BoundaryModel]</c> aggregate folds: the
    /// parameter types of its <c>Apply</c>, <c>Create</c> and <c>Evolve</c> methods. Null, the default, when no derived
    /// source said, and then not written, so a read without it goes on the wire as it always has.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Not a narrowing of the query: the events a read model folds may arrive through any of its tags, so the model
    /// adds them to a term only when they can carry its tag, as it does an aggregate's applied events
    /// (<see cref="EventModelDescriptor.FoldedEventsOf"/>).
    /// </para>
    /// <para>
    /// A derived source that cannot tell which events the model folds (an <c>Evolve(object)</c>, a fold over the whole
    /// batch) sets <see cref="DerivedEventTypesUnknown"/> instead, and no disagreement is raised against it. An empty
    /// list is a known answer: the code reads no events here.
    /// </para>
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TypeDescriptor>? DerivedEventTypes { get; init; }

    /// <summary>
    /// True when a derived source looked and could not tell which event types the code reads through this boundary
    /// (jasperfx#1445): a model that folds through <c>Evolve(object)</c> or over the whole batch. False, the default,
    /// when it could, or when no derived source said. Wins over <see cref="DerivedEventTypes"/>.
    /// </summary>
    /// <remarks>
    /// The explicit "unknown" state, as distinct from "nobody derived it": either way
    /// <see cref="EventModelSliceDescriptor.BoundaryDisagreements"/> raises nothing, but a reader can tell a boundary
    /// the code hides from one no code has been read for.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DerivedEventTypesUnknown { get; init; }

    /// <summary>
    /// Whether a derived source named the event types the code reads through this boundary: it set
    /// <see cref="DerivedEventTypes"/> and did not mark them unknown (jasperfx#1445).
    /// </summary>
    [JsonIgnore]
    public bool HasDerivedEventTypes => !DerivedEventTypesUnknown && DerivedEventTypes is not null;

    /// <summary>
    /// The read as one line, the form <c>describe-event-model</c> prints (jasperfx#1445):
    /// <c>RoomAvailability (model) reads [RoomAdded, RoomBooked, CheckedOut] by roomNumber from RoomNumber</c> for a
    /// narrowed read, <c>RoomAvailability (model) by roomNumber from RoomNumber</c> for one that is not. A read only a
    /// derived source narrowed says what the code folds instead: <c>… folds [RoomAdded, RoomBooked] by roomNumber</c>.
    /// </summary>
    public override string ToString()
    {
        var narrowing = EventTypes.Count > 0
            ? $" reads [{names(EventTypes)}]"
            : HasDerivedEventTypes ? $" folds [{names(DerivedEventTypes!)}]" : "";

        return $"{Type.Name} ({Kind.ToString().ToLowerInvariant()}){narrowing} by {Tag}"
               + (string.IsNullOrEmpty(Member) ? "" : $" from {Member}");

        static string names(IReadOnlyList<TypeDescriptor> types) => string.Join(", ", types.Select(x => x.Name));
    }

    // A record compares a collection member by reference (the jasperfx#853 lesson); a wire descriptor wants
    // value equality so a round trip equals what went in.

    /// <summary>
    /// Value equality, comparing <see cref="EventTypes"/> and <see cref="DerivedEventTypes"/> element-wise.
    /// </summary>
    public bool Equals(BoundaryReadDescriptor? other)
        => other is not null && Kind == other.Kind && Type == other.Type
           && string.Equals(Tag, other.Tag, StringComparison.Ordinal)
           && string.Equals(Member, other.Member, StringComparison.Ordinal)
           && EventTypes.SequenceEqual(other.EventTypes)
           && (DerivedEventTypes is null
               ? other.DerivedEventTypes is null
               : other.DerivedEventTypes is not null && DerivedEventTypes.SequenceEqual(other.DerivedEventTypes))
           && DerivedEventTypesUnknown == other.DerivedEventTypesUnknown;

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(Type);
        hash.Add(Tag, StringComparer.Ordinal);
        hash.Add(Member, StringComparer.Ordinal);
        foreach (var type in EventTypes) hash.Add(type);
        hash.Add(DerivedEventTypes is null);
        foreach (var type in DerivedEventTypes ?? Array.Empty<TypeDescriptor>()) hash.Add(type);
        hash.Add(DerivedEventTypesUnknown);
        return hash.ToHashCode();
    }
}
