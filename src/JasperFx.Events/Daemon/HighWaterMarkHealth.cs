using System.Collections.Concurrent;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JasperFx.Events.Daemon;

/// <summary>
///     The settings of the high-water health check shared by Marten, Polecat and Fisher (jasperfx#1532).
/// </summary>
/// <param name="StaleThreshold">
///     How long the high-water agent may go without completing a poll cycle, or, on the sequence-gap signal, how long
///     the mark may sit unchanged while later events pile up past it, before the check is Unhealthy.
/// </param>
/// <param name="MinimumGap">
///     How far behind the highest event sequence the mark may sit and still count as caught up, absorbing the normal
///     safe-harbor lag. One by default: the daemon is always at least one event behind a writer that has just committed.
/// </param>
/// <param name="AutoRestart">
///     When true, an Unhealthy verdict also asks this process's projection coordinator to restart the high-water agent
///     of the database (<see cref="IProjectionDaemon.RestartHighWaterAgentAsync" />), at most once per
///     <paramref name="StaleThreshold" />. The restart never advances the mark, and the probe is still reported Unhealthy.
/// </param>
public record HighWaterMarkHealthSettings(TimeSpan StaleThreshold, long MinimumGap = 1, bool AutoRestart = false)
{
    /// <summary>The stale threshold every store's registration defaults to, 30 seconds.</summary>
    public static readonly TimeSpan DefaultStaleThreshold = TimeSpan.FromSeconds(30);
}

/// <summary>
///     Which signal a <see cref="HighWaterMarkObservation" /> is judged by.
/// </summary>
public enum HighWaterMarkSignal
{
    /// <summary>
    ///     The mark sitting unchanged while later events pile up past it. Needs the database's highest event sequence,
    ///     and two readings at least <see cref="HighWaterMarkHealthSettings.StaleThreshold" /> apart. Cannot tell a
    ///     stopped agent from an idle one on a store with no new events, which is why it only trips with events behind.
    /// </summary>
    SequenceGap,

    /// <summary>
    ///     The age of <see cref="HighWaterMarkObservation.LastPolledAt" />, a time the store re-stamps on every poll
    ///     cycle of the agent, whether or not the mark advanced (Marten's per-tenant rows, Fisher's
    ///     <c>HighWaterLivenessInterval</c>). Only a store that really re-stamps it may use this signal: a time that moves
    ///     only when the mark advances says nothing about liveness on a quiet store.
    /// </summary>
    PollCycle
}

/// <summary>
///     What a store read from one high-water progression row, for <see cref="HighWaterMarkHealth.Judge" />. Each store
///     keeps reading its own rows; this is the shape the shared decision takes them in.
/// </summary>
/// <param name="DatabaseIdentifier">The database's <see cref="IEventDatabase.Identifier" />.</param>
/// <param name="ShardName">
///     The row's name: <see cref="ShardState.HighWaterMark" />, or <c>HighWaterMark:{tenant}</c> for a per-tenant mark.
/// </param>
/// <param name="Sequence">The mark.</param>
/// <param name="Signal">Which signal to judge the row by.</param>
/// <param name="LastPolledAt">
///     For <see cref="HighWaterMarkSignal.PollCycle" />, when the agent last completed a poll cycle on this row. A row
///     with no time yet is not judged.
/// </param>
public sealed record HighWaterMarkObservation(
    string DatabaseIdentifier,
    string ShardName,
    long Sequence,
    HighWaterMarkSignal Signal = HighWaterMarkSignal.SequenceGap,
    DateTimeOffset? LastPolledAt = null)
{
    /// <summary>True for a per-tenant mark, <c>HighWaterMark:{tenant}</c>.</summary>
    public bool IsPerTenant => !string.Equals(ShardName, ShardState.HighWaterMark, StringComparison.Ordinal);
}

/// <summary>
///     The previous reading the sequence-gap signal compares with: when the mark was first seen at its current value,
///     and that value.
/// </summary>
public readonly record struct HighWaterMarkReading(DateTimeOffset FirstObservedAt, long Sequence);

/// <summary>
///     The result of judging one <see cref="HighWaterMarkObservation" />.
/// </summary>
/// <param name="Status">Healthy or Unhealthy.</param>
/// <param name="Description">"Healthy", or why the mark is stale.</param>
/// <param name="Reading">
///     The reading to remember for the next probe of the same row, or null to forget it (the mark is caught up, or
///     judged by its poll time).
/// </param>
public sealed record HighWaterMarkVerdict(HealthStatus Status, string Description, HighWaterMarkReading? Reading)
{
    /// <summary>True when the verdict is Healthy.</summary>
    public bool IsHealthy => Status == HealthStatus.Healthy;
}

