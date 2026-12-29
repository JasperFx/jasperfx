using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Rebuild by identity fixtures

/// <summary>
/// A single-stream projection for <see cref="RebuildByIdentityCompliance{TFixture,TOperations,TQuerySession}" />, over
/// the events and the document of <see cref="IdentityRebuildCounterProjection" />.
/// </summary>
/// <remarks>
/// Like that one it reuses an alias every consumer already declares, and keeps what the facts read in static state
/// keyed by stream.
/// </remarks>
public partial class RebuildByIdentityCounterProjection: ComplianceWatchtowerProjectionBase
{
    public const string ProjectionName = "RebuildByIdentityCounter";

    /// <summary>Streams whose <see cref="CounterPoisoned" /> event throws when applied.</summary>
    public static readonly ConcurrentDictionary<Guid, bool> Poisoned = new();

    /// <summary>The sequences <c>RaiseSideEffects</c> saw for each stream.</summary>
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<long>> SideEffects = new();

    /// <summary>Every (stream, sequence) that was applied, in order.</summary>
    public static readonly ConcurrentQueue<(Guid Stream, long Sequence)> Applied = new();

    public RebuildByIdentityCounterProjection()
    {
        Name = ProjectionName;
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;

        // Small, so a handful of streams already takes several pages
        Options.RebuildByIdentityPageSize = 2;
    }

    public void Apply(IEvent<CounterTicked> @event, ComplianceWatchtower tower) => count(@event, tower);

    public void Apply(IEvent<CounterPoisoned> @event, ComplianceWatchtower tower)
    {
        if (Poisoned.ContainsKey(@event.StreamId))
        {
            throw new InvalidOperationException($"Stream {@event.StreamId} is poisoned");
        }

        count(@event, tower);
    }

    public bool ShouldDelete(CounterClosed _) => true;

    private static void count(IEvent @event, ComplianceWatchtower tower)
    {
        Applied.Enqueue((@event.StreamId, @event.Sequence));
        tower.Ticks++;
        tower.TickSequences.Add(@event.Sequence);
    }

    public override ValueTask RaiseSideEffects(ComplianceOperations operations,
        IEventSlice<ComplianceWatchtower> slice)
    {
        foreach (var @event in slice.Events())
        {
            SideEffects.GetOrAdd(@event.StreamId, _ => new()).Enqueue(@event.Sequence);
        }

        return new ValueTask();
    }
}

/// <summary>
/// A second projection over the same streams, with another document and another way of saying that an identity is a
/// stream: <c>IdentityFromStream</c> on a multi-stream projection.
/// </summary>
public partial class RebuildByIdentityBalanceProjection : ComplianceBalanceProjectionBase
{
    public const string ProjectionName = "RebuildByIdentityBalance";

    /// <summary>Streams whose events throw when applied.</summary>
    public static readonly ConcurrentDictionary<Guid, bool> Poisoned = new();

    public RebuildByIdentityBalanceProjection()
    {
        Name = ProjectionName;
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        Options.RebuildByIdentityPageSize = 2;
        IdentityFromStream<CounterTicked>();
    }

    public void Apply(IEvent<CounterTicked> e, ComplianceBalance balance)
    {
        if (Poisoned.ContainsKey(e.StreamId))
        {
            throw new InvalidOperationException($"Stream {e.StreamId} is poisoned");
        }

        balance.Amount++;
    }
}

/// <summary>A single-stream projection over string-keyed streams, for a store with <c>StreamIdentity.AsString</c>.</summary>
public partial class RebuildByIdentityQuestProjection : ComplianceStringPartyProjectionBase
{
    public const string ProjectionName = "RebuildByIdentityQuest";

    /// <summary>Stream keys whose <see cref="StringMonsterSlain" /> events throw when applied.</summary>
    public static readonly ConcurrentDictionary<string, bool> Poisoned = new();

    public RebuildByIdentityQuestProjection()
    {
        Name = ProjectionName;
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        Options.RebuildByIdentityPageSize = 2;
    }

    public static StringQuestParty Create(IEvent<StringQuestStarted> @event)
        => new() { Id = @event.StreamKey!, Name = @event.Data.Name };

    public void Apply(IEvent<StringMonsterSlain> @event, StringQuestParty party)
    {
        if (Poisoned.ContainsKey(@event.StreamKey!))
        {
            throw new InvalidOperationException($"Stream {@event.StreamKey} is poisoned");
        }

        party.MonstersSlain.Add(@event.Data.Name);
    }
}

#endregion

