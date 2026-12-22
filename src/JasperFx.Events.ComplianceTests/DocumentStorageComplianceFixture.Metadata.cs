#nullable enable

using System;
using System.Linq;
using JasperFx.Events.Documents;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// The document metadata half of the document fixture added for jasperfx#1488: mapped metadata members, the
/// timestamp filters each store spells with its own LINQ marker methods, and session headers.
/// </summary>
public abstract partial class DocumentStorageComplianceFixture
{
    /// <summary>
    /// Does this store map document metadata columns onto document members, and does this fixture replay
    /// <see cref="DocumentComplianceConfig.MappedMetadataMembers" />? Gates the mapped-member facts of
    /// <see cref="DocumentMetadataCompliance{TFixture}" /> (jasperfx#1488).
    /// </summary>
    /// <remarks>
    /// Marten maps every <see cref="ComplianceMetadataColumn" /> through <c>Metadata(m =&gt; m.X.MapTo(...))</c>
    /// (<c>flexible_document_metadata</c>, <c>projecting_metadata_to_documents</c>). Polecat has the same mapping
    /// configuration. Flip it with the replay.
    /// </remarks>
    public virtual bool SupportsMappedMetadataMembers => false;

    /// <summary>
    /// Does this store filter a LINQ query on a document's last-modified and created timestamps, and does this fixture
    /// apply those filters in <see cref="ApplyMetadataTimestampFilter{T}" />? Gates the timestamp-filter facts of
    /// <see cref="DocumentMetadataCompliance{TFixture}" /> (jasperfx#1488).
    /// </summary>
    /// <remarks>
    /// All three stores have the operators, each on its own extension class, so the suite cannot call them and the
    /// fixture applies them instead: Marten's and Polecat's <c>ModifiedSince</c>, <c>ModifiedBefore</c>,
    /// <c>CreatedSince</c> and <c>CreatedBefore</c> are predicate markers (<c>Where(x =&gt; x.ModifiedSince(t))</c>),
    /// Fisher's are queryable operators (<c>query.ModifiedSince(t)</c>).
    /// </remarks>
    public virtual bool SupportsMetadataTimestampQueries => false;

    /// <summary>
    /// Apply the store's own <paramref name="filter" /> at <paramref name="instant" /> to <paramref name="query" />,
    /// such as <c>query.Where(x =&gt; x.ModifiedSince(instant))</c>. Every filter is strict: a row stamped exactly at
    /// the instant is neither since nor before it.
    /// </summary>
    public virtual IQueryable<T> ApplyMetadataTimestampFilter<T>(IQueryable<T> query, ComplianceTimestampFilter filter,
        DateTimeOffset instant) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not apply metadata timestamp filters, so it cannot run the timestamp-filter facts.");

    /// <summary>
    /// Does this store's session carry user-defined headers, settable through <see cref="SetSessionHeader" /> and read
    /// back through <see cref="IMetadataContext.Headers" />? Gates the header facts of
    /// <see cref="DocumentMetadataCompliance{TFixture}" /> (jasperfx#1488).
    /// </summary>
    public virtual bool SupportsSessionHeaders => false;

    /// <summary>
    /// Set one header on <paramref name="session" />, as Marten's <c>SetHeader(key, value)</c> does, for the session
    /// to stamp onto what it saves.
    /// </summary>
    public virtual void SetSessionHeader(IDocumentSessionOperations session, string key, object value)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not set session headers, so it cannot run the header facts.");
}
