using System;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region sample_compliance_identity_from_tag_projection

// The tag a ledger's events carry; the projection's identity is the Guid inside it
public record LedgerTag(Guid Value);

public record LedgerCredited(int Amount);

public record LedgerDebited(int Amount);

// Names no ledger in its body at all
public record LedgerFeeCharged(int Amount);

// Declares its ledger itself
public record LedgerInterestPaid([property: DcbTag] LedgerTag Ledger, int Amount);

/// <summary>A tag type the IdentityFromTag suite never registers.</summary>
public record UnregisteredLedgerTag(Guid Value);

public partial class LedgerBalanceProjection : ComplianceBalanceProjectionBase
{
    public const string ProjectionName = "LedgerBalance";

    public LedgerBalanceProjection()
    {
        Name = ProjectionName;

        // Every event carrying a LedgerTag goes to the ledger the tag names, whichever stream it is in
        IdentityFromTag<LedgerTag>();
    }

    public void Apply(LedgerCredited e, ComplianceBalance balance) => balance.Amount += e.Amount;

    public void Apply(LedgerDebited e, ComplianceBalance balance) => balance.Amount -= e.Amount;

    // Applied once to every ledger the event is tagged with
    public void Apply(LedgerFeeCharged e, ComplianceBalance balance) => balance.Amount -= e.Amount;

    public void Apply(LedgerInterestPaid e, ComplianceBalance balance) => balance.Amount += e.Amount;
}

#endregion

/// <summary>Groups by a tag type the store never registered, which the store refuses (marten#6226).</summary>
public partial class UnregisteredLedgerProjection : ComplianceBalanceProjectionBase
{
    public UnregisteredLedgerProjection()
    {
        Name = "UnregisteredLedger";
        IdentityFromTag<UnregisteredLedgerTag>();
    }

    public void Apply(LedgerCredited e, ComplianceBalance balance) => balance.Amount += e.Amount;
}

