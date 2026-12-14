namespace JasperFx.Events.Tags;

/// <summary>
/// The stream a DCB boundary appends an event to, as <see cref="TagStreamRouting.FindStream" /> derived it from the
/// event's tags.
/// </summary>
/// <param name="Registration">The tag type whose value names the stream.</param>
/// <param name="StreamId">
/// The stream's identity: a <see cref="Guid" /> on a Guid-identity store, or the tag value's canonical string
/// (<see cref="TagValueStringifier" />) on a string-identity store.
/// </param>
/// <param name="ByStreamIdentity">
/// True when a stream-identity tag (<see cref="ITagTypeRegistration.AsStreamIdentity" />) named it, false when it
/// came from a tag's <see cref="ITagTypeRegistration.ForAggregate{T}" /> association.
/// </param>
public readonly record struct TagStream(ITagTypeRegistration Registration, object StreamId, bool ByStreamIdentity);

/// <summary>
/// jasperfx#1419: which stream a DCB boundary appends an event to, from the event's tags. The rule
/// <see cref="EventBoundary{T}" /> follows, public so a store with its own append path can follow the same one.
/// </summary>
/// <remarks>
/// <para>
/// <b>Stream-identity tags first.</b> When any of the event's tags is of a type declared a stream identity
/// (<see cref="ITagTypeRegistration.AsStreamIdentity" />), those tags alone decide:
/// </para>
/// <list type="bullet">
/// <item>one distinct value names the stream (the same value written twice is still one value);</item>
/// <item>several distinct values name the stream of the single one marked primary;</item>
/// <item>several with no single primary are refused with <see cref="AmbiguousTagStreamException" />.</item>
/// </list>
/// <para>
/// A stream-identity tag always routes; it is never passed over the way a <c>ForAggregate</c> tag that does not fit
/// the store's stream identity is. A string stream-identity tag on a Guid-identity store therefore throws here, though
/// a store that validates at startup (<see cref="EventRegistry.ValidateStreamIdentityTags" />) refuses it long before.
/// </para>
/// <para>
/// <b>Otherwise, unchanged from before jasperfx#1419:</b> the first tag whose type names an aggregate through
/// <see cref="ITagTypeRegistration.ForAggregate{T}" /> and whose value fits the store's stream identity. Any value can
/// be a string key; only a <see cref="Guid" /> can be a Guid id.
/// </para>
/// <para>
/// No tag routes the event: <see langword="null" />, and the boundary starts a stream of its own for it.
/// </para>
/// </remarks>
public static class TagStreamRouting
{
    /// <summary>
    /// The stream the event with these tags belongs to, or <see langword="null" /> when no tag names one.
    /// </summary>
    /// <param name="eventType">The event's type, for the refusal's message.</param>
    /// <param name="tags">The event's tags, explicit or inferred.</param>
    /// <param name="findTagType">Looks a tag type's registration up; null for a tag type that is not registered.</param>
    /// <param name="streamIdentity">The store's stream identity.</param>
    /// <exception cref="AmbiguousTagStreamException">Several stream-identity values and no single primary.</exception>
    /// <exception cref="InvalidOperationException">A stream-identity tag whose value can't key the store's streams.</exception>
    public static TagStream? FindStream(Type eventType, IReadOnlyList<EventTag> tags,
        Func<Type, ITagTypeRegistration?> findTagType, StreamIdentity streamIdentity)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(findTagType);

        return findByStreamIdentity(eventType, tags, findTagType, streamIdentity)
               ?? findByAggregate(tags, findTagType, streamIdentity);
    }

    private static TagStream? findByStreamIdentity(Type eventType, IReadOnlyList<EventTag> tags,
        Func<Type, ITagTypeRegistration?> findTagType, StreamIdentity streamIdentity)
    {
        List<(TagStream Stream, EventTag Tag)>? candidates = null;

        foreach (var tag in tags)
        {
            var registration = findTagType(tag.TagType);
            if (registration is not { IsStreamIdentity: true }) continue;

            var stream = new TagStream(registration, streamKeyFor(eventType, registration, tag, streamIdentity), true);

            candidates ??= new List<(TagStream, EventTag)>();

            // The same value tagged twice is still one stream
            if (candidates.Any(x => x.Stream.Registration.TagType == registration.TagType
                                    && x.Stream.StreamId.Equals(stream.StreamId)))
            {
                continue;
            }

            candidates.Add((stream, tag));
        }

        if (candidates == null) return null;
        if (candidates.Count == 1) return candidates[0].Stream;

        var primaries = candidates.Where(x => x.Stream.Registration.IsPrimaryStreamIdentity).ToArray();
        if (primaries.Length == 1) return primaries[0].Stream;

        throw new AmbiguousTagStreamException(eventType, candidates.Select(x => x.Tag).ToArray());
    }

    private static object streamKeyFor(Type eventType, ITagTypeRegistration registration, EventTag tag,
        StreamIdentity streamIdentity)
    {
        var value = registration.ExtractValue(tag.Value);

        if (streamIdentity == StreamIdentity.AsString) return TagValueStringifier.Stringify(value);
        if (value is Guid id) return id;

        throw new InvalidOperationException(
            $"Cannot append '{eventType.Name}' through a DCB boundary: its tag {registration.TagType.Name} is declared a "
            + $"stream identity, but its value is a {value.GetType().Name} and this store's streams are keyed by Guid. "
            + "Only a Guid tag can be a stream identity on a Guid-identity store.");
    }

    // The rule before jasperfx#1419, unchanged
    private static TagStream? findByAggregate(IReadOnlyList<EventTag> tags,
        Func<Type, ITagTypeRegistration?> findTagType, StreamIdentity streamIdentity)
    {
        foreach (var tag in tags)
        {
            var registration = findTagType(tag.TagType);

            if (registration?.AggregateType == null)
            {
                continue;
            }

            var value = registration.ExtractValue(tag.Value);

            if (streamIdentity == StreamIdentity.AsString)
            {
                return new TagStream(registration, TagValueStringifier.Stringify(value), false);
            }

            if (value is Guid id)
            {
                return new TagStream(registration, id, false);
            }
        }

        return null;
    }
}