/// <summary>
/// Rebuilding a projection one identity at a time (<see cref="RebuildStrategy.ByIdentity" />, jasperfx#1321): the
/// stored plan and queue behind <see cref="IRebuildByIdentitySource" />, and what the daemon does with them.
/// </summary>
/// <remarks>
/// <para>
/// A store enrolls by overriding <c>SupportsRebuildByIdentity</c> on its fixture. The facts interrupt a rebuild with an
/// event that fails to apply, which stops it at a known identity on any store; what a store has to survive is the same
/// after a crash, because everything the next run reads was committed.
/// </para>
/// <para>
/// Not covered: a database per tenant, where every database has its own plan and queue as it has its own events.
/// </para>
/// </remarks>
[RequiresCapability("SupportsRebuildByIdentity")]
public abstract class RebuildByIdentityCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const string Counter = RebuildByIdentityCounterProjection.ProjectionName;
    private const string Balance = RebuildByIdentityBalanceProjection.ProjectionName;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private static void configureCore(ComplianceStoreConfig config)
    {
        config.SchemaName = "compliance_rebuild_by_identity";

        config.AddEventType<CounterTicked>();
        config.AddEventType<CounterPoisoned>();
        config.AddEventType<CounterClosed>();
        config.AddEventType<CounterNoted>();

        config.AddProjection(new RebuildByIdentityCounterProjection(), ProjectionLifecycle.Async);
        config.AddProjection(new RebuildByIdentityBalanceProjection(), ProjectionLifecycle.Async);
    }

    private static readonly Action<ComplianceStoreConfig> _configuration = configureCore;

    private static readonly Action<ComplianceStoreConfig> _conjoinedConfiguration = config =>
    {
        configureCore(config);
        config.SchemaName = "compliance_rebuild_by_identity_conjoined";
        config.ConjoinedEventTenancy = true;
    };

    private static readonly Action<ComplianceStoreConfig> _partitionedConfiguration = config =>
    {
        configureCore(config);
        config.SchemaName = "compliance_rebuild_by_identity_partitioned";
        config.ConjoinedEventTenancy = true;
        config.TenantPartitionedEvents = true;
    };

    // The balances keep their documents over a rebuild, which then writes over what is there
    private static readonly Action<ComplianceStoreConfig> _keptDocumentsConfiguration = config =>
    {
        config.SchemaName = "compliance_rebuild_by_identity_kept";

        config.AddEventType<CounterTicked>();
        config.AddEventType<CounterPoisoned>();
        config.AddEventType<CounterClosed>();
        config.AddEventType<CounterNoted>();

        var balances = new RebuildByIdentityBalanceProjection();
        balances.Options.TeardownDataOnRebuild = false;
        config.AddProjection(balances, ProjectionLifecycle.Async);
    };

    private static readonly Action<ComplianceStoreConfig> _stringConfiguration = config =>
    {
        config.SchemaName = "compliance_rebuild_by_identity_string";
        config.StreamIdentity = StreamIdentity.AsString;

        config.AddEventType<StringQuestStarted>();
        config.AddEventType<StringMonsterSlain>();

        config.AddProjection(new RebuildByIdentityQuestProjection(), ProjectionLifecycle.Async);
    };

    // A grouping that can't be turned around, so there is no way to list its identities
    private static readonly Action<ComplianceStoreConfig> _departmentConfiguration = config =>
    {
        config.SchemaName = "compliance_rebuild_by_identity_fallback";
        config.AddEventType<EmployeeHired>();
        config.AddEventType<EmployeeDeparted>();
        config.AddEventType<DepartmentsAudited>();
        config.AddEventType<TeamOnboarded>();

        var projection = new ComplianceDepartmentProjection();
        projection.Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        config.AddProjection(projection, ProjectionLifecycle.Async);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsRebuildByIdentity,
            "This event store does not implement rebuilding a projection by identity (jasperfx#1321)");
        EventStore.SupportsRebuildByIdentity.ShouldBeTrue();

        // Whatever the store's own defaults are, a fact that wants parking or skipping asks for it
        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Pause;
        Store.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
    }

    private async Task reconfigureAsync(Action<ComplianceStoreConfig> configuration)
    {
        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Pause;
        Store.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
    }

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).First();

    private ShardName shardFor(string projectionName)
        => EventStore.RegisteredShardNames().Single(x => x.Name == projectionName);

    private async Task<RebuildByIdentityStatus?> statusAsync(string projectionName, string? tenantId = null)
        => await (await theDatabaseAsync())
            .ReadRebuildByIdentityStatusAsync(shardFor(projectionName).ForTenant(tenantId), Cancellation);

    private async Task<long> progressAsync(string projectionName, string? tenantId = null)
        => await (await theDatabaseAsync())
            .ProjectionProgressFor(shardFor(projectionName).ForTenant(tenantId), Cancellation);

    private async Task<Guid> aStreamAsync(params object[] events)
    {
        var id = Guid.NewGuid();
        await using var session = OpenSession();
        EventsFor(session).StartStream<ComplianceWatchtower>(id, events);
        await SaveChangesAsync(session);
        return id;
    }

    private async Task<IReadOnlyList<Guid>> streamsAsync(int count)
    {
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++) ids.Add(await aStreamAsync(ticks(i % 3 + 1)));
        return ids;
    }

    private async Task appendAsync(Guid id, params object[] events)
    {
        await using var session = OpenSession();
        EventsFor(session).Append(id, events);
        await SaveChangesAsync(session);
    }

    private static object[] ticks(int count)
        => Enumerable.Range(0, count).Select(_ => (object)new CounterTicked()).ToArray();

    private async Task<T?> loadAsync<T>(Guid id) where T : class
    {
        await using var session = OpenSession();
        return await LoadDocumentAsync<T>(session, id);
    }

    private async Task corruptAsync(Guid id)
    {
        await using var session = OpenSession();
        StoreDocument(session, new ComplianceWatchtower { Id = id, Ticks = 999, TickSequences = [-1] });
        await SaveChangesAsync(session);
    }

    private async Task<IReadOnlyList<long>> sequencesAsync(Guid id)
    {
        await using var session = OpenSession();
        return (await EventsFor(session).FetchStreamAsync(id, token: Cancellation))
            .Where(x => x.Data is CounterTicked or CounterPoisoned)
            .Select(x => x.Sequence)
            .ToList();
    }

    // Every handled event exactly once, in order. A document that "looks right" would not show a doubled one.
    private async Task theDocumentHoldsAsync(Guid id, IReadOnlyList<long> sequences)
    {
        var document = await loadAsync<ComplianceWatchtower>(id);
        document.ShouldNotBeNull($"stream {id} has no document");
        document.TickSequences.ShouldBe(sequences, $"stream {id}: lost or doubled events");
        document.Ticks.ShouldBe(sequences.Count);
    }

    private async Task theDocumentsMatchTheirStreamsAsync(IEnumerable<Guid> ids)
    {
        foreach (var id in ids) await theDocumentHoldsAsync(id, await sequencesAsync(id));
    }

    private async Task<IProjectionDaemon> aCaughtUpDaemonAsync()
    {
        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        return daemon;
    }

    private static List<Guid> streamsApplied()
        => RebuildByIdentityCounterProjection.Applied.Select(x => x.Stream).Distinct().ToList();

    /// <summary>
    /// A rebuild that stopped halfway. Queue order is newest first, so with pages of two and the third of five streams
    /// failing, exactly the two newest are done.
    /// </summary>
    private async Task<InterruptedRebuild> anInterruptedRebuildAsync()
    {
        var oldest = await aStreamAsync(ticks(2));
        var older = await aStreamAsync(ticks(1));
        var failing = await aStreamAsync(new CounterTicked(), new CounterPoisoned(), new CounterTicked());
        var newer = await aStreamAsync(ticks(3));
        var newest = await aStreamAsync(ticks(1));

        var daemon = await aCaughtUpDaemonAsync();
        var ceiling = await progressAsync(Counter);

        RebuildByIdentityCounterProjection.Poisoned[failing] = true;
        await Should.ThrowAsync<Exception>(() => daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation));
        RebuildByIdentityCounterProjection.Poisoned.TryRemove(failing, out _);

        var status = (await statusAsync(Counter)).ShouldNotBeNull();
        status.State.ShouldBe(RebuildByIdentityState.Rebuilding);

        return new InterruptedRebuild(daemon, ceiling, status, [newest, newer], [failing, older, oldest]);
    }

    private sealed record InterruptedRebuild(
        IProjectionDaemon Daemon,
        long Ceiling,
        RebuildByIdentityStatus Status,
        Guid[] Done,
        Guid[] Pending)
    {
        public IEnumerable<Guid> All => Done.Concat(Pending);
    }

    #region a rebuild that finishes

    [Fact]
    public async Task every_document_is_rebuilt_and_the_shard_carries_on_from_the_ceiling()
    {
        SkipUnlessSupported();

        var ids = await streamsAsync(5);
        var daemon = await aCaughtUpDaemonAsync();
        foreach (var id in ids) await corruptAsync(id);
        var ceiling = await progressAsync(Counter);

        await daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation);

        await theDocumentsMatchTheirStreamsAsync(ids);
        (await progressAsync(Counter)).ShouldBe(ceiling);

        var status = (await statusAsync(Counter)).ShouldNotBeNull();
        status.State.ShouldBe(RebuildByIdentityState.Completed);
        status.IsUnfinished.ShouldBeFalse();
        status.Shard.Identity.ShouldBe(shardFor(Counter).Identity);
        status.Ceiling.ShouldBe(ceiling);
        status.Total.ShouldBe(5);
        status.Completed.ShouldBe(5);
        status.Failed.ShouldBe(0);
        status.LastPageAt.ShouldNotBeNull();

        // A store that doesn't count the events answers null
        (status.EventsApplied ?? 9).ShouldBe(9);

        // A completed plan doesn't hold the shard back
        await daemon.StartAgentAsync(shardFor(Counter), Cancellation);
        await appendAsync(ids[0], ticks(2));
        ids = [.. ids, await aStreamAsync(ticks(1))];
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await theDocumentsMatchTheirStreamsAsync(ids);
    }

    [Fact]
    public async Task the_most_recently_changed_identity_comes_first()
    {
        SkipUnlessSupported();

        var ids = await streamsAsync(6);

        // The oldest stream becomes the most recently changed one. An event the projection doesn't read is no change.
        await appendAsync(ids[0], new CounterTicked());
        await appendAsync(ids[1], new CounterNoted("not read by the projection"));

        var daemon = await aCaughtUpDaemonAsync();
        RebuildByIdentityCounterProjection.Applied.Clear();
        await daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation);

        // The identities of one page may be folded at the same time, so the order is by page
        var order = streamsApplied();
        order.Take(2).ShouldBe([ids[0], ids[5]], ignoreOrder: true);
        order.Skip(2).Take(2).ShouldBe([ids[4], ids[3]], ignoreOrder: true);
        order.Skip(4).ShouldBe([ids[2], ids[1]], ignoreOrder: true);
    }

    [Fact]
    public async Task no_side_effects_until_the_shard_runs_again()
    {
        SkipUnlessSupported();

        var id = await aStreamAsync(ticks(3));
        var daemon = await aCaughtUpDaemonAsync();

        // They do fire in normal running, or the assertion below would pass vacuously
        RebuildByIdentityCounterProjection.SideEffects[id].Count.ShouldBe(3);

        await daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation);
        RebuildByIdentityCounterProjection.SideEffects[id].Count.ShouldBe(3);

        await daemon.StartAgentAsync(shardFor(Counter), Cancellation);
        await appendAsync(id, new CounterTicked());
        await WaitForNonStaleProjectionDataAsync(_timeout);
        RebuildByIdentityCounterProjection.SideEffects[id].ShouldBe(await sequencesAsync(id));
    }

    [Fact]
    public async Task several_projections_over_one_stream_each_find_it()
    {
        SkipUnlessSupported();

        // A stream has at most one aggregate type, and most have another projection's, or none
        var ids = new List<Guid>(await streamsAsync(3)) { Guid.NewGuid() };
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(ids[3], ticks(2));
            await SaveChangesAsync(session);
        }

        // Nothing of it is read by the balances
        var other = await aStreamAsync(new CounterPoisoned());

        var daemon = await aCaughtUpDaemonAsync();
        foreach (var id in ids) await corruptAsync(id);

        await daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation);
        await daemon.RebuildProjectionAsync(Balance, _timeout, Cancellation);

        await theDocumentsMatchTheirStreamsAsync([.. ids, other]);
        foreach (var id in ids)
        {
            (await loadAsync<ComplianceBalance>(id)).ShouldNotBeNull().Amount
                .ShouldBe((await sequencesAsync(id)).Count);
        }

        (await loadAsync<ComplianceBalance>(other)).ShouldBeNull();
        (await statusAsync(Counter)).ShouldNotBeNull().Total.ShouldBe(5);
        (await statusAsync(Balance)).ShouldNotBeNull().Total.ShouldBe(4);
    }

    [Fact]
    public async Task an_identity_that_ends_deleted_has_no_document()
    {
        SkipUnlessSupported();

        var closed = await aStreamAsync(new CounterTicked(), new CounterClosed());
        var open = await aStreamAsync(ticks(1));
        var daemon = await aCaughtUpDaemonAsync();
        await corruptAsync(closed);

        await daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation);

        (await loadAsync<ComplianceWatchtower>(closed)).ShouldBeNull();
        await theDocumentsMatchTheirStreamsAsync([open]);
        (await statusAsync(Counter)).ShouldNotBeNull().Completed.ShouldBe(2);
    }

    [Fact]
    public async Task a_projection_with_nothing_to_rebuild_goes_straight_to_the_ceiling()
    {
        SkipUnlessSupported();

        await aStreamAsync(new CounterNoted("nobody reads this"));
        var daemon = await aCaughtUpDaemonAsync();
        var ceiling = await progressAsync(Counter);
        ceiling.ShouldBeGreaterThan(0);

        await daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation);

        (await progressAsync(Counter)).ShouldBe(ceiling);
        var status = (await statusAsync(Counter)).ShouldNotBeNull();
        status.State.ShouldBe(RebuildByIdentityState.Completed);
        status.Total.ShouldBe(0);
    }

    [Fact]
    public async Task an_archived_stream_is_not_queued()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsArchivingStreams, "This event store can't archive a stream");

        var kept = await aStreamAsync(ticks(2));
        var archived = await aStreamAsync(ticks(2));
        var daemon = await aCaughtUpDaemonAsync();

        await using (var session = OpenSession())
        {
            EventsFor(session).ArchiveStream(archived);
            await SaveChangesAsync(session);
        }

        await WaitForNonStaleProjectionDataAsync(_timeout);
        await daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation);

        await theDocumentsMatchTheirStreamsAsync([kept]);
        (await loadAsync<ComplianceWatchtower>(archived)).ShouldBeNull();
        (await statusAsync(Counter)).ShouldNotBeNull().Total.ShouldBe(1);
    }

    [Fact]
    public async Task a_projection_whose_identities_cannot_be_listed_is_rebuilt_by_sequence()
    {
        SkipUnlessSupported();
        await reconfigureAsync(_departmentConfiguration);

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new EmployeeHired("engineering", "a"),
                new EmployeeHired("engineering", "b"));
            await SaveChangesAsync(session);
        }

        var daemon = await aCaughtUpDaemonAsync();
        var shard = EventStore.RegisteredShardNames().Single();
        var ceiling = await progressAsync(shard.Name);

        await daemon.RebuildProjectionAsync(shard.Name, _timeout, Cancellation);

        (await progressAsync(shard.Name)).ShouldBe(ceiling);
        (await statusAsync(shard.Name)).ShouldBeNull();
        await using var query = OpenSession();
        (await LoadDocumentAsync<ComplianceDepartment>(query, "engineering")).ShouldNotBeNull().HeadCount.ShouldBe(2);
    }

    #endregion

    #region a rebuild that doesn't

    [Fact]
    public async Task a_failing_identity_stops_the_rebuild_and_keeps_the_queue()
    {
        SkipUnlessSupported();
        var rebuild = await anInterruptedRebuildAsync();

        rebuild.Status.Ceiling.ShouldBe(rebuild.Ceiling);
        rebuild.Status.Total.ShouldBe(5);
        rebuild.Status.Completed.ShouldBe(2);
        rebuild.Status.Failed.ShouldBe(0);
        rebuild.Status.IsUnfinished.ShouldBeTrue();

        // Finished pages stay, the failing page left nothing, and the progression has not moved
        await theDocumentsMatchTheirStreamsAsync(rebuild.Done);
        foreach (var id in rebuild.Pending) (await loadAsync<ComplianceWatchtower>(id)).ShouldBeNull();
        (await progressAsync(Counter)).ShouldBe(0);
    }

    [Fact]
    public async Task resuming_does_the_rest_and_nothing_twice()
    {
        SkipUnlessSupported();
        var rebuild = await anInterruptedRebuildAsync();

        // Another daemon, as after a restart
        await StopDaemonAsync();
        var daemon = await StartDaemonAsync();

        RebuildByIdentityCounterProjection.Applied.Clear();
        await daemon.ResumeRebuildAsync(Counter, null, _timeout, Cancellation);

        streamsApplied().ShouldBe(rebuild.Pending, ignoreOrder: true);
        await theDocumentsMatchTheirStreamsAsync(rebuild.All);

        var status = (await statusAsync(Counter)).ShouldNotBeNull();
        status.State.ShouldBe(RebuildByIdentityState.Completed);
        status.StartedAt.ShouldBe(rebuild.Status.StartedAt);
        status.Total.ShouldBe(5);
        status.Completed.ShouldBe(5);
        (await progressAsync(Counter)).ShouldBe(rebuild.Ceiling);
    }

    [Fact]
    public async Task events_after_the_ceiling_are_left_to_the_shard()
    {
        SkipUnlessSupported();
        var rebuild = await anInterruptedRebuildAsync();

        var before = new Dictionary<Guid, IReadOnlyList<long>>();
        foreach (var id in rebuild.All) before[id] = await sequencesAsync(id);

        // To an identity that is done, to one still queued, and to one the queue never heard of
        await appendAsync(rebuild.Done[0], ticks(2));
        await appendAsync(rebuild.Pending[^1], ticks(1));
        var late = await aStreamAsync(ticks(2));

        await rebuild.Daemon.ResumeRebuildAsync(Counter, null, _timeout, Cancellation);

        // The ceiling is the stored one, not wherever the store is by now
        (await progressAsync(Counter)).ShouldBe(rebuild.Ceiling);
        (await statusAsync(Counter)).ShouldNotBeNull().Total.ShouldBe(5);
        foreach (var (id, sequences) in before) await theDocumentHoldsAsync(id, sequences);
        (await loadAsync<ComplianceWatchtower>(late)).ShouldBeNull();

        await rebuild.Daemon.StartAgentAsync(shardFor(Counter), Cancellation);
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await theDocumentsMatchTheirStreamsAsync([.. rebuild.All, late]);
    }

    [Fact]
    public async Task the_shard_does_not_start_over_an_unfinished_rebuild()
    {
        SkipUnlessSupported();
        var rebuild = await anInterruptedRebuildAsync();

        // Starting every shard starts the others
        await StopDaemonAsync();
        var daemon = await StartDaemonAsync();
        daemon.CurrentAgents().Select(x => x.Name.Name).ShouldBe([Balance]);

        var refused = await Should.ThrowAsync<ShardStartException>(() =>
            daemon.StartAgentAsync(shardFor(Counter), Cancellation));
        refused.Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);
        refused.IsTransient.ShouldBeFalse();

        await Should.ThrowAsync<ShardStartException>(() => daemon.RewindSubscriptionAsync(Counter, Cancellation));

        await theDocumentsMatchTheirStreamsAsync(rebuild.Done);
        (await statusAsync(Counter)).ShouldBe(rebuild.Status);
    }

    [Fact]
    public async Task a_plain_rebuild_starts_over()
    {
        SkipUnlessSupported();
        var rebuild = await anInterruptedRebuildAsync();
        var late = await aStreamAsync(ticks(2));

        RebuildByIdentityCounterProjection.Applied.Clear();
        await rebuild.Daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation);

        streamsApplied().ShouldBe([.. rebuild.All, late], ignoreOrder: true);
        await theDocumentsMatchTheirStreamsAsync([.. rebuild.All, late]);

        var status = (await statusAsync(Counter)).ShouldNotBeNull();
        status.State.ShouldBe(RebuildByIdentityState.Completed);
        status.Ceiling.ShouldBeGreaterThan(rebuild.Ceiling);
        status.Total.ShouldBe(6);
        status.Completed.ShouldBe(6);
    }

    // Abandoning leaves the projection empty at sequence 0. Started there, its shard would read every event as if it
    // were new and run every side effect again, and a host with a coordinator starts it within seconds.
    [Fact]
    public async Task abandoning_removes_what_was_rebuilt_and_the_shard_stays_stopped_until_a_rebuild()
    {
        SkipUnlessSupported();
        var rebuild = await anInterruptedRebuildAsync();
        RebuildByIdentityCounterProjection.SideEffects.Clear();

        await rebuild.Daemon.AbandonRebuildAsync(Counter, null, Cancellation);

        var abandoned = (await statusAsync(Counter)).ShouldNotBeNull();
        abandoned.State.ShouldBe(RebuildByIdentityState.Abandoned);
        abandoned.IsUnfinished.ShouldBeTrue();
        (await progressAsync(Counter)).ShouldBe(0);
        foreach (var id in rebuild.All) (await loadAsync<ComplianceWatchtower>(id)).ShouldBeNull();

        // Nothing is left to resume, and the shard is told what to do instead
        await Should.ThrowAsync<InvalidOperationException>(() =>
            rebuild.Daemon.ResumeRebuildAsync(Counter, null, _timeout, Cancellation));
        var refused = await Should.ThrowAsync<ShardStartException>(() =>
            rebuild.Daemon.StartAgentAsync(shardFor(Counter), Cancellation));
        refused.Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);
        refused.IsTransient.ShouldBeFalse();
        refused.Message.ShouldContain("RebuildProjectionAsync()");

        // Abandoning again is harmless
        await rebuild.Daemon.AbandonRebuildAsync(Counter, null, Cancellation);
        (await statusAsync(Counter)).ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Abandoned);

        // A rebuild is the way on, and it runs no side effects
        await rebuild.Daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation);
        (await statusAsync(Counter)).ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Completed);
        await theDocumentsMatchTheirStreamsAsync(rebuild.All);
        foreach (var id in rebuild.All) RebuildByIdentityCounterProjection.SideEffects.ContainsKey(id).ShouldBeFalse();

        await rebuild.Daemon.StartAgentAsync(shardFor(Counter), Cancellation);
        await appendAsync(rebuild.Done[0], ticks(1));
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await theDocumentsMatchTheirStreamsAsync(rebuild.All);
    }

    // Every row of every queue of the shard's rebuild, read behind the store's back
    private Task<long> queueRowsAsync(string projectionName)
        => theFixture.CountRebuildQueueRowsAsync(shardFor(projectionName), Cancellation);

    // Nothing reads the queue of an abandoned rebuild again, and the abandoned plan stays until the projection is
    // rebuilt, which may be never. Left behind, the queue of a large store would stay that long too.
    [Fact]
    public async Task an_abandoned_rebuild_leaves_no_queue_rows()
    {
        SkipUnlessSupported();
        var rebuild = await anInterruptedRebuildAsync();

        // The identities still to do, at least: a store may keep the rows of the finished ones
        (await queueRowsAsync(Counter)).ShouldBeGreaterThanOrEqualTo((long)rebuild.Pending.Length);

        await rebuild.Daemon.AbandonRebuildAsync(Counter, null, Cancellation);

        (await queueRowsAsync(Counter)).ShouldBe(0);

        // The plan is what is kept, and what keeps the shard stopped
        (await statusAsync(Counter)).ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Abandoned);
    }

    // What the daemon calls before it removes a projection's documents, to abandon a rebuild and to start one over
    [Fact]
    public async Task beginning_to_abandon_empties_the_queue_of_that_shard_and_of_no_other()
    {
        SkipUnlessSupported();

        await streamsAsync(3);
        var (source, request) = await aSourceAsync();
        var balances = request with
        {
            Shard = shardFor(Balance),
            IdentityAccess = new IdentityAccess(IdentityAccessClass.Stream, "Every identity is a stream"),
            EventTypes = [typeof(CounterTicked)]
        };

        (await source.PrepareAsync(request, Cancellation)).ShouldHaveSingleItem().Status.Total.ShouldBe(3);
        (await source.PrepareAsync(balances, Cancellation)).ShouldHaveSingleItem().Status.Total.ShouldBe(3);
        (await queueRowsAsync(Counter)).ShouldBe(3);
        (await queueRowsAsync(Balance)).ShouldBe(3);

        await source.BeginAbandonAsync(request.Shard, Cancellation);

        (await queueRowsAsync(Counter)).ShouldBe(0);
        (await statusAsync(Counter)).ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Abandoned);

        // Another projection's rebuild is not this one's to drop
        (await queueRowsAsync(Balance)).ShouldBe(3);
        (await statusAsync(Balance)).ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Rebuilding);

        // Again, with nothing left to drop
        await source.BeginAbandonAsync(request.Shard, Cancellation);
        (await queueRowsAsync(Counter)).ShouldBe(0);
        (await queueRowsAsync(Balance)).ShouldBe(3);
    }

    [Fact]
    public async Task nothing_to_resume_is_an_error_and_nothing_to_abandon_is_not()
    {
        SkipUnlessSupported();
        var id = await aStreamAsync(ticks(2));
        var daemon = await aCaughtUpDaemonAsync();

        await Should.ThrowAsync<InvalidOperationException>(() =>
            daemon.ResumeRebuildAsync(Counter, null, _timeout, Cancellation));
        await daemon.AbandonRebuildAsync(Counter, null, Cancellation);

        // Neither one touched the running shard
        await appendAsync(id, ticks(1));
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await theDocumentsMatchTheirStreamsAsync([id]);
    }

    #endregion

    #region the source by itself

    [Fact]
    public async Task preparing_again_returns_the_stored_plan()
    {
        SkipUnlessSupported();

        var ids = await streamsAsync(3);
        await aCaughtUpDaemonAsync();
        await StopDaemonAsync();

        var database = await theDatabaseAsync();
        var source = EventStore.RebuildByIdentitySourceFor(database);
        var ceiling = await progressAsync(Counter);
        var request = new RebuildByIdentityRequest(shardFor(Counter), ceiling, IdentityAccess.SingleStream)
        {
            IdentityType = typeof(Guid),
            EventTypes = [typeof(CounterTicked), typeof(CounterPoisoned), typeof(CounterClosed)]
        };

        var plan = (await source.PrepareAsync(request, Cancellation)).ShouldHaveSingleItem();
        plan.Resumed.ShouldBeFalse();
        plan.Ceiling.ShouldBe(ceiling);
        plan.Status.Total.ShouldBe(3);

        var tickets = await source.NextIdentitiesAsync(plan, null, 2, Cancellation);
        tickets.Select(x => x.Identity).ShouldBe([ids[2].ToString("D"), ids[1].ToString("D")]);
        tickets.ShouldAllBe(x => x.Attempts == 0);

        // Asking doesn't take them off the queue
        (await source.NextIdentitiesAsync(plan, null, 2, Cancellation)).ShouldBe(tickets);

        await source.FailAsync(plan, tickets[0], new DivideByZeroException("boom"), Cancellation);
        await aStreamAsync(ticks(1));
        await appendAsync(ids[2], ticks(1));

        var again = (await source.PrepareAsync(request with { Ceiling = ceiling + 100 }, Cancellation))
            .ShouldHaveSingleItem();
        again.Resumed.ShouldBeTrue();
        again.Ceiling.ShouldBe(ceiling);
        again.Status.Total.ShouldBe(3);

        var first = (await source.NextIdentitiesAsync(again, null, 1, Cancellation)).Single();
        first.ShouldBe(tickets[0] with { Attempts = 1 });

        // Nor does it load what came after the ceiling
        var loaded = (await source.LoadEventsAsync(again, [first], Cancellation)).Single();
        loaded.Ticket.ShouldBe(first);
        loaded.Events.Count.ShouldBe(3);
        loaded.Events.Select(x => x.Sequence).ShouldBeInOrder();
        loaded.Events.ShouldAllBe(x => x.Sequence <= ceiling);

        // Not while identities are pending
        await Should.ThrowAsync<Exception>(() => source.CompleteAsync([again], Cancellation));

        await source.BeginAbandonAsync(request.Shard, Cancellation);
        (await statusAsync(Counter)).ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Abandoned);

        var fresh = (await source.PrepareAsync(request, Cancellation)).ShouldHaveSingleItem();
        fresh.Resumed.ShouldBeFalse();
        (await source.NextIdentitiesAsync(fresh, null, 1, Cancellation)).Single().Attempts.ShouldBe(0);

        await source.AbandonAsync(request.Shard, Cancellation);
        (await statusAsync(Counter)).ShouldBeNull();
    }

    // The source of a stopped store, a request for the counters up to where their shard got, and the shard's name
    private async Task<(IRebuildByIdentitySource Source, RebuildByIdentityRequest Request)> aSourceAsync()
    {
        await aCaughtUpDaemonAsync();
        await StopDaemonAsync();

        var source = EventStore.RebuildByIdentitySourceFor(await theDatabaseAsync());
        var request = new RebuildByIdentityRequest(shardFor(Counter), await progressAsync(Counter),
            IdentityAccess.SingleStream)
        {
            IdentityType = typeof(Guid),
            EventTypes = [typeof(CounterTicked), typeof(CounterPoisoned), typeof(CounterClosed)]
        };

        return (source, request);
    }

    // What a page of the daemon does to the queue, without its documents: one batch that holds only the completion
    private async Task commitPageAsync(IRebuildByIdentitySource source, RebuildByIdentityPlan plan,
        params RebuildIdentityTicket[] tickets)
    {
        // With its events, as the daemon builds one: here a page whose identities have none
        var range = new EventRange(plan.Shard, plan.Ceiling) { WritesProgression = false, Events = [] };
        await using var batch = await Store.StartProjectionBatchAsync(range, await theDatabaseAsync(),
            ShardExecutionMode.Rebuild, new AsyncOptions(), Cancellation);
        source.EnlistCompletion(batch, plan, tickets.Select(x => new RebuildIdentityOutcome(x, 1)).ToArray());
        await batch.ExecuteAsync(Cancellation);
    }

    [Fact]
    public async Task a_page_begins_after_the_ticket_it_is_asked_for()
    {
        SkipUnlessSupported();

        await streamsAsync(5);
        var (source, request) = await aSourceAsync();
        var plan = (await source.PrepareAsync(request, Cancellation)).ShouldHaveSingleItem();

        var all = await source.NextIdentitiesAsync(plan, null, 10, Cancellation);
        all.Count.ShouldBe(5);

        // Page by page, as the daemon asks: the start of the queue, then after the last ticket it finished
        var first = await source.NextIdentitiesAsync(plan, null, 2, Cancellation);
        first.ShouldBe(all.Take(2).ToList());
        var second = await source.NextIdentitiesAsync(plan, first[^1], 2, Cancellation);
        second.ShouldBe(all.Skip(2).Take(2).ToList());
        (await source.NextIdentitiesAsync(plan, second[^1], 2, Cancellation)).ShouldBe(all.Skip(4).ToList());
        (await source.NextIdentitiesAsync(plan, all[^1], 2, Cancellation)).ShouldBeEmpty();

        // The source keeps no place of its own: the same question has the same answer
        (await source.NextIdentitiesAsync(plan, first[^1], 2, Cancellation)).ShouldBe(second);

        // Nothing at or before the ticket comes back, pending or not
        (await source.NextIdentitiesAsync(plan, all[0], 1, Cancellation)).ShouldBe([all[1]]);

        // Once a page is committed, the start of the queue is the first identity still pending
        await commitPageAsync(source, plan, first.ToArray());
        (await source.NextIdentitiesAsync(plan, null, 2, Cancellation)).ShouldBe(second);
        (await source.NextIdentitiesAsync(plan, first[^1], 2, Cancellation)).ShouldBe(second);
        (await statusAsync(Counter)).ShouldNotBeNull().Completed.ShouldBe(2);
    }

    // Another node that still believes it is running the rebuild. Its page rolls back whole.
    [Fact]
    public async Task a_page_somebody_else_finished_does_not_commit()
    {
        SkipUnlessSupported();

        await streamsAsync(2);
        var (source, request) = await aSourceAsync();
        var plan = (await source.PrepareAsync(request, Cancellation)).ShouldHaveSingleItem();
        var ticket = (await source.NextIdentitiesAsync(plan, null, 1, Cancellation)).Single();

        await commitPageAsync(source, plan, ticket);
        await Should.ThrowAsync<Exception>(() => commitPageAsync(source, plan, ticket));

        var status = (await statusAsync(Counter)).ShouldNotBeNull();
        status.Completed.ShouldBe(1);
        status.Remaining.ShouldBe(1);
        (await progressAsync(Counter)).ShouldBe(request.Ceiling);
    }

    // A runner that hung, or lost its node, while somebody started the rebuild over. The new queue starts at the same
    // ordinals with the same identities, so only the plan tells its page from one of the new rebuild. Committed there,
    // the document would stop at the old ceiling with the identity off the queue, and the shard would carry on from
    // the new ceiling: the events in between would be lost without a trace.
    [Fact]
    public async Task a_page_of_a_replaced_plan_does_not_commit()
    {
        SkipUnlessSupported();

        var ids = await streamsAsync(2);
        var (source, request) = await aSourceAsync();

        // The old runner holds a loaded page: the newest stream with its events up to the old ceiling
        var old = (await source.PrepareAsync(request, Cancellation)).ShouldHaveSingleItem();
        var oldTicket = (await source.NextIdentitiesAsync(old, null, 1, Cancellation)).Single();
        (await source.LoadEventsAsync(old, [oldTicket], Cancellation)).Single().Events.ShouldNotBeEmpty();

        // That stream gets another event, and the rebuild is started over, as RebuildProjectionAsync() does it
        await appendAsync(ids[1], ticks(1));
        await source.BeginAbandonAsync(request.Shard, Cancellation);
        var replacement = (await source.PrepareAsync(request with { Ceiling = request.Ceiling + 1 }, Cancellation))
            .ShouldHaveSingleItem();
        replacement.Resumed.ShouldBeFalse();
        replacement.Status.StartedAt.ShouldBeGreaterThan(old.Status.StartedAt);
        replacement.IsSamePlanAs(old.Status).ShouldBeFalse();

        var ticket = (await source.NextIdentitiesAsync(replacement, null, 1, Cancellation)).Single();
        (ticket.TenantId, ticket.Identity, ticket.Ordinal)
            .ShouldBe((oldTicket.TenantId, oldTicket.Identity, oldTicket.Ordinal));

        // The old runner can't write its page, record a failure or finish
        await Should.ThrowAsync<Exception>(() => commitPageAsync(source, old, oldTicket));
        await source.FailAsync(old, oldTicket, new DivideByZeroException("boom"), Cancellation);
        await Should.ThrowAsync<Exception>(() => source.CompleteAsync([old], Cancellation));

        var status = (await statusAsync(Counter)).ShouldNotBeNull();
        replacement.IsSamePlanAs(status).ShouldBeTrue();
        status.State.ShouldBe(RebuildByIdentityState.Rebuilding);
        status.Ceiling.ShouldBe(request.Ceiling + 1);
        status.Completed.ShouldBe(0);
        status.Remaining.ShouldBe(2);
        var pending = await source.NextIdentitiesAsync(replacement, null, 5, Cancellation);
        pending.Count.ShouldBe(2);
        pending[0].ShouldBe(ticket);

        // And the new one goes on as if nothing had happened
        await commitPageAsync(source, replacement, ticket);
        (await statusAsync(Counter)).ShouldNotBeNull().Completed.ShouldBe(1);
    }

    #endregion

    #region string stream identities

    private const string Quest = RebuildByIdentityQuestProjection.ProjectionName;

    // Oldest first. A key is taken as it is: one that reads as a Guid is not written another way, and one with a quote,
    // a slash or a space is no different from any other.
    private async Task<string[]> questsAsync()
    {
        var unique = Guid.NewGuid().ToString("N");
        string[] keys = [$"quest/{unique}-01", unique, $"o'quest {unique}", $"quest-{unique}", $"quest-{unique}-1"];

        for (var i = 0; i < keys.Length; i++)
        {
            await using var session = OpenSession();
            EventsFor(session).StartStream(keys[i], new StringQuestStarted($"quest {i}"),
                new StringMonsterSlain($"first of {i}"), new StringMonsterSlain($"second of {i}"));
            await SaveChangesAsync(session);
        }

        return keys;
    }

    private async Task<StringQuestParty?> partyAsync(string key)
    {
        await using var session = OpenSession();
        return await LoadDocumentAsync<StringQuestParty>(session, key);
    }

    private async Task theQuestsAreCompleteAsync(string[] keys)
    {
        for (var i = 0; i < keys.Length; i++)
        {
            var party = (await partyAsync(keys[i])).ShouldNotBeNull($"stream '{keys[i]}' has no document");
            party.Name.ShouldBe($"quest {i}");
            party.MonstersSlain.ShouldBe([$"first of {i}", $"second of {i}"], $"stream '{keys[i]}'");
        }
    }

    [Fact]
    public async Task string_keyed_streams_are_rebuilt()
    {
        SkipUnlessSupported();
        await reconfigureAsync(_stringConfiguration);

        var keys = await questsAsync();
        var daemon = await aCaughtUpDaemonAsync();
        var ceiling = await progressAsync(Quest);
        await using (var session = OpenSession())
        {
            foreach (var key in keys)
            {
                StoreDocument(session, new StringQuestParty { Id = key, Name = "wrong", MonstersSlain = ["nobody"] });
            }

            await SaveChangesAsync(session);
        }

        await daemon.RebuildProjectionAsync(Quest, _timeout, Cancellation);

        await theQuestsAreCompleteAsync(keys);
        (await progressAsync(Quest)).ShouldBe(ceiling);
        var status = (await statusAsync(Quest)).ShouldNotBeNull();
        (status.State, status.Total, status.Completed).ShouldBe((RebuildByIdentityState.Completed, 5, 5));
    }

    [Fact]
    public async Task an_interrupted_rebuild_of_string_keyed_streams_resumes()
    {
        SkipUnlessSupported();
        await reconfigureAsync(_stringConfiguration);

        var keys = await questsAsync();
        var daemon = await aCaughtUpDaemonAsync();

        // Pages of two, newest first: the third page is never reached, and the second fails
        RebuildByIdentityQuestProjection.Poisoned[keys[2]] = true;
        try
        {
            await Should.ThrowAsync<Exception>(() => daemon.RebuildProjectionAsync(Quest, _timeout, Cancellation));
        }
        finally
        {
            RebuildByIdentityQuestProjection.Poisoned.TryRemove(keys[2], out _);
        }

        (await statusAsync(Quest)).ShouldNotBeNull().Completed.ShouldBe(2);
        (await partyAsync(keys[4])).ShouldNotBeNull();
        (await partyAsync(keys[3])).ShouldNotBeNull();
        foreach (var key in keys.Take(3)) (await partyAsync(key)).ShouldBeNull();

        await daemon.ResumeRebuildAsync(Quest, null, _timeout, Cancellation);

        await theQuestsAreCompleteAsync(keys);
        (await statusAsync(Quest)).ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Completed);
    }

    [Fact]
    public async Task a_ticket_of_a_string_keyed_stream_is_its_key()
    {
        SkipUnlessSupported();
        await reconfigureAsync(_stringConfiguration);

        var keys = await questsAsync();
        await aCaughtUpDaemonAsync();
        await StopDaemonAsync();

        var source = EventStore.RebuildByIdentitySourceFor(await theDatabaseAsync());
        var request = new RebuildByIdentityRequest(shardFor(Quest), await progressAsync(Quest),
            IdentityAccess.SingleStream)
        {
            IdentityType = typeof(string),
            EventTypes = [typeof(StringQuestStarted), typeof(StringMonsterSlain)]
        };

        var plan = (await source.PrepareAsync(request, Cancellation)).ShouldHaveSingleItem();
        var tickets = await source.NextIdentitiesAsync(plan, null, 10, Cancellation);
        tickets.Select(x => x.Identity).ShouldBe(keys.Reverse());

        var loaded = await source.LoadEventsAsync(plan, tickets, Cancellation);
        loaded.Select(x => x.Ticket).ShouldBe(tickets);
        foreach (var (ticket, events) in loaded)
        {
            events.Count.ShouldBe(3, $"stream '{ticket.Identity}'");
            events.ShouldAllBe(x => x.StreamKey == ticket.Identity);
        }

        await commitPageAsync(source, plan, tickets.Take(4).ToArray());
        (await source.NextIdentitiesAsync(plan, null, 10, Cancellation)).ShouldBe([tickets[4]]);
    }

    #endregion

    #region errors

    [Fact]
    public async Task a_failing_identity_is_parked_when_the_projection_parks()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsParkedIdentities,
            "This event store does not implement the parked-identity seams (marten#6003)");

        var failing = await aStreamAsync(new CounterTicked(), new CounterPoisoned(), new CounterTicked());
        var ids = await streamsAsync(4);
        var daemon = await aCaughtUpDaemonAsync();
        var ceiling = await progressAsync(Counter);
        RebuildByIdentityCounterProjection.SideEffects.Clear();

        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Park;
        RebuildByIdentityCounterProjection.Poisoned[failing] = true;
        await daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation);

        await theDocumentsMatchTheirStreamsAsync(ids);
        (await loadAsync<ComplianceWatchtower>(failing)).ShouldBeNull();
        (await progressAsync(Counter)).ShouldBe(ceiling);

        var status = (await statusAsync(Counter)).ShouldNotBeNull();
        status.State.ShouldBe(RebuildByIdentityState.Completed);
        status.Completed.ShouldBe(4);
        status.Failed.ShouldBe(1);

        var parked = (await (await theDatabaseAsync()).FetchParkedIdentitiesAsync(
            new ParkedIdentityQuery { ProjectionName = Counter }, Cancellation)).Single();
        parked.IdentityText.ShouldBe(failing.ToString("D"));
        parked.FirstFailingSequence.ShouldBe((await sequencesAsync(failing))[1]);

        // The shard runs, and holds what comes in for the parked identity
        await daemon.StartAgentAsync(shardFor(Counter), Cancellation);
        await appendAsync(failing, ticks(1));
        await appendAsync(ids[0], ticks(1));
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await theDocumentsMatchTheirStreamsAsync(ids);
        (await loadAsync<ComplianceWatchtower>(failing)).ShouldBeNull();

        // Replayed, it has all of its events, and side effects only for the one the rebuild did not cover
        RebuildByIdentityCounterProjection.Poisoned.TryRemove(failing, out _);
        await daemon.ReplayParkedIdentityAsync(Counter, null, failing, Cancellation);
        await theDocumentsMatchTheirStreamsAsync([failing]);
        RebuildByIdentityCounterProjection.SideEffects[failing].ShouldBe([(await sequencesAsync(failing))[^1]]);
    }

    // A rebuild that parks an identity never folds it. With TeardownDataOnRebuild off its old document is still
    // there, and a replay must not take that for the identity's events up to the rebuild's ceiling.
    [Fact]
    public async Task an_identity_parked_by_a_rebuild_that_keeps_its_documents_is_replayed_from_nothing()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsParkedIdentities,
            "This event store does not implement the parked-identity seams (marten#6003)");
        await reconfigureAsync(_keptDocumentsConfiguration);

        var failing = await aStreamAsync(ticks(2));
        var other = await aStreamAsync(ticks(1));
        var daemon = await aCaughtUpDaemonAsync();

        // What the rebuild is for: the stored documents are wrong
        await using (var session = OpenSession())
        {
            StoreDocument(session, new ComplianceBalance { Id = failing, Amount = 100 });
            StoreDocument(session, new ComplianceBalance { Id = other, Amount = 100 });
            await SaveChangesAsync(session);
        }

        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Park;
        RebuildByIdentityBalanceProjection.Poisoned[failing] = true;
        try
        {
            await daemon.RebuildProjectionAsync(Balance, _timeout, Cancellation);
        }
        finally
        {
            RebuildByIdentityBalanceProjection.Poisoned.TryRemove(failing, out _);
        }

        var status = (await statusAsync(Balance)).ShouldNotBeNull();
        (status.State, status.Completed, status.Failed).ShouldBe((RebuildByIdentityState.Completed, 1, 1));

        // The rebuilt identity was written over. The parked one still has the document from before the rebuild.
        (await loadAsync<ComplianceBalance>(other)).ShouldNotBeNull().Amount.ShouldBe(1);
        (await loadAsync<ComplianceBalance>(failing))
            .ShouldNotBeNull("With TeardownDataOnRebuild off a rebuild keeps the documents that are there")
            .Amount.ShouldBe(100);

        await daemon.StartAgentAsync(shardFor(Balance), Cancellation);
        await appendAsync(failing, ticks(1));
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await daemon.ReplayParkedIdentityAsync(Balance, null, failing, Cancellation);

        // All three of its events, and not the old document with the last one on top
        (await loadAsync<ComplianceBalance>(failing)).ShouldNotBeNull().Amount.ShouldBe(3);
    }

    [Fact]
    public async Task a_failing_event_is_skipped_when_the_rebuild_skips()
    {
        SkipUnlessSupported();

        var failing = await aStreamAsync(new CounterTicked(), new CounterPoisoned(), new CounterTicked());
        var ids = await streamsAsync(2);
        var daemon = await aCaughtUpDaemonAsync();

        Store.RebuildErrors.ApplyErrors = ProjectionErrorAction.Skip;
        RebuildByIdentityCounterProjection.Poisoned[failing] = true;
        await daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation);
        RebuildByIdentityCounterProjection.Poisoned.TryRemove(failing, out _);

        await theDocumentsMatchTheirStreamsAsync(ids);
        var sequences = await sequencesAsync(failing);
        await theDocumentHoldsAsync(failing, [sequences[0], sequences[2]]);

        var status = (await statusAsync(Counter)).ShouldNotBeNull();
        status.Completed.ShouldBe(3);
        status.Failed.ShouldBe(0);
    }

    #endregion

    #region tenancy

    private async Task<Guid> aStreamForAsync(string tenantId, Guid id, int count)
    {
        await using var session = Store.OpenSession(await theDatabaseAsync(), tenantId);
        EventsFor(session).StartStream<ComplianceWatchtower>(id, ticks(count));
        await SaveChangesAsync(session);
        return id;
    }

    private async Task<int?> ticksForAsync(string tenantId, Guid id)
    {
        await using var session = Store.OpenSession(await theDatabaseAsync(), tenantId);
        return (await LoadDocumentAsync<ComplianceWatchtower>(session, id))?.Ticks;
    }

    private async Task<IReadOnlyList<RebuildByIdentityStatus>> plansAsync(string projectionName)
        => await (await theDatabaseAsync()).ReadRebuildByIdentityPlansAsync(shardFor(projectionName), Cancellation);

    private async Task skipUnlessConjoinedAsync()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy, "This event store has no conjoined event tenancy");
        await reconfigureAsync(_conjoinedConfiguration);
    }

    // One shard reads every tenant's events, and its rebuild is a plan for each tenant that has identities
    [Fact]
    public async Task every_tenant_has_its_own_plan_under_conjoined_tenancy()
    {
        await skipUnlessConjoinedAsync();

        // The same stream id in two tenants is two identities
        var shared = Guid.NewGuid();
        await aStreamForAsync("red", shared, 3);
        await aStreamForAsync("blue", shared, 2);
        var red = await aStreamForAsync("red", Guid.NewGuid(), 1);

        // A tenant with nothing the projection reads has no plan
        await using (var session = Store.OpenSession(await theDatabaseAsync(), "green"))
        {
            EventsFor(session).StartStream<ComplianceWatchtower>(Guid.NewGuid(), new CounterNoted("not read"));
            await SaveChangesAsync(session);
        }

        var daemon = await aCaughtUpDaemonAsync();
        var ceiling = await progressAsync(Counter);
        await daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation);

        (await ticksForAsync("red", shared)).ShouldBe(3);
        (await ticksForAsync("blue", shared)).ShouldBe(2);
        (await ticksForAsync("red", red)).ShouldBe(1);
        (await ticksForAsync("blue", red)).ShouldBeNull();

        var plans = await plansAsync(Counter);
        plans.Select(x => x.TenantId).ShouldBe(["blue", "red"], ignoreOrder: true);
        var redPlan = plans.Single(x => x.TenantId == "red");
        var bluePlan = plans.Single(x => x.TenantId == "blue");
        (redPlan.Total, redPlan.Completed).ShouldBe((2, 2));
        (bluePlan.Total, bluePlan.Completed).ShouldBe((1, 1));

        // They are one rebuild: one ceiling, one start, and done together
        plans.ShouldAllBe(x => x.State == RebuildByIdentityState.Completed && x.Ceiling == ceiling);
        redPlan.StartedAt.ShouldBe(bluePlan.StartedAt);
        (await progressAsync(Counter)).ShouldBe(ceiling);

        // Which is what the shard's status says
        var status = (await statusAsync(Counter)).ShouldNotBeNull();
        status.ShouldBe(RebuildByIdentityStatus.RollUp(shardFor(Counter), plans.ToArray()));
        (status.State, status.Total, status.Completed, status.Plans).ShouldBe((RebuildByIdentityState.Completed, 3, 3, 2));
        status.TenantId.ShouldBeNull();

        // And the shard carries on for every tenant
        await daemon.StartAgentAsync(shardFor(Counter), Cancellation);
        await using (var session = Store.OpenSession(await theDatabaseAsync(), "blue"))
        {
            EventsFor(session).Append(shared, ticks(1));
            await SaveChangesAsync(session);
        }

        await WaitForNonStaleProjectionDataAsync(_timeout);
        (await ticksForAsync("blue", shared)).ShouldBe(3);
        (await ticksForAsync("red", shared)).ShouldBe(3);
    }

    // A queue for each tenant, numbered from 1, and nothing of one tenant in another's
    [Fact]
    public async Task a_tenants_plan_queues_and_finishes_only_its_own_identities()
    {
        await skipUnlessConjoinedAsync();

        var shared = Guid.NewGuid();
        await aStreamForAsync("red", shared, 1);
        await aStreamForAsync("blue", shared, 2);
        await aStreamForAsync("red", Guid.NewGuid(), 1);
        var (source, request) = await aSourceAsync();

        var plans = await source.PrepareAsync(request, Cancellation);
        plans.Select(x => x.TenantId).ShouldBe(["blue", "red"], ignoreOrder: true);
        plans.ShouldAllBe(x => !x.Resumed && x.Ceiling == request.Ceiling);
        var redPlan = plans.Single(x => x.TenantId == "red");
        var bluePlan = plans.Single(x => x.TenantId == "blue");
        redPlan.Status.StartedAt.ShouldBe(bluePlan.Status.StartedAt);

        var redTickets = await source.NextIdentitiesAsync(redPlan, null, 10, Cancellation);
        var blueTickets = await source.NextIdentitiesAsync(bluePlan, null, 10, Cancellation);
        redTickets.Select(x => (x.TenantId, x.Ordinal)).ShouldBe([("red", 1L), ("red", 2L)]);
        blueTickets.Select(x => (x.TenantId, x.Identity, x.Ordinal)).ShouldBe([("blue", shared.ToString("D"), 1L)]);

        // The shared stream id loads each tenant's own events
        var blueEvents = (await source.LoadEventsAsync(bluePlan, blueTickets, Cancellation)).Single().Events;
        blueEvents.Count.ShouldBe(2);
        blueEvents.ShouldAllBe(x => x.TenantId == "blue");

        // A ticket is finished in its own plan and in no other, though the ordinal is there too
        await Should.ThrowAsync<Exception>(() => commitPageAsync(source, bluePlan, redTickets[0]));
        await commitPageAsync(source, bluePlan, blueTickets[0]);

        var stored = await plansAsync(Counter);
        stored.Single(x => x.TenantId == "blue").ShouldSatisfyAllConditions(
            x => x.Completed.ShouldBe(1), x => x.Remaining.ShouldBe(0),
            x => x.State.ShouldBe(RebuildByIdentityState.Rebuilding));
        stored.Single(x => x.TenantId == "red").Completed.ShouldBe(0);
        (await source.NextIdentitiesAsync(bluePlan, null, 10, Cancellation)).ShouldBeEmpty();
        (await source.NextIdentitiesAsync(redPlan, null, 10, Cancellation)).ShouldBe(redTickets);

        // One tenant done doesn't complete the shard
        await Should.ThrowAsync<Exception>(() => source.CompleteAsync(plans, Cancellation));
        (await statusAsync(Counter)).ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Rebuilding);

        // Preparing again returns every plan as it is stored, the finished one too
        var again = await source.PrepareAsync(request with { Ceiling = request.Ceiling + 100 }, Cancellation);
        again.Select(x => x.TenantId).ShouldBe(plans.Select(x => x.TenantId));
        again.ShouldAllBe(x => x.Resumed && x.Ceiling == request.Ceiling);
        again.Single(x => x.TenantId == "blue").Status.Remaining.ShouldBe(0);

        await commitPageAsync(source, redPlan, redTickets.ToArray());
        await source.CompleteAsync(again, Cancellation);

        (await plansAsync(Counter)).ShouldAllBe(x => x.State == RebuildByIdentityState.Completed);
        (await statusAsync(Counter)).ShouldNotBeNull().IsUnfinished.ShouldBeFalse();
        (await progressAsync(Counter)).ShouldBe(request.Ceiling);
    }

    [Fact]
    public async Task a_rebuild_interrupted_in_one_tenant_keeps_every_tenant_waiting_and_resumes()
    {
        await skipUnlessConjoinedAsync();

        var blue = await aStreamForAsync("blue", Guid.NewGuid(), 2);
        var failing = Guid.NewGuid();
        await using (var session = Store.OpenSession(await theDatabaseAsync(), "red"))
        {
            EventsFor(session).StartStream<ComplianceWatchtower>(failing, new CounterTicked(), new CounterPoisoned());
            await SaveChangesAsync(session);
        }

        var daemon = await aCaughtUpDaemonAsync();
        var ceiling = await progressAsync(Counter);

        RebuildByIdentityCounterProjection.Poisoned[failing] = true;
        try
        {
            await Should.ThrowAsync<Exception>(() => daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation));
        }
        finally
        {
            RebuildByIdentityCounterProjection.Poisoned.TryRemove(failing, out _);
        }

        // Whichever tenant came first, nothing is completed and the progression hasn't moved
        var plans = await plansAsync(Counter);
        plans.Count.ShouldBe(2);
        plans.ShouldAllBe(x => x.State == RebuildByIdentityState.Rebuilding);
        plans.Single(x => x.TenantId == "red").Remaining.ShouldBe(1);
        (await progressAsync(Counter)).ShouldBe(0);
        (await statusAsync(Counter)).ShouldNotBeNull().IsUnfinished.ShouldBeTrue();
        (await Should.ThrowAsync<ShardStartException>(() => daemon.StartAgentAsync(shardFor(Counter), Cancellation)))
            .Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);

        await daemon.ResumeRebuildAsync(Counter, null, _timeout, Cancellation);

        (await plansAsync(Counter)).ShouldAllBe(x => x.State == RebuildByIdentityState.Completed);
        (await progressAsync(Counter)).ShouldBe(ceiling);
        (await ticksForAsync("blue", blue)).ShouldBe(2);
        (await ticksForAsync("red", failing)).ShouldBe(2);
    }

    // One shard, a queue for each tenant, and all of them go
    [Fact]
    public async Task abandoning_empties_the_queue_of_every_tenants_plan()
    {
        await skipUnlessConjoinedAsync();

        await aStreamForAsync("red", Guid.NewGuid(), 1);
        await aStreamForAsync("red", Guid.NewGuid(), 1);
        await aStreamForAsync("blue", Guid.NewGuid(), 1);
        var (source, request) = await aSourceAsync();

        var plans = await source.PrepareAsync(request, Cancellation);
        plans.Count.ShouldBe(2);
        (await queueRowsAsync(Counter)).ShouldBe(3);

        await source.BeginAbandonAsync(request.Shard, Cancellation);

        (await queueRowsAsync(Counter)).ShouldBe(0);
        foreach (var plan in plans)
        {
            (await source.NextIdentitiesAsync(plan, null, 10, Cancellation)).ShouldBeEmpty();
        }

        // Every tenant's plan stays, abandoned
        var abandoned = await plansAsync(Counter);
        abandoned.Select(x => x.TenantId).ShouldBe(["blue", "red"], ignoreOrder: true);
        abandoned.ShouldAllBe(x => x.State == RebuildByIdentityState.Abandoned);
        (await statusAsync(Counter)).ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Abandoned);
    }

    [Fact]
    public async Task each_tenant_has_its_own_plan_under_tenant_partitioned_events()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsTenantPartitionedEvents,
            "This event store does not implement tenant-partitioned events.");
        await reconfigureAsync(_partitionedConfiguration);

        var tenants = Enumerable.Range(0, 2).Select(_ => "rbi_" + Guid.NewGuid().ToString("N")[..12]).ToArray();
        await theFixture.RegisterTenantsAsync(tenants);

        // Each tenant numbers its events from 1, so the two ceilings differ
        var first = await aStreamForAsync(tenants[0], Guid.NewGuid(), 3);
        var second = await aStreamForAsync(tenants[1], Guid.NewGuid(), 1);
        await aStreamForAsync(tenants[1], Guid.NewGuid(), 1);

        var daemon = await StartDaemonAsync();
        await WaitForTheDaemonToCatchUpAsync(daemon, _timeout);

        // One tenant alone
        await daemon.RebuildProjectionAsync(Counter, tenants[0], _timeout, Cancellation);
        (await ticksForAsync(tenants[0], first)).ShouldBe(3);
        (await statusAsync(Counter, tenants[0])).ShouldNotBeNull().Total.ShouldBe(1);
        (await statusAsync(Counter, tenants[1])).ShouldBeNull();

        // And all of them
        await daemon.RebuildProjectionAsync(Counter, _timeout, Cancellation);
        (await ticksForAsync(tenants[0], first)).ShouldBe(3);
        (await ticksForAsync(tenants[1], second)).ShouldBe(1);

        var one = (await statusAsync(Counter, tenants[0])).ShouldNotBeNull();
        var two = (await statusAsync(Counter, tenants[1])).ShouldNotBeNull();
        (one.State, one.Total, one.Ceiling).ShouldBe((RebuildByIdentityState.Completed, 1, 3));
        (two.State, two.Total, two.Ceiling).ShouldBe((RebuildByIdentityState.Completed, 2, 2));
        (await progressAsync(Counter, tenants[0])).ShouldBe(3);
        (await progressAsync(Counter, tenants[1])).ShouldBe(2);
        (await statusAsync(Counter)).ShouldBeNull();
    }

    #endregion
}
