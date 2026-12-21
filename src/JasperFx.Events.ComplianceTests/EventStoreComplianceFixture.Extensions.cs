using System;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// The seam members and capability flags that the jasperfx#1472 extensions to the existing event suites added.
/// </summary>
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// The session's metadata context: the shared <see cref="IMetadataContext" /> every store's session
    /// implements, holding the correlation, causation and user name the session stamps onto appended events.
    /// </summary>
    /// <remarks>
    /// The default casts, because Marten's, Polecat's and Fisher's sessions all implement the interface. A store
    /// whose sessions do not overrides this.
    /// </remarks>
    public virtual IMetadataContext MetadataContextFor(TOperations session)
        => session as IMetadataContext ?? throw new NotSupportedException(
            $"{session.GetType().FullName} is not an IMetadataContext; override {nameof(MetadataContextFor)} on {GetType().FullName}.");

    /// <summary>
    /// Assign the session's causation id, which the store stamps onto appended events when correlation
    /// tracking is on. The twin of <see cref="SetCorrelationId" />, through the shared metadata context.
    /// </summary>
    public virtual void SetCausationId(TOperations session, string? causationId)
        => MetadataContextFor(session).CausationId = causationId;

    /// <summary>
    /// True in a store whose sessions carry headers that are stamped onto every event the session appends
    /// (<c>session.SetHeader(key, value)</c> in all three products). Gates the session-header facts of
    /// <see cref="EventMetadataCompliance{TFixture,TOperations,TQuerySession}" />; implement
    /// <see cref="SetSessionHeader" /> and flip it.
    /// </summary>
    /// <remarks>
    /// A seam rather than a cast: <see cref="IMetadataContext.Headers" /> is read-only and may be null until the
    /// first header is set, and every product spells the setter on its own session type.
    /// </remarks>
    public virtual bool SupportsSessionHeaders => false;

    /// <summary>
    /// Set a header on the session, so every event it appends afterwards carries it. See
    /// <see cref="SupportsSessionHeaders" />.
    /// </summary>
    public virtual void SetSessionHeader(TOperations session, string key, object value)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement SetSessionHeader; leave SupportsSessionHeaders false.");

    /// <summary>
    /// True in a store that keeps a timestamp the caller set on an event it starts a stream with or appends
    /// (<c>IEvent.Timestamp</c>, or <c>AtTimestamp</c> on a wrapper) rather than stamping its own. Gates the
    /// timestamp-override facts of <see cref="EventMetadataCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// A flag because it depends on the append mode, not only on the store: Marten keeps a supplied timestamp
    /// under its rich and server-timestamp modes, but its quick mode takes every appended event's timestamp from
    /// the database.
    /// </remarks>
    public virtual bool SupportsEventTimestampOverrides => false;

    /// <summary>
    /// True in a store that implements <see cref="QueryRawEventsAsync" /> for predicates over the envelope's own
    /// members (version, sequence, stream, event type name, timestamp). Gates the raw-event facts of
    /// <see cref="EventDataQueryCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="SupportsHasTagLinqPredicates" />, which needs the same seam member and a second
    /// one, because a store can translate the envelope members without the DCB tag marker.
    /// </remarks>
    public virtual bool SupportsRawEventPredicates => false;
}
