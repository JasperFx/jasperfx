using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JasperFx.Events.Daemon;

/// <summary>
///     The parked-identities health check shared by Marten, Polecat and Fisher (jasperfx#1532, from marten#6122,
///     polecat#1105 and fisher#652). <see cref="HealthStatus.Degraded" /> while any projection identity is parked in any
///     of the store's databases, <see cref="HealthStatus.Unhealthy" /> while a shard is paused at the parking cap
///     (<see cref="ShardFailureCategory.ParkedLimitReached" />), Healthy otherwise.
/// </summary>
/// <remarks>
///     <para>
///         A parked identity's document is stuck at its last good state until someone replays or discards it, but the
///         rest of the projection keeps going, so that is Degraded. A shard that hit the cap has stopped altogether, so
///         that is Unhealthy.
///     </para>
///     <para>
///         The parked counts and identities come from <see cref="IEventDatabase.FetchParkedCountsAsync" /> and
///         <see cref="IEventDatabase.FetchParkedIdentitiesAsync" /> in every database, so any node can run the check.
///         A shard paused at the cap is found in two places: the <see cref="ShardState.Failure" /> of each database's
///         <see cref="IEventDatabase.AllProjectionProgress(CancellationToken)" /> (a store that persists the failure
///         columns, so a node that does not run the shard sees it too), and the agents of the daemons this process
///         runs, when the check is given them. Never ask a coordinator for <c>DaemonForDatabase</c> to feed it: a health
///         check must not start a daemon by asking.
///     </para>
///     <para>
///         While Degraded the description lists the parked identities, at most <see cref="IdentitiesListedPerProjection" />
///         of each projection, as <c>id (natural key)</c> when the stream has a natural key, and the result's
///         <see cref="HealthCheckResult.Data" /> carries the listed identities by projection name. Anything thrown is
///         reported as Unhealthy, with the exception.
///     </para>
/// </remarks>
public class ParkedIdentityHealthCheck : IHealthCheck
{
    /// <summary>
    ///     The name each store registers its primary store's check under, <c>ParkedIdentitiesHealthCheck</c>.
    /// </summary>
    public const string DefaultName = "ParkedIdentitiesHealthCheck";

    /// <summary>
    ///     How many parked identities of each projection the description lists by name (marten#6132). The counts still
    ///     cover all of them.
    /// </summary>
    public const int IdentitiesListedPerProjection = 10;

    /// <summary>The description while nothing is parked and no shard is paused at the cap.</summary>
    public const string NothingParked = "No projection identities are parked.";

    private static readonly IReadOnlyList<IProjectionDaemon> NoDaemons = Array.Empty<IProjectionDaemon>();

    private readonly Func<CancellationToken, ValueTask<IReadOnlyList<IEventDatabase>>> _databases;
    private readonly Func<CancellationToken, ValueTask<IReadOnlyList<IProjectionDaemon>>> _runningDaemons;

    /// <summary>
    ///     Build the check over one store.
    /// </summary>
    /// <param name="databases">Every database of the store, read on every probe.</param>
    /// <param name="runningDaemons">
    ///     The daemons this process runs for the store, normally its projection coordinator's
    ///     <see cref="IProjectionCoordinator.AllDaemonsAsync" />, read on every probe. Null when the process runs none,
    ///     or when the store persists the shard failure columns and the progression is enough.
    /// </param>
    public ParkedIdentityHealthCheck(Func<CancellationToken, ValueTask<IReadOnlyList<IEventDatabase>>> databases,
        Func<CancellationToken, ValueTask<IReadOnlyList<IProjectionDaemon>>>? runningDaemons = null)
    {
        ArgumentNullException.ThrowIfNull(databases);

        _databases = databases;
        _runningDaemons = runningDaemons ?? (_ => new ValueTask<IReadOnlyList<IProjectionDaemon>>(NoDaemons));
    }

    /// <summary>
    ///     The name a store's own parked-identities check is registered under,
    ///     <c>ParkedIdentitiesHealthCheck:{store type name}</c>, for a store beside the primary one.
    /// </summary>
    public static string NameFor(Type storeType)
    {
        ArgumentNullException.ThrowIfNull(storeType);
        return $"{DefaultName}:{storeType.Name}";
    }

    /// <summary>
    ///     The running daemons of a projection coordinator, for <c>runningDaemons</c>. Reads
    ///     <see cref="IProjectionCoordinator.AllDaemonsAsync" /> only, so it never starts a daemon. No daemons when the
    ///     coordinator is null.
    /// </summary>
    public static Func<CancellationToken, ValueTask<IReadOnlyList<IProjectionDaemon>>> DaemonsOf(
        IProjectionCoordinator? coordinator)
        => coordinator == null
            ? _ => new ValueTask<IReadOnlyList<IProjectionDaemon>>(NoDaemons)
            : _ => coordinator.AllDaemonsAsync();

