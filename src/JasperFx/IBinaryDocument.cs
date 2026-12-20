#nullable enable
namespace JasperFx;

/// <summary>
///     Optionally implement this interface on a document type to store a binary payload (a file, an image, a
///     serialized blob) beside the document's JSON. A store that supports it keeps <see cref="BinaryData" />
///     out of the JSON body and writes it to its own binary column on the document's table (PostgreSQL
///     <c>bytea</c>, SQL Server <c>varbinary(max)</c>, SQLite <c>BLOB</c>), then puts the bytes back on the
///     document whenever it is loaded. The rest of the document is stored as JSON as usual, so it can still be
///     queried, indexed and patched.
/// </summary>
/// <remarks>
///     <para>
///         Shared by Marten, Polecat and Fisher, next to <see cref="IRevisioned" /> and
///         <see cref="ILongVersioned" />. First implemented by Marten (marten#6351).
///     </para>
///     <para>
///         The store's own serializers leave <see cref="BinaryData" /> out of the JSON in both directions, so raw
///         JSON reads never carry the bytes, and the payload is held in memory whole on both write and read. Keep
///         very large or streamed content in a blob store and put a reference on the document instead.
///     </para>
/// </remarks>
public interface IBinaryDocument
{
    /// <summary>
    ///     The binary payload, stored in the document table's binary column rather than in the JSON. Null stores a
    ///     SQL NULL.
    /// </summary>
    byte[]? BinaryData { get; set; }
}
