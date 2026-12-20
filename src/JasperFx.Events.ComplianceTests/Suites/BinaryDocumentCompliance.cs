using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// A file stored as a binary document (marten#6351): the name and content type are JSON, the bytes are the
/// <see cref="IBinaryDocument" /> payload.
/// </summary>
public class ComplianceStoredFile : IBinaryDocument
{
    public Guid Id { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public byte[]? BinaryData { get; set; }
}

/// <summary>
/// marten#6351: a document implementing <see cref="IBinaryDocument" /> gets its payload back on every way the store
/// loads a whole document, and every way it writes one carries the payload, null included.
/// </summary>
/// <remarks>
/// Observed only through the document. Where the bytes live (a separate binary column) and that the store's
/// serializers keep them out of the JSON are store-specific, and each store asserts them in its own tests.
/// </remarks>
[RequiresCapability("SupportsBinaryDocuments")]
public abstract class BinaryDocumentCompliance<TFixture> : DocumentStorageComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static readonly Action<DocumentComplianceConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_binary_documents";
        config.AddDocumentType<ComplianceStoredFile>();
    };

    protected override Action<DocumentComplianceConfig> Configuration => _configuration;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync().ConfigureAwait(false);
        await theFixture.CleanDocumentDataAsync().ConfigureAwait(false);
    }

    private void SkipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsBinaryDocuments,
            "This store does not implement IBinaryDocument (marten#6351).");

    private static byte[] bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static ComplianceStoredFile file(string name, byte[]? payload) => new()
    {
        Id = Guid.NewGuid(), FileName = name, ContentType = "text/plain", BinaryData = payload
    };

    private async Task<ComplianceStoredFile?> loadAsync(Guid id)
    {
        await using var query = QuerySession();
        return await query.LoadAsync<ComplianceStoredFile>(id, Cancellation);
    }

    [Fact]
    public async Task the_payload_round_trips_with_the_document()
    {
        SkipUnlessSupported();
        var stored = file("invoice.pdf", bytes("%PDF-1.7"));

        await PersistAsync(stored);

        var loaded = (await loadAsync(stored.Id)).ShouldNotBeNull();
        loaded.FileName.ShouldBe("invoice.pdf");
        loaded.ContentType.ShouldBe("text/plain");
        loaded.BinaryData.ShouldBe(bytes("%PDF-1.7"));
    }

    [Fact]
    public async Task a_null_payload_loads_as_null()
    {
        SkipUnlessSupported();
        var stored = file("empty.txt", null);

        await PersistAsync(stored);

        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldBeNull();
    }

    [Fact]
    public async Task an_empty_payload_is_not_null()
    {
        SkipUnlessSupported();
        var stored = file("zero.txt", []);

        await PersistAsync(stored);

        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldNotBeNull().Length.ShouldBe(0);
    }

    [Fact]
    public async Task storing_again_replaces_and_clears_the_payload()
    {
        SkipUnlessSupported();
        var stored = file("versions.txt", bytes("v1"));
        await PersistAsync(stored);

        stored.BinaryData = bytes("v2");
        await PersistAsync(stored);
        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldBe(bytes("v2"));

        stored.BinaryData = null;
        await PersistAsync(stored);
        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldBeNull();
    }

    [Fact]
    public async Task a_large_payload_round_trips()
    {
        SkipUnlessSupported();
        var payload = new byte[2 * 1024 * 1024];
        new Random(6351).NextBytes(payload);
        var stored = file("big.bin", payload);

        await PersistAsync(stored);

        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldNotBeNull().SequenceEqual(payload)
            .ShouldBeTrue();
    }

    [Fact]
    public async Task load_many_carries_each_payload()
    {
        SkipUnlessSupported();
        var a = file("a.txt", bytes("A"));
        var b = file("b.txt", null);
        await PersistAsync(a, b);

        await using var query = QuerySession();
        var loaded = await query.LoadManyAsync<ComplianceStoredFile>(new[] { a.Id, b.Id }, Cancellation);

        loaded.Count.ShouldBe(2);
        loaded.Single(x => x.Id == a.Id).BinaryData.ShouldBe(bytes("A"));
        loaded.Single(x => x.Id == b.Id).BinaryData.ShouldBeNull();
    }

    [Fact]
    public async Task a_linq_query_for_the_document_carries_the_payload()
    {
        SkipUnlessSupported();
        await PersistAsync(file("a.txt", bytes("A")), file("b.txt", bytes("B")), file("c.txt", null));

        await using var query = QuerySession();
        var ordered = await query.Query<ComplianceStoredFile>()
            .OrderBy(x => x.FileName)
            .ToListAsync(Cancellation);

        ordered.Select(x => x.BinaryData).ShouldBe([bytes("A"), bytes("B"), null]);

        var single = await query.Query<ComplianceStoredFile>()
            .Where(x => x.FileName == "b.txt")
            .ToListAsync(Cancellation);
        single.Single().BinaryData.ShouldBe(bytes("B"));
    }

    [Fact]
    public async Task a_projection_of_the_metadata_still_reads()
    {
        SkipUnlessSupported();
        var stored = file("projected.txt", bytes("lots of bytes"));
        await PersistAsync(stored);

        await using var query = QuerySession();
        var names = await query.Query<ComplianceStoredFile>()
            .Where(x => x.Id == stored.Id)
            .Select(x => x.FileName)
            .ToListAsync(Cancellation);

        names.ShouldBe(["projected.txt"]);
    }
}
