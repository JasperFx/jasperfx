using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Documents;
using JasperFx.Events.Documents;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// The seam between the shared document compliance suites and a concrete store.
/// </summary>
/// <remarks>
/// <para>
/// Three members wide, and unlike
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}" /> it is <em>not</em> generic
/// over the store's session pair. That asymmetry is the headline result of jasperfx#647 rather than
/// an inconsistency: the event compliance fixture has to be generic because so much of the event
/// surface is only reachable through a product's own session type, whereas everything the document
/// suites do runs through <see cref="IDocumentSessionFactory" /> and the three session contracts. If
/// a document suite ever needs a fixture member to reach past those interfaces, that is evidence the
/// contract has a hole — fix the contract, do not widen this seam.
/// </para>
/// <para>
/// A store that also implements <see cref="IDocumentSessionFactory{TOperations,TQuerySession}" />
/// proves that at compile time in its own fixture; nothing here needs to know.
/// </para>
/// </remarks>
public abstract partial class DocumentStorageComplianceFixture : IAsyncLifetime
{
    private Action<DocumentComplianceConfig>? _lastConfiguration;

    /// <summary>
    /// Cancellation token handed to every store call the suites make. Overridable rather than
    /// hard-coded so a consumer can swap in its own budget.
    /// </summary>
    public virtual CancellationToken Cancellation => TestContext.Current.CancellationToken;

    /// <summary>
    /// Build (or rebuild) the store for the supplied configuration.
    /// </summary>
    /// <remarks>
    /// Keyed on the identity of the <paramref name="configure" /> delegate exactly as
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.ConfigureAsync" /> is:
    /// suites hold their standard configuration in a static field, so repeated calls across the test
    /// methods of one class are free.
    /// </remarks>
    public async Task ConfigureAsync(Action<DocumentComplianceConfig> configure)
    {
        if (ReferenceEquals(_lastConfiguration, configure))
        {
            return;
        }

        var config = new DocumentComplianceConfig();
        configure(config);

        // jasperfx#1562, declared in DocumentStorageComplianceFixture.Issue1562A.cs
        applyListPartitionAxis(config);

        await BuildStoreAsync(config).ConfigureAwait(false);

        _lastConfiguration = configure;
    }

    /// <summary>
    /// Construct the store from the store-neutral configuration and make sure its schema exists.
    /// </summary>
    protected abstract Task BuildStoreAsync(DocumentComplianceConfig config);

    /// <summary>
    /// The store, as the shared session-opening contract. The only member the suites read state
    /// through.
    /// </summary>
    public abstract IDocumentSessionFactory Sessions { get; }

    /// <summary>
    /// Per-test isolation: remove all document data without dropping schema.
    /// </summary>
    /// <remarks>
    /// Not expressible through the contract on purpose — wiping a store is administration, and
    /// <see cref="IDocumentWriteOperations.DeleteWhere{T}" /> would only cover document types the
    /// suite already knows about. Both products spell this on their own <c>Advanced</c> surface,
    /// which the contract deliberately does not abstract.
    /// </remarks>
    public abstract Task CleanDocumentDataAsync();

    /// <summary>
    /// Does this store implement numeric revisions — the <see cref="IRevisioned" /> marker and the
    /// concurrency guard behind it? Gates <see cref="NumericRevisionCompliance{TFixture}" />.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A capability flag, not a seam: it is <c>virtual</c> rather than <c>abstract</c>, so the three
    /// abstract members stay three and every existing fixture keeps compiling untouched. The suite it
    /// gates reaches the whole behavior through <see cref="IDocumentWriteOperations.Store{T}" /> and
    /// <see cref="IRevisioned.Version" />, so nothing here reaches past the contract — which is
    /// exactly the bar the class-level remarks set.
    /// </para>
    /// <para>
    /// Default <b>false</b>, following the established pattern, because numeric revisions are opt-in
    /// storage behavior rather than part of the eight-operation contract: a store can implement the
    /// document contract completely and stamp no revisions at all. Flip it after implementing them.
    /// </para>
    /// </remarks>
    public virtual bool SupportsNumericRevisions => false;

