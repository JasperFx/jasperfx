using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Documents;

namespace JasperFx.Events.ComplianceTests;

public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// Does the store run one query in every database it is backed by and flatten the results — Marten's,
    /// Polecat's and Fisher's <c>Advanced.QueryAcrossAllDatabasesAsync</c>? Gates those facts of
    /// <see cref="MultiDatabaseTenancyCompliance{TFixture,TOperations,TQuerySession}" /> (jasperfx#1488). Default
    /// <b>false</b>.
    /// </summary>
    public virtual bool SupportsQueryAcrossAllDatabases => false;

    /// <summary>
    /// Run <paramref name="query" /> once per database and return every database's results, each database's kept
    /// together. Forwards to the store's own <c>Advanced.QueryAcrossAllDatabasesAsync</c>.
    /// </summary>
    /// <param name="query">
    /// Handed a read session on one database and that database's <see cref="IEventDatabase.Identifier" />.
    /// </param>
    /// <param name="maxParallelism">How many databases may be queried at once. Below one is refused.</param>
    /// <param name="tenantIds">
    /// Null for every database. Otherwise only the databases those tenants live in, each session scoped to the
    /// named tenants; a tenant the store does not know is refused with <c>UnknownTenantIdException</c>.
    /// </param>
    /// <remarks>
    /// A seam rather than a contract member because each store declares the operation on its own advanced
    /// surface, typed to its own session and database classes. The session is handed on as the shared
    /// <see cref="IDocumentReadOperations" />, which every store's query session implements.
    /// </remarks>
    public virtual Task<IReadOnlyList<T>> QueryAcrossAllDatabasesAsync<T>(
        Func<IDocumentReadOperations, string, CancellationToken, Task<IReadOnlyList<T>>> query,
        int maxParallelism, string[]? tenantIds, CancellationToken token)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement QueryAcrossAllDatabasesAsync (jasperfx#1488).");
}
