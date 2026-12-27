using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Fetching;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Aggregate write cache fetch-path events and aggregates

public record WriteCacheTicked;

public record WriteCacheTocked;

/// <summary>
/// The shape the fetch-path facts poison: a cached aggregate whose <see cref="Ticks" /> is planted at 100 or more can
/// be told from anything folded from the stream, which never gets near that.
/// </summary>
public interface IWriteCacheTally
{
    Guid Id { get; set; }
    int Ticks { get; set; }
    int Tocks { get; set; }
}

/// <summary>Inline-snapshotted and enrolled in the cache (jasperfx#1530).</summary>
public partial class WriteCacheInlineTally: IWriteCacheTally
{
    public Guid Id { get; set; }
    public int Ticks { get; set; }
    public int Tocks { get; set; }

    public static WriteCacheInlineTally Create(WriteCacheTicked e) => new() { Ticks = 1 };

    public void Apply(WriteCacheTicked e) => Ticks++;

    public void Apply(WriteCacheTocked e) => Tocks++;
}

/// <summary>Async-snapshotted and enrolled. The daemon never runs, so its snapshot always lags (jasperfx#1530).</summary>
public partial class WriteCacheAsyncTally: IWriteCacheTally
{
    public Guid Id { get; set; }
    public int Ticks { get; set; }
    public int Tocks { get; set; }

    public static WriteCacheAsyncTally Create(WriteCacheTicked e) => new() { Ticks = 1 };

    public void Apply(WriteCacheTicked e) => Ticks++;

    public void Apply(WriteCacheTocked e) => Tocks++;
}

/// <summary>Folded live, never snapshotted, and enrolled (jasperfx#1530).</summary>
public partial class WriteCacheLiveTally: IWriteCacheTally
{
    public Guid Id { get; set; }
    public int Ticks { get; set; }
    public int Tocks { get; set; }

    public static WriteCacheLiveTally Create(WriteCacheTicked e) => new() { Ticks = 1 };

    public void Apply(WriteCacheTicked e) => Ticks++;

    public void Apply(WriteCacheTocked e) => Tocks++;
}

#endregion

/// <summary>
/// The fetch a fact of <see cref="AggregateWriteCacheCompliance{TFixture,TOperations,TQuerySession}" /> goes through
/// (jasperfx#1530, marten#6086). Every path but <see cref="Plain" /> is gated by a flag of its own on the fixture.
/// </summary>
public enum AggregateWriteCachePath
{
    /// <summary><c>FetchForWriting(id)</c>. The path the rest of the suite already pins; ungated.</summary>
    Plain,

    /// <summary><c>FetchForWriting(id, expectedVersion)</c>. Gated by <c>SupportsCachingExpectedVersionFetchesForWriting</c>.</summary>
    ExpectedVersion,

    /// <summary><c>FetchForExclusiveWriting(id)</c>. Gated by <c>SupportsCachingExclusiveFetchesForWriting</c>.</summary>
    Exclusive,

    /// <summary>A batched <c>FetchForWriting(id)</c>. Gated by <c>SupportsCachingBatchedFetchesForWriting</c>.</summary>
    Batched,

    /// <summary>A batched <c>FetchForWriting(id, expectedVersion)</c>. Gated by <c>SupportsCachingBatchedFetchesForWriting</c>.</summary>
    BatchedWithExpectedVersion,

    /// <summary>A batched <c>FetchForExclusiveWriting(id)</c>. Gated by <c>SupportsCachingBatchedFetchesForWriting</c>.</summary>
    BatchedExclusive,

    /// <summary><c>FetchManyForWriting([id])</c>. Gated by <c>SupportsCachingFetchManyForWriting</c>.</summary>
    FetchMany
}