    /// <summary>
    /// Does this store implement <see cref="Guid" /> optimistic concurrency — the
    /// <see cref="JasperFx.Metadata.IVersioned" /> marker, the
    /// <see cref="DocumentComplianceConfig.UseOptimisticConcurrency{T}" /> declaration, and the guard
    /// behind them? Gates <see cref="GuidOptimisticConcurrencyCompliance{TFixture}" /> (jasperfx#819).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A capability flag, not a seam, mirroring <see cref="SupportsNumericRevisions" /> exactly: the
    /// suite it gates reaches the whole behavior through
    /// <see cref="IDocumentWriteOperations.Store{T}" />,
    /// <see cref="IDocumentWriteOperations.Update{T}" />, <c>LoadAsync</c> and
    /// <see cref="JasperFx.Metadata.IVersioned.Version" />, so nothing reaches past the contract.
    /// </para>
    /// <para>
    /// Default <b>false</b> for the same reason: optimistic concurrency is opt-in storage behavior, not
    /// one of the eight contract operations. Flip it after implementing it — and note that the
    /// fixture must also replay
    /// <see cref="DocumentComplianceConfig.OptimisticConcurrencyTypes" />, which is not optional on a
    /// store where the marker alone is not the opt-in.
    /// </para>
    /// </remarks>
    public virtual bool SupportsOptimisticConcurrency => false;

    /// <summary>
    /// Does this store let a document name its concurrency version through its own metadata mapping —
    /// <c>Metadata(m =&gt; m.Version.MapTo(x =&gt; x.Member))</c> — rather than through
    /// <see cref="JasperFx.Metadata.IVersioned" />? Gates the mapped-member facts in
    /// <see cref="GuidOptimisticConcurrencyCompliance{TFixture}" /> (polecat#720).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Separate from <see cref="SupportsOptimisticConcurrency" /> because it is a separate claim. A
    /// store can implement the guard perfectly off the marker interface and still have the mapped
    /// route wired to nothing — which is precisely what polecat#720 was, and what marten#5384
    /// (superseding marten#5372) is. Folding the two flags together would let the whole mapped route
    /// ride in on the marker's green.
    /// </para>
    /// <para>
    /// Default <b>false</b>, and a fixture that leaves it false must say in a comment whether that is
    /// "not built yet" or a deliberate divergence — a store with no metadata-mapping DSL at all has
    /// nothing to bind this to, which is a real answer rather than a gap.
    /// </para>
    /// <para>
    /// A fixture flipping it true must also replay
    /// <see cref="DocumentComplianceConfig.MappedVersionMembers" /> onto its own options, the same way
    /// <see cref="SupportsOptimisticConcurrency" /> requires replaying
    /// <see cref="DocumentComplianceConfig.OptimisticConcurrencyTypes" />.
    /// </para>
    /// </remarks>
    public virtual bool SupportsMappedConcurrencyMember => false;

    /// <summary>
    /// Does this store implement <see cref="Vectors.IDocumentSearchOperations.VectorSearchWithScoresAsync{T}" />,
    /// reached through <see cref="IDocumentReadOperations.Search" />? Gates
    /// <see cref="DocumentSearchCompliance{TFixture}" /> (jasperfx#842).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Default <b>false</b>, and it has to be: <see cref="IDocumentReadOperations.Search" /> carries a
    /// throwing default, so a store that has not implemented search is a store that compiles and
    /// throws — exactly the shape a capability flag is for. Flip it after implementing the member,
    /// and note the fixture must also replay
    /// <see cref="DocumentComplianceConfig.VectorIndexes" />: a vector search reads a DECLARED index,
    /// so a fixture that ignores the declaration fails every fact rather than skipping.
    /// </para>
    /// <para>
    /// ⚠️ <b>A store backed by an APPROXIMATE index should read the filter facts before flipping
    /// this.</b> They assert that a predicate excluding every globally-nearest row still returns the
    /// full limit, which an exact scan gives for free and an HNSW index does not: pgvector applies
    /// the predicate after an index scan bounded by <c>hnsw.ef_search</c>. That is a real difference
    /// between the stores rather than a bug in any of them, and it is why the corpus these facts use
    /// is kept small enough to sit inside any sane bound.
    /// </para>
    /// </remarks>
    public virtual bool SupportsVectorSearch => false;

    /// <summary>
    /// Does this store implement <see cref="Vectors.IDocumentSearchOperations.HybridSearchWithScoresAsync{T}" />?
    /// Gates the hybrid facts of <see cref="DocumentSearchCompliance{TFixture}" />.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="SupportsVectorSearch" /> because the two capabilities genuinely come
    /// apart: hybrid search additionally needs a full-text index, which a store may not have at all
    /// (or may have only for some member types), while vector search needs none. A fixture flipping
    /// this must also replay <see cref="DocumentComplianceConfig.FullTextIndexes" />.
    /// </remarks>
    public virtual bool SupportsHybridSearch => false;

