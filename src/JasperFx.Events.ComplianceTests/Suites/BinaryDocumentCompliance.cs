using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using JasperFx.Metadata;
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
/// A binary document with a string identity (jasperfx#1522).
/// </summary>
public class ComplianceNamedBlob : IBinaryDocument
{
    public string Id { get; set; } = "";
    public byte[]? BinaryData { get; set; }
}

/// <summary>
/// A binary document with numeric revisions, through the <see cref="IRevisioned" /> marker (jasperfx#1522).
/// </summary>
public class ComplianceRevisionedFile : IBinaryDocument, IRevisioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public byte[]? BinaryData { get; set; }
    public int Version { get; set; }
}

/// <summary>
/// A binary document with <see cref="Guid" /> optimistic concurrency (jasperfx#1522).
/// </summary>
public class ComplianceVersionedFile : IBinaryDocument, IVersioned
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public byte[]? BinaryData { get; set; }
    public Guid Version { get; set; }
}

/// <summary>
/// A soft-deleted binary document (jasperfx#1522). Its own type, so the suite's standard configuration stays a plain
/// one.
/// </summary>
public class ComplianceSoftDeletedFile : IBinaryDocument
{
    public Guid Id { get; set; }
    public string FileName { get; set; } = "";
    public byte[]? BinaryData { get; set; }
}

/// <summary>
/// A conjoined-tenancy binary document (jasperfx#1522).
/// </summary>
public class ComplianceTenantFile : IBinaryDocument
{
    public Guid Id { get; set; }
    public string FileName { get; set; } = "";
    public byte[]? BinaryData { get; set; }
}

/// <summary>
/// A plain document pointing at a <see cref="ComplianceStoredFile" />, for the Include fact (jasperfx#1522).
/// </summary>
public class ComplianceFileReference
{
    public Guid Id { get; set; }
    public Guid FileId { get; set; }
}

