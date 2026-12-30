using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Rebuild from the slice index fixtures

/// <summary>
/// Tallies by plain <c>Identities</c> delegates, which nobody can turn around, with every row of the slice index kept.
/// </summary>
public partial class RebuildIndexedTallyProjection : ComplianceBalanceProjectionBase
{
    public const string ProjectionName = "RebuildIndexedTally";

    /// <summary>What <c>Apply</c> does today: a fact changes it to stand for a new version of the code.</summary>
    public static int Step = 1;

    public RebuildIndexedTallyProjection() : this(SliceIndexRetention.Full)
    {
    }

    public RebuildIndexedTallyProjection(SliceIndexRetention retention, bool acrossTenants = false)
    {
        Name = ProjectionName;
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;

        // Small, so a handful of tallies already takes several pages
        Options.RebuildByIdentityPageSize = 2;

        Identities<TallyTicked>(x => x.Tallies);
        Identities<TallyPoisoned>(x => x.Tallies);
        if (acrossTenants) TenancyGrouping = TenancyGrouping.AcrossTenants;
        Options.UseSliceIndex(retention);
    }

    public void Apply(TallyTicked e, ComplianceBalance tally) => tally.Amount += Step;

    public void Apply(TallyPoisoned e, ComplianceBalance tally)
    {
        // Not the document's id, which a new document only has once it is stored
        foreach (var id in e.Tallies) TallyPoison.ThrowIfPoisoned(id);
        tally.Amount++;
    }

    public override ValueTask RaiseSideEffects(ComplianceOperations operations, IEventSlice<ComplianceBalance> slice)
        => TallyPoison.RaiseFor(slice);
}

/// <summary>Points of whoever owns the card, which the grouping looks up.</summary>
public partial class RebuildIndexedLoyaltyProjection : ComplianceMemberLoyaltyProjectionBase
{
    public const string ProjectionName = "RebuildIndexedLoyalty";

    public RebuildIndexedLoyaltyProjection(bool rerunGrouping)
    {
        Name = ProjectionName;
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        CustomGrouping(new Grouper());

        var index = Options.UseSliceIndex(SliceIndexRetention.Full);
        if (rerunGrouping) index.RerunCustomGroupingOnReplay();
    }

    public void Apply(ParkingPointsEarned e, ComplianceMemberLoyalty member) => member.Points += e.Points;

    public class Grouper : IJasperFxAggregateGrouper<Guid, ComplianceQuerySession>
    {
        public async Task Group(ComplianceQuerySession session, IReadOnlyList<IEvent> events,
            IEventGrouping<Guid> grouping)
        {
            foreach (var e in events.OfType<IEvent<ParkingPointsEarned>>())
            {
                var owner = await session.LoadAsync<ComplianceCardOwner>(e.Data.CardId).ConfigureAwait(false);
                if (owner != null) grouping.AddEvent(owner.MemberId, e);
            }
        }
    }
}

#endregion

