using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Projection-lag health check events and aggregates

public record SignalFireKindled(string Hill);

public partial class ComplianceSignalFire
{
    public Guid Id { get; set; }
    public string Hill { get; set; } = string.Empty;

    public static ComplianceSignalFire Create(SignalFireKindled e) => new() { Hill = e.Hill };
}

/// <summary>
/// A second async projection over the same events. It keeps running while <see cref="ComplianceSignalFire" />'s shard
/// is stopped, which keeps the daemon's high-water agent running too: a daemon whose last shard stops may stop it.
/// </summary>
public partial class ComplianceSignalFireTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public static ComplianceSignalFireTally Create(SignalFireKindled _) => new() { Count = 1 };
}

#endregion

/// <summary>
/// The projection-lag health check, <see cref="ProjectionLagHealthCheck" /> (jasperfx#1359), as each store registers
/// it with its own <c>Add*AsyncDaemonHealthCheck</c>, against a real daemon.
/// </summary>
/// <remarks>
/// <para>
/// A shard is made to lag by stopping it and appending past it, then waiting for the high-water mark and the other
/// shard to reach the new events, so nothing here sleeps and nothing writes a progression row. The one thing faked is
/// the check's clock.
/// </para>
/// <para>
/// What this does not cover: per-tenant shards and their per-tenant marks, which no compliance configuration can
/// switch on yet, and several databases. The unit tests of <see cref="ProjectionLagHealthCheck" /> in JasperFx cover
/// both against hand-set progression rows. Nor does it cover a store's registration API itself, the names and tags
/// its overloads give: that stays in each store's own tests.
/// </para>
/// </remarks>
[RequiresCapability("SupportsProjectionLagHealthCheck")]
public abstract partial class ProjectionLagHealthCheckCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const int MaxEventLag = 5;
    private static readonly TimeSpan MaxSameLagTime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_lag_health";
        config.Snapshot<ComplianceSignalFire>(SnapshotLifecycle.Async);
        config.Snapshot<ComplianceSignalFireTally>(SnapshotLifecycle.Async);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private readonly SettableClock _clock = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));

    private IProjectionDaemon? _daemon;

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsProjectionLagHealthCheck,
            "This event store's projection-lag health check is not the shared ProjectionLagHealthCheck (jasperfx#1359).");
    }

    private string ShardOf<T>()
        => EventStore.AsyncShardNamesFor(typeof(T)).ShouldHaveSingleItem().Identity;

    private string LaggingShard => ShardOf<ComplianceSignalFire>();

    private string RunningShard => ShardOf<ComplianceSignalFireTally>();

    private HealthCheckRegistration RegistrationWith(ProjectionLagHealthCheckSettings settings)
    {
        var registration = theFixture.ProjectionLagHealthCheckRegistration(settings);
        registration.Name.ShouldStartWith(ProjectionLagHealthCheck.DefaultName);
        return registration;
    }

    private async Task<HealthCheckResult> ProbeAsync(HealthCheckRegistration registration)
    {
        var check = registration.Factory(new StoreServices(EventStore, _clock));

        // The store's check is the shared one, or a store-named subclass of it
        check.ShouldBeAssignableTo<ProjectionLagHealthCheck>();

        return await check.CheckHealthAsync(new HealthCheckContext { Registration = registration }, Cancellation);
    }

    private async Task AppendAsync(int count)
    {
        await using var session = OpenSession();
        for (var i = 0; i < count; i++)
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new SignalFireKindled("Amon Din"));
        }

        await SaveChangesAsync(session);
    }

    private async Task RunTheDaemonAsync()
    {
        _daemon = await StartDaemonAsync();
        await AppendAsync(1);
        await WaitForNonStaleProjectionDataAsync(Generous);
    }

    private async Task StopTheLaggingShardAsync() => await _daemon!.StopAgentAsync(LaggingShard);

    /// <summary>
    /// Appends while <see cref="LaggingShard" /> is stopped, and waits until the high-water mark and
    /// <see cref="RunningShard" /> have both reached the new events. Only the stopped shard is behind after that.
    /// </summary>
    private async Task AppendPastTheStoppedShardAsync(int events)
    {
        await AppendAsync(events);

        var database = (await EventStore.AllDatabases()).First();
        var highest = await database.FetchHighestEventSequenceNumber(Cancellation);
        await _daemon!.Tracker.WaitForHighWaterMark(highest, Generous);
        await _daemon.Tracker.WaitForShardState(RunningShard, highest, Generous);
    }

    private static string Lagging(string shard)
        => $"Unhealthy: Async projection sequence is more than {MaxEventLag} events behind for projection(s): {shard}";

    [Fact]
    public async Task healthy_while_every_shard_keeps_up()
    {
        SkipUnlessSupported();
        await RunTheDaemonAsync();

        await AppendAsync(10);
        await WaitForNonStaleProjectionDataAsync(Generous);

        var result = await ProbeAsync(RegistrationWith(new ProjectionLagHealthCheckSettings(MaxEventLag)));
        result.Status.ShouldBe(HealthStatus.Healthy);
        result.Description.ShouldBe("Healthy");
        result.Data.ShouldBeEmpty();
    }

    [Fact]
    public async Task healthy_one_event_short_of_the_lag()
    {
        SkipUnlessSupported();
        await RunTheDaemonAsync();
        await StopTheLaggingShardAsync();

        await AppendPastTheStoppedShardAsync(MaxEventLag - 1);

        (await ProbeAsync(RegistrationWith(new ProjectionLagHealthCheckSettings(MaxEventLag))))
            .Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task unhealthy_at_the_lag_naming_only_the_stopped_shard()
    {
        SkipUnlessSupported();
        await RunTheDaemonAsync();
        await StopTheLaggingShardAsync();
        var registration = RegistrationWith(new ProjectionLagHealthCheckSettings(MaxEventLag));

        await AppendPastTheStoppedShardAsync(MaxEventLag);

        var result = await ProbeAsync(registration);
        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldBe(Lagging(LaggingShard));
        result.Exception.ShouldBeNull();
        result.Data.ShouldBeEmpty();

        // Restarted, the shard catches up and the check is healthy again
        await _daemon!.StartAgentAsync(LaggingShard, Cancellation);
        await WaitForNonStaleProjectionDataAsync(Generous);
        (await ProbeAsync(registration)).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task with_a_lag_time_unhealthy_only_once_the_shard_has_sat_still_that_long()
    {
        SkipUnlessSupported();
        await RunTheDaemonAsync();
        await StopTheLaggingShardAsync();
        await AppendPastTheStoppedShardAsync(MaxEventLag * 2);
        var registration = RegistrationWith(new ProjectionLagHealthCheckSettings(MaxEventLag, MaxSameLagTime));

        // Lagging, but the first probe to see it lagging only starts the clock
        (await ProbeAsync(registration)).Status.ShouldBe(HealthStatus.Healthy);

        // Probed more often than the lag time, it is still timed from that first probe
        _clock.Advance(TimeSpan.FromSeconds(20));
        (await ProbeAsync(registration)).Status.ShouldBe(HealthStatus.Healthy);

        _clock.Advance(TimeSpan.FromSeconds(10));
        var result = await ProbeAsync(registration);
        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldBe(
            $"Unhealthy: Async projection sequence is more than {MaxEventLag} events behind with same sequence for more than 00:00:30 for projection(s): {LaggingShard}");
    }

    [Fact]
    public async Task with_a_lag_time_a_shard_that_catches_up_starts_its_clock_again()
    {
        SkipUnlessSupported();
        await RunTheDaemonAsync();
        await StopTheLaggingShardAsync();
        await AppendPastTheStoppedShardAsync(MaxEventLag);
        var registration = RegistrationWith(new ProjectionLagHealthCheckSettings(MaxEventLag, MaxSameLagTime));
        await ProbeAsync(registration);

        // Caught up
        await _daemon!.StartAgentAsync(LaggingShard, Cancellation);
        await WaitForNonStaleProjectionDataAsync(Generous);
        _clock.Advance(TimeSpan.FromSeconds(20));
        (await ProbeAsync(registration)).Status.ShouldBe(HealthStatus.Healthy);

        // Lagging again, and timed from the probe that saw it
        await StopTheLaggingShardAsync();
        await AppendPastTheStoppedShardAsync(MaxEventLag);
        _clock.Advance(TimeSpan.FromSeconds(20));
        (await ProbeAsync(registration)).Status.ShouldBe(HealthStatus.Healthy);

        _clock.Advance(TimeSpan.FromSeconds(30));
        (await ProbeAsync(registration)).Status.ShouldBe(HealthStatus.Unhealthy);
    }

    /// <summary>
    /// Each registration times its store's shards with a tracker of its own. A single-database store's database is
    /// identified the same way whichever store it belongs to, so a tracker shared between registrations would mix
    /// two stores' shards up. Here the second registration first sees the stopped shard thirty seconds after the
    /// first one did, and has to start its own clock rather than read the first one's.
    /// </summary>
    [Fact]
    public async Task each_registration_times_the_shards_with_its_own_tracker()
    {
        SkipUnlessSupported();
        await RunTheDaemonAsync();
        await StopTheLaggingShardAsync();
        await AppendPastTheStoppedShardAsync(MaxEventLag);

        var settings = new ProjectionLagHealthCheckSettings(MaxEventLag, MaxSameLagTime);
        var first = RegistrationWith(settings);
        var second = RegistrationWith(settings);

        (await ProbeAsync(first)).Status.ShouldBe(HealthStatus.Healthy);

        _clock.Advance(MaxSameLagTime);
        (await ProbeAsync(second)).Status.ShouldBe(HealthStatus.Healthy);
        (await ProbeAsync(first)).Status.ShouldBe(HealthStatus.Unhealthy);

        _clock.Advance(MaxSameLagTime);
        (await ProbeAsync(second)).Status.ShouldBe(HealthStatus.Unhealthy);
    }

    /// <summary>
    /// The services a registration's factory runs over: the suite's clock, and the store under test as any type it
    /// implements.
    /// </summary>
    private sealed class StoreServices(object store, TimeProvider clock, IProjectionDaemon? daemon = null)
        : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(TimeProvider)) return clock;

            // jasperfx#1532: the daemon the fact started, for a parked-identities check that reads the running agents
            if (serviceType == typeof(IProjectionDaemon)) return daemon;
            return serviceType.IsInstanceOfType(store) ? store : null;
        }
    }

    private sealed class SettableClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public void Advance(TimeSpan by) => _now = _now.Add(by);

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
