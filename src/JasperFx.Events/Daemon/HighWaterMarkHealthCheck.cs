using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JasperFx.Events.Daemon;

/// <summary>
///     The high-water health check shared by Marten, Polecat and Fisher (jasperfx#1532): Unhealthy when a database's
///     high-water agent has stopped, judged by <see cref="HighWaterMarkHealth" />. The store supplies how its rows are
///     read; the decision, the memory between probes and the auto-restart are shared.
/// </summary>
/// <remarks>
///     <para>
///         Every database is checked, and the first that is not Healthy is reported. A database with no high-water row
///         yet is Healthy, and forgets what the check remembered about it. Anything thrown is reported as Unhealthy,
///         with the exception.
///     </para>
///     <para>
///         A store that reads nothing of its own can use <see cref="ObserveFromProgressionAsync" />, which reads the
///         store-global mark from <see cref="IEventDatabase.AllProjectionProgress(CancellationToken)" /> and judges it by
///         the sequence gap. A store that keeps a poll time re-stamped on every cycle reads its own rows and judges them
///         by <see cref="HighWaterMarkSignal.PollCycle" />.
///     </para>
/// </remarks>
public class HighWaterMarkHealthCheck : IHealthCheck
{
    /// <summary>
    ///     The name each store registers its primary store's check under, <c>HighWaterHealthCheck</c>.
    /// </summary>
    public const string DefaultName = "HighWaterHealthCheck";

    private readonly Func<HighWaterMarkScope> _scope;
    private readonly Func<CancellationToken, ValueTask<IReadOnlyList<IEventDatabase>>> _databases;
    private readonly Func<IEventDatabase, CancellationToken, Task<IReadOnlyList<HighWaterMarkObservation>>> _observe;
    private readonly TimeProvider _timeProvider;
    private readonly Func<IProjectionCoordinator?> _coordinator;

    /// <summary>
    ///     Build the check over one store.
    /// </summary>
    /// <param name="scope">
    ///     Whether the store's marks are judged, read on every probe; normally <see cref="HighWaterMarkHealth.ScopeFor" />
    ///     over the store's options.
    /// </param>
    /// <param name="databases">Every database to check, read on every probe. A store applies its own filters here.</param>
    /// <param name="observe">
    ///     The high-water rows of one database the store wants judged, or <see cref="ObserveFromProgressionAsync" />.
    /// </param>
    /// <param name="settings">The thresholds.</param>
    /// <param name="timeProvider">The clock. The system clock when null.</param>
    /// <param name="tracker">
    ///     What the check remembers between probes. A check built once per probe needs one that outlives it: see
    ///     <see cref="HighWaterMarkTracker" />. A new one when null.
    /// </param>
    /// <param name="coordinator">
    ///     The projection coordinator to restart the agent through, for
    ///     <see cref="HighWaterMarkHealthSettings.AutoRestart" />. Read only when a restart is due.
    /// </param>
    public HighWaterMarkHealthCheck(Func<HighWaterMarkScope> scope,
        Func<CancellationToken, ValueTask<IReadOnlyList<IEventDatabase>>> databases,
        Func<IEventDatabase, CancellationToken, Task<IReadOnlyList<HighWaterMarkObservation>>> observe,
        HighWaterMarkHealthSettings settings, TimeProvider? timeProvider = null, HighWaterMarkTracker? tracker = null,
        Func<IProjectionCoordinator?>? coordinator = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(databases);
        ArgumentNullException.ThrowIfNull(observe);
        ArgumentNullException.ThrowIfNull(settings);

        _scope = scope;
        _databases = databases;
        _observe = observe;
        Settings = settings;
        _timeProvider = timeProvider ?? TimeProvider.System;
        Tracker = tracker ?? new HighWaterMarkTracker();
        _coordinator = coordinator ?? (() => null);
    }

    /// <summary>The thresholds.</summary>
    public HighWaterMarkHealthSettings Settings { get; }

    /// <summary>What the check remembers between probes.</summary>
    public HighWaterMarkTracker Tracker { get; }

    /// <summary>
    ///     The name a store's own high-water check is registered under, <c>HighWaterHealthCheck:{store type name}</c>,
    ///     for a store beside the primary one.
    /// </summary>
    public static string NameFor(Type storeType)
    {
        ArgumentNullException.ThrowIfNull(storeType);
        return $"{DefaultName}:{storeType.Name}";
    }

    /// <summary>
    ///     The store-global mark from <see cref="IEventDatabase.AllProjectionProgress(CancellationToken)" />, judged by the
    ///     sequence gap. Empty while the database has no mark. Per-tenant marks are left out: a gap against the store's
    ///     highest sequence says nothing about one tenant's mark.
    /// </summary>
    public static async Task<IReadOnlyList<HighWaterMarkObservation>> ObserveFromProgressionAsync(
        IEventDatabase database, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(database);

        var progress = await database.AllProjectionProgress(token).ConfigureAwait(false);
        return progress
            .Where(x => string.Equals(x.ShardName, ShardState.HighWaterMark, StringComparison.Ordinal))
            .Select(x => new HighWaterMarkObservation(database.Identifier, x.ShardName, x.Sequence))
            .ToList();
    }

