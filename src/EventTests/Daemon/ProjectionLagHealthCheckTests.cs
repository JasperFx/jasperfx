using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

/// <summary>
/// jasperfx#1359: the projection-lag health check lifted out of Marten, Polecat and Fisher. The progression rows are
/// set by hand, so a lagging shard stays exactly where it was put. The behaviour pinned here is Marten's after
/// marten#6189; the same behaviour against a real store and daemon is <c>ProjectionLagHealthCheckCompliance</c>.
/// </summary>
public class ProjectionLagHealthCheckTests
{
    private const int MaxEventLag = 10;
    private static readonly TimeSpan MaxSameLagTime = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));

    private static ISubscriptionSource projection(string name, ProjectionLifecycle lifecycle = ProjectionLifecycle.Async,
        uint version = 1)
    {
        var source = Substitute.For<ISubscriptionSource>();
        source.Name.Returns(name);
        source.Version.Returns(version);
        source.Lifecycle.Returns(lifecycle);
        source.ShardNames().Returns([ShardName.Compose(name, version: version)]);
        return source;
    }

    [Fact]
    public async Task a_version_that_builds_behind_a_kept_prior_version_may_lag()
    {
        // marten#6420: nobody reads version 2 yet, and everybody reads version 1
        var source = projection("Trip", version: 2);
        source.PriorVersion.Returns(1u);

        async Task<HealthStatus> statusWith(long prior, long current)
        {
            var check = checkFor([source], new ProjectionLagHealthCheckSettings(MaxEventLag), new Database()
                .Row("HighWaterMark", 1000).Row("Trip:All", prior).Row("Trip:V2:All", current));
            return (await check.CheckHealthAsync(new HealthCheckContext(), Token)).Status;
        }

        (await statusWith(prior: 1000, current: 5)).ShouldBe(HealthStatus.Healthy);
        (await statusWith(prior: 5, current: 1000)).ShouldBe(HealthStatus.Unhealthy);
    }

    private sealed class Database
    {
        private readonly Dictionary<string, long> _rows = new();

        public Database(string identifier = "main")
        {
            Instance = Substitute.For<IEventDatabase>();
            Instance.Identifier.Returns(identifier);
            Instance.AllProjectionProgress(Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<ShardState>>(
                    _rows.Select(x => new ShardState(x.Key, x.Value)).ToList()));
        }

        public IEventDatabase Instance { get; }

        public Database Row(string name, long sequence)
        {
            _rows[name] = sequence;
            return this;
        }
    }

    private ProjectionLagHealthCheck checkFor(IEnumerable<ISubscriptionSource> projections,
        ProjectionLagHealthCheckSettings settings, params Database[] databases)
        => new(projections, () => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>(
            databases.Select(x => x.Instance).ToList()), settings, _time);

    private ProjectionLagHealthCheck checkFor(params Database[] databases)
        => checkFor([projection("Trip"), projection("Tally")], new ProjectionLagHealthCheckSettings(MaxEventLag),
            databases);

    private ProjectionLagHealthCheck timedCheckFor(params Database[] databases)
        => checkFor([projection("Trip"), projection("Tally")],
            new ProjectionLagHealthCheckSettings(MaxEventLag, MaxSameLagTime), databases);

    private static async Task<HealthCheckResult> probe(IHealthCheck check)
        => await check.CheckHealthAsync(new HealthCheckContext(), Token);

    private static string lagging(params string[] shards)
        => $"Unhealthy: Async projection sequence is more than {MaxEventLag} events behind for projection(s): {string.Join(", ", shards)}";

    private static string laggingTooLong(params string[] shards)
        => $"Unhealthy: Async projection sequence is more than {MaxEventLag} events behind with same sequence for more than 00:00:30 for projection(s): {string.Join(", ", shards)}";

    [Fact]
    public async Task healthy_while_every_shard_keeps_up()
    {
        var result = await probe(checkFor(new Database()
            .Row("HighWaterMark", 100).Row("Trip:All", 100).Row("Tally:All", 95)));

        result.Status.ShouldBe(HealthStatus.Healthy);
        result.Description.ShouldBe("Healthy");
        result.Data.ShouldBeEmpty();
    }

    [Fact]
    public async Task healthy_before_there_is_a_high_water_mark()
    {
        (await probe(checkFor(new Database().Row("Trip:All", 0)))).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task healthy_one_event_short_of_the_lag()
    {
        var result = await probe(checkFor(new Database()
            .Row("HighWaterMark", 100).Row("Trip:All", 100 - MaxEventLag + 1).Row("Tally:All", 100)));

        result.Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task unhealthy_at_the_lag_naming_only_the_lagging_shard()
    {
        var result = await probe(checkFor(new Database()
            .Row("HighWaterMark", 100).Row("Trip:All", 100 - MaxEventLag).Row("Tally:All", 100)));

        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldBe(lagging("Trip:All"));
        result.Exception.ShouldBeNull();
        result.Data.ShouldBeEmpty();
    }

    [Fact]
    public async Task names_every_lagging_shard()
    {
        var result = await probe(checkFor(new Database()
            .Row("HighWaterMark", 100).Row("Trip:All", 0).Row("Tally:All", 3)));

        result.Description.ShouldBe(lagging("Trip:All", "Tally:All"));
    }

    [Fact]
    public async Task inline_projections_are_not_checked()
    {
        var check = checkFor([projection("Trip", ProjectionLifecycle.Inline)],
            new ProjectionLagHealthCheckSettings(MaxEventLag),
            new Database().Row("HighWaterMark", 100).Row("Trip:All", 0));

        (await probe(check)).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task rows_of_no_registered_projection_are_not_checked()
    {
        // A subscription, or a projection this deployment no longer registers
        var result = await probe(checkFor(new Database()
            .Row("HighWaterMark", 100).Row("Trip:All", 100).Row("Tally:All", 100).Row("Mailer:All", 0)));

        result.Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task a_versioned_shard_is_checked_at_its_registered_version()
    {
        var database = new Database().Row("HighWaterMark", 100).Row("Trip:All", 0).Row("Trip:V2:All", 0);
        var check = checkFor([projection("Trip", version: 2)], new ProjectionLagHealthCheckSettings(MaxEventLag),
            database);

        // The retired version 1 row is not the registered shard
        (await probe(check)).Description.ShouldBe(lagging("Trip:V2:All"));
    }

    [Fact]
    public async Task a_per_tenant_shard_is_measured_against_its_own_tenants_mark()
    {
        var result = await probe(checkFor(new Database()
            .Row("HighWaterMark:tenant_a", 10).Row("Trip:All:tenant_a", 9)
            .Row("HighWaterMark:tenant_b", 100).Row("Trip:All:tenant_b", 0)));

        result.Description.ShouldBe(lagging("Trip:All:tenant_b"));
    }

    [Fact]
    public async Task a_per_tenant_shard_without_its_own_mark_is_measured_against_the_global_one()
    {
        var result = await probe(checkFor(new Database()
            .Row("HighWaterMark", 100).Row("Trip:All", 100).Row("Tally:All", 100).Row("Trip:All:tenant_a", 0)));

        result.Description.ShouldBe(lagging("Trip:All:tenant_a"));
    }

    [Fact]
    public async Task a_per_tenant_shard_with_no_mark_at_all_is_not_measured()
    {
        var result = await probe(checkFor(new Database()
            .Row("HighWaterMark:tenant_a", 100).Row("Trip:All:tenant_a", 100).Row("Trip:All:tenant_b", 0)));

        result.Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task every_database_is_checked_and_the_first_unhealthy_one_is_reported()
    {
        var healthy = new Database("one").Row("HighWaterMark", 100).Row("Trip:All", 100);
        var tallyLags = new Database("two").Row("HighWaterMark", 100).Row("Tally:All", 0);
        var tripLags = new Database("three").Row("HighWaterMark", 100).Row("Trip:All", 0);

        (await probe(checkFor(healthy, tallyLags, tripLags))).Description.ShouldBe(lagging("Tally:All"));
        (await probe(checkFor(healthy, tripLags, tallyLags))).Description.ShouldBe(lagging("Trip:All"));
        (await probe(checkFor(healthy))).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task a_store_with_no_databases_is_healthy()
    {
        (await probe(checkFor())).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task a_failure_while_checking_is_unhealthy_with_the_exception()
    {
        var boom = new InvalidOperationException("The database is gone");
        var check = new ProjectionLagHealthCheck([projection("Trip")],
            () => ValueTask.FromException<IReadOnlyList<IEventDatabase>>(boom),
            new ProjectionLagHealthCheckSettings(MaxEventLag));

        var result = await probe(check);

        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldBe("Unhealthy: The database is gone");
        result.Exception.ShouldBeSameAs(boom);
    }

    [Fact]
    public async Task the_databases_are_listed_with_the_probes_cancellation_token()
    {
        CancellationToken seen = default;
        var check = new ProjectionLagHealthCheck([projection("Trip")], token =>
            {
                seen = token;
                return ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([]);
            },
            new ProjectionLagHealthCheckSettings(MaxEventLag));

        using var cancellation = new CancellationTokenSource();
        await check.CheckHealthAsync(new HealthCheckContext(), cancellation.Token);

        seen.ShouldBe(cancellation.Token);
    }

    [Fact]
    public async Task with_a_lag_time_unhealthy_only_once_the_shard_has_sat_still_that_long()
    {
        var check = timedCheckFor(new Database().Row("HighWaterMark", 100).Row("Trip:All", 0).Row("Tally:All", 100));

        // Probed every 10 seconds, the first probe to see it lagging starts the clock
        for (var i = 0; i < 3; i++)
        {
            (await probe(check)).Status.ShouldBe(HealthStatus.Healthy);
            _time.Advance(TimeSpan.FromSeconds(10));
        }

        var result = await probe(check);
        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldBe(laggingTooLong("Trip:All"));
    }

    [Fact]
    public async Task with_a_lag_time_a_shard_that_moves_starts_its_clock_again()
    {
        var database = new Database().Row("HighWaterMark", 100).Row("Trip:All", 0).Row("Tally:All", 100);
        var check = timedCheckFor(database);
        await probe(check);

        _time.Advance(TimeSpan.FromSeconds(20));
        database.Row("Trip:All", 5);
        (await probe(check)).Status.ShouldBe(HealthStatus.Healthy);

        _time.Advance(TimeSpan.FromSeconds(20));
        (await probe(check)).Status.ShouldBe(HealthStatus.Healthy);

        _time.Advance(TimeSpan.FromSeconds(10));
        (await probe(check)).Description.ShouldBe(laggingTooLong("Trip:All"));
    }

    [Fact]
    public async Task with_a_lag_time_a_shard_that_catches_up_starts_its_clock_again()
    {
        var database = new Database().Row("HighWaterMark", 100).Row("Trip:All", 0).Row("Tally:All", 100);
        var check = timedCheckFor(database);
        await probe(check);
        check.Tracker.LaggingShards.Keys.ShouldBe(["main:Trip:All"]);

        _time.Advance(TimeSpan.FromSeconds(20));
        database.Row("Trip:All", 100);
        (await probe(check)).Status.ShouldBe(HealthStatus.Healthy);
        check.Tracker.LaggingShards.ShouldBeEmpty();

        // Lagging again at the same sequence as before, but timed from now
        database.Row("Trip:All", 0);
        _time.Advance(TimeSpan.FromSeconds(20));
        (await probe(check)).Status.ShouldBe(HealthStatus.Healthy);

        _time.Advance(TimeSpan.FromSeconds(30));
        (await probe(check)).Status.ShouldBe(HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task with_a_lag_time_each_database_keeps_its_own_clock()
    {
        var one = new Database("one").Row("HighWaterMark", 100).Row("Trip:All", 0);
        var two = new Database("two").Row("HighWaterMark", 100).Row("Trip:All", 100);
        var check = timedCheckFor(one, two);
        await probe(check);

        // Database two catching up and falling behind again does not restart database one's clock
        _time.Advance(TimeSpan.FromSeconds(20));
        two.Row("Trip:All", 0);
        await probe(check);

        _time.Advance(TimeSpan.FromSeconds(10));
        (await probe(check)).Description.ShouldBe(laggingTooLong("Trip:All"));
        check.Tracker.LaggingShards.Keys.Order().ShouldBe(["one:Trip:All", "two:Trip:All"]);
    }

    public interface IStoreA;

    public interface IStoreB;

    private sealed class FakeStore(IEnumerable<ISubscriptionSource> projections, Database database) : IStoreA, IStoreB
    {
        public IEnumerable<ISubscriptionSource> Projections { get; } = projections;

        public ValueTask<IReadOnlyList<IEventDatabase>> AllDatabases(CancellationToken token)
            => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([database.Instance]);
    }

    private static HealthCheckRegistration registrationFor<TStore>(string name, IEnumerable<string>? tags = null)
        where TStore : class
        => ProjectionLagHealthCheck.CreateRegistration<TStore>(name,
            new ProjectionLagHealthCheckSettings(MaxEventLag, MaxSameLagTime),
            store => ((FakeStore)(object)store).Projections,
            (store, token) => ((FakeStore)(object)store).AllDatabases(token),
            tags);

    private static Task<HealthCheckResult> probe(HealthCheckRegistration registration, IServiceProvider services)
        => probe(registration.Factory(services));

    /// <summary>
    /// Two single-database stores share a database identifier, as every single-database Polecat or Fisher store does.
    /// Store A's shard lags and store B's has caught up: B's probe must not take A's lagging shard for one of its own
    /// that caught up, which would restart A's clock on every probe of B.
    /// </summary>
    [Fact]
    public async Task each_registration_keeps_its_own_tracker()
    {
        var storeA = new FakeStore([projection("Trip"), projection("Tally")],
            new Database("main").Row("HighWaterMark", 100).Row("Trip:All", 0).Row("Tally:All", 100));
        var storeB = new FakeStore([projection("Trip"), projection("Tally")],
            new Database("main").Row("HighWaterMark", 100).Row("Trip:All", 100).Row("Tally:All", 100));

        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(_time)
            .AddSingleton<IStoreA>(storeA)
            .AddSingleton<IStoreB>(storeB)
            .BuildServiceProvider();

        var a = registrationFor<IStoreA>(ProjectionLagHealthCheck.NameFor(typeof(IStoreA)));
        var b = registrationFor<IStoreB>(ProjectionLagHealthCheck.NameFor(typeof(IStoreB)));

        for (var i = 0; i < 3; i++)
        {
            (await probe(a, services)).Status.ShouldBe(HealthStatus.Healthy);
            (await probe(b, services)).Status.ShouldBe(HealthStatus.Healthy);
            _time.Advance(TimeSpan.FromSeconds(10));
        }

        (await probe(b, services)).Status.ShouldBe(HealthStatus.Healthy);
        (await probe(a, services)).Description.ShouldBe(laggingTooLong("Trip:All"));
    }

    [Fact]
    public async Task a_shared_tracker_would_mix_the_stores_up()
    {
        // Why the tracker belongs to the registration: the same probes through one tracker never turn unhealthy
        var tracker = new ProjectionLagTracker();
        var settings = new ProjectionLagHealthCheckSettings(MaxEventLag, MaxSameLagTime);
        var storeA = new Database("main").Row("HighWaterMark", 100).Row("Trip:All", 0);
        var storeB = new Database("main").Row("HighWaterMark", 100).Row("Trip:All", 100);
        var a = new ProjectionLagHealthCheck([projection("Trip")],
            () => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([storeA.Instance]), settings, _time, tracker);
        var b = new ProjectionLagHealthCheck([projection("Trip")],
            () => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([storeB.Instance]), settings, _time, tracker);

        for (var i = 0; i < 4; i++)
        {
            (await probe(a)).Status.ShouldBe(HealthStatus.Healthy);
            await probe(b);
            _time.Advance(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task a_registration_builds_its_check_from_the_container_on_every_probe()
    {
        var store = new FakeStore([projection("Trip")], new Database().Row("HighWaterMark", 100).Row("Trip:All", 0));
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(_time)
            .AddSingleton<IStoreA>(store)
            .BuildServiceProvider();

        var registration = registrationFor<IStoreA>(ProjectionLagHealthCheck.DefaultName, ["Store", "AsyncDaemon"]);

        registration.Name.ShouldBe("AsyncDaemonHealthCheck");
        registration.Tags.ShouldBe(["Store", "AsyncDaemon"], ignoreOrder: true);
        registration.FailureStatus.ShouldBe(HealthStatus.Unhealthy);

        var first = registration.Factory(services).ShouldBeOfType<ProjectionLagHealthCheck>();
        var second = registration.Factory(services).ShouldBeOfType<ProjectionLagHealthCheck>();
        second.ShouldNotBeSameAs(first);
        second.Tracker.ShouldBeSameAs(first.Tracker);
        first.Settings.ShouldBe(new ProjectionLagHealthCheckSettings(MaxEventLag, MaxSameLagTime));

        // The container's clock
        (await probe(first)).Status.ShouldBe(HealthStatus.Healthy);
        _time.Advance(MaxSameLagTime);
        (await probe(second)).Description.ShouldBe(laggingTooLong("Trip:All"));
    }

    [Fact]
    public async Task a_registration_falls_back_to_the_system_clock()
    {
        var store = new FakeStore([projection("Trip")], new Database().Row("HighWaterMark", 100).Row("Trip:All", 0));
        var services = new ServiceCollection().AddSingleton<IStoreA>(store).BuildServiceProvider();

        var result = await probe(registrationFor<IStoreA>(ProjectionLagHealthCheck.DefaultName), services);

        result.Status.ShouldBe(HealthStatus.Healthy);
        result.Exception.ShouldBeNull();
    }

    [Fact]
    public void a_separate_stores_check_is_named_for_its_type()
    {
        ProjectionLagHealthCheck.NameFor(typeof(IStoreA)).ShouldBe("AsyncDaemonHealthCheck:IStoreA");
    }

    [Fact]
    public void the_shards_checked_are_every_async_shard_at_its_version()
    {
        var multiShard = Substitute.For<ISubscriptionSource>();
        multiShard.Lifecycle.Returns(ProjectionLifecycle.Async);
        multiShard.ShardNames().Returns([ShardName.Compose("Sharded", "One"), ShardName.Compose("Sharded", "Two")]);

        ProjectionLagHealthCheck.AsyncShardIdentities([
                projection("Trip"), projection("Tally", version: 3), projection("Live", ProjectionLifecycle.Live),
                projection("Inline", ProjectionLifecycle.Inline), multiShard
            ])
            .Order().ShouldBe(["Sharded:One", "Sharded:Two", "Tally:V3:All", "Trip:All"]);
    }
}
