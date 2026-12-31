using System.Collections.Concurrent;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace InMemoryEventStoreTests;

#region a projection in several versions

public record CoRated(Guid[] Films);

public record CoCardUsed(Guid Card);

public class CoRating
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

public class CoCardOwner
{
    public Guid Id { get; set; }
    public Guid Film { get; set; }
}

public partial class CoRatingProjection : MultiStreamProjection<CoRating, Guid>
{
    public CoRatingProjection()
    {
        Name = "CoRating";
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        Options.RebuildByIdentityPageSize = 2;
        Identities<CoRated>(x => x.Films);
    }

    public void Apply(CoRated e, CoRating rating) => rating.Count++;
}

public class CoStamp
{
    public Guid Id { get; set; }
    public long Last { get; set; }
}

public partial class CoStampProjection : MultiStreamProjection<CoStamp, Guid>
{
    public CoStampProjection()
    {
        Name = "CoStamp";
        Options.RebuildByIdentityPageSize = 2;
        Identities<CoRated>(x => x.Films);
    }

    public void Apply(IEvent<CoRated> e, CoStamp stamp) => stamp.Last = e.Sequence;
}

/// <summary>The same class text in every version, and yet another grouping from version 2 on.</summary>
public partial class CoVersionReadingProjection : MultiStreamProjection<CoRating, Guid>
{
    public CoVersionReadingProjection()
    {
        Name = "CoRating";
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        Identities<CoRated>(x => filmsOf(x));
    }

    private Guid[] filmsOf(CoRated e) => Version > 1 ? e.Films.Take(1).ToArray() : e.Films;

    public void Apply(CoRated e, CoRating rating) => rating.Count++;
}

/// <summary>Who gets the event depends on a document that changes.</summary>
public partial class CoCardProjection : MultiStreamProjection<CoRating, Guid>
{
    public CoCardProjection()
    {
        Name = "CoRating";
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        CustomGrouping(new CoCardGrouper());
    }

    public void Apply(CoCardUsed e, CoRating rating) => rating.Count++;
}

public class CoCardGrouper : IJasperFxAggregateGrouper<Guid, IInMemoryQuerySession>
{
    public async Task Group(IInMemoryQuerySession session, IReadOnlyList<IEvent> events, IEventGrouping<Guid> grouping)
    {
        foreach (var e in events.OfType<IEvent<CoCardUsed>>())
        {
            var owner = await session.LoadAsync<CoCardOwner>(e.Data.Card);
            if (owner != null) grouping.AddEvent(owner.Film, e);
        }
    }
}

#endregion