// jasperfx#1530: the write cache on every fetch path, ported from Marten's caching_aggregates_on_every_fetch_for_writing_path
// and caching_live_aggregates_for_writing, Polecat's copies of both, and Fisher's aggregate_write_cache and
// aggregate_write_cache_interleaving. Assertions are the ones the stores share. Left out on purpose, because the stores
// differ and none is wrong: the version an entry is labelled with (Marten labels an Inline entry with the committed
// version; Polecat and Fisher with the version fetched), how many events a hit replays (a store metric each measures its
// own way), and whether an archived stream's events are in a Live fold (Fisher keeps them).
public abstract partial class AggregateWriteCacheCompliance<TFixture, TOperations, TQuerySession>
{
    private static void configureTallies(ComplianceStoreConfig config, bool registerLiveAggregations)
    {
        config.Snapshot<WriteCacheInlineTally>(SnapshotLifecycle.Inline);
        config.Snapshot<WriteCacheAsyncTally>(SnapshotLifecycle.Async);
        if (registerLiveAggregations)
        {
            config.LiveAggregation<WriteCacheLiveTally>();
        }

        config.CacheAggregatesForWriting<WriteCacheInlineTally>(_cache);
        config.CacheAggregatesForWriting<WriteCacheAsyncTally>(_cache);
        config.CacheAggregatesForWriting<WriteCacheLiveTally>(_cache);
    }

    // The same store under conjoined tenancy, for cached_aggregates_do_not_cross_tenants
    private static readonly Action<ComplianceStoreConfig> _registeredTenantConfiguration = tenantConfiguration(true);
    private static readonly Action<ComplianceStoreConfig> _unregisteredTenantConfiguration = tenantConfiguration(false);

    private static Action<ComplianceStoreConfig> tenantConfiguration(bool register) => config =>
    {
        configureStore(config, register);
        config.SchemaName = "compliance_aggregate_cache_tenants";
        config.ConjoinedEventTenancy = true;
    };

    private static readonly ProjectionLifecycle[] _lifecycles =
        [ProjectionLifecycle.Inline, ProjectionLifecycle.Async, ProjectionLifecycle.Live];

    public static TheoryData<ProjectionLifecycle, AggregateWriteCachePath> EveryWriteCachePath()
    {
        var data = new TheoryData<ProjectionLifecycle, AggregateWriteCachePath>();
        foreach (var lifecycle in _lifecycles)
        {
            foreach (var path in Enum.GetValues(typeof(AggregateWriteCachePath)).Cast<AggregateWriteCachePath>())
            {
                data.Add(lifecycle, path);
            }
        }

        return data;
    }

    public static TheoryData<ProjectionLifecycle, AggregateWriteCachePath> ExpectedVersionWriteCachePaths()
    {
        var data = new TheoryData<ProjectionLifecycle, AggregateWriteCachePath>();
        foreach (var lifecycle in _lifecycles)
        {
            data.Add(lifecycle, AggregateWriteCachePath.ExpectedVersion);
            data.Add(lifecycle, AggregateWriteCachePath.BatchedWithExpectedVersion);
        }

        return data;
    }

    public static TheoryData<ProjectionLifecycle, AggregateWriteCachePath> TombstoneWriteCachePaths()
    {
        var data = new TheoryData<ProjectionLifecycle, AggregateWriteCachePath>();
        foreach (var lifecycle in _lifecycles)
        {
            data.Add(lifecycle, AggregateWriteCachePath.Plain);
            data.Add(lifecycle, AggregateWriteCachePath.Batched);
            data.Add(lifecycle, AggregateWriteCachePath.FetchMany);
        }

        return data;
    }

    public static TheoryData<ProjectionLifecycle> EveryWriteCacheLifecycle()
        => new(_lifecycles);

    #region Gates and helpers

    private void skipUnlessCached(ProjectionLifecycle lifecycle, AggregateWriteCachePath path)
    {
        if (lifecycle == ProjectionLifecycle.Live)
        {
            Assert.SkipUnless(theFixture.SupportsCachingLiveAggregatesForWriting,
                "This event store does not cache Live aggregates for writing");
        }

        switch (path)
        {
            case AggregateWriteCachePath.ExpectedVersion:
                Assert.SkipUnless(theFixture.SupportsCachingExpectedVersionFetchesForWriting,
                    "This event store does not cache FetchForWriting(id, expectedVersion)");
                break;
            case AggregateWriteCachePath.Exclusive:
                Assert.SkipUnless(theFixture.SupportsCachingExclusiveFetchesForWriting,
                    "This event store does not cache FetchForExclusiveWriting");
                break;
            case AggregateWriteCachePath.Batched:
            case AggregateWriteCachePath.BatchedWithExpectedVersion:
            case AggregateWriteCachePath.BatchedExclusive:
                Assert.SkipUnless(theFixture.SupportsBatchedAggregateFetching && theFixture.SupportsCachingBatchedFetchesForWriting,
                    "This event store does not cache batched fetches for writing");
                break;
            case AggregateWriteCachePath.FetchMany:
                Assert.SkipUnless(theFixture.SupportsCachingFetchManyForWriting,
                    "This event store does not cache FetchManyForWriting");
                break;
        }
    }