    /// <summary>
    /// Does this store slice documents by tenant within one database — conjoined document tenancy —
    /// and route it through <see cref="IDocumentSessionFactory.LightweightSession(string)" /> /
    /// <see cref="IDocumentSessionFactory.QuerySession(string)" />? Gates
    /// <see cref="DocumentConjoinedTenancyCompliance{TFixture}" /> (jasperfx#898).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Default <b>false</b>, and for two reasons rather than the usual one. The tenant-scoped session
    /// overloads are additive members with throwing defaults, so a store that has not written them is
    /// a store that compiles and throws. And the replay half —
    /// <see cref="DocumentComplianceConfig.ConjoinedDocuments" /> — is not optional on a store where
    /// documents default to single-tenanted, which is all three of them.
    /// </para>
    /// <para>
    /// ⚠️ <b>Read the covariance note on
    /// <see cref="IDocumentSessionFactory.LightweightSession(string)" /> before flipping this.</b> A
    /// store implementing the generic session factory has to write the explicit non-generic forwarder
    /// as well, or the suites reach the throwing default on a store whose tenancy is perfectly
    /// correct.
    /// </para>
    /// </remarks>
    public virtual bool SupportsConjoinedDocuments => false;

    /// <summary>
    /// Does this store offer the two deliberate escapes from tenant scoping — read every tenant's
    /// rows, and read a named set of tenants' rows? Gates the cross-tenant facts of
    /// <see cref="DocumentConjoinedTenancyCompliance{TFixture}" />.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="SupportsConjoinedDocuments" /> because the two genuinely come apart: a
    /// store can scope every read to the session's tenant — which is the whole isolation contract —
    /// and offer no way to deliberately step outside it. Default <b>false</b>; flip it after
    /// implementing <see cref="QueryAllTenantsAsync{T}" /> and <see cref="QueryTenantsAsync{T}" />.
    /// </remarks>
    public virtual bool SupportsCrossTenantQueries => false;

    /// <summary>
    /// Does this store implement <see cref="IDocumentWriteOperations.ForTenant" />, writing to another
    /// tenant inside the session's unit of work? Gates the tenant-scope facts of
    /// <see cref="DocumentConjoinedTenancyCompliance{TFixture}" /> (jasperfx#1202).
    /// </summary>
    /// <remarks>
    /// Default <b>false</b>, because the contract member is new and its default throws. Flip it after the
    /// store's sessions forward the contract member to their own <c>ForTenant</c>.
    /// </remarks>
    public virtual bool SupportsTenantScopedWrites => false;

    /// <summary>
    /// Every <typeparamref name="T" /> in the store, across every tenant — the store's own
    /// <c>AnyTenant</c> escape, executed and materialized.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A seam member because the spelling genuinely differs in kind, not merely in name. Marten
    /// writes it as an <em>element predicate</em> inside the <c>Where</c>
    /// (<c>Query&lt;T&gt;().Where(x =&gt; x.AnyTenant())</c>, recognized by the LINQ parser from the
    /// method's declaring type), while Polecat and Fisher write it as an <em>operator on the
    /// queryable</em> (<c>Query&lt;T&gt;().AnyTenant()</c>). Neither form can be written once: the
    /// predicate form carries the wrong <c>MethodInfo</c> if it is built in shared source, and the
    /// operator form is an extension in each product's own namespace. Same reasoning as
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.HasTagFilter{TTag}" />.
    /// </para>
    /// <para>
    /// Deliberately predicate-free and materialized, on the same reasoning as
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.QueryTableAsync" />: what is
    /// under test is the tenant scope the escape lifts, not any provider's operator set. The moment
    /// this hands back a queryable it starts pinning LINQ surface the library keeps out of scope
    /// permanently.
    /// </para>
    /// </remarks>
    public virtual Task<IReadOnlyList<T>> QueryAllTenantsAsync<T>(
        IDocumentReadOperations session, CancellationToken token) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement QueryAllTenantsAsync, so it cannot run the cross-tenant document compliance facts.");

    /// <summary>
    /// Every <typeparamref name="T" /> belonging to any of <paramref name="tenantIds" /> — the
    /// store's own <c>TenantIsOneOf</c> escape, executed and materialized.
    /// </summary>
    /// <inheritdoc cref="QueryAllTenantsAsync{T}" path="/remarks" />
    public virtual Task<IReadOnlyList<T>> QueryTenantsAsync<T>(
        IDocumentReadOperations session, string[] tenantIds, CancellationToken token) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement QueryTenantsAsync, so it cannot run the cross-tenant document compliance facts.");

