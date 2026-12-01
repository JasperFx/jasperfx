using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.Projections;
using Shouldly;

namespace InMemoryEventStoreTests;

/// <summary>
/// jasperfx#1325: a shard's agent records a batch as committed only once the batch's post-commit work returns, but
/// the batch's progression is already committed by then. A per-identity rebuild asked for in between, by a caller that
/// saw the shard caught up in the database, was refused with ShardHasNeverCommitted when that batch was the shard's
/// first. The store's after-commit hook holds the daemon in that window here.
/// </summary>
public class rebuilding_an_identity_before_the_first_commit_is_recorded : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly InMemoryDocumentStore theStore = new();

    // True fails the held batch once it is released
    private readonly TaskCompletionSource<bool> theRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private InMemoryEventDatabase theDatabase = null!;
    private IProjectionDaemon theDaemon = null!;
    private ShardName theShardName = null!;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        theStore.Events.AddEventType(typeof(Tallied));
        theStore.Projections.Snapshot<RebuildTally>(SnapshotLifecycle.Async);
        theShardName = theStore.AllShards().Single().Name;

        theDatabase = (InMemoryEventDatabase)(await theStore.AllDatabases()).Single();

        theDaemon = await theStore.BuildProjectionDaemonAsync();
        await theDaemon.StartAllAsync();
    }

    public async ValueTask DisposeAsync()
    {
        // Never leave the daemon held, whatever the test did
        theStore.ProjectionBatchCommitted = null;
        theRelease.TrySetResult(false);

        await theDaemon.StopAllAsync();
        theDaemon.Dispose();
    }

    // Appends the shard's first events and holds the daemon after their batch commits, before the agent records it
    private async Task<Guid> holdTheFirstBatchAfterItsCommitAsync()
    {
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        theStore.ProjectionBatchCommitted = async _ =>
        {
            theStore.ProjectionBatchCommitted = null;
            committed.TrySetResult();

            if (await theRelease.Task)
            {
                throw new InvalidOperationException("The held batch's post-commit work failed");
            }
        };

        var id = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<RebuildTally>(id, new Tallied(), new Tallied(), new Tallied());
            await session.SaveChangesAsync(Cancellation);
        }

        await committed.Task.WaitAsync(Timeout, Cancellation);

        // The window: the database says the shard is caught up, and the agent has not recorded a commit yet
        (await theDatabase.ProjectionProgressFor(theShardName, Cancellation))
            .ShouldBe(theStore.HighestEventSequence());

        return id;
    }

    private async Task<Task<IdentityRebuildResult>> rebuildInTheWindowAsync(Guid id)
    {
        var rebuilding = theDaemon.RebuildIdentityAsync(theShardName.Name, null, id, Cancellation);

        // Before jasperfx#1325 the shard's command loop refused it as soon as it took it
        await Task.WhenAny(rebuilding, Task.Delay(500, Cancellation));
        rebuilding.IsCompleted.ShouldBeFalse(rebuilding.Exception?.InnerException?.Message);

        return rebuilding;
    }

    [Fact]
    public async Task the_rebuild_waits_for_the_first_commit_instead_of_being_refused()
    {
        var id = await holdTheFirstBatchAfterItsCommitAsync();

        // Corrupt what the first batch wrote, so the rebuild visibly re-folds it
        await using (var session = theStore.LightweightSession())
        {
            session.Store(new RebuildTally { Id = id, Count = 999, Sequences = [-1] });
            await session.SaveChangesAsync(Cancellation);
        }

        var rebuilding = await rebuildInTheWindowAsync(id);

        theRelease.SetResult(false);

        var result = await rebuilding.WaitAsync(Timeout, Cancellation);
        result.BoundCeiling.ShouldBeGreaterThanOrEqualTo(theStore.HighestEventSequence());

        await using var query = theStore.QuerySession();
        var expected = (await query.Events.FetchStreamAsync(id, token: Cancellation)).Select(x => x.Sequence).ToList();
        var tally = (await query.LoadAsync<RebuildTally>(id, Cancellation)).ShouldNotBeNull();
        tally.Sequences.ShouldBe(expected);
        tally.Count.ShouldBe(3);
    }

    [Fact]
    public async Task a_waiting_rebuild_is_refused_when_the_first_batch_fails()
    {
        var id = await holdTheFirstBatchAfterItsCommitAsync();
        var rebuilding = await rebuildInTheWindowAsync(id);

        theRelease.SetResult(true);

        var refused = await Should.ThrowAsync<IdentityRebuildRefusedException>(() =>
            rebuilding.WaitAsync(Timeout, Cancellation));
        refused.Reason.ShouldBe(IdentityRebuildRefusal.ShardStopped);
    }

    [Fact]
    public async Task a_waiting_rebuild_is_refused_when_the_shard_stops()
    {
        var id = await holdTheFirstBatchAfterItsCommitAsync();
        var rebuilding = await rebuildInTheWindowAsync(id);

        // The stop drains the held batch, so it can't finish until the batch is released
        var stopping = theDaemon.StopAgentAsync(theShardName);

        var refused = await Should.ThrowAsync<IdentityRebuildRefusedException>(() =>
            rebuilding.WaitAsync(Timeout, Cancellation));
        refused.Reason.ShouldBe(IdentityRebuildRefusal.ShardStopped);

        theRelease.SetResult(false);
        await stopping.WaitAsync(Timeout, Cancellation);
    }
}
