using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace JasperFx.Events.Aggregation;

/// <summary>
/// jasperfx#1420: a projection whose documents are keyed by the value of one DCB tag type: every event carrying a tag
/// of that type folds into the document the tag value names, whichever stream the event is in. Implemented by
/// <see cref="JasperFxSingleTagProjectionBase{TDoc,TId,TTag,TOperations,TQuerySession}" /> and by what a store's
/// <c>Snapshot&lt;TDoc&gt;()</c> builds for an <see cref="AggregateByTagAttribute" /> document.
/// </summary>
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
/// <c>RebuildSingleTagAsync</c> calls to fold one tag value's document again from its events and write it.
/// </summary>
public interface ISingleTagProjection<in TOperations> : ISingleTagProjection
{
    /// <summary>
    /// Fold the document for <paramref name="tagValue" /> from nothing over <paramref name="events" /> and write the
    /// result through <paramref name="operations" />: stored when the fold builds a document, deleted when it deletes,
    /// and removed outright when it folds to nothing. The caller reads the events (every event in the tenant carrying
    /// the tag value, in sequence order) and saves the operations.
    /// </summary>
    /// <returns>What the fold wrote.</returns>
    Task<ActionType> RebuildIdentityAsync(TOperations operations, string tenantId, object tagValue,
        IReadOnlyList<IEvent> events, CancellationToken cancellation);
}

/// <summary>
/// jasperfx#1420: shared implementation behind each store's own <c>SingleTagProjection&lt;TDoc, TTag&gt;</c>. A document
/// per value of the DCB tag type <typeparamref name="TTag" />: every event carrying a tag of that type folds into the
/// document the tag value names, with <c>Apply</c> / <c>Create</c> / <c>ShouldDelete</c> / <c>Evolve</c> written as on
/// any aggregation. It is a multi-stream projection whose only grouping rule is
/// <c>IdentityFromTag&lt;TTag&gt;()</c>, declared for you.
/// </summary>
/// <remarks>
/// <para>
/// This is the form for a tag type that is <b>not</b> a stream identity, whose events span several streams: an
/// <c>int</c> room number, a booking id that several workflows tag their events with. When the tag type is a stream
/// identity (<see cref="Tags.ITagTypeRegistration.AsStreamIdentity" />), its events are its stream's, and a single-stream
/// projection keyed by the stream is the simpler fit.
/// </para>
/// <para>
/// <typeparamref name="TId" /> is the document's identity: <typeparamref name="TTag" /> itself, or the simple value it
/// wraps. Anything else is refused when the projection is constructed. An event tagged with several values of the type
/// folds into each of their documents.
/// </para>
/// <para>
/// Because the grouping is by stored tag, the tag type has to be registered with the store; the store refuses a
/// projection over an unregistered tag type at startup (marten#6226). One identity's events can always be read back by
/// tag, so the daemon can rebuild, park and replay a single document
/// (<see cref="IProjectionDaemon.RebuildIdentityAsync(string, string?, object, CancellationToken)" />).
/// </para>
/// <para>
/// ⚠️ Derive from your store's subclass, not from this type, as with
/// <see cref="JasperFxSingleStreamProjectionBase{TDoc,TId,TOperations,TQuerySession}" />.
/// </para>
/// </remarks>
[UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
    Justification = "Class-level: inherits aggregation method discovery from JasperFxAggregationProjectionBase. TDoc/TId/TTag preserved by registration.")]
[UnconditionalSuppressMessage("Trimming", "IL2087:DynamicallyAccessedMembers",
    Justification = "Class-level: TTag and TId are the projection's own type arguments, preserved at registration.")]
public abstract class JasperFxSingleTagProjectionBase<TDoc, TId, TTag, TOperations, TQuerySession>
    : JasperFxMultiStreamProjectionBase<TDoc, TId, TOperations, TQuerySession>, ISingleTagProjection<TOperations>
    where TOperations : TQuerySession, IStorageOperations
    where TDoc : notnull
    where TId : notnull
    where TTag : notnull
{
    private readonly ValueTypeInfo? _tagValue;

    protected JasperFxSingleTagProjectionBase()
    {
        // Throws InvalidProjectionException when TId is neither TTag nor the simple value it wraps
        IdentityFromTag<TTag>();

        // How to move between the tag and the simple value it wraps, for ToIdentity
        _tagValue = StrongTypedIdResolver.TryResolve(typeof(TTag), out var info, StrongTypedIdStyle.AnyType)
            ? info
            : null;
    }

    /// <inheritdoc />
    public Type TagType => typeof(TTag);

    /// <inheritdoc />
    public Type DocumentType => typeof(TDoc);

    /// <inheritdoc />
    Type ISingleTagProjection.IdentityType => typeof(TId);

    /// <inheritdoc />
    public object ToIdentity(object tagValue)
    {
        ArgumentNullException.ThrowIfNull(tagValue);

        if (tagValue is TId id) return id;

        if (_tagValue != null)
        {
            // The tag itself, when the identity is its simple value
            if (tagValue is TTag tag && typeof(TId) != typeof(TTag))
            {
                return StrongTypedIdResolver.Unwrap(_tagValue, tag);
            }

            // The simple value, when the identity is the tag
            if (typeof(TId) == typeof(TTag) && _tagValue.SimpleType.IsInstanceOfType(tagValue))
            {
                return StrongTypedIdResolver.Wrap(_tagValue, tagValue);
            }
        }

        throw new ArgumentOutOfRangeException(nameof(tagValue),
            $"Projection '{Name}' is keyed by {typeof(TId).FullNameInCode()} from the tag {typeof(TTag).FullNameInCode()}, "
            + $"but the value given was a {tagValue.GetType().FullNameInCode()}.");
    }

    /// <inheritdoc />
    public async Task<ActionType> RebuildIdentityAsync(TOperations operations, string tenantId, object tagValue,
        IReadOnlyList<IEvent> events, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentNullException.ThrowIfNull(events);

        var id = (TId)ToIdentity(tagValue);
        var storage = await operations.FetchProjectionStorageAsync<TDoc, TId>(tenantId, cancellation)
            .ConfigureAwait(false);

        // Cleared first, as the daemon's per-identity rebuild does, so a fold that ends in nothing leaves no document
        // and a soft-deleted one does not survive a fold that recreates it
        storage.HardDeleteById(id);

        if (events.Count == 0) return ActionType.Nothing;

        var ordered = events.OrderBy(x => x.Sequence).ToArray();
        var (snapshot, action) = await DetermineActionAsync(operations, default, id, storage, ordered, cancellation)
            .ConfigureAwait(false);

        if (action is ActionType.Store or ActionType.UnDeleteAndStore or ActionType.StoreThenSoftDelete)
        {
            (_, snapshot) = tryApplyMetadata(ordered, snapshot, id, storage);
        }

        if (action is ActionType.HardDelete or ActionType.Nothing)
        {
            // Already gone
            return action;
        }

        storage.ApplyInline(snapshot, action, id, tenantId);
        return action;
    }
}