/// <summary>
///     Whether a store's high-water marks are judged at all, from <see cref="HighWaterMarkHealth.ScopeFor" />.
/// </summary>
/// <param name="Judge">False when no agent of this store advances the mark, so a frozen mark is legitimate.</param>
/// <param name="JudgeSequenceGap">
///     False when only <see cref="HighWaterMarkSignal.PollCycle" /> rows are judged: under
///     <see cref="DaemonMode.ExternallyManaged" />, opted in, the store-global gap is not this process's to judge.
/// </param>
/// <param name="Reason">The Healthy description when <paramref name="Judge" /> is false.</param>
public sealed record HighWaterMarkScope(bool Judge, bool JudgeSequenceGap, string? Reason)
{
    /// <summary>Every row is judged.</summary>
    public static readonly HighWaterMarkScope Everything = new(true, true, null);
}

/// <summary>
///     The high-water decision shared by Marten, Polecat and Fisher (jasperfx#1532), as pure functions over what a store
///     observed. The stores read their own progression rows; this decides what those rows mean.
/// </summary>
/// <remarks>
///     <para>
///         The high-water health check exists for marten#4961: the agent that advances the mark dies, the mark freezes,
///         the shards catch up to the frozen value, and a lag check (<see cref="ProjectionLagHealthCheck" />) reports
///         Healthy. The two checks are meant to run side by side.
///     </para>
///     <para>
///         The extended-progression <c>heartbeat</c> column is deliberately never an input: nothing writes it for a
///         high-water row (<c>ExtendedProgressionWriter.OnNext</c> returns early for <see cref="ShardState.HighWaterMark" />),
///         marten#5181 and polecat#434.
///     </para>
/// </remarks>
public static class HighWaterMarkHealth
{
    /// <summary>The Healthy description.</summary>
    public const string Healthy = "Healthy";

    /// <summary>The Healthy description of a store with no async projections or subscriptions.</summary>
    public const string NoAsyncProjections = "No async projections or subscriptions are registered";

    /// <summary>
    ///     Whether a store's marks are judged. Not when it has no async projections or subscriptions (no agent runs
    ///     anywhere), and not unless its daemon runs here (<see cref="DaemonMode.Solo" /> or
    ///     <see cref="DaemonMode.HotCold" />). Under <see cref="DaemonMode.ExternallyManaged" /> only when
    ///     <paramref name="includeExternallyManaged" /> is true, and then only the poll-cycle rows (marten#6294).
    /// </summary>
    public static HighWaterMarkScope ScopeFor(bool hasAsyncProjections, DaemonMode mode, bool includeExternallyManaged)
    {
        if (!hasAsyncProjections) return new HighWaterMarkScope(false, false, NoAsyncProjections);

        if (mode is DaemonMode.Solo or DaemonMode.HotCold) return HighWaterMarkScope.Everything;

        if (mode == DaemonMode.ExternallyManaged && includeExternallyManaged)
        {
            return new HighWaterMarkScope(true, false, null);
        }

        return new HighWaterMarkScope(false, false,
            $"Async daemon mode is {mode}; high-water is not advanced by this store");
    }

    /// <summary>
    ///     How a row is named in a description: <c>database 'x'</c>, or <c>database 'x', shard 'HighWaterMark:t'</c>
    ///     for a per-tenant mark.
    /// </summary>
    public static string Subject(HighWaterMarkObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        return observation.IsPerTenant
            ? $"database '{observation.DatabaseIdentifier}', shard '{observation.ShardName}'"
            : $"database '{observation.DatabaseIdentifier}'";
    }

