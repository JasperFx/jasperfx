namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// Where a store keeps the DCB tags an event carries (jasperfx#1467). An axis of the compliance fixtures: the DCB
/// suites run once per storage a store offers, through
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.TagStorageAxis" />.
/// </summary>
/// <remarks>
/// The storage is the store's own business, and nothing a suite asserts may depend on it. That is the point of the
/// axis: every DCB fact has to come out the same whichever storage the store was built with, and Marten kept about
/// sixty hand-written HStore copies of the shared DCB facts because nothing ran them under its second storage.
/// </remarks>
public enum ComplianceTagStorage
{
    /// <summary>One table per registered tag type, keyed by the tag value and the event's sequence.</summary>
    TagTables,

    /// <summary>
    /// The tags inline on the event row, in one key/value column (Marten's <c>DcbStorageMode.HStore</c>).
    /// </summary>
    HStore
}
