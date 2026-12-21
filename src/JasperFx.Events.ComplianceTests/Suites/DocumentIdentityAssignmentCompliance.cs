using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// What <c>Store</c> does with an identity the caller left at its default: a <see cref="Guid" /> is assigned, an
/// <see cref="int" /> or <see cref="long" /> is assigned from the store's HiLo sequence, and an identity the caller set
/// is kept (jasperfx#1471).
/// </summary>
/// <remarks>
/// <para>
/// Ported from Polecat's <c>Polecat.DocumentDbTests.Documents.plain_guid_id_assignment_tests</c> and
/// <c>hilo_sequence_tests</c>, and Marten's <c>DocumentDbTests.Writing.Identity.Sequences.CombGuidIdGenerationTests</c>
/// and <c>hilo_tests</c>. Assignment is read back after <c>SaveChangesAsync</c>: Marten and Polecat assign during
/// <c>Store</c>, but the contract only promises the document carries its identity once committed.
/// </para>
/// <para>
/// <b>Left in the stores:</b> which Guid algorithm is used (sequential, CombGuid, version 4), HiLo block sizes, floors
/// and configuration, custom id strategies and <c>[Identity]</c> attributes — all store configuration.
/// </para>
/// </remarks>
public abstract class DocumentIdentityAssignmentCompliance<TFixture> : DocumentStorageComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static readonly Action<DocumentComplianceConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_identity_assignment";
        config.AddDocumentType<ComplianceWidget>();
        config.AddDocumentType<ComplianceCounter>();
        config.AddDocumentType<ComplianceTally>();
    };

    protected override Action<DocumentComplianceConfig> Configuration => _configuration;

    private void skipUnlessNumeric()
        => Assert.SkipUnless(theFixture.SupportsNumericIdentityAssignment,
            "This store does not assign int and long identities (jasperfx#1471).");

    // Polecat plain_guid_id_assignment_tests.store_assigns_a_new_guid_when_id_is_empty
    [Fact]
    public async Task store_assigns_a_new_guid_when_the_id_is_empty()
    {
        var widget = new ComplianceWidget { Name = "Unassigned" };
        widget.Id.ShouldBe(Guid.Empty);

        await PersistAsync(widget);

        widget.Id.ShouldNotBe(Guid.Empty);

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceWidget>(widget.Id, Cancellation)).ShouldNotBeNull().Name.ShouldBe("Unassigned");
    }

    // Polecat plain_guid_id_assignment_tests.store_preserves_an_explicitly_set_guid
    [Fact]
    public async Task store_preserves_an_explicitly_set_guid()
    {
        var id = Guid.NewGuid();
        var widget = new ComplianceWidget { Id = id, Name = "Explicit" };

        await PersistAsync(widget);

        widget.Id.ShouldBe(id);

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceWidget>(id, Cancellation)).ShouldNotBeNull();
    }

    // Marten CombGuidIdGenerationTests.guid_id_generation_assigns_random_version_4_guids (all assigned, all distinct;
    // the version nibble is the Guid strategy's, which stays in Marten)
    [Fact]
    public async Task many_guids_assigned_in_one_session_are_distinct()
    {
        var widgets = Enumerable.Range(0, 20).Select(i => new ComplianceWidget { Name = "W" + i }).ToArray();

        await PersistAsync(widgets);

        widgets.ShouldAllBe(x => x.Id != Guid.Empty);
        widgets.Select(x => x.Id).Distinct().Count().ShouldBe(widgets.Length);

        await using var query = QuerySession();
        (await query.LoadAsync<ComplianceWidget>(widgets[0].Id, Cancellation)).ShouldNotBeNull();
    }

    // Polecat hilo_sequence_tests.can_store_and_load_int_id_document
    [Fact]
    public async Task an_int_identity_left_at_zero_is_assigned()
    {
        skipUnlessNumeric();
        var counter = new ComplianceCounter { Name = "Test Int" };
        counter.Id.ShouldBe(0);

        await PersistAsync(counter);

        counter.Id.ShouldBeGreaterThan(0);

        await using var query = QuerySession();
        var loaded = (await query.LoadAsync<ComplianceCounter>(counter.Id, Cancellation)).ShouldNotBeNull();
        loaded.Name.ShouldBe("Test Int");
        loaded.Id.ShouldBe(counter.Id);
    }

    // Polecat hilo_sequence_tests.can_store_and_load_long_id_document
    [Fact]
    public async Task a_long_identity_left_at_zero_is_assigned()
    {
        skipUnlessNumeric();
        var tally = new ComplianceTally { Name = "Test Long" };
        tally.Id.ShouldBe(0L);

        await PersistAsync(tally);

        tally.Id.ShouldBeGreaterThan(0L);

        await using var query = QuerySession();
        var loaded = (await query.LoadAsync<ComplianceTally>(tally.Id, Cancellation)).ShouldNotBeNull();
        loaded.Name.ShouldBe("Test Long");
        loaded.Id.ShouldBe(tally.Id);
    }

    /// <remarks>Three identities taken in one session come from one HiLo block, so they are consecutive.</remarks>
    // Polecat hilo_sequence_tests.sequential_ids_are_generated; Marten hilo_tests
    [Fact]
    public async Task sequential_ids_are_generated()
    {
        skipUnlessNumeric();
        var first = new ComplianceCounter { Name = "First" };
        var second = new ComplianceCounter { Name = "Second" };
        var third = new ComplianceCounter { Name = "Third" };

        await using (var session = LightweightSession())
        {
            session.Store(first);
            session.Store(second);
            session.Store(third);
            await session.SaveChangesAsync(Cancellation);
        }

        first.Id.ShouldBeGreaterThan(0);
        second.Id.ShouldBe(first.Id + 1);
        third.Id.ShouldBe(second.Id + 1);
    }
}
