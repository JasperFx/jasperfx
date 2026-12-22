#nullable enable

using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// The asynchronous LINQ terminators the shared LINQ suites need beyond the four the document contract carries
/// (<c>ToListAsync</c>, <c>FirstOrDefaultAsync</c>, <c>CountAsync</c>, <c>AnyAsync</c>) — jasperfx#1473.
/// </summary>
/// <remarks>
/// <para>
/// A seam rather than a contract change. Every store already has each of these as an extension method in its own
/// namespace (<c>Marten.QueryableExtensions</c>, <c>Polecat.Linq</c>, <c>Fisher.Linq</c>), with the same names and the
/// same shapes, and none of them may be called synchronously: Marten 10 throws on synchronous enumeration. Shared
/// source cannot name a store's namespace, so a store hands its terminators over through
/// <see cref="DocumentStorageComplianceFixture.LinqTerminators" />. Each override is a one-line forward.
/// </para>
/// <para>
/// Do nothing in an override but call the store's own operator: what is under test is that operator, including the
/// exception it throws for <c>First</c> over no rows or <c>Single</c> over two.
/// </para>
/// </remarks>
public abstract class ComplianceLinqTerminators
{
    public abstract Task<T> FirstAsync<T>(IQueryable<T> queryable, CancellationToken token);

    public abstract Task<T> SingleAsync<T>(IQueryable<T> queryable, CancellationToken token);

    public abstract Task<T?> SingleOrDefaultAsync<T>(IQueryable<T> queryable, CancellationToken token);

    public abstract Task<long> LongCountAsync<T>(IQueryable<T> queryable, CancellationToken token);

    public abstract Task<TResult> SumAsync<T, TResult>(IQueryable<T> queryable, Expression<Func<T, TResult>> selector,
        CancellationToken token) where TResult : notnull;

    public abstract Task<TResult> MinAsync<T, TResult>(IQueryable<T> queryable, Expression<Func<T, TResult>> selector,
        CancellationToken token) where TResult : notnull;

    public abstract Task<TResult> MaxAsync<T, TResult>(IQueryable<T> queryable, Expression<Func<T, TResult>> selector,
        CancellationToken token) where TResult : notnull;

    public abstract Task<double> AverageAsync<T, TMember>(IQueryable<T> queryable,
        Expression<Func<T, TMember>> selector, CancellationToken token);

    /// <summary>
    /// Only called when <see cref="DocumentStorageComplianceFixture.SupportsLinqLast" /> is true.
    /// </summary>
    public virtual Task<T> LastAsync<T>(IQueryable<T> queryable, CancellationToken token)
        => throw new NotSupportedException($"{GetType().FullName} does not implement LastAsync.");

    /// <summary>
    /// Only called when <see cref="DocumentStorageComplianceFixture.SupportsLinqLast" /> is true.
    /// </summary>
    public virtual Task<T?> LastOrDefaultAsync<T>(IQueryable<T> queryable, CancellationToken token)
        => throw new NotSupportedException($"{GetType().FullName} does not implement LastOrDefaultAsync.");
}
