using System.Text;
using Microsoft.AspNetCore.Http;

namespace JasperFx.Events.AspNetCore;

/// <summary>
/// Writes one keyset ("cursor") page as the JSON envelope Marten, Polecat and Fisher all send:
/// <c>{"items":[…],"nextCursor":"…"}</c>, with <c>nextCursor</c> null after the last page (jasperfx#1537).
/// </summary>
/// <remarks>
/// <para>
/// <b>The items are written as the store read them.</b> Every overload takes the page's items as UTF-8 or
/// JSON text and copies them into the response around the envelope, never decoding them into objects and
/// never concatenating the whole page into one string. Hand over bytes where the store's page read can
/// produce them: that is the overload that avoids every copy.
/// </para>
/// <para>
/// <b>The continuation header name is the store's.</b> Marten sends <c>Marten-Continuation</c>, Polecat
/// <c>Polecat-Continuation</c> and Fisher <c>x-next-cursor</c>, and clients depend on each, so every
/// overload takes it as an argument. The header carries the same cursor as the envelope, and is left off
/// after the last page.
/// </para>
/// <para>
/// <b>The cursor is written as a JSON string</b>, with quotes, backslashes and control characters escaped,
/// and nothing else. A cursor in the stores' <c>v1:</c> base64 format needs no escaping, so it comes out
/// byte for byte as each store wrote it before; any other cursor still yields valid JSON.
/// </para>
/// <para>
/// The status code and content type are the caller's, from its result's <c>OnFoundStatus</c> and
/// <c>ContentType</c>. <c>Content-Length</c> is set whenever the length is known up front.
/// </para>
/// </remarks>
public static class CursorPageEnvelope
{
    /// <summary>The envelope's property holding the page's items.</summary>
    public const string ItemsPropertyName = "items";

    /// <summary>The envelope's property holding the cursor for the next page, or null.</summary>
    public const string NextCursorPropertyName = "nextCursor";

    private static readonly byte[] Prefix = Encoding.UTF8.GetBytes("{\"" + ItemsPropertyName + "\":");
    private static readonly byte[] OpenArray = "["u8.ToArray();
    private static readonly byte[] CloseArray = "]"u8.ToArray();
    private static readonly byte[] Comma = ","u8.ToArray();

    /// <summary>
    /// Write a page whose items are a UTF-8 JSON array, brackets included, in a stream. The stream is read
    /// from its current position to its end and is not disposed. <c>Content-Length</c> is set when the
    /// stream can seek.
    /// </summary>
    public static async Task WriteAsync(HttpContext context, Stream itemsArrayUtf8, string? nextCursor,
        string continuationHeader, int statusCode, string contentType)
    {
        ArgumentNullException.ThrowIfNull(itemsArrayUtf8);
        var suffix = Begin(context, nextCursor, continuationHeader, statusCode, contentType);

        if (itemsArrayUtf8.CanSeek)
        {
            context.Response.ContentLength =
                Prefix.Length + (itemsArrayUtf8.Length - itemsArrayUtf8.Position) + suffix.Length;
        }

        var body = context.Response.Body;
        var cancellation = context.RequestAborted;
        await body.WriteAsync(Prefix, cancellation).ConfigureAwait(false);
        await itemsArrayUtf8.CopyToAsync(body, cancellation).ConfigureAwait(false);
        await body.WriteAsync(suffix, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// Write a page whose items are a UTF-8 JSON array, brackets included.
    /// </summary>
    public static async Task WriteAsync(HttpContext context, ReadOnlyMemory<byte> itemsArrayUtf8,
        string? nextCursor, string continuationHeader, int statusCode, string contentType)
    {
        var suffix = Begin(context, nextCursor, continuationHeader, statusCode, contentType);
        context.Response.ContentLength = Prefix.Length + itemsArrayUtf8.Length + suffix.Length;

        var body = context.Response.Body;
        var cancellation = context.RequestAborted;
        await body.WriteAsync(Prefix, cancellation).ConfigureAwait(false);
        await body.WriteAsync(itemsArrayUtf8, cancellation).ConfigureAwait(false);
        await body.WriteAsync(suffix, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// Write a page whose items are a JSON array, brackets included, as text.
    /// </summary>
    public static Task WriteAsync(HttpContext context, string itemsArrayJson, string? nextCursor,
        string continuationHeader, int statusCode, string contentType)
    {
        ArgumentNullException.ThrowIfNull(itemsArrayJson);
        return WriteAsync(context, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(itemsArrayJson), nextCursor,
            continuationHeader, statusCode, contentType);
    }

    /// <summary>
    /// Write a page whose items are each one JSON document as text. The array brackets and the commas
    /// between the items are written here; the items are encoded one at a time.
    /// </summary>
    public static async Task WriteAsync(HttpContext context, IReadOnlyList<string> itemsJson, string? nextCursor,
        string continuationHeader, int statusCode, string contentType)
    {
        ArgumentNullException.ThrowIfNull(itemsJson);
        var suffix = Begin(context, nextCursor, continuationHeader, statusCode, contentType);

        long length = Prefix.Length + OpenArray.Length + CloseArray.Length + suffix.Length;
        for (var i = 0; i < itemsJson.Count; i++)
        {
            length += Encoding.UTF8.GetByteCount(itemsJson[i]) + (i > 0 ? Comma.Length : 0);
        }

        context.Response.ContentLength = length;

        var body = context.Response.Body;
        var cancellation = context.RequestAborted;
        await body.WriteAsync(Prefix, cancellation).ConfigureAwait(false);
        await body.WriteAsync(OpenArray, cancellation).ConfigureAwait(false);
        for (var i = 0; i < itemsJson.Count; i++)
        {
            if (i > 0)
            {
                await body.WriteAsync(Comma, cancellation).ConfigureAwait(false);
            }

            await body.WriteAsync(Encoding.UTF8.GetBytes(itemsJson[i]), cancellation).ConfigureAwait(false);
        }

        await body.WriteAsync(CloseArray, cancellation).ConfigureAwait(false);
        await body.WriteAsync(suffix, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// The cursor as the envelope writes it: <c>null</c>, or a JSON string literal with quotes,
    /// backslashes and control characters escaped.
    /// </summary>
    public static string EncodeCursor(string? cursor)
    {
        if (cursor == null)
        {
            return "null";
        }

        var builder = new StringBuilder(cursor.Length + 2);
        builder.Append('"');
        foreach (var c in cursor)
        {
            switch (c)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                default:
                    if (c < ' ')
                    {
                        builder.Append("\\u").Append(((int)c).ToString("x4"));
                    }
                    else
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>
    /// Sets the status, content type and continuation header, and returns the envelope's closing bytes.
    /// </summary>
    private static byte[] Begin(HttpContext context, string? nextCursor, string continuationHeader, int statusCode,
        string contentType)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(continuationHeader);
        ArgumentException.ThrowIfNullOrEmpty(contentType);

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = contentType;

        if (nextCursor != null)
        {
            context.Response.Headers[continuationHeader] = nextCursor;
        }

        return Encoding.UTF8.GetBytes(",\"" + NextCursorPropertyName + "\":" + EncodeCursor(nextCursor) + "}");
    }
}
