using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Documents;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1522: the seams the extended BinaryDocumentCompliance needs. Each reaches a store feature the session
// contract leaves out on purpose (batched queries, bulk insert, identity-map and dirty-tracked sessions, Include), so
// each is a capability flag that defaults to false plus a hook whose default throws. None of them is binary-specific:
// another suite that needs the same feature reuses the same pair.
public abstract partial class DocumentStorageComplianceFixture
{
    /// <summary>
    /// Does this store refuse a LINQ comparison of an <see cref="IBinaryDocument.BinaryData" /> payload with anything
    /// but <see langword="null" />, with <see cref="BadLinqExpressionException" />? Gates that fact of
    /// <see cref="BinaryDocumentCompliance{TFixture}" /> (jasperfx#1522).
    /// </summary>
    /// <remarks>
    /// Default <b>false</b>, because the stores genuinely differ. Polecat and Fisher refuse <c>x.BinaryData == bytes</c>.
    /// Marten maps the payload as a search-only <c>bytea</c> field, so the comparison translates to a column comparison
    /// rather than failing. Every store translates the null checks, which are ungated.
    /// </remarks>
    public virtual bool RefusesBinaryPayloadComparisons => false;

    /// <summary>
    /// Does this store offer batched document queries, reached through <see cref="CreateDocumentBatch" />? Gates the
    /// batched facts of the document suites (jasperfx#1522). Default <b>false</b>: implement the hook, flip this.
    /// </summary>
    public virtual bool SupportsBatchedDocumentQueries => false;

    /// <summary>
    /// Start a batched query over <paramref name="session" /> — the store's own <c>session.CreateBatchQuery()</c>,
    /// adapted to <see cref="IComplianceDocumentBatch" />.
    /// </summary>
    /// <remarks>
    /// A seam because each store declares its own batch type on its own session type. The adapter is a forward per
    /// member; see <see cref="IComplianceDocumentBatch" />.
    /// </remarks>
    public virtual IComplianceDocumentBatch CreateDocumentBatch(IDocumentReadOperations session)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement CreateDocumentBatch, so it cannot run the batched document compliance facts.");

    /// <summary>
    /// Does this store offer a bulk insert, reached through <see cref="BulkInsertAsync{T}" />? Gates the bulk-insert
    /// facts of the document suites (jasperfx#1522). Default <b>false</b>: implement the hook, flip this.
    /// </summary>
    public virtual bool SupportsBulkInsert => false;

    /// <summary>
    /// Bulk insert <paramref name="documents" /> outside any session — the store's own
    /// <c>BulkInsertAsync(documents)</c>, or with <paramref name="overwriteExisting" />
    /// <c>BulkInsertMode.OverwriteExisting</c> — into <paramref name="tenantId" />, or the default tenant when it is
    /// <see langword="null" />.
    /// </summary>
    /// <remarks>
    /// A seam because bulk insert hangs off each store's own <c>Advanced</c> surface (or the store itself), with its own
    /// mode enum and batch-size parameters. Without <paramref name="overwriteExisting" /> a document that already
    /// exists may fail the call or be left alone, as the store's insert-only mode does; no fact depends on which.
    /// </remarks>
    public virtual Task BulkInsertAsync<T>(IReadOnlyCollection<T> documents, bool overwriteExisting,
        string? tenantId, CancellationToken token) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement BulkInsertAsync, so it cannot run the bulk insert compliance facts.");

    /// <summary>
    /// Does this store open identity-map sessions, reached through <see cref="IdentitySession" />? Gates the
    /// identity-map facts of the document suites (jasperfx#1522). Default <b>false</b>.
    /// </summary>
    public virtual bool SupportsIdentityMapSessions => false;

    /// <summary>
    /// Open a writable session with an identity map — the store's own <c>IdentitySession()</c>: loading the same
    /// document twice answers the same instance. Callers dispose it.
    /// </summary>
    /// <remarks>
    /// A seam because <see cref="IDocumentSessionFactory" /> opens lightweight sessions only; the tracking mode is
    /// each store's own <c>SessionOptions</c>.
    /// </remarks>
    public virtual IDocumentSessionOperations IdentitySession()
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement IdentitySession, so it cannot run the identity-map compliance facts.");

    /// <summary>
    /// Does this store open dirty-tracked sessions, reached through <see cref="DirtyTrackedSession" />? Gates the
    /// dirty-tracking facts of the document suites (jasperfx#1522). Default <b>false</b>. Kept apart from
    /// <see cref="SupportsIdentityMapSessions" /> because a store can have an identity map and no automatic dirty
    /// checking: Polecat today, and the JVM port by design.
    /// </summary>
    public virtual bool SupportsDirtyTrackedSessions => false;

    /// <summary>
    /// Open a writable session that saves every document it loaded or stored whose state changed, without a
    /// <c>Store</c> call — the store's own <c>DirtyTrackedSession()</c>. Callers dispose it.
    /// </summary>
    public virtual IDocumentSessionOperations DirtyTrackedSession()
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement DirtyTrackedSession, so it cannot run the dirty-tracking compliance facts.");

    /// <summary>
    /// Does this store load related documents in the same query with <c>Include</c>, reached through
    /// <see cref="QueryWithIncludeAsync{T, TIncluded}" />? Gates the Include facts of the document suites
    /// (jasperfx#1522). Default <b>false</b>.
    /// </summary>
    public virtual bool SupportsInclude => false;

    /// <summary>
    /// Every <typeparamref name="T" /> in <paramref name="session" />, with each <typeparamref name="TIncluded" />
    /// whose identity <paramref name="idSource" /> names handed to <paramref name="callback" /> — the store's own
    /// <c>session.Query&lt;T&gt;().Include&lt;TIncluded&gt;(idSource, callback).ToListAsync()</c>.
    /// </summary>
    /// <remarks>
    /// A seam because <c>Include</c> is a store-specific operator on each store's own queryable type, and the LINQ
    /// suites keep store-specific operators out on purpose. Deliberately predicate-free and materialized, like
    /// <see cref="QueryAllTenantsAsync{T}" />.
    /// </remarks>
    public virtual Task<IReadOnlyList<T>> QueryWithIncludeAsync<T, TIncluded>(IDocumentReadOperations session,
        Expression<Func<T, object>> idSource, Action<TIncluded> callback, CancellationToken token)
        where T : notnull
        where TIncluded : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement QueryWithIncludeAsync, so it cannot run the Include compliance facts.");
}