/// <summary>
/// A multi-stream projection grouped by stored DCB tags, <c>IdentityFromTag&lt;TTag&gt;()</c> (marten#6003,
/// jasperfx#1343): inline, async and through a rebuild, which is where a store that does not load the tags it stored
/// (<see cref="EventFilterable.IncludeEventTags" />) builds nothing. Its parking behaviour is
/// <see cref="MultiStreamParkedIdentityCompliance{TFixture,TOperations,TQuerySession}" />'s.
/// </summary>
public abstract class DcbIdentityFromTagCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private static Action<ComplianceStoreConfig> configure(ProjectionLifecycle lifecycle) => config =>
    {
        config.SchemaName = "compliance_identity_from_tag";

        config.AddEventType<LedgerCredited>();
        config.AddEventType<LedgerDebited>();
        config.AddEventType<LedgerFeeCharged>();
        config.AddEventType<LedgerInterestPaid>();

        #region sample_compliance_identity_from_tag_registration

        // IdentityFromTag only sees tags the store stored, so the tag type has to be registered
        config.RegisterTagType<LedgerTag>("ledger");
        config.AddProjection(new LedgerBalanceProjection(), lifecycle);

        #endregion
    };

    private static readonly Action<ComplianceStoreConfig> _inline = configure(ProjectionLifecycle.Inline);
    private static readonly Action<ComplianceStoreConfig> _async = configure(ProjectionLifecycle.Async);

    protected override Action<ComplianceStoreConfig> Configuration => _inline;

    private void SkipUnlessAsync()
        => Assert.SkipUnless(theFixture.SupportsAsyncDaemon || theFixture.SupportsIdentityRebuild,
            "This event store does not run async projections under test");

    private async Task appendTaggedAsync(object body, params Guid[] ledgers)
    {
        // jasperfx#1467: Marten's HStore tag storage keeps one value per tag type on an event
        Assert.SkipUnless(ledgers.Length < 2 || theFixture.SupportsSeveralValuesOfOneTagType,
            "This event store's tag storage keeps one value per tag type on an event");

        await using var session = OpenSession();
        var tagged = EventsFor(session).BuildEvent(body);
        foreach (var ledger in ledgers) tagged.WithTag(new LedgerTag(ledger));

        // Each event in a stream of its own: the grouping is by tag, never by stream
        EventsFor(session).StartStream(Guid.NewGuid(), tagged);
        await SaveChangesAsync(session);
    }

    private async Task<int?> balanceAsync(Guid ledger)
    {
        await using var session = OpenSession();
        return (await LoadDocumentAsync<ComplianceBalance>(session, ledger))?.Amount;
    }

    private async Task<(Guid Checking, Guid Savings)> seedAsync()
    {
        var checking = Guid.NewGuid();
        var savings = Guid.NewGuid();

        await appendTaggedAsync(new LedgerCredited(100), checking);
        await appendTaggedAsync(new LedgerDebited(30), checking);
        await appendTaggedAsync(new LedgerCredited(40), savings);

        // One event, two ledgers
        await appendTaggedAsync(new LedgerFeeCharged(5), checking, savings);

        return (checking, savings);
    }

    [Fact]
    public async Task events_from_many_streams_are_grouped_by_their_tag_inline()
    {
        var (checking, savings) = await seedAsync();

        (await balanceAsync(checking)).ShouldBe(65);
        (await balanceAsync(savings)).ShouldBe(35);
    }

    [Fact]
    public async Task an_untagged_event_reaches_no_identity()
    {
        var ledger = Guid.NewGuid();
        await appendTaggedAsync(new LedgerCredited(10), ledger);

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new LedgerCredited(1000));
            await SaveChangesAsync(session);
        }

        (await balanceAsync(ledger)).ShouldBe(10);
    }

    [Fact]
    public async Task a_declared_dcb_tag_groups_the_event()
    {
        Assert.SkipUnless(theFixture.SupportsSharedTagSources,
            "This event store does not apply the shared EventRegistry.ApplyEventTags when it builds an event (jasperfx#1342).");

        var ledger = Guid.NewGuid();
        await appendTaggedAsync(new LedgerCredited(10), ledger);

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new LedgerInterestPaid(new LedgerTag(ledger), 2));
            await SaveChangesAsync(session);
        }

        (await balanceAsync(ledger)).ShouldBe(12);
    }

    [Fact]
    public async Task the_async_lifecycle_reads_the_stored_tags()
    {
        SkipUnlessAsync();

        await theFixture.ConfigureAsync(_async);
        await theFixture.CleanEventDataAsync();

        var (checking, savings) = await seedAsync();

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        (await balanceAsync(checking)).ShouldBe(65);
        (await balanceAsync(savings)).ShouldBe(35);
    }

    [Fact]
    public async Task a_rebuild_reproduces_the_grouping()
    {
        SkipUnlessAsync();

        await theFixture.ConfigureAsync(_async);
        await theFixture.CleanEventDataAsync();

        var (checking, savings) = await seedAsync();

        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        (await balanceAsync(checking)).ShouldBe(65);

        await daemon.RebuildProjectionAsync(LedgerBalanceProjection.ProjectionName, _timeout, Cancellation);

        // Exactly once: a rebuild that replayed onto the surviving documents would double them, and one that read the
        // events without their tags would delete them
        (await balanceAsync(checking)).ShouldBe(65);
        (await balanceAsync(savings)).ShouldBe(35);
    }

    /// <summary>
    /// marten#6226: grouping by a tag type the store never registered builds from the in-memory tag inline, from nothing
    /// async, and a rebuild deletes what inline built. The shared projection validation refuses it, wherever the
    /// store first validates its projections -- building the store, or its first commit.
    /// </summary>
    [Fact]
    public async Task grouping_by_an_unregistered_tag_type_is_refused()
    {
        var ex = await Should.ThrowAsync<InvalidProjectionException>(async () =>
        {
            await theFixture.ConfigureAsync(config =>
            {
                config.SchemaName = "compliance_identity_from_tag";
                config.AddEventType<LedgerCredited>();
                config.AddProjection(new UnregisteredLedgerProjection(), ProjectionLifecycle.Inline);
            });

            await using var session = OpenSession();
            EventsFor(session).StartStream(Guid.NewGuid(), new LedgerCredited(1));
            await SaveChangesAsync(session);
        });

        ex.Message.ShouldContain(nameof(UnregisteredLedgerTag));
        ex.Message.ShouldContain("not a registered tag type");
    }
}
