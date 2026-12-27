using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Documents;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1534, group 2: one query over every tenant in every database, under conjoined tenancy.

public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// Does a query across all databases read every tenant co-located in each database, when documents and events are
    /// conjoined? Gates the conjoined facts of
    /// <see cref="MultiDatabaseTenancyCompliance{TFixture,TOperations,TQuerySession}" /> (jasperfx#1534). Default
    /// <b>false</b>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Saying true is a commitment to three things beyond <see cref="SupportsQueryAcrossAllDatabases" />: build a store
    /// with several tenants in one database (two tenants sharing a value of
    /// <see cref="ComplianceStoreConfig.TenantDatabases" />, alongside
    /// <see cref="ComplianceStoreConfig.ConjoinedEventTenancy" />), honour
    /// <see cref="ComplianceStoreConfig.AllDocumentsConjoined" />, and implement
    /// <see cref="QueryAllTenantsAcrossDatabasesAsync{T}" /> and <see cref="QueryTenantsAcrossDatabasesAsync{T}" />.
    /// </para>
    /// <para>
    /// The session <see cref="QueryAcrossAllDatabasesAsync{T}" /> hands over reads every tenant in its database, or only
    /// the named ones when tenant ids are given. Marten, Polecat and Fisher each kept those facts by hand
    /// (<c>query_across_all_databases</c>).
    /// </para>
    /// </remarks>
    public virtual bool SupportsQueryAcrossConjoinedTenants => false;

    /// <summary>
    /// Every <typeparamref name="T" /> the session can see, through the store's own <c>AnyTenant</c> escape — Marten's
    /// <c>Query&lt;T&gt;().Where(x =&gt; x.AnyTenant())</c>, Polecat's and Fisher's <c>Query&lt;T&gt;().AnyTenant()</c> —
    /// executed and materialized. Called on the session a query across all databases hands over.
    /// </summary>
    /// <remarks>
    /// A seam for the reason
    /// <see cref="DocumentStorageComplianceFixture.QueryAllTenantsAsync{T}" /> is one: the two spellings differ in
    /// kind, and neither can be written in shared source.
    /// </remarks>
    public virtual Task<IReadOnlyList<T>> QueryAllTenantsAcrossDatabasesAsync<T>(IDocumentReadOperations session,
        CancellationToken token) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement QueryAllTenantsAcrossDatabasesAsync (jasperfx#1534).");

    /// <summary>
    /// Every <typeparamref name="T" /> belonging to any of <paramref name="tenantIds" />, through the store's own
    /// <c>TenantIsOneOf</c> escape, executed and materialized. Called on the session a query across all databases hands
    /// over.
    /// </summary>
    /// <inheritdoc cref="QueryAllTenantsAcrossDatabasesAsync{T}" path="/remarks" />
    public virtual Task<IReadOnlyList<T>> QueryTenantsAcrossDatabasesAsync<T>(IDocumentReadOperations session,
        string[] tenantIds, CancellationToken token) where T : notnull
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement QueryTenantsAcrossDatabasesAsync (jasperfx#1534).");
}