    private Task runForLifecycle(ProjectionLifecycle lifecycle,
        Func<Task> inline, Func<Task> async, Func<Task> live)
        => lifecycle switch
        {
            ProjectionLifecycle.Inline => inline(),
            ProjectionLifecycle.Async => async(),
            _ => live()
        };

    private async Task<IEventStream<T>> fetchByPathAsync<T>(TOperations session, AggregateWriteCachePath path,
        Guid streamId, long expectedVersion) where T : class
    {
        switch (path)
        {
            case AggregateWriteCachePath.Plain:
                return await EventsFor(session).FetchForWriting<T>(streamId, Cancellation);
            case AggregateWriteCachePath.ExpectedVersion:
                return await EventsFor(session).FetchForWriting<T>(streamId, expectedVersion, Cancellation);
            case AggregateWriteCachePath.Exclusive:
                return await EventsFor(session).FetchForExclusiveWriting<T>(streamId, Cancellation);
            case AggregateWriteCachePath.Batched:
                return await FetchForWritingAsync<T>(session, streamId, FetchStyle.Batched);
            case AggregateWriteCachePath.BatchedWithExpectedVersion:
                return await FetchForWritingAsync<T>(session, streamId, FetchStyle.Batched, expectedVersion);
            case AggregateWriteCachePath.BatchedExclusive:
                return await FetchForExclusiveWritingAsync<T>(session, streamId, FetchStyle.Batched);
            case AggregateWriteCachePath.FetchMany:
                return (await EventsFor(session).FetchManyForWriting<T>(new[] { streamId }, Cancellation)).Single();
            default:
                throw new ArgumentOutOfRangeException(nameof(path));
        }
    }

    private async Task<Guid> aTallyAsync<T>(int ticks) where T : class
    {
        var streamId = Guid.NewGuid();
        await using var session = OpenSession();
        EventsFor(session).StartStream<T>(streamId,
            Enumerable.Range(0, ticks).Select(_ => (object)new WriteCacheTicked()).ToArray());
        await SaveChangesAsync(session);
        return streamId;
    }

    private async Task appendToTallyAsync(Guid streamId, params object[] events)
    {
        await using var session = OpenSession();
        EventsFor(session).Append(streamId, events);
        await SaveChangesAsync(session);
    }

    // A fetch through the path, an append and a commit, which leaves the aggregate in the cache under either policy
    private async Task warmTallyAsync<T>(AggregateWriteCachePath path, Guid streamId, long version) where T : class
    {
        await using var session = OpenSession();
        var stream = await fetchByPathAsync<T>(session, path, streamId, version);
        stream.AppendOne(new WriteCacheTocked());
        await SaveChangesAsync(session);
    }

    private AggregateCacheKey tallyKey<T>(Guid streamId)
    {
        var key = TheCache.StoredKeys.LastOrDefault(x => x.DocumentType == typeof(T) && Equals(x.Id, streamId));
        key.DocumentType.ShouldBe(typeof(T), $"The store never wrote an entry for {typeof(T).Name} {streamId}");
        return key;
    }

    // Plant a cached aggregate nothing folded from the stream can match, at the version the store labelled the entry
    // with, or at the one given
    private void poisonTally<T>(Guid streamId, int ticks, long? version = null) where T : class, IWriteCacheTally, new()
    {
        var key = tallyKey<T>(streamId);
        var labelled = TheCache.TryPeek(key, out _, out var stored) ? stored : 0;
        TheCache.Seed(key, new T { Id = streamId, Ticks = ticks }, version ?? labelled);
    }

    #endregion

    #region Every fetch path (marten#6086, polecat#1073)

    /// <summary>
    /// Six handlers, one stream, each in its own session, each appending two events. Every hop after the first is a
    /// hit and starts from the hop before.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryWriteCachePath))]
    public Task each_hop_of_a_chain_starts_from_the_hop_before(ProjectionLifecycle lifecycle,
        AggregateWriteCachePath path)
    {
        skipUnlessCached(lifecycle, path);
        return runForLifecycle(lifecycle, () => chainAsync<WriteCacheInlineTally>(path),
            () => chainAsync<WriteCacheAsyncTally>(path), () => chainAsync<WriteCacheLiveTally>(path));
    }

