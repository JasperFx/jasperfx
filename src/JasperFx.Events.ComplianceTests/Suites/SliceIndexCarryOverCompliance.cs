using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// A new version of a projection takes the slice index of the version before it along (jasperfx#1571):
/// <see cref="SliceIndexOptions.CarryOverFromPreviousVersion" /> and
/// <see cref="IEventDatabase.CopySliceIndexAsync" />.
/// </summary>
/// <remarks>
/// <para>
/// A store enrolls by overriding <c>SupportsCarryingOverSliceIndexes</c> on its fixture. A deployment of a new version is
/// a second store configuration over the same schema, so the index of a version has to outlive the store that wrote it
/// and stay when a version is configured that doesn't know it.
/// </para>
/// <para>
/// When the daemon copies and when it refuses is the same for every store and tested in JasperFx. The facts here are
/// about what a store does: read the old rows, keep the rows of an event together, and look at the grouping mark in the
/// same snapshot.
/// </para>
/// </remarks>
[RequiresCapability("SupportsCarryingOverSliceIndexes")]
public abstract class SliceIndexCarryOverCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const string Tally = RebuildIndexedTallyProjection.ProjectionName;
    private const string Loyalty = RebuildIndexedLoyaltyProjection.ProjectionName;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private static Action<ComplianceStoreConfig> configure(string schema, Func<ProjectionBase> projection,
        bool conjoined = false)
        => config =>
        {
            config.SchemaName = schema;
            config.AddEventType<TallyTicked>();
            config.AddEventType<TallyPoisoned>();
            config.AddEventType<TallySideEffect>();
            config.AddEventType<ParkingPointsEarned>();
            config.AddProjection(projection(), ProjectionLifecycle.Async);
            if (conjoined) config.ConjoinedEventTenancy = true;
        };

    private static ProjectionBase version(ProjectionBase projection, uint version)
    {
        projection.Version = version;
        projection.Options.SliceIndex!.CarryOverFromPreviousVersion();
        return projection;
    }

    private static readonly Action<ComplianceStoreConfig> _first = configure("compliance_carry_over",
        () => version(new RebuildIndexedTallyProjection(), 1));

    private static readonly Action<ComplianceStoreConfig> _second = configure("compliance_carry_over",
        () => version(new RebuildIndexedTallyProjection(), 2));

    protected override Action<ComplianceStoreConfig> Configuration => _first;

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    private void SkipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsCarryingOverSliceIndexes,
            "This event store does not copy a slice index from one version of a projection to the next (jasperfx#1571)");

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).First();

    private async Task startOverAsync(Action<ComplianceStoreConfig> configuration)
    {
        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
    }

    private async Task deployAsync(Action<ComplianceStoreConfig> configuration)
    {
        await StopDaemonAsync();
        await theFixture.ConfigureAsync(configuration);
    }

    private async Task<TOperations> openAsync(string? tenantId)
        => tenantId == null ? OpenSession() : Store.OpenSession(await theDatabaseAsync(), tenantId);

    private async Task<long> appendAsync(object @event, string? tenantId = null)
    {
        await using (var session = await openAsync(tenantId))
        {
            EventsFor(session).StartStream(Guid.NewGuid(), @event);
            await SaveChangesAsync(session);
        }

        return await (await theDatabaseAsync()).FetchHighestEventSequenceNumber(Cancellation);
    }

    private async Task<int?> amountAsync(Guid tally, string? tenantId = null)
    {
        await using var session = await openAsync(tenantId);
        return (int?)(await LoadDocumentAsync<ComplianceBalance>(session, tally))?.Amount;
    }

    private async Task<int?> pointsAsync(Guid member)
    {
        await using var session = OpenSession();
        return (await LoadDocumentAsync<ComplianceMemberLoyalty>(session, member))?.Points;
    }

    private async Task runAsync()
    {
        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await StopDaemonAsync();
    }

    // A daemon that never starts its shards: a started one runs the new version from the start before the rebuild, in a
    // store that is quick enough, and that version then groups the old events by today's data and takes nothing over
    private async Task<bool> rebuildGoesByIdentityAsync(string projection = Tally)
    {
        await StopDaemonAsync();
        using var daemon = await EventStore.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync(projection, _timeout, Cancellation);

        var shard = EventStore.RegisteredShardNames().Single(x => x.Name == projection);
        return await (await theDatabaseAsync()).ReadRebuildByIdentityStatusAsync(shard, Cancellation) is
            { State: RebuildByIdentityState.Completed };
    }

    private async Task<long[]> indexedAsync(uint version, Guid tally,
        string tenantId = StorageConstants.DefaultTenantId)
        => (await Store.LoadEventsForIdentityAsync(await theDatabaseAsync(), new IdentityEventLoadRequest(
            IdentityEventSource.SliceIndex, tenantId, tally, 0, long.MaxValue, 1000)
        {
            ProjectionName = Tally, ProjectionVersion = version, EventTypes = [typeof(TallyTicked)]
        }, Cancellation)).Select(x => x.Sequence).ToArray();

    private async Task<long?> markAsync(string key)
        => await (await theDatabaseAsync()).FetchEventRangeMarkAsync(key, null, Cancellation);

    [Fact]
    public async Task the_first_rebuild_of_a_new_version_goes_by_identity()
    {
        SkipUnlessSupported();

        var one = Guid.NewGuid();
        var two = Guid.NewGuid();
        var first = await appendAsync(new TallyTicked([one]));
        var second = await appendAsync(new TallyTicked([one, two]));
        await runAsync();

        // Version 1 never sees this one, so there is no row to copy
        var third = await appendAsync(new TallyTicked([two]));

        await deployAsync(_second);
        (await rebuildGoesByIdentityAsync()).ShouldBeTrue();

        (await amountAsync(one)).ShouldBe(2);
        (await amountAsync(two)).ShouldBe(2);
        (await indexedAsync(2, one)).ShouldBe([first, second]);
        (await indexedAsync(2, two)).ShouldBe([second, third]);
        (await markAsync(SliceIndexMarks.KeyFor(Tally, 2))).ShouldBe(0);
        (await markAsync(SliceIndexMarks.CarryOverKeyFor(Tally, 2))).ShouldBeNull();
    }

    // Grouping the old event again would give it to the member who has the card now
    [Fact]
    public async Task the_rows_are_what_the_old_version_recorded()
    {
        SkipUnlessSupported();
        await startOverAsync(configure("compliance_carry_over_loyalty",
            () => version(new RebuildIndexedLoyaltyProjection(false), 1)));

        var card = Guid.NewGuid();
        var before = Guid.NewGuid();
        var after = Guid.NewGuid();
        await ownAsync(card, before);
        await appendAsync(new ParkingPointsEarned(card, 5));
        await runAsync();
        await ownAsync(card, after);

        await deployAsync(configure("compliance_carry_over_loyalty",
            () => version(new RebuildIndexedLoyaltyProjection(false), 2)));
        (await rebuildGoesByIdentityAsync(Loyalty)).ShouldBeTrue();

        (await pointsAsync(before)).ShouldBe(5);
        (await pointsAsync(after)).ShouldBeNull();
    }

    private async Task ownAsync(Guid card, Guid member)
    {
        await using var session = OpenSession();
        StoreDocument(session, new ComplianceCardOwner { Id = card, MemberId = member });
        await SaveChangesAsync(session);
    }

    [Fact]
    public async Task the_rows_of_every_tenant_come_along()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy, "This event store has no conjoined event tenancy");
        await startOverAsync(configure("compliance_carry_over_conjoined",
            () => version(new RebuildIndexedTallyProjection(), 1), true));

        var shared = Guid.NewGuid();
        var red = await appendAsync(new TallyTicked([shared]), "red");
        var blue = await appendAsync(new TallyTicked([shared]), "blue");
        await runAsync();

        await deployAsync(configure("compliance_carry_over_conjoined",
            () => version(new RebuildIndexedTallyProjection(), 2), true));
        (await rebuildGoesByIdentityAsync()).ShouldBeTrue();

        (await amountAsync(shared, "red")).ShouldBe(1);
        (await amountAsync(shared, "blue")).ShouldBe(1);
        (await indexedAsync(2, shared, "red")).ShouldBe([red]);
        (await indexedAsync(2, shared, "blue")).ShouldBe([blue]);
    }

    [Fact]
    public async Task a_copy_keeps_the_rows_of_an_event_together_and_ends_at_the_ceiling()
    {
        SkipUnlessSupported();

        var tallies = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        var first = await appendAsync(new TallyTicked(tallies));
        var second = await appendAsync(new TallyTicked(tallies));
        var third = await appendAsync(new TallyTicked(tallies));
        await runAsync();
        await deployAsync(_second);

        var database = await theDatabaseAsync();
        var request = new SliceIndexCopyRequest
        {
            ProjectionName = Tally, FromVersion = 1, ToVersion = 2,
            Grouping = (await markAsync(SliceIndexMarks.GroupingKeyFor(Tally, 1))).ShouldNotBeNull(),
            AfterSequence = 0, Ceiling = second, Limit = 2
        };

        var through = first - 1;
        while (through < second)
        {
            var next = (await database.CopySliceIndexAsync(request with { AfterSequence = through }, Cancellation))
                .ShouldNotBeNull();
            next.ShouldBeGreaterThan(through);
            next.ShouldBeLessThanOrEqualTo(second);
            through = next;

            // Of every event all rows or none
            var counts = new List<int>();
            foreach (var tally in tallies) counts.Add((await indexedAsync(2, tally)).Length);
            counts.Distinct().Count().ShouldBe(1);
        }

        // Again from the start: what is there stays, once
        await database.CopySliceIndexAsync(request with { Limit = 1000 }, Cancellation);
        foreach (var tally in tallies) (await indexedAsync(2, tally)).ShouldBe([first, second]);

        (await database.CopySliceIndexAsync(request with { AfterSequence = second, Ceiling = third, Limit = 1000 },
            Cancellation)).ShouldBe(third);
        foreach (var tally in tallies) (await indexedAsync(2, tally)).ShouldBe([first, second, third]);
    }

    [Fact]
    public async Task nothing_is_copied_under_another_grouping_or_from_a_version_without_an_index()
    {
        SkipUnlessSupported();

        var tally = Guid.NewGuid();
        var first = await appendAsync(new TallyTicked([tally]));
        await runAsync();
        await deployAsync(_second);

        var database = await theDatabaseAsync();
        var request = new SliceIndexCopyRequest
        {
            ProjectionName = Tally, FromVersion = 1, ToVersion = 2, Grouping = 4711, AfterSequence = 0,
            Ceiling = first, Limit = 1000
        };

        (await database.CopySliceIndexAsync(request, Cancellation)).ShouldBeNull();

        await database.SetEventRangeMarkAsync(SliceIndexMarks.GroupingKeyFor(Tally, 99), null, 4711, Cancellation);
        (await database.CopySliceIndexAsync(request with { FromVersion = 99 }, Cancellation)).ShouldBeNull();

        (await indexedAsync(2, tally)).ShouldBeEmpty();
    }
}