    /// <summary>
    /// Does this store implement <see cref="IDocumentStoreDiagnostics" />? Gates
    /// <see cref="DocumentStoreDiagnosticsCompliance{TFixture}" /> (jasperfx#870).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A new seam, and deliberately so rather than a hole in the session contract: the diagnostics
    /// surface is a <em>separate</em> contract — the one a console reaches through DI, by type name and
    /// raw JSON — so there is nothing on <see cref="Sessions" /> it could be reached through. Flip this
    /// and override <see cref="DocumentDiagnostics" /> together.
    /// </para>
    /// <para>
    /// The suite writes its setup data through <see cref="Sessions" /> and reads it back through
    /// <see cref="DocumentDiagnostics" />, so the two must be views of the same store.
    /// </para>
    /// </remarks>
    public virtual bool SupportsDocumentDiagnostics => false;

    /// <summary>
    /// True in a store that accepts <see cref="DateOnly" /> document identities, raw and wrapped by a strong-typed
    /// identifier (jasperfx#1453 phase 2). Gates <see cref="DateOnlyIdDocumentCompliance{TFixture}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>. Accept <see cref="DateOnly" /> wherever the store checks an identity type
    /// (<see cref="DocumentIdentity.ValidIdTypes" />, <c>StrongTypedIdResolver.SupportedInnerTypes</c>), store it in a
    /// native date column with an assigned (never generated) identity, and use <see cref="DocumentIdentity.FormatId" />
    /// and <see cref="DocumentIdentity.ParseId" /> wherever the id is text. Then flip this.
    /// </remarks>
    public virtual bool SupportsDateOnlyIds => false;

    /// <summary>
    /// True in a store that implements <see cref="IBinaryDocument" /> (marten#6351): the payload of a document
    /// implementing it is stored outside the JSON body and put back on the document on every load. Gates
    /// <see cref="BinaryDocumentCompliance{TFixture}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>. The suite only observes behavior through the document, so it cannot tell a
    /// separate binary column from bytes kept in the JSON; each store asserts its own column and its serializers'
    /// exclusion in its own tests.
    /// </remarks>
    public virtual bool SupportsBinaryDocuments => false;

    /// <summary>
    /// The store's <see cref="IDocumentStoreDiagnostics" />, over the store <see cref="Sessions" /> opens.
    /// </summary>
    public virtual IDocumentStoreDiagnostics DocumentDiagnostics
        => throw new NotSupportedException(
            $"{GetType().FullName} does not expose IDocumentStoreDiagnostics, so it cannot run the document diagnostics compliance facts.");

    /// <summary>
    /// Can this store's <see cref="IDocumentStoreDiagnostics" /> apply
    /// <see cref="DocumentQueryOptions.Where" /> and <see cref="DocumentQueryOptions.OrderBy" />?
    /// </summary>
    /// <remarks>
    /// Not a skip gate in the usual sense. Left <b>false</b>, the criteria facts are replaced by the
    /// refusal fact — a store without predicate support must throw
    /// <see cref="DocumentCriteriaNotSupportedException" /> rather than return the unfiltered page, and
    /// that is asserted, not skipped. Flip it once the store applies them (jasperfx#869).
    /// </remarks>
    public virtual bool SupportsDocumentDiagnosticCriteria => false;

    /// <summary>
    /// Does this store's <see cref="IDocumentStoreDiagnostics" /> honour
    /// <see cref="DocumentQueryOptions.AllTenants" /> (jasperfx#928)?
    /// </summary>
    /// <remarks>
    /// A fork, like <see cref="SupportsDocumentDiagnosticCriteria" />. Left <b>false</b> on a store with
    /// <see cref="SupportsConjoinedDocuments" />, the suite asserts that an all-tenants read is
    /// <b>refused</b> with <see cref="DocumentCriteriaNotSupportedException" /> — returning the default
    /// tenant's rows as though they were every tenant's is the one wrong answer. Flip it once the store
    /// reads every tenant and the all-tenants facts run instead.
    /// </remarks>
    public virtual bool SupportsDocumentDiagnosticAllTenants => false;

