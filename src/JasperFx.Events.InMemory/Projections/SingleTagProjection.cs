using JasperFx.Events.Aggregation;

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
/// Named like the stores' own so a projection class moves between stores with a <c>using</c> change. Use
/// <see cref="SingleTagProjection{TDoc,TTag}" /> when the document's identity is the tag itself.
/// </remarks>
public class SingleTagProjection<TDoc, TTag, TId>
    : JasperFxSingleTagProjectionBase<TDoc, TId, TTag, IInMemoryDocumentSession, IInMemoryQuerySession>
    where TDoc : notnull
    where TTag : notnull
    where TId : notnull;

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
