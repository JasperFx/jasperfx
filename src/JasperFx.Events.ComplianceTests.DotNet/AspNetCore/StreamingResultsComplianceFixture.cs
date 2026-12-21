using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace JasperFx.Events.ComplianceTests.DotNet;

#region Streaming documents, events and aggregate

/// <summary>A plain document, with no revision, for the StreamOne / StreamMany / paging facts.</summary>
public class ComplianceStreamedIssue
{
    public Guid Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public int Number { get; set; }
    public bool IsOpen { get; set; }
}

/// <summary>
/// A document the store must register as numerically revisioned, mapping <see cref="Version" /> to its revision, so
/// <c>StreamOne</c> has a version to put in an ETag. Each store spells that registration its own way (Marten
/// <c>UseNumericRevisions</c>, Fisher's revision member), and a plain document carries no version by default in every
/// store, which is why the ETag facts use this type.
/// </summary>
public class ComplianceRevisionedIssue
{
    public Guid Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public int Version { get; set; }
}

public record ComplianceVoyageStarted(string Ship);

public record ComplianceLegSailed(int Miles);

/// <summary>The aggregate the StreamAggregate facts fold live from a Guid-identified stream.</summary>
public partial class ComplianceVoyage
{
    public Guid Id { get; set; }
    public string Ship { get; set; } = string.Empty;
    public int MilesSailed { get; set; }

    public static ComplianceVoyage Create(ComplianceVoyageStarted e) => new() { Ship = e.Ship };

    public void Apply(ComplianceLegSailed e) => MilesSailed += e.Miles;
}

#endregion

/// <summary>
/// The store side of <see cref="StreamingResultsCompliance{TFixture, TQuerySession}" /> (jasperfx#1475): a store, its
/// sessions, and its own ASP.NET Core result types behind one factory method each.
/// </summary>
/// <remarks>
/// <para>
/// Marten, Polecat and Fisher each ship <c>StreamOne&lt;T&gt;</c>, <c>StreamMany&lt;T&gt;</c>, <c>StreamPaged&lt;T&gt;</c>,
/// <c>StreamPagedByCursor&lt;T&gt;</c>, <c>StreamAggregate&lt;T&gt;</c>, <c>StreamEvents</c> and <c>StreamEventState</c>,
/// with the same names and the same wire format, in their own namespaces. The factory methods below are a store's
/// one-line <c>new StreamOne&lt;T&gt;(queryable)</c>.
/// </para>
/// <para>
/// The suite executes each result against a <c>DefaultHttpContext</c> rather than a web host, which is the one shape
/// all three stores' own tests already share, and creates a new fixture for every fact. Cache the store statically
/// and make <see cref="ResetAsync" /> cheap.
/// </para>
/// </remarks>
/// <typeparam name="TQuerySession">The store's query session, which its result types read through.</typeparam>
public abstract class StreamingResultsComplianceFixture<TQuerySession> : IAsyncLifetime
    where TQuerySession : class, IAsyncDisposable
{
    public CancellationToken Cancellation => TestContext.Current.CancellationToken;

    /// <summary>
    /// Build or reuse the store. It must use Guid stream identities, know the three types above as documents and the
    /// two events as events, and register <see cref="ComplianceRevisionedIssue" /> as numerically revisioned.
    /// </summary>
    public abstract ValueTask InitializeAsync();

    public virtual ValueTask DisposeAsync() => default;

    /// <summary>Remove every document and every event, so each fact starts from an empty store.</summary>
    public abstract Task ResetAsync();

    public abstract Task StoreAsync(params object[] documents);

    public abstract Task StartStreamAsync(Guid streamId, params object[] events);

    public abstract Task AppendAsync(Guid streamId, params object[] events);

    /// <summary>A read-only session, the one a GET endpoint normally takes.</summary>
    public abstract TQuerySession OpenQuerySession();

    /// <summary>
    /// A session with identity tracking (Marten's and Polecat's identity-map session, a tracking Fisher session),
    /// typed as the query session the result types take.
    /// </summary>
    public abstract TQuerySession OpenTrackingSession();

    public abstract IQueryable<T> Query<T>(TQuerySession session) where T : notnull;

    /// <summary>The request services a result is executed with. Default: an empty provider.</summary>
    public virtual IServiceProvider RequestServices { get; } = new EmptyServiceProvider();

    /// <summary>The header carrying the next cursor: <c>Marten-Continuation</c>, <c>Polecat-Continuation</c>, <c>x-next-cursor</c>.</summary>
    public abstract string ContinuationHeader { get; }

    public abstract IResult StreamOne<T>(IQueryable<T> queryable, bool emitETag = true) where T : notnull;

    public abstract IResult StreamMany<T>(IQueryable<T> queryable) where T : notnull;

    public abstract IResult StreamPaged<T>(IQueryable<T> queryable, int pageNumber, int pageSize) where T : notnull;

    public abstract IResult StreamPagedByCursor<T>(IQueryable<T> queryable, string? cursor, int pageSize)
        where T : notnull;

    public abstract IResult StreamAggregate<T>(TQuerySession session, Guid streamId) where T : class;

    public abstract IResult StreamEvents(TQuerySession session, Guid streamId);

    public abstract IResult StreamEventState(TQuerySession session, Guid streamId);

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