    /// <summary>
    /// Does this store's <see cref="IDocumentStoreDiagnostics" /> honour
    /// <see cref="DocumentQueryOptions.OrderByMetadata" /> (jasperfx#1058)? Gates the metadata-ordering
    /// facts, so a store that has not implemented it yet keeps a green suite when it moves to a JasperFx
    /// that has the member. Flip it with the implementation.
    /// </summary>
    public virtual bool SupportsDocumentMetadataOrdering => false;

    /// <summary>
    /// Does this store implement <see cref="IDocumentStoreDiagnosticsWriter" />? Gates the write facts
    /// of <see cref="DocumentStoreDiagnosticsCompliance{TFixture}" />. Flip this and override
    /// <see cref="DocumentDiagnosticsWriter" /> together.
    /// </summary>
    public virtual bool SupportsDocumentDiagnosticWrites => false;

    /// <summary>
    /// The store's <see cref="IDocumentStoreDiagnosticsWriter" />, over the store <see cref="Sessions" />
    /// opens.
    /// </summary>
    public virtual IDocumentStoreDiagnosticsWriter DocumentDiagnosticsWriter
        => throw new NotSupportedException(
            $"{GetType().FullName} does not expose IDocumentStoreDiagnosticsWriter, so it cannot run the document diagnostics write facts.");

    /// <summary>
    /// Does this store's <see cref="IDocumentStoreDiagnostics.DocumentTypesAsync" /> populate
    /// <see cref="DocumentTypeRef.IsSoftDeleted" /> (jasperfx#1070)? Gates the delete-style fact, so a store
    /// that has not implemented it yet keeps a green suite when it moves to a JasperFx that has the member.
    /// Flip it with the implementation.
    /// </summary>
    public virtual bool ReportsDocumentDeleteStyle => false;

    /// <summary>
    /// Does this store's <see cref="DocumentDiagnosticsWriter" /> implement
    /// <see cref="IDocumentStoreDiagnosticsWriter.PreviewDocumentJsonAsync" /> (jasperfx#1071)? Gates the
    /// preview facts. Flip it with the implementation.
    /// </summary>
    public virtual bool SupportsDocumentWritePreview => false;

    /// <summary>
    /// Does this store's <see cref="DocumentDiagnosticsWriter" /> implement
    /// <see cref="IDocumentStoreDiagnosticsWriter.UndeleteDocumentAsync" /> (jasperfx#1059)? Gates the
    /// undelete facts, so a store that has not implemented it yet keeps a green suite when it moves to a
    /// JasperFx that has the member. Flip it with the implementation.
    /// </summary>
    public virtual bool SupportsDocumentUndelete => false;

    /// <summary>
    /// Does this store refuse a <see cref="DocumentQueryOptions.CorrelationId" />,
    /// <see cref="DocumentQueryOptions.CausationId" /> or <see cref="DocumentQueryOptions.LastModifiedBy" />
    /// filter on a type that does not capture the column (jasperfx#1077)? Gates that fact; flip it with the
    /// implementation.
    /// </summary>
    public virtual bool RefusesUncapturedMetadataFilters => false;

    /// <summary>
    /// Does this store implement <see cref="IDocumentStoreDiagnostics.ExplainDocumentQueryAsync" />
    /// (jasperfx#1078)? Gates the explain facts; flip it with the implementation.
    /// </summary>
    public virtual bool SupportsDocumentQueryExplain => false;

    /// <summary>
    /// Does this store implement <see cref="IDocumentStoreDiagnostics.DescribeIndexUsageAsync" /> (jasperfx#1319),
    /// and replay <see cref="DocumentComplianceConfig.Indexes" />? Gates
    /// <see cref="DocumentIndexUsageCompliance{TFixture}" />; flip it with the implementation.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: the member's default answers null, "this store cannot report index
    /// usage", which is what a store that predates it says.
    /// </remarks>
    public virtual bool SupportsDocumentIndexUsage => false;

    /// <summary>
    /// Does this fixture replay <see cref="DocumentComplianceConfig.SoftDeletedDocuments" />? Gates the
    /// soft-delete facts of <see cref="DocumentStoreDiagnosticsCompliance{TFixture}" />.
    /// </summary>
    /// <remarks>
    /// Every current store supports soft deletes; the flag exists because no fixture replayed the
    /// declaration before jasperfx#870, and a fixture that does not replay it would fail those facts for
    /// a wiring reason.
    /// </remarks>
    public virtual bool SupportsSoftDeletedDocuments => false;