    private async Task chainAsync<T>(AggregateWriteCachePath path) where T : class, IWriteCacheTally
    {
        var streamId = await aTallyAsync<T>(10);
        var hitsBefore = TheCache.Hits;

        for (var hop = 0; hop < 6; hop++)
        {
            await using var session = OpenSession();
            var stream = await fetchByPathAsync<T>(session, path, streamId, 10 + 2 * hop);

            var tally = stream.Aggregate.ShouldNotBeNull();
            tally.Ticks.ShouldBe(10 + hop);
            tally.Tocks.ShouldBe(hop);
            stream.CurrentVersion.ShouldBe(10 + 2 * hop);

            stream.AppendMany(new WriteCacheTicked(), new WriteCacheTocked());
            await SaveChangesAsync(session);
        }

        (TheCache.Hits - hitsBefore).ShouldBe(5);
    }

    /// <summary>
    /// A hit is folded onto the cached aggregate, not refolded from the stream: a poisoned entry shows through. On a
    /// Live or Async aggregate the events appended after the entry are folded onto it too. An Inline entry is used only
    /// at the stream's own version on some stores (Marten), so no event is appended under it.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryWriteCachePath))]
    public Task a_cache_hit_is_folded_onto_the_cached_aggregate(ProjectionLifecycle lifecycle,
        AggregateWriteCachePath path)
    {
        skipUnlessCached(lifecycle, path);
        return runForLifecycle(lifecycle, () => foldedOntoAsync<WriteCacheInlineTally>(path, false),
            () => foldedOntoAsync<WriteCacheAsyncTally>(path, true),
            () => foldedOntoAsync<WriteCacheLiveTally>(path, true));
    }

    private async Task foldedOntoAsync<T>(AggregateWriteCachePath path, bool appendBehindTheEntry)
        where T : class, IWriteCacheTally, new()
    {
        var streamId = await aTallyAsync<T>(3);
        await warmTallyAsync<T>(path, streamId, 3);
        poisonTally<T>(streamId, 100);

        var expectedTicks = 100;
        long version = 4;
        if (appendBehindTheEntry)
        {
            await appendToTallyAsync(streamId, new WriteCacheTicked(), new WriteCacheTicked());
            expectedTicks = 102;
            version = 6;
        }

        var hitsBefore = TheCache.Hits;

        await using var session = OpenSession();
        var stream = await fetchByPathAsync<T>(session, path, streamId, version);

        (TheCache.Hits - hitsBefore).ShouldBe(1);
        stream.CurrentVersion.ShouldBe(version);
        stream.Aggregate.ShouldNotBeNull().Ticks.ShouldBe(expectedTicks);
    }

    /// <summary>A cached aggregate ahead of the stream (a restored database) is not used, on any path.</summary>
    [Theory]
    [MemberData(nameof(EveryWriteCachePath))]
    public Task a_cache_ahead_of_the_stream_is_not_used(ProjectionLifecycle lifecycle, AggregateWriteCachePath path)
    {
        skipUnlessCached(lifecycle, path);
        return runForLifecycle(lifecycle, () => aheadAsync<WriteCacheInlineTally>(path),
            () => aheadAsync<WriteCacheAsyncTally>(path), () => aheadAsync<WriteCacheLiveTally>(path));
    }

    private async Task aheadAsync<T>(AggregateWriteCachePath path) where T : class, IWriteCacheTally, new()
    {
        var streamId = await aTallyAsync<T>(3);
        await warmTallyAsync<T>(path, streamId, 3);
        poisonTally<T>(streamId, 100, 99);

        await using var session = OpenSession();
        var stream = await fetchByPathAsync<T>(session, path, streamId, 4);

        stream.CurrentVersion.ShouldBe(4);
        var tally = stream.Aggregate.ShouldNotBeNull();
        tally.Ticks.ShouldBe(3);
        tally.Tocks.ShouldBe(1);
    }

    /// <summary>The stream moved on without the cache; the hit still answers the stream's aggregate.</summary>
    [Theory]
    [MemberData(nameof(EveryWriteCachePath))]
    public Task a_stale_entry_still_yields_the_correct_aggregate(ProjectionLifecycle lifecycle,
        AggregateWriteCachePath path)
    {
        skipUnlessCached(lifecycle, path);
        return runForLifecycle(lifecycle, () => staleAsync<WriteCacheInlineTally>(path),
            () => staleAsync<WriteCacheAsyncTally>(path), () => staleAsync<WriteCacheLiveTally>(path));
    }

