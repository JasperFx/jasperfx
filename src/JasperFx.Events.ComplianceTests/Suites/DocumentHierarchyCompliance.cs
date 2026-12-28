using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// A document hierarchy kept in its root's table: which rows a load, a query and a delete reach through the root and
/// through each sub-class, and that every row comes back as its own type (jasperfx#1471).
/// </summary>
/// <remarks>
/// <para>
/// The contract has had the configuration hook since jasperfx#870 (<see cref="DocumentComplianceConfig.SubClasses" />),
/// but only the diagnostics suite read it. Ported from Marten's <c>DocumentDbTests.HierarchicalStorage</c>
/// (<c>persist_and_load_for_hierarchy_Tests</c>, <c>delete_by_where_for_hierarchy_Tests</c>,
/// <c>Bug_1484_store_overloads_Tests</c>), Polecat's <c>Polecat.DocumentDbTests.Storage.document_hierarchy_tests</c> and
/// Fisher's <c>Fisher.Tests.Documents.document_hierarchies</c>.
/// </para>
/// <para>
/// <b>Left in the stores:</b> the discriminator column, aliases, auto-discovery of sub-classes and abstract roots (DDL
/// and configuration), the identity-map facts (no shared session tracking), and interface roots.
/// </para>
/// </remarks>
/// <summary>
/// The root of a binary document hierarchy (jasperfx#1522).
/// </summary>
public class ComplianceAttachment : IBinaryDocument
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public byte[]? BinaryData { get; set; }
}

/// <summary>
/// A sub-class of <see cref="ComplianceAttachment" />, binary through its root (jasperfx#1522).
/// </summary>
public class ComplianceImageAttachment : ComplianceAttachment
{
    public int Width { get; set; }
}

/// <summary>
/// A hierarchy root that is not a binary document (jasperfx#1522).
/// </summary>
public class CompliancePlainRoot
{
    public Guid Id { get; set; }
}

/// <summary>
/// A binary sub-class under a root that is not binary, which every store refuses (jasperfx#1522).
/// </summary>
public class ComplianceBinarySubClass : CompliancePlainRoot, IBinaryDocument
{
    public byte[]? BinaryData { get; set; }
}

