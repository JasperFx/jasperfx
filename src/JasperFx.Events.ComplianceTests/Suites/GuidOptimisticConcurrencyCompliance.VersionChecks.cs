using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1503: version-checked deletes (marten#6285) and expected-version assertions (marten#6379), on Guid
// optimistic concurrency. Merged from Marten's, Polecat's and Fisher's delete_expected_version and Marten's and
// Polecat's assert_expected_version. The overload-by-identity-type facts, the "default bodies" facts and the
// SQL-shape facts stay in each store: the hooks erase the overloads, and the rest is product surface.
public abstract partial class GuidOptimisticConcurrencyCompliance<TFixture>
{
    private void SkipUnlessVersionCheckedDeletes()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsVersionCheckedDeletes,
            "This document store does not implement version-checked deletes (DeleteExpectedVersion, marten#6285)");
    }

    private void SkipUnlessExpectedVersionAssertions()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsExpectedVersionAssertions,
            "This document store does not implement expected-version assertions (AssertExpectedVersion, marten#6379)");
    }

    private async Task<Guid> VersionOfShipmentAsync(Guid id) => (await LoadAsync(id)).Version;

    private async Task<ComplianceShipment?> MaybeLoadAsync(Guid id)
    {
        await using var query = QuerySession();
        return await query.LoadAsync<ComplianceShipment>(id, Cancellation);
    }

    private async Task SaveShouldBeRefusedAsync(IDocumentSessionOperations session)
        => await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync(Cancellation));

    // ------------------------------------------------------------------ version-checked deletes

    /// <summary>
    /// A delete at the version the row is at deletes it.
    /// </summary>
    [Fact]
    public async Task a_version_checked_delete_at_the_current_version_deletes_the_document()
    {
        SkipUnlessVersionCheckedDeletes();

        var id = await AShipmentAsync();
        var version = await VersionOfShipmentAsync(id);

        await using (var session = LightweightSession())
        {
            theFixture.DeleteExpectedVersion<ComplianceShipment>(session, id, version);
            await session.SaveChangesAsync(Cancellation);
        }

        (await MaybeLoadAsync(id)).ShouldBeNull();
    }

    /// <summary>
    /// The entity overload checks the version it is given against the row the entity names.
    /// </summary>
    [Fact]
    public async Task a_version_checked_delete_by_entity_deletes_the_document()
    {
        SkipUnlessVersionCheckedDeletes();

        var id = await AShipmentAsync();

        await using (var session = LightweightSession())
        {
            var loaded = await session.LoadAsync<ComplianceShipment>(id, Cancellation);
            loaded.ShouldNotBeNull();
            theFixture.DeleteEntityExpectedVersion(session, loaded, loaded.Version);
            await session.SaveChangesAsync(Cancellation);
        }

        (await MaybeLoadAsync(id)).ShouldBeNull();
    }

    /// <summary>
    /// <b>The point of the operation.</b> A delete at a version the row has moved on from is refused, the whole
    /// save fails with <see cref="ConcurrencyException" />, and the newer write stands.
    /// </summary>
    [Fact]
    public async Task a_version_checked_delete_at_a_stale_version_is_refused_and_the_document_stands()
    {
        SkipUnlessVersionCheckedDeletes();

        var id = await AShipmentAsync();
        var read = await VersionOfShipmentAsync(id);

        var changed = await LoadAsync(id);
        changed.Status = "changed";
        await StoreAsync(changed);

        await using (var session = LightweightSession())
        {
            theFixture.DeleteExpectedVersion<ComplianceShipment>(session, id, read);
            await SaveShouldBeRefusedAsync(session);
        }

        (await LoadAsync(id)).Status.ShouldBe("changed");
    }

    /// <summary>
    /// A row that is not there is a concurrency failure, not a no-op: the caller expected it at a version.
    /// </summary>
    [Fact]
    public async Task a_version_checked_delete_of_a_missing_document_is_refused()
    {
        SkipUnlessVersionCheckedDeletes();

        await using var session = LightweightSession();
        theFixture.DeleteExpectedVersion<ComplianceShipment>(session, Guid.NewGuid(), Guid.NewGuid());
        await SaveShouldBeRefusedAsync(session);
    }

    /// <summary>
    /// The control: an ordinary delete stays unchecked, even of an instance a concurrent write has made stale.
    /// </summary>
    [Fact]
    public async Task an_ordinary_delete_is_not_version_checked()
    {
        SkipUnlessVersionCheckedDeletes();

        var id = await AShipmentAsync();

        await using var first = LightweightSession();
        var loaded = await first.LoadAsync<ComplianceShipment>(id, Cancellation);
        loaded.ShouldNotBeNull();

        var other = await LoadAsync(id);
        other.Status = "from-other";
        await StoreAsync(other);

        first.Delete(loaded);
        await first.SaveChangesAsync(Cancellation);

        (await MaybeLoadAsync(id)).ShouldBeNull();
    }

    /// <summary>
    /// A failed check fails the whole unit of work: the other write queued beside it is not committed.
    /// </summary>
    [Fact]
    public async Task a_refused_version_checked_delete_rolls_back_the_unit_of_work()
    {
        SkipUnlessVersionCheckedDeletes();

        var id = await AShipmentAsync();
        var bystander = new ComplianceShipment { Id = Guid.NewGuid(), Supplier = "Bystander", Status = "new" };

        await using (var session = LightweightSession())
        {
            session.Store(bystander);
            theFixture.DeleteExpectedVersion<ComplianceShipment>(session, id, Guid.NewGuid());
            await SaveShouldBeRefusedAsync(session);
        }

        (await MaybeLoadAsync(id)).ShouldNotBeNull();
        (await MaybeLoadAsync(bystander.Id)).ShouldBeNull();
    }

    /// <summary>
    /// Two version-checked deletes in one save both apply (fisher#806).
    /// </summary>
    [Fact]
    public async Task two_version_checked_deletes_commit_in_one_save()
    {
        SkipUnlessVersionCheckedDeletes();

        var first = await AShipmentAsync("First");
        var second = await AShipmentAsync("Second");
        var firstVersion = await VersionOfShipmentAsync(first);
        var secondVersion = await VersionOfShipmentAsync(second);

        await using (var session = LightweightSession())
        {
            theFixture.DeleteExpectedVersion<ComplianceShipment>(session, first, firstVersion);
            theFixture.DeleteExpectedVersion<ComplianceShipment>(session, second, secondVersion);
            await session.SaveChangesAsync(Cancellation);
        }

        (await MaybeLoadAsync(first)).ShouldBeNull();
        (await MaybeLoadAsync(second)).ShouldBeNull();
    }

    /// <summary>
    /// On a soft-deleted type the delete is a soft delete: the row is hidden from queries and reads back deleted,
    /// at the version it had. Deleting it again at that version is refused, because a soft delete only matches a
    /// row that is not deleted yet.
    /// </summary>
    [Fact]
    public async Task a_version_checked_soft_delete_keeps_the_version_and_matches_only_a_live_row()
    {
        SkipUnlessVersionCheckedDeletes();
        Assert.SkipUnless(theFixture.SupportsSoftDeleteOperators,
            "This document store does not implement the soft-delete compliance seam");

        var archived = new ComplianceArchivedShipment { Id = Guid.NewGuid(), Supplier = "Soft" };
        await PersistAsync(archived);

        Guid version;
        await using (var query = QuerySession())
        {
            var loaded = await query.LoadAsync<ComplianceArchivedShipment>(archived.Id, Cancellation);
            version = loaded.ShouldNotBeNull().Version;
        }

        version.ShouldNotBe(Guid.Empty);

        await using (var session = LightweightSession())
        {
            theFixture.DeleteExpectedVersion<ComplianceArchivedShipment>(session, archived.Id, version);
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var query = QuerySession())
        {
            (await query.Query<ComplianceArchivedShipment>().Where(x => x.Id == archived.Id)
                .ToListAsync(Cancellation)).ShouldBeEmpty();

            var deleted = (await theFixture.QuerySoftDeletedAsync<ComplianceArchivedShipment>(query,
                    SoftDeleteFilter.IsDeleted, Cancellation))
                .SingleOrDefault(x => x.Id == archived.Id);
            deleted.ShouldNotBeNull("The version-checked delete of a soft-deleted type did not leave a soft-deleted row.");
            deleted.Deleted.ShouldBeTrue();
            deleted.Version.ShouldBe(version, "A version-checked soft delete changed the row's version.");
        }

        await using (var session = LightweightSession())
        {
            theFixture.DeleteExpectedVersion<ComplianceArchivedShipment>(session, archived.Id, version);
            await SaveShouldBeRefusedAsync(session);
        }
    }

    /// <summary>
    /// The entity overload on a soft-deleted type soft deletes too (polecat#1273, fisher#806).
    /// </summary>
    [Fact]
    public async Task a_version_checked_delete_by_entity_soft_deletes_a_soft_deleted_type()
    {
        SkipUnlessVersionCheckedDeletes();
        Assert.SkipUnless(theFixture.SupportsSoftDeleteOperators,
            "This document store does not implement the soft-delete compliance seam");

        var archived = new ComplianceArchivedShipment { Id = Guid.NewGuid(), Supplier = "Soft" };
        await PersistAsync(archived);

        await using (var session = LightweightSession())
        {
            var loaded = await session.LoadAsync<ComplianceArchivedShipment>(archived.Id, Cancellation);
            loaded.ShouldNotBeNull();
            theFixture.DeleteEntityExpectedVersion(session, loaded, loaded.Version);
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = QuerySession();
        (await theFixture.QuerySoftDeletedAsync<ComplianceArchivedShipment>(query, SoftDeleteFilter.IsDeleted,
                Cancellation))
            .ShouldContain(x => x.Id == archived.Id);
    }

    /// <summary>
    /// On a conjoined table the check reads the session's own tenant's row: another tenant's version does not match
    /// it, and the tenant's own version deletes only that tenant's row. Through another tenant's session's
    /// <see cref="IDocumentWriteOperations.ForTenant" /> scope where the store has one.
    /// </summary>
    [Fact]
    public async Task a_version_checked_delete_is_scoped_to_the_tenant()
    {
        SkipUnlessVersionCheckedDeletes();
        Assert.SkipUnless(theFixture.SupportsConjoinedDocuments,
            "This document store does not implement conjoined document tenancy");

        var (id, redVersion, blueVersion) = await AShipmentInEachTenantAsync();

        // blue's version does not match red's row
        await using (var session = LightweightSession("red"))
        {
            theFixture.DeleteExpectedVersion<ComplianceTenantShipment>(session, id, blueVersion);
            await SaveShouldBeRefusedAsync(session);
        }

        // red's own version deletes red's row only
        if (theFixture.SupportsTenantScopedWrites)
        {
            await using var session = LightweightSession("blue");
            theFixture.DeleteExpectedVersion<ComplianceTenantShipment>(session.ForTenant("red"), id, redVersion);
            await session.SaveChangesAsync(Cancellation);
        }
        else
        {
            await using var session = LightweightSession("red");
            theFixture.DeleteExpectedVersion<ComplianceTenantShipment>(session, id, redVersion);
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var red = QuerySession("red"))
        {
            (await red.LoadAsync<ComplianceTenantShipment>(id, Cancellation)).ShouldBeNull();
        }

        await using var blue = QuerySession("blue");
        (await blue.LoadAsync<ComplianceTenantShipment>(id, Cancellation)).ShouldNotBeNull().Supplier.ShouldBe("blue");
    }

    /// <summary>
    /// A type that does not use Guid optimistic concurrency is refused when the delete is queued, and so is a
    /// revision check on a Guid-versioned type. The refusal names the operation.
    /// </summary>
    [Fact]
    public async Task a_version_checked_delete_is_refused_for_a_type_that_does_not_carry_that_version()
    {
        SkipUnlessVersionCheckedDeletes();

        await using var session = LightweightSession();

        Should.Throw<InvalidOperationException>(() =>
                theFixture.DeleteEntityExpectedVersion(session, new ComplianceWidget { Id = Guid.NewGuid() },
                    Guid.NewGuid()))
            .Message.ShouldContain("DeleteExpectedVersion");

        Should.Throw<InvalidOperationException>(() =>
                theFixture.DeleteEntityExpectedRevision(session,
                    new ComplianceShipment { Id = Guid.NewGuid() }, 1))
            .Message.ShouldContain("DeleteExpectedRevision");
    }

    // ------------------------------------------------------------------ expected-version assertions

    /// <summary>
    /// An assertion at the current version passes, and writes nothing: the document and its version are as they
    /// were.
    /// </summary>
    [Fact]
    public async Task an_expected_version_assertion_at_the_current_version_writes_nothing()
    {
        SkipUnlessExpectedVersionAssertions();

        var id = await AShipmentAsync(status: "stable");
        var version = await VersionOfShipmentAsync(id);

        await using (var session = LightweightSession())
        {
            theFixture.AssertExpectedVersion<ComplianceShipment>(session, id, version);
            await session.SaveChangesAsync(Cancellation);
        }

        var stored = await LoadAsync(id);
        stored.Status.ShouldBe("stable");
        stored.Version.ShouldBe(version, "An expected-version assertion wrote the document it only had to check.");
    }

    /// <summary>
    /// A stale assertion fails the whole unit of work, so the write queued beside it does not stick.
    /// </summary>
    [Fact]
    public async Task a_stale_expected_version_assertion_rolls_back_the_other_writes()
    {
        SkipUnlessExpectedVersionAssertions();

        var guarded = await AShipmentAsync("Guarded");
        var other = await AShipmentAsync("Other");
        var read = await VersionOfShipmentAsync(guarded);

        var changed = await LoadAsync(guarded);
        changed.Status = "changed";
        await StoreAsync(changed);

        await using (var session = LightweightSession())
        {
            var otherLoaded = await session.LoadAsync<ComplianceShipment>(other, Cancellation);
            otherLoaded.ShouldNotBeNull();
            theFixture.AssertExpectedVersion<ComplianceShipment>(session, guarded, read);
            otherLoaded.Status = "should-not-stick";
            session.Store(otherLoaded);
            await SaveShouldBeRefusedAsync(session);
        }

        (await LoadAsync(guarded)).Status.ShouldBe("changed");
        (await LoadAsync(other)).Status.ShouldBe("draft");
    }

    /// <summary>
    /// A missing document fails the assertion.
    /// </summary>
    [Fact]
    public async Task an_expected_version_assertion_of_a_missing_document_is_refused()
    {
        SkipUnlessExpectedVersionAssertions();

        await using var session = LightweightSession();
        theFixture.AssertExpectedVersion<ComplianceShipment>(session, Guid.NewGuid(), Guid.NewGuid());
        await SaveShouldBeRefusedAsync(session);
    }

    /// <summary>
    /// The entity overload checks the version it is given, not the one the instance carries.
    /// </summary>
    [Fact]
    public async Task the_entity_overload_of_the_assertion_checks_the_version_it_is_given()
    {
        SkipUnlessExpectedVersionAssertions();

        var id = await AShipmentAsync();
        var loaded = await LoadAsync(id);

        await using (var session = LightweightSession())
        {
            theFixture.AssertEntityExpectedVersion(session, loaded, loaded.Version);
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var session = LightweightSession())
        {
            theFixture.AssertEntityExpectedVersion(session, loaded, Guid.NewGuid());
            await SaveShouldBeRefusedAsync(session);
        }
    }

    /// <summary>
    /// A soft-deleted document fails the assertion, as it fails a version-checked delete.
    /// </summary>
    [Fact]
    public async Task an_expected_version_assertion_fails_on_a_soft_deleted_document()
    {
        SkipUnlessExpectedVersionAssertions();
        Assert.SkipUnless(theFixture.SupportsSoftDeletedDocuments,
            "This fixture does not replay soft-deleted document declarations");

        var archived = new ComplianceArchivedShipment { Id = Guid.NewGuid(), Supplier = "Soft" };
        await PersistAsync(archived);

        Guid version;
        await using (var query = QuerySession())
        {
            version = (await query.LoadAsync<ComplianceArchivedShipment>(archived.Id, Cancellation))
                .ShouldNotBeNull().Version;
        }

        await using (var session = LightweightSession())
        {
            session.Delete<ComplianceArchivedShipment>(archived.Id);
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var session = LightweightSession())
        {
            theFixture.AssertExpectedVersion<ComplianceArchivedShipment>(session, archived.Id, version);
            await SaveShouldBeRefusedAsync(session);
        }
    }

    /// <summary>
    /// On a conjoined table the same id and version, asked of another tenant, names no row; asked under the owning
    /// tenant, through a <see cref="IDocumentWriteOperations.ForTenant" /> scope where the store has one, it passes.
    /// </summary>
    [Fact]
    public async Task an_expected_version_assertion_is_scoped_to_the_tenant()
    {
        SkipUnlessExpectedVersionAssertions();
        Assert.SkipUnless(theFixture.SupportsConjoinedDocuments,
            "This document store does not implement conjoined document tenancy");

        var doc = new ComplianceTenantShipment { Id = Guid.NewGuid(), Supplier = "red's" };
        await using (var session = LightweightSession("red"))
        {
            session.Store(doc);
            await session.SaveChangesAsync(Cancellation);
        }

        Guid version;
        await using (var red = QuerySession("red"))
        {
            version = (await red.LoadAsync<ComplianceTenantShipment>(doc.Id, Cancellation)).ShouldNotBeNull().Version;
        }

        await using (var session = LightweightSession("red"))
        {
            theFixture.AssertExpectedVersion<ComplianceTenantShipment>(session, doc.Id, version);
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var session = LightweightSession("blue"))
        {
            theFixture.AssertExpectedVersion<ComplianceTenantShipment>(session, doc.Id, version);
            await SaveShouldBeRefusedAsync(session);
        }

        if (theFixture.SupportsTenantScopedWrites)
        {
            await using var session = LightweightSession("blue");
            theFixture.AssertExpectedVersion<ComplianceTenantShipment>(session.ForTenant("red"), doc.Id, version);
            await session.SaveChangesAsync(Cancellation);
        }
    }

    /// <summary>
    /// A type that does not use Guid optimistic concurrency is refused when the assertion is queued, and so is a
    /// revision assertion on a Guid-versioned type. The refusal names the operation.
    /// </summary>
    [Fact]
    public async Task an_expected_version_assertion_is_refused_for_a_type_that_does_not_carry_that_version()
    {
        SkipUnlessExpectedVersionAssertions();

        await using var session = LightweightSession();

        Should.Throw<InvalidOperationException>(() =>
                theFixture.AssertEntityExpectedVersion(session, new ComplianceWidget { Id = Guid.NewGuid() },
                    Guid.NewGuid()))
            .Message.ShouldContain("AssertExpectedVersion");

        Should.Throw<InvalidOperationException>(() =>
                theFixture.AssertExpectedRevision<ComplianceShipment>(session, Guid.NewGuid(), 1))
            .Message.ShouldContain("AssertExpectedRevision");
    }

    private async Task<(Guid Id, Guid RedVersion, Guid BlueVersion)> AShipmentInEachTenantAsync()
    {
        var id = Guid.NewGuid();
        foreach (var tenant in new[] { "red", "blue" })
        {
            await using var session = LightweightSession(tenant);
            session.Store(new ComplianceTenantShipment { Id = id, Supplier = tenant });
            await session.SaveChangesAsync(Cancellation);
        }

        Guid redVersion, blueVersion;
        await using (var red = QuerySession("red"))
        {
            redVersion = (await red.LoadAsync<ComplianceTenantShipment>(id, Cancellation)).ShouldNotBeNull().Version;
        }

        await using (var blue = QuerySession("blue"))
        {
            blueVersion = (await blue.LoadAsync<ComplianceTenantShipment>(id, Cancellation)).ShouldNotBeNull().Version;
        }

        redVersion.ShouldNotBe(blueVersion);
        return (id, redVersion, blueVersion);
    }
}
