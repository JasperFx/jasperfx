using JasperFx.Documents;
using Shouldly;

namespace CoreTests.Documents;

/// <summary>
/// jasperfx#1319: DescribeIndexUsageAsync ships with a default that answers null, "this store cannot report index
/// usage", so a store built against an older JasperFx still loads (jasperfx#933).
/// </summary>
public class DocumentIndexUsageDefaultsTests
{
    [Fact]
    public async Task a_store_that_predates_index_usage_answers_null()
    {
        IDocumentStoreDiagnostics diagnostics = new Pre320Diagnostics();

        (await diagnostics.DescribeIndexUsageAsync("Widget")).ShouldBeNull();
    }

    [Fact]
    public void a_count_an_engine_does_not_keep_is_null_not_zero()
    {
        var index = new IndexUsage("ix_widget_color", "CREATE INDEX ix_widget_color ON widget (color)", false, false,
            8192, null, null, null);

        index.Scans.ShouldBeNull();
        index.WritesSinceWindowStart.ShouldBeNull();
        index.LastUsed.ShouldBeNull();
        index.SizeBytes.ShouldBe(8192);
    }

    [Fact]
    public void a_report_carries_its_window_and_note()
    {
        var start = DateTimeOffset.UtcNow.AddDays(-3);
        var report = new DocumentIndexUsage("Widget", "PostgreSQL 16", start,
            "counters are per server; a replica keeps its own", []);

        report.WindowStart.ShouldBe(start);
        report.Note.ShouldNotBeNull();
        report.Indexes.ShouldBeEmpty();
    }

    /// <summary>The read contract's required members, as a store built against 3.19 implements them.</summary>
    private class Pre320Diagnostics : IDocumentStoreDiagnostics
    {
        public Uri Subject => new("store://pre320");

        public Task<IReadOnlyList<DocumentTypeRef>> DocumentTypesAsync(CancellationToken token = default)
            => Task.FromResult<IReadOnlyList<DocumentTypeRef>>([]);

        public Task<DocumentQueryResult> QueryDocumentsAsync(string documentTypeName, DocumentQueryOptions options,
            CancellationToken token = default)
            => Task.FromResult(new DocumentQueryResult((IReadOnlyList<StoredDocument>)[], 0, 1, 10));

        public Task<StoredDocument?> LoadDocumentAsync(string documentTypeName, string id, string? tenantId,
            CancellationToken token = default)
            => Task.FromResult<StoredDocument?>(null);
    }
}