[RequiresCapability("SupportsDocumentHierarchies")]
public abstract class DocumentHierarchyCompliance<TFixture> : DocumentStorageComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static readonly Action<DocumentComplianceConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_hierarchies";
        config.AddDocumentType<ComplianceVehicle>();
        config.AddSubClass<ComplianceVehicle, ComplianceTruck>();
        config.AddSubClass<ComplianceVehicle, ComplianceBus>();
    };

    protected override Action<DocumentComplianceConfig> Configuration => _configuration;

    public override async ValueTask InitializeAsync()
    {
        await theFixture.InitializeAsync().ConfigureAwait(false);

        if (!theFixture.SupportsDocumentHierarchies)
        {
            return;
        }

        await theFixture.ConfigureAsync(Configuration).ConfigureAwait(false);
        await theFixture.CleanDocumentDataAsync().ConfigureAwait(false);
    }

    private void skipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsDocumentHierarchies,
            "This store does not replay DocumentComplianceConfig.SubClasses (jasperfx#870).");

    private readonly ComplianceVehicle _car1 = new() { Id = Guid.NewGuid(), Make = "Ford" };
    private readonly ComplianceVehicle _car2 = new() { Id = Guid.NewGuid(), Make = "Honda" };
    private readonly ComplianceTruck _truck1 = new() { Id = Guid.NewGuid(), Make = "Daf", Axles = 3 };
    private readonly ComplianceTruck _truck2 = new() { Id = Guid.NewGuid(), Make = "Volvo", Axles = 2 };
    private readonly ComplianceBus _bus1 = new() { Id = Guid.NewGuid(), Make = "Dennis", Seats = 70 };
    private readonly ComplianceBus _bus2 = new() { Id = Guid.NewGuid(), Make = "Volvo", Seats = 50 };

    /// <summary>
    /// Every vehicle stored through the ROOT type, as Marten's <c>loadData()</c> does (<c>Store(user1, admin1, ...)</c>
    /// infers the root), so the store has to place each by its runtime type.
    /// </summary>
    private Task loadDataAsync() => PersistAsync<ComplianceVehicle>(_car1, _car2, _truck1, _truck2, _bus1, _bus2);

    private async Task<int> countAsync<T>() where T : notnull
    {
        await using var query = QuerySession();
        return await query.Query<T>().CountAsync(Cancellation);
    }

    // ------------------------------------------------------------ load

    // Marten persist_and_load_for_hierarchy_Tests.persist_and_load_subclass; Polecat store_and_load_subclass_as_base
    // and store_and_load_subclass_directly; Fisher loading_through_the_base_returns_the_subclass
    [Fact]
    public async Task persist_and_load_subclass()
    {
        skipUnlessSupported();
        await PersistAsync(_truck1);

        await using var query = QuerySession();
        var asRoot = (await query.LoadAsync<ComplianceVehicle>(_truck1.Id, Cancellation)).ShouldNotBeNull();
        var truck = asRoot.ShouldBeOfType<ComplianceTruck>();
        truck.Make.ShouldBe("Daf");
        truck.Axles.ShouldBe(3);

        var asSubClass = (await query.LoadAsync<ComplianceTruck>(_truck1.Id, Cancellation)).ShouldNotBeNull();
        asSubClass.Axles.ShouldBe(3);
    }

    // Marten persist_and_load_for_hierarchy_Tests.persist_and_load_top_level
    [Fact]
    public async Task persist_and_load_top_level()
    {
        skipUnlessSupported();
        await PersistAsync(_car1);

        await using var query = QuerySession();
        var loaded = (await query.LoadAsync<ComplianceVehicle>(_car1.Id, Cancellation)).ShouldNotBeNull();
        loaded.ShouldBeOfType<ComplianceVehicle>();
        loaded.Make.ShouldBe("Ford");
    }

    // Fisher document_hierarchies.loading_a_subclass_by_another_subclass_id_returns_null
    [Fact]
    public async Task loading_a_subclass_by_another_subclass_id_returns_null()
    {
        skipUnlessSupported();
        await loadDataAsync();

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceBus>(_truck1.Id, Cancellation)).ShouldBeNull();
        (await query.LoadAsync<ComplianceTruck>(_car1.Id, Cancellation)).ShouldBeNull();
    }

    // Polecat document_hierarchy_tests.load_many_returns_mixed_types
    [Fact]
    public async Task load_many_through_the_root_returns_mixed_types()
    {
        skipUnlessSupported();
        await loadDataAsync();

        await using var query = QuerySession();
        var loaded = await query.LoadManyAsync<ComplianceVehicle>(new[] { _car1.Id, _truck1.Id, _bus1.Id }, Cancellation);

        loaded.Count.ShouldBe(3);
        loaded.Single(x => x.Id == _car1.Id).ShouldBeOfType<ComplianceVehicle>();
        loaded.Single(x => x.Id == _truck1.Id).ShouldBeOfType<ComplianceTruck>().Axles.ShouldBe(3);
        loaded.Single(x => x.Id == _bus1.Id).ShouldBeOfType<ComplianceBus>().Seats.ShouldBe(70);
    }

    // ------------------------------------------------------------ query

    // Polecat document_hierarchy_tests.query_all_returns_mixed_types; Fisher
    // querying_the_base_returns_every_subclass_as_its_own_type
    [Fact]
    public async Task querying_the_root_returns_every_subclass_as_its_own_type()
    {
        skipUnlessSupported();
        await loadDataAsync();

        await using var query = QuerySession();
        var all = await query.Query<ComplianceVehicle>().ToListAsync(Cancellation);

        all.Count.ShouldBe(6);
        all.OfType<ComplianceTruck>().Select(x => x.Id).OrderBy(x => x)
            .ShouldBe(new[] { _truck1.Id, _truck2.Id }.OrderBy(x => x));
        all.OfType<ComplianceBus>().Select(x => x.Seats).OrderBy(x => x).ShouldBe([50, 70]);
        all.Count(x => x.GetType() == typeof(ComplianceVehicle)).ShouldBe(2);
    }

    // Polecat document_hierarchy_tests.query_specific_subclass; Fisher querying_a_subclass_narrows_to_it and
    // the_subclass_narrowing_reaches_the_database
    [Fact]
    public async Task querying_a_subclass_narrows_to_it()
    {
        skipUnlessSupported();
        await loadDataAsync();

        await using var query = QuerySession();
        var trucks = await query.Query<ComplianceTruck>().ToListAsync(Cancellation);
        trucks.Select(x => x.Make).OrderBy(x => x).ShouldBe(["Daf", "Volvo"]);

        (await query.Query<ComplianceBus>().CountAsync(Cancellation)).ShouldBe(2);
        (await query.Query<ComplianceVehicle>().CountAsync(Cancellation)).ShouldBe(6);
    }

    // Fisher document_hierarchies.a_predicate_composes_with_the_subclass_narrowing; Polecat
    // linq_where_on_base_returns_correct_subclass
    [Fact]
    public async Task a_predicate_composes_with_the_subclass_narrowing()
    {
        skipUnlessSupported();
        await loadDataAsync();

        await using var query = QuerySession();

        // Two Volvos, one of each sub-class: the narrowing has to keep the bus out
        (await query.Query<ComplianceTruck>().Where(x => x.Make == "Volvo").ToListAsync(Cancellation))
            .Select(x => x.Id).ShouldBe([_truck2.Id]);

        (await query.Query<ComplianceVehicle>().Where(x => x.Make == "Volvo").ToListAsync(Cancellation))
            .Select(x => x.GetType()).OrderBy(x => x.Name).ShouldBe([typeof(ComplianceBus), typeof(ComplianceTruck)]);

        (await query.Query<ComplianceBus>().Where(x => x.Seats > 60).ToListAsync(Cancellation))
            .Select(x => x.Id).ShouldBe([_bus1.Id]);
    }

    /// <remarks>
    /// An OR inside a sub-class query has to stay inside the narrowing: <c>a OR (b AND doc_type)</c> lets a sibling
    /// through.
    /// </remarks>
    // Marten LinqTests.Bugs.Bug_997_or_queries_with_hierarchical_docs.query_with_or_on_child_document
    [Fact]
    public async Task an_or_predicate_stays_inside_the_subclass_narrowing()
    {
        skipUnlessSupported();
        await loadDataAsync();

        await using var query = QuerySession();
        (await query.Query<ComplianceTruck>()
                .Where(x => x.Make == "Daf" || x.Make == "Volvo")
                .OrderBy(x => x.Make).Select(x => x.Make).ToListAsync(Cancellation))
            .ShouldBe(["Daf", "Volvo"]);
    }

    // Marten Bug_1484_store_overloads_Tests (params, array); Polecat upsert_subclass_preserves_doc_type
    [Fact]
    public async Task storing_a_subclass_again_keeps_it_that_subclass()
    {
        skipUnlessSupported();
        await PersistAsync(_truck1, _truck2);

        _truck1.Axles = 4;
        await PersistAsync(_truck1);

        await using var query = QuerySession();
        (await query.Query<ComplianceTruck>().CountAsync(Cancellation)).ShouldBe(2);
        (await query.LoadAsync<ComplianceVehicle>(_truck1.Id, Cancellation)).ShouldBeOfType<ComplianceTruck>()
            .Axles.ShouldBe(4);
    }

    // ------------------------------------------------------------ delete

    // Marten persist_and_load_for_hierarchy_Tests.persist_and_delete_subclass; Polecat delete_subclass_document
    [Fact]
    public async Task persist_and_delete_subclass_by_document()
    {
        skipUnlessSupported();
        await PersistAsync(_truck1);

        await using (var session = LightweightSession())
        {
            session.Delete(_truck1);
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceVehicle>(_truck1.Id, Cancellation)).ShouldBeNull();
        (await query.LoadAsync<ComplianceTruck>(_truck1.Id, Cancellation)).ShouldBeNull();
    }

    // Marten persist_and_load_for_hierarchy_Tests.persist_and_delete_subclass_2
    [Fact]
    public async Task persist_and_delete_subclass_by_id()
    {
        skipUnlessSupported();
        await PersistAsync(_truck1);

        await using (var session = LightweightSession())
        {
            session.Delete<ComplianceTruck>(_truck1.Id);
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceVehicle>(_truck1.Id, Cancellation)).ShouldBeNull();
        (await query.LoadAsync<ComplianceTruck>(_truck1.Id, Cancellation)).ShouldBeNull();
    }

    // Marten persist_and_load_for_hierarchy_Tests.persist_and_delete_top and persist_and_delete_top_2
    [Fact]
    public async Task persist_and_delete_top_level()
    {
        skipUnlessSupported();
        await PersistAsync(_car1, _car2);

        await using (var session = LightweightSession())
        {
            session.Delete<ComplianceVehicle>(_car1.Id);
            session.Delete(_car2);
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceVehicle>(_car1.Id, Cancellation)).ShouldBeNull();
        (await query.LoadAsync<ComplianceVehicle>(_car2.Id, Cancellation)).ShouldBeNull();
    }

    // ------------------------------------------------------------ identity-map sessions (marten#6412)

    private void skipUnlessIdentitySessionsAreSupported()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsIdentityMapSessions, "This store does not implement IdentitySession.");
    }

    /// <summary>
    /// An identity-map session that stored a sub-class hands back that same instance whether it is loaded through the
    /// root or through the sub-class; another session reads its own copy.
    /// </summary>
    /// <remarks>
    /// Marten's <c>persist_and_load_for_hierarchy_Tests.persist_and_load_subclass</c> (and its async twin) and
    /// <c>persist_and_load_top_level</c>, which run on an identity session: the facts above use lightweight ones, so the
    /// map's key, root type or sub-class, was never visible.
    /// </remarks>
    [Fact]
    public async Task an_identity_session_hands_back_the_stored_instance_through_the_root_and_the_subclass()
    {
        skipUnlessIdentitySessionsAreSupported();

        await using var session = theFixture.IdentitySession();
        session.Store(_truck1);
        session.Store(_car1);
        await session.SaveChangesAsync(Cancellation);

        (await session.LoadAsync<ComplianceVehicle>(_truck1.Id, Cancellation)).ShouldBeSameAs(_truck1);
        (await session.LoadAsync<ComplianceTruck>(_truck1.Id, Cancellation)).ShouldBeSameAs(_truck1);
        (await session.LoadAsync<ComplianceVehicle>(_car1.Id, Cancellation)).ShouldBeSameAs(_car1);

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceTruck>(_truck1.Id, Cancellation)).ShouldNotBeNull().ShouldNotBeSameAs(_truck1);
        (await query.LoadAsync<ComplianceVehicle>(_truck1.Id, Cancellation)).ShouldNotBeNull().ShouldNotBeSameAs(_truck1);
    }

    /// <summary>
    /// A sub-class deleted in an identity-map session, by document or by id, is gone from that session's map through
    /// the root and the sub-class alike.
    /// </summary>
    /// <remarks>
    /// Marten's <c>persist_and_load_for_hierarchy_Tests.persist_and_delete_subclass</c> and
    /// <c>persist_and_delete_subclass_2</c>, which load in the session that deleted, where a map keyed by the
    /// sub-class alone would still answer the root's load.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task an_identity_session_forgets_a_deleted_subclass(bool byDocument)
    {
        skipUnlessIdentitySessionsAreSupported();

        await using var session = theFixture.IdentitySession();
        session.Store(_truck1);
        await session.SaveChangesAsync(Cancellation);

        if (byDocument)
        {
            session.Delete(_truck1);
        }
        else
        {
            session.Delete<ComplianceTruck>(_truck1.Id);
        }

        await session.SaveChangesAsync(Cancellation);

        (await session.LoadAsync<ComplianceVehicle>(_truck1.Id, Cancellation)).ShouldBeNull();
        (await session.LoadAsync<ComplianceTruck>(_truck1.Id, Cancellation)).ShouldBeNull();
    }

    /// <summary>
    /// A root-type document deleted in an identity-map session, by document or by id, is gone from that session's map.
    /// </summary>
    /// <remarks>
    /// Marten's <c>persist_and_load_for_hierarchy_Tests.persist_and_delete_top</c> (by id) and
    /// <c>persist_and_delete_top_2</c> (by document), jasperfx#1562. <see cref="persist_and_delete_top_level" /> reads back
    /// through a new session; these load in the identity session that deleted, which a map that still held the stored
    /// instance would answer.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task an_identity_session_forgets_a_deleted_root_type_document(bool byDocument)
    {
        skipUnlessIdentitySessionsAreSupported();

        await using var session = theFixture.IdentitySession();
        session.Store(_car1);
        await session.SaveChangesAsync(Cancellation);

        if (byDocument)
        {
            session.Delete(_car1);
        }
        else
        {
            session.Delete<ComplianceVehicle>(_car1.Id);
        }

        await session.SaveChangesAsync(Cancellation);

        (await session.LoadAsync<ComplianceVehicle>(_car1.Id, Cancellation)).ShouldBeNull();
    }

    // Marten delete_by_where_for_hierarchy_Tests.can_delete_all_subclass
    [Fact]
    public async Task can_delete_all_of_a_subclass()
    {
        skipUnlessSupported();
        await loadDataAsync();

        await using (var session = LightweightSession())
        {
            session.DeleteWhere<ComplianceBus>(x => true);
            await session.SaveChangesAsync(Cancellation);
        }

        (await countAsync<ComplianceBus>()).ShouldBe(0);
        (await countAsync<ComplianceTruck>()).ShouldBe(2);
        (await countAsync<ComplianceVehicle>()).ShouldBe(4);
    }

    // Marten delete_by_where_for_hierarchy_Tests.can_delete_by_subclass
    [Fact]
    public async Task can_delete_by_subclass()
    {
        skipUnlessSupported();
        await loadDataAsync();

        await using (var session = LightweightSession())
        {
            session.DeleteWhere<ComplianceBus>(x => x.Make == "Volvo");
            await session.SaveChangesAsync(Cancellation);
        }

        // The Volvo truck is untouched: the delete is narrowed to the sub-class
        (await countAsync<ComplianceBus>()).ShouldBe(1);
        (await countAsync<ComplianceTruck>()).ShouldBe(2);
        (await countAsync<ComplianceVehicle>()).ShouldBe(5);
    }

    // Marten delete_by_where_for_hierarchy_Tests.can_delete_by_the_hierarchy
    [Fact]
    public async Task can_delete_by_the_hierarchy()
    {
        skipUnlessSupported();
        await loadDataAsync();

        await using (var session = LightweightSession())
        {
            session.DeleteWhere<ComplianceVehicle>(x => x.Make == "Volvo");
            await session.SaveChangesAsync(Cancellation);
        }

        // One bus and one truck
        (await countAsync<ComplianceBus>()).ShouldBe(1);
        (await countAsync<ComplianceTruck>()).ShouldBe(1);
        (await countAsync<ComplianceVehicle>()).ShouldBe(4);
    }

    // ------------------------------------------------------------ jasperfx#1522: binary documents

    private static readonly Action<DocumentComplianceConfig> _binaryHierarchy = config =>
    {
        config.SchemaName = "compliance_hierarchies";
        config.AddDocumentType<ComplianceAttachment>();
        config.AddSubClass<ComplianceAttachment, ComplianceImageAttachment>();
    };

    private static readonly Action<DocumentComplianceConfig> _binarySubClassUnderAPlainRoot = config =>
    {
        config.SchemaName = "compliance_hierarchies";
        config.AddDocumentType<CompliancePlainRoot>();
        config.AddSubClass<CompliancePlainRoot, ComplianceBinarySubClass>();
    };

    private void skipUnlessBinarySupported()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsBinaryDocuments,
            "This store does not implement IBinaryDocument (marten#6351).");
    }

    private static byte[] bytes(string text) => System.Text.Encoding.UTF8.GetBytes(text);

    // Marten, Polecat and Fisher binary_documents.hierarchies_store_the_payload_on_the_root_table
    [Fact]
    public async Task a_binary_hierarchy_carries_the_payload_through_the_root_and_the_sub_class()
    {
        skipUnlessBinarySupported();
        await theFixture.ConfigureAsync(_binaryHierarchy);
        await theFixture.CleanDocumentDataAsync();

        var image = new ComplianceImageAttachment { Id = Guid.NewGuid(), Name = "cat.png", Width = 10, BinaryData = bytes("png") };
        var plain = new ComplianceAttachment { Id = Guid.NewGuid(), Name = "notes.txt", BinaryData = bytes("txt") };
        await using (var session = LightweightSession())
        {
            session.Store(image);
            session.Store(plain);
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = QuerySession();

        var loadedImage = (await query.LoadAsync<ComplianceImageAttachment>(image.Id, Cancellation)).ShouldNotBeNull();
        loadedImage.Width.ShouldBe(10);
        loadedImage.BinaryData.ShouldBe(bytes("png"));

        var all = await query.Query<ComplianceAttachment>().OrderBy(x => x.Name).ToListAsync(Cancellation);
        all.Count.ShouldBe(2);
        all[0].ShouldBeOfType<ComplianceImageAttachment>().BinaryData.ShouldBe(bytes("png"));
        all[1].BinaryData.ShouldBe(bytes("txt"));

        (await query.Query<ComplianceImageAttachment>().ToListAsync(Cancellation)).Single()
            .BinaryData.ShouldBe(bytes("png"));
    }

    // Marten, Polecat and Fisher binary_documents.a_sub_class_cannot_be_binary_under_a_root_that_is_not. The stores
    // refuse at different moments (Fisher building the store, Marten and Polecat resolving the root's storage) and with
    // different exception types, so the fact accepts any of those moments and reads the message.
    [Fact]
    public async Task a_sub_class_cannot_be_binary_under_a_root_that_is_not()
    {
        skipUnlessBinarySupported();

        var ex = await Should.ThrowAsync<Exception>(async () =>
        {
            await theFixture.ConfigureAsync(_binarySubClassUnderAPlainRoot);
            await PersistAsync(new ComplianceBinarySubClass { Id = Guid.NewGuid(), BinaryData = bytes("lost") });
            await using var query = QuerySession();
            await query.Query<CompliancePlainRoot>().ToListAsync(Cancellation);
        });

        var messages = string.Join(global::System.Environment.NewLine, messagesOf(ex));
        messages.ShouldContain(nameof(ComplianceBinarySubClass));
        messages.ShouldContain(nameof(IBinaryDocument));
    }

    private static IEnumerable<string> messagesOf(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
        {
            yield return ex.Message;
            if (ex is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions.SelectMany(messagesOf))
                {
                    yield return inner;
                }
            }
        }
    }
}
