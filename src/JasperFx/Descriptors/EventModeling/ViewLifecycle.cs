namespace JasperFx.Events.EventModeling;

/// <summary>
/// When a view slice's read model is brought up to date (jasperfx#1427): in the transaction that appends the
/// events, by the async daemon afterwards, or on demand when it is read. Carried on
/// <see cref="EventModelSliceDescriptor.ViewLifecycle"/>.
/// </summary>
/// <remarks>
/// <para>
/// The Event Model's own spelling of JasperFx.Events' <c>ProjectionLifecycle</c>, which this assembly cannot
/// reference; the members carry the same values, so a source converts between the two with a cast.
/// </para>
/// <para>
/// Goes over the wire as an integer under the STJ defaults, so append new members; never renumber.
/// </para>
/// </remarks>
public enum ViewLifecycle
{
    /// <summary>Updated in the same transaction that appends the events: always consistent with them.</summary>
    Inline = 0,

    /// <summary>Updated by the async daemon after the events are committed: eventually consistent.</summary>
    Async = 1,

    /// <summary>Not stored; folded from the events on demand, whenever it is read.</summary>
    Live = 2,
}
