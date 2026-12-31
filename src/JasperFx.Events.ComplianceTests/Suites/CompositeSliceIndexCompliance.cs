using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>A member in a later stage: it reads the same events as the first stage, and what that made of them.</summary>
public partial class IndexedMemberFollowerProjection : ComplianceMemberLoyaltyProjectionBase
{
    public const string ProjectionName = "IndexedMemberFollower";

    public IndexedMemberFollowerProjection(SliceIndexRetention retention, TimeSpan? pruneInterval = null)
    {
        Name = ProjectionName;
        Identities<TallyTicked>(x => x.Tallies);
        Identity<Updated<ComplianceBalance>>(x => x.Entity.Id);

        var index = Options.UseSliceIndex(retention);
        if (pruneInterval.HasValue) index.PruneInterval = pruneInterval.Value;
    }

    public void Apply(TallyTicked e, ComplianceMemberLoyalty member) => member.Points++;

    public void Apply(Updated<ComplianceBalance> e, ComplianceMemberLoyalty member) => member.Points += 100;
}

/// <summary>
/// The slice index of composite members (jasperfx#1571). Each member with <c>UseSliceIndex()</c> keeps an index under
/// its own name and version, written in the composite's batch and torn down, rewound and pruned with the composite.
/// </summary>
[RequiresCapability("SupportsSliceIndexOnCompositeMembers")]
public abstract class CompositeSliceIndexCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    public const string CompositeName = "ComplianceIndexedComposite";
    private const string TallyName = "IndexedMemberTally";
    private const string FollowerName = IndexedMemberFollowerProjection.ProjectionName;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private static Action<ComplianceStoreConfig> configure(string schema, SliceIndexRetention retention,
        TimeSpan? pruneInterval = null) => config =>
    {
        config.SchemaName = schema;
        config.AddEventType<TallyTicked>();
        config.AddEventType<TallySideEffect>();
        config.AddCompositeProjection(CompositeName, composite =>
        {
            composite.Add(new ParkingIndexedTallyProjection(TallyName, retention, pruneInterval), 1);
            composite.Add(new IndexedMemberFollowerProjection(retention, pruneInterval), 2);
        });
    };

    private static readonly Action<ComplianceStoreConfig> _configuration =
        configure("compliance_indexed_composite", SliceIndexRetention.Full);

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsSliceIndexOnCompositeMembers,
            "This event store does not keep slice indexes for the members of a composite");
    }

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    // A store may give every member the version of its composite
    private uint versionOf(string member) => EventStore.RegisteredShardNames(true).First(x => x.Name == member).Version;

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).First();

    private async Task<long> tickAsync(params Guid[] tallies)
    {
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new TallyTicked(tallies));
            await SaveChangesAsync(session);
        }

        return await (await theDatabaseAsync()).FetchHighestEventSequenceNumber(Cancellation);
    }

    private async Task<long[]> indexedAsync(string member, Guid tally)
        => (await Store.LoadEventsForIdentityAsync(await theDatabaseAsync(), new IdentityEventLoadRequest(
            IdentityEventSource.SliceIndex, StorageConstants.DefaultTenantId, tally, 0, long.MaxValue, 1000)
        {
            ProjectionName = member,
            ProjectionVersion = versionOf(member),
            EventTypes = [typeof(TallyTicked)]
        }, Cancellation)).Select(x => x.Sequence).ToArray();

    private async Task<long?> startAsync(string member) => await (await theDatabaseAsync())
        .FetchEventRangeMarkAsync(SliceIndexMarks.KeyFor(member, versionOf(member)), null, Cancellation);

    private async Task bothMembersHaveAsync(Guid tally, params long[] sequences)
    {
        (await indexedAsync(TallyName, tally)).ShouldBe(sequences);
        (await indexedAsync(FollowerName, tally)).ShouldBe(sequences);
    }

    [Fact]
    public async Task every_member_records_its_own_events()
    {
        SkipUnlessSupported();

        var one = Guid.NewGuid();
        var two = Guid.NewGuid();
        var first = await tickAsync(one);
        var second = await tickAsync(one, two);

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        var third = await tickAsync(two);
        await WaitForNonStaleProjectionDataAsync(_timeout);

        await bothMembersHaveAsync(one, first, second);
        await bothMembersHaveAsync(two, second, third);
        (await startAsync(TallyName)).ShouldBe(0);
        (await startAsync(FollowerName)).ShouldBe(0);
    }

    [Fact]
    public async Task an_index_that_starts_after_existing_data_says_where_until_a_rebuild_writes_all_of_it()
    {
        SkipUnlessSupported();

        var tally = Guid.NewGuid();
        var first = await tickAsync(tally);
        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        // As if the index were turned on for members that already ran over this event
        var database = await theDatabaseAsync();
        foreach (var name in new[] { TallyName, FollowerName })
        {
            await database.SetEventRangeMarkAsync(SliceIndexMarks.KeyFor(name, versionOf(name)), null, first, Cancellation);
        }

        await StopDaemonAsync();
        daemon = await StartDaemonAsync();
        var second = await tickAsync(tally);
        await WaitForNonStaleProjectionDataAsync(_timeout);
        (await startAsync(TallyName)).ShouldBe(first);
        (await startAsync(FollowerName)).ShouldBe(first);

        await daemon.RebuildProjectionAsync(CompositeName, _timeout, Cancellation);

        await bothMembersHaveAsync(tally, first, second);
        (await startAsync(TallyName)).ShouldBe(0);
        (await startAsync(FollowerName)).ShouldBe(0);
    }

    [Fact]
    public async Task a_rewind_of_the_composite_writes_the_rows_above_it_again()
    {
        SkipUnlessSupported();

        var tally = Guid.NewGuid();
        var first = await tickAsync(tally);
        var second = await tickAsync(tally);
        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await StopDaemonAsync();

        await Store.RewindAgentProgressAsync(await theDatabaseAsync(), ShardName.Compose(CompositeName).Identity,
            Cancellation, first);
        await bothMembersHaveAsync(tally, first);

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await bothMembersHaveAsync(tally, first, second);
        (await startAsync(TallyName)).ShouldBe(0);
    }

    [Fact]
    public async Task members_that_start_from_nothing_again_write_their_index_from_the_start()
    {
        SkipUnlessSupported();

        var tally = Guid.NewGuid();
        var first = await tickAsync(tally);
        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await StopDaemonAsync();

        var database = await theDatabaseAsync();
        foreach (var name in new[] { CompositeName, TallyName, FollowerName })
        {
            await database.DeleteProjectionProgressByShardNameAsync(ShardName.Compose(name).Identity, Cancellation);
        }

        // What an earlier run left, about an index that began later
        await database.SetEventRangeMarkAsync(SliceIndexMarks.KeyFor(TallyName, versionOf(TallyName)), null, first, Cancellation);

        var second = await tickAsync(tally);
        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        await bothMembersHaveAsync(tally, first, second);
        (await startAsync(TallyName)).ShouldBe(0);
    }

    [Fact]
    public async Task rows_that_fell_out_of_the_window_are_deleted_for_every_member()
    {
        await theFixture.ConfigureAsync(configure("compliance_indexed_composite_pruned",
            SliceIndexRetention.ForParking(TimeSpan.FromMilliseconds(1)), TimeSpan.Zero));
        await theFixture.CleanEventDataAsync();
        SkipUnlessSupported();

        var tally = Guid.NewGuid();
        await tickAsync(tally);
        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        // On the composite's heartbeat, which also moves up where the index starts
        var until = DateTimeOffset.UtcNow +
                    ComplianceDaemonTimings.HeartbeatAllowanceFor(theFixture.ShardHeartbeatInterval);
        while (DateTimeOffset.UtcNow < until &&
               !(await startAsync(TallyName) is > 0 && await startAsync(FollowerName) is > 0))
        {
            await Task.Delay(100, Cancellation);
        }

        (await startAsync(TallyName)).ShouldNotBeNull().ShouldBeGreaterThan(0);
        (await startAsync(FollowerName)).ShouldNotBeNull().ShouldBeGreaterThan(0);
        await bothMembersHaveAsync(tally);
    }
}