    /// <summary>
    /// Does this store implement the soft-delete seam — <see cref="QuerySoftDeletedAsync{T}" />,
    /// <see cref="UndoDeleteWhere{T}" /> and <see cref="HardDeleteWhere{T}" /> — and replay
    /// <see cref="DocumentComplianceConfig.SoftDeletedDocuments" />? Gates
    /// <see cref="SoftDeleteCompliance{TFixture}" /> (jasperfx#785). Default <b>false</b>: implement the
    /// three members, flip the flag.
    /// </summary>
    public virtual bool SupportsSoftDeleteOperators => false;

    /// <summary>
    /// Does loading a soft-deleted document <em>by id</em> answer null, as a query does? Default <b>true</b>.
    /// </summary>
    /// <remarks>
    /// The one place the stores were found to diverge after #785 shipped. Marten's load by id has never
    /// applied the soft-delete filter: it returns the row, with <see cref="JasperFx.Metadata.ISoftDeleted" />
    /// members reporting it deleted, and documents that as how the marker interface is meant to be read.
    /// Changing that would break every application relying on it, so the suite pins each store's own
    /// documented answer instead of skipping the facts: true asserts the load is null, false asserts the
    /// document comes back flagged deleted. Queries and counts exclude soft-deleted rows either way.
    /// </remarks>
    public virtual bool LoadExcludesSoftDeletedDocuments => true;

    /// <summary>
    /// Run <paramref name="filter" /> through the store's own soft-delete marker method — Marten's
    /// <c>x =&gt; x.IsDeleted()</c>, say — in exactly one <c>Where()</c> over
    /// <c>session.Query&lt;T&gt;()</c>, and return every match.
    /// </summary>
    /// <remarks>
    /// A seam rather than a shared expression because each store's parser recognizes the marker by its
    /// declaring type (see <see cref="SoftDeleteFilter" />). Do no filtering of your own: the parser is
    /// what is under test, including its refusal of an operator against a type that is not soft-deleted.
    /// </remarks>
    public virtual Task<IReadOnlyList<T>> QuerySoftDeletedAsync<T>(
        IDocumentReadOperations session, SoftDeleteFilter filter, CancellationToken token) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement QuerySoftDeletedAsync, so it cannot run the soft-delete compliance facts.");

    /// <summary>
    /// Queue the store's own <c>UndoDeleteWhere&lt;T&gt;(predicate)</c> on <paramref name="session" />, to
    /// commit with its next <c>SaveChangesAsync</c>. Not on the session contract (jasperfx#647).
    /// </summary>
    public virtual void UndoDeleteWhere<T>(IDocumentSessionOperations session, Expression<Func<T, bool>> predicate)
        where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement UndoDeleteWhere, so it cannot run the soft-delete compliance facts.");

    /// <summary>
    /// Queue the store's own <c>HardDeleteWhere&lt;T&gt;(predicate)</c> on <paramref name="session" />: a
    /// removal that ignores the soft-delete mapping, to commit with its next <c>SaveChangesAsync</c>.
    /// </summary>
    public virtual void HardDeleteWhere<T>(IDocumentSessionOperations session, Expression<Func<T, bool>> predicate)
        where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement HardDeleteWhere, so it cannot run the soft-delete compliance facts.");

    /// <summary>
    /// Does this store copy a session's tracking metadata onto a document implementing
    /// <see cref="JasperFx.Metadata.ITracked" /> when it is saved? Gates the tracking facts of
    /// <see cref="DocumentMetadataCompliance{TFixture}" /> (jasperfx#785).
    /// </summary>
    public virtual bool SupportsTrackedDocuments => false;

    /// <summary>
    /// Set the correlation id, causation id and user name a session stamps onto what it saves.
    /// </summary>
    /// <remarks>
    /// The default works for any session that implements <see cref="IMetadataContext" />, which is how
    /// every current store exposes them. Override it only for a session that spells them differently.
    /// </remarks>
    public virtual void SetSessionMetadata(IDocumentSessionOperations session, string? correlationId,
        string? causationId, string? userName)
    {
        if (session is not IMetadataContext context)
        {
            throw new NotSupportedException(
                $"{session.GetType().FullName} does not implement IMetadataContext; override {nameof(SetSessionMetadata)} in {GetType().FullName}.");
        }

        context.CorrelationId = correlationId;
        context.CausationId = causationId;
        context.CurrentUserName = userName;
    }

    /// <summary>
    /// Does this fixture replay <see cref="DocumentComplianceConfig.SubClasses" />? Gates the hierarchy
    /// facts of <see cref="DocumentStoreDiagnosticsCompliance{TFixture}" />, on the same reasoning as
    /// <see cref="SupportsSoftDeletedDocuments" />.
    /// </summary>
    public virtual bool SupportsDocumentHierarchies => false;

