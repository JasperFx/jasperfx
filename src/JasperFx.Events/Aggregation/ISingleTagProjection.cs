using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace JasperFx.Events.Aggregation;

/// <summary>
/// jasperfx#1420: a projection whose documents are keyed by the value of one DCB tag type: every event carrying a tag
/// of that type folds into the document the tag value names, whichever stream the event is in. Each store's own
/// <c>SingleTagProjection&lt;TDoc, TTag&gt;</c> implements it, and so does what its <c>Snapshot&lt;TDoc&gt;()</c> builds
/// for an <see cref="AggregateByTagAttribute" /> document.
/// </summary>
/// <remarks>
/// <para>
/// A single-tag projection is a multi-stream projection (the store's own <c>MultiStreamProjection&lt;TDoc, TId&gt;</c>,
/// so it keeps whatever that store adds) whose only grouping rule is <c>IdentityFromTag&lt;TTag&gt;()</c>, declared by
/// its constructor. It is the form for a tag type that is <b>not</b> a stream identity, whose events span several
/// streams. When the tag is a stream identity (<see cref="Tags.ITagTypeRegistration.AsStreamIdentity" />), its events
/// are its stream's, and a single-stream projection keyed by the stream is the simpler fit.
/// </para>
/// <para>
/// A store's class is a few lines over <see cref="SingleTagIdentity{TTag,TId}" /> and
/// <see cref="JasperFxMultiStreamProjectionBase{TDoc,TId,TOperations,TQuerySession}.RefoldIdentityAsync" />; the
/// in-memory store's <c>SingleTagProjection&lt;TDoc, TTag, TId&gt;</c> is the reference.
/// </para>
/// </remarks>
public interface ISingleTagProjection
{
    /// <summary>The projection's name.</summary>
    string Name { get; }

    /// <summary>The DCB tag type whose value is the document's identity.</summary>
    Type TagType { get; }

    /// <summary>The projected document type.</summary>
    Type DocumentType { get; }

    /// <summary>The document's identity type: <see cref="TagType" /> itself, or the simple value it wraps.</summary>
    Type IdentityType { get; }

    /// <summary>
    /// The document identity for a tag value given as the tag itself (<c>new RoomNumber(101)</c>), the simple value it
    /// wraps (<c>101</c>), or the identity already.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is none of those.</exception>
    object ToIdentity(object tagValue);
}

/// <summary>
/// jasperfx#1420: <see cref="ISingleTagProjection" /> for a store's <typeparamref name="TOperations" />: what a store's
/// <c>RebuildSingleTagAsync</c> calls to fold one tag value's document again and write it.
/// </summary>
public interface ISingleTagProjection<in TOperations> : ISingleTagProjection
{
    /// <summary>
    /// Fold the document for <paramref name="tagValue" /> from nothing over <paramref name="events" /> and write the
    /// result through <paramref name="operations" />, as
    /// <see cref="JasperFxMultiStreamProjectionBase{TDoc,TId,TOperations,TQuerySession}.RefoldIdentityAsync" /> does.
    /// The caller reads the events (every event in the tenant carrying the tag value, in sequence order) and saves the
    /// operations.
    /// </summary>
    /// <returns>What the fold wrote.</returns>
    Task<ActionType> RebuildIdentityAsync(TOperations operations, string tenantId, object tagValue,
        IReadOnlyList<IEvent> events, CancellationToken cancellation);
}

/// <summary>
/// jasperfx#1420: how a single-tag projection keyed by <typeparamref name="TId" /> moves between a tag value and its
/// document identity. <typeparamref name="TId" /> is <typeparamref name="TTag" /> itself, or the simple value it wraps;
/// anything else is refused when this is built, with the same <see cref="InvalidProjectionException" />
/// <c>IdentityFromTag&lt;TTag&gt;()</c> throws.
/// </summary>
[UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
    Justification = "Reads the tag's single value member through StrongTypedIdResolver; TTag is preserved where the projection is registered.")]
[UnconditionalSuppressMessage("Trimming", "IL2087:DynamicallyAccessedMembers",
    Justification = "TTag is the projection's own type argument, preserved where the projection is registered.")]
public sealed class SingleTagIdentity<TTag, TId> where TTag : notnull where TId : notnull
{
    private readonly ValueTypeInfo? _tagValue;

    public SingleTagIdentity()
    {
        _tagValue = StrongTypedIdResolver.TryResolve(typeof(TTag), out var info, StrongTypedIdStyle.AnyType)
            ? info
            : null;

        if (typeof(TId) == typeof(TTag)) return;
        if (_tagValue != null && _tagValue.SimpleType == typeof(TId)) return;

        throw new InvalidProjectionException(
            $"A single-tag projection over {typeof(TTag).FullNameInCode()} needs its identity to be {typeof(TTag).FullNameInCode()} "
            + $"or the simple type it wraps, but it is {typeof(TId).FullNameInCode()}");
    }

    /// <summary>
    /// The identity for a tag value given as the tag, the simple value it wraps, or the identity already.
    /// </summary>
    /// <param name="tagValue">The value.</param>
    /// <param name="projectionName">Names the projection in the refusal.</param>
    /// <exception cref="ArgumentOutOfRangeException">The value is none of those.</exception>
    public TId ToIdentity(object tagValue, string projectionName)
    {
        ArgumentNullException.ThrowIfNull(tagValue);

        if (tagValue is TId id) return id;

        if (_tagValue != null)
        {
            // The tag itself, when the identity is its simple value
            if (typeof(TId) != typeof(TTag) && tagValue is TTag tag)
            {
                return (TId)StrongTypedIdResolver.Unwrap(_tagValue, tag);
            }

            // The simple value, when the identity is the tag
            if (typeof(TId) == typeof(TTag) && _tagValue.SimpleType.IsInstanceOfType(tagValue))
            {
                return (TId)StrongTypedIdResolver.Wrap(_tagValue, tagValue);
            }
        }

        throw new ArgumentOutOfRangeException(nameof(tagValue),
            $"Projection '{projectionName}' is keyed by {typeof(TId).FullNameInCode()} from the tag {typeof(TTag).FullNameInCode()}, "
            + $"but the value given was a {tagValue.GetType().FullNameInCode()}.");
    }
}