/// <summary>
/// marten#6351: a document implementing <see cref="IBinaryDocument" /> gets its payload back on every way the store
/// loads a whole document, and every way it writes one carries the payload, null included.
/// </summary>
/// <remarks>
/// <para>
/// Observed only through the document. Where the bytes live (a separate binary column) and that the store's
/// serializers keep them out of the JSON are store-specific, and each store asserts them in its own tests.
/// </para>
/// <para>
/// jasperfx#1522 extended the suite with every binary-document test Marten, Polecat and Fisher had duplicated. Facts
/// that need a feature the session contract leaves out are gated on that feature's own flag (batched queries, bulk
/// insert, identity-map and dirty-tracked sessions, Include, patching, soft deletes, conjoined tenancy, numeric
/// revisions, optimistic concurrency), and each of those facts configures its own document type, so a store that
/// lacks the feature never declares it. The hierarchy facts live in <see cref="DocumentHierarchyCompliance{TFixture}" />.
/// </para>
/// <para>
/// <b>Left in the stores:</b> the column's name and type, adding it by migration, the mapping's column list, the
/// serializers' JSON (casing, resolvers, source-generated contexts), that a metadata projection's SQL never selects
/// the column, compiled queries, and Polecat's version-checked bulk MERGE.
/// </para>
/// </remarks>
[RequiresCapability("SupportsBinaryDocuments")]
public abstract class BinaryDocumentCompliance<TFixture> : DocumentStorageComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static readonly Action<DocumentComplianceConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_binary_documents";
        config.AddDocumentType<ComplianceStoredFile>();
        config.AddDocumentType<ComplianceNamedBlob>();
        config.AddDocumentType<ComplianceFileReference>();
    };

    private static readonly Action<DocumentComplianceConfig> _softDeleted = config =>
    {
        config.SchemaName = "compliance_binary_documents";
        config.AddDocumentType<ComplianceSoftDeletedFile>();
        config.SoftDeleted<ComplianceSoftDeletedFile>();
    };

    private static readonly Action<DocumentComplianceConfig> _conjoined = config =>
    {
        config.SchemaName = "compliance_binary_documents";
        config.AddDocumentType<ComplianceTenantFile>();
        config.Conjoined<ComplianceTenantFile>();
    };

    private static readonly Action<DocumentComplianceConfig> _revisioned = config =>
    {
        config.SchemaName = "compliance_binary_documents";
        config.AddDocumentType<ComplianceRevisionedFile>();
    };

    private static readonly Action<DocumentComplianceConfig> _versioned = config =>
    {
        config.SchemaName = "compliance_binary_documents";
        config.AddDocumentType<ComplianceVersionedFile>();
        config.UseOptimisticConcurrency<ComplianceVersionedFile>();
    };

    protected override Action<DocumentComplianceConfig> Configuration => _configuration;

    private async Task useAsync(Action<DocumentComplianceConfig> configuration)
    {
        await theFixture.ConfigureAsync(configuration).ConfigureAwait(false);
        await theFixture.CleanDocumentDataAsync().ConfigureAwait(false);
    }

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

    // ------------------------------------------------------------ jasperfx#1522: writes

    // Marten, Polecat and Fisher insert_update_and_store_all_write_the_payload
    [Fact]
    public async Task insert_update_and_store_all_write_the_payload()
    {
        SkipUnlessSupported();
        var stored = file("versions.txt", bytes("v1"));

        await using (var session = LightweightSession())
        {
            session.Insert(stored);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldBe(bytes("v1"));

        await using (var session = LightweightSession())
        {
            stored.BinaryData = bytes("v2");
            session.Update(stored);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldBe(bytes("v2"));

        await using (var session = LightweightSession())
        {
            stored.BinaryData = bytes("v3");
            session.Store(stored);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldBe(bytes("v3"));

        // Storing null clears the payload
        await using (var session = LightweightSession())
        {
            stored.BinaryData = null;
            session.Store(stored);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldBeNull();
    }

    // The three stores' bulk_insert_writes_the_payload
    [Fact]
    public async Task bulk_insert_writes_the_payload()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsBulkInsert, "This store does not implement BulkInsertAsync.");

        var files = Enumerable.Range(0, 50)
            .Select(i => file($"bulk-{i}.txt", i % 5 == 0 ? null : bytes($"bulk {i}")))
            .ToArray();

        await theFixture.BulkInsertAsync(files, false, null, Cancellation);

        await using (var query = QuerySession())
        {
            var loaded = await query.Query<ComplianceStoredFile>().ToListAsync(Cancellation);
            loaded.Count.ShouldBe(50);
            foreach (var each in loaded)
            {
                var i = int.Parse(each.FileName.Replace("bulk-", "").Replace(".txt", ""));
                if (i % 5 == 0)
                {
                    each.BinaryData.ShouldBeNull();
                }
                else
                {
                    each.BinaryData.ShouldBe(bytes($"bulk {i}"));
                }
            }
        }

        // Overwriting an existing document carries the payload too
        files[1].BinaryData = bytes("replaced");
        await theFixture.BulkInsertAsync(new[] { files[1] }, true, null, Cancellation);
        (await loadAsync(files[1].Id)).ShouldNotBeNull().BinaryData.ShouldBe(bytes("replaced"));
    }

    // The three stores' patching_leaves_the_payload_alone
    [Fact]
    public async Task patching_leaves_the_payload_alone()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsPatching, "This store does not implement patching (jasperfx#1474).");

        var stored = file("patched.txt", bytes("keep me"));
        await PersistAsync(stored);

        await using (var session = LightweightSession())
        {
            theFixture.Patch<ComplianceStoredFile>(session, stored.Id).Set(x => x.FileName, "renamed.txt");
            await session.SaveChangesAsync(Cancellation);
        }

        var loaded = (await loadAsync(stored.Id)).ShouldNotBeNull();
        loaded.FileName.ShouldBe("renamed.txt");
        loaded.ContentType.ShouldBe("text/plain");
        loaded.BinaryData.ShouldBe(bytes("keep me"));
    }

    // ------------------------------------------------------------ jasperfx#1522: reads

    // The paging half of the three stores' load_many_and_linq_queries_carry_the_payload
    [Fact]
    public async Task a_paged_query_carries_the_payload()
    {
        SkipUnlessSupported();
        await PersistAsync(file("a.txt", bytes("A")), file("b.txt", bytes("B")), file("c.txt", null));

        await using var query = QuerySession();
        var second = await query.Query<ComplianceStoredFile>()
            .OrderByDescending(x => x.FileName)
            .Skip(1)
            .FirstOrDefaultAsync(Cancellation);

        second.ShouldNotBeNull().FileName.ShouldBe("b.txt");
        second.BinaryData.ShouldBe(bytes("B"));
    }

    // The three stores' linq_can_filter_on_whether_there_is_a_payload
    [Fact]
    public async Task linq_can_filter_on_whether_there_is_a_payload()
    {
        SkipUnlessSupported();
        var withBytes = file("with.txt", bytes("some"));
        var empty = file("empty.txt", []);
        var without = file("without.txt", null);
        await PersistAsync(withBytes, empty, without);

        await using var query = QuerySession();

        var missing = await query.Query<ComplianceStoredFile>()
            .Where(x => x.BinaryData == null)
            .ToListAsync(Cancellation);
        missing.Select(x => x.Id).ShouldBe([without.Id]);
        missing.Single().FileName.ShouldBe("without.txt");

        // An empty payload is a payload
        var present = await query.Query<ComplianceStoredFile>()
            .Where(x => x.BinaryData != null)
            .OrderBy(x => x.FileName)
            .ToListAsync(Cancellation);
        present.Select(x => x.Id).ShouldBe([empty.Id, withBytes.Id]);
        present[1].BinaryData.ShouldBe(bytes("some"));

        // And the null check composes with an ordinary predicate
        var named = await query.Query<ComplianceStoredFile>()
            .Where(x => x.BinaryData != null && x.FileName == "with.txt")
            .ToListAsync(Cancellation);
        named.Select(x => x.Id).ShouldBe([withBytes.Id]);
    }

    // Polecat and Fisher linq_refuses_to_compare_the_payload_to_anything_but_null. Marten translates the comparison.
    [Fact]
    public async Task linq_refuses_to_compare_the_payload_to_anything_but_null()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.RefusesBinaryPayloadComparisons,
            "This store translates a comparison of the payload rather than refusing it.");

        await PersistAsync(file("some.txt", bytes("some")));

        await using var query = QuerySession();
        var payload = bytes("some");

        await Should.ThrowAsync<BadLinqExpressionException>(async () =>
            await query.Query<ComplianceStoredFile>().Where(x => x.BinaryData == payload).ToListAsync(Cancellation));
    }

    // The three stores' batched_queries_carry_the_payload, with Polecat's extra FirstOrDefault and per-id checks
    [Fact]
    public async Task batched_queries_carry_the_payload()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsBatchedDocumentQueries,
            "This store does not implement CreateDocumentBatch.");

        var one = file("one.txt", bytes("1"));
        var two = file("two.txt", bytes("2"));
        var none = file("none.txt", null);
        await PersistAsync(one, two, none);

        await using var query = QuerySession();
        var batch = theFixture.CreateDocumentBatch(query);
        var loaded = batch.Load<ComplianceStoredFile>(one.Id);
        var many = batch.LoadMany<ComplianceStoredFile>(one.Id, two.Id, none.Id);
        var queried = batch.Query<ComplianceStoredFile>(x => x.FileName == "two.txt");
        var first = batch.FirstOrDefault<ComplianceStoredFile>(x => x.FileName == "one.txt");
        await batch.ExecuteAsync(Cancellation);

        (await loaded).ShouldNotBeNull().BinaryData.ShouldBe(bytes("1"));

        var loadedMany = await many;
        loadedMany.Count.ShouldBe(3);
        loadedMany.Single(x => x.Id == two.Id).BinaryData.ShouldBe(bytes("2"));
        loadedMany.Single(x => x.Id == none.Id).BinaryData.ShouldBeNull();

        (await queried).Single().BinaryData.ShouldBe(bytes("2"));
        (await first).ShouldNotBeNull().BinaryData.ShouldBe(bytes("1"));
    }

    // Marten and Fisher include_carries_the_payload_of_the_included_document
    [Fact]
    public async Task include_carries_the_payload_of_the_included_document()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsInclude, "This store does not implement QueryWithIncludeAsync.");

        var stored = file("included.txt", bytes("included"));
        var reference = new ComplianceFileReference { Id = Guid.NewGuid(), FileId = stored.Id };
        await using (var session = LightweightSession())
        {
            session.Store(stored);
            session.Store(reference);
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = QuerySession();
        var included = new List<ComplianceStoredFile>();
        var references = await theFixture.QueryWithIncludeAsync<ComplianceFileReference, ComplianceStoredFile>(
            query, x => x.FileId, included.Add, Cancellation);

        references.Single().Id.ShouldBe(reference.Id);
        included.Single().Id.ShouldBe(stored.Id);
        included.Single().BinaryData.ShouldBe(bytes("included"));
    }

    // The three stores' works_with_a_string_identity, with Polecat's load many
    [Fact]
    public async Task works_with_a_string_identity()
    {
        SkipUnlessSupported();
        await PersistAsync(new ComplianceNamedBlob { Id = "blobs/one", BinaryData = bytes("named") },
            new ComplianceNamedBlob { Id = "blobs/two", BinaryData = null });

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceNamedBlob>("blobs/one", Cancellation)).ShouldNotBeNull()
            .BinaryData.ShouldBe(bytes("named"));

        var many = await query.LoadManyAsync<ComplianceNamedBlob>(new[] { "blobs/one", "blobs/two" }, Cancellation);
        many.Count.ShouldBe(2);
        many.Single(x => x.Id == "blobs/one").BinaryData.ShouldBe(bytes("named"));
        many.Single(x => x.Id == "blobs/two").BinaryData.ShouldBeNull();
    }

    // ------------------------------------------------------------ jasperfx#1522: sessions

    // The three stores' identity_map_returns_the_same_instance_with_the_payload, and the identity-map case of
    // store_and_load_round_trip. Marten and Fisher also answer a query with the tracked instance; Polecat's copy loads
    // twice, so that is what is shared.
    [Fact]
    public async Task identity_map_returns_the_same_instance_with_the_payload()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsIdentityMapSessions, "This store does not implement IdentitySession.");

        var stored = file("mapped.txt", bytes("mapped"));
        await PersistAsync(stored);

        await using var session = theFixture.IdentitySession();
        var first = await session.LoadAsync<ComplianceStoredFile>(stored.Id, Cancellation);
        var second = await session.LoadAsync<ComplianceStoredFile>(stored.Id, Cancellation);

        first.ShouldNotBeNull().BinaryData.ShouldBe(bytes("mapped"));
        second.ShouldBeSameAs(first);
    }

    // Marten and Fisher dirty_tracking_saves_a_change_to_the_payload_alone
    [Fact]
    public async Task dirty_tracking_saves_a_change_to_the_payload_alone()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsDirtyTrackedSessions, "This store does not implement DirtyTrackedSession.");

        var stored = file("dirty.txt", bytes("before"));
        await PersistAsync(stored);

        // A new array
        await using (var session = theFixture.DirtyTrackedSession())
        {
            var loaded = (await session.LoadAsync<ComplianceStoredFile>(stored.Id, Cancellation)).ShouldNotBeNull();
            loaded.BinaryData.ShouldBe(bytes("before"));
            loaded.BinaryData = bytes("after");
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldBe(bytes("after"));

        // The same array, changed in place
        await using (var session = theFixture.DirtyTrackedSession())
        {
            var loaded = (await session.LoadAsync<ComplianceStoredFile>(stored.Id, Cancellation)).ShouldNotBeNull();
            loaded.BinaryData.ShouldNotBeNull()[0] = (byte)'A';
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldBe(bytes("After"));

        // Cleared
        await using (var session = theFixture.DirtyTrackedSession())
        {
            var loaded = (await session.LoadAsync<ComplianceStoredFile>(stored.Id, Cancellation)).ShouldNotBeNull();
            loaded.BinaryData = null;
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldBeNull();
    }

    // Marten and Fisher dirty_tracking_writes_nothing_when_nothing_changed. They read the row's last-modified
    // timestamp; the portable witness is the optimistic-concurrency version, which every write moves.
    [Fact]
    public async Task dirty_tracking_writes_nothing_when_nothing_changed()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsDirtyTrackedSessions, "This store does not implement DirtyTrackedSession.");
        Assert.SkipUnless(theFixture.SupportsOptimisticConcurrency,
            "The fact reads the optimistic-concurrency version to tell whether anything was written.");
        await useAsync(_versioned);

        var stored = new ComplianceVersionedFile { Id = Guid.NewGuid(), Name = "unchanged", BinaryData = bytes("same") };
        await PersistAsync(stored);

        Guid before;
        await using (var query = QuerySession())
        {
            before = (await query.LoadAsync<ComplianceVersionedFile>(stored.Id, Cancellation)).ShouldNotBeNull()
                .Version;
        }

        await using (var session = theFixture.DirtyTrackedSession())
        {
            var loaded = (await session.LoadAsync<ComplianceVersionedFile>(stored.Id, Cancellation)).ShouldNotBeNull();
            loaded.BinaryData = bytes("same"); // equal content in a different array
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var query = QuerySession())
        {
            (await query.LoadAsync<ComplianceVersionedFile>(stored.Id, Cancellation)).ShouldNotBeNull()
                .Version.ShouldBe(before);
        }
    }

    // Marten and Fisher dirty_tracking_follows_the_payload_after_a_save
    [Fact]
    public async Task dirty_tracking_follows_the_payload_after_a_save()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsDirtyTrackedSessions, "This store does not implement DirtyTrackedSession.");

        var stored = file("tracked.txt", bytes("one"));

        await using var session = theFixture.DirtyTrackedSession();
        session.Store(stored);
        await session.SaveChangesAsync(Cancellation);

        // The re-baseline after the save tracks the stored document, payload included
        stored.BinaryData = bytes("two");
        await session.SaveChangesAsync(Cancellation);
        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldBe(bytes("two"));

        stored.BinaryData = bytes("three");
        await session.SaveChangesAsync(Cancellation);
        (await loadAsync(stored.Id)).ShouldNotBeNull().BinaryData.ShouldBe(bytes("three"));
    }

    // ------------------------------------------------------------ jasperfx#1522: storage options

    // The three stores' soft_deleted_binary_documents_keep_their_payload
    [Fact]
    public async Task soft_deleted_binary_documents_keep_their_payload()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsSoftDeleteOperators,
            "This store does not implement the soft-delete seam (jasperfx#785).");
        await useAsync(_softDeleted);

        var stored = new ComplianceSoftDeletedFile { Id = Guid.NewGuid(), FileName = "deleted.txt", BinaryData = bytes("still here") };
        await PersistAsync(stored);

        await using (var session = LightweightSession())
        {
            session.Delete<ComplianceSoftDeletedFile>(stored.Id);
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var query = QuerySession())
        {
            (await query.Query<ComplianceSoftDeletedFile>().Where(x => x.Id == stored.Id).ToListAsync(Cancellation))
                .ShouldBeEmpty();

            var deleted = await theFixture.QuerySoftDeletedAsync<ComplianceSoftDeletedFile>(query,
                SoftDeleteFilter.IsDeleted, Cancellation);
            deleted.Single().Id.ShouldBe(stored.Id);
            deleted.Single().BinaryData.ShouldBe(bytes("still here"));
        }

        await using (var session = LightweightSession())
        {
            theFixture.UndoDeleteWhere<ComplianceSoftDeletedFile>(session, x => x.Id == stored.Id);
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var query = QuerySession())
        {
            (await query.LoadAsync<ComplianceSoftDeletedFile>(stored.Id, Cancellation)).ShouldNotBeNull()
                .BinaryData.ShouldBe(bytes("still here"));
        }
    }

    // The three stores' conjoined_tenancy_keeps_each_tenants_payload
    [Fact]
    public async Task conjoined_tenancy_keeps_each_tenants_payload()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsConjoinedDocuments,
            "This store does not implement conjoined document tenancy (jasperfx#898).");
        await useAsync(_conjoined);

        var id = Guid.NewGuid();

        await using (var red = LightweightSession("red"))
        {
            red.Store(new ComplianceTenantFile { Id = id, FileName = "shared.txt", BinaryData = bytes("red") });
            await red.SaveChangesAsync(Cancellation);
        }

        await using (var blue = LightweightSession("blue"))
        {
            blue.Store(new ComplianceTenantFile { Id = id, FileName = "shared.txt", BinaryData = bytes("blue") });
            await blue.SaveChangesAsync(Cancellation);
        }

        await using (var red = QuerySession("red"))
        {
            (await red.LoadAsync<ComplianceTenantFile>(id, Cancellation)).ShouldNotBeNull()
                .BinaryData.ShouldBe(bytes("red"));
            (await red.Query<ComplianceTenantFile>().ToListAsync(Cancellation)).Single()
                .BinaryData.ShouldBe(bytes("red"));
        }

        await using (var blue = QuerySession("blue"))
        {
            (await blue.LoadAsync<ComplianceTenantFile>(id, Cancellation)).ShouldNotBeNull()
                .BinaryData.ShouldBe(bytes("blue"));
        }

        if (!theFixture.SupportsBulkInsert)
        {
            return;
        }

        // Marten and Fisher: a bulk insert into a third tenant keeps its own payload too
        await theFixture.BulkInsertAsync(
            new[] { new ComplianceTenantFile { Id = id, FileName = "shared.txt", BinaryData = bytes("green") } },
            false, "green", Cancellation);

        await using (var green = QuerySession("green"))
        {
            (await green.LoadAsync<ComplianceTenantFile>(id, Cancellation)).ShouldNotBeNull()
                .BinaryData.ShouldBe(bytes("green"));
        }

        await using (var red = QuerySession("red"))
        {
            (await red.LoadAsync<ComplianceTenantFile>(id, Cancellation)).ShouldNotBeNull()
                .BinaryData.ShouldBe(bytes("red"));
        }
    }

    // The three stores' works_with_numeric_revisions
    [Fact]
    public async Task works_with_numeric_revisions()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsNumericRevisions, "This store does not implement numeric revisions.");
        await useAsync(_revisioned);

        var doc = new ComplianceRevisionedFile { Id = Guid.NewGuid(), Name = "rev", BinaryData = bytes("r1") };
        await PersistAsync(doc);

        await using (var session = LightweightSession())
        {
            var loaded = (await session.LoadAsync<ComplianceRevisionedFile>(doc.Id, Cancellation)).ShouldNotBeNull();
            loaded.Version.ShouldBe(1);
            loaded.BinaryData.ShouldBe(bytes("r1"));

            loaded.BinaryData = bytes("r2");
            loaded.Version = 0; // let the store assign the next revision
            session.Store(loaded);
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = QuerySession();
        var reloaded = (await query.LoadAsync<ComplianceRevisionedFile>(doc.Id, Cancellation)).ShouldNotBeNull();
        reloaded.Version.ShouldBe(2);
        reloaded.BinaryData.ShouldBe(bytes("r2"));
    }

    // The three stores' works_with_optimistic_concurrency
    [Fact]
    public async Task works_with_optimistic_concurrency()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsOptimisticConcurrency,
            "This store does not implement Guid optimistic concurrency (jasperfx#819).");
        await useAsync(_versioned);

        var doc = new ComplianceVersionedFile { Id = Guid.NewGuid(), Name = "ver", BinaryData = bytes("v1") };
        await PersistAsync(doc);

        Guid first;
        await using (var session = LightweightSession())
        {
            var loaded = (await session.LoadAsync<ComplianceVersionedFile>(doc.Id, Cancellation)).ShouldNotBeNull();
            loaded.Version.ShouldNotBe(Guid.Empty);
            loaded.BinaryData.ShouldBe(bytes("v1"));
            first = loaded.Version;

            loaded.BinaryData = bytes("v2");
            session.Store(loaded);
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = QuerySession();
        var reloaded = (await query.LoadAsync<ComplianceVersionedFile>(doc.Id, Cancellation)).ShouldNotBeNull();
        reloaded.BinaryData.ShouldBe(bytes("v2"));
        reloaded.Version.ShouldNotBe(first);
    }
}
