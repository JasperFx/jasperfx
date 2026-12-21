using System.Diagnostics.Metrics;
using EventTests.Projections;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Daemon.HighWater;
using JasperFx.Events.Projections;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon.HighWater;

// jasperfx#1461: DaemonSettings.WakeupFactory gives each daemon (one per database) a wakeup of its own, which the
// daemon owns and disposes. The shared DaemonSettings.Wakeup keeps working as before and is never disposed by a daemon.
public class per_daemon_wakeup_tests
{
    private readonly WakeupGraph theSettings = new();

    private JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>> buildDaemon(
        IEventDatabase database)
    {
        var store = Substitute.For<IEventStore<FakeOperations, FakeSession>>();
        store.Meter.Returns(new Meter("tests.per-daemon-wakeup"));
        store.TimeProvider.Returns(TimeProvider.System);

        return new JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>>(
            store, database, new NulloLogger(), new StubDetector(database.DatabaseUri), theSettings);
    }

    private static IEventDatabase database(string identifier)
    {
        var database = Substitute.For<IEventDatabase>();
        database.Identifier.Returns(identifier);
        database.DatabaseUri.Returns(new Uri($"fake://{identifier}"));
        database.Tracker.Returns(new ShardStateTracker(new NulloLogger()));
        return database;
    }

    [Fact]
    public void a_daemon_disposes_the_wakeup_the_factory_built_for_it()
    {
        var built = new List<CountingWakeup>();
        theSettings.WakeupFactory = _ =>
        {
            var wakeup = new CountingWakeup();
            built.Add(wakeup);
            return wakeup;
        };

        var daemon = buildDaemon(database("db1"));
        built.Count.ShouldBe(1);
        built[0].Disposals.ShouldBe(0);

        daemon.Dispose();

        built[0].Disposals.ShouldBe(1);
    }

    [Fact]
    public void a_daemon_never_disposes_the_shared_wakeup()
    {
        var shared = new CountingWakeup();
        theSettings.Wakeup = shared;

        var one = buildDaemon(database("db1"));
        var two = buildDaemon(database("db2"));

        one.Dispose();
        two.Dispose();

        shared.Disposals.ShouldBe(0);
    }

    [Fact]
    public void a_factory_that_returns_null_falls_back_to_the_shared_wakeup_without_disposing_it()
    {
        var shared = new CountingWakeup();
        theSettings.Wakeup = shared;
        theSettings.WakeupFactory = _ => null;

        buildDaemon(database("db1")).Dispose();

        shared.Disposals.ShouldBe(0);
    }

    [Fact]
    public void two_databases_get_two_wakeups()
    {
        var built = new Dictionary<string, CountingWakeup>();
        theSettings.WakeupFactory = db =>
        {
            var wakeup = new CountingWakeup();
            built.Add(db.Identifier, wakeup);
            return wakeup;
        };

        var one = buildDaemon(database("db1"));
        var two = buildDaemon(database("db2"));

        built.Keys.OrderBy(x => x).ShouldBe(["db1", "db2"]);
        built["db1"].ShouldNotBeSameAs(built["db2"]);

        // Disposing one database's daemon leaves the other database's wakeup alone
        one.Dispose();
        built["db1"].Disposals.ShouldBe(1);
        built["db2"].Disposals.ShouldBe(0);

        two.Dispose();
        built["db2"].Disposals.ShouldBe(1);
    }

    [Fact]
    public async Task the_agent_waits_on_its_own_wakeup_rather_than_the_shared_one()
    {
        var shared = new CountingWakeup();
        var owned = new CountingWakeup();
        var settings = new DaemonSettings { Wakeup = shared };

        using var cancellation = new CancellationTokenSource();
        var detector = new StubDetector(new Uri("fake://db1"));
        var agent = new HighWaterAgent(new Meter("tests.per-daemon-wakeup.agent"), detector,
            new ShardStateTracker(new NulloLogger()), new NulloLogger(), settings, cancellation.Token, owned);

        await agent.StartAsync();
        await owned.Waited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await agent.StopAsync();
        agent.Dispose();

        shared.Waits.ShouldBe(0);
        shared.Disposals.ShouldBe(0);
        owned.Disposals.ShouldBe(1);
    }

    private sealed class CountingWakeup : IDaemonWakeup
    {
        private int _waits;

        public int Disposals { get; private set; }
        public int Waits => _waits;

        public TaskCompletionSource Waited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitAsync(TimeSpan timeout, CancellationToken token)
        {
            Interlocked.Increment(ref _waits);
            Waited.TrySetResult();
            return Task.Delay(TimeSpan.FromMilliseconds(50), token);
        }

        public void Dispose() => Disposals++;
    }

    private sealed class StubDetector(Uri databaseUri) : IHighWaterDetector
    {
        public Uri DatabaseUri { get; } = databaseUri;

        public Task<HighWaterStatistics> Detect(CancellationToken token)
            => Task.FromResult(new HighWaterStatistics());

        public Task<HighWaterStatistics> DetectInSafeZone(CancellationToken token) => Detect(token);
    }

    private sealed class WakeupGraph :
        ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession>
    {
        public WakeupGraph() : base(Substitute.For<IEventRegistry>(), "tests")
        {
        }

        protected override void onAddProjection(object projection)
        {
            // Nothing
        }
    }
}
