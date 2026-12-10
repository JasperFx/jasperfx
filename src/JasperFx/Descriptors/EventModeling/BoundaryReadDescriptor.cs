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
    /// The event types this read selects under <see cref="Tag"/>, when the read narrows them itself
    /// (jasperfx#1382): a <c>Load()</c> that builds its query with <c>AndEventsOfType&lt;…&gt;()</c>. Empty, the
    /// default, when the read does not say; the boundary then takes the events <see cref="Type"/> folds. Never null.
    /// </summary>
    /// <remarks>
    /// When present it wins over the folded set for this read in
    /// <see cref="EventModelDescriptor.BoundaryQueryFor"/>: the read said which events it selects, so the
    /// model does not guess from what the read model applies.
    /// </remarks>
    public IReadOnlyList<TypeDescriptor> EventTypes
    {
        get => _eventTypes;

        // A payload that spells the field null, or one written before it existed, reads as "not declared"
        init => _eventTypes = value ?? Array.Empty<TypeDescriptor>();
    }

    // A record compares a collection member by reference (the jasperfx#853 lesson); a wire descriptor wants
    // value equality so a round trip equals what went in.

    /// <summary>Value equality, comparing <see cref="EventTypes"/> element-wise.</summary>
    public bool Equals(BoundaryReadDescriptor? other)
        => other is not null && Kind == other.Kind && Type == other.Type
           && string.Equals(Tag, other.Tag, StringComparison.Ordinal)
           && string.Equals(Member, other.Member, StringComparison.Ordinal)
           && EventTypes.SequenceEqual(other.EventTypes);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(Type);
        hash.Add(Tag, StringComparer.Ordinal);
        hash.Add(Member, StringComparer.Ordinal);
        foreach (var type in EventTypes) hash.Add(type);
        return hash.ToHashCode();
    }
}