/// <summary>
/// Rebuilding a projection one identity at a time where the projection's slice index is the list of identities and of
/// their events (jasperfx#1571): any grouping, as long as the index is whole and today's grouping wrote it.
/// </summary>
/// <remarks>
/// <para>
/// A store enrolls by overriding <c>SupportsRebuildByIdentityFromSliceIndex</c> on its fixture. The rules of the plan,
/// the queue and the page guards are those of
/// <see cref="RebuildByIdentityCompliance{TFixture,TOperations,TQuerySession}" />.
/// </para>
/// <para>
/// A rebuild that must not trust the index goes by sequence and says why. Whether it did is told by the stored plan,
/// which only a rebuild by identity has.
/// </para>
/// </remarks>
[RequiresCapability("SupportsRebuildByIdentityFromSliceIndex")]
public abstract class RebuildByIdentityFromSliceIndexCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const string Tally = RebuildIndexedTallyProjection.ProjectionName;
    private const string Loyalty = RebuildIndexedLoyaltyProjection.ProjectionName;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private readonly List<Guid> _poisoned = [];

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

    private static readonly Action<ComplianceStoreConfig> _configuration =
        configure("compliance_rebuild_by_index", () => new RebuildIndexedTallyProjection());

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsRebuildByIdentityFromSliceIndex,
            "This event store does not rebuild a projection from its slice index (jasperfx#1571)");
        pauseOnErrors();
    }

    private void pauseOnErrors()
    {
        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Pause;
        Store.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
    }

    private async Task reconfigureAsync(Action<ComplianceStoreConfig> configuration)
    {
        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
        pauseOnErrors();
    }

    public override async ValueTask DisposeAsync()
    {
        RebuildIndexedTallyProjection.Step = 1;
        foreach (var tally in _poisoned) TallyPoison.Off(tally);
        await base.DisposeAsync();
    }

    private void poison(Guid tally)
    {
        _poisoned.Add(tally);
        TallyPoison.On(tally);
    }

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).First();

    private ShardName shardFor(string projectionName)
        => EventStore.RegisteredShardNames().Single(x => x.Name == projectionName);

    private async Task<RebuildByIdentityStatus?> statusAsync(string projectionName = Tally)
        => await (await theDatabaseAsync()).ReadRebuildByIdentityStatusAsync(shardFor(projectionName), Cancellation);

    private async Task<long> progressAsync()
        => await (await theDatabaseAsync()).ProjectionProgressFor(shardFor(Tally), Cancellation);

    private async Task<long> appendAsync(object @event, string? tenantId = null)
    {
        await using (var session = tenantId == null
                         ? OpenSession()
                         : Store.OpenSession(await theDatabaseAsync(), tenantId))
        {
            EventsFor(session).StartStream(Guid.NewGuid(), @event);
            await SaveChangesAsync(session);
        }

        return await (await theDatabaseAsync()).FetchHighestEventSequenceNumber(Cancellation);
    }

    private async Task<int?> amountAsync(Guid tally, string? tenantId = null)
    {
        await using var session =
            tenantId == null ? OpenSession() : Store.OpenSession(await theDatabaseAsync(), tenantId);
        return (await LoadDocumentAsync<ComplianceBalance>(session, tally))?.Amount;
    }

    private async Task<int?> pointsAsync(Guid member)
    {
        await using var session = OpenSession();
        return (await LoadDocumentAsync<ComplianceMemberLoyalty>(session, member))?.Points;
    }

    private async Task ownAsync(Guid card, Guid member)
    {
        await using var session = OpenSession();
        StoreDocument(session, new ComplianceCardOwner { Id = card, MemberId = member });
        await SaveChangesAsync(session);
    }

    private async Task<IProjectionDaemon> aCaughtUpDaemonAsync()
    {
        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        return daemon;
    }

    private async Task itWentByIdentityAsync(long identities)
    {
        var status = (await statusAsync()).ShouldNotBeNull("the projection was rebuilt by sequence");
        (status.State, status.Total, status.Completed + status.Failed)
            .ShouldBe((RebuildByIdentityState.Completed, identities, identities));
    }

    [Fact]
    public void the_store_says_that_it_can()
    {
        SkipUnlessSupported();
        EventStore.SupportsRebuildByIdentityFor(IdentityAccessClass.SliceIndex).ShouldBeTrue();
        Store.SupportsIdentityEventSource(IdentityEventSource.SliceIndex).ShouldBeTrue();
        Store.SupportsIdentityEventSource(IdentityEventSource.MissingFromSliceIndex).ShouldBeTrue();
    }

    [Fact]
    public async Task every_identity_is_rebuilt_from_its_own_events()
    {
        SkipUnlessSupported();

        var one = Guid.NewGuid();
        var two = Guid.NewGuid();
        var three = Guid.NewGuid();
        await appendAsync(new TallyTicked([one]));
        await appendAsync(new TallyTicked([one, two, three]));
        await appendAsync(new TallyTicked([]));
        await appendAsync(new TallyTicked([three, one]));

        var daemon = await aCaughtUpDaemonAsync();
        var ceiling = await progressAsync();

        // The code that makes the documents changes. Who gets an event does not.
        RebuildIndexedTallyProjection.Step = 10;
        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);

        await itWentByIdentityAsync(3);
        (await amountAsync(one)).ShouldBe(30);
        (await amountAsync(two)).ShouldBe(10);
        (await amountAsync(three)).ShouldBe(20);
        (await progressAsync()).ShouldBe(ceiling);

        // The shard carries on, and its index with it: the next rebuild goes the same way
        await daemon.StartAgentAsync(shardFor(Tally), Cancellation);
        await appendAsync(new TallyTicked([two]));
        await WaitForNonStaleProjectionDataAsync(_timeout);
        (await amountAsync(two)).ShouldBe(20);

        RebuildIndexedTallyProjection.Step = 100;
        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);
        await itWentByIdentityAsync(3);
        (await amountAsync(two)).ShouldBe(200);
    }

    // The shard has no rows for what it did not get to, and the rebuild covers those events like any other rebuild
    [Fact]
    public async Task events_the_shard_had_not_reached_are_grouped_first()
    {
        SkipUnlessSupported();

        var old = Guid.NewGuid();
        await appendAsync(new TallyTicked([old]));
        var daemon = await aCaughtUpDaemonAsync();
        await daemon.StopAgentAsync(shardFor(Tally));

        var fresh = Guid.NewGuid();
        await appendAsync(new TallyTicked([old, fresh]));
        var last = await appendAsync(new TallyTicked([fresh]));

        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);

        await itWentByIdentityAsync(2);
        (await amountAsync(old)).ShouldBe(2);
        (await amountAsync(fresh)).ShouldBe(2);
        (await progressAsync()).ShouldBe(last);
    }

    // It was skipped because applying it failed, so no batch ever recorded it. The fixed code is to get it.
    [Fact]
    public async Task an_event_that_was_skipped_is_back_once_it_applies()
    {
        SkipUnlessSupported();

        var tally = Guid.NewGuid();
        var other = Guid.NewGuid();
        await appendAsync(new TallyTicked([tally, other]));
        await appendAsync(new TallyPoisoned([tally]));

        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Skip;
        poison(tally);
        var daemon = await aCaughtUpDaemonAsync();
        (await amountAsync(tally)).ShouldBe(1);

        TallyPoison.Off(tally);
        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);

        await itWentByIdentityAsync(2);
        (await amountAsync(tally)).ShouldBe(2);
        (await amountAsync(other)).ShouldBe(1);
    }

    [Fact]
    public async Task an_index_that_began_in_the_middle_of_history_is_written_again_by_sequence()
    {
        SkipUnlessSupported();

        var tally = Guid.NewGuid();
        var first = await appendAsync(new TallyTicked([tally]));
        var daemon = await aCaughtUpDaemonAsync();

        // As if the index had been turned on here
        await (await theDatabaseAsync()).SetEventRangeMarkAsync(SliceIndexMarks.KeyFor(Tally, 1), null, first,
            Cancellation);

        RebuildIndexedTallyProjection.Step = 10;
        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);
        (await statusAsync()).ShouldBeNull();
        (await amountAsync(tally)).ShouldBe(10);

        // That rebuild wrote all of it, so the next one can use it
        RebuildIndexedTallyProjection.Step = 100;
        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);
        await itWentByIdentityAsync(1);
        (await amountAsync(tally)).ShouldBe(100);
    }

    // As if the index had been turned on at this sequence
    private async Task turnedOnAtAsync(string projectionName, long sequence)
    {
        var database = await theDatabaseAsync();
        await database.PruneSliceIndexAsync(new SliceIndexPruneRequest
        {
            ProjectionName = projectionName, DeleteThrough = sequence, OlderThan = DateTimeOffset.UtcNow.AddDays(1)
        }, Cancellation);
        await database.SetEventRangeMarkAsync(SliceIndexMarks.KeyFor(projectionName, 1), null, sequence, Cancellation);
    }

    private async Task<long?> indexStartAsync(string projectionName = Tally)
        => await (await theDatabaseAsync()).FetchEventRangeMarkAsync(SliceIndexMarks.KeyFor(projectionName, 1), null,
            Cancellation);

    [Fact]
    public async Task the_index_is_filled_for_old_events_while_the_projection_runs()
    {
        SkipUnlessSupported();

        var one = Guid.NewGuid();
        var two = Guid.NewGuid();
        await appendAsync(new TallyTicked([one]));
        await appendAsync(new TallyTicked([]));
        var last = await appendAsync(new TallyTicked([one, two]));
        await appendAsync(new TallyTicked([two]));
        var daemon = await aCaughtUpDaemonAsync();
        await turnedOnAtAsync(Tally, last);

        // An event that goes to nobody has no row, and isn't counted
        (await daemon.FillSliceIndexAsync(Tally, null, Cancellation)).ShouldBe(2);
        (await indexStartAsync()).ShouldBe(0);
        (await daemon.FillSliceIndexAsync(Tally, null, Cancellation)).ShouldBe(0);

        await appendAsync(new TallyTicked([one]));
        await WaitForNonStaleProjectionDataAsync(_timeout);
        (await amountAsync(one)).ShouldBe(3);

        RebuildIndexedTallyProjection.Step = 10;
        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);
        await itWentByIdentityAsync(2);
        (await amountAsync(one)).ShouldBe(30);
        (await amountAsync(two)).ShouldBe(20);
    }

    [Fact]
    public async Task an_index_of_another_grouping_is_not_filled()
    {
        SkipUnlessSupported();

        var first = await appendAsync(new TallyTicked([Guid.NewGuid()]));
        var daemon = await aCaughtUpDaemonAsync();
        await turnedOnAtAsync(Tally, first);
        await (await theDatabaseAsync()).SetEventRangeMarkAsync(SliceIndexMarks.GroupingKeyFor(Tally, 1), null, 4711,
            Cancellation);

        (await Should.ThrowAsync<SliceIndexFillRefusedException>(() =>
            daemon.FillSliceIndexAsync(Tally, null, Cancellation))).Reason.ShouldContain("another grouping");
        (await indexStartAsync()).ShouldBe(first);
    }

    [Fact]
    public async Task an_index_that_forgets_is_not_filled()
    {
        SkipUnlessSupported();
        await reconfigureAsync(configure("compliance_rebuild_by_index_short",
            () => new RebuildIndexedTallyProjection(SliceIndexRetention.ForParking(TimeSpan.FromDays(7)))));

        await appendAsync(new TallyTicked([Guid.NewGuid()]));
        var daemon = await aCaughtUpDaemonAsync();

        (await Should.ThrowAsync<SliceIndexFillRefusedException>(() =>
            daemon.FillSliceIndexAsync(Tally, null, Cancellation))).Reason.ShouldContain("SliceIndexRetention.Full");
    }

    // The card belongs to somebody else today
    [Fact]
    public async Task the_index_of_a_custom_grouping_is_not_filled()
    {
        SkipUnlessSupported();
        await reconfigureAsync(configure("compliance_rebuild_by_index_loyalty",
            () => new RebuildIndexedLoyaltyProjection(false)));

        var (daemon, _, _) = await aCardThatChangedHandsAsync();
        await turnedOnAtAsync(Loyalty, 1);

        (await Should.ThrowAsync<SliceIndexFillRefusedException>(() =>
            daemon.FillSliceIndexAsync(Loyalty, null, Cancellation))).Reason.ShouldContain("custom grouping");
        (await indexStartAsync(Loyalty)).ShouldBe(1);
    }

    [Fact]
    public async Task an_index_another_grouping_wrote_is_not_trusted()
    {
        SkipUnlessSupported();

        var tally = Guid.NewGuid();
        await appendAsync(new TallyTicked([tally]));
        var daemon = await aCaughtUpDaemonAsync();

        // The mark of a projection class that grouped differently
        await (await theDatabaseAsync()).SetEventRangeMarkAsync(SliceIndexMarks.GroupingKeyFor(Tally, 1), null, 4711,
            Cancellation);

        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);
        (await statusAsync()).ShouldBeNull();
        (await amountAsync(tally)).ShouldBe(1);

        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);
        await itWentByIdentityAsync(1);
    }

    [Fact]
    public async Task an_index_that_forgets_is_not_used()
    {
        SkipUnlessSupported();
        await reconfigureAsync(configure("compliance_rebuild_by_index_short",
            () => new RebuildIndexedTallyProjection(SliceIndexRetention.ForParking(TimeSpan.FromDays(7)))));

        var tally = Guid.NewGuid();
        await appendAsync(new TallyTicked([tally]));
        var daemon = await aCaughtUpDaemonAsync();

        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);
        (await statusAsync()).ShouldBeNull();
        (await amountAsync(tally)).ShouldBe(1);
    }

    [Fact]
    public async Task an_interrupted_rebuild_resumes_and_leaves_what_came_after_the_ceiling_to_the_shard()
    {
        SkipUnlessSupported();

        var oldest = Guid.NewGuid();
        await appendAsync(new TallyTicked([oldest]));
        var failing = Guid.NewGuid();
        await appendAsync(new TallyPoisoned([failing]));
        var newer = Guid.NewGuid();
        await appendAsync(new TallyTicked([newer]));
        var newest = Guid.NewGuid();
        await appendAsync(new TallyTicked([newest]));

        var daemon = await aCaughtUpDaemonAsync();
        var ceiling = await progressAsync();

        poison(failing);
        await Should.ThrowAsync<Exception>(() => daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation));
        TallyPoison.Off(failing);

        var status = (await statusAsync()).ShouldNotBeNull();
        (status.State, status.Total, status.Completed).ShouldBe((RebuildByIdentityState.Rebuilding, 4, 2));
        (await amountAsync(oldest)).ShouldBeNull();

        await appendAsync(new TallyTicked([newest, oldest]));

        await daemon.ResumeRebuildAsync(Tally, null, _timeout, Cancellation);
        (await progressAsync()).ShouldBe(ceiling);
        (await amountAsync(failing)).ShouldBe(1);
        (await amountAsync(oldest)).ShouldBe(1);
        (await amountAsync(newest)).ShouldBe(1);

        await daemon.StartAgentAsync(shardFor(Tally), Cancellation);
        await WaitForNonStaleProjectionDataAsync(_timeout);
        (await amountAsync(oldest)).ShouldBe(2);
        (await amountAsync(newest)).ShouldBe(2);
    }

    [Fact]
    public async Task an_abandoned_rebuild_can_go_by_identity_the_next_time()
    {
        SkipUnlessSupported();

        var failing = Guid.NewGuid();
        await appendAsync(new TallyPoisoned([failing]));
        var tally = Guid.NewGuid();
        await appendAsync(new TallyTicked([tally]));
        var daemon = await aCaughtUpDaemonAsync();

        poison(failing);
        await Should.ThrowAsync<Exception>(() => daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation));
        await daemon.AbandonRebuildAsync(Tally, null, Cancellation);
        TallyPoison.Off(failing);

        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);
        await itWentByIdentityAsync(2);
        (await amountAsync(failing)).ShouldBe(1);
        (await amountAsync(tally)).ShouldBe(1);
    }

    [Fact]
    public async Task a_custom_grouping_is_rebuilt_as_it_was_recorded()
    {
        SkipUnlessSupported();
        await reconfigureAsync(configure("compliance_rebuild_by_index_loyalty",
            () => new RebuildIndexedLoyaltyProjection(false)));

        var (daemon, before, after) = await aCardThatChangedHandsAsync();
        await daemon.RebuildProjectionAsync(Loyalty, _timeout, Cancellation);

        (await statusAsync(Loyalty)).ShouldNotBeNull().Total.ShouldBe(2);
        (await pointsAsync(before)).ShouldBe(5);
        (await pointsAsync(after)).ShouldBe(7);
    }

    [Fact]
    public async Task a_custom_grouping_that_is_to_run_again_makes_the_rebuild_go_by_sequence()
    {
        SkipUnlessSupported();
        await reconfigureAsync(configure("compliance_rebuild_by_index_rerun",
            () => new RebuildIndexedLoyaltyProjection(true)));

        var (daemon, before, after) = await aCardThatChangedHandsAsync();
        await daemon.RebuildProjectionAsync(Loyalty, _timeout, Cancellation);

        // Its answer is another one today, and only the events themselves can say for whom
        (await statusAsync(Loyalty)).ShouldBeNull();
        (await pointsAsync(before)).ShouldBeNull();
        (await pointsAsync(after)).ShouldBe(12);
    }

    private async Task<(IProjectionDaemon Daemon, Guid Before, Guid After)> aCardThatChangedHandsAsync()
    {
        var card = Guid.NewGuid();
        var before = Guid.NewGuid();
        var after = Guid.NewGuid();

        await ownAsync(card, before);
        await appendAsync(new ParkingPointsEarned(card, 5));
        var daemon = await aCaughtUpDaemonAsync();
        await ownAsync(card, after);
        await appendAsync(new ParkingPointsEarned(card, 7));
        await WaitForNonStaleProjectionDataAsync(_timeout);

        (await pointsAsync(before)).ShouldBe(5);
        (await pointsAsync(after)).ShouldBe(7);
        return (daemon, before, after);
    }

    [Fact]
    public async Task one_identity_in_two_tenants_is_two_identities()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy, "This event store has no conjoined event tenancy");
        await reconfigureAsync(configure("compliance_rebuild_by_index_conjoined",
            () => new RebuildIndexedTallyProjection(), true));

        var shared = Guid.NewGuid();
        await appendAsync(new TallyTicked([shared]), "red");
        await appendAsync(new TallyTicked([shared]), "red");
        await appendAsync(new TallyTicked([shared]), "blue");

        var daemon = await aCaughtUpDaemonAsync();
        RebuildIndexedTallyProjection.Step = 10;
        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);

        await itWentByIdentityAsync(2);
        (await amountAsync(shared, "red")).ShouldBe(20);
        (await amountAsync(shared, "blue")).ShouldBe(10);

        var plans = await (await theDatabaseAsync()).ReadRebuildByIdentityPlansAsync(shardFor(Tally), Cancellation);
        plans.Select(x => (x.TenantId, x.Total)).ShouldBe([("blue", 1L), ("red", 1L)], ignoreOrder: true);
    }

    // The document is in the default tenant, and its events are not
    [Fact]
    public async Task an_identity_across_tenants_gets_the_events_of_all_of_them()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy, "This event store has no conjoined event tenancy");
        await reconfigureAsync(configure("compliance_rebuild_by_index_across",
            () => new RebuildIndexedTallyProjection(SliceIndexRetention.Full, true), true));

        var shared = Guid.NewGuid();
        await appendAsync(new TallyTicked([shared]), "red");
        await appendAsync(new TallyTicked([shared]), "blue");

        var daemon = await aCaughtUpDaemonAsync();
        (await amountAsync(shared)).ShouldBe(2);

        RebuildIndexedTallyProjection.Step = 10;
        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);

        await itWentByIdentityAsync(1);
        (await amountAsync(shared)).ShouldBe(20);
    }
}
