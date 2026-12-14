using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;

namespace JasperFx.Events.InMemory.Projections;

/// <summary>
/// jasperfx#1420: a document per value of the DCB tag type <typeparamref name="TTag" /> on the in-memory prototyping
/// store, keyed by <typeparamref name="TId" />, the simple value the tag wraps: every event carrying a tag of that type
/// folds into the document the tag value names, whichever stream the event is in. Write <c>Apply</c> / <c>Create</c> /
/// <c>ShouldDelete</c> / <c>Evolve</c> as on any aggregation.
/// </summary>
/// <example>
/// <code>
/// // Folio is keyed by the Guid inside its BookingId tag
/// public partial class FolioProjection : SingleTagProjection&lt;Folio, BookingId, Guid&gt;
/// {
///     public Folio Create(RoomBooked e) =&gt; new() { Total = e.Total };
///     public void Apply(ChargePosted e, Folio folio) =&gt; folio.Total += e.Amount;
/// }
/// </code>
/// </example>
/// <remarks>
/// <para>
/// A multi-stream projection whose only grouping rule is <c>IdentityFromTag&lt;TTag&gt;()</c>, declared here, so the tag
/// type has to be registered with the store, an event tagged with several values folds into each of their documents,
/// and the daemon can rebuild, park and replay one document by tag. Named like the stores' own so a projection class
/// moves between stores with a <c>using</c> change.
/// </para>
/// <para>
/// This is also the reference for a store's own: derive from the store's <c>MultiStreamProjection&lt;TDoc, TId&gt;</c>,
/// so the class keeps what that store adds, and forward <see cref="ISingleTagProjection" /> to
/// <see cref="SingleTagIdentity{TTag,TId}" /> and <c>RefoldIdentityAsync</c>.
/// </para>
/// <para>
/// Use <see cref="SingleTagProjection{TDoc,TTag}" /> when the document's identity is the tag itself.
/// </para>
/// </remarks>
public class SingleTagProjection<TDoc, TTag, TId> : MultiStreamProjection<TDoc, TId>,
    ISingleTagProjection<IInMemoryDocumentSession>
    where TDoc : notnull
    where TTag : notnull
    where TId : notnull
{
    // Refuses a TId that is neither the tag nor what it wraps
    private readonly SingleTagIdentity<TTag, TId> _identity = new();

    public SingleTagProjection()
    {
        IdentityFromTag<TTag>();
    }

    /// <inheritdoc />
    public Type TagType => typeof(TTag);

    /// <inheritdoc />
    public Type DocumentType => typeof(TDoc);

    /// <inheritdoc />
    Type ISingleTagProjection.IdentityType => typeof(TId);

    /// <inheritdoc />
    public object ToIdentity(object tagValue) => _identity.ToIdentity(tagValue, Name);

    /// <inheritdoc />
    public Task<ActionType> RebuildIdentityAsync(IInMemoryDocumentSession operations, string tenantId, object tagValue,
        IReadOnlyList<IEvent> events, CancellationToken cancellation)
        => RefoldIdentityAsync(operations, tenantId, _identity.ToIdentity(tagValue, Name), events, cancellation);
}

/// <summary>
/// jasperfx#1420: a document per value of the DCB tag type <typeparamref name="TTag" /> on the in-memory prototyping
/// store, keyed by the tag itself (a document with <c>public RoomNumber Id</c>): every event carrying a tag of that type
/// folds into the document the tag value names, whichever stream the event is in.
/// </summary>
/// <remarks>
/// Use <see cref="SingleTagProjection{TDoc,TTag,TId}" /> when the document is keyed by the simple value the tag wraps.
/// </remarks>
public class SingleTagProjection<TDoc, TTag> : SingleTagProjection<TDoc, TTag, TTag>
    where TDoc : notnull
    where TTag : notnull;
