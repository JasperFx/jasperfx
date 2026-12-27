using JasperFx.Events.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Shouldly;

namespace JasperFx.Events.AspNetCore.Tests;

public class HttpETagsTests
{
    private static HttpContext requestWith(params string[] ifNoneMatch)
    {
        var context = new DefaultHttpContext();
        if (ifNoneMatch.Length > 0)
        {
            context.Request.Headers.IfNoneMatch = new StringValues(ifNoneMatch);
        }

        return context;
    }

    [Fact]
    public void a_guid_version_is_quoted_in_lower_case_d_format()
    {
        var version = Guid.Parse("3F2504E0-4F89-11D3-9A0C-0305E82C3301");
        HttpETags.Format(version).ShouldBe("\"3f2504e0-4f89-11d3-9a0c-0305e82c3301\"");
    }

    [Fact]
    public void a_numeric_version_is_quoted()
    {
        HttpETags.Format(17L).ShouldBe("\"17\"");
        HttpETags.Format(0L).ShouldBe("\"0\"");
    }

    [Fact]
    public void a_numeric_version_ignores_the_current_culture()
    {
        var original = Thread.CurrentThread.CurrentCulture;
        try
        {
            // A culture whose negative sign is not ASCII '-'.
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("sv-SE");
            HttpETags.Format(-3L).ShouldBe("\"-3\"");
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = original;
        }
    }

    [Fact]
    public void the_guid_version_wins_over_the_revision()
    {
        var version = Guid.NewGuid();
        HttpETags.Format(version, 3).ShouldBe(HttpETags.Format(version));
        HttpETags.Format(null, 3).ShouldBe("\"3\"");
        HttpETags.Format(null, null).ShouldBeNull();
    }

    [Fact]
    public void no_header_does_not_match()
        => HttpETags.IfNoneMatchMatches(requestWith(), "\"1\"").ShouldBeFalse();

    [Fact]
    public void an_empty_header_does_not_match()
        => HttpETags.IfNoneMatchMatches(requestWith(""), "\"1\"").ShouldBeFalse();

    [Fact]
    public void an_exact_match()
        => HttpETags.IfNoneMatchMatches(requestWith("\"1\""), "\"1\"").ShouldBeTrue();

    [Fact]
    public void a_mismatch()
        => HttpETags.IfNoneMatchMatches(requestWith("\"2\""), "\"1\"").ShouldBeFalse();

    [Fact]
    public void the_comparison_is_case_sensitive_inside_the_quotes()
        => HttpETags.IfNoneMatchMatches(requestWith("\"ABC\""), "\"abc\"").ShouldBeFalse();

    [Fact]
    public void an_unquoted_value_is_not_the_quoted_tag()
        => HttpETags.IfNoneMatchMatches(requestWith("1"), "\"1\"").ShouldBeFalse();

    [Fact]
    public void the_wildcard_matches()
        => HttpETags.IfNoneMatchMatches(requestWith("*"), "\"1\"").ShouldBeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void no_tag_never_matches_not_even_the_wildcard(string? etag)
    {
        // Marten's rule, now everyone's: with no validator there is nothing a 304 could confirm.
        HttpETags.IfNoneMatchMatches(requestWith("*"), etag).ShouldBeFalse();
        HttpETags.IfNoneMatchMatches(requestWith("\"\""), etag).ShouldBeFalse();
    }

    [Theory]
    [InlineData("W/\"1\"")]
    [InlineData("w/\"1\"")]
    public void a_weak_validator_matches_the_strong_tag_whatever_the_case_of_its_prefix(string ifNoneMatch)
        => HttpETags.IfNoneMatchMatches(requestWith(ifNoneMatch), "\"1\"").ShouldBeTrue();

    [Fact]
    public void a_weak_tag_matches_a_strong_validator()
        => HttpETags.IfNoneMatchMatches(requestWith("\"1\""), "W/\"1\"").ShouldBeTrue();

    [Theory]
    [InlineData("\"7\", \"1\"")]
    [InlineData("\"7\",\"1\"")]
    [InlineData("W/\"7\", W/\"1\"")]
    [InlineData(" \"7\" ,  , \"1\" ")]
    public void any_value_in_a_comma_separated_list_matches(string ifNoneMatch)
        => HttpETags.IfNoneMatchMatches(requestWith(ifNoneMatch), "\"1\"").ShouldBeTrue();

    [Fact]
    public void a_list_without_the_tag_does_not_match()
        => HttpETags.IfNoneMatchMatches(requestWith("\"7\", \"8\""), "\"1\"").ShouldBeFalse();

    [Fact]
    public void every_header_value_is_considered()
        => HttpETags.IfNoneMatchMatches(requestWith("\"7\"", "\"8\", \"1\""), "\"1\"").ShouldBeTrue();

    [Fact]
    public void the_wildcard_inside_a_list_matches()
        => HttpETags.IfNoneMatchMatches(requestWith("\"7\", *"), "\"1\"").ShouldBeTrue();

    [Fact]
    public void the_header_values_can_be_matched_without_a_context()
        => HttpETags.Matches(new StringValues("\"1\""), "\"1\"").ShouldBeTrue();

    [Fact]
    public void a_formatted_guid_round_trips_through_the_header()
    {
        var etag = HttpETags.Format(Guid.NewGuid());
        HttpETags.IfNoneMatchMatches(requestWith(etag), etag).ShouldBeTrue();
        HttpETags.IfNoneMatchMatches(requestWith(etag.ToUpperInvariant()), etag).ShouldBeFalse();
    }
}