    /// <summary>
    ///     A health check registration for the store registered as <typeparamref name="TStore" />, for a store's own
    ///     <c>Add*HighWaterHealthCheck</c> to add to its <c>IHealthChecksBuilder</c>. The registration carries its own
    ///     <see cref="HighWaterMarkTracker" />; the check is built on every probe, from the <typeparamref name="TStore" />
    ///     and <see cref="TimeProvider" /> in the container (the system clock when there is none).
    /// </summary>
    /// <param name="name">The check's name, <see cref="DefaultName" /> or <see cref="NameFor" />.</param>
    /// <param name="settings">The thresholds.</param>
    /// <param name="scope">Whether the store's marks are judged, read on every probe.</param>
    /// <param name="databases">Every database to check, from the container and the store.</param>
    /// <param name="observe">
    ///     The high-water rows of one database the store wants judged. Null for <see cref="ObserveFromProgressionAsync" />.
    /// </param>
    /// <param name="coordinator">The coordinator that restarts the agent, from the container. Null for none.</param>
    /// <param name="tags">The check's tags.</param>
    /// <typeparam name="TStore">The service the store is registered as.</typeparam>
    public static HealthCheckRegistration CreateRegistration<TStore>(string name,
        HighWaterMarkHealthSettings settings,
        Func<TStore, HighWaterMarkScope> scope,
        Func<IServiceProvider, TStore, CancellationToken, ValueTask<IReadOnlyList<IEventDatabase>>> databases,
        Func<TStore, IEventDatabase, CancellationToken, Task<IReadOnlyList<HighWaterMarkObservation>>>? observe,
        Func<IServiceProvider, IProjectionCoordinator?>? coordinator,
        IEnumerable<string>? tags = null) where TStore : class
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(databases);

        var tracker = new HighWaterMarkTracker();

        return new HealthCheckRegistration(name, services =>
            {
                var store = services.GetRequiredService<TStore>();
                return new HighWaterMarkHealthCheck(() => scope(store), token => databases(services, store, token),
                    observe == null ? ObserveFromProgressionAsync : (database, token) => observe(store, database, token),
                    settings, services.GetService<TimeProvider>(), tracker,
                    coordinator == null ? null : () => coordinator(services));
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
            var scope = _scope();
            if (!scope.Judge)
            {
                return HealthCheckResult.Healthy(scope.Reason ?? HighWaterMarkHealth.Healthy);
            }

            foreach (var database in await _databases(cancellationToken).ConfigureAwait(false))
            {
                var result = await CheckDatabaseAsync(database, scope, cancellationToken).ConfigureAwait(false);
                if (result.Status != HealthStatus.Healthy)
                {
                    return result;
                }
            }

            return HealthCheckResult.Healthy(HighWaterMarkHealth.Healthy);
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy($"Unhealthy: {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     Check one database's high-water rows.
    /// </summary>
    public async Task<HealthCheckResult> CheckDatabaseAsync(IEventDatabase database, HighWaterMarkScope scope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(scope);

        var observations = await _observe(database, cancellationToken).ConfigureAwait(false);
        if (observations.Count == 0)
        {
            // The daemon has not run against this database yet. Not a fault.
            Tracker.Forget(database.Identifier);
            return HealthCheckResult.Healthy(HighWaterMarkHealth.Healthy);
        }

        var now = _timeProvider.GetUtcNow();
        long? highest = null; // read lazily, only for a row judged by the gap

        foreach (var observation in observations)
        {
            if (observation.Signal == HighWaterMarkSignal.SequenceGap)
            {
                if (!scope.JudgeSequenceGap)
                {
                    Tracker.Forget(observation.DatabaseIdentifier, observation.ShardName);
                    continue;
                }

                highest ??= await database.FetchHighestEventSequenceNumber(cancellationToken).ConfigureAwait(false);
            }

            var verdict = Tracker.Judge(observation, highest, Settings, now);
            if (verdict.IsHealthy) continue;

            var restartNote = await Tracker
                .TryRestartAsync(_coordinator(), database.Identifier, Settings, now, cancellationToken)
                .ConfigureAwait(false);

            return HealthCheckResult.Unhealthy(verdict.Description + restartNote);
        }

        // Healthy everywhere, so the next stall starts a new restart window
        Tracker.Restarts.TryRemove(database.Identifier, out _);
        return HealthCheckResult.Healthy(HighWaterMarkHealth.Healthy);
    }
}
