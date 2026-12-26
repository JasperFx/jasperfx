using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using EventTests.Projections;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Daemon.HighWater;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

/// <summary>
///     marten#6420: new versions of projections (V2) build on the same daemon as the versions that are served (V1). A
///     build can take days, so its pace has to be adjustable while it goes on, and it must not hold up what is served.
/// </summary>
public class BuildingBesideThePriorVersionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task raising_the_limit_reaches_the_shards_that_already_wait()
    {
        await using var harness = new Harness("A", "B", "C");
        harness.Daemon.MaxConcurrentSideEffectGateWarmupsPerDatabase = 1;
        await harness.StartAsync();

        await waitFor(() => harness.LoadingBuilds == 1, "one shard to build");
        await Task.Delay(250, TestContext.Current.CancellationToken);
        harness.LoadingBuilds.ShouldBe(1);

        harness.Daemon.MaxConcurrentSideEffectGateWarmupsPerDatabase = 3;

        await waitFor(() => harness.LoadingBuilds == 3, "the waiting shards to build too");
    }

    [Fact]
    public async Task lowering_the_limit_reaches_the_shards_that_already_build()
    {
        await using var harness = new Harness("A", "B", "C");
        harness.Daemon.MaxConcurrentSideEffectGateWarmupsPerDatabase = 3;
        await harness.StartAsync();
        await waitFor(() => harness.LoadingBuilds == 3, "all shards to build");

        harness.Daemon.MaxConcurrentSideEffectGateWarmupsPerDatabase = 1;

        // Every shard finishes the page it was on, and only one of them goes on with the next
        harness.ReleaseOnePageEach();
        await waitFor(() => harness.LoadingBuilds == 1, "two shards to pause");
        await Task.Delay(250, TestContext.Current.CancellationToken);
        harness.LoadingBuilds.ShouldBe(1);

        // And the others get their turn
        harness.ReleaseAllPages();
        await waitFor(() => harness.Builds.All(x => harness.ProgressFor(x) >= Harness.HighWater), "every shard to finish");
    }

    [Fact]
    public async Task the_version_that_is_served_loads_while_builds_would_use_every_slot()
    {
        await using var harness = new Harness("A", "B", "C");
        harness.Daemon.MaxConcurrentEventLoadsPerDatabase = 2;
        await harness.StartAsync();

        await waitFor(() => harness.LoadingBuilds > 0, "a shard to build");
        await Task.Delay(250, TestContext.Current.CancellationToken);

        // The pages of the builds are held, so without a slot of its own the served version would stand still
        harness.LoadingBuilds.ShouldBe(1);
        harness.Database.HighWater(Harness.HighWater + 10);
        await waitFor(() => harness.Served.All(x => harness.ProgressFor(x) == Harness.HighWater + 10),
            "the served versions to keep up");
    }

    [Theory]
    [InlineData(3, 1)]
    [InlineData(4, 2)]
    [InlineData(1, 1)]
    public async Task builds_use_at_most_half_of_the_connections_to_a_database(int connections, int expected)
    {
        // Fewer connections than the four loads and four writes that are allowed at once by default, so without this the
        // builds could have all of them
        await using var harness = new Harness(connections, "A", "B", "C");
        harness.Daemon.MaxConcurrentEventLoadsPerDatabase = 4;
        await harness.StartAsync();

        await waitFor(() => harness.LoadingBuilds == expected, "the builds to load");
        await Task.Delay(250, TestContext.Current.CancellationToken);
        harness.LoadingBuilds.ShouldBe(expected);

        harness.ReleaseAllPages();
        await waitFor(() => harness.Builds.All(x => harness.ProgressFor(x) >= Harness.HighWater), "every shard to finish");
    }

    [Fact]
    public async Task the_connections_bound_builds_without_a_limit_on_loads()
    {
        await using var harness = new Harness(3, "A", "B", "C");
        await harness.StartAsync();

        await waitFor(() => harness.LoadingBuilds > 0, "a shard to build");
        await Task.Delay(250, TestContext.Current.CancellationToken);
        harness.LoadingBuilds.ShouldBe(1);

        // They are not counted for the version that is served
        harness.Database.HighWater(Harness.HighWater + 10);
        await waitFor(() => harness.Served.All(x => harness.ProgressFor(x) == Harness.HighWater + 10),
            "the served versions to keep up");
    }

    [Fact]
    public async Task the_work_a_build_still_has_to_do_is_measured_per_version_and_not_per_shard()
    {
        var measured = new ConcurrentDictionary<string, long>();
        using var listener = new MeterListener();
        await using var harness = new Harness("A", "B");
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == harness.Store.Meter) l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (!instrument.IsObservable) return;
            measured[$"{instrument.Name} {string.Join(" ", tags.ToArray().Select(x => $"{x.Key}={x.Value}"))}"] = value;
        });
        listener.Start();

        await harness.StartAsync();
        await waitFor(() => harness.LoadingBuilds == 2, "both to build");
        listener.RecordObservableInstruments();

        measured.ShouldBe(new Dictionary<string, long>
        {
            ["store.projection.build.events_behind projection=A version=2"] = 1000,
            ["store.projection.build.events_behind projection=B version=2"] = 1000,
            ["store.projection.build.shards projection=A version=2"] = 1,
            ["store.projection.build.shards projection=B version=2"] = 1
        }, ignoreOrder: true);

        // Nothing is left to scale for once they are done. The versions stay visible, so that a dashboard shows zero
        harness.ReleaseAllPages();
        await waitFor(() => harness.Builds.All(x => harness.ProgressFor(x) >= Harness.HighWater), "both to finish");
        await waitFor(() =>
        {
            listener.RecordObservableInstruments();
            return measured.Values.All(x => x == 0);
        }, "zero to be measured");
    }

    private static async Task waitFor(Func<bool> condition, string description)
    {
        using var cancellation = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            if (cancellation.IsCancellationRequested) throw new TimeoutException($"Timed out waiting for {description}");
            await Task.Delay(20, CancellationToken.None);
        }
    }

    // A real daemon with, for every name, a served V1 that is up to date and a V2 that builds. The pages of V2 are held
    // until the test releases them.
    internal sealed class Harness : IAsyncDisposable
    {
        public const long HighWater = 1000;

        private readonly ConcurrentDictionary<string, long> _progress = new();
        private readonly PagesOf _pages = new();

        public Harness(params string[] names) : this(null, names)
        {
        }

        public Harness(int? connections, params string[] names)
        {
            Served = names.Select(x => $"{x}:All").ToArray();
            Builds = names.Select(x => $"{x}:V2:All").ToArray();
            foreach (var name in Served) _progress[name] = HighWater;

            Store = Substitute.For<IEventStore<FakeOperations, FakeSession>>();
            Store.Meter.Returns(new Meter("tests"));
            Store.MetricsPrefix.Returns("store");
            Store.TimeProvider.Returns(TimeProvider.System);
            Store.AutoCreateSchemaObjects.Returns(AutoCreate.None);
            Store.ContinuousErrors.Returns(new ErrorHandlingOptions());
            Store.RebuildErrors.Returns(new ErrorHandlingOptions());
            Store.BuildEventLoader(Arg.Any<IEventDatabase>(), Arg.Any<ILogger>(), Arg.Any<EventFilterable>(),
                Arg.Any<AsyncOptions>(), Arg.Any<ShardName>()).Returns(x => new Loader(_pages, x.Arg<ShardName>().Version == 2));
            var shards = names.SelectMany(x => new[] { shard(x, 1), shard(x, 2) }).ToArray();
            Store.AllShards().Returns(shards);
            Store.ProjectionBuildSlots.Returns((IProjectionBuildSlotStorage?)null);

            var tracker = new ShardStateTracker(new NulloLogger());
            var database = Substitute.For<IEventDatabase>();
            database.Identifier.Returns("db1");
            database.DatabaseUri.Returns(new Uri("fake://server/db1"));
            database.Tracker.Returns(tracker);
            database.MaxConnections.Returns(connections);
            database.ProjectionProgressFor(Arg.Any<ShardName>(), Arg.Any<CancellationToken>())
                .Returns(x => Task.FromResult(ProgressFor(x.Arg<ShardName>().Identity)));
            database.AllProjectionProgress(Arg.Any<CancellationToken>()).Returns(_ =>
                Task.FromResult<IReadOnlyList<ShardState>>(_progress.Select(x => new ShardState(x.Key, x.Value)).ToList()));
            Database = new Detector(tracker);

            Daemon = new JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>>(
                Store, database, new NulloLogger(), Database, new Graph { MaxConcurrentEventLoadsPerDatabase = 0 });
        }

        public IEventStore<FakeOperations, FakeSession> Store { get; }
        public JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>> Daemon { get; }
        public Detector Database { get; }
        public string[] Served { get; }
        public string[] Builds { get; }

        public int LoadingBuilds => _pages.Held;

        public long ProgressFor(string identity) => _progress.GetValueOrDefault(identity);

        public Task StartAsync() => Daemon.StartAllAsync().WaitAsync(Timeout);

        public void ReleaseOnePageEach() => _pages.ReleaseHeld();
        public void ReleaseAllPages() => _pages.ReleaseAll();

        public async ValueTask DisposeAsync()
        {
            _pages.ReleaseAll();
            await Daemon.StopAllAsync();
            Daemon.Dispose();
        }

        private AsyncShard<FakeOperations, FakeSession> shard(string name, uint version)
        {
            var shardName = ShardName.Compose(name, version: version);
            return new AsyncShard<FakeOperations, FakeSession>(new AsyncOptions { BatchSize = 100, MaximumHopperSize = 100 },
                ShardRole.Projection, shardName, new Factory(this, shardName), new EventFilterable())
            {
                PriorVersion = version == 2 ? 1 : null
            };
        }

        private sealed class Factory(Harness harness, ShardName name) : ISubscriptionFactory<FakeOperations, FakeSession>
        {
            public ISubscriptionExecution BuildExecution(IEventStore<FakeOperations, FakeSession> store,
                IEventDatabase database, ILoggerFactory loggerFactory, ShardName shardName) => new Execution(harness, name);

            public ISubscriptionExecution BuildExecution(IEventStore<FakeOperations, FakeSession> store,
                IEventDatabase database, ILogger logger, ShardName shardName) => new Execution(harness, name);
        }

        private sealed class Execution(Harness harness, ShardName name) : ISubscriptionExecution
        {
            public ShardName ShardName => name;
            public ShardExecutionMode Mode { get; set; } = ShardExecutionMode.Continuous;

            public ValueTask EnqueueAsync(EventPage page, ISubscriptionAgent agent)
            {
                harness._progress[name.Identity] = page.Ceiling;
                return agent.MarkSuccessAsync(page.Ceiling);
            }

            public Task StopAndDrainAsync(CancellationToken token) => Task.CompletedTask;
            public Task HardStopAsync() => Task.CompletedTask;

            public bool TryBuildReplayExecutor([NotNullWhen(true)] out IReplayExecutor? executor)
            {
                executor = null;
                return false;
            }

            public Task ProcessImmediatelyAsync(SubscriptionAgent agent, EventPage events, CancellationToken cancellation) =>
                Task.CompletedTask;

            public Task ProcessRangeAsync(EventRange range) => Task.CompletedTask;

            public bool TryGetAggregateCache<TId, TDoc>([NotNullWhen(true)] out IAggregateCaching<TId, TDoc>? caching)
            {
                caching = null;
                return false;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class PagesOf
    {
        private readonly object _lock = new();
        private readonly List<TaskCompletionSource> _held = [];
        private bool _open;

        public int Held
        {
            get { lock (_lock) return _held.Count; }
        }

        public async Task HoldAsync(CancellationToken token)
        {
            TaskCompletionSource page;
            lock (_lock)
            {
                if (_open) return;
                _held.Add(page = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            }

            try
            {
                await page.Task.WaitAsync(token);
            }
            finally
            {
                lock (_lock) _held.Remove(page);
            }
        }

        public void ReleaseHeld()
        {
            lock (_lock)
            {
                foreach (var page in _held) page.TrySetResult();
                _held.Clear();
            }
        }

        public void ReleaseAll()
        {
            lock (_lock) _open = true;
            ReleaseHeld();
        }
    }

    private sealed class Loader(PagesOf pages, bool builds) : IEventLoader
    {
        public async Task<EventPage> LoadAsync(EventRequest request, CancellationToken token)
        {
            if (builds) await pages.HoldAsync(token);

            var page = new EventPage(request.Floor);
            var target = Math.Min(request.Floor + request.BatchSize, request.HighWater);
            for (var sequence = request.Floor + 1; sequence <= target; sequence++)
            {
                page.Add(new Event<AEvent>(new AEvent()) { Sequence = sequence });
            }

            page.CalculateCeiling(request.BatchSize, request.HighWater);
            return page;
        }
    }

    private sealed class Graph() :
        ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession>(Substitute.For<IEventRegistry>(),
            "tests")
    {
        protected override void onAddProjection(object projection)
        {
        }
    }

    internal sealed class Detector(ShardStateTracker tracker) : IHighWaterDetector
    {
        private long _mark = Harness.HighWater;

        public Uri DatabaseUri { get; } = new("fake://server/db1");
        public bool SupportsTenantPartitioning => false;

        public void HighWater(long mark)
        {
            _mark = mark;
            _ = tracker.MarkHighWaterAsync(mark);
        }

        public Task<HighWaterStatistics> Detect(CancellationToken token) => Task.FromResult(new HighWaterStatistics
        {
            CurrentMark = _mark, LastMark = _mark, HighestSequence = _mark
        });

        public Task<HighWaterStatistics> DetectInSafeZone(CancellationToken token) => Detect(token);

        public Task<HighWaterVector> DetectForTenantsAsync(IReadOnlyCollection<string> tenantIds, CancellationToken token) =>
            throw new NotSupportedException();

        public Task<HighWaterVector> DetectInSafeZoneForTenantsAsync(IReadOnlyCollection<string> tenantIds,
            CancellationToken token) => throw new NotSupportedException();
    }
}
