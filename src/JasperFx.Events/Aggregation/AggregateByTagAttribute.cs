namespace JasperFx.Events.Aggregation;

/// <summary>
/// jasperfx#1420: a self-aggregating document whose identity is the value of a DCB tag. Every event carrying a tag of
/// <see cref="TagType" /> folds into the document that tag value names, whichever stream the event is in, through the
/// document's own conventional <c>Apply</c> / <c>Create</c> / <c>ShouldDelete</c> (or <c>Evolve</c>) methods. A store's
/// <c>Snapshot&lt;TDoc&gt;(lifecycle)</c> then registers it with no projection class: it is the attribute form of
/// <c>SingleTagProjection&lt;TDoc, TTag&gt;</c>.
/// </summary>
/// <remarks>
/// <para>
/// The document's identity is its identity member (<c>Id</c>, or one marked as the identity), which has to be of the
/// tag type itself or of the simple value the tag wraps: <c>[AggregateByTag(typeof(RoomNumber))]</c> on a document
/// with <c>public int Id</c> or <c>public RoomNumber Id</c>. A document with no identity member is keyed by the tag
/// type, and the source generator keys its evolver the same way.
/// </para>
/// <para>
/// The tag type has to be registered with the store (<c>RegisterTagType&lt;TTag&gt;()</c>), as for
/// <c>IdentityFromTag&lt;TTag&gt;()</c>, or no event carries a stored tag of it.
/// </para>
/// <para>
/// When the tag is also a stream identity (<c>RegisterTagType&lt;TTag&gt;().AsStreamIdentity()</c>), the document's
/// events are its stream's, and a plain single-stream snapshot keyed by the stream does the same job.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class AggregateByTagAttribute : Attribute
{
    public AggregateByTagAttribute(Type tagType)
    {
        ArgumentNullException.ThrowIfNull(tagType);
        TagType = tagType;
    }

    /// <summary>The DCB tag type whose value is the document's identity.</summary>
    public Type TagType { get; }
}