    private async Task staleAsync<T>(AggregateWriteCachePath path) where T : class, IWriteCacheTally
    {
        var streamId = await aTallyAsync<T>(3);
        await warmTallyAsync<T>(path, streamId, 3);

        await appendToTallyAsync(streamId, new WriteCacheTicked(), new WriteCacheTocked(), new WriteCacheTicked());

        var hitsBefore = TheCache.Hits;

        await using var session = OpenSession();
        var stream = await fetchByPathAsync<T>(session, path, streamId, 7);

        TheCache.Hits.ShouldBeGreaterThan(hitsBefore);
        stream.CurrentVersion.ShouldBe(7);
        var tally = stream.Aggregate.ShouldNotBeNull();
        tally.Ticks.ShouldBe(5);
        tally.Tocks.ShouldBe(2);
    }

    /// <summary>
    /// The expected version is checked against the stream, never against the version the cached entry claims.
    /// </summary>
    [Theory]
    [MemberData(nameof(ExpectedVersionWriteCachePaths))]
    public Task the_expected_version_is_checked_against_the_stream_not_the_cache(ProjectionLifecycle lifecycle,
        AggregateWriteCachePath path)
    {
        skipUnlessCached(lifecycle, path);
        return runForLifecycle(lifecycle, () => expectedVersionAsync<WriteCacheInlineTally>(path),
            () => expectedVersionAsync<WriteCacheAsyncTally>(path),
            () => expectedVersionAsync<WriteCacheLiveTally>(path));
    }

    private async Task expectedVersionAsync<T>(AggregateWriteCachePath path) where T : class, IWriteCacheTally, new()
    {
        var streamId = await aTallyAsync<T>(3);
        await warmTallyAsync<T>(path, streamId, 3);
        var key = tallyKey<T>(streamId);

        // The cached aggregate says the stream is at the version the caller expects. The stream says otherwise.
        TheCache.Seed(key, new T { Id = streamId, Ticks = 3, Tocks = 1 }, 4);
        await appendToTallyAsync(streamId, new WriteCacheTicked());

        await ShouldFailWithAsync<ConcurrencyException>(async () =>
        {
            await using var session = OpenSession();
            var stream = await fetchByPathAsync<T>(session, path, streamId, 4);
            stream.AppendOne(new WriteCacheTocked());
            await SaveChangesAsync(session);
        });

        TheCache.Seed(key, new T { Id = streamId, Ticks = 3, Tocks = 1 }, 4);

        await using var right = OpenSession();
        var accepted = await fetchByPathAsync<T>(right, path, streamId, 5);
        accepted.CurrentVersion.ShouldBe(5);
        var tally = accepted.Aggregate.ShouldNotBeNull();
        tally.Ticks.ShouldBe(4);
        tally.Tocks.ShouldBe(1);
    }

    #endregion

    #region Streams that are gone

    /// <summary>
    /// polecat#1035: an archived stream is not served from the cache, even from an entry at the stream's own version,
    /// which has no delta to read. Live only, as in Marten and Polecat; the poisoned entry must not come back, and the
    /// fetch answers at the stream's version. Only for a store that leaves the archived events out of the Live fold
    /// (<c>ExcludesArchivedEventsFromLiveFetchesForWriting</c>): Fisher keeps them, so its entry is the same answer.
    /// </summary>
    [Theory]
    [InlineData(AggregateWriteCachePath.Plain)]
    [InlineData(AggregateWriteCachePath.ExpectedVersion)]
    [InlineData(AggregateWriteCachePath.Exclusive)]
    [InlineData(AggregateWriteCachePath.Batched)]
    [InlineData(AggregateWriteCachePath.BatchedWithExpectedVersion)]
    [InlineData(AggregateWriteCachePath.BatchedExclusive)]
    [InlineData(AggregateWriteCachePath.FetchMany)]
    public async Task an_archived_live_stream_is_not_served_from_the_cache(AggregateWriteCachePath path)
    {
        skipUnlessCached(ProjectionLifecycle.Live, path);
        Assert.SkipUnless(theFixture.ExcludesArchivedEventsFromLiveFetchesForWriting,
            "This event store keeps an archived stream's events in a Live fetch, so its cached entry is the same answer");

        var streamId = await aTallyAsync<WriteCacheLiveTally>(3);
        await warmTallyAsync<WriteCacheLiveTally>(path, streamId, 3);
        poisonTally<WriteCacheLiveTally>(streamId, 100, 4);

        await using (var archive = OpenSession())
        {
            EventsFor(archive).ArchiveStream(streamId);
            await SaveChangesAsync(archive);
        }

        await using var session = OpenSession();
        var stream = await fetchByPathAsync<WriteCacheLiveTally>(session, path, streamId, 4);

        stream.CurrentVersion.ShouldBe(4);
        (stream.Aggregate?.Ticks ?? 0).ShouldBeLessThan(100, "the archived stream was served from the cache");
    }