    // ------------------------------------------------------------ jasperfx#1474: patching

    /// <summary>
    /// Does this store implement <see cref="IPatchExpression{T}" /> patching, reached through <see cref="Patch{T}" />
    /// and <see cref="PatchWhere{T}" />? Gates <see cref="PatchingCompliance{TFixture}" /> (jasperfx#1474).
    /// </summary>
    /// <remarks>
    /// Default <b>false</b>. Patching is not on the session contract — the contract's own remarks list it as
    /// deliberately left out — but all three stores hand back the shared <see cref="IPatchExpression{T}" />, so the
    /// only thing a store has to supply is how a session starts a patch. Implement the two members and flip this.
    /// </remarks>
    public virtual bool SupportsPatching => false;

    /// <summary>
    /// Does this store translate the element-predicate overloads of <see cref="IPatchExpression{T}" /> —
    /// <c>AppendIfNotExists(..., predicate)</c>, <c>InsertIfNotExists(..., predicate, ...)</c> and
    /// <c>Remove(..., predicate, ...)</c>? Gates those facts of <see cref="PatchingCompliance{TFixture}" />.
    /// </summary>
    /// <remarks>
    /// Default <b>false</b>. Separate from <see cref="SupportsPatching" /> because a store can patch everything else
    /// and still refuse these: Polecat's <c>JSON_MODIFY</c> translation throws <see cref="NotSupportedException" /> for
    /// all three today, since the predicate has to become a search over the JSON array.
    /// </remarks>
    public virtual bool SupportsPatchingByElementPredicate => false;

    /// <summary>
    /// Does a patch <c>Remove(...)</c> from an array member the stored document does not have leave the document
    /// unchanged — the member still absent, everything else as it was? Gates those facts of
    /// <see cref="PatchingCompliance{TFixture}" /> (jasperfx#1498).
    /// </summary>
    /// <remarks>
    /// Default <b>false</b>, so a store that patches today is not broken by the facts arriving. Marten (marten#6407)
    /// and Polecat (polecat#1267) behave this way and flip it. Before those fixes Marten failed the update with a NULL
    /// <c>data</c> column and Polecat wrote an empty array where there was none. Fisher rebuilds the array from
    /// <c>json_each</c> and falls back to <c>json_array()</c>, so it still writes <c>[]</c> into the absent member.
    /// </remarks>
    public virtual bool PatchRemoveLeavesAnAbsentMemberAbsent => false;

    /// <summary>
    /// Does the element-predicate form of a patch <c>Remove(...)</c> honour <see cref="RemoveAction" /> as the value
    /// form does — <see cref="RemoveAction.RemoveFirst" /> (the default) takes only the first match,
    /// <see cref="RemoveAction.RemoveAll" /> every match? Gates that fact of <see cref="PatchingCompliance{TFixture}" />
    /// (marten#6406).
    /// </summary>
    /// <remarks>
    /// Default <b>false</b>, so a store that removed every match whatever the action, as all of them did before
    /// marten#6406, is not broken by the fact arriving. Flip it once the store honours the action. Also needs
    /// <see cref="SupportsPatchingByElementPredicate" />.
    /// </remarks>
    public virtual bool PatchRemoveByPredicateHonoursRemoveAction => false;

    /// <summary>
    /// Start a patch of the one <typeparamref name="T" /> whose identity is <paramref name="id" />, queued on
    /// <paramref name="session" /> to commit with its next <c>SaveChangesAsync</c> — the store's own
    /// <c>session.Patch&lt;T&gt;(id)</c>. <paramref name="id" /> is a <see cref="Guid" />, <see cref="string" />,
    /// <see cref="int" /> or <see cref="long" />.
    /// </summary>
    /// <remarks>
    /// A seam because every store spells the entry point on its own session type (an extension method on Marten and
    /// Polecat, a session member on Fisher), with an overload per identity type.
    /// </remarks>
    public virtual IPatchExpression<T> Patch<T>(IDocumentSessionOperations session, object id) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement Patch, so it cannot run the patching compliance facts.");

    /// <summary>
    /// Start a patch of every <typeparamref name="T" /> matching <paramref name="filter" /> — the store's own
    /// <c>session.Patch&lt;T&gt;(filter)</c> — queued on <paramref name="session" />.
    /// </summary>
    public virtual IPatchExpression<T> PatchWhere<T>(IDocumentSessionOperations session,
        Expression<Func<T, bool>> filter) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement PatchWhere, so it cannot run the patching compliance facts.");

