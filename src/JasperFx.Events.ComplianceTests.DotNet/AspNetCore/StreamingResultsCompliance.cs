using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests.DotNet;

/// <summary>
/// The ASP.NET Core streaming results every store ships (jasperfx#1475, from marten#6366 workstream 3c): StreamOne,
/// StreamMany, StreamPaged, StreamPagedByCursor, StreamAggregate, StreamEvents and StreamEventState, their ETags and
/// their 304s.
/// </summary>
/// <remarks>
/// <para>
/// Each fact is one that Marten (<c>Marten.AspNetCore.Testing</c>), Polecat (<c>Polecat.AspNetCore.Testing</c>) and
/// Fisher (<c>Fisher.AspNetCore.Tests</c>) each kept a copy of; the source tests are named on every fact. Read values
/// back case-insensitively wherever the body is the store's own serializer output, since stores differ in casing; the
/// paging envelopes are written by the result types themselves, and their camelCase names are asserted.
/// </para>
/// <para>
/// Deliberately left out, because the stores disagree today rather than duplicate: the total a page past the end
/// reports (Marten 0, Fisher the real total), a malformed cursor (Polecat 400, Fisher <c>ArgumentException</c>, Marten
/// a 500), and a Select projection's ETag (Marten and Polecat emit one, Fisher refuses the query by name).
/// </para>
/// </remarks>
public abstract class StreamingResultsCompliance<TFixture, TQuerySession> : IAsyncLifetime
    where TFixture : StreamingResultsComplianceFixture<TQuerySession>, new()
    where TQuerySession : class, IAsyncDisposable
{
    protected readonly TFixture theFixture = new();

    public virtual async ValueTask InitializeAsync()
    {
        await theFixture.InitializeAsync().ConfigureAwait(false);
        await theFixture.ResetAsync().ConfigureAwait(false);
    }

    public virtual ValueTask DisposeAsync() => theFixture.DisposeAsync();

    #region StreamOne

    // M streaming_result_types_tests.stream_one_returns_matching_document_as_json
    // P streaming_result_types_tests.stream_one_returns_200_with_document
    // F streaming_results.stream_one_writes_the_stored_bytes
    [Fact]
    public async Task stream_one_writes_the_matching_document_as_json()
    {
        var issue = new ComplianceStreamedIssue { Id = Guid.NewGuid(), Title = "stream_one hit", Number = 1, IsOpen = true };
        await theFixture.StoreAsync(issue);

        var response = await streamIssueAsync(issue.Id);

        response.StatusCode.ShouldBe(200);
        response.ContentType.ShouldBe("application/json");
        StringOf(response.Json(), "title").ShouldBe("stream_one hit");
        GuidOf(response.Json(), "id").ShouldBe(issue.Id);
    }

    // M stream_one_returns_404_when_no_match, stream_one_returns_404_without_etag_when_no_match
    // P stream_one_returns_404_when_not_found
    // F stream_one_is_a_404_when_nothing_matches, a_404_emits_no_etag
    [Fact]
    public async Task stream_one_is_a_404_without_an_etag_when_nothing_matches()
    {
        var response = await streamIssueAsync(Guid.NewGuid());

        response.StatusCode.ShouldBe(404);
        response.Body.ShouldBeEmpty();
        response.ETag.ShouldBeNull();
    }

    // M stream_one_streams_the_document_through_an_identity_tracking_session
    // P streaming_etag_hardening_tests.a_tracking_session_streams_the_document_body_not_its_id
    // F streaming_hardening.the_body_is_the_document_through_any_tracking_mode
    [Fact]
    public async Task stream_one_streams_the_document_body_through_a_tracking_session()
    {
        var issue = new ComplianceStreamedIssue { Id = Guid.NewGuid(), Title = "through a tracking session" };
        await theFixture.StoreAsync(issue);

        await using var session = theFixture.OpenTrackingSession();
        var response = await ExecuteAsync(theFixture.StreamOne(
            theFixture.Query<ComplianceStreamedIssue>(session).Where(x => x.Id == issue.Id)));

        response.StatusCode.ShouldBe(200);

        // The defect all three stores fixed: the reader aliased the payload by position, so a tracking session
        // streamed "\"{id}\"" as the whole body.
        response.Body.ShouldNotBe($"\"{issue.Id}\"");
        StringOf(response.Json(), "title").ShouldBe("through a tracking session");
    }

    #endregion

    #region StreamMany

    // M stream_many_returns_json_array
    // P stream_many_returns_200_with_json_array, stream_many_streams_every_row_in_one_array
    // F stream_many_writes_a_json_array_of_the_stored_bytes
    [Fact]
    public async Task stream_many_writes_every_match_in_one_json_array()
    {
        var issues = Enumerable.Range(1, 250)
            .Select(i => new ComplianceStreamedIssue { Id = Guid.NewGuid(), Title = $"Issue {i}", Number = i })
            .ToArray();
        await theFixture.StoreAsync(issues.Cast<object>().ToArray());

        await using var session = theFixture.OpenQuerySession();
        var response = await ExecuteAsync(theFixture.StreamMany(theFixture.Query<ComplianceStreamedIssue>(session)));

        response.StatusCode.ShouldBe(200);
        response.ContentType.ShouldBe("application/json");
        response.Body.ShouldStartWith("[");

        response.Json().EnumerateArray().Select(x => IntOf(x, "number")).OrderBy(x => x)
            .ShouldBe(Enumerable.Range(1, 250));
    }

    // M stream_many_returns_empty_array_when_no_match_not_404
    // P stream_many_returns_empty_array_when_no_results
    // F stream_many_writes_an_empty_array_rather_than_a_404
    [Fact]
    public async Task stream_many_writes_an_empty_array_rather_than_a_404()
    {
        await using var session = theFixture.OpenQuerySession();
        var response = await ExecuteAsync(theFixture.StreamMany(theFixture.Query<ComplianceStreamedIssue>(session)));

        response.StatusCode.ShouldBe(200);
        response.ContentType.ShouldBe("application/json");
        response.Body.ShouldBe("[]");
    }

    #endregion

    #region ETags on StreamOne

    // M stream_one_emits_revision_etag_for_plain_revisioned_document
    // P etag_streaming_tests.a_revisioned_document_emits_an_etag
    // F streaming_results.a_revisioned_document_emits_an_etag_from_its_revision
    [Fact]
    public async Task a_revisioned_document_emits_its_revision_as_the_etag()
    {
        var id = await storeRevisionedAsync();

        var response = await streamRevisionedAsync(id);

        response.StatusCode.ShouldBe(200);
        response.ETag.ShouldBe("\"1\"");
    }

    // M stream_one_returns_304_when_if_none_match_matches_current_version
    // P stream_one_returns_304_when_if_none_match_matches, a_revisioned_documents_etag_round_trips_to_304,
    //   streaming_etag_hardening_tests.a_304_has_an_empty_body_and_zero_content_length
    // F an_unchanged_document_is_a_304, a_revisioned_document_honours_if_none_match,
    //   streaming_hardening.a_304_writes_nothing_and_reports_zero_length
    [Fact]
    public async Task a_matching_if_none_match_is_a_304_with_an_empty_body()
    {
        var id = await storeRevisionedAsync();
        var etag = (await streamRevisionedAsync(id)).ETag;
        etag.ShouldNotBeNullOrEmpty();

        var response = await streamRevisionedAsync(id, etag);

        response.StatusCode.ShouldBe(304);
        response.ETag.ShouldBe(etag);
        response.ContentLength.ShouldBe(0);
        response.Body.ShouldBeEmpty();
    }

    // The If-None-Match forms the stores' own ETagHelpers unit tests pin (M etag_helpers_tests, P etag_helpers_tests),
    // asserted through the result rather than through each store's helper, which is internal in Marten.
    // P a_wildcard_if_none_match_also_yields_an_empty_304 is the "*" row.
    [Theory]
    [InlineData("W/\"1\"")]
    [InlineData("\"7\", \"8\", \"1\"")]
    [InlineData("W/\"7\", W/\"1\"")]
    [InlineData("*")]
    public async Task every_if_none_match_form_that_names_the_current_version_is_a_304(string ifNoneMatch)
    {
        var id = await storeRevisionedAsync();

        var response = await streamRevisionedAsync(id, ifNoneMatch);

        response.StatusCode.ShouldBe(304);
        response.Body.ShouldBeEmpty();
    }

    // M stream_one_returns_full_body_when_if_none_match_is_stale
    // P stream_one_returns_full_body_when_if_none_match_stale
    // F a_stale_etag_gets_the_document
    // The list row is M and P etag_helpers_tests.multi_value_list_with_no_match_returns_false.
    [Theory]
    [InlineData("\"7\"")]
    [InlineData("\"7\", \"8\", \"9\"")]
    public async Task a_stale_if_none_match_gets_the_whole_document(string ifNoneMatch)
    {
        var id = await storeRevisionedAsync();

        var response = await streamRevisionedAsync(id, ifNoneMatch);

        response.StatusCode.ShouldBe(200);
        StringOf(response.Json(), "title").ShouldBe("revisioned");
    }

    // M stream_one_suppresses_etag_when_emit_etag_is_false
    // P stream_one_no_etag_when_emit_etag_false, stream_one_no_etag_behavior_ignores_if_none_match_when_disabled
    // F a_type_without_a_version_streams_without_an_etag_by_default (EmitETag = false row)
    [Fact]
    public async Task emit_etag_false_writes_no_etag_and_ignores_if_none_match()
    {
        var id = await storeRevisionedAsync();

        await using var session = theFixture.OpenQuerySession();
        var response = await ExecuteAsync(theFixture.StreamOne(
            theFixture.Query<ComplianceRevisionedIssue>(session).Where(x => x.Id == id), emitETag: false), "\"1\"");

        response.StatusCode.ShouldBe(200);
        response.ETag.ShouldBeNull();
        StringOf(response.Json(), "title").ShouldBe("revisioned");
    }

    #endregion

    #region StreamAggregate

    // M stream_aggregate_returns_latest_aggregate_as_json, stream_aggregate_from_a_query_session_returns_latest_aggregate_as_json
    // P stream_aggregate_returns_200_with_aggregate
    // F event_stream_results.stream_aggregate_projects_the_stream_live
    [Fact]
    public async Task stream_aggregate_writes_the_aggregate_folded_from_the_stream()
    {
        var streamId = Guid.NewGuid();
        await theFixture.StartStreamAsync(streamId, new ComplianceVoyageStarted("Endeavour"),
            new ComplianceLegSailed(12), new ComplianceLegSailed(8));

        await using var session = theFixture.OpenQuerySession();
        var response = await ExecuteAsync(theFixture.StreamAggregate<ComplianceVoyage>(session, streamId));

        response.StatusCode.ShouldBe(200);
        response.ContentType.ShouldBe("application/json");
        StringOf(response.Json(), "ship").ShouldBe("Endeavour");
        IntOf(response.Json(), "milesSailed").ShouldBe(20);
    }

    // M stream_aggregate_returns_latest_aggregate_as_json (the document-session constructor)
    // P streaming_results_envelopes...stream_aggregate_serves_an_aggregate_..._from_a_document_session
    // F streaming_results_parity.stream_aggregate_takes_a_document_session_as_marten_does
    [Fact]
    public async Task stream_aggregate_reads_through_a_tracking_session()
    {
        var streamId = Guid.NewGuid();
        await theFixture.StartStreamAsync(streamId, new ComplianceVoyageStarted("Resolution"), new ComplianceLegSailed(5));

        await using var session = theFixture.OpenTrackingSession();
        var response = await ExecuteAsync(theFixture.StreamAggregate<ComplianceVoyage>(session, streamId));

        response.StatusCode.ShouldBe(200);
        IntOf(response.Json(), "milesSailed").ShouldBe(5);
    }

    // M stream_aggregate_returns_404_for_unknown_id
    // P stream_aggregate_returns_404_for_unknown_id, etag_streaming_tests.stream_aggregate_404_for_unknown_stream
    // F event_stream_results.a_stream_with_no_events_is_a_404
    [Fact]
    public async Task stream_aggregate_is_a_404_for_an_unknown_stream()
    {
        await using var session = theFixture.OpenQuerySession();
        var response = await ExecuteAsync(theFixture.StreamAggregate<ComplianceVoyage>(session, Guid.NewGuid()));

        response.StatusCode.ShouldBe(404);
        response.Body.ShouldBeEmpty();
    }

    // M stream_aggregate_sets_etag_header_on_hit, stream_aggregate_returns_304_when_if_none_match_matches_stream_version
    // P stream_aggregate_emits_etag_on_hit, stream_aggregate_returns_304_when_if_none_match_matches
    // F event_stream_results.an_unchanged_aggregate_is_a_304_without_folding
    [Fact]
    public async Task stream_aggregate_tags_the_stream_version_and_answers_a_match_with_a_304()
    {
        var streamId = Guid.NewGuid();
        await theFixture.StartStreamAsync(streamId, new ComplianceVoyageStarted("Beagle"));

        await using var session = theFixture.OpenQuerySession();
        var first = await ExecuteAsync(theFixture.StreamAggregate<ComplianceVoyage>(session, streamId));
        first.StatusCode.ShouldBe(200);
        first.ETag.ShouldBe("\"1\"");

        var second = await ExecuteAsync(theFixture.StreamAggregate<ComplianceVoyage>(session, streamId), "\"1\"");
        second.StatusCode.ShouldBe(304);
        second.Body.ShouldBeEmpty();
    }

    // M stream_aggregate_returns_full_body_when_if_none_match_is_stale,
    //   stream_one_and_stream_aggregate_serve_the_same_etag_for_the_same_stream ("\"2\"")
    // P stream_aggregate_returns_full_body_when_if_none_match_stale, stream_aggregate_etag_changes_after_appending_events
    // F event_stream_results.appending_moves_the_etag_on
    [Fact]
    public async Task appending_moves_the_aggregate_etag_on()
    {
        var streamId = Guid.NewGuid();
        await theFixture.StartStreamAsync(streamId, new ComplianceVoyageStarted("Bounty"));
        await theFixture.AppendAsync(streamId, new ComplianceLegSailed(3));

        await using var session = theFixture.OpenQuerySession();
        var response = await ExecuteAsync(theFixture.StreamAggregate<ComplianceVoyage>(session, streamId), "\"1\"");

        response.StatusCode.ShouldBe(200);
        response.ETag.ShouldBe("\"2\"");
        IntOf(response.Json(), "milesSailed").ShouldBe(3);
    }

    #endregion

    #region StreamPaged

    // M stream_paged_tests.first_page_of_multiple_pages, P stream_paged_tests.first_page
    [Fact]
    public async Task the_first_of_several_pages()
    {
        await storeNumberedIssuesAsync(10);

        var page = await pageAsync(1, 3);

        IntOf(page, "pageNumber").ShouldBe(1);
        IntOf(page, "pageSize").ShouldBe(3);
        IntOf(page, "totalItemCount").ShouldBe(10);
        IntOf(page, "pageCount").ShouldBe(4);
        page.GetProperty("hasNextPage").GetBoolean().ShouldBeTrue();
        page.GetProperty("hasPreviousPage").GetBoolean().ShouldBeFalse();
        numbersOn(page).ShouldBe([1, 2, 3]);
    }

    // M middle_page_of_multiple_pages, P middle_page
    // P streaming_results_envelopes...the_paged_body_reads_back_as_the_advertised_envelope and
    // F streaming_results.stream_paged_writes_the_envelope... are the same page-2-of-several fact
    [Fact]
    public async Task a_middle_page_has_both_neighbours()
    {
        await storeNumberedIssuesAsync(10);

        var page = await pageAsync(2, 3);

        IntOf(page, "pageNumber").ShouldBe(2);
        page.GetProperty("hasNextPage").GetBoolean().ShouldBeTrue();
        page.GetProperty("hasPreviousPage").GetBoolean().ShouldBeTrue();
        numbersOn(page).ShouldBe([4, 5, 6]);
    }

    // M last_page_may_be_partial, P last_partial_page
    [Fact]
    public async Task the_last_page_may_be_partial()
    {
        await storeNumberedIssuesAsync(10);

        var page = await pageAsync(4, 3);

        IntOf(page, "totalItemCount").ShouldBe(10);
        page.GetProperty("hasNextPage").GetBoolean().ShouldBeFalse();
        page.GetProperty("hasPreviousPage").GetBoolean().ShouldBeTrue();
        numbersOn(page).ShouldBe([10]);
    }

    // M single_page_result, P single_page
    [Fact]
    public async Task a_set_that_fits_on_one_page()
    {
        await storeNumberedIssuesAsync(3);

        var page = await pageAsync(1, 25);

        IntOf(page, "pageCount").ShouldBe(1);
        page.GetProperty("hasNextPage").GetBoolean().ShouldBeFalse();
        page.GetProperty("hasPreviousPage").GetBoolean().ShouldBeFalse();
        numbersOn(page).ShouldBe([1, 2, 3]);
    }

    // M empty_result_set, F stream_paged_writes_the_envelope_and_reports_the_total_past_the_end (the empty literal)
    // M wire_format_is_camel_case: GetProperty below is case-sensitive, so the envelope's names are pinned too.
    [Fact]
    public async Task an_empty_set_is_one_empty_page_with_camel_case_names()
    {
        var page = await pageAsync(1, 3);

        IntOf(page, "totalItemCount").ShouldBe(0);
        IntOf(page, "pageCount").ShouldBe(0);
        page.GetProperty("hasNextPage").GetBoolean().ShouldBeFalse();
        page.GetProperty("hasPreviousPage").GetBoolean().ShouldBeFalse();
        page.GetProperty("items").GetArrayLength().ShouldBe(0);
    }

    #endregion

    #region StreamPagedByCursor

    // M stream_paged_by_cursor_tests.first_page_returns_items_and_next_cursor_when_more_remain,
    //   subsequent_page_with_cursor_returns_next_items, last_page_returns_remaining_items_with_no_next_cursor
    // P stream_paged_by_cursor_tests.first_page_sets_cursor_and_continuation_header, follows_cursor_to_next_page,
    //   last_page_has_null_cursor_and_no_header, paginates_entire_set_in_order
    // F streaming_results.cursor_paging_walks_the_whole_set_once
    [Fact]
    public async Task cursor_paging_walks_the_whole_set_once_in_order()
    {
        await storeNumberedIssuesAsync(10);

        var seen = new List<int>();
        string? cursor = null;
        var pages = 0;

        do
        {
            await using var session = theFixture.OpenQuerySession();
            // Keyset paging needs a unique last ordering, and all three stores' tests end on the id.
            var response = await ExecuteAsync(theFixture.StreamPagedByCursor(
                theFixture.Query<ComplianceStreamedIssue>(session).OrderBy(x => x.Number).ThenBy(x => x.Id), cursor, 4));

            response.StatusCode.ShouldBe(200);
            var page = response.Json();
            seen.AddRange(numbersOn(page));

            var next = page.GetProperty("nextCursor");
            cursor = next.ValueKind == JsonValueKind.Null ? null : next.GetString();

            if (cursor == null)
            {
                response.Headers.ContainsKey(theFixture.ContinuationHeader).ShouldBeFalse();
            }
            else
            {
                response.Headers[theFixture.ContinuationHeader].ToString().ShouldBe(cursor);
            }

            (++pages).ShouldBeLessThan(10, "the cursor never ran out");
        } while (cursor != null);

        pages.ShouldBe(3);
        seen.ShouldBe(Enumerable.Range(1, 10));
    }

    #endregion

    #region StreamEventState and StreamEvents

    // M stream_event_state_returns_metadata_for_an_existing_stream
    // P stream_event_state_returns_200_with_the_metadata
    // F event_stream_results.stream_event_state_reports_the_stream
    [Fact]
    public async Task stream_event_state_reports_the_stream()
    {
        var streamId = Guid.NewGuid();
        await theFixture.StartStreamAsync(streamId, new ComplianceVoyageStarted("Erebus"), new ComplianceLegSailed(4));

        await using var session = theFixture.OpenQuerySession();
        var response = await ExecuteAsync(theFixture.StreamEventState(session, streamId));

        response.StatusCode.ShouldBe(200);
        response.ContentType.ShouldBe("application/json");

        var state = response.Json();
        GuidOf(state, "id").ShouldBe(streamId);
        LongOf(state, "version").ShouldBe(2);
        Find(state, "isArchived").GetBoolean().ShouldBeFalse();
    }

    // M stream_event_state_returns_404_for_a_missing_stream, P same name, F an_unknown_stream_is_a_404
    [Fact]
    public async Task stream_event_state_is_a_404_for_an_unknown_stream()
    {
        await using var session = theFixture.OpenQuerySession();
        var response = await ExecuteAsync(theFixture.StreamEventState(session, Guid.NewGuid()));

        response.StatusCode.ShouldBe(404);
    }

    // M stream_events_returns_the_raw_events_as_a_json_array, stream_events_carries_the_event_body_on_the_data_property
    // P stream_events_returns_200_with_the_serialized_events, stream_events_writes_the_event_body
    // F event_stream_results.stream_events_writes_them_in_order
    [Fact]
    public async Task stream_events_writes_the_events_in_order_with_their_bodies_on_data()
    {
        var streamId = Guid.NewGuid();
        await theFixture.StartStreamAsync(streamId, new ComplianceVoyageStarted("Terror"), new ComplianceLegSailed(12));

        await using var session = theFixture.OpenQuerySession();
        var response = await ExecuteAsync(theFixture.StreamEvents(session, streamId));

        response.StatusCode.ShouldBe(200);
        response.ContentType.ShouldBe("application/json");

        var events = response.Json().EnumerateArray().ToArray();
        events.Length.ShouldBe(2);
        events.Select(x => LongOf(x, "version")).ShouldBe([1L, 2L]);
        events.ShouldAllBe(x => GuidOf(x, "streamId") == streamId);
        events.ShouldAllBe(x => !string.IsNullOrEmpty(StringOf(x, "eventTypeName")));

        StringOf(Find(events[0], "data"), "ship").ShouldBe("Terror");
        IntOf(Find(events[1], "data"), "miles").ShouldBe(12);
    }

    // M stream_events_returns_404_for_a_missing_stream_by_default, P same name, F a_stream_with_no_events_is_a_404
    [Fact]
    public async Task stream_events_is_a_404_for_an_unknown_stream()
    {
        await using var session = theFixture.OpenQuerySession();
        var response = await ExecuteAsync(theFixture.StreamEvents(session, Guid.NewGuid()));

        response.StatusCode.ShouldBe(404);
    }

    #endregion

    #region Helpers

    /// <summary>Executes a result against a <c>DefaultHttpContext</c> and captures what it wrote.</summary>
    protected async Task<StreamedResponse> ExecuteAsync(IResult result, string? ifNoneMatch = null)
    {
        var context = new DefaultHttpContext { RequestServices = theFixture.RequestServices };
        var body = new MemoryStream();
        context.Response.Body = body;

        if (ifNoneMatch != null)
        {
            context.Request.Headers["If-None-Match"] = ifNoneMatch;
        }

        await result.ExecuteAsync(context);

        var etag = context.Response.Headers.ETag.ToString();
        return new StreamedResponse(
            context.Response.StatusCode,
            context.Response.ContentType,
            context.Response.ContentLength,
            string.IsNullOrEmpty(etag) ? null : etag,
            context.Response.Headers,
            Encoding.UTF8.GetString(body.ToArray()));
    }

    private async Task<StreamedResponse> streamIssueAsync(Guid id)
    {
        await using var session = theFixture.OpenQuerySession();
        return await ExecuteAsync(theFixture.StreamOne(
            theFixture.Query<ComplianceStreamedIssue>(session).Where(x => x.Id == id)));
    }

    private async Task<Guid> storeRevisionedAsync()
    {
        var issue = new ComplianceRevisionedIssue { Id = Guid.NewGuid(), Title = "revisioned" };
        await theFixture.StoreAsync(issue);
        return issue.Id;
    }

    private async Task<StreamedResponse> streamRevisionedAsync(Guid id, string? ifNoneMatch = null)
    {
        await using var session = theFixture.OpenQuerySession();
        return await ExecuteAsync(theFixture.StreamOne(
            theFixture.Query<ComplianceRevisionedIssue>(session).Where(x => x.Id == id)), ifNoneMatch);
    }

    private Task storeNumberedIssuesAsync(int count)
        => theFixture.StoreAsync(Enumerable.Range(1, count)
            .Select(i => (object)new ComplianceStreamedIssue { Id = Guid.NewGuid(), Title = $"Issue {i}", Number = i })
            .ToArray());

    private async Task<JsonElement> pageAsync(int pageNumber, int pageSize)
    {
        await using var session = theFixture.OpenQuerySession();
        var response = await ExecuteAsync(theFixture.StreamPaged(
            theFixture.Query<ComplianceStreamedIssue>(session).OrderBy(x => x.Number), pageNumber, pageSize));

        response.StatusCode.ShouldBe(200);
        response.ContentType.ShouldBe("application/json");
        return response.Json();
    }

    private static int[] numbersOn(JsonElement page)
        => page.GetProperty("items").EnumerateArray().Select(x => IntOf(x, "number")).ToArray();

    /// <summary>A property by name, ignoring case: the store's serializer decides the casing of its documents.</summary>
    protected static JsonElement Find(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        }

        throw new ShouldAssertException($"No '{name}' property in {element.GetRawText()}");
    }

    protected static string? StringOf(JsonElement element, string name) => Find(element, name).GetString();

    protected static int IntOf(JsonElement element, string name) => Find(element, name).GetInt32();

    protected static long LongOf(JsonElement element, string name) => Find(element, name).GetInt64();

    protected static Guid GuidOf(JsonElement element, string name) => Find(element, name).GetGuid();

    #endregion
}

/// <summary>What a streamed result wrote to the response.</summary>
public sealed record StreamedResponse(
    int StatusCode,
    string? ContentType,
    long? ContentLength,
    string? ETag,
    IHeaderDictionary Headers,
    string Body)
{
    public JsonElement Json() => JsonDocument.Parse(Body).RootElement.Clone();
}
