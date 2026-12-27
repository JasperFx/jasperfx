using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// A batched document query, adapted from the store's own batch type (jasperfx#1522). Every read is queued and
/// answers nothing until <see cref="ExecuteAsync" /> runs, which executes them together.
/// </summary>
/// <remarks>
/// <para>
/// Each store declares its own batch on its own session (Marten's and Polecat's <c>IBatchedQuery</c>, Fisher's
/// equivalent), so the document suites reach it through
/// <see cref="DocumentStorageComplianceFixture.CreateDocumentBatch" />. The members are the reads every store's batch
/// offers. An adapter is one forward per member:
/// </para>
/// <code>
/// public Task&lt;T?&gt; Load&lt;T&gt;(object id) where T : class =&gt; id switch
/// {
///     Guid guid =&gt; _batch.Load&lt;T&gt;(guid),
///     string text =&gt; _batch.Load&lt;T&gt;(text),
///     _ =&gt; throw new ArgumentOutOfRangeException(nameof(id))
/// };
/// </code>
/// <para>
/// Ids are passed as <see cref="object" /> and are a <see cref="Guid" />, <see cref="string" />, <see cref="int" /> or
/// <see cref="long" />, as with <see cref="DocumentStorageComplianceFixture.Patch{T}" />.
/// </para>
/// </remarks>
public interface IComplianceDocumentBatch
{
    /// <summary>
    /// Queue a load by identity: the store's <c>batch.Load&lt;T&gt;(id)</c>.
    /// </summary>
    Task<T?> Load<T>(object id) where T : class;

    /// <summary>
    /// Queue a load of several identities: the store's <c>batch.LoadMany&lt;T&gt;(ids)</c>.
    /// </summary>
    Task<IReadOnlyList<T>> LoadMany<T>(params object[] ids) where T : class;

    /// <summary>
    /// Queue a query: the store's <c>batch.Query&lt;T&gt;().Where(filter).ToList()</c>.
    /// </summary>
    Task<IReadOnlyList<T>> Query<T>(Expression<Func<T, bool>> filter) where T : class;

    /// <summary>
    /// Queue a query for the first match or nothing: the store's
    /// <c>batch.Query&lt;T&gt;().Where(filter).FirstOrDefault()</c>.
    /// </summary>
    Task<T?> FirstOrDefault<T>(Expression<Func<T, bool>> filter) where T : class;

    /// <summary>
    /// Execute every queued read in one round trip, completing the tasks the queuing members returned.
    /// </summary>
    Task ExecuteAsync(CancellationToken token);
}
