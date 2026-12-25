using System.Diagnostics.Metrics;
using EventTests.Projections;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Daemon.HighWater;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using static EventTests.Daemon.CrossProductRebuildCapTests;

namespace EventTests.Daemon;

// The daemon's agent registry is an ImHashMap, and Remove on that map can lose other entries (jasperfx#640 found the
// same in RecentlyUsedCache). StopAgentAsync then does not find an agent that is still running and returns without
// stopping it.
public class StoppingManyAgentsTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    // The shape of the map depends on the order of the hash codes only, and string hash codes differ in every process.
    // These are ranks in that order, so the map gets the same shape on every run.
    private static readonly int[] StartOrder = [11, 9, 1, 6, 3, 2, 8, 10, 7, 5, 4];
    private static readonly int[] StoppedFirst = [10, 11];

    private readonly ShardName[] _byHashCode = Enumerable.Range(1, StartOrder.Length)
        .Select(i => new ShardName($"Proj{i}"))
        .OrderBy(name => name.Identity.GetHashCode())
        .ToArray();

    [Fact]
    public async Task stopping_some_agents_keeps_the_others_registered()
    {
        await using var harness = new Harness(_byHashCode);
        await startAsync(harness);

        foreach (var rank in StoppedFirst)
        {
            await stopAsync(harness, rank);
        }

        harness.Daemon.CurrentAgents().Select(x => x.Name.Identity)
            .ShouldBe(StartOrder.Except(StoppedFirst).Select(rank => nameOf(rank).Identity), ignoreOrder: true);
    }

    [Fact]
    public async Task stopping_every_agent_by_name_leaves_none_running()
    {
        await using var harness = new Harness(_byHashCode);
        var agents = await startAsync(harness);

        foreach (var rank in StoppedFirst.Concat(StartOrder.Except(StoppedFirst)))
        {
            await stopAsync(harness, rank);
        }

        agents.Where(x => x.Status == AgentStatus.Running).Select(x => x.Name.Identity).ShouldBeEmpty();
    }

    private ShardName nameOf(int rank) => _byHashCode[rank - 1];

    private async Task<List<ISubscriptionAgent>> startAsync(Harness harness)
    {
        var agents = new List<ISubscriptionAgent>();
        foreach (var rank in StartOrder)
        {
            agents.Add(await harness.Daemon.StartAgentAsync(nameOf(rank), TestContext.Current.CancellationToken));
        }

        agents.ShouldAllBe(x => x.Status == AgentStatus.Running);
        harness.Daemon.CurrentAgents().Count.ShouldBe(StartOrder.Length);

        return agents;
    }

    private Task stopAsync(Harness harness, int rank) =>
        harness.Daemon.StopAgentAsync(nameOf(rank).Identity)
            .WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

    private sealed class Harness : IAsyncDisposable
    {
        public Harness(IEnumerable<ShardName> names)
        {
            var store = Substitute.For<IEventStore<FakeOperations, FakeSession>>();
            store.Meter.Returns(new Meter("tests"));
            store.TimeProvider.Returns(TimeProvider.System);
            store.AutoCreateSchemaObjects.Returns(AutoCreate.None);
            store.ContinuousErrors.Returns(new ErrorHandlingOptions());
            store.RebuildErrors.Returns(new ErrorHandlingOptions());

            var loader = new GatedInstrumentedLoader(gated: false);
            store.BuildEventLoader(Arg.Any<IEventDatabase>(), Arg.Any<ILogger>(), Arg.Any<EventFilterable>(),
                Arg.Any<AsyncOptions>()).Returns(loader);
            store.BuildEventLoader(Arg.Any<IEventDatabase>(), Arg.Any<ILogger>(), Arg.Any<EventFilterable>(),
                Arg.Any<AsyncOptions>(), Arg.Any<ShardName>()).Returns(loader);

            var shards = names.Select(name => new AsyncShard<FakeOperations, FakeSession>(new AsyncOptions(),
                ShardRole.Projection, name, new CompletingSubscriptionFactory(), new EventFilterable())).ToArray();
            store.AllShards().Returns(shards);

            var database = Substitute.For<IEventDatabase>();
            database.Identifier.Returns("db1");
            database.DatabaseUri.Returns(new Uri("fake://db1"));
            database.Tracker.Returns(new ShardStateTracker(NullLogger.Instance));

            Daemon = new JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>>(
                store, database, NullLogger.Instance, new Detector(), new FakeProjectionGraph());
        }

        public JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>> Daemon { get; }

        public async ValueTask DisposeAsync()
        {
            await Daemon.StopAllAsync();
            Daemon.Dispose();
        }
    }

    private sealed class Detector : IHighWaterDetector
    {
        public Uri DatabaseUri { get; } = new("fake://db1");

        public Task<HighWaterStatistics> Detect(CancellationToken token)
            => Task.FromResult(new HighWaterStatistics { CurrentMark = 10, HighestSequence = 10, LastMark = 0 });

        public Task<HighWaterStatistics> DetectInSafeZone(CancellationToken token) => Detect(token);
    }
}
