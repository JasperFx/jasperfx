using System;
using JasperFx.Events.Daemon;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// jasperfx#1478: the one place the compliance suites tune an async daemon for speed. Every store fixture calls
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.UseComplianceDaemonTimings"/> (or
/// <see cref="Apply"/> directly) on its store's <see cref="DaemonSettings"/> while it builds the store, so Marten,
/// Polecat, Fisher and any later store (the JVM port treats these suites as its specification) run the same fast
/// daemon.
/// </summary>
/// <remarks>
/// Only how long a fact waits is tuned here. The thresholds that define behaviour -- the stale-sequence threshold,
/// the gap-skip and high-water timings, <see cref="IdentityRebuildGuard.DefaultLiveWindow"/> -- keep their
/// defaults, because shortening them would change what is being tested.
/// </remarks>
public static class ComplianceDaemonTimings
{
    /// <summary>The shard heartbeat the suites run with: half a second instead of the default ten.</summary>
    public static readonly TimeSpan ShardHeartbeatInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>The high-water poll while the store is quiet: 100 ms instead of the default second.</summary>
    public static readonly TimeSpan SlowPollingTime = TimeSpan.FromMilliseconds(100);

    /// <summary>The high-water poll while the store is busy: 50 ms instead of the default 250 ms.</summary>
    public static readonly TimeSpan FastPollingTime = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Apply the compliance timings to a store's daemon settings.
    /// </summary>
    public static void Apply(DaemonSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        settings.ShardHeartbeatInterval = ShardHeartbeatInterval;
        settings.SlowPollingTime = SlowPollingTime;
        settings.FastPollingTime = FastPollingTime;

        // jasperfx#1572: a copy is polled for many times in one fact
        settings.SwitchoverPolling.Idle = TimeSpan.FromMilliseconds(250);
        settings.SwitchoverPolling.Active = TimeSpan.FromMilliseconds(100);
        settings.SwitchoverPolling.Switching = TimeSpan.FromMilliseconds(50);
        settings.SwitchoverPolling.Report = TimeSpan.FromSeconds(1);
        settings.SwitchoverPolling.FirstRetry = TimeSpan.FromMilliseconds(200);
        settings.SwitchoverPolling.LongestRetry = TimeSpan.FromSeconds(1);
    }

    /// <summary>
    /// jasperfx#1493: the coordinator's leadership poll on a host started with
    /// <see cref="ComplianceCoordinatorHostOptions.FastCoordinatorLoop" />: 100 ms instead of the default five seconds, so
    /// a <see cref="DaemonMode.HotCold" /> node takes over within a fact's patience.
    /// </summary>
    public const int LeadershipPollingTime = 100;

    /// <summary>
    /// jasperfx#1493: how often the coordinator checks its agents' health on a fast host: 250 ms instead of five
    /// seconds.
    /// </summary>
    public static readonly TimeSpan HealthCheckPollingTime = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// jasperfx#1493: how long a paused agent waits before the coordinator restarts it on a fast host: 100 ms instead
    /// of a second.
    /// </summary>
    public static readonly TimeSpan AgentPauseTime = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// jasperfx#1493: apply the coordinator timings to a hosted store's daemon settings. Called, on top of
    /// <see cref="Apply" />, by a fixture's coordinator host when
    /// <see cref="ComplianceCoordinatorHostOptions.FastCoordinatorLoop" /> is set, and only then: it shortens how long a
    /// paused shard stays paused, which other facts observe.
    /// </summary>
    public static void ApplyCoordinatorTimings(DaemonSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        settings.LeadershipPollingTime = LeadershipPollingTime;
        settings.HealthCheckPollingTime = HealthCheckPollingTime;
        settings.AgentPauseTime = AgentPauseTime;
    }

    /// <summary>
    /// How long a fact waits for something the shard heartbeat does (a durable parked request, a slice-index prune):
    /// ten beats, and never less than five seconds. With the default ten-second heartbeat that is 100 seconds.
    /// </summary>
    public static TimeSpan HeartbeatAllowanceFor(TimeSpan shardHeartbeatInterval)
    {
        var tenBeats = TimeSpan.FromTicks(shardHeartbeatInterval.Ticks * 10);
        var floor = TimeSpan.FromSeconds(5);
        return tenBeats > floor ? tenBeats : floor;
    }
}
