namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// What a DCB boundary's save is checked against (marten#6412): an axis of the compliance fixtures, through
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.DcbConflictScopeAxis" />, and
/// <see cref="ComplianceStoreConfig.DcbConflictScope" /> on a store's configuration.
/// </summary>
/// <remarks>
/// <para>
/// The store-neutral mirror of Marten's and Polecat's own <c>DcbConflictScope</c>, as
/// <see cref="ComplianceTagStorage" /> mirrors <c>DcbStorageMode</c>. Each store maps it onto its own setting. It is
/// not lifted into <c>JasperFx.Events</c> because both stores already declare a public <c>DcbConflictScope</c> in a
/// namespace their users import beside <c>JasperFx.Events</c>, and a second type of that name would make every such
/// file ambiguous.
/// </para>
/// <para>
/// The stores' rolling-upgrade step between the two (<c>TagValueRecordingEventTypes</c>) detects conflicts exactly as
/// <see cref="TagValue" /> does; a store that wants it covered maps <see cref="TagValue" /> onto it in a fixture of
/// its own.
/// </para>
/// </remarks>
public enum ComplianceDcbConflictScope
{
    /// <summary>
    /// Any event appended after the boundary read that carries a tag value the boundary read conflicts with it,
    /// whatever its event type. Conservative: it never misses a conflict, and reports some the DCB specification would
    /// not, an event of a type the condition does not select. Marten 9's default, opt-in in Marten 10 and Polecat 6.
    /// </summary>
    TagValue,

    /// <summary>
    /// The DCB specification's append condition, and the baseline every shared DCB fact assumes: a condition that names
    /// event types conflicts only with appended events of those types; a condition naming none conflicts with any event
    /// carrying its tag value. The default in Marten 10 and Polecat 6, and the only scope Fisher and the in-memory store
    /// offer by default.
    /// </summary>
    TagValueAndEventType
}
