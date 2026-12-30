using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using JasperFx.Events.Daemon;

namespace JasperFx.Events.Projections;

/// <summary>
/// marten#6005: the slice of a stream. Every stream belongs to one of <see cref="Count" /> slices, for good, and a
/// projection with a <see cref="AsyncOptions.ShardCount" /> gives each of its shards a range of them
/// (<see cref="SliceRange" />).
/// </summary>
/// <remarks>
/// <para>
/// <b>This function can never change.</b> Another value for a stream would move it to another shard, which has another
/// position: its events would be applied twice, or not at all. The definition, which a store also has to follow in SQL:
/// </para>
/// <list type="number">
/// <item>The bytes of the stream's identity. For a <see cref="Guid" />, its 16 bytes in the order they are written as
/// text (network order, RFC 9562, PostgreSQL's <c>uuid_send()</c>), which is not the order of
/// <see cref="Guid.ToByteArray()" />. For a string, its UTF-8 bytes as stored: no byte order mark, no
/// normalization, no change of case. The tenant is not part of it.</item>
/// <item>SHA-256 of those bytes.</item>
/// <item>The first ten bits of the digest as an unsigned number: <c>(digest[0] &lt;&lt; 2) | (digest[1] &gt;&gt; 6)</c>.
/// The number of slices is two to the tenth, so there is no modulus.</item>
/// </list>
/// </remarks>
public static class StreamSlices
{
    /// <summary>The number of slices. Fixed for good; only how they are grouped into shards can change.</summary>
    public const int Count = 1024;

    /// <summary>The slice of a stream with a <see cref="Guid" /> identity, from 0 up to but not including <see cref="Count" />.</summary>
    public static int For(Guid streamId)
    {
        Span<byte> bytes = stackalloc byte[16];
        streamId.TryWriteBytes(bytes, true, out _);
        return sliceOf(bytes);
    }

    /// <summary>The slice of a stream with a string identity, from 0 up to but not including <see cref="Count" />.</summary>
    public static int For(string streamKey)
    {
        ArgumentNullException.ThrowIfNull(streamKey);
        return sliceOf(Encoding.UTF8.GetBytes(streamKey));
    }

    private static int sliceOf(ReadOnlySpan<byte> identity)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(identity, digest);
        return (digest[0] << 2) | (digest[1] >> 6);
    }

    /// <summary>
    /// The slice of a projection's identity that is a stream: the stream's own id or key, a strong-typed identifier
    /// around one, or a Guid as text. False when it is none of them.
    /// </summary>
    internal static bool TryFor(object identity, StreamIdentity streamIdentity, out int slice)
    {
        slice = 0;

        object value;
        try
        {
            value = ParkedIdentityText.Unwrap(identity);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        switch (value)
        {
            case Guid id when streamIdentity == StreamIdentity.AsGuid:
                slice = For(id);
                return true;

            case string text when streamIdentity == StreamIdentity.AsString:
                slice = For(text);
                return true;

            case string text when Guid.TryParse(text, out var parsed):
                slice = For(parsed);
                return true;

            default:
                return false;
        }
    }
}
