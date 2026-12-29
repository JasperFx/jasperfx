using System.Collections.Concurrent;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.Projections;
using Shouldly;

namespace InMemoryEventStoreTests;

/// <summary>
/// marten#6006: the two steps the daemon gives an event store, <c>BeforeShardStartAsync</c> and
/// <c>AfterProjectionRebuiltAsync</c>, over the real daemon and a real store. A store that tracks projection
/// definitions compares the running definition at the first and records it at the second.
/// </summary>
public class store_steps_around_a_shard_start_and_a_rebuild : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly List<Guid> theStreams = new();
    private readonly SteppedStore theStore = new();
    private IProjectionDaemon theDaemon = null!;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var stream in theStreams) FlakyFaults.Forget(stream);

        await theDaemon.StopAllAsync();
        theDaemon.Dispose();
    }

    // The store's own steps, re-implemented on a subclass. The daemon calls them through the interface.
    private sealed class SteppedStore : InMemoryDocumentStore,
        IEventStore<IInMemoryDocumentSession, IInMemoryQuerySession>
    {
        public ConcurrentQueue<(string Database, string Shard, ShardExecutionMode Mode)> Starts { get; } = new();
        public ConcurrentQueue<(string Database, string Projection, string? Tenant)> Rebuilt { get; } = new();

        public Func<ShardName, Exception?>? RefuseStart { get; set; }
        public Exception? FailAfterRebuild { get; set; }

        Task IEventStore<IInMemoryDocumentSession, IInMemoryQuerySession>.BeforeShardStartAsync(
            IEventDatabase database, ShardName name, ShardExecutionMode mode, CancellationToken token)
        {
            Starts.Enqueue((database.Identifier, name.Identity, mode));
            return RefuseStart?.Invoke(name) is { } refusal ? Task.FromException(refusal) : Task.CompletedTask;
        }

        Task IEventStore<IInMemoryDocumentSession, IInMemoryQuerySession>.AfterProjectionRebuiltAsync(
            IEventDatabase database, string projectionName, string? tenantId, CancellationToken token)
        {
            Rebuilt.Enqueue((database.Identifier, projectionName, tenantId));
            return FailAfterRebuild == null ? Task.CompletedTask : Task.FromException(FailAfterRebuild);
        }
    }

    private async Task<Guid[]> aStoreAsync(int streams, RebuildStrategy strategy = RebuildStrategy.BySequence,
        Action<AsyncOptions>? options = null, bool withASecondProjection = false)
    {
        theStore.Events.AddEventType(typeof(Flaky));
        theStore.Projections.DefaultRebuildStrategy = strategy;
        theStore.Projections.Snapshot<FlakyTally>(SnapshotLifecycle.Async);
        options?.Invoke(theStore.Projections.All.OfType<ProjectionBase>().Single().Options);

        if (withASecondProjection)
        {
            theStore.Projections.Add(new FlakyEventProjection(), ProjectionLifecycle.Async);
        }

        var ids = Enumerable.Range(0, streams).Select(_ => Guid.NewGuid()).ToArray();
        theStreams.AddRange(ids);
        foreach (var id in ids)
        {
            await using var session = theStore.LightweightSession();
            session.Events.Append(id, new Flaky());
            await session.SaveChangesAsync(Cancellation);
        }

        theDaemon = await theStore.BuildProjectionDaemonAsync();
        return ids;
    }

    private ShardName theShard => theStore.AllShards().Single(x => x.Name.Name == nameof(FlakyTally)).Name;

    // FlakyEvents, which sorts before FlakyTally
    private ShardName theOtherShard => theStore.AllShards().Single(x => x.Name.Name == "FlakyEvents").Name;

    private IEventDatabase theDatabase => theStore.AllDatabases().GetAwaiter().GetResult().Single();

    private Task rebuildAsync(TimeSpan? timeout = null)
        => theDaemon.RebuildProjectionAsync<FlakyTally>(timeout ?? Timeout, Cancellation);

    // ---- Before a shard starts ----

    [Fact]
    public async Task the_store_is_asked_before_each_shard_starts()
    {
        await aStoreAsync(1, withASecondProjection: true);

        await theDaemon.StartAllAsync();

        theStore.Starts.OrderBy(x => x.Shard).ShouldBe([
            (theDatabase.Identifier, theOtherShard.Identity, ShardExecutionMode.Continuous),
            (theDatabase.Identifier, theShard.Identity, ShardExecutionMode.Continuous)
        ]);
    }

    [Fact]
    public async Task a_store_that_throws_fails_the_start_of_that_shard_alone()
    {
        await aStoreAsync(1, withASecondProjection: true);
        theStore.RefuseStart = name => name.Name == nameof(FlakyTally)
            ? new InvalidOperationException("the definition of this projection changed")
            : null;

        await theDaemon.StartAllAsync();

        // The other shard runs
        theDaemon.CurrentAgents().Select(x => x.Name.Identity).ShouldBe([theOtherShard.Identity]);

        // And a start by name carries the store's exception as its cause
        var failure = await Should.ThrowAsync<ShardStartException>(() => theDaemon.StartAgentAsync(theShard, Cancellation));
        failure.InnerException.ShouldBeOfType<InvalidOperationException>()
            .Message.ShouldBe("the definition of this projection changed");

        // Once the store lets it through, the shard starts
        theStore.RefuseStart = null;
        await theDaemon.StartAgentAsync(theShard, Cancellation);
        theDaemon.CurrentAgents().Select(x => x.Name.Identity).OrderBy(x => x)
            .ShouldBe([theOtherShard.Identity, theShard.Identity]);
    }

    [Fact]
    public async Task a_shard_refused_for_an_unfinished_rebuild_never_reaches_the_store()
    {
        var ids = await aStoreAsync(2, RebuildStrategy.ByIdentity, x => x.RebuildByIdentityPageSize = 1);
        theStore.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
        FlakyFaults.Fail(ids[0], 1, () => new InvalidOperationException("a bug in the projection"));
        await Should.ThrowAsync<Exception>(() => rebuildAsync());

        (await Should.ThrowAsync<ShardStartException>(() => theDaemon.StartAgentAsync(theShard, Cancellation)))
            .Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);
        await theDaemon.StartAllAsync();

        theStore.Starts.ShouldBeEmpty();
    }

    // ---- After a rebuild ----

    [Theory]
    [InlineData(RebuildStrategy.BySequence)]
    [InlineData(RebuildStrategy.ByIdentity)]
    public async Task a_finished_rebuild_is_reported_once(RebuildStrategy strategy)
    {
        await aStoreAsync(3, strategy);

        await rebuildAsync();

        theStore.Rebuilt.ShouldBe([(theDatabase.Identifier, nameof(FlakyTally), null)]);

        // The replay of a rebuild is not a shard start
        theStore.Starts.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(RebuildStrategy.BySequence)]
    [InlineData(RebuildStrategy.ByIdentity)]
    public async Task a_rebuild_that_fails_is_not_reported(RebuildStrategy strategy)
    {
        var ids = await aStoreAsync(3, strategy);
        theStore.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
        FlakyFaults.Fail(ids[1], 1, () => new InvalidOperationException("a bug in the projection"));

        await Should.ThrowAsync<Exception>(() => rebuildAsync());

        theStore.Rebuilt.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_rebuild_that_runs_out_of_time_is_not_reported_and_the_resume_that_finishes_it_is()
    {
        var ids = await aStoreAsync(3, RebuildStrategy.ByIdentity, x =>
        {
            x.RebuildByIdentityPageSize = 1;
            x.BatchSize = 1;
        });
        theStore.RebuildErrors.ApplyErrors = ProjectionErrorAction.Skip;
        foreach (var id in ids)
        {
            FlakyFaults.Fail(id, 1, () =>
            {
                Thread.Sleep(700);
                return new InvalidOperationException("slow, then skipped");
            });
        }

        await Should.ThrowAsync<TimeoutException>(() => rebuildAsync(TimeSpan.FromMilliseconds(300)));
        theStore.Rebuilt.ShouldBeEmpty();

        await theDaemon.ResumeRebuildAsync(nameof(FlakyTally), null, Timeout, Cancellation);

        theStore.Rebuilt.ShouldBe([(theDatabase.Identifier, nameof(FlakyTally), null)]);
    }

    [Fact]
    public async Task an_abandoned_rebuild_is_not_reported()
    {
        var ids = await aStoreAsync(2, RebuildStrategy.ByIdentity, x => x.RebuildByIdentityPageSize = 1);
        theStore.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
        FlakyFaults.Fail(ids[0], 1, () => new InvalidOperationException("a bug in the projection"));
        await Should.ThrowAsync<Exception>(() => rebuildAsync());

        await theDaemon.AbandonRebuildAsync(nameof(FlakyTally), null, Cancellation);

        theStore.Rebuilt.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_rebuild_over_a_store_without_events_did_nothing_and_is_not_reported()
    {
        await aStoreAsync(0);

        await rebuildAsync();

        theStore.Rebuilt.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_store_whose_step_fails_does_not_fail_the_rebuild()
    {
        var ids = await aStoreAsync(2);
        theStore.FailAfterRebuild = new InvalidOperationException("the definitions table is gone");

        await rebuildAsync();

        theStore.Rebuilt.Count.ShouldBe(1);
        await using var query = theStore.QuerySession();
        (await query.LoadAsync<FlakyTally>(ids[0], Cancellation)).ShouldNotBeNull().Applied.ShouldBe(1);
    }
}
