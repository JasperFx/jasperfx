using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Switchovers;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Projection copy fixtures

/// <summary>What a <see cref="CopiedWatchtowerProjection" /> publishes for every event it applies.</summary>
public record CopiedWatchtowerReported(Guid Stream, long Sequence);

/// <summary>
/// Writes the sequence of every event into its document, and raises one event and publishes one message for each. So an
/// event that was lost, applied twice, or had its side effects twice or not at all shows up.
/// </summary>
public partial class CopiedWatchtowerProjection : ComplianceWatchtowerProjectionBase
{
    public const string ProjectionName = "CopiedWatchtower";

    /// <summary>
    /// Goes into <see cref="ComplianceWatchtower.Name" /> of every document that is created. The facts change it before
    /// they start a copy, which stands for new code: a document says which code built it.
    /// </summary>
    public static volatile string Code = "old";

    public CopiedWatchtowerProjection()
    {
        Name = ProjectionName;
    }

    public ComplianceWatchtower Create(IEvent<ParkStarted> e) => new() { Id = e.StreamId, Name = Code };

    public void Apply(IEvent<ParkTicked> e, ComplianceWatchtower tower)
    {
        tower.Ticks++;
        tower.TickSequences.Add(e.Sequence);
    }

    public void Apply(IEvent<ParkPoisoned> e, ComplianceWatchtower tower)
    {
        ParkingPoison.ThrowIfPoisoned(e);
        tower.Ticks++;
        tower.TickSequences.Add(e.Sequence);
    }

    public override ValueTask RaiseSideEffects(ComplianceOperations operations,
        IEventSlice<ComplianceWatchtower> slice)
    {
        foreach (var @event in slice.Events().Where(x => x.Data is ParkTicked or ParkPoisoned))
        {
            slice.AppendEvent(ParkingWatchtowerProjection.AuditStreamFor(@event.StreamId),
                new ParkSideEffectRecorded(@event.StreamId, @event.Sequence));
            slice.PublishMessage(new CopiedWatchtowerReported(@event.StreamId, @event.Sequence));
        }

        return new ValueTask();
    }
}

#endregion

