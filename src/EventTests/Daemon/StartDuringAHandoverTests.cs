using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using EventTests.Projections;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Daemon.HighWater;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

/// <summary>
///     marten#6420: a handover stops the shards of both versions for a moment. Whatever looks after the shards of a cluster
///     sees one that stopped without an error, and starts it again before the handover is done.
/// </summary>
public class StartDuringAHandoverTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly ShardName Prior = ShardName.Compose("Trips", version: 52);
    private static readonly ShardName Next = ShardName.Compose("Trips", version: 53);

    private readonly ConcurrentDictionary<string, ProjectionPosition> _rows = new();
    private readonly TaskCompletionSource _moving = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _mayMove = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task a_shard_that_is_started_in_the_middle_of_it_knows_who_has_the_side_effects_after_it()
    {
        var token = TestContext.Current.CancellationToken;
        _rows[Prior.Identity] = new ProjectionPosition(Prior, 0);
        _rows[Next.Identity] = new ProjectionPosition(Next, 0);

        var storage = new InMemoryProjectionRolloutStorage();
        await storage.WriteAsync(
            [new ProjectionRolloutRecord("Trips", 53, ProjectionRolloutRecord.StoreScope, "Promoted") { PriorVersion = 52 }], token);

        var daemon = buildDaemon(storage);
        await daemon.StartAgentAsync(Prior, token).WaitAsync(Patience, token);

        // Both versions are at the start, so the new one gets the side effects right away
        await _moving.Task.WaitAsync(Patience, token);
        var starting = daemon.StartAgentAsync(Prior, token);
        await Task.Delay(100, token);
        starting.IsCompleted.ShouldBeFalse();
        _mayMove.SetResult();

        // Its first page would be refused with the epoch from before
        var agent = (await starting.WaitAsync(Patience, token)).ShouldBeOfType<SubscriptionAgent>();
        agent.SideEffects.ShouldNotBeNull().Epoch.ShouldBe(1);
        agent.SideEffects.Silent.ShouldBeTrue();

        await daemon.StopAllAsync();
    }

    private async Task<bool> moveAsync(SideEffectMove move)
    {
        _moving.TrySetResult();
        await _mayMove.Task;
        if (move.Apply(_rows[move.From.Identity], _rows[move.To.Identity]) is not { } moved) return false;

        _rows[move.From.Identity] = moved.From;
        _rows[move.To.Identity] = moved.To;
        return true;
    }

    private JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>> buildDaemon(
        IProjectionRolloutStorage storage)
    {
        var store = Substitute.For<IEventStore<FakeOperations, FakeSession>>();
        store.Meter.Returns(new Meter("tests"));
        store.TimeProvider.Returns(TimeProvider.System);
        store.AutoCreateSchemaObjects.Returns(AutoCreate.None);
        store.ContinuousErrors.Returns(new ErrorHandlingOptions());
        store.RebuildErrors.Returns(new ErrorHandlingOptions());

        var shards = new[] { shard(Prior, null), shard(Next, 52) };
        store.AllShards().Returns(shards);

        var database = Substitute.For<IEventDatabase>();
        database.Identifier.Returns("db1");
        database.DatabaseUri.Returns(new Uri("fake://db1"));
        database.Tracker.Returns(new ShardStateTracker(new NulloLogger()));
        database.FetchProjectionPositionsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<ProjectionPosition>>(_rows.Values.ToArray()));
        database.TryMoveSideEffectsAsync(Arg.Any<SideEffectMove>(), Arg.Any<CancellationToken>())
            .Returns(x => moveAsync(x.Arg<SideEffectMove>()));
        store.AllDatabases().Returns(ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([database]));

        var rollouts = ProjectionRollouts.For(store, storage, new NulloLogger());
        store.ProjectionRollouts.Returns(rollouts);

        var detector = Substitute.For<IHighWaterDetector>();
        detector.DatabaseUri.Returns(new Uri("fake://db1"));
        detector.Detect(Arg.Any<CancellationToken>()).Returns(new HighWaterStatistics());
        detector.DetectInSafeZone(Arg.Any<CancellationToken>()).Returns(new HighWaterStatistics());

        return new JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>>(
            store, database, new NulloLogger(), detector, new CrossProductRebuildCapTests.FakeProjectionGraph());
    }

    private static AsyncShard<FakeOperations, FakeSession> shard(ShardName name, uint? prior)
    {
        var execution = Substitute.For<ISubscriptionExecution>();
        execution.ShardName.Returns(name);
        var factory = Substitute.For<ISubscriptionFactory<FakeOperations, FakeSession>>();
        factory.BuildExecution(null!, null!, Arg.Any<ILogger>(), null!).ReturnsForAnyArgs(execution);
        factory.BuildExecution(null!, null!, Arg.Any<ILoggerFactory>(), null!).ReturnsForAnyArgs(execution);
        return new AsyncShard<FakeOperations, FakeSession>(new AsyncOptions(), ShardRole.Projection, name, factory,
            new EventFilterable()) { PriorVersion = prior };
    }
}