    /// <summary>
    /// A tombstoned stream is not served from the cache: the fetch answers a stream at version 0, and the poisoned
    /// entry never comes back. A tombstone leaves an Inline snapshot where it was on some stores (Marten), so the
    /// aggregate itself is not pinned.
    /// </summary>
    [Theory]
    [MemberData(nameof(TombstoneWriteCachePaths))]
    public Task a_tombstoned_stream_is_not_served_from_the_cache(ProjectionLifecycle lifecycle,
        AggregateWriteCachePath path)
    {
        skipUnlessCached(lifecycle, path);
        Assert.SkipUnless(theFixture.SupportsTombstoneStream, "This event store does not tombstone streams");

        return runForLifecycle(lifecycle, () => tombstonedAsync<WriteCacheInlineTally>(path),
            () => tombstonedAsync<WriteCacheAsyncTally>(path), () => tombstonedAsync<WriteCacheLiveTally>(path));
    }

    private async Task tombstonedAsync<T>(AggregateWriteCachePath path) where T : class, IWriteCacheTally, new()
    {
        var streamId = await aTallyAsync<T>(3);
        await warmTallyAsync<T>(path, streamId, 3);
        poisonTally<T>(streamId, 100);

        await using (var tombstone = OpenSession())
        {
            EventsFor(tombstone).TombstoneStream(streamId);
            await SaveChangesAsync(tombstone);
        }

        await using var session = OpenSession();
        var stream = await fetchByPathAsync<T>(session, path, streamId, 0);

        stream.CurrentVersion.ShouldBe(0);
        (stream.Aggregate?.Ticks ?? 0).ShouldBeLessThan(100, "the tombstoned stream was served from the cache");
    }

    #endregion

    #region Many streams and many tenants

    /// <summary>
    /// <c>FetchManyForWriting</c> starts each stream from its own cached baseline.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryWriteCacheLifecycle))]
    public Task fetch_many_for_writing_uses_each_streams_own_baseline(ProjectionLifecycle lifecycle)
    {
        skipUnlessCached(lifecycle, AggregateWriteCachePath.FetchMany);
        return runForLifecycle(lifecycle, fetchManyAsync<WriteCacheInlineTally>,
            fetchManyAsync<WriteCacheAsyncTally>, fetchManyAsync<WriteCacheLiveTally>);
    }

    private async Task fetchManyAsync<T>() where T : class, IWriteCacheTally, new()
    {
        var one = await aTallyAsync<T>(3);
        var two = await aTallyAsync<T>(2);
        await warmTallyAsync<T>(AggregateWriteCachePath.Plain, one, 3);
        await warmTallyAsync<T>(AggregateWriteCachePath.Plain, two, 2);
        poisonTally<T>(one, 100);
        poisonTally<T>(two, 200);

        var hitsBefore = TheCache.Hits;

        await using var session = OpenSession();
        var streams = await EventsFor(session).FetchManyForWriting<T>(new[] { two, one }, Cancellation);

        (TheCache.Hits - hitsBefore).ShouldBe(2);
        streams[0].Aggregate.ShouldNotBeNull().Ticks.ShouldBe(200);
        streams[0].CurrentVersion.ShouldBe(3);
        streams[1].Aggregate.ShouldNotBeNull().Ticks.ShouldBe(100);
        streams[1].CurrentVersion.ShouldBe(4);
    }

    /// <summary>
    /// One stream id in two tenants, fetched alternately: each tenant's fetch starts from its own entry, and the
    /// entries are keyed by tenant.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryWriteCacheLifecycle))]
    public async Task cached_aggregates_do_not_cross_tenants(ProjectionLifecycle lifecycle)
    {
        skipUnlessCached(lifecycle, AggregateWriteCachePath.Plain);
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy,
            "This event store does not support conjoined event tenancy");

