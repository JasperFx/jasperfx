using System.Collections.Concurrent;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JasperFx.Events.Daemon;

/// <summary>
///     The settings of a <see cref="ProjectionLagHealthCheck" /> (jasperfx#1359).
/// </summary>
/// <param name="MaxEventLag">
///     How far behind the high-water mark a shard may be before it counts as lagging. A shard lags when its sequence
///     is at or below <c>HighWaterMark - MaxEventLag</c>.
/// </param>
/// <param name="MaxSameLagTime">
///     When set, a lagging shard is only unhealthy once it has sat at the same sequence for this long, counted from the
///     first check that found it lagging there. Null, so any lagging shard is unhealthy.
/// </param>
public record ProjectionLagHealthCheckSettings(int MaxEventLag = 100, TimeSpan? MaxSameLagTime = null);

/// <summary>
///     What a <see cref="ProjectionLagHealthCheck" /> remembers between probes, for
///     <see cref="ProjectionLagHealthCheckSettings.MaxSameLagTime" /> (jasperfx#1359).
/// </summary>
/// <remarks>
///     Keep one per store registration, never one per process. Its keys are a database identifier and a shard
///     identity, and a single-database store's database is identified the same way whichever store it belongs to
///     (<c>"Polecat"</c>, <c>"Fisher"</c>), so two stores sharing a tracker would read each other's lagging shards as
///     their own, and one store's caught-up shard would restart the other's clock.
///     <see cref="ProjectionLagHealthCheck.CreateRegistration{TStore}" /> keeps one per registration.
/// </remarks>
public class ProjectionLagTracker
{
    /// <summary>
    ///     Every shard found lagging on the last check, keyed by <c>{database identifier}:{shard identity}</c>, with when
    ///     it was first seen lagging at its current sequence and that sequence.
    /// </summary>
    public ConcurrentDictionary<string, (DateTime LaggingSince, long Sequence)> LaggingShards { get; } = new();
}

/// <summary>
///     The projection-lag health check shared by Marten, Polecat and Fisher (jasperfx#1359). Unhealthy while a shard of
///     an async projection lags its high-water mark by <see cref="ProjectionLagHealthCheckSettings.MaxEventLag" /> events
///     or more, in any of the store's databases.
/// </summary>
/// <remarks>
///     <para>
///         Every shard of every <see cref="ProjectionLifecycle.Async" /> projection is checked, at its registered
///         version. A per-tenant shard (<c>Name:All:tenant</c>) is matched by the same parts, and is measured against
///         its own tenant's mark (<c>HighWaterMark:tenant</c>) when the database keeps one, otherwise against the
///         store-global mark. Subscriptions are not checked: pass the projection graph's <c>All</c>, which holds none.
///     </para>
///     <para>
///         Every database is checked, and the first one that is not Healthy is reported. A database with no
///         high-water mark yet is Healthy. Anything thrown while checking is reported as Unhealthy, with the exception.
///     </para>
///     <para>
///         It measures each shard <em>against</em> the high-water mark, so it cannot see a stopped high-water agent:
///         the mark freezes, the shards catch up to it, and the check goes Healthy. Each store's high-water health
///         check covers that, and the two are meant to run side by side.
///     </para>
/// </remarks>
public class ProjectionLagHealthCheck : IHealthCheck
{
    /// <summary>
    ///     The name each store registers its primary store's check under, <c>AsyncDaemonHealthCheck</c>.
    /// </summary>
    public const string DefaultName = "AsyncDaemonHealthCheck";

    private readonly IEnumerable<ISubscriptionSource> _projections;
    private readonly Func<CancellationToken, ValueTask<IReadOnlyList<IEventDatabase>>> _databases;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    ///     Build the check over one store.
    /// </summary>
    /// <param name="projections">
    ///     The store's registered projections, normally its projection graph's <c>All</c>. Read on every probe.
    /// </param>
    /// <param name="databases">Every database of the store, read on every probe.</param>
    /// <param name="settings">The lag thresholds.</param>
    /// <param name="timeProvider">The clock for <see cref="ProjectionLagHealthCheckSettings.MaxSameLagTime" />. The system clock when null.</param>
    /// <param name="tracker">
    ///     What the check remembers between probes. A check built once per probe, as a health check registration's
    ///     factory builds it, needs one that outlives it: see <see cref="ProjectionLagTracker" />. A new one when null.
    /// </param>
    public ProjectionLagHealthCheck(IEnumerable<ISubscriptionSource> projections,
        Func<CancellationToken, ValueTask<IReadOnlyList<IEventDatabase>>> databases,
        ProjectionLagHealthCheckSettings settings, TimeProvider? timeProvider = null,
        ProjectionLagTracker? tracker = null)
    {
        ArgumentNullException.ThrowIfNull(projections);
        ArgumentNullException.ThrowIfNull(databases);
        ArgumentNullException.ThrowIfNull(settings);

        _projections = projections;
        _databases = databases;
        Settings = settings;
        _timeProvider = timeProvider ?? TimeProvider.System;
        Tracker = tracker ?? new ProjectionLagTracker();
    }

