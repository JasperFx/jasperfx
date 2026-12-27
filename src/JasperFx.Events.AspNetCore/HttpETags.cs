using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace JasperFx.Events.AspNetCore;

/// <summary>
/// Formats document and stream versions as HTTP entity tags, and matches them against a request's
/// <c>If-None-Match</c> header. Pure HTTP logic, shared by the streaming results of Marten, Polecat and
/// Fisher (jasperfx#1537).
/// </summary>
/// <remarks>
/// <para>
/// Every tag this class formats is a <b>strong</b>, quoted, opaque value: <c>"17"</c> for a stream version
/// or numeric revision, <c>"3f2504e0-4f89-11d3-9a0c-0305e82c3301"</c> for a Guid version.
/// </para>
/// <para>
/// Matching uses the weak comparison RFC 9110 §13.1.2 requires for <c>If-None-Match</c>: a <c>W/</c>
/// prefix on either side is ignored. The prefix is recognized in either case (<c>w/</c> too), which is
/// what Marten always did; a client that sends it in lower case means the same validator. A <c>*</c>
/// matches any current representation. A null or empty tag never matches anything, <c>*</c> included:
/// with no validator to send back there is nothing a <c>304</c> could confirm.
/// </para>
/// </remarks>
public static class HttpETags
{
    /// <summary>
    /// Format a Guid version as a quoted strong entity tag, e.g.
    /// <c>"3f2504e0-4f89-11d3-9a0c-0305e82c3301"</c>.
    /// </summary>
    public static string Format(Guid version) => "\"" + version.ToString("D") + "\"";

    /// <summary>
    /// Format a stream version or numeric revision as a quoted strong entity tag, e.g. <c>"17"</c>.
    /// </summary>
    public static string Format(long version) => "\"" + version.ToString(CultureInfo.InvariantCulture) + "\"";

    /// <summary>
    /// Format whichever version a document carries: the Guid version when there is one, else the numeric
    /// revision. Null when it carries neither, in which case the response has no entity tag and no
    /// conditional request can match it.
    /// </summary>
    public static string? Format(Guid? version, long? revision)
        => version.HasValue ? Format(version.Value) : revision.HasValue ? Format(revision.Value) : null;

    /// <summary>
    /// Whether the request's <c>If-None-Match</c> header matches <paramref name="etag" /> under weak
    /// comparison, or is the <c>*</c> wildcard. False when the header is missing or empty, or when
    /// <paramref name="etag" /> is null or empty.
    /// </summary>
    public static bool IfNoneMatchMatches(HttpContext context, string? etag)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.Request.Headers.TryGetValue(HeaderNames.IfNoneMatch, out var values)
               && Matches(values, etag);
    }

    /// <summary>
    /// Whether the values of an <c>If-None-Match</c> header match <paramref name="etag" /> under weak
    /// comparison, or contain the <c>*</c> wildcard. Each value may itself be a comma-separated list.
    /// </summary>
    public static bool Matches(StringValues ifNoneMatch, string? etag)
    {
        if (string.IsNullOrEmpty(etag))
        {
            return false;
        }

        var opaque = StripWeakPrefix(etag.AsSpan().Trim());

        foreach (var value in ifNoneMatch)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            foreach (var candidate in value.Split(','))
            {
                var trimmed = candidate.AsSpan().Trim();
                if (trimmed.IsEmpty)
                {
                    continue;
                }

                if (trimmed is "*" || StripWeakPrefix(trimmed).SequenceEqual(opaque))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> StripWeakPrefix(ReadOnlySpan<char> tag)
        => tag.Length >= 2 && (tag[0] == 'W' || tag[0] == 'w') && tag[1] == '/' ? tag[2..] : tag;
}
