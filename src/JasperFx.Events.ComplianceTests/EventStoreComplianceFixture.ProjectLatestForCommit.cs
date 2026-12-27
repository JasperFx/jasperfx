using System;
using System.Threading;
using System.Threading.Tasks;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1524: the seams for ProjectLatestForCommit, which each store has on its own event operations and no shared
// contract declares. Kept in their own file so the workstreams adding suites in parallel do not edit one member list.
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// True in a store with <c>ProjectLatestForCommit</c> (marten#6149, polecat#1145, fisher#685) whose fixture
    /// implements <see cref="ProjectLatestForCommitAsync{T}" /> and <see cref="EjectAllPendingChanges" />. Gates the
    /// <c>project_latest_for_commit_*</c> facts of
    /// <see cref="FetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}" /> and
    /// <see cref="AsyncFetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}" /> (jasperfx#1524). Default
    /// false.
    /// </summary>
    public virtual bool SupportsProjectLatestForCommit => false;

    /// <summary>
    /// The store's <c>session.Events.ProjectLatestForCommit&lt;T&gt;(id)</c>: the aggregate as the session's
    /// <c>SaveChangesAsync()</c> will write it, the pending events given now the versions, timestamps and metadata the
    /// commit keeps. <paramref name="streamId" /> is a <see cref="Guid" /> on a Guid-keyed store and a
    /// <see cref="string" /> on a string-keyed one; call the matching overload. Only called when
    /// <see cref="SupportsProjectLatestForCommit" /> is true.
    /// </summary>
    /// <remarks>
    /// Return the store's own task without awaiting it first if the store throws from the task rather than from the
    /// call: the facts await it either way, so both are fine.
    /// </remarks>
    public virtual ValueTask<T?> ProjectLatestForCommitAsync<T>(TOperations session, object streamId,
        CancellationToken token) where T : class
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement ProjectLatestForCommitAsync; leave SupportsProjectLatestForCommit false.");

    /// <summary>
    /// The session's <c>EjectAllPendingChanges()</c>: forget every pending document change and event, so the next
    /// <c>SaveChangesAsync()</c> writes only what is added after it. Used by the fact that ejecting the pending changes
    /// forgets a <c>ProjectLatestForCommit</c> call. Only called when <see cref="SupportsProjectLatestForCommit" /> is
    /// true.
    /// </summary>
    public virtual void EjectAllPendingChanges(TOperations session)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement EjectAllPendingChanges; leave SupportsProjectLatestForCommit false.");
}
