namespace JasperFx.Events;

/// <summary>
///     Marks a property or field of an event type as one of the event's Dynamic Consistency Boundary (DCB)
///     tags (jasperfx#1342). When the event is built for appending, the member's value is added to the event
///     as a tag of the member's declared type, exactly as if <c>WithTag(value)</c> had been called.
/// </summary>
/// <example>
///     <code>
///     public record RosterUpdated([property: DcbTag] StudentId Student, [property: DcbTag] CourseId Course, string Note);
///     </code>
/// </example>
/// <remarks>
///     <para>
///         The member's declared type (with <see cref="Nullable{T}" /> unwrapped) is the tag type, and it has to be
///         a registered tag type. With <c>AutoDiscoverTagTypes</c> on (jasperfx#1451), a store registers it for you
///         when it starts, if the event type is known to it then: registered with <c>AddEventType</c>, or handled by a
///         registered projection. Otherwise register it with <c>RegisterTagType</c>. A tag type is a table in the
///         store, created when the schema is built, so an event type first seen after that cannot add one. A member
///         whose type is not a registered tag type throws when the event is built, rather than writing an event no
///         tag query could ever find.
///     </para>
///     <para>
///         Composes with explicit <c>WithTag</c> calls and with tag rules (<c>TagWith</c> / <c>TagEventsBy</c>): a
///         tag type already on the event is left alone, and a member whose value is null adds no tag.
///     </para>
///     <para>
///         Read from public or internal instance members, including those declared on a base type. The
///         JasperFx.Events source generator emits the readers, so nothing reflects over the event type at runtime
///         in an assembly it ran over, which is what keeps this trim- and Native AOT-safe.
///     </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false, Inherited = true)]
public sealed class DcbTagAttribute : Attribute;