        await theFixture.ConfigureAsync(theFixture.SupportsLiveAggregationRegistration
            ? _registeredTenantConfiguration
            : _unregisteredTenantConfiguration);
        await theFixture.CleanEventDataAsync();
        TheCache.Reset();

        await runForLifecycle(lifecycle, tenantsAsync<WriteCacheInlineTally>, tenantsAsync<WriteCacheAsyncTally>,
            tenantsAsync<WriteCacheLiveTally>);
    }

    private async Task<TOperations> openTallySessionAsync(string tenantId)
    {
        var store = (IEventStore<TOperations, TQuerySession>)theFixture.EventStore;
        var databases = await theFixture.EventStore.AllDatabases();
        return store.OpenSession(databases.First(), tenantId);
    }

    private async Task tenantsAsync<T>() where T : class, IWriteCacheTally
    {
        const string one = "acme";
        const string two = "globex";

        var streamId = Guid.NewGuid();
        foreach (var (tenant, count) in new[] { (one, 3), (two, 5) })
        {
            await using var session = await openTallySessionAsync(tenant);
            EventsFor(session).StartStream<T>(streamId,
                Enumerable.Range(0, count).Select(_ => (object)new WriteCacheTicked()).ToArray());
            await SaveChangesAsync(session);
        }

        var hitsBefore = TheCache.Hits;
        var appended = new Dictionary<string, int> { [one] = 0, [two] = 0 };
        foreach (var tenant in new[] { one, two, one, two, one, two })
        {
            await using var session = await openTallySessionAsync(tenant);
            var stream = await EventsFor(session).FetchForWriting<T>(streamId, Cancellation);

            var tally = stream.Aggregate.ShouldNotBeNull();
            tally.Ticks.ShouldBe(tenant == one ? 3 : 5);
            tally.Tocks.ShouldBe(appended[tenant]);

            stream.AppendOne(new WriteCacheTocked());
            await SaveChangesAsync(session);
            appended[tenant]++;
        }

        (TheCache.Hits - hitsBefore).ShouldBe(4);
        TheCache.StoredKeys.Where(x => x.DocumentType == typeof(T)).Select(x => x.TenantId).Distinct()
            .OrderBy(x => x).ShouldBe(new[] { one, two });
    }

    #endregion

    #region When an entry is written (jasperfx#1050)

    /// <summary>
    /// A fetch whose session never commits writes nothing to the cache, even after an append: an entry written while
    /// the caller still holds the instance could be claimed by another session.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryWriteCacheLifecycle))]
    public Task a_fetch_that_never_commits_writes_nothing_to_the_cache(ProjectionLifecycle lifecycle)
    {
        skipUnlessCached(lifecycle, AggregateWriteCachePath.Plain);
        Assert.SkipUnless(theFixture.SupportsWriteCacheWriteBackOnCommit,
            "This event store does not write cache entries back only on commit");

        return runForLifecycle(lifecycle, neverCommitsAsync<WriteCacheInlineTally>,
            neverCommitsAsync<WriteCacheAsyncTally>, neverCommitsAsync<WriteCacheLiveTally>);
    }

    private async Task neverCommitsAsync<T>() where T : class, IWriteCacheTally
    {
        var streamId = await aTallyAsync<T>(3);

        await using (var session = OpenSession())
        {
            var stream = await EventsFor(session).FetchForWriting<T>(streamId, Cancellation);
            stream.Aggregate.ShouldNotBeNull().Ticks.ShouldBe(3);
            stream.AppendOne(new WriteCacheTocked());
        }

        TheCache.StoredKeys.ShouldNotContain(x => x.DocumentType == typeof(T) && Equals(x.Id, streamId));
    }

    /// <summary>
    /// A commit that fails its version check writes nothing back: the winner's state is the stream's, and the loser's
    /// fetched aggregate must not become the next baseline.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryWriteCacheLifecycle))]
    public Task a_failed_commit_writes_nothing_back(ProjectionLifecycle lifecycle)
    {
        skipUnlessCached(lifecycle, AggregateWriteCachePath.Plain);
        Assert.SkipUnless(theFixture.SupportsWriteCacheWriteBackOnCommit,
            "This event store does not write cache entries back only on commit");

        return runForLifecycle(lifecycle, failedCommitAsync<WriteCacheInlineTally>,
            failedCommitAsync<WriteCacheAsyncTally>, failedCommitAsync<WriteCacheLiveTally>);
    }

    private async Task failedCommitAsync<T>() where T : class, IWriteCacheTally
    {
        var streamId = await aTallyAsync<T>(3);

        await using var winner = OpenSession();
        await using var loser = OpenSession();
        var winning = await EventsFor(winner).FetchForWriting<T>(streamId, 3, Cancellation);
        var losing = await EventsFor(loser).FetchForWriting<T>(streamId, 3, Cancellation);

        winning.AppendOne(new WriteCacheTicked());
        await SaveChangesAsync(winner);

        var storedBefore = TheCache.StoredKeys.Count;

        losing.AppendMany(new WriteCacheTicked(), new WriteCacheTicked(), new WriteCacheTicked());
        await ShouldFailWithAsync<ConcurrencyException>(() => SaveChangesAsync(loser));

        TheCache.StoredKeys.Count.ShouldBe(storedBefore);

        await using var next = OpenSession();
        var stream = await EventsFor(next).FetchForWriting<T>(streamId, Cancellation);
        stream.CurrentVersion.ShouldBe(4);
        stream.Aggregate.ShouldNotBeNull().Ticks.ShouldBe(4);
    }

    #endregion

    #region A commit between the two reads (fisher#486)

    /// <summary>
    /// <c>FetchForWriting</c> reads the stream version, then folds. An append another session commits between the two
    /// must not land in an aggregate labelled with the older version, or the write-back stores it and the next fetch
    /// folds that event a second time. The append runs inside the cache's <c>TryTake</c>
    /// (<see cref="RecordingAggregateWriteCache.BeforeNextTake" />), which is between the reads on a store that takes
    /// the cache after its version read; on a store that takes it first, the fact still has to hold. The fetching
    /// session commits other work rather than an append, which would fail the version check before any write-back.
    /// </summary>
    [Theory]
    [InlineData(ProjectionLifecycle.Inline, false)]
    [InlineData(ProjectionLifecycle.Inline, true)]
    [InlineData(ProjectionLifecycle.Async, false)]
    [InlineData(ProjectionLifecycle.Async, true)]
    [InlineData(ProjectionLifecycle.Live, false)]
    [InlineData(ProjectionLifecycle.Live, true)]
    public Task a_commit_between_the_reads_is_not_folded_twice(ProjectionLifecycle lifecycle, bool cacheHit)
    {
        skipUnlessCached(lifecycle, AggregateWriteCachePath.Plain);
        Assert.SkipUnless(theFixture.SupportsWriteCacheInterleaving,
            "This event store cannot commit from inside its write cache's TryTake");

        return runForLifecycle(lifecycle, () => interleavedAsync<WriteCacheInlineTally>(cacheHit),
            () => interleavedAsync<WriteCacheAsyncTally>(cacheHit),
            () => interleavedAsync<WriteCacheLiveTally>(cacheHit));
    }

    private async Task fetchAndCommitOtherWorkAsync<T>(Guid streamId) where T : class
    {
        await using var session = OpenSession();
        await EventsFor(session).FetchForWriting<T>(streamId, Cancellation);

        // Other work in the same unit of work, so the commit runs and the write-back with it
        EventsFor(session).StartStream<T>(Guid.NewGuid(), new WriteCacheTicked());
        await SaveChangesAsync(session);
    }

    private async Task interleavedAsync<T>(bool cacheHit) where T : class, IWriteCacheTally
    {
        var streamId = await aTallyAsync<T>(1);

        if (cacheHit)
        {
            await fetchAndCommitOtherWorkAsync<T>(streamId);
        }

        TheCache.BeforeNextTake = () => appendToTallyAsync(streamId, new WriteCacheTicked());
        await fetchAndCommitOtherWorkAsync<T>(streamId);
        TheCache.BeforeNextTake.ShouldBeNull("the store never consulted the cache");

        await using var session = OpenSession();
        var stream = await EventsFor(session).FetchForWriting<T>(streamId, Cancellation);
        stream.CurrentVersion.ShouldBe(2);
        stream.Aggregate.ShouldNotBeNull().Ticks.ShouldBe(2);
    }

    #endregion
}
