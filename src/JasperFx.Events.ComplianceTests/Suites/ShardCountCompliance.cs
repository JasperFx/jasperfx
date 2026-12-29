using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// One projection as several shards, each with the events of its own range of the streams
/// (<see cref="AsyncOptions.ShardCount" />, marten#6005).
/// </summary>
/// <remarks>
/// <para>
/// A store enrolls by overriding <c>SupportsShardCount</c> on its fixture. The documents record the sequence of every
/// event they were given, so an event that two shards both applied, or neither, shows.
/// </para>
/// <para>
/// The hash is pinned by its values in JasperFx's own tests, for .NET. A store that computes it in its own language has
/// to pin the same values there.
/// </para>
/// </remarks>
[RequiresCapability("SupportsShardCount")]
public abstract class ShardCountCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const string Watchtower = ParkingWatchtowerProjection.ProjectionName;
    private const string Balance = RebuildByIdentityBalanceProjection.ProjectionName;
    private const string Quest = RebuildByIdentityQuestProjection.ProjectionName;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private static Action<ComplianceStoreConfig> guidStreams(int shardCount) => config =>
    {
        config.SchemaName = $"compliance_shards_guid_{shardCount}";

        config.AddEventType<ParkStarted>();
        config.AddEventType<ParkTicked>();
        config.AddEventType<ParkPoisoned>();
        config.AddEventType<ParkSideEffectRecorded>();
        config.AddEventType<CounterTicked>();

        // A single-stream projection, and a multi-stream one that groups by stream
        var towers = new ParkingWatchtowerProjection();
        towers.Options.ShardCount = shardCount;
        config.AddProjection(towers, ProjectionLifecycle.Async);

        var balances = new RebuildByIdentityBalanceProjection();
        balances.Options.ShardCount = shardCount;
        config.AddProjection(balances, ProjectionLifecycle.Async);
    };

    private static Action<ComplianceStoreConfig> stringStreams(int shardCount) => config =>
    {
        config.SchemaName = $"compliance_shards_string_{shardCount}";
        config.StreamIdentity = StreamIdentity.AsString;

        config.AddEventType<StringQuestStarted>();
        config.AddEventType<StringMonsterSlain>();

        var quests = new RebuildByIdentityQuestProjection();
        quests.Options.ShardCount = shardCount;
        config.AddProjection(quests, ProjectionLifecycle.Async);
    };

    // The same delegate every time, see EventStoreComplianceSuite.Configuration
    private static readonly Dictionary<int, Action<ComplianceStoreConfig>> _guidStreams =
        new[] { 1, 2, 4, 16 }.ToDictionary(x => x, guidStreams);

    private static readonly Dictionary<int, Action<ComplianceStoreConfig>> _stringStreams =
        new[] { 2, 4, 16 }.ToDictionary(x => x, stringStreams);

    // A store without support refuses the configuration, before a fact could be skipped
    protected override Action<ComplianceStoreConfig> Configuration
        => _guidStreams[theFixture.SupportsShardCount ? 4 : 1];

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsShardCount,
            "This event store does not run a projection as several shards (marten#6005)");
        useErrorAction(ProjectionErrorAction.Pause);
    }

    private void useErrorAction(ProjectionErrorAction action)
    {
        Store.ContinuousErrors.ApplyErrors = action;
        Store.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
    }

    private async Task useAsync(Action<ComplianceStoreConfig> configuration)
    {
        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
        useErrorAction(ProjectionErrorAction.Pause);
    }

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).First();

    private ShardName[] shardsOf(string projectionName)
        => EventStore.RegisteredShardNames().Where(x => x.Name == projectionName).ToArray();

    private ShardName shardOf(string projectionName, Guid stream)
        => shardsOf(projectionName).Single(x =>
            SliceRange.TryParse(x.ShardKey, out var range) && range.Contains(StreamSlices.For(stream)));

    // Streams of one range, and streams of the other ranges
    private Guid aStreamIdIn(ShardName shard)
    {
        SliceRange.TryParse(shard.ShardKey, out var range).ShouldBeTrue();
        while (true)
        {
            var id = Guid.NewGuid();
            if (range.Contains(StreamSlices.For(id))) return id;
        }
    }

    private async Task appendAsync(Guid id, params object[] events)
    {
        await using var session = OpenSession();
        EventsFor(session).Append(id, events);
        await SaveChangesAsync(session);
    }

    private async Task<Guid[]> streamsAsync(int count)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        for (var i = 0; i < count; i++)
        {
            await appendAsync(ids[i], new ParkStarted(), new ParkTicked(), new CounterTicked());
            if (i % 3 == 0) await appendAsync(ids[i], new ParkTicked(), new ParkTicked());
        }

        return ids;
    }

    private async Task<IReadOnlyList<long>> sequencesAsync(Guid id)
    {
        await using var session = OpenSession();
        return (await EventsFor(session).FetchStreamAsync(id, token: Cancellation))
            .Where(x => x.Data is ParkTicked or ParkPoisoned)
            .Select(x => x.Sequence)
            .ToList();
    }

    private async Task<T?> loadAsync<T>(object id) where T : class
    {
        await using var session = OpenSession();
        return await LoadDocumentAsync<T>(session, id);
    }

    private async Task everyEventWasAppliedOnceAsync(IEnumerable<Guid> ids)
    {
        foreach (var id in ids)
        {
            var tower = await loadAsync<ComplianceWatchtower>(id);
            tower.ShouldNotBeNull($"stream {id}, slice {StreamSlices.For(id)}, has no document");
            tower.TickSequences.ShouldBe(await sequencesAsync(id), $"stream {id}: lost or doubled events");
        }
    }

    private async Task<IReadOnlyList<long>> sideEffectsAsync(Guid id)
    {
        await using var session = OpenSession();
        return (await EventsFor(session)
                .FetchStreamAsync(ParkingWatchtowerProjection.AuditStreamFor(id), token: Cancellation))
            .Select(x => ((ParkSideEffectRecorded)x.Data).Sequence)
            .ToList();
    }

    #region the shards of a projection

    [Fact]
    public void the_shards_are_ranges_of_the_slices()
    {
        SkipUnlessSupported();

        shardsOf(Watchtower).Select(x => x.Identity).ShouldBe([
            $"{Watchtower}:0000-0255", $"{Watchtower}:0256-0511", $"{Watchtower}:0512-0767", $"{Watchtower}:0768-1023"
        ]);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(16)]
    public async Task every_event_is_applied_by_exactly_one_shard(int shardCount)
    {
        SkipUnlessSupported();
        await useAsync(_guidStreams[shardCount]);

        // Some streams before the daemon starts, some while it runs
        var ids = (await streamsAsync(40)).ToList();
        await StartDaemonAsync();
        ids.AddRange(await streamsAsync(20));
        foreach (var id in ids.Take(15)) await appendAsync(id, new ParkTicked());
        await WaitForNonStaleProjectionDataAsync(_timeout);

        await everyEventWasAppliedOnceAsync(ids);
        foreach (var id in ids)
        {
            (await loadAsync<ComplianceBalance>(id)).ShouldNotBeNull().Amount.ShouldBe(1);
            (await sideEffectsAsync(id)).ShouldBe(await sequencesAsync(id), ignoreOrder: true);
        }

        // More than one shard had something to do
        ids.Select(x => shardOf(Watchtower, x).ShardKey).Distinct().Count().ShouldBeGreaterThan(1);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(16)]
    public async Task every_event_is_applied_by_exactly_one_shard_over_string_streams(int shardCount)
    {
        SkipUnlessSupported();
        await useAsync(_stringStreams[shardCount]);

        // Characters of one, two, three and four bytes, a quote and a backslash: the store hashes the same bytes
        var keys = Enumerable.Range(0, 30).Select(i => $"quest-{i}")
            .Concat(["Ærøskøbing", "東京/1", "👩‍🚀", "O'Brien", "back\\slash", "CASE", "case", " space "])
            .Select(x => $"{x}|{Guid.NewGuid():N}")
            .ToArray();

        foreach (var key in keys)
        {
            await using var session = OpenSession();
            EventsFor(session).StartStream<StringQuestParty>(key, new StringQuestStarted(key), new StringMonsterSlain("Orc"));
            await SaveChangesAsync(session);
        }

        await StartDaemonAsync();
        foreach (var key in keys)
        {
            await using var session = OpenSession();
            EventsFor(session).Append(key, new StringMonsterSlain("Troll"));
            await SaveChangesAsync(session);
        }

        await WaitForNonStaleProjectionDataAsync(_timeout);

        foreach (var key in keys)
        {
            var party = await loadAsync<StringQuestParty>(key);
            party.ShouldNotBeNull($"stream '{key}', slice {StreamSlices.For(key)}, has no document");
            party.MonstersSlain.ShouldBe(["Orc", "Troll"], $"stream '{key}': lost or doubled events");
        }
    }

    [Fact]
    public async Task every_shard_has_its_own_progress_also_one_without_events()
    {
        SkipUnlessSupported();

        // All of the events are the first shard's
        var first = shardsOf(Watchtower)[0];
        var ids = Enumerable.Range(0, 5).Select(_ => aStreamIdIn(first)).ToArray();
        foreach (var id in ids) await appendAsync(id, new ParkStarted(), new ParkTicked());

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await everyEventWasAppliedOnceAsync(ids);

        var database = await theDatabaseAsync();
        var highest = await database.FetchHighestEventSequenceNumber(Cancellation);
        highest.ShouldBeGreaterThan(0);

        foreach (var shard in shardsOf(Watchtower))
        {
            (await database.ProjectionProgressFor(shard, Cancellation)).ShouldBeGreaterThanOrEqualTo(highest);
        }

        // The projection's name without a range stands for all of them, and nothing else is reported for it
        var lag = await Store.FetchProjectionLagAsync(database, new ShardName(Watchtower), Cancellation);
        lag.Select(x => x.Shard.Identity).OrderBy(x => x, StringComparer.Ordinal)
            .ShouldBe(shardsOf(Watchtower).Select(x => x.Identity));
        (await database.AllProjectionProgress(Cancellation)).Select(x => x.ShardName)
            .ShouldNotContain(new ShardName(Watchtower).Identity);
    }

    [Fact]
    public async Task a_paused_shard_does_not_hold_up_the_others()
    {
        SkipUnlessSupported();

        var shards = shardsOf(Watchtower);
        var failing = aStreamIdIn(shards[1]);
        ParkingPoison.On(failing);
        try
        {
            await appendAsync(failing, new ParkStarted(), new ParkTicked(), new ParkPoisoned());
            var others = new[] { aStreamIdIn(shards[0]), aStreamIdIn(shards[2]), aStreamIdIn(shards[3]) };
            foreach (var id in others) await appendAsync(id, new ParkStarted(), new ParkTicked());

            var daemon = await StartDaemonAsync();
            await daemon.WaitForShardToBeRunning(shards[0].Identity, _timeout);
            foreach (var id in others) await appendAsync(id, new ParkTicked());

            var database = await theDatabaseAsync();
            var highest = await database.FetchHighestEventSequenceNumber(Cancellation);
            foreach (var shard in new[] { shards[0], shards[2], shards[3] })
            {
                await eventuallyAsync(async () =>
                    await database.ProjectionProgressFor(shard, Cancellation) >= highest);
            }

            await everyEventWasAppliedOnceAsync(others);
            (await database.ProjectionProgressFor(shards[1], Cancellation)).ShouldBeLessThan(highest);
        }
        finally
        {
            ParkingPoison.Off(failing);
        }
    }

    private async Task eventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTimeOffset.UtcNow.Add(_timeout);
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException("The condition was not met in time");
            await Task.Delay(50, Cancellation);
        }
    }

    #endregion

    #region rebuilds

    [Fact]
    public async Task a_rebuild_replays_every_shard_and_they_carry_on_from_there()
    {
        SkipUnlessSupported();

        var ids = await streamsAsync(30);
        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        var sideEffects = await sideEffectsAsync(ids[0]);

        foreach (var id in ids.Take(10))
        {
            await using var session = OpenSession();
            StoreDocument(session, new ComplianceWatchtower { Id = id, TickSequences = [-1] });
            await SaveChangesAsync(session);
        }

        await daemon.RebuildProjectionAsync(Watchtower, _timeout, Cancellation);

        await everyEventWasAppliedOnceAsync(ids);
        (await sideEffectsAsync(ids[0])).ShouldBe(sideEffects);

        foreach (var shard in shardsOf(Watchtower)) await daemon.StartAgentAsync(shard, Cancellation);
        foreach (var id in ids) await appendAsync(id, new ParkTicked());
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await everyEventWasAppliedOnceAsync(ids);
    }

    [Fact]
    public async Task a_rebuild_by_identity_falls_back_to_by_sequence_and_says_why()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(EventStore.SupportsRebuildByIdentity, "This event store does not rebuild by identity");

        // RebuildByIdentityBalanceProjection asks for it
        var ids = await streamsAsync(10);
        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        await daemon.RebuildProjectionAsync(Balance, _timeout, Cancellation);

        foreach (var id in ids) (await loadAsync<ComplianceBalance>(id)).ShouldNotBeNull().Amount.ShouldBe(1);
        var database = await theDatabaseAsync();
        foreach (var shard in shardsOf(Balance))
        {
            (await database.ReadRebuildByIdentityStatusAsync(shard, Cancellation)).ShouldBeNull();
        }

        var options = Store.AllShards().First(x => x.Name.Name == Balance).Options;
        var decision = RebuildStrategyDecision.For(options, Store.AllShards().First(x => x.Name.Name == Balance).Filters,
            EventStore);
        decision.FellBack.ShouldBeTrue();
        decision.Reason.ShouldContain("ShardCount = 4");
    }

    [Fact]
    public async Task one_identity_is_rebuilt_by_the_shard_that_has_its_stream()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(Store.SupportsIdentityRebuild, "This event store does not rebuild one identity");

        var ids = shardsOf(Watchtower).Select(aStreamIdIn).ToArray();
        foreach (var id in ids) await appendAsync(id, new ParkStarted(), new ParkTicked(), new ParkTicked());
        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        foreach (var id in ids)
        {
            await using (var session = OpenSession())
            {
                StoreDocument(session, new ComplianceWatchtower { Id = id, TickSequences = [-1] });
                await SaveChangesAsync(session);
            }

            await daemon.RebuildIdentityAsync(Watchtower, null, id, Cancellation);
        }

        await everyEventWasAppliedOnceAsync(ids);

        // Not by another one, where the identity could change under it
        await daemon.StopAgentAsync(shardOf(Watchtower, ids[2]).Identity);
        var refusal = await Should.ThrowAsync<IdentityRebuildRefusedException>(() =>
            daemon.RebuildIdentityAsync(Watchtower, null, ids[2], Cancellation));
        refusal.Reason.ShouldBe(IdentityRebuildRefusal.ShardNotRunningHere);
        await daemon.RebuildIdentityAsync(Watchtower, null, ids[1], Cancellation);
    }

    #endregion

    #region a changed shard count

    private async Task theOtherLayoutHasProgressAsync(string shardIdentity)
        => await Store.RewindAgentProgressAsync(await theDatabaseAsync(), shardIdentity, Cancellation, 1);

    [Theory]
    [InlineData("All")]
    [InlineData("0000-0511")]
    [InlineData("0064-0127")]
    public async Task shards_do_not_start_beside_the_progress_of_another_shard_count(string otherShardKey)
    {
        SkipUnlessSupported();

        var ids = await streamsAsync(5);
        await theOtherLayoutHasProgressAsync($"{Watchtower}:{otherShardKey}");

        // Every shard of this projection is refused, and the other projection runs
        var daemon = await StartDaemonAsync();
        daemon.CurrentAgents().Select(x => x.Name.Name).Distinct().ShouldBe([Balance]);

        foreach (var shard in shardsOf(Watchtower))
        {
            var failure = await Should.ThrowAsync<ShardStartException>(() => daemon.StartAgentAsync(shard, Cancellation));
            failure.Reason.ShouldBe(ShardStartFailureReason.ShardCountChanged);
            failure.IsTransient.ShouldBeFalse();
            failure.Message.ShouldContain("ShardCount = 4");
            failure.Message.ShouldContain("rebuild it");
            var refusal = failure.InnerException.ShouldBeOfType<ShardCountChangedException>();
            refusal.Shard.ShouldBe(shard);
            refusal.Other.Identity.ShouldBe($"{Watchtower}:{otherShardKey}");
        }

        foreach (var id in ids) (await loadAsync<ComplianceWatchtower>(id)).ShouldBeNull();

        // A rebuild takes the other layout away
        await daemon.RebuildProjectionAsync(Watchtower, _timeout, Cancellation);
        await everyEventWasAppliedOnceAsync(ids);

        foreach (var shard in shardsOf(Watchtower)) await daemon.StartAgentAsync(shard, Cancellation);
        foreach (var id in ids) await appendAsync(id, new ParkTicked());
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await everyEventWasAppliedOnceAsync(ids);
    }

    [Fact]
    public async Task the_progress_of_another_version_does_not_matter()
    {
        SkipUnlessSupported();

        var ids = await streamsAsync(5);
        await theOtherLayoutHasProgressAsync($"{Watchtower}:V2:All");

        await StartDaemonAsync();
        await eventuallyAsync(async () =>
        {
            var documents = 0;
            foreach (var id in ids)
            {
                if (await loadAsync<ComplianceWatchtower>(id) != null) documents++;
            }

            return documents == ids.Length;
        });
    }

    /// <summary>
    /// Another node rebuilds the projection, or was rebuilding it when it went away. The shards of this node would run
    /// beside the ones that replay, with side effects.
    /// </summary>
    [Fact]
    public async Task shards_do_not_start_while_another_node_rebuilds_the_projection()
    {
        SkipUnlessSupported();

        var ids = await streamsAsync(5);
        await Store.RewindAgentProgressAsync(await theDatabaseAsync(), $"{Watchtower}:All", Cancellation,
            ShardLayout.RebuildFence);

        var daemon = await StartDaemonAsync();
        daemon.CurrentAgents().Select(x => x.Name.Name).Distinct().ShouldBe([Balance]);
        foreach (var start in new[]
                 {
                     () => daemon.StartAgentAsync(shardsOf(Watchtower)[2], Cancellation),
                     () => (Task)daemon.StartAgentAsync(shardsOf(Watchtower)[2].Identity, Cancellation)
                 })
        {
            var failure = await Should.ThrowAsync<ShardStartException>(start);
            failure.Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);
            failure.Message.ShouldContain("A rebuild of this projection was started and has not finished");
        }

        // One that finishes lets them go
        await daemon.RebuildProjectionAsync(Watchtower, _timeout, Cancellation);
        foreach (var shard in shardsOf(Watchtower)) await daemon.StartAgentAsync(shard, Cancellation);
        await everyEventWasAppliedOnceAsync(ids);
    }

    [Fact]
    public async Task a_catch_up_refuses_a_changed_shard_count_too()
    {
        SkipUnlessSupported();

        await streamsAsync(2);
        await theOtherLayoutHasProgressAsync($"{Watchtower}:All");
        var daemon = await StartDaemonAsync();

        (await Should.ThrowAsync<ShardStartException>(() => daemon.CatchUpAsync(Cancellation)))
            .Reason.ShouldBe(ShardStartFailureReason.ShardCountChanged);
    }

    #endregion

    #region parked identities

    [Fact]
    public async Task an_identity_parks_in_its_own_shard_and_is_replayed_there()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsParkedIdentities, "This event store does not park identities");
        useErrorAction(ProjectionErrorAction.Park);

        // One in every shard, so asking any one shard would miss three of them
        var ids = shardsOf(Watchtower).Select(aStreamIdIn).ToArray();
        foreach (var id in ids) ParkingPoison.On(id);
        try
        {
            foreach (var id in ids) await appendAsync(id, new ParkStarted(), new ParkTicked(), new ParkPoisoned());

            var daemon = await StartDaemonAsync();
            await WaitForTheDaemonToCatchUpAsync(daemon, _timeout);

            var parked = await daemon.FetchParkedIdentitiesAsync(Watchtower, null, Cancellation);
            parked.Select(x => (Identity: x.IdentityText, x.ShardKey)).OrderBy(x => x.ShardKey, StringComparer.Ordinal)
                .ShouldBe(ids.Select(x => (x.ToString("D"), shardOf(Watchtower, x).ShardKey)));
            foreach (var id in ids) daemon.IsIdentityParked(Watchtower, null, id).ShouldBeTrue();

            // Held, not lost
            foreach (var id in ids) await appendAsync(id, new ParkTicked());
            foreach (var id in ids) ParkingPoison.Off(id);

            (await daemon.ReplayParkedIdentityAsync(Watchtower, null, ids[3], Cancellation))
                .Outcome.ShouldBe(ParkedReplayOutcome.Replayed);

            // The oldest of the projection, and not one of every shard
            (await daemon.ReplayParkedIdentitiesAsync(Watchtower, null, ParkedSelection.OldestFirst(1), Cancellation))
                .Count.ShouldBe(1);
            (await daemon.ReplayParkedIdentitiesAsync(Watchtower, null, ParkedSelection.All, Cancellation))
                .Count.ShouldBe(2);

            await WaitForTheDaemonToCatchUpAsync(daemon, _timeout);
            await everyEventWasAppliedOnceAsync(ids);
            (await daemon.FetchParkedIdentitiesAsync(Watchtower, null, Cancellation)).ShouldBeEmpty();
        }
        finally
        {
            foreach (var id in ids) ParkingPoison.Off(id);
        }
    }

    #endregion
}
