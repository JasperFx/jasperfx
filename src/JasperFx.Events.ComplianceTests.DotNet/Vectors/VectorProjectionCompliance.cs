using System;
using System.Threading.Tasks;
using JasperFx.Events.Vectors;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests.DotNet;

/// <summary>
/// Vector projections over the shared <see cref="VectorProjectionMap{TId}" /> and <see cref="VectorEmbeddingPlan{TId}" />
/// (jasperfx#1475, from marten#6366 workstream 3c): what Marten.PgVector's and Fisher's projections both promise,
/// whatever they write to.
/// </summary>
/// <remarks>
/// <para>
/// The source tests are named on each fact: Marten's in <c>Marten.PgVector.Tests</c>, Fisher's in
/// <c>Fisher.Tests/Projections</c>. Vector <em>document search</em> is not here: <c>DocumentSearchCompliance</c> in
/// JasperFx.Events.ComplianceTests already covers it.
/// </para>
/// <para>
/// Left in the stores: where the vectors land (Marten's table and its DDL, Fisher's document and its index checks),
/// the lifecycle each refuses (Marten refuses an inline <c>MapFromAggregate</c>, Fisher every inline registration) and
/// its message, Marten's lower-casing of hashes an older Marten wrote, and conjoined tenancy, which Marten runs inline
/// and Fisher only through the daemon.
/// </para>
/// </remarks>
public abstract class VectorProjectionCompliance<TFixture> : IAsyncLifetime
    where TFixture : VectorProjectionComplianceFixture, new()
{
    protected readonly TFixture theFixture = new();

    public virtual async ValueTask InitializeAsync()
    {
        await theFixture.InitializeAsync();
        theFixture.Embeddings.Reset();
    }

    public virtual ValueTask DisposeAsync() => theFixture.DisposeAsync();

    private static string NewKey(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    // M vector_projection_tests.creates_embedding_on_event_append
    // F vector_projection.an_event_becomes_a_searchable_embedding, the_document_identity_is_not_restricted_to_guid
    // M vector_projection_shared_core.a_projection_can_be_keyed_on_a_string
    [Fact]
    public async Task an_event_becomes_an_embedding_under_the_id_its_mapping_names()
    {
        var articleId = NewKey("kebab-case-article");
        await theFixture.ProjectAsync(NewKey("stream"), new ComplianceArticlePublished(articleId, "the quick brown fox"));

        var stored = await theFixture.LoadArticleAsync(articleId);
        stored.ShouldNotBeNull();
        stored.Id.ShouldBe(articleId);
        stored.Content.ShouldBe("the quick brown fox");
        stored.ContentHash.ShouldBe(VectorEmbeddingPlan<string>.HashOf("the quick brown fox"));

        theFixture.Embeddings.Texts.ShouldBe(["the quick brown fox"]);
    }

    // M vector_projection_tests.skips_re_embedding_when_content_unchanged (the same stream)
    // F vector_projection.unchanged_content_is_not_embedded_again (two streams)
    [Fact]
    public async Task unchanged_content_is_not_embedded_again()
    {
        var articleId = NewKey("article");
        var stream = NewKey("stream");

        await theFixture.ProjectAsync(stream, new ComplianceArticlePublished(articleId, "the same content"));
        await theFixture.ProjectAsync(stream, new ComplianceArticlePublished(articleId, "the same content"));
        await theFixture.ProjectAsync(NewKey("stream"), new ComplianceArticlePublished(articleId, "the same content"));

        theFixture.Embeddings.Texts.ShouldBe(["the same content"]);
    }

    // M vector_projection_tests.updates_embedding_when_content_changes
    // F vector_projection.changed_content_is_embedded_again
    [Fact]
    public async Task changed_content_is_embedded_again_and_replaces_the_text()
    {
        var articleId = NewKey("article");
        var stream = NewKey("stream");

        await theFixture.ProjectAsync(stream, new ComplianceArticlePublished(articleId, "the quick brown fox"));
        await theFixture.ProjectAsync(stream, new ComplianceArticlePublished(articleId, "a slow grey badger"));

        theFixture.Embeddings.Texts.ShouldBe(["the quick brown fox", "a slow grey badger"]);

        var stored = await theFixture.LoadArticleAsync(articleId);
        stored.ShouldNotBeNull();
        stored.Content.ShouldBe("a slow grey badger");
        stored.ContentHash.ShouldBe(VectorEmbeddingPlan<string>.HashOf("a slow grey badger"));
    }

    // M vector_projection_defects.a_delete_removes_the_row_the_mapping_keyed, vector_projection_tests.deletes_embedding_on_delete_event
    // F vector_projection.a_delete_addresses_the_mapped_id_rather_than_the_stream
    [Fact]
    public async Task a_delete_retracts_the_document_its_mapping_names_rather_than_the_stream()
    {
        var articleId = NewKey("article");

        await theFixture.ProjectAsync(NewKey("stream"), new ComplianceArticlePublished(articleId, "soon to be retracted"));
        (await theFixture.LoadArticleAsync(articleId)).ShouldNotBeNull();

        // A different stream: only the mapped id can find the document.
        await theFixture.ProjectAsync(NewKey("stream"), new ComplianceArticleRetracted(articleId));

        (await theFixture.LoadArticleAsync(articleId)).ShouldBeNull();
    }

    // M vector_projection_shared_core.an_uppercase_hash_written_by_the_old_projection_still_counts_as_unchanged
    // F vector_projection_shared_core.a_hash_written_before_the_swap_still_skips_the_model
    [Fact]
    public async Task a_stored_hash_that_matches_the_content_skips_the_model()
    {
        var articleId = NewKey("article");
        const string content = "a memo about invoices";

        await theFixture.SeedArticleAsync(articleId, content, VectorEmbeddingPlan<string>.HashOf(content));

        await theFixture.ProjectAsync(NewKey("stream"), new ComplianceArticlePublished(articleId, content));

        theFixture.Embeddings.Texts.ShouldBeEmpty();
    }

    // M map_from_aggregate_tests.content_is_built_from_aggregate_state_across_a_partial_update
    // F vector_projection_shared_core.content_can_be_built_from_aggregate_state
    [Fact]
    public async Task map_from_aggregate_builds_the_text_from_the_folded_state_across_a_partial_update()
    {
        var memo = NewKey("memo");

        await theFixture.ProjectAsync(memo, new ComplianceMemoWritten(memo, "a body"));
        await theFixture.ProjectAsync(memo, new ComplianceMemoTitled(memo, "a title"));

        // ComplianceMemoTitled carries only the title. Built from one event the text would lose the body.
        var stored = await theFixture.LoadMemoAsync(memo);
        stored.ShouldNotBeNull();
        stored.Content.ShouldBe("a title a body");
    }

    // M vector_projection_shared_core.a_throwing_content_selector_faults_rather_than_dropping_the_document,
    //   vector_projection_defects.a_content_selector_that_throws_is_not_swallowed
    // F vector_projection.a_selector_that_throws_is_not_swallowed
    [Fact]
    public async Task a_content_selector_that_throws_faults_rather_than_dropping_the_document()
    {
        var events = new IEvent[]
        {
            new Event<ComplianceArticlePublished>(new ComplianceArticlePublished(NewKey("article"), "anything"))
            {
                Id = Guid.NewGuid(), StreamKey = NewKey("stream"), Sequence = 1, Version = 1
            }
        };

        await Should.ThrowAsync<DivideByZeroException>(() => theFixture.ApplyDirectlyAsync(
            map => map.Map<ComplianceArticlePublished>(_ => throw new DivideByZeroException(), e => e.Data.ArticleId),
            events));
    }

    // M vector_projection_shared_core.a_projection_with_no_mappings_is_refused ("declared no mappings")
    // Fisher refuses the same in its constructor ("configured no event mappings"), so only the type is pinned.
    [Fact]
    public void a_projection_that_declares_no_mappings_is_refused()
    {
        Should.Throw<InvalidOperationException>(() => theFixture.BuildProjection(_ => { }));
    }

    // M vector_projection_page_folding.written_then_retracted_in_one_page_leaves_no_row and
    // two_writes_for_one_id_in_one_page_cost_one_model_call: VectorEmbeddingPlan's folding, which Fisher shares.
    [Fact]
    public async Task written_then_retracted_in_one_page_leaves_nothing_and_calls_no_model()
    {
        var articleId = NewKey("article");

        await theFixture.ProjectAsync(NewKey("stream"),
            new ComplianceArticlePublished(articleId, "a passing thought"),
            new ComplianceArticleRetracted(articleId));

        (await theFixture.LoadArticleAsync(articleId)).ShouldBeNull();
        theFixture.Embeddings.Texts.ShouldBeEmpty();
    }

    [Fact]
    public async Task two_writes_for_one_id_in_one_page_embed_only_the_last()
    {
        var articleId = NewKey("article");

        await theFixture.ProjectAsync(NewKey("stream"),
            new ComplianceArticlePublished(articleId, "the first draft"),
            new ComplianceArticlePublished(articleId, "the final text"));

        theFixture.Embeddings.Texts.ShouldBe(["the final text"]);
        (await theFixture.LoadArticleAsync(articleId))!.Content.ShouldBe("the final text");
    }
}