/// <summary>
/// Building a projection's tables a second time beside the live ones and switching to them (jasperfx#1572). The heart of it
/// is that every event has its side effects exactly once, whether it was appended before the copy, while it was built,
/// during the switch or after it, on the way there and on the way back.
/// </summary>
/// <remarks>
/// <para>
/// The daemon, the state machine and the waiting are JasperFx's, and tested there. What a store supplies, and what these
/// facts are about, is <see cref="IProjectionCopyStorage" />, the store a copy's agents write to
/// (<see cref="IEventStore{TOperations,TQuerySession}.StoreForCopy" />), and progression reads that leave the copy's rows
/// out. A store needs its own tests for a node that dies inside the switch's transaction, because that needs a hook into it.
/// </para>
/// <para>
/// The message facts need <c>SupportsMessageOutbox</c>, the composite ones <c>SupportsAddingProjectionsToComposites</c>, the
/// one with several shards <c>SupportsShardCount</c>, and the one with parked identities <c>SupportsParkedIdentities</c>,
/// and the one built by identity <c>SupportsRebuildByIdentity</c>.
/// Without them the rest still runs. Run the suite on the tenant-partitioned axis too if the store has it.
/// </para>
/// </remarks>
[RequiresCapability("SupportsProjectionSwitchovers")]
public abstract class ProjectionSwitchoverCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const string CompositeName = "CopiedComposite";
    private const int StreamCount = 6;
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);
    private static readonly RecordingMessageOutbox _outbox = new();

    private readonly List<IProjectionDaemon> _nodes = [];
    private readonly List<Guid> _streams = [];

    // The streams that are not the default session's tenant's
    private readonly Dictionary<Guid, string> _tenants = new();
    private string _name = CopiedWatchtowerProjection.ProjectionName;

    private static ComplianceStoreConfig common(ComplianceStoreConfig config, string schema, bool withOutbox)
    {
        config.SchemaName = schema;
        config.ProjectionSwitchovers = true;
        config.AddEventType<ParkStarted>();
        config.AddEventType<ParkTicked>();
        config.AddEventType<ParkPoisoned>();
        config.AddEventType<ParkSideEffectRecorded>();
        if (withOutbox) config.UseMessageOutbox(_outbox);
        return config;
    }

    private static Action<ComplianceStoreConfig> oneProjection(string schema, int shardCount, bool withOutbox)
        => config =>
        {
            var projection = new CopiedWatchtowerProjection();
            if (shardCount > 1) projection.Options.ShardCount = shardCount;
            common(config, schema, withOutbox).AddProjection(projection, ProjectionLifecycle.Async);
        };

    private static Action<ComplianceStoreConfig> byIdentity(bool withOutbox)
        => config =>
        {
            var projection = new CopiedWatchtowerProjection();
            projection.Options.RebuildStrategy = RebuildStrategy.ByIdentity;
            projection.Options.RebuildByIdentityPageSize = 2;
            common(config, "compliance_copies_identity", withOutbox).AddProjection(projection, ProjectionLifecycle.Async);
        };

    private static Action<ComplianceStoreConfig> conjoined(bool withOutbox)
        => config =>
        {
            config.ConjoinedEventTenancy = true;
            oneProjection("compliance_copies_tenants", 1, withOutbox)(config);
        };

    private static Action<ComplianceStoreConfig> composite(bool withOutbox)
        => config => common(config, "compliance_copies_composite", withOutbox)
            .AddCompositeProjection(CompositeName, x =>
            {
                x.Add(new CopiedWatchtowerProjection(), 1);
                x.Snapshot<ParkedGuidCounter>(2);
            });

    // The same delegate every time, see EventStoreComplianceSuite.Configuration
    private static readonly Action<ComplianceStoreConfig> _silent = oneProjection("compliance_copies", 1, false);
    private static readonly Action<ComplianceStoreConfig> _loud = oneProjection("compliance_copies", 1, true);
    private static readonly Action<ComplianceStoreConfig> _silentShards = oneProjection("compliance_copies_shards", 4, false);
    private static readonly Action<ComplianceStoreConfig> _loudShards = oneProjection("compliance_copies_shards", 4, true);
    private static readonly Action<ComplianceStoreConfig> _silentTenants = conjoined(false);
    private static readonly Action<ComplianceStoreConfig> _loudTenants = conjoined(true);
    private static readonly Action<ComplianceStoreConfig> _silentIdentity = byIdentity(false);
    private static readonly Action<ComplianceStoreConfig> _loudIdentity = byIdentity(true);
    private static readonly Action<ComplianceStoreConfig> _silentComposite = composite(false);
    private static readonly Action<ComplianceStoreConfig> _loudComposite = composite(true);
    private static readonly Action<ComplianceStoreConfig> _none = config => config.SchemaName = "compliance_copies_none";

    // A store without support refuses the configuration, before a fact could be skipped
    protected override Action<ComplianceStoreConfig> Configuration
        => !theFixture.SupportsProjectionSwitchovers ? _none : theFixture.SupportsMessageOutbox ? _loud : _silent;

    public override async ValueTask InitializeAsync()
    {
        CopiedWatchtowerProjection.Code = "old";
        _outbox.Reset();
        await base.InitializeAsync();
    }

    public override async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes) await stopAsync(node);
        await base.DisposeAsync();
    }

    private static async Task stopAsync(IProjectionDaemon node)
    {
        await node.StopAllAsync();
        node.Dispose();
    }

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsProjectionSwitchovers,
            "This event store does not build a projection a second time beside its live tables (jasperfx#1572)");
    }

    private async Task useAsync(Action<ComplianceStoreConfig> silent, Action<ComplianceStoreConfig> loud, string name)
    {
        await theFixture.ConfigureAsync(theFixture.SupportsMessageOutbox ? loud : silent);
        await theFixture.CleanEventDataAsync();
        _name = name;
    }

    private ProjectionSwitchovers Copies => EventStore.ProjectionSwitchovers();

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).First();

    private async Task<IProjectionCopyStorage> theStorageAsync()
        => EventStore.ProjectionCopyStorageFor(await theDatabaseAsync());

    private async Task<ProjectionCopyRecord?> recordAsync()
        => (await (await theStorageAsync()).FetchAsync(Cancellation)).Find(_name, 1);

    private async Task<IProjectionDaemon> startNodeAsync()
    {
        var node = await theFixture.StartDaemonAsync();
        _nodes.Add(node);
        return node;
    }

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    private async Task<TOperations> openSessionAsync(Guid stream)
        => _tenants.TryGetValue(stream, out var tenant)
            ? Store.OpenSession(await theDatabaseAsync(), tenant)
            : OpenSession();

    private async Task aStreamForEachAsync(int ticks, params string[] tenants)
    {
        for (var i = 0; i < StreamCount; i++)
        {
            var id = Guid.NewGuid();
            _streams.Add(id);
            if (tenants.Length > 0) _tenants[id] = tenants[i % tenants.Length];
            await using var session = await openSessionAsync(id);
            EventsFor(session).StartStream(id,
                new object[] { new ParkStarted() }.Concat(Enumerable.Range(0, ticks).Select(_ => new ParkTicked())).ToArray());
            await SaveChangesAsync(session);
        }
    }

    private async Task tickAsync(int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            foreach (var id in _streams) await appendAsync(id, new ParkTicked());
        }
    }

    private async Task appendAsync(Guid id, object @event)
    {
        await using var session = await openSessionAsync(id);
        EventsFor(session).Append(id, @event);
        await SaveChangesAsync(session);
    }

    private async Task whileAppendingAsync(Func<Task> action)
    {
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await tickAsync();
                await Task.Delay(20);
            }
        });

        try
        {
            await action();
        }
        finally
        {
            await stop.CancelAsync();
            await writer;
        }
    }

    private async Task waitUntilAsync(Func<Task<bool>> condition, Func<Task<string>> what)
    {
        var deadline = DateTimeOffset.UtcNow + _timeout;
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException($"Waited in vain: {await what()}");
            await Task.Delay(50, Cancellation);
        }
    }

    private async Task<ProjectionSwitchoverStatus> statusAsync() => (await Copies.ReadStatusAsync(_name, token: Cancellation)).Single();

    private async Task startCopyAsync(ProjectionSwitchMode mode = ProjectionSwitchMode.Held)
    {
        // The live documents are the old code's
        if (_nodes.Count > 0)
        {
            foreach (var stream in _streams)
            {
                await waitUntilAsync(async () => await loadAsync<ComplianceWatchtower>(stream) != null,
                    () => Task.FromResult($"stream {stream} has no live document"));
            }
        }

        CopiedWatchtowerProjection.Code = "new";
        shouldHaveSucceeded(await Copies.StartAsync(_name, new SwitchoverOptions { SwitchMode = mode },
            token: Cancellation));
    }

    private async Task waitUntilReadyAsync()
        => await waitUntilAsync(async () => await statusAsync() is { Ready: true, LastComparison: not null },
            async () => $"the copy is not ready: {string.Join("; ", (await statusAsync()).NotReady)}");

    private async Task waitUntilSwitchedAsync()
        => await waitUntilAsync(async () => (await recordAsync())?.State == ProjectionCopyState.Switched,
            async () =>
            {
                var status = await statusAsync();
                return $"the copy is {status.State}, not ready because of [{string.Join("; ", status.NotReady)}], last attempt [{string.Join("; ", status.LastAttempt?.Problems ?? [])}]";
            });

    private static void shouldHaveSucceeded(IReadOnlyList<ProjectionSwitchoverResult> results)
    {
        results.ShouldNotBeEmpty();
        foreach (var result in results) result.Succeeded.ShouldBeTrue(string.Join("; ", result.Problems));
    }

    private async Task<long[]> ticksOfAsync(Guid stream)
    {
        await using var session = await openSessionAsync(stream);
        return (await EventsFor(session).FetchStreamAsync(stream, token: Cancellation))
            .Where(x => x.Data is ParkTicked or ParkPoisoned).Select(x => x.Sequence).ToArray();
    }

    private async Task<long[]> raisedForAsync(Guid stream)
    {
        await using var session = await openSessionAsync(stream);
        return (await EventsFor(session).FetchStreamAsync(ParkingWatchtowerProjection.AuditStreamFor(stream), token: Cancellation))
            .Select(x => x.Data).OfType<ParkSideEffectRecorded>().Select(x => x.Sequence).Order().ToArray();
    }

    private async Task<T?> loadAsync<T>(Guid id) where T : class
    {
        await using var session = await openSessionAsync(id);
        return await LoadDocumentAsync<T>(session, id);
    }

    private async Task everyEventCountsOnceAsync(string code)
    {
        foreach (var stream in _streams)
        {
            var ticks = await ticksOfAsync(stream);
            await waitUntilAsync(
                async () => (await loadAsync<ComplianceWatchtower>(stream))?.Ticks >= ticks.Length &&
                            (await raisedForAsync(stream)).Length >= ticks.Length,
                async () => $"stream {stream} has {ticks.Length} events, its document {(await loadAsync<ComplianceWatchtower>(stream))?.Ticks}, and {(await raisedForAsync(stream)).Length} events were raised for it");

            var tower = (await loadAsync<ComplianceWatchtower>(stream))!;
            tower.TickSequences.ShouldBe(ticks);
            tower.Name.ShouldBe(code);
            (await raisedForAsync(stream)).ShouldBe(ticks);

            if (!theFixture.SupportsMessageOutbox) continue;

            // Of the batches that committed. The hook runs after the commit, so it can be a moment behind the document
            long[] published() => _outbox.CommittedBatches.SelectMany(x => x.Published).OfType<CopiedWatchtowerReported>()
                .Where(x => x.Stream == stream).Select(x => x.Sequence).Order().ToArray();
            await waitUntilAsync(() => Task.FromResult(published().Length >= ticks.Length),
                () => Task.FromResult($"{published().Length} of {ticks.Length} messages were published for stream {stream}"));
            published().ShouldBe(ticks);
        }
    }

    [Fact]
    public async Task every_event_has_its_side_effects_once_before_during_and_after_a_switch()
    {
        SkipUnlessSupported();
        await beforeDuringAndAfterAsync();
    }

    [Fact]
    public async Task the_same_with_several_shards()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsShardCount, "This event store does not run a projection as several shards");
        Assert.SkipWhen(theFixture.TenantPartitionedAxis,
            "With events partitioned by tenant every tenant has a shard of its own, and ShardCount is refused");
        await useAsync(_silentShards, _loudShards, CopiedWatchtowerProjection.ProjectionName);
        await beforeDuringAndAfterAsync();
    }

    [Fact]
    public async Task the_same_for_a_composite_with_all_of_its_members()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsAddingProjectionsToComposites,
            "This event store's fixture does not add projections to a composite");
        await useAsync(_silentComposite, _loudComposite, CompositeName);
        await beforeDuringAndAfterAsync();

        foreach (var stream in _streams)
        {
            (await loadAsync<ParkedGuidCounter>(stream))!.Sequences.ShouldBe(await ticksOfAsync(stream));
        }
    }

    [Fact]
    public async Task the_same_with_several_tenants()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy, "This event store has no conjoined event tenancy");
        await useAsync(_silentTenants, _loudTenants, CopiedWatchtowerProjection.ProjectionName);
        await beforeDuringAndAfterAsync("red", "blue", "acme");
    }

    [Fact]
    public async Task the_same_when_the_copy_is_built_by_identity()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsRebuildByIdentity, "This event store does not rebuild by identity");
        await useAsync(_silentIdentity, _loudIdentity, CopiedWatchtowerProjection.ProjectionName);
        await beforeDuringAndAfterAsync();

        // The plan is the copy's, and never one of the live shard, which would not start then
        var database = await theDatabaseAsync();
        var live = theLiveShard();
        (await database.ReadRebuildByIdentityStatusAsync(live, Cancellation)).ShouldBeNull();
        var plan = (await database.ReadRebuildByIdentityStatusAsync(live.ForCopy(), Cancellation)).ShouldNotBeNull();
        plan.State.ShouldBe(RebuildByIdentityState.Completed);
        plan.Completed.ShouldBe(StreamCount);

        // One that is left would tell the next copy that it is done
        shouldHaveSucceeded(await Copies.DropRetiredAsync(_name, token: Cancellation));
        (await database.ReadRebuildByIdentityStatusAsync(live.ForCopy(), Cancellation)).ShouldBeNull();
        await startCopyAsync(ProjectionSwitchMode.WhenReady);
        await waitUntilSwitchedAsync();
        await tickAsync();
        await everyEventCountsOnceAsync("new");
    }

    // Where events are partitioned by tenant every tenant has a shard of its own, and the events here are the default
    // tenant's
    private ShardName theLiveShard()
    {
        var live = EventStore.RegisteredShardNames().Single(x => x.Name == _name);
        return theFixture.TenantPartitionedAxis ? live.ForTenant(StorageConstants.DefaultTenantId) : live;
    }

    private static ShardName memberOf(ShardName composite, ProjectionCopyMember member)
    {
        var row = ShardName.Compose(member.Name, composite.ShardKey, composite.TenantId, member.Version);
        return composite.IsCopy ? row.ForCopy() : row;
    }

    [Fact]
    public async Task the_members_of_a_composite_are_rewound_with_it()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsAddingProjectionsToComposites,
            "This event store's fixture does not add projections to a composite");
        await useAsync(_silentComposite, _loudComposite, CompositeName);
        var node = await startNodeAsync();
        await aStreamForEachAsync(3);
        await everyEventCountsOnceAsync("old");
        _nodes.Remove(node);
        await stopAsync(node);

        // Without a node nothing moves the rows of the copy either
        await startCopyAsync();
        var members = (await recordAsync())!.Members;
        members.Count.ShouldBe(2);

        var database = await theDatabaseAsync();
        foreach (var shard in new[] { theLiveShard(), theLiveShard().ForCopy() })
        {
            await Store.RewindSubscriptionProgressAsync(database, shard.Identity, Cancellation, 5);

            (await database.ProjectionProgressFor(shard, Cancellation)).ShouldBe(5);
            foreach (var member in members)
            {
                (await database.ProjectionProgressFor(memberOf(shard, member), Cancellation))
                    .ShouldBe(5, memberOf(shard, member).Identity);
            }
        }
    }

    [Fact]
    public async Task a_members_live_row_that_stayed_behind_is_set_by_the_switch()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsAddingProjectionsToComposites,
            "This event store's fixture does not add projections to a composite");
        await useAsync(_silentComposite, _loudComposite, CompositeName);
        await startNodeAsync();
        await aStreamForEachAsync(3);
        await everyEventCountsOnceAsync("old");
        await startCopyAsync();
        await waitUntilReadyAsync();

        // The next batch could move it, so there must be none left
        await WaitForNonStaleProjectionDataAsync(_timeout);
        var database = await theDatabaseAsync();
        var live = theLiveShard();
        var member = (await recordAsync())!.Members[0];
        await Store.RewindAgentProgressAsync(database, memberOf(live, member).Identity, Cancellation, 1);

        var results = await Copies.SwitchAsync(_name, token: Cancellation);

        shouldHaveSucceeded(results);
        results.Single().Notices.ShouldContain(x => x.Code == ProjectionCopyCodes.MemberPositionsSet && x.Member == member.Name);
        (await database.ProjectionProgressFor(memberOf(live, member), Cancellation))
            .ShouldBe(await database.ProjectionProgressFor(live, Cancellation));

        await tickAsync(2);
        await everyEventCountsOnceAsync("new");
    }

    private async Task beforeDuringAndAfterAsync(params string[] tenants)
    {
        // A composite that starts with a history replays it without side effects (marten#4729), so the node is first
        await startNodeAsync();
        await aStreamForEachAsync(3, tenants);
        await everyEventCountsOnceAsync("old");

        await whileAppendingAsync(async () =>
        {
            await startCopyAsync();
            await waitUntilReadyAsync();
            (await recordAsync())!.State.ShouldBe(ProjectionCopyState.Building);
            shouldHaveSucceeded(await Copies.SwitchAsync(_name, token: Cancellation));
        });

        await tickAsync(2);
        await everyEventCountsOnceAsync("new");
    }

    [Fact]
    public async Task going_back_has_every_side_effect_once_too()
    {
        SkipUnlessSupported();
        await aStreamForEachAsync(3);
        await startNodeAsync();
        await everyEventCountsOnceAsync("old");

        await whileAppendingAsync(async () =>
        {
            await startCopyAsync(ProjectionSwitchMode.WhenReady);
            await waitUntilSwitchedAsync();
            await tickAsync(2);
            shouldHaveSucceeded(await Copies.SwitchBackAsync(_name, token: Cancellation));
        });

        var record = (await recordAsync())!;
        record.State.ShouldBe(ProjectionCopyState.Switched);
        record.Direction.ShouldBe(ProjectionCopyDirection.Back);
        await tickAsync(2);
        await everyEventCountsOnceAsync("old");
    }

    [Fact]
    public async Task a_node_that_stops_while_the_copy_is_built_is_followed_by_another_one()
    {
        SkipUnlessSupported();
        await aStreamForEachAsync(3);
        var first = await startNodeAsync();
        await everyEventCountsOnceAsync("old");

        await startCopyAsync(ProjectionSwitchMode.WhenReady);
        _nodes.Remove(first);
        await stopAsync(first);
        await tickAsync(2);

        await startNodeAsync();
        await waitUntilSwitchedAsync();
        await tickAsync(2);
        await everyEventCountsOnceAsync("new");
    }

    [Fact]
    public async Task nobody_reads_the_copy_before_the_switch_and_its_rows_are_not_in_the_progress()
    {
        SkipUnlessSupported();
        await aStreamForEachAsync(2);
        await startNodeAsync();
        await startCopyAsync();
        await waitUntilReadyAsync();
        await everyEventCountsOnceAsync("old");

        var database = await theDatabaseAsync();
        (await database.AllProjectionProgress(Cancellation)).ShouldAllBe(x => !x.ShardName.Contains(ShardName.CopySuffix));
        (await database.FetchProjectionPositionsAsync(_name, Cancellation)).ShouldNotBeEmpty();
        (await database.FetchProjectionPositionsAsync(_name, Cancellation)).ShouldAllBe(x => !x.Name.IsCopy);
        (await database.FetchProjectionPositionsAsync(_name + ShardName.CopySuffix, Cancellation)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task an_abandoned_copy_leaves_nothing_behind()
    {
        SkipUnlessSupported();
        await aStreamForEachAsync(2);
        await startNodeAsync();
        await startCopyAsync();
        await waitUntilReadyAsync();

        shouldHaveSucceeded(await Copies.AbandonAsync(_name, token: Cancellation));

        await nothingIsLeftAsync();
        await tickAsync(2);
        await everyEventCountsOnceAsync("old");

        // And nothing of it is in the way of the next one
        await startCopyAsync(ProjectionSwitchMode.WhenReady);
        await waitUntilSwitchedAsync();
        await everyEventCountsOnceAsync("new");
    }

    [Fact]
    public async Task dropping_the_old_tables_leaves_nothing_behind()
    {
        SkipUnlessSupported();
        await aStreamForEachAsync(2);
        await startNodeAsync();
        await startCopyAsync(ProjectionSwitchMode.WhenReady);
        await waitUntilSwitchedAsync();

        shouldHaveSucceeded(await Copies.DropRetiredAsync(_name, token: Cancellation));

        await nothingIsLeftAsync();
        await tickAsync(2);
        await everyEventCountsOnceAsync("new");
    }

    private async Task nothingIsLeftAsync()
    {
        await waitUntilAsync(async () => await recordAsync() == null, () => Task.FromResult("the record is still there"));
        var snapshot = await (await theStorageAsync()).FetchAsync(Cancellation);
        snapshot.Records.ShouldBeEmpty();
        snapshot.Shards.ShouldBeEmpty();
        (await (await theDatabaseAsync()).FetchProjectionPositionsAsync(_name + ShardName.CopySuffix, Cancellation))
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task a_switch_is_refused_while_events_are_parked()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsParkedIdentities, "This event store does not park identities");
        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Park;

        await aStreamForEachAsync(2);
        await startNodeAsync();
        await everyEventCountsOnceAsync("old");

        var poisoned = _streams[0];
        ParkingPoison.On(poisoned);
        await appendAsync(poisoned, new ParkPoisoned());
        await waitUntilAsync(async () => (await (await theDatabaseAsync()).FetchParkedIdentitiesAsync(new ParkedIdentityQuery(), Cancellation)).Count == 1,
            () => Task.FromResult("nothing was parked"));

        // The new code repairs it, so the copy itself has nothing parked
        ParkingPoison.Off(poisoned);
        await startCopyAsync();
        await waitUntilAsync(
            async () => await statusAsync() is { Ready: false, NotReady: [{ Code: ProjectionCopyCodes.ParkedIdentities }] },
            async () => $"it is not only the parked identity: {string.Join("; ", (await statusAsync()).NotReady)}");

        var refused = (await Copies.SwitchAsync(_name, token: Cancellation)).Single();
        refused.Succeeded.ShouldBeFalse();
        refused.Problems.ShouldHaveSingleItem().Code.ShouldBe(ProjectionCopyCodes.ParkedIdentities);
        (await recordAsync())!.State.ShouldBe(ProjectionCopyState.Building);
    }

    [Fact]
    public async Task the_store_switches_only_at_the_expected_positions()
    {
        SkipUnlessSupported();
        await aStreamForEachAsync(2);
        var node = await startNodeAsync();
        await startCopyAsync();
        await waitUntilReadyAsync();
        await everyEventCountsOnceAsync("old");

        // From here on this fact is the node
        _nodes.Remove(node);
        await stopAsync(node);

        var database = await theDatabaseAsync();
        var storage = await theStorageAsync();
        var switching = (await recordAsync())! with
        {
            State = ProjectionCopyState.Switching, SwitchId = Guid.NewGuid(), SwitchRequestedAt = DateTimeOffset.UtcNow
        };
        (await storage.TryUpdateAsync(switching, Cancellation)).ShouldBeTrue();
        switching = (await recordAsync())!;

        var positions = (await database.FetchProjectionPositionsAsync(_name, Cancellation))
            .Where(x => x.Sequence > 0 && !ShardLayout.IsFence(x.Sequence)).ToArray();
        var elsewhere = positions.Select(x => x with { Sequence = x.Sequence + 1 }).ToArray();
        var completed = switching with { State = ProjectionCopyState.Switched, SwitchId = null };

        var result = await storage.SwitchAsync(
            new ProjectionSwitchRequest(switching, completed, elsewhere, TimeSpan.FromSeconds(10)), Cancellation);

        result.Outcome.ShouldBe(ProjectionSwitchOutcome.Refused);
        result.Problems.ShouldNotBeEmpty();
        var after = (await recordAsync())!;
        after.State.ShouldBe(ProjectionCopyState.Switching);
        after.Revision.ShouldBe(switching.Revision);
        (await storage.ReadGenerationAsync(positions[0].Name, Cancellation)).ShouldBe(0);
        foreach (var stream in _streams) (await loadAsync<ComplianceWatchtower>(stream))!.Name.ShouldBe("old");
    }

    [Fact]
    public async Task a_record_is_only_changed_from_the_revision_it_has()
    {
        SkipUnlessSupported();
        await aStreamForEachAsync(1);
        await startCopyAsync();

        var storage = await theStorageAsync();
        var read = (await recordAsync())!;
        (await storage.TryUpdateAsync(read with { MaxGap = 5 }, Cancellation)).ShouldBeTrue();
        (await storage.TryUpdateAsync(read with { MaxGap = 6 }, Cancellation)).ShouldBeFalse();

        var stored = (await recordAsync())!;
        stored.MaxGap.ShouldBe(5);
        stored.Revision.ShouldBeGreaterThan(read.Revision);

        // And there is one copy at a time
        var second = (await Copies.StartAsync(_name, token: Cancellation)).Single();
        second.Succeeded.ShouldBeFalse();
        second.Problems.ShouldContain(x => x.Code == ProjectionCopyCodes.CopyExists);
    }
}