    /// <summary>
    ///     A health check registration for the store registered as <typeparamref name="TStore" />, for a store's own
    ///     <c>Add*ParkedIdentitiesHealthCheck</c> to add to its <c>IHealthChecksBuilder</c>. The check is built on every
    ///     probe, from the <typeparamref name="TStore" /> in the container.
    /// </summary>
    /// <param name="name">The check's name, <see cref="DefaultName" /> or <see cref="NameFor" />.</param>
    /// <param name="databases">Every database of the store.</param>
    /// <param name="runningDaemons">
    ///     The daemons this process runs for the store, from the container and the store; normally its coordinator's
    ///     through <see cref="DaemonsOf" />. Null to read the progression alone.
    /// </param>
    /// <param name="tags">The check's tags.</param>
    /// <typeparam name="TStore">The service the store is registered as.</typeparam>
    public static HealthCheckRegistration CreateRegistration<TStore>(string name,
        Func<TStore, CancellationToken, ValueTask<IReadOnlyList<IEventDatabase>>> databases,
        Func<IServiceProvider, TStore, CancellationToken, ValueTask<IReadOnlyList<IProjectionDaemon>>>? runningDaemons,
        IEnumerable<string>? tags = null) where TStore : class
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(databases);

        return new HealthCheckRegistration(name, services =>
            {
                var store = services.GetRequiredService<TStore>();
                return new ParkedIdentityHealthCheck(token => databases(store, token),
                    runningDaemons == null ? null : token => runningDaemons(services, store, token));
            },
            failureStatus: null,
            tags: tags);
    }

    /// <summary>
    ///     How one parked identity is written in the description: <c>id (natural key)</c> when the stream has a natural
    ///     key, otherwise the id alone.
    /// </summary>
    public static string Describe(ParkedIdentity parked)
    {
        ArgumentNullException.ThrowIfNull(parked);
        return parked.NaturalKey == null ? parked.IdentityText : $"{parked.IdentityText} ({parked.NaturalKey})";
    }

    /// <inheritdoc />
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var databases = await _databases(cancellationToken).ConfigureAwait(false);

            var capped = await pausedAtTheCapAsync(databases, cancellationToken).ConfigureAwait(false);
            if (capped.Count > 0)
            {
                return HealthCheckResult.Unhealthy(
                    $"Paused at the parking cap: {string.Join(", ", capped)}. Fix the projection, replay or discard what's parked, then restart the shard.");
            }

            var parked = new List<string>();
            var counted = new List<(IEventDatabase Database, ParkedShardCount Count)>();
            var total = 0;
            foreach (var database in databases)
            {
                foreach (var count in await database.FetchParkedCountsAsync(null, cancellationToken)
                             .ConfigureAwait(false))
                {
                    if (count.Count <= 0) continue;

                    total += count.Count;
                    parked.Add($"{count.ProjectionName} (tenant {count.TenantId}): {count.Count}");
                    counted.Add((database, count));
                }
            }

            if (total == 0) return HealthCheckResult.Healthy(NothingParked);

            var (listing, identities) = await listParkedAsync(counted, cancellationToken).ConfigureAwait(false);

            return HealthCheckResult.Degraded(
                $"{total} projection {(total == 1 ? "identity is" : "identities are")} parked: {string.Join(", ", parked)}. " +
                $"Parked identities: {listing}",
                data: identities.ToDictionary(x => x.Key, x => (object)x.Value.ToArray()));
        }
        catch (Exception e)
        {
            return HealthCheckResult.Unhealthy($"Unhealthy: {e.Message}", e);
        }
    }

    private async Task<List<string>> pausedAtTheCapAsync(IReadOnlyList<IEventDatabase> databases,
        CancellationToken token)
    {
        // Ordered and de-duplicated: the same shard can be reported by the progression and by a running daemon
        var capped = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var daemon in await _runningDaemons(token).ConfigureAwait(false))
        {
            foreach (var agent in daemon.CurrentAgents())
            {
                if (agent.Failure?.Category == ShardFailureCategory.ParkedLimitReached)
                {
                    capped.Add(agent.Name.Identity);
                }
            }
        }

        // What every node wrote, where the progression carries the failure. A Started state clears it, so a row still
        // saying ParkedLimitReached is a shard that has not run since.
        foreach (var database in databases)
        {
            foreach (var state in await database.AllProjectionProgress(token).ConfigureAwait(false))
            {
                if (state.Failure?.Category == ShardFailureCategory.ParkedLimitReached)
                {
                    capped.Add(state.ShardName);
                }
            }
        }

        return capped.ToList();
    }

    // marten#6132 / polecat#1117 / fisher#667: the first few parked identities of each projection, by id and natural key
    private static async Task<(string Listing, Dictionary<string, List<string>> Identities)> listParkedAsync(
        List<(IEventDatabase Database, ParkedShardCount Count)> counted, CancellationToken token)
    {
        var listings = new List<string>();
        var identities = new Dictionary<string, List<string>>();

        foreach (var projection in counted.GroupBy(x => x.Count.ProjectionName)
                     .OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var shown = new List<string>();
            foreach (var database in projection.Select(x => x.Database).Distinct())
            {
                if (shown.Count >= IdentitiesListedPerProjection) break;

                var rows = await database.FetchParkedIdentitiesAsync(new ParkedIdentityQuery
                {
                    ProjectionName = projection.Key,
                    Limit = IdentitiesListedPerProjection - shown.Count
                }, token).ConfigureAwait(false);

                shown.AddRange(rows.Take(IdentitiesListedPerProjection - shown.Count).Select(Describe));
            }

            if (shown.Count == 0) continue;

            identities[projection.Key] = shown;

            // Rows can come and go between the counts and the listing, so never a negative "more"
            var more = projection.Sum(x => x.Count.Count) - shown.Count;
            listings.Add($"{projection.Key}: {string.Join(", ", shown)}{(more > 0 ? $" and {more} more" : "")}");
        }

        return (string.Join("; ", listings), identities);
    }
}
