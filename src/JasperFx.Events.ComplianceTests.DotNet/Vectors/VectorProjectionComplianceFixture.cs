using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Vectors;
using Xunit;

namespace JasperFx.Events.ComplianceTests.DotNet;

#region Vector projection events, aggregate and documents

public record ComplianceArticlePublished(string ArticleId, string Body);

public record ComplianceArticleRetracted(string ArticleId);

public record ComplianceMemoWritten(string MemoId, string Body);

public record ComplianceMemoTitled(string MemoId, string Title);

/// <summary>The aggregate the memo projection builds its text from, folded from a string-keyed stream.</summary>
public partial class ComplianceMemo
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;

    public void Apply(ComplianceMemoWritten e) => Body = e.Body;

    public void Apply(ComplianceMemoTitled e) => Title = e.Title;
}

/// <summary>
/// A document shape for a store whose vector projection writes documents (Fisher's <c>IVectorized&lt;TId&gt;</c>):
/// add the store's interface in a partial class. A store that writes its own table, as Marten does, ignores it.
/// </summary>
public partial class ComplianceArticleEmbedding
{
    public string Id { get; set; } = string.Empty;
    public string? Content { get; set; }
    public string? ContentHash { get; set; }
    public float[]? Embedding { get; set; }
}

/// <summary>The memo projection's document, for a store that writes documents. See <see cref="ComplianceArticleEmbedding" />.</summary>
public partial class ComplianceMemoEmbedding
{
    public string Id { get; set; } = string.Empty;
    public string? Content { get; set; }
    public string? ContentHash { get; set; }
    public float[]? Embedding { get; set; }
}

/// <summary>What a vector projection stored for one id.</summary>
public sealed record ComplianceStoredEmbedding(string Id, string? Content, string? ContentHash);

#endregion

/// <summary>
/// The two vector projections a store registers for <see cref="VectorProjectionCompliance{TFixture}" />, as shared
/// <see cref="VectorProjectionMap{TId}" /> declarations. A store's projection class passes its map to one of these from
/// its <c>Configure</c> override.
/// </summary>
public static class ComplianceVectorMaps
{
    public const string ArticlesName = "compliance_article_vectors";
    public const string MemosName = "compliance_memo_vectors";

    /// <summary>One article per id, its text from the body, retracted by id. Register it with either lifecycle.</summary>
    public static void Articles(VectorProjectionMap<string> map)
    {
        map.Map<ComplianceArticlePublished>(e => e.Data.Body, e => e.Data.ArticleId);
        map.Delete<ComplianceArticleRetracted>(e => e.Data.ArticleId);
    }

    /// <summary>
    /// One memo per stream, its text from the folded <see cref="ComplianceMemo" />, keyed on the stream key. Register
    /// it async: the aggregate is folded from committed events.
    /// </summary>
    public static void Memos(VectorProjectionMap<string> map)
    {
        map.MapFromAggregate<ComplianceMemo>(
            memo => $"{memo.Title} {memo.Body}".Trim(),
            (typeof(ComplianceMemoWritten), e => e.StreamKey!),
            (typeof(ComplianceMemoTitled), e => e.StreamKey!));
    }
}

/// <summary>
/// An embedding provider that records every text it is asked to embed, so a fact can assert the model was or was not
/// called. Three dimensions, deterministic per text.
/// </summary>
public sealed class ComplianceEmbeddingProvider : IEmbeddingProvider
{
    private readonly ConcurrentQueue<string> _texts = new();

    public int Dimensions => 3;

    /// <summary>Every text embedded since the last <see cref="Reset" />, in order.</summary>
    public IReadOnlyList<string> Texts => _texts.ToArray();

    public void Reset() => _texts.Clear();

    public Task<ReadOnlyMemory<float>[]> GenerateEmbeddingsAsync(string[] texts, CancellationToken ct = default)
    {
        foreach (var text in texts) _texts.Enqueue(text);

        return Task.FromResult(texts.Select(text =>
        {
            var hash = (float)(Math.Abs(text.GetHashCode()) % 1000) / 1000f;
            return (ReadOnlyMemory<float>)new[] { 1f, hash, 1f - hash };
        }).ToArray());
    }
}

/// <summary>
/// The store side of <see cref="VectorProjectionCompliance{TFixture}" /> (jasperfx#1475).
/// </summary>
/// <remarks>
/// A new fixture is created for every fact. The store, cached across facts as you like, uses string stream
/// identities and registers two vector projections over <see cref="Embeddings" />: <see cref="ComplianceVectorMaps.Articles" />
/// and <see cref="ComplianceVectorMaps.Memos" />, the latter async. Facts use fresh ids, so nothing needs wiping.
/// </remarks>
public abstract class VectorProjectionComplianceFixture : IAsyncLifetime
{
    public CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public abstract ValueTask InitializeAsync();

    public virtual ValueTask DisposeAsync() => default;

    /// <summary>The provider the store's two projections were built with.</summary>
    public abstract ComplianceEmbeddingProvider Embeddings { get; }

    /// <summary>Append the events to the stream in one unit of work, and return once both projections have caught up.</summary>
    public abstract Task ProjectAsync(string streamKey, params object[] events);

    public abstract Task<ComplianceStoredEmbedding?> LoadArticleAsync(string id);

    public abstract Task<ComplianceStoredEmbedding?> LoadMemoAsync(string id);

    /// <summary>Store an article's embedding directly, as a row an earlier projection run would have left.</summary>
    public abstract Task SeedArticleAsync(string id, string content, string contentHash);

    /// <summary>
    /// Construct, but do not register, a vector projection of the store's own over <see cref="Embeddings" /> whose
    /// map is declared by <paramref name="configure" />.
    /// </summary>
    public abstract object BuildProjection(Action<VectorProjectionMap<string>> configure);

    /// <summary>
    /// Build a projection as <see cref="BuildProjection" /> does and run its <c>ApplyAsync</c> over the events on a
    /// session of the store's, committing the session afterwards.
    /// </summary>
    public abstract Task ApplyDirectlyAsync(Action<VectorProjectionMap<string>> configure, IReadOnlyList<IEvent> events);
}
