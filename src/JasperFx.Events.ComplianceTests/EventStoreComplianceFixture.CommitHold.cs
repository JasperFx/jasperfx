using System;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1531: the seam for the tombstone facts that need two saves open at once. Kept in its own file so the
// workstreams adding suites in parallel do not edit one member list.
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// True in a store whose fixture implements <see cref="HoldSaveAtCommit" />: one save can be stopped at its commit
    /// point, still holding what it took, while another save runs. Gates the tombstone facts of
    /// <see cref="DcbTagLifecycleCompliance{TFixture,TOperations,TQuerySession}" /> that race a tombstone against an
    /// append or a boundary (marten <c>Bug_6035_tombstone_erasure_concurrency</c>, polecat
    /// <c>tombstone_tag_erasure_concurrency_tests</c>). Default false.
    /// </summary>
    /// <remarks>
    /// A store that serializes its writers, so that no second save can run while one is open (Fisher on SQLite), leaves
    /// this false: its skip is then the true answer, not a gap. Unlike <see cref="HoldAppendOpenAsync" />, which writes
    /// one event row through the store's own SQL, this holds a whole session save, so a tombstone can be held too.
    /// </remarks>
    public virtual bool SupportsHoldingASaveAtCommit => false;

    /// <summary>
    /// Make the next <c>SaveChangesAsync</c> of <paramref name="session" /> stop between the last of its SQL and its
    /// commit, by awaiting <see cref="ComplianceCommitHold.WaitAtCommitAsync" /> from the store's before-commit hook
    /// (in Marten and Polecat, an <c>ITransactionParticipant</c> added through
    /// <c>ITransactionParticipantRegistrar.AddTransactionParticipant</c>). Only called when
    /// <see cref="SupportsHoldingASaveAtCommit" /> is true.
    /// </summary>
    public virtual void HoldSaveAtCommit(TOperations session, ComplianceCommitHold hold)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement HoldSaveAtCommit; leave SupportsHoldingASaveAtCommit false.");
}