    /// <summary>
    ///     Build the check over one store whose databases are listed without a cancellation token, such as
    ///     <see cref="IEventStore.AllDatabases" />. See the other constructor.
    /// </summary>
    public ProjectionLagHealthCheck(IEnumerable<ISubscriptionSource> projections,
        Func<ValueTask<IReadOnlyList<IEventDatabase>>> databases,
        ProjectionLagHealthCheckSettings settings, TimeProvider? timeProvider = null,
        ProjectionLagTracker? tracker = null)
        : this(projections, databasesIgnoringToken(databases), settings, timeProvider, tracker)
    {
    }

    private static Func<CancellationToken, ValueTask<IReadOnlyList<IEventDatabase>>> databasesIgnoringToken(
        Func<ValueTask<IReadOnlyList<IEventDatabase>>> databases)
    {
        ArgumentNullException.ThrowIfNull(databases);
        return _ => databases();
    }

    /// <summary>
    ///     The lag thresholds.
    /// </summary>
    public ProjectionLagHealthCheckSettings Settings { get; }

    /// <summary>
    ///     The lagging shards this check is timing.
    /// </summary>
    public ProjectionLagTracker Tracker { get; }

    // marten#6420: which version of a projection is served
    internal ProjectionRollouts? Rollouts { get; init; }

    /// <summary>
    ///     The name a store's own projection-lag check is registered under, <c>AsyncDaemonHealthCheck:{store type name}</c>,
    ///     for a store beside the primary one.
    /// </summary>
    public static string NameFor(Type storeType)
    {
        ArgumentNullException.ThrowIfNull(storeType);
        return $"{DefaultName}:{storeType.Name}";
    }

    /// <summary>
    ///     The shard identities the check compares: every shard of every async projection, at its registered version,
    ///     without a tenant.
    /// </summary>
    public static HashSet<string> AsyncShardIdentities(IEnumerable<ISubscriptionSource> projections)
        => AsyncShardIdentities(projections, null);

    /// <summary>
    ///     The shard identities the check compares: every shard of every async projection, at the version that is served,
    ///     without a tenant.
    /// </summary>
    public static HashSet<string> AsyncShardIdentities(IEnumerable<ISubscriptionSource> projections,
        ProjectionRollouts? rollouts)
    {
        ArgumentNullException.ThrowIfNull(projections);

        return projections
            .Where(x => x.Lifecycle == ProjectionLifecycle.Async)
            // marten#6420: a version that is still building behind a kept prior version is expected to lag, and nothing
            // reads it, so the prior version is the one that has to be healthy
            .SelectMany(x => x.ShardNames(), (source, name) =>
                ShardName.Compose(name.Name, name.ShardKey,
                    version: rollouts?.ServedVersionOf(name.Name) ?? source.PriorVersion ?? name.Version).Identity)
            .ToHashSet();
    }

    /// <summary>
    ///     A health check registration for the store registered as <typeparamref name="TStore" />, for a store's own
    ///     <c>Add*AsyncDaemonHealthCheck</c> to add to its <c>IHealthChecksBuilder</c>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The registration carries its own <see cref="ProjectionLagTracker" />, so each registration times its
    ///         store's shards alone. The check is built on every probe, from the <typeparamref name="TStore" /> in the
    ///         container, and the container's <see cref="TimeProvider" />, or the system clock when there is none.
    ///     </para>
    /// </remarks>
    /// <param name="name">The check's name, <see cref="DefaultName" /> or <see cref="NameFor" />.</param>
    /// <param name="settings">The lag thresholds.</param>
    /// <param name="projections">The store's registered projections, normally its projection graph's <c>All</c>.</param>
    /// <param name="databases">Every database of the store.</param>
    /// <param name="tags">The check's tags.</param>
    /// <typeparam name="TStore">The service the store is registered as.</typeparam>
    public static HealthCheckRegistration CreateRegistration<TStore>(string name,
        ProjectionLagHealthCheckSettings settings,
        Func<TStore, IEnumerable<ISubscriptionSource>> projections,
        Func<TStore, CancellationToken, ValueTask<IReadOnlyList<IEventDatabase>>> databases,
        IEnumerable<string>? tags = null) where TStore : class
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(projections);
        ArgumentNullException.ThrowIfNull(databases);

        var tracker = new ProjectionLagTracker();

