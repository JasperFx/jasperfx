namespace JasperFx.Events.Tags;

/// <summary>
/// Non-generic interface for tag type registrations, used throughout the codebase
/// so consumers don't need to know the generic type parameters.
/// </summary>
public interface ITagTypeRegistration
{
    /// <summary>
    /// The strong-typed identifier type (e.g., typeof(StudentId))
    /// </summary>
    Type TagType { get; }

    /// <summary>
    /// The inner primitive type (e.g., typeof(string), typeof(Guid))
    /// </summary>
    Type SimpleType { get; }

    /// <summary>
    /// Table suffix for the tag table (e.g., "student_id")
    /// </summary>
    string TableSuffix { get; }

    /// <summary>
    /// The associated aggregate type, if any. Inferred from document mapping
    /// or set explicitly via ForAggregate.
    /// </summary>
    Type? AggregateType { get; set; }

    /// <summary>
    /// Extract the inner primitive value from a strong-typed identifier instance.
    /// </summary>
    object ExtractValue(object tagInstance);

    /// <summary>
    /// Associate this tag type with a specific aggregate type.
    /// </summary>
    ITagTypeRegistration ForAggregate<T>();

    /// <summary>
    /// Associate this tag type with a specific aggregate type.
    /// </summary>
    ITagTypeRegistration ForAggregate(Type aggregateType);

    /// <summary>
    /// jasperfx#1419: is this tag type a stream identity? An event a DCB boundary appends whose stream-identity tag
    /// names one value is appended to the stream keyed by that value. Set with <see cref="AsStreamIdentity" />.
    /// False by default, which leaves routing exactly as it was.
    /// </summary>
    bool IsStreamIdentity => false;

    /// <summary>
    /// jasperfx#1419: when an event carries several stream-identity tags, the one marked primary names its stream.
    /// Set with <c>AsStreamIdentity(primary: true)</c>.
    /// </summary>
    bool IsPrimaryStreamIdentity => false;

    /// <summary>
    /// jasperfx#1419: declare that this tag type <b>is</b> a stream identity. An event appended through a DCB boundary
    /// (<see cref="EventBoundary{T}" />) whose stream-identity tag names one value goes to the stream keyed by that
    /// value, so, say, a Folio's own events land in the Folio's stream and a <c>Folio</c> document can be a plain
    /// single-stream projection, while the tag still drives boundaries and tag queries.
    /// </summary>
    /// <param name="primary">
    /// Mark this tag type as the one that wins when an event carries several stream-identity tags. Without a single
    /// primary among them such an event is refused with <see cref="AmbiguousTagStreamException" />.
    /// </param>
    /// <remarks>
    /// Only a tag whose value can key a stream qualifies: one wrapping a <see cref="Guid" />, or a
    /// <see cref="string" /> on a store with string stream identity. Anything else (an <c>int</c> tag such as a room
    /// number) is refused here; keep it a plain tag and project it with a single-tag projection
    /// (<c>SingleTagProjection&lt;TDoc, TTag&gt;</c>) instead. A string tag on a Guid-identity store is refused when
    /// the store validates its projections and tag types at startup.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The tag wraps neither a <see cref="Guid" /> nor a <see cref="string" />.</exception>
    ITagTypeRegistration AsStreamIdentity(bool primary = false)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not support declaring a tag type a stream identity (jasperfx#1419).");
}