    /// <summary>
    ///     Judge one high-water row.
    /// </summary>
    /// <param name="observation">What the store read.</param>
    /// <param name="highestSequence">
    ///     The database's highest event sequence. Required for <see cref="HighWaterMarkSignal.SequenceGap" />, ignored for
    ///     <see cref="HighWaterMarkSignal.PollCycle" />, so a store only reads it when the row needs it.
    /// </param>
    /// <param name="previous">The reading the previous probe left for this row, or null.</param>
    /// <param name="settings">The thresholds.</param>
    /// <param name="now">The probe's time.</param>
    /// <remarks>
    ///     <para>
    ///         Poll cycle: Unhealthy once <see cref="HighWaterMarkObservation.LastPolledAt" /> is
    ///         <see cref="HighWaterMarkHealthSettings.StaleThreshold" /> old or older; no reading is kept. A row with no
    ///         poll time yet is Healthy.
    ///     </para>
    ///     <para>
    ///         Sequence gap: Healthy, forgetting the reading, while the gap is at most
    ///         <see cref="HighWaterMarkHealthSettings.MinimumGap" />. Otherwise the first reading at a mark starts the
    ///         clock, a mark that moved starts it again, and a mark that has sat at the same value for the threshold or
    ///         longer is Unhealthy.
    ///     </para>
    /// </remarks>
    public static HighWaterMarkVerdict Judge(HighWaterMarkObservation observation, long? highestSequence,
        HighWaterMarkReading? previous, HighWaterMarkHealthSettings settings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(settings);

        if (observation.Signal == HighWaterMarkSignal.PollCycle)
        {
            if (observation.LastPolledAt is not { } polledAt)
            {
                return new HighWaterMarkVerdict(HealthStatus.Healthy, Healthy, null);
            }

            var age = now - polledAt;
            return age < settings.StaleThreshold
                ? new HighWaterMarkVerdict(HealthStatus.Healthy, Healthy, null)
                : new HighWaterMarkVerdict(HealthStatus.Unhealthy,
                    $"Unhealthy: the high-water agent for {Subject(observation)} last completed a poll cycle {age.TotalSeconds:F0}s ago (at {polledAt:O}), exceeding the {settings.StaleThreshold} staleness threshold. Its poll loop has stopped cycling.",
                    null);
        }

        if (highestSequence is not { } highest)
        {
            throw new ArgumentException(
                $"The sequence-gap signal needs the database's highest event sequence ({Subject(observation)})",
                nameof(highestSequence));
        }

        var gap = highest - observation.Sequence;
        if (gap <= settings.MinimumGap)
        {
            return new HighWaterMarkVerdict(HealthStatus.Healthy, Healthy, null);
        }

        // The first reading at this mark starts the clock, and a mark that moved since starts it again. Both are judged
        // straight away, so a zero threshold is Unhealthy on the first probe, as every store's copy was.
        var reading = previous is { } p && p.Sequence == observation.Sequence
            ? p
            : new HighWaterMarkReading(now, observation.Sequence);

        if (previous is { } moved && moved.Sequence != observation.Sequence)
        {
            // It moved since the last probe, so the agent is working: behind, but working
            return new HighWaterMarkVerdict(HealthStatus.Healthy, Healthy, reading);
        }

        return now - reading.FirstObservedAt >= settings.StaleThreshold
            ? new HighWaterMarkVerdict(HealthStatus.Unhealthy,
                $"Unhealthy: the high-water mark for {Subject(observation)} has been stuck at {observation.Sequence} with {gap} later event(s) unprocessed (highest sequence {highest}) for at least {settings.StaleThreshold}. The high-water agent may have stopped.",
                reading)
            : new HighWaterMarkVerdict(HealthStatus.Healthy, Healthy, reading);
    }
}

/// <summary>
///     What the high-water health check remembers between probes: the previous reading of each row, and when each
///     database's agent was last auto-restarted (jasperfx#1532).
/// </summary>
/// <remarks>
///     Keep one per store registration, never one per process: a single-database store's database is identified the
///     same way whichever store it belongs to (<c>"Polecat"</c>, <c>"Fisher"</c>), so two stores sharing a tracker would
///     read and reset each other's clock. <see cref="HighWaterMarkHealthCheck.CreateRegistration{TStore}" /> keeps one per
///     registration.
/// </remarks>
public class HighWaterMarkTracker
{
    /// <summary>
    ///     The previous reading of each row, keyed by <see cref="KeyFor" />.
    /// </summary>
    public ConcurrentDictionary<string, HighWaterMarkReading> Readings { get; } = new();

    /// <summary>
    ///     When each database's high-water agent was last auto-restarted, keyed by database identifier.
    /// </summary>
    public ConcurrentDictionary<string, DateTimeOffset> Restarts { get; } = new();

    /// <summary>The key of a row's reading: <c>{database identifier}|{shard name}</c>.</summary>
    public static string KeyFor(string databaseIdentifier, string shardName) => databaseIdentifier + "|" + shardName;

