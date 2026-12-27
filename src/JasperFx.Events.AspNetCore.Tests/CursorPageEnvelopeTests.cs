using System.Text;
using System.Text.Json;
using JasperFx.Events.AspNetCore;
using Microsoft.AspNetCore.Http;
using Shouldly;

namespace JasperFx.Events.AspNetCore.Tests;

public class CursorPageEnvelopeTests
{
    private const string Header = "Store-Continuation";

    private static DefaultHttpContext context()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static string body(HttpContext context)
    {
        var stream = (MemoryStream)context.Response.Body;
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void contentLengthMatchesTheBody(HttpContext context)
        => context.Response.ContentLength.ShouldBe(((MemoryStream)context.Response.Body).Length);

    public static IEnumerable<object[]> Writers()
    {
        yield return ["stream"];
        yield return ["non-seekable stream"];
        yield return ["bytes"];
        yield return ["text"];
        yield return ["items"];
    }

    private static Task write(string writer, HttpContext context, string[] items, string? cursor,
        int status = 200, string contentType = "application/json")
    {
        var array = "[" + string.Join(",", items) + "]";
        return writer switch
        {
            "stream" => CursorPageEnvelope.WriteAsync(context, new MemoryStream(Encoding.UTF8.GetBytes(array)), cursor,
                Header, status, contentType),
            "non-seekable stream" => CursorPageEnvelope.WriteAsync(context,
                new NonSeekableStream(Encoding.UTF8.GetBytes(array)), cursor, Header, status, contentType),
            "bytes" => CursorPageEnvelope.WriteAsync(context, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(array),
                cursor, Header, status, contentType),
            "text" => CursorPageEnvelope.WriteAsync(context, array, cursor, Header, status, contentType),
            _ => CursorPageEnvelope.WriteAsync(context, items, cursor, Header, status, contentType)
        };
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task a_page_with_a_next_cursor(string writer)
    {
        var http = context();

        await write(writer, http, ["{\"id\":1}", "{\"id\":2}"], "v1:eyJhIjoxfQ==");

        body(http).ShouldBe("{\"items\":[{\"id\":1},{\"id\":2}],\"nextCursor\":\"v1:eyJhIjoxfQ==\"}");
        http.Response.Headers[Header].ToString().ShouldBe("v1:eyJhIjoxfQ==");
        http.Response.StatusCode.ShouldBe(200);
        http.Response.ContentType.ShouldBe("application/json");
        if (writer != "non-seekable stream")
        {
            contentLengthMatchesTheBody(http);
        }
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task the_last_page_has_a_null_cursor_and_no_header(string writer)
    {
        var http = context();

        await write(writer, http, ["{\"id\":3}"], null);

        body(http).ShouldBe("{\"items\":[{\"id\":3}],\"nextCursor\":null}");
        http.Response.Headers.ContainsKey(Header).ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task an_empty_page(string writer)
    {
        var http = context();

        await write(writer, http, [], null);

        body(http).ShouldBe("{\"items\":[],\"nextCursor\":null}");
        if (writer != "non-seekable stream")
        {
            contentLengthMatchesTheBody(http);
        }
    }

    [Fact]
    public async Task a_non_seekable_stream_leaves_the_content_length_unset()
    {
        var http = context();

        await write("non-seekable stream", http, ["1"], null);

        http.Response.ContentLength.ShouldBeNull();
    }

    [Fact]
    public async Task a_stream_is_read_from_its_current_position()
    {
        var http = context();
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("xxx[1,2]"));
        stream.Position = 3;

        await CursorPageEnvelope.WriteAsync(http, stream, null, Header, 200, "application/json");

        body(http).ShouldBe("{\"items\":[1,2],\"nextCursor\":null}");
        contentLengthMatchesTheBody(http);
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task the_status_and_content_type_are_the_callers(string writer)
    {
        var http = context();

        await write(writer, http, ["1"], null, 203, "application/vnd.issues+json");

        http.Response.StatusCode.ShouldBe(203);
        http.Response.ContentType.ShouldBe("application/vnd.issues+json");
    }

    [Theory]
    [InlineData("Marten-Continuation")]
    [InlineData("Polecat-Continuation")]
    [InlineData("x-next-cursor")]
    public async Task the_continuation_header_is_the_stores_own(string header)
    {
        var http = context();

        await CursorPageEnvelope.WriteAsync(http, "[]", "v1:abc", header, 200, "application/json");

        http.Response.Headers[header].ToString().ShouldBe("v1:abc");
    }

    [Fact]
    public async Task non_ascii_items_are_counted_in_bytes()
    {
        var http = context();

        await CursorPageEnvelope.WriteAsync(http, new[] { "\"Zoë\"", "\"東京\"" }, null, Header, 200,
            "application/json");

        body(http).ShouldBe("{\"items\":[\"Zoë\",\"東京\"],\"nextCursor\":null}");
        contentLengthMatchesTheBody(http);
    }

    [Fact]
    public async Task the_envelope_is_valid_json_whatever_the_cursor_holds()
    {
        var http = context();
        const string cursor = "a\"b\\c\nd\u0001e/+=";

        await CursorPageEnvelope.WriteAsync(http, "[1]", cursor, Header, 200, "application/json");

        using var document = JsonDocument.Parse(body(http));
        document.RootElement.GetProperty("nextCursor").GetString().ShouldBe(cursor);
        document.RootElement.GetProperty("items").GetArrayLength().ShouldBe(1);
    }

    [Theory]
    [InlineData(null, "null")]
    [InlineData("", "\"\"")]
    [InlineData("v1:eyJpZCI6IjEyMyJ9+/=", "\"v1:eyJpZCI6IjEyMyJ9+/=\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData("back\\slash", "\"back\\\\slash\"")]
    [InlineData("tab\tnew\nline", "\"tab\\tnew\\nline\"")]
    [InlineData("bell\u0007", "\"bell\\u0007\"")]
    public void encoding_the_cursor(string? cursor, string expected)
        => CursorPageEnvelope.EncodeCursor(cursor).ShouldBe(expected);

    [Fact]
    public void a_base64_cursor_is_written_exactly_as_before()
    {
        // The stores' cursors are "v1:" + base64. Marten wrote them unescaped, Polecat escaped only quotes and
        // backslashes, Fisher used relaxed JSON escaping: all three agree on every base64 cursor, and so does this.
        var cursor = "v1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"keys\":[\"a/b+c\",42]}"));
        CursorPageEnvelope.EncodeCursor(cursor).ShouldBe("\"" + cursor + "\"");
    }

    [Fact]
    public async Task a_continuation_header_is_required()
        => await Should.ThrowAsync<ArgumentException>(() =>
            CursorPageEnvelope.WriteAsync(context(), "[]", null, " ", 200, "application/json"));

    private sealed class NonSeekableStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