        return new HealthCheckRegistration(name, services =>
            {
                var store = services.GetRequiredService<TStore>();
                return new ProjectionLagHealthCheck(projections(store), token => databases(store, token), settings,
                    services.GetService<TimeProvider>(), tracker) { Rollouts = (store as IEventStore)?.ProjectionRollouts };
            },
            failureStatus: null,
            tags: tags);
    }

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var projectionsToCheck = AsyncShardIdentities(_projections, Rollouts);

            var databases = await _databases(cancellationToken).ConfigureAwait(false);
            foreach (var database in databases)
            {
                var result = await CheckProjectionHealthAsync(database, projectionsToCheck, cancellationToken)
                    .ConfigureAwait(false);
                if (result.Status != HealthStatus.Healthy)
                {
                    return result;
                }
            }

            return HealthCheckResult.Healthy("Healthy");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy($"Unhealthy: {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     Check one database's shards against its high-water marks.
    /// </summary>
    /// <param name="database">The database.</param>
    /// <param name="projectionsToCheck">The shard identities to compare, from <see cref="AsyncShardIdentities" />.</param>
    /// <param name="cancellationToken">Cancels the progression read.</param>
    public async Task<HealthCheckResult> CheckProjectionHealthAsync(IEventDatabase database,
        HashSet<string> projectionsToCheck, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(projectionsToCheck);

        var allProgress = await database.AllProjectionProgress(cancellationToken).ConfigureAwait(false);

        // The store-global mark, and under per-tenant event partitioning one HighWaterMark:{tenant} per tenant
        var highWaterMarks = new Dictionary<string, long>();
        foreach (var progress in allProgress)
        {
            if (ShardName.TryParse(progress.ShardName, out var name) && name!.IsHighWaterMark)
            {
                highWaterMarks[name.TenantId ?? string.Empty] = progress.Sequence;
            }
        }

        if (highWaterMarks.Count == 0)
        {
            return HealthCheckResult.Healthy("Healthy");
        }

        var maxEventLag = Settings.MaxEventLag;
        var maxSameLagTime = Settings.MaxSameLagTime;

        var laggingProjections = allProgress
            .Where(x => isChecked(x.ShardName, projectionsToCheck))
            .Select(x => (x.ShardName, x.Sequence, HighWaterMark: highWaterMarkFor(x.ShardName, highWaterMarks)))
            .Where(x => x.HighWaterMark.HasValue && x.Sequence <= x.HighWaterMark.Value - maxEventLag)
            .ToArray();

        if (maxSameLagTime is null)
        {
            return laggingProjections.Length != 0
                ? HealthCheckResult.Unhealthy(
                    $"Unhealthy: Async projection sequence is more than {maxEventLag} events behind for projection(s): {string.Join(", ", laggingProjections.Select(x => x.ShardName))}")
                : HealthCheckResult.Healthy("Healthy");
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var keyPrefix = $"{database.Identifier}:";

        // marten#6189: the timestamp is when the shard was first seen lagging at its current sequence. It is kept while
        // the sequence stays put and reset only when the shard moves, so the check fires once the shard has sat still
        // for maxSameLagTime however often it is probed.
        var laggingTooLong = new List<string>();
        foreach (var lagging in laggingProjections)
        {
            var (laggingSince, _) = Tracker.LaggingShards.AddOrUpdate(
                keyPrefix + lagging.ShardName,
                static (_, sequence) => (sequence.Now, sequence.Sequence),
                static (_, existing, sequence) => existing.Sequence == sequence.Sequence
                    ? existing
                    : (sequence.Now, sequence.Sequence),
                (Now: now, lagging.Sequence));

            if (now.Subtract(laggingSince) >= maxSameLagTime)
            {
                laggingTooLong.Add(lagging.ShardName);
            }
        }

        // A shard that caught up starts its clock again the next time it lags
        var stillLagging = laggingProjections.Select(x => keyPrefix + x.ShardName).ToHashSet();
        foreach (var key in Tracker.LaggingShards.Keys)
        {
            if (key.StartsWith(keyPrefix, StringComparison.Ordinal) && !stillLagging.Contains(key))
            {
                Tracker.LaggingShards.TryRemove(key, out _);
            }
        }

        return laggingTooLong.Count != 0
            ? HealthCheckResult.Unhealthy(
                $"Unhealthy: Async projection sequence is more than {maxEventLag} events behind with same sequence for more than {maxSameLagTime} for projection(s): {string.Join(", ", laggingTooLong)}")
            : HealthCheckResult.Healthy("Healthy");
    }

    private static long? highWaterMarkFor(string shardName, Dictionary<string, long> highWaterMarks)
    {
        // A per-tenant shard measures against its own tenant's mark when the database keeps one
        if (ShardName.TryParse(shardName, out var parsed) && parsed!.TenantId != null &&
            highWaterMarks.TryGetValue(parsed.TenantId, out var tenantMark))
        {
            return tenantMark;
        }

        return highWaterMarks.TryGetValue(string.Empty, out var globalMark) ? globalMark : null;
    }

    private static bool isChecked(string shardName, HashSet<string> projectionsToCheck)
    {
        if (projectionsToCheck.Contains(shardName)) return true;

        // A per-tenant shard carries its tenant as a trailing segment
        return ShardName.TryParse(shardName, out var parsed) &&
               parsed is { IsHighWaterMark: false, TenantId: not null } &&
               projectionsToCheck.Contains(ShardName.Compose(parsed.Name, parsed.ShardKey, version: parsed.Version)
                   .Identity);
    }
}
