using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace JasperFx.Events.AspNetCore;

/// <summary>
/// What a conditional GET should answer, as decided by <see cref="ConditionalResponses" />.
/// </summary>
public enum ConditionalOutcome
{
    /// <summary>Nothing was found: <c>404 Not Found</c> with an empty body.</summary>
    NotFound,

    /// <summary>
    /// The client's cached representation is current: <c>304 Not Modified</c> with the entity tag and an
    /// empty body.
    /// </summary>
    NotModified,

    /// <summary>Write the representation, with its entity tag when it has one.</summary>
    WriteBody
}

/// <summary>
/// The 200 / 304 / 404 decision every streaming result of Marten, Polecat and Fisher makes for a single
/// document, an aggregate or a stream (jasperfx#1537).
/// </summary>
/// <remarks>
/// <para>
/// Call <see cref="Apply" /> once the store knows whether the resource exists and, if so, its entity tag
/// (from <see cref="HttpETags" />), and before writing any body. On <see cref="ConditionalOutcome.NotFound" />
/// and <see cref="ConditionalOutcome.NotModified" /> the response is complete. On
/// <see cref="ConditionalOutcome.WriteBody" /> the <c>ETag</c> header is set, and the store writes the
/// status code and body as it always has: the success status (200, or 201 from a POST) stays the store's.
/// </para>
/// <para>
/// A store that can tell whether the request matches before it reads the body, as Marten does inside its
/// single-row read, asks <see cref="HttpETags.IfNoneMatchMatches" /> directly and then calls
/// <see cref="Apply" /> with what it found.
/// </para>
/// </remarks>
public static class ConditionalResponses
{
    /// <summary>
    /// Decide the outcome without touching the response.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="found">Whether the document, aggregate or stream exists.</param>
    /// <param name="etag">Its entity tag, or null when it has none (no conditional request can match).</param>
    public static ConditionalOutcome Decide(HttpContext context, bool found, string? etag)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!found)
        {
            return ConditionalOutcome.NotFound;
        }

        return HttpETags.IfNoneMatchMatches(context, etag)
            ? ConditionalOutcome.NotModified
            : ConditionalOutcome.WriteBody;
    }

    /// <summary>
    /// Decide the outcome and write everything but the body: a complete <c>404</c> or <c>304</c>, or the
    /// <c>ETag</c> header ahead of a body the caller then writes.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="found">Whether the document, aggregate or stream exists.</param>
    /// <param name="etag">Its entity tag, or null when it has none.</param>
    /// <returns>The outcome. Write the body only for <see cref="ConditionalOutcome.WriteBody" />.</returns>
    public static ConditionalOutcome Apply(HttpContext context, bool found, string? etag)
    {
        var outcome = Decide(context, found, etag);

        switch (outcome)
        {
            case ConditionalOutcome.NotFound:
                WriteNotFound(context);
                break;

            case ConditionalOutcome.NotModified:
                WriteNotModified(context, etag!);
                break;

            default:
                if (!string.IsNullOrEmpty(etag))
                {
                    context.Response.Headers[HeaderNames.ETag] = etag;
                }

                break;
        }

        return outcome;
    }

    /// <summary>
    /// Write a <c>404 Not Found</c> with an empty body and no entity tag.
    /// </summary>
    public static void WriteNotFound(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.ContentLength = 0;
    }

    /// <summary>
    /// Write a <c>304 Not Modified</c> carrying <paramref name="etag" />, with an empty body.
    /// </summary>
    public static void WriteNotModified(HttpContext context, string etag)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(etag);

        context.Response.StatusCode = StatusCodes.Status304NotModified;
        context.Response.Headers[HeaderNames.ETag] = etag;
        context.Response.ContentLength = 0;
    }
}
