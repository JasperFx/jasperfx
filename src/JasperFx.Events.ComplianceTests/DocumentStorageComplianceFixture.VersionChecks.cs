using System;
using JasperFx.Events.Documents;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1503: version-checked deletes (marten#6285) and expected-version assertions (marten#6379).
public abstract partial class DocumentStorageComplianceFixture
{
    /// <summary>
    /// Does this store implement version-checked deletes — <c>DeleteExpectedVersion</c> for a Guid-versioned
    /// document and <c>DeleteExpectedRevision</c> for a numerically revisioned one — reached through
    /// <see cref="DeleteExpectedVersion{T}" />, <see cref="DeleteEntityExpectedVersion{T}" />,
    /// <see cref="DeleteExpectedRevision{T}" /> and <see cref="DeleteEntityExpectedRevision{T}" />? Gates the
    /// version-checked delete facts of <see cref="GuidOptimisticConcurrencyCompliance{TFixture}" /> and
    /// <see cref="NumericRevisionCompliance{TFixture}" /> (jasperfx#1503).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Default <b>false</b>. The operations are on each store's own session interface, not on the shared document
    /// contract, so a store supplies the four hooks (each one line) and flips this.
    /// </para>
    /// <para>
    /// The contract the facts pin (Jeremy, 2026-12-22): the delete happens only while the stored row is at the
    /// expected version, otherwise the whole unit of work fails with <see cref="ConcurrencyException" />; a missing
    /// or already-deleted row is a concurrency failure too; a revision matches on equality only; a soft delete
    /// marks the row deleted without changing its version, and only matches a row that is not deleted yet; and the
    /// check is scoped to the session's tenant on a conjoined table.
    /// </para>
    /// </remarks>
    public virtual bool SupportsVersionCheckedDeletes => false;

    /// <summary>
    /// Does this store implement expected-version assertions — <c>AssertExpectedVersion</c> and
    /// <c>AssertExpectedRevision</c>, the version check of a version-checked delete without the write — reached
    /// through <see cref="AssertExpectedVersion{T}" />, <see cref="AssertEntityExpectedVersion{T}" /> and
    /// <see cref="AssertExpectedRevision{T}" />? Gates the assertion facts of
    /// <see cref="GuidOptimisticConcurrencyCompliance{TFixture}" /> and
    /// <see cref="NumericRevisionCompliance{TFixture}" /> (jasperfx#1503, marten#6379).
    /// </summary>
    /// <remarks>
    /// Default <b>false</b>, and separate from <see cref="SupportsVersionCheckedDeletes" /> because a store can have
    /// one without the other: Marten and Polecat have both, Fisher has the deletes only.
    /// </remarks>
    public virtual bool SupportsExpectedVersionAssertions => false;

    /// <summary>
    /// Queue the store's own <c>DeleteExpectedVersion&lt;T&gt;(id, version)</c> on <paramref name="session" />, to
    /// be checked and applied by its next <c>SaveChangesAsync</c>. <paramref name="id" /> is the document's
    /// identity, boxed: forward it to the store's <c>object</c> overload.
    /// </summary>
    /// <remarks>
    /// <paramref name="session" /> is either a session from <see cref="Sessions" /> or the tenant scope its
    /// <see cref="IDocumentWriteOperations.ForTenant" /> returned, so cast it to the store's own document operations
    /// interface rather than to its session class. A type that does not use Guid optimistic concurrency is refused
    /// here, when the delete is queued, with <see cref="InvalidOperationException" />.
    /// </remarks>
    public virtual void DeleteExpectedVersion<T>(IDocumentWriteOperations session, object id, Guid version)
        where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedVersion, so it cannot run the version-checked delete compliance facts.");

    /// <summary>
    /// Queue the store's own entity overload, <c>DeleteExpectedVersion(entity, version)</c>, on
    /// <paramref name="session" />.
    /// </summary>
    /// <inheritdoc cref="DeleteExpectedVersion{T}" path="/remarks" />
    public virtual void DeleteEntityExpectedVersion<T>(IDocumentWriteOperations session, T entity, Guid version)
        where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedVersion(entity, version), so it cannot run the version-checked delete compliance facts.");

    /// <summary>
    /// Queue the store's own <c>DeleteExpectedRevision&lt;T&gt;(id, revision)</c> on <paramref name="session" />.
    /// <paramref name="id" /> is the document's identity, boxed. A type that does not use numeric revisions is
    /// refused when the delete is queued, with <see cref="InvalidOperationException" />.
    /// </summary>
    public virtual void DeleteExpectedRevision<T>(IDocumentWriteOperations session, object id, long revision)
        where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedRevision, so it cannot run the version-checked delete compliance facts.");

    /// <summary>
    /// Queue the store's own entity overload, <c>DeleteExpectedRevision(entity, revision)</c>, on
    /// <paramref name="session" />.
    /// </summary>
    public virtual void DeleteEntityExpectedRevision<T>(IDocumentWriteOperations session, T entity, long revision)
        where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DeleteExpectedRevision(entity, revision), so it cannot run the version-checked delete compliance facts.");

    /// <summary>
    /// Queue the store's own <c>AssertExpectedVersion&lt;T&gt;(id, version)</c> on <paramref name="session" />: a
    /// check at the next <c>SaveChangesAsync</c> that fails the whole unit of work with
    /// <see cref="ConcurrencyException" /> unless the stored row is at <paramref name="version" />, and writes
    /// nothing to the document either way. A type that does not use Guid optimistic concurrency is refused when the
    /// assertion is queued, with <see cref="InvalidOperationException" />.
    /// </summary>
    public virtual void AssertExpectedVersion<T>(IDocumentWriteOperations session, object id, Guid version)
        where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement AssertExpectedVersion, so it cannot run the expected-version assertion compliance facts.");

    /// <summary>
    /// Queue the store's own entity overload, <c>AssertExpectedVersion(entity, version)</c>, on
    /// <paramref name="session" />.
    /// </summary>
    public virtual void AssertEntityExpectedVersion<T>(IDocumentWriteOperations session, T entity, Guid version)
        where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement AssertExpectedVersion(entity, version), so it cannot run the expected-version assertion compliance facts.");

    /// <summary>
    /// Queue the store's own <c>AssertExpectedRevision&lt;T&gt;(id, revision)</c> on <paramref name="session" />. A
    /// type that does not use numeric revisions is refused when the assertion is queued, with
    /// <see cref="InvalidOperationException" />.
    /// </summary>
    public virtual void AssertExpectedRevision<T>(IDocumentWriteOperations session, object id, long revision)
        where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement AssertExpectedRevision, so it cannot run the expected-version assertion compliance facts.");
}