    /// <summary>
    ///     Judge one row with <see cref="HighWaterMarkHealth.Judge" />, against the reading the previous probe left, and
    ///     keep or forget the reading as the verdict says.
    /// </summary>
    public HighWaterMarkVerdict Judge(HighWaterMarkObservation observation, long? highestSequence,
        HighWaterMarkHealthSettings settings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(observation);

        var key = KeyFor(observation.DatabaseIdentifier, observation.ShardName);
        HighWaterMarkReading? previous = Readings.TryGetValue(key, out var found) ? found : null;

        var verdict = HighWaterMarkHealth.Judge(observation, highestSequence, previous, settings, now);
        if (verdict.Reading is { } reading)
        {
            Readings[key] = reading;
        }
        else
        {
            Readings.TryRemove(key, out _);
        }

        return verdict;
    }

    /// <summary>Forget one row's reading, for a row a probe does not judge.</summary>
    public void Forget(string databaseIdentifier, string shardName)
        => Readings.TryRemove(KeyFor(databaseIdentifier, shardName), out _);

    /// <summary>Forget every reading of a database, and its last restart.</summary>
    public void Forget(string databaseIdentifier)
    {
        ArgumentNullException.ThrowIfNull(databaseIdentifier);

        var prefix = databaseIdentifier + "|";
        foreach (var key in Readings.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                Readings.TryRemove(key, out _);
            }
        }

        Restarts.TryRemove(databaseIdentifier, out _);
    }

    /// <summary>The note appended when a restart was already attempted within the window.</summary>
    public const string AlreadyRestarted =
        " An auto-restart was already attempted within the current staleness window.";

    /// <summary>
    ///     With <see cref="HighWaterMarkHealthSettings.AutoRestart" />, ask <paramref name="coordinator" /> to restart the
    ///     high-water agent of the database, at most once per <see cref="HighWaterMarkHealthSettings.StaleThreshold" />,
    ///     and say what happened, as a note to append to the Unhealthy description. Empty when auto-restart is off.
    /// </summary>
    /// <remarks>
    ///     The window is claimed atomically before the restart, so probes running at the same time restart the agent once
    ///     between them (polecat#1219, marten#6294). A failed restart gives the window back, so the next probe tries
    ///     again. The restart goes through <see cref="IProjectionCoordinator.DaemonForDatabase" /> and
    ///     <see cref="IProjectionDaemon.RestartHighWaterAgentAsync" />, which never advances the mark.
    /// </remarks>
    public async Task<string> TryRestartAsync(IProjectionCoordinator? coordinator, string databaseIdentifier,
        HighWaterMarkHealthSettings settings, DateTimeOffset now, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(databaseIdentifier);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.AutoRestart) return string.Empty;

        if (Restarts.TryGetValue(databaseIdentifier, out var lastRestart) &&
            now - lastRestart < settings.StaleThreshold)
        {
            return AlreadyRestarted;
        }

        if (coordinator is null)
        {
            return " (autoRestart is enabled but no IProjectionCoordinator is registered to restart the agent.)";
        }

        if (!tryClaimRestart(databaseIdentifier, now, settings.StaleThreshold, out var previous))
        {
            return AlreadyRestarted;
        }

        try
        {
            var daemon = await coordinator.DaemonForDatabase(databaseIdentifier).ConfigureAwait(false);
            await daemon.RestartHighWaterAgentAsync(token).ConfigureAwait(false);
            return " An auto-restart of the high-water agent was triggered (the mark was NOT advanced).";
        }
        catch (Exception e)
        {
            // Only this probe's own claim is given back
            if (previous is { } last)
            {
                Restarts.TryUpdate(databaseIdentifier, last, now);
            }
            else
            {
                Restarts.TryRemove(new KeyValuePair<string, DateTimeOffset>(databaseIdentifier, now));
            }

            return $" An auto-restart of the high-water agent was attempted but failed: {e.Message}.";
        }
    }

    private bool tryClaimRestart(string databaseIdentifier, DateTimeOffset now, TimeSpan window,
        out DateTimeOffset? previous)
    {
        while (true)
        {
            if (Restarts.TryGetValue(databaseIdentifier, out var last))
            {
                previous = last;
                if (now - last < window) return false;
                if (Restarts.TryUpdate(databaseIdentifier, now, last)) return true;
            }
            else
            {
                previous = null;
                if (Restarts.TryAdd(databaseIdentifier, now)) return true;
            }
        }
    }
}