    /// <summary>
    /// The key a document member is stored under in this store's JSON, for the <see cref="IPatchExpression{T}" />
    /// members that take a name rather than an expression (<c>Set(name, ...)</c>, <c>Delete(name)</c>,
    /// <c>Rename(oldName, ...)</c>). Default: the member name as is.
    /// </summary>
    /// <remarks>
    /// Those members address the stored key, not the C# member, and the stores' default casings differ (Marten and
    /// Polecat store member names as is, Fisher stores them camelCased). Override this to apply the store's own
    /// naming policy.
    /// </remarks>
    public virtual string StoredMemberName(string memberName) => memberName;

    // ------------------------------------------------------------ jasperfx#1471: identities

    /// <summary>
    /// Does this store accept strong-typed identifiers wrapping <see cref="int" />, <see cref="long" /> and
    /// <see cref="string" />, and assign the numeric ones on <c>Store</c>? Gates
    /// <see cref="StrongTypedDocumentIdCompliance{TFixture}" /> (jasperfx#1471).
    /// </summary>
    /// <remarks>
    /// Default <b>false</b>. A <see cref="Guid" /> wrapper is already part of
    /// <see cref="DocumentLoadAndStoreCompliance{TFixture}" />, ungated; the other three backings are their own suite
    /// so a store that has not built them keeps a green load-and-store suite. The fixture must replay
    /// <see cref="DocumentComplianceConfig.ValueTypes" />.
    /// </remarks>
    public virtual bool SupportsStrongTypedNumericAndStringIds => false;

    /// <summary>
    /// Does this store assign an <see cref="int" /> or <see cref="long" /> identity left at zero when the document is
    /// stored (HiLo on every current store)? Gates the numeric facts of
    /// <see cref="DocumentIdentityAssignmentCompliance{TFixture}" />. Default <b>false</b>.
    /// </summary>
    public virtual bool SupportsNumericIdentityAssignment => false;

    /// <summary>
    /// The exception type this store raises when a document is loaded by an identity of a type it is not keyed by —
    /// the wrapped primitive instead of the strong-typed identifier, say (Marten's
    /// <c>DocumentIdTypeMismatchException</c>). <see langword="null" />, the default, skips the facts asserting it
    /// (jasperfx#1471).
    /// </summary>
    /// <remarks>
    /// There is no shared type for this failure, and a store may own its exception hierarchy (Marten's all derive from
    /// <c>MartenException</c>), so the store names it — the same reasoning as <c>ComplianceExceptionKind</c> on the
    /// event side. Null skips rather than loosening the assertion to "something threw".
    /// </remarks>
    public virtual Type? DocumentIdTypeMismatchExceptionType => null;

    /// <summary>
    /// jasperfx#1469: the exception a commit raises for an <see cref="IDocumentWriteOperations.Update{T}" /> of a
    /// document that does not exist. There is no lifted JasperFx type for this one, so each store names its own:
    /// Marten's <c>NonExistentDocumentException</c>. The default, <see cref="InvalidOperationException" />, is what
    /// Weasel's closed-shape update and the in-memory store raise when the store supplies nothing of its own.
    /// </summary>
    public virtual Type NonExistentDocumentExceptionType => typeof(InvalidOperationException);

    /// <summary>
    /// jasperfx#1469: does this store's session implement the shared
    /// <see cref="IDocumentSessionOperations.AddSaveListener" /> rather than leaving the contract's refusing default?
    /// Gates the save-listener facts of <see cref="DocumentWriteContractCompliance{TFixture}" />. Default
    /// <b>false</b>, because the default throws.
    /// </summary>
    public virtual bool SupportsSharedSaveListeners => false;

    /// <summary>
    /// jasperfx#1469: does this store's session implement the shared
    /// <see cref="IDocumentWriteOperations.AddTransactionParticipant(IDbTransactionParticipant)" /> rather than
    /// leaving the contract's refusing default? Gates the transaction-participant facts of
    /// <see cref="DocumentWriteContractCompliance{TFixture}" />. Default <b>false</b>, because the default throws.
    /// </summary>
    public virtual bool SupportsSharedTransactionParticipants => false;

    public virtual ValueTask InitializeAsync() => default;

    public virtual ValueTask DisposeAsync() => default;
}
