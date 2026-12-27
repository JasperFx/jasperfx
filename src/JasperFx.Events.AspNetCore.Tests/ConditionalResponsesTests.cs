using JasperFx.Events.AspNetCore;
using Microsoft.AspNetCore.Http;
using Shouldly;

namespace JasperFx.Events.AspNetCore.Tests;

public class ConditionalResponsesTests
{
    private static DefaultHttpContext request(string? ifNoneMatch = null)
    {
        var context = new DefaultHttpContext();
        if (ifNoneMatch != null)
        {
            context.Request.Headers.IfNoneMatch = ifNoneMatch;
        }

        return context;
    }

    [Fact]
    public void nothing_found_is_a_404_with_an_empty_body_and_no_etag()
    {
        var context = request("*");

        ConditionalResponses.Apply(context, false, null).ShouldBe(ConditionalOutcome.NotFound);

        context.Response.StatusCode.ShouldBe(404);
        context.Response.ContentLength.ShouldBe(0);
        context.Response.Headers.ETag.Count.ShouldBe(0);
    }

    [Fact]
    public void nothing_found_is_a_404_even_when_a_tag_is_passed()
    {
        var context = request("\"1\"");

        ConditionalResponses.Apply(context, false, "\"1\"").ShouldBe(ConditionalOutcome.NotFound);

        context.Response.StatusCode.ShouldBe(404);
        context.Response.Headers.ETag.Count.ShouldBe(0);
    }

    [Fact]
    public void a_matching_request_is_a_304_with_the_tag_and_an_empty_body()
    {
        var context = request("\"3\"");

        ConditionalResponses.Apply(context, true, "\"3\"").ShouldBe(ConditionalOutcome.NotModified);

        context.Response.StatusCode.ShouldBe(304);
        context.Response.Headers.ETag.ToString().ShouldBe("\"3\"");
        context.Response.ContentLength.ShouldBe(0);
    }

    [Fact]
    public void a_wildcard_request_for_an_existing_resource_is_a_304()
    {
        var context = request("*");

        ConditionalResponses.Apply(context, true, "\"3\"").ShouldBe(ConditionalOutcome.NotModified);
        context.Response.StatusCode.ShouldBe(304);
    }

    [Fact]
    public void a_stale_request_writes_the_body_with_the_tag_and_leaves_the_status_to_the_caller()
    {
        var context = request("\"2\"");
        context.Response.StatusCode = 201;

        ConditionalResponses.Apply(context, true, "\"3\"").ShouldBe(ConditionalOutcome.WriteBody);

        context.Response.Headers.ETag.ToString().ShouldBe("\"3\"");
        context.Response.StatusCode.ShouldBe(201);
        context.Response.ContentLength.ShouldBeNull();
    }

    [Fact]
    public void an_unconditional_request_writes_the_body_with_the_tag()
    {
        var context = request();

        ConditionalResponses.Apply(context, true, "\"3\"").ShouldBe(ConditionalOutcome.WriteBody);
        context.Response.Headers.ETag.ToString().ShouldBe("\"3\"");
    }

    [Fact]
    public void a_resource_without_a_tag_writes_the_body_without_one_whatever_the_request_says()
    {
        var context = request("*");

        ConditionalResponses.Apply(context, true, null).ShouldBe(ConditionalOutcome.WriteBody);
        context.Response.Headers.ETag.Count.ShouldBe(0);
    }

    [Fact]
    public void decide_does_not_touch_the_response()
    {
        var context = request("\"3\"");

        ConditionalResponses.Decide(context, true, "\"3\"").ShouldBe(ConditionalOutcome.NotModified);
        ConditionalResponses.Decide(context, false, "\"3\"").ShouldBe(ConditionalOutcome.NotFound);
        ConditionalResponses.Decide(context, true, "\"4\"").ShouldBe(ConditionalOutcome.WriteBody);

        context.Response.StatusCode.ShouldBe(200);
        context.Response.Headers.Count.ShouldBe(0);
    }

    [Fact]
    public void not_modified_requires_a_tag()
        => Should.Throw<ArgumentException>(() => ConditionalResponses.WriteNotModified(request(), ""));
}