/// <summary>
/// jasperfx#1571: <see cref="SliceIndexOptions.CarryOverFromPreviousVersion" />. Each version is a deployment of its own on
/// the same data, as it is with two versions of an application side by side.
/// </summary>
public class a_new_version_takes_the_slice_index_along : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly InMemoryDocumentStore theStore = new();
    private readonly Guid[] theFilms = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
    private InMemoryEventDatabase theInMemoryDatabase = null!;
    private readonly Dictionary<uint, IProjectionDaemon> theDaemons = new();
    private IProjectionDaemon theDaemon = null!;

    // Goes into the message of a shard that doesn't catch up
    private readonly ConcurrentQueue<string> theLog = new();

    private sealed class VersionLog(uint version, ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => lines.Enqueue($"version {version} {logLevel}: {formatter(state, exception)} {exception}");
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private IEventDatabase theDatabase => theInMemoryDatabase;

    public async ValueTask InitializeAsync()
    {
        theStore.Events.AddEventType(typeof(CoRated));
        theStore.Events.AddEventType(typeof(CoCardUsed));
        theInMemoryDatabase = (InMemoryEventDatabase)(await theStore.AllDatabases()).Single();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var daemon in theDaemons.Values)
        {
            await daemon.StopAllAsync();
            daemon.Dispose();
        }
    }

    private static T version<T>(uint version, bool carriesOver = true) where T : ProjectionBase, new()
    {
        var projection = new T { Version = version };
        var index = projection.Options.UseSliceIndex(SliceIndexRetention.Full);
        if (carriesOver) index.CarryOverFromPreviousVersion();
        return projection;
    }

    // The first one is the new version
    private async Task deployAsync(params ProjectionBase[] versions)
    {
        foreach (var projection in versions)
        {
            var store = projection == versions[0] ? theStore : theStore.ForAnotherDeployment();
            store.Projections.Add((IProjectionSource<IInMemoryDocumentSession, IInMemoryQuerySession>)projection,
                ProjectionLifecycle.Async);
            theDaemons[projection.Version] = await store.BuildProjectionDaemonAsync(logger: new VersionLog(projection.Version, theLog));
        }

        theDaemon = theDaemons[versions[0].Version];
    }

    private async Task<long> rateAsync(params int[] films) => await appendAsync(new CoRated(films.Select(x => theFilms[x]).ToArray()));

    private async Task<long> appendAsync(object e)
    {
        await using var session = theStore.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), e);
        await session.SaveChangesAsync(Cancellation);
        return theStore.HighestEventSequence();
    }

    private static ShardName shard(uint version) => new("CoRating", ShardName.All, version);

    private async Task startAsync(uint version)
    {
        await theDaemons[version].StartAgentAsync(shard(version).Identity, Cancellation);
        await caughtUpAsync(version);
    }

    private Task caughtUpAsync(uint version) => caughtUpAsync(version, shard(version));

    private async Task caughtUpAsync(uint version, ShardName name)
    {
        var deadline = DateTimeOffset.UtcNow.Add(Timeout);
        while (theStore.ProgressionFor(name.Identity) < theStore.HighestEventSequence())
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline,
                $"version {version} did not catch up: {theStore.ProgressionFor(name.Identity)} of {theStore.HighestEventSequence()}, {theDaemons[version].StatusFor(name.Identity)}\n{string.Join('\n', theLog)}");
            await Task.Delay(20, Cancellation);
        }
    }

    private Task stopAsync(uint version) => theDaemons[version].StopAgentAsync(shard(version));

    private async Task runAsync(uint version)
    {
        await startAsync(version);
        await stopAsync(version);
    }

    private Task rebuildAsync() => theDaemon.RebuildProjectionAsync("CoRating", Timeout, Cancellation);

    private async Task<bool> wentByIdentityAsync(uint version)
        => await theDatabase.ReadRebuildByIdentityStatusAsync(shard(version), Cancellation) is
            { State: RebuildByIdentityState.Completed };

    private async Task<int[]> countsAsync()
    {
        await using var query = theStore.QuerySession();
        var ratings = query.Query<CoRating>().ToList().ToDictionary(x => x.Id, x => x.Count);
        return theFilms.Select(x => ratings.GetValueOrDefault(x)).ToArray();
    }

    private Task<long?> markAsync(string key) => theDatabase.FetchEventRangeMarkAsync(key, null, Cancellation);

    private Task setMarkAsync(string key, long? mark)
        => theDatabase.SetEventRangeMarkAsync(key, null, mark, Cancellation);

    private Task<long?> startOfAsync(uint version) => markAsync(SliceIndexMarks.KeyFor("CoRating", version));

    private Task<long?> groupingOfAsync(uint version) => markAsync(SliceIndexMarks.GroupingKeyFor("CoRating", version));

    private Task<long?> copiedAsync(uint version) => markAsync(SliceIndexMarks.CarryOverKeyFor("CoRating", version));

    private (int Film, long Sequence)[] rowsOf(uint version)
        => theStore.SliceIndexFor("CoRating", version)
            .Select(x => (Array.IndexOf(theFilms, (Guid)x.Identity), x.Sequence))
            .OrderBy(x => x.Sequence).ThenBy(x => x.Item1).ToArray();

    private (int Film, long Sequence)[] everyRow()
        => theStore.EventsForIdentity(new IdentityEventLoadRequest(IdentityEventSource.Scan, null, null, 0,
                long.MaxValue, int.MaxValue)).Where(x => x.Data is CoRated)
            .SelectMany(x => ((CoRated)x.Data).Films.Select(film => (Array.IndexOf(theFilms, film), x.Sequence)))
            .OrderBy(x => x.Sequence).ThenBy(x => x.Item1).ToArray();

    private async Task theIndexIsCompleteAsync(uint version)
    {
        (await startOfAsync(version)).ShouldBe(0);
        (await groupingOfAsync(version)).ShouldBe(await groupingOfAsync(1));
        (await copiedAsync(version)).ShouldBeNull();
        rowsOf(version).ShouldBe(everyRow());
    }

    private async Task someHistoryAsync()
    {
        await rateAsync(0);
        await rateAsync(0, 1, 2);
        await rateAsync(3, 1);
        await rateAsync(2);
    }

    [Fact]
    public async Task its_first_rebuild_goes_by_identity()
    {
        await deployAsync(version<CoRatingProjection>(2), version<CoRatingProjection>(1));
        await someHistoryAsync();
        await runAsync(1);

        // Version 1 never got to these, so they have no rows anywhere
        await rateAsync(0, 4);
        await rateAsync();

        await rebuildAsync();

        (await wentByIdentityAsync(2)).ShouldBeTrue();
        (await countsAsync()).ShouldBe([3, 2, 2, 1, 1]);
        await theIndexIsCompleteAsync(2);

        // And it is this version's own index from here on
        await rateAsync(4, 0);
        await startAsync(2);
        (await countsAsync()).ShouldBe([4, 2, 2, 1, 2]);
        await theIndexIsCompleteAsync(2);
        await stopAsync(2);
        await rebuildAsync();
        (await countsAsync()).ShouldBe([4, 2, 2, 1, 2]);
    }

    [Fact]
    public async Task it_has_to_be_asked_for()
    {
        await deployAsync(version<CoRatingProjection>(2, carriesOver: false), version<CoRatingProjection>(1));
        await someHistoryAsync();
        await runAsync(1);

        await rebuildAsync();

        (await wentByIdentityAsync(2)).ShouldBeFalse();
        (await countsAsync()).ShouldBe([2, 2, 2, 1, 0]);
        await theIndexIsCompleteAsync(2);
    }

    // The proof that the rows are the old version's: today the grouping has another answer for the first event
    [Fact]
    public async Task what_a_custom_grouping_answered_then_comes_along()
    {
        await deployAsync(version<CoCardProjection>(2), version<CoCardProjection>(1));
        var card = Guid.NewGuid();
        await ownAsync(card, theFilms[0]);
        await appendAsync(new CoCardUsed(card));
        await startAsync(1);
        await ownAsync(card, theFilms[1]);
        await appendAsync(new CoCardUsed(card));
        await caughtUpAsync(1);
        await stopAsync(1);

        await rebuildAsync();

        (await wentByIdentityAsync(2)).ShouldBeTrue();
        (await countsAsync()).ShouldBe([1, 1, 0, 0, 0]);
    }

    private async Task ownAsync(Guid card, Guid film)
    {
        await using var session = theStore.LightweightSession();
        session.Store(new CoCardOwner { Id = card, Film = film });
        await session.SaveChangesAsync(Cancellation);
    }

    [Theory]
    [InlineData(2L)]
    [InlineData(SliceIndexMarks.Interrupted)]
    [InlineData(null)]
    public async Task an_index_that_is_not_complete_stays_behind(long? start)
    {
        await deployAsync(version<CoRatingProjection>(2), version<CoRatingProjection>(1));
        await someHistoryAsync();
        await runAsync(1);
        await setMarkAsync(SliceIndexMarks.KeyFor("CoRating", 1), start);

        await nothingIsTakenAlongAsync();
    }

    [Fact]
    public async Task an_index_of_another_grouping_stays_behind()
    {
        await deployAsync(version<CoRatingProjection>(2), version<CoRatingProjection>(1));
        await someHistoryAsync();
        await runAsync(1);
        await setMarkAsync(SliceIndexMarks.GroupingKeyFor("CoRating", 1), 4711);

        await nothingIsTakenAlongAsync();
    }

    private async Task nothingIsTakenAlongAsync()
    {
        var copies = 0;
        theStore.BeforeSliceIndexCopy = _ =>
        {
            copies++;
            return Task.CompletedTask;
        };

        await rebuildAsync();

        copies.ShouldBe(0);
        (await wentByIdentityAsync(2)).ShouldBeFalse();
        (await countsAsync()).ShouldBe([2, 2, 2, 1, 0]);
        (await startOfAsync(2)).ShouldBe(0);
        rowsOf(2).ShouldBe(everyRow());

        // The rebuild by sequence wrote this version's own index, so the next one needs no other
        await rebuildAsync();
        (await wentByIdentityAsync(2)).ShouldBeTrue();
        (await countsAsync()).ShouldBe([2, 2, 2, 1, 0]);
    }

    [Fact]
    public async Task a_class_that_reads_its_version_gets_no_index_of_another_version()
    {
        await deployAsync(version<CoVersionReadingProjection>(2), version<CoVersionReadingProjection>(1));
        await someHistoryAsync();
        await runAsync(1);
        rowsOf(1).ShouldBe(everyRow());

        await rebuildAsync();

        // The hash is the same in both versions, and the grouping isn't
        (await groupingOfAsync(2)).ShouldBe(await groupingOfAsync(1));
        (await wentByIdentityAsync(2)).ShouldBeFalse();
        (await countsAsync()).ShouldBe([2, 0, 1, 1, 0]);
    }

    [Fact]
    public async Task the_newest_version_with_a_good_index_counts()
    {
        await deployAsync(version<CoRatingProjection>(5), version<CoRatingProjection>(3),
            version<CoRatingProjection>(1));
        await someHistoryAsync();
        await runAsync(1);
        await runAsync(3);
        await setMarkAsync(SliceIndexMarks.KeyFor("CoRating", 3), SliceIndexMarks.Interrupted);

        var from = new List<uint>();
        theStore.BeforeSliceIndexCopy = request =>
        {
            from.Add(request.FromVersion);
            return Task.CompletedTask;
        };

        await rebuildAsync();

        from.ShouldBe([1]);
        (await wentByIdentityAsync(5)).ShouldBeTrue();
        await theIndexIsCompleteAsync(5);
    }

    [Fact]
    public async Task a_copy_that_was_interrupted_carries_on_where_it_stopped()
    {
        await deployAsync(version<CoRatingProjection>(2), version<CoRatingProjection>(1));
        await someHistoryAsync();
        await runAsync(1);

        theStore.RowsPerSliceIndexCopy = 1;
        theStore.BeforeSliceIndexCopy = request => request.AfterSequence >= 2
            ? throw new DivideByZeroException("the process went away")
            : Task.CompletedTask;
        await Should.ThrowAsync<Exception>(rebuildAsync);

        // All rows of the second event, which has more than one copy takes. Nobody takes this for an index.
        rowsOf(2).ShouldBe(everyRow().Where(x => x.Sequence <= 2));
        (await startOfAsync(2)).ShouldBe(SliceIndexMarks.Interrupted);
        (await copiedAsync(2)).ShouldBe(2);

        var after = new List<long>();
        theStore.BeforeSliceIndexCopy = request =>
        {
            after.Add(request.AfterSequence);
            return Task.CompletedTask;
        };
        await rebuildAsync();

        after[0].ShouldBe(2);
        (await wentByIdentityAsync(2)).ShouldBeTrue();
        (await countsAsync()).ShouldBe([2, 2, 2, 1, 0]);
        await theIndexIsCompleteAsync(2);
    }

    [Fact]
    public async Task a_version_that_simply_starts_after_an_interrupted_copy_writes_its_own_index()
    {
        await deployAsync(version<CoRatingProjection>(2), version<CoRatingProjection>(1));
        await someHistoryAsync();
        await runAsync(1);

        theStore.RowsPerSliceIndexCopy = 1;
        theStore.BeforeSliceIndexCopy = request => request.AfterSequence > 0
            ? throw new DivideByZeroException("the process went away")
            : Task.CompletedTask;
        await Should.ThrowAsync<Exception>(rebuildAsync);

        await runAsync(2);

        (await startOfAsync(2)).ShouldBe(0);
        rowsOf(2).ShouldBe(everyRow());
    }

    [Fact]
    public async Task what_an_interrupted_copy_of_another_grouping_left_is_removed()
    {
        await deployAsync(version<CoRatingProjection>(2), version<CoRatingProjection>(1));
        await someHistoryAsync();
        await runAsync(1);

        // Rows that say something else, from an earlier build of version 2
        theStore.RowsPerSliceIndexCopy = 1;
        await runAsync(2);
        await setMarkAsync(SliceIndexMarks.KeyFor("CoRating", 2), SliceIndexMarks.Interrupted);
        await setMarkAsync(SliceIndexMarks.GroupingKeyFor("CoRating", 2), 4711);
        await setMarkAsync(SliceIndexMarks.CarryOverKeyFor("CoRating", 2), 3);

        var after = new List<long>();
        var left = -1;
        theStore.BeforeSliceIndexCopy = request =>
        {
            if (after.Count == 0) left = rowsOf(2).Length;
            after.Add(request.AfterSequence);
            return Task.CompletedTask;
        };
        await rebuildAsync();

        (after[0], left).ShouldBe((0L, 0));
        (await wentByIdentityAsync(2)).ShouldBeTrue();
        await theIndexIsCompleteAsync(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task an_old_version_that_changes_during_the_copy_ends_it(bool grouping)
    {
        await deployAsync(version<CoRatingProjection>(2), version<CoRatingProjection>(1));
        await someHistoryAsync();
        await runAsync(1);

        theStore.RowsPerSliceIndexCopy = 1;
        theStore.BeforeSliceIndexCopy = request => request.AfterSequence == 0
            ? Task.CompletedTask
            : grouping
                ? setMarkAsync(SliceIndexMarks.GroupingKeyFor("CoRating", 1), 0)
                : setMarkAsync(SliceIndexMarks.KeyFor("CoRating", 1), 2);
        await rebuildAsync();

        (await wentByIdentityAsync(2)).ShouldBeFalse();
        (await countsAsync()).ShouldBe([2, 2, 2, 1, 0]);
        (await copiedAsync(2)).ShouldBeNull();
        (await startOfAsync(2)).ShouldBe(0);
        rowsOf(2).ShouldBe(everyRow());
    }

    // What it writes up to the ceiling is either copied or grouped by the rebuild, and what it writes above is not there
    [Fact]
    public async Task the_old_version_goes_on_running()
    {
        await deployAsync(version<CoRatingProjection>(2), version<CoRatingProjection>(1));
        await someHistoryAsync();
        await startAsync(1);

        theStore.RowsPerSliceIndexCopy = 2;
        theStore.BeforeSliceIndexCopy = async request =>
        {
            for (var i = 0; i < 3; i++) await rateAsync(i, 4);
            if (request.AfterSequence % 2 == 0) await caughtUpAsync(1);
        };
        var ceiling = theStore.HighestEventSequence();
        await rebuildAsync();
        theStore.BeforeSliceIndexCopy = null;

        (await wentByIdentityAsync(2)).ShouldBeTrue();
        var rebuiltTo = theStore.ProgressionFor(shard(2).Identity);
        rebuiltTo.ShouldBeGreaterThanOrEqualTo(ceiling);
        rebuiltTo.ShouldBeLessThan(theStore.HighestEventSequence());
        rowsOf(2).ShouldBe(everyRow().Where(x => x.Sequence <= rebuiltTo));

        await caughtUpAsync(1);
        await stopAsync(1);
        await runAsync(2);
        await theIndexIsCompleteAsync(2);
        rowsOf(1).ShouldBe(everyRow());
    }

    // The members have an index each, and a composite is rebuilt by identity only when it can read all of them
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task the_members_of_a_composite_take_theirs_along_together(bool bothCarryOver)
    {
        InMemoryComposite composite(uint version)
        {
            var ratings = new InMemoryComposite("Ratings") { Version = version }
                .With(version<CoRatingProjection>(version))
                .With(version<CoStampProjection>(version, bothCarryOver));
            ratings.Options.RebuildStrategy = RebuildStrategy.ByIdentity;
            return ratings;
        }

        await deployAsync(composite(2), composite(1));
        await someHistoryAsync();

        var first = new ShardName("Ratings", ShardName.All, 1);
        await theDaemons[1].StartAgentAsync(first.Identity, Cancellation);
        await caughtUpAsync(1, first);
        await theDaemons[1].StopAgentAsync(first);
        rowsOf(1).ShouldBe(everyRow());

        await rateAsync(0, 4);
        await theDaemon.RebuildProjectionAsync("Ratings", Timeout, Cancellation);

        foreach (var member in new[] { "CoRating", "CoStamp" })
        {
            var status = await theDatabase.ReadRebuildByIdentityStatusAsync(new ShardName(member, ShardName.All, 2),
                Cancellation);
            (status is { State: RebuildByIdentityState.Completed }).ShouldBe(bothCarryOver, string.Join('\n', theLog));
        }

        theLog.Count(x => x.Contains("Copying the slice index")).ShouldBe(bothCarryOver ? 2 : 0);

        // By identity or by sequence, the documents and the new version's index are the same
        (await countsAsync()).ShouldBe([3, 2, 2, 1, 1]);
        await theIndexIsCompleteAsync(2);
        theStore.SliceIndexFor("CoStamp", 2).Count.ShouldBe(everyRow().Length);
        (await markAsync(SliceIndexMarks.KeyFor("CoStamp", 2))).ShouldBe(0);
    }

    [Fact]
    public async Task an_index_that_was_started_is_not_replaced()
    {
        await deployAsync(version<CoRatingProjection>(2), version<CoRatingProjection>(1));
        await someHistoryAsync();
        await runAsync(1);
        await runAsync(2);
        await setMarkAsync(SliceIndexMarks.KeyFor("CoRating", 2), 2);

        await nothingIsTakenAlongAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task the_status_says_which_version_has_one(bool carriesOver)
    {
        await deployAsync(version<CoRatingProjection>(2, carriesOver), version<CoRatingProjection>(1));
        await someHistoryAsync();
        (await statusAsync()).PreviousVersion.ShouldBeNull();

        await runAsync(1);
        var status = await statusAsync();
        (status.State, status.PreviousVersion, status.CarriesOver).ShouldBe((SliceIndexState.NotStarted, 1u, carriesOver));

        await rebuildAsync();
        status = await statusAsync();
        (status.State, status.PreviousVersion).ShouldBe((SliceIndexState.Complete, null));
    }

    private async Task<SliceIndexStatus> statusAsync()
        => (await theDaemon.ReadSliceIndexStatusAsync("CoRating", null, Cancellation)).Single();

    [Fact]
    public async Task a_copy_is_only_of_one_tenant_and_only_under_the_grouping_it_was_asked_for()
    {
        await deployAsync(version<CoRatingProjection>(2), version<CoRatingProjection>(1));
        await someHistoryAsync();
        await runAsync(1);

        var request = new SliceIndexCopyRequest
        {
            ProjectionName = "CoRating", FromVersion = 1, ToVersion = 2, Grouping = (await groupingOfAsync(1)).Value,
            AfterSequence = 1, Ceiling = 3, Limit = 100
        };

        (await theDatabase.CopySliceIndexAsync(request with { Grouping = 4711 }, Cancellation)).ShouldBeNull();
        (await theDatabase.CopySliceIndexAsync(request with { FromVersion = 9 }, Cancellation)).ShouldBeNull();
        rowsOf(2).ShouldBeEmpty();

        // The grouping mark of a tenant's shard is its own as well
        (await theDatabase.CopySliceIndexAsync(request with { TenantId = "red" }, Cancellation)).ShouldBeNull();
        await theDatabase.SetEventRangeMarkAsync(SliceIndexMarks.GroupingKeyFor("CoRating", 1), "red", request.Grouping,
            Cancellation);
        (await theDatabase.CopySliceIndexAsync(request with { TenantId = "red" }, Cancellation)).ShouldBe(3);
        rowsOf(2).ShouldBeEmpty();

        (await theDatabase.CopySliceIndexAsync(request, Cancellation)).ShouldBe(3);
        (await theDatabase.CopySliceIndexAsync(request, Cancellation)).ShouldBe(3);
        rowsOf(2).ShouldBe(everyRow().Where(x => x.Sequence is 2 or 3));
    }
}
