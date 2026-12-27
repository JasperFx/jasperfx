#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// Base class of the shared LINQ suites (jasperfx#1473): the tests Marten, Polecat and Fisher used to keep in step by
/// hand, following Marten issue numbers one for one.
/// </summary>
/// <remarks>
/// <para>
/// Everything runs through <see cref="IDocumentReadOperations.Query{T}" /> and the contract's own terminators, plus
/// <see cref="DocumentStorageComplianceFixture.LinqTerminators" /> for the terminators the contract does not carry.
/// Many facts use LINQ to Objects as the oracle, as the stores' own ports do: the query runs against the store and
/// against the seeded documents in memory, and the two answers must agree.
/// </para>
/// <para>
/// Only behaviour two or more stores already test belongs in these suites. SQL-shape and expression-parsing tests,
/// PostgreSQL-only operators (full text, JSONB containment, jsonpath) and store-only APIs (<c>Include</c>,
/// <c>Stats</c>, paged lists, compiled queries, raw JSON) stay in each store.
/// </para>
/// <para>
/// Written in .NET query syntax, so for the Kotlin/JVM port these suites need a translation into its property-path DSL
/// rather than a port: they are the behavioural reference, not something it runs.
/// </para>
/// </remarks>
public abstract class LinqComplianceSuite<TFixture> : DocumentStorageComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static readonly Action<DocumentComplianceConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_linq";
        config.AddDocumentType<ComplianceLinqTarget>();
        config.AddDocumentType<ComplianceLinqCustomer>();
        config.AddDocumentType<ComplianceLinqOrder>();
        config.AddDocumentType<ComplianceLinqItem>();
        config.AddDocumentType<ComplianceIndexedDocument>();
    };

    protected override Action<DocumentComplianceConfig> Configuration => _configuration;

    /// <summary>
    /// The store's own asynchronous terminators. Call <see cref="RequireTerminators" /> first.
    /// </summary>
    protected ComplianceLinqTerminators Terminators => theFixture.LinqTerminators;

    /// <summary>
    /// Skip unless the store exposes <see cref="DocumentStorageComplianceFixture.LinqTerminators" />.
    /// </summary>
    protected void RequireTerminators()
        => Assert.SkipUnless(theFixture.SupportsLinqTerminators,
            $"{typeof(TFixture).Name} does not expose its LINQ terminators (SupportsLinqTerminators)");

    /// <summary>
    /// Skip unless <paramref name="supported" />, naming the flag in the skip reason.
    /// </summary>
    protected static void Require(bool supported, string flagName)
        => Assert.SkipUnless(supported, $"{typeof(TFixture).Name} does not claim {flagName}");

    /// <summary>
    /// Store the documents in one session and return them, for use as the LINQ to Objects oracle.
    /// </summary>
    protected async Task<IReadOnlyList<T>> SeedAsync<T>(params T[] documents) where T : notnull
    {
        await PersistAsync(documents).ConfigureAwait(false);
        return documents;
    }

    /// <summary>
    /// Run <paramref name="query" /> over <c>Query&lt;T&gt;()</c> in a fresh query session.
    /// </summary>
    protected async Task<IReadOnlyList<TResult>> QueryAsync<T, TResult>(Func<IQueryable<T>, IQueryable<TResult>> query)
        where T : notnull
    {
        await using var session = QuerySession();
        return await query(session.Query<T>()).ToListAsync(Cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// Run <paramref name="query" /> against the store and against <paramref name="seed" /> through LINQ to Objects,
    /// and assert the two return the same rows in the same order.
    /// </summary>
    protected async Task ShouldMatchLinqToObjectsAsync<T, TResult>(IEnumerable<T> seed,
        Func<IQueryable<T>, IQueryable<TResult>> query, string? description = null) where T : notnull
    {
        var expected = query(seed.AsQueryable()).ToList();
        var actual = await QueryAsync(query).ConfigureAwait(false);

        actual.ShouldBe(expected, description);
    }

    /// <summary>
    /// As <see cref="ShouldMatchLinqToObjectsAsync{T,TResult}" />, ignoring the order of the rows — for a query with no
    /// ordering, where any order is a correct answer.
    /// </summary>
    protected async Task ShouldMatchLinqToObjectsIgnoringOrderAsync<T, TResult>(IEnumerable<T> seed,
        Func<IQueryable<T>, IQueryable<TResult>> query, string? description = null) where T : notnull
    {
        var expected = query(seed.AsQueryable()).ToList();
        var actual = await QueryAsync(query).ConfigureAwait(false);

        actual.ShouldBe(expected, ignoreOrder: true, customMessage: description);
    }

    /// <summary>
    /// Assert the store refuses <paramref name="query" /> with <see cref="BadLinqExpressionException" />. Skips on a store
    /// that does not claim <see cref="DocumentStorageComplianceFixture.RefusesUntranslatableLinqExpressions" />.
    /// </summary>
    protected async Task ShouldBeRefusedAsync<T, TResult>(Func<IQueryable<T>, IQueryable<TResult>> query)
        where T : notnull
    {
        Require(theFixture.RefusesUntranslatableLinqExpressions, nameof(DocumentStorageComplianceFixture.RefusesUntranslatableLinqExpressions));

        await using var session = QuerySession();
        await Should.ThrowAsync<BadLinqExpressionException>(
            async () => await query(session.Query<T>()).ToListAsync(Cancellation).ConfigureAwait(false));
    }
}
