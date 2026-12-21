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
