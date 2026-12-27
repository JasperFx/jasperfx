using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1503: revision-checked deletes (DeleteExpectedRevision, marten#6285) and revision assertions
// (AssertExpectedRevision, marten#6379). The Guid half, with the tenancy, rollback and refusal facts, is on
// GuidOptimisticConcurrencyCompliance; these are the facts only a numerically revisioned type can state.
public abstract partial class NumericRevisionCompliance<TFixture>
{
    private void SkipUnlessRevisionCheckedDeletes()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsVersionCheckedDeletes,
            "This document store does not implement version-checked deletes (DeleteExpectedRevision, marten#6285)");
    }

    private void SkipUnlessRevisionAssertions()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsExpectedVersionAssertions,
            "This document store does not implement expected-version assertions (AssertExpectedRevision, marten#6379)");
    }

    /// <summary>A ledger entry at revision 1, committed in its own session.</summary>
    private async Task<Guid> AnEntryAsync(string customer = "Acme")
    {
        var id = Guid.NewGuid();
        await PersistAsync(new ComplianceLedgerEntry { Id = id, Customer = customer, Amount = 100 });
        return id;
    }

    /// <summary>Move an entry on to revision 2 through <c>Store</c>, which names the revision it is writing.</summary>
    private async Task MoveToRevisionTwoAsync(Guid id, string customer)
        => await PersistAsync(new ComplianceLedgerEntry { Id = id, Customer = customer, Amount = 100, Version = 2 });

    private async Task<ComplianceLedgerEntry?> MaybeLoadEntryAsync(Guid id)
    {
        await using var query = QuerySession();
        return await query.LoadAsync<ComplianceLedgerEntry>(id, Cancellation);
    }

    private async Task SaveShouldBeRefusedAsync(IDocumentSessionOperations session)
        => await Should.ThrowAsync<ConcurrencyException>(() => session.SaveChangesAsync(Cancellation));

    // ------------------------------------------------------------------ revision-checked deletes

    /// <summary>
    /// A delete at the revision the row is at deletes it.
    /// </summary>
    [Fact]
    public async Task a_revision_checked_delete_at_the_current_revision_deletes_the_document()
    {
        SkipUnlessRevisionCheckedDeletes();

        var id = await AnEntryAsync();
        (await MaybeLoadEntryAsync(id)).ShouldNotBeNull().Version.ShouldBe(1);

        await using (var session = LightweightSession())
        {
            theFixture.DeleteExpectedRevision<ComplianceLedgerEntry>(session, id, 1);
            await session.SaveChangesAsync(Cancellation);
        }

        (await MaybeLoadEntryAsync(id)).ShouldBeNull();
    }

    /// <summary>
    /// A delete at a revision the row has moved on from is refused, and the newer write stands.
    /// </summary>
    [Fact]
    public async Task a_revision_checked_delete_at_a_stale_revision_is_refused_and_the_document_stands()
    {
        SkipUnlessRevisionCheckedDeletes();

        var id = await AnEntryAsync();
        await MoveToRevisionTwoAsync(id, "next");

        await using (var session = LightweightSession())
        {
            theFixture.DeleteExpectedRevision<ComplianceLedgerEntry>(session, id, 1);
            await SaveShouldBeRefusedAsync(session);
        }

        (await MaybeLoadEntryAsync(id)).ShouldNotBeNull().Customer.ShouldBe("next");
    }

    /// <summary>
    /// <b>A revision matches on equality only</b> (Jeremy, 2026-12-22). Stored at revision 1, neither a later nor
    /// an earlier expected revision deletes it — unlike a revisioned <c>Store</c>, whose guard is "strictly
    /// greater".
    /// </summary>
    [Theory]
    [InlineData(2L)]
    [InlineData(0L)]
    public async Task a_revision_is_matched_on_equality(long expected)
    {
        SkipUnlessRevisionCheckedDeletes();

        var id = await AnEntryAsync();

        await using (var session = LightweightSession())
        {
            theFixture.DeleteExpectedRevision<ComplianceLedgerEntry>(session, id, expected);
            await SaveShouldBeRefusedAsync(session);
        }

        (await MaybeLoadEntryAsync(id)).ShouldNotBeNull();
    }

    /// <summary>
    /// The entity overload deletes when the revision matches.
    /// </summary>
    [Fact]
    public async Task a_revision_checked_delete_by_entity_deletes_the_document()
    {
        SkipUnlessRevisionCheckedDeletes();

        var id = await AnEntryAsync();

        await using (var session = LightweightSession())
        {
            var loaded = await session.LoadAsync<ComplianceLedgerEntry>(id, Cancellation);
            loaded.ShouldNotBeNull();
            theFixture.DeleteEntityExpectedRevision(session, loaded, loaded.Version);
            await session.SaveChangesAsync(Cancellation);
        }

        (await MaybeLoadEntryAsync(id)).ShouldBeNull();
    }

    /// <summary>
    /// On a soft-deleted type the delete marks the row deleted at the revision it had, and the same check against
    /// the now-deleted row is refused.
    /// </summary>
    [Fact]
    public async Task a_revision_checked_soft_delete_keeps_the_revision_and_matches_only_a_live_row()
    {
        SkipUnlessRevisionCheckedDeletes();
        Assert.SkipUnless(theFixture.SupportsSoftDeleteOperators,
            "This document store does not implement the soft-delete compliance seam");

        var archived = new ComplianceArchivedLedgerEntry { Id = Guid.NewGuid(), Customer = "Soft" };
        await PersistAsync(archived);

        await using (var session = LightweightSession())
        {
            theFixture.DeleteExpectedRevision<ComplianceArchivedLedgerEntry>(session, archived.Id, 1);
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var query = QuerySession())
        {
            (await query.Query<ComplianceArchivedLedgerEntry>().Where(x => x.Id == archived.Id)
                .ToListAsync(Cancellation)).ShouldBeEmpty();

            var deleted = (await theFixture.QuerySoftDeletedAsync<ComplianceArchivedLedgerEntry>(query,
                    SoftDeleteFilter.IsDeleted, Cancellation))
                .SingleOrDefault(x => x.Id == archived.Id);
            deleted.ShouldNotBeNull("The revision-checked delete of a soft-deleted type did not leave a soft-deleted row.");
            deleted.Deleted.ShouldBeTrue();
            deleted.Version.ShouldBe(1, "A revision-checked soft delete changed the row's revision.");
        }

        await using (var session = LightweightSession())
        {
            theFixture.DeleteExpectedRevision<ComplianceArchivedLedgerEntry>(session, archived.Id, 1);
            await SaveShouldBeRefusedAsync(session);
        }
    }

    /// <summary>
    /// A version-checked delete and a revisioned write in one save both commit (marten#6285): the store keeps each
    /// operation's result apart, so neither check reads the other's answer.
    /// </summary>
    [Fact]
    public async Task a_version_checked_delete_beside_a_revisioned_write_commits_both()
    {
        SkipUnlessRevisionCheckedDeletes();
        Assert.SkipUnless(theFixture.SupportsOptimisticConcurrency,
            "This document store does not implement Guid optimistic concurrency");

        var shipment = new ComplianceShipment { Id = Guid.NewGuid(), Supplier = "Gone", Status = "draft" };
        await PersistAsync(shipment);
        var version = (await loadShipmentAsync(shipment.Id)).ShouldNotBeNull().Version;
        var entry = await AnEntryAsync("one");

        await using (var session = LightweightSession())
        {
            theFixture.DeleteExpectedVersion<ComplianceShipment>(session, shipment.Id, version);
            session.Store(new ComplianceLedgerEntry { Id = entry, Customer = "two", Amount = 100, Version = 2 });
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadShipmentAsync(shipment.Id)).ShouldBeNull();
        var stored = (await MaybeLoadEntryAsync(entry)).ShouldNotBeNull();
        stored.Customer.ShouldBe("two");
        stored.Version.ShouldBe(2);
    }

    // ------------------------------------------------------------------ revision assertions

    /// <summary>
    /// An assertion at the current revision passes and writes nothing: the revision is still 1.
    /// </summary>
    [Fact]
    public async Task an_expected_revision_assertion_at_the_current_revision_writes_nothing()
    {
        SkipUnlessRevisionAssertions();

        var id = await AnEntryAsync("stable");

        await using (var session = LightweightSession())
        {
            theFixture.AssertExpectedRevision<ComplianceLedgerEntry>(session, id, 1);
            await session.SaveChangesAsync(Cancellation);
        }

        var stored = (await MaybeLoadEntryAsync(id)).ShouldNotBeNull();
        stored.Customer.ShouldBe("stable");
        stored.Version.ShouldBe(1, "An expected-revision assertion wrote the document it only had to check.");
    }

    /// <summary>
    /// A stale assertion is refused, and the newer write stands.
    /// </summary>
    [Fact]
    public async Task a_stale_expected_revision_assertion_is_refused()
    {
        SkipUnlessRevisionAssertions();

        var id = await AnEntryAsync();
        await MoveToRevisionTwoAsync(id, "next");

        await using (var session = LightweightSession())
        {
            theFixture.AssertExpectedRevision<ComplianceLedgerEntry>(session, id, 1);
            await SaveShouldBeRefusedAsync(session);
        }

        (await MaybeLoadEntryAsync(id)).ShouldNotBeNull().Customer.ShouldBe("next");
    }

    /// <summary>
    /// A Guid version assertion and a revisioned write in one save both take effect, and the assertion still writes
    /// nothing to the document it checked.
    /// </summary>
    [Fact]
    public async Task an_expected_version_assertion_beside_a_revisioned_write_commits_the_write()
    {
        SkipUnlessRevisionAssertions();
        Assert.SkipUnless(theFixture.SupportsOptimisticConcurrency,
            "This document store does not implement Guid optimistic concurrency");

        var shipment = new ComplianceShipment { Id = Guid.NewGuid(), Supplier = "Guarded", Status = "draft" };
        await PersistAsync(shipment);
        var version = (await loadShipmentAsync(shipment.Id)).ShouldNotBeNull().Version;
        var entry = await AnEntryAsync("one");

        await using (var session = LightweightSession())
        {
            theFixture.AssertExpectedVersion<ComplianceShipment>(session, shipment.Id, version);
            session.Store(new ComplianceLedgerEntry { Id = entry, Customer = "two", Amount = 100, Version = 2 });
            await session.SaveChangesAsync(Cancellation);
        }

        var guarded = (await loadShipmentAsync(shipment.Id)).ShouldNotBeNull();
        guarded.Supplier.ShouldBe("Guarded");
        guarded.Version.ShouldBe(version);

        var stored = (await MaybeLoadEntryAsync(entry)).ShouldNotBeNull();
        stored.Customer.ShouldBe("two");
        stored.Version.ShouldBe(2);
    }

    private async Task<ComplianceShipment?> loadShipmentAsync(Guid id)
    {
        await using var query = QuerySession();
        return await query.LoadAsync<ComplianceShipment>(id, Cancellation);
    }
}
