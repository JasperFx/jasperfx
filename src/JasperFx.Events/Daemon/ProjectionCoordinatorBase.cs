using JasperFx.Core;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;
using Polly;

namespace JasperFx.Events.Daemon;

/// <summary>
/// Shared leadership-election + agent-lifecycle loop for the projection coordinator.
/// Lifted from the slot-for-slot duplicate that lived in Marten's
/// <c>ProjectionCoordinator.executeAsync</c> and Polecat's
/// <c>ProjectionCoordinator.ExecuteAsync</c> (Polecat's own xmldoc said it
/// "mirrors Marten's executeAsync loop slot-for-slot").
/// </summary>
/// <remarks>
/// Everything the loop touches is already on a lifted contract
/// (<see cref="IProjectionDistributor"/>, <see cref="IProjectionDaemon"/>,
/// <see cref="IProjectionSet"/>, <see cref="ISubscriptionAgent"/>), so the only
/// store-specific seams are: how a database resolves to an
/// <see cref="IProjectionDaemon"/> (kept in the subclass behind
/// <see cref="ResolveDaemon"/> so each store keeps its own daemon cache and
/// concurrency model), and the three <see cref="IProjectionCoordinator"/> daemon
/// accessors which need each store's tenancy/database resolution.
///
/// This lift also normalizes two real divergences (see #326):
/// <list type="bullet">
///   <item>Agent-start resilience — Marten wrapped <c>StartAgentAsync</c> in a
///   <see cref="ResiliencePipeline"/> with eject-paused-shard + release-lock on
///   failure; Polecat called it raw. The shared loop adopts Marten's resilient
///   variant, so Polecat gains lock-release-on-failure.</item>
///   <item>Pause/Resume/Stop bookkeeping — normalized on Marten's single
///   cancellation-source + awaited runner model rather than Polecat's separate
///   paused/cts/task tracking.</item>
/// </list>
///
/// Part of the Critter Stack 2026 dedupe pillar
/// (<see href="https://github.com/JasperFx/jasperfx/issues/214">#214</see>).
/// </remarks>
public abstract class ProjectionCoordinatorBase : IProjectionCoordinator
{
    private readonly ILogger _logger;
    private readonly ResiliencePipeline _resilience;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _leadershipPollingTime;
    private readonly TimeSpan _agentPauseTime;
    private readonly TimeSpan _healthCheckPollingTime;

    private CancellationTokenSource? _cancellation;
    private Task? _runner;

    // marten#6348: the database instance behind each identifier in the last distribution, read and written only by
    // the leadership loop (and cleared by a stop after the loop has drained)
    private Dictionary<string, IProjectionDatabase> _distributedDatabases = new();

    // #1148: one lifecycle transition at a time. _cancellation and _runner are shared fields that
    // Start/Pause/Stop read, await across, then dispose and replace, and CancellationTokenSource is not
    // safe to dispose concurrently with any other member. Overlapping callers are real: RunCommand stops
    // the host again when ApplicationStopping fires, so a WebApplicationFactory/Alba teardown has two
    // IHost.StopAsync calls in flight, and Marten's ProjectionCoordinator.DisposeAsync is a third path
    // into StopAsync. Holding this across the whole transition (not just the runner teardown) also keeps
    // the daemon fan-out, disposal and ReleaseAllLocks from running twice at once, and stops a ResumeAsync
    // from starting a fresh loop between a StopAsync's drain and its lock release. The leadership loop
    // itself never takes it, so draining the runner while holding it cannot deadlock.
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    /// <summary>
    /// The distributor that decides which (database × shards) sets this node should
    /// try to run, and negotiates the per-set leadership locks. Null when the coordinator
    /// is constructed in a "nothing to coordinate" state — see the <see cref="ProjectionCoordinatorBase"/>
    /// ctor remarks.
    /// </summary>
    public IProjectionDistributor? Distributor { get; }

    /// <param name="distributor">
    /// May be null. A coordinator can be legitimately constructed but never started when the
    /// async daemon is <c>Disabled</c>: there is no distribution work, so a store's
    /// <c>BuildDistributor</c> naturally returns null in that mode. In that case
    /// <see cref="StartAsync"/> no-ops and the loop never runs. See
    /// <see href="https://github.com/JasperFx/jasperfx/issues/352">#352</see>.
    /// </param>
    protected ProjectionCoordinatorBase(
        IProjectionDistributor? distributor,
        ILogger logger,
        ResiliencePipeline resilience,
        TimeProvider timeProvider,
        TimeSpan leadershipPollingTime,
        TimeSpan agentPauseTime,
        TimeSpan healthCheckPollingTime)
    {
        Distributor = distributor;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _resilience = resilience ?? throw new ArgumentNullException(nameof(resilience));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _leadershipPollingTime = leadershipPollingTime;
        _agentPauseTime = agentPauseTime;
        _healthCheckPollingTime = healthCheckPollingTime;
    }

    /// <summary>
    /// Resolve (and cache, in the subclass) the <see cref="IProjectionDaemon"/> that
    /// runs the shards for the given set's database. Kept in the subclass so each store
    /// keeps its own cache + concurrency model (Marten: ImHashMap + double-checked lock;
    /// Polecat: a plain dictionary under single-threaded execution).
    /// </summary>
    protected abstract IProjectionDaemon ResolveDaemon(IProjectionSet set);

    /// <summary>
    /// A snapshot of the daemons currently resolved/cached by the subclass. Used by the
    /// loop's pause-time heuristic and by Pause/Stop to fan out across every running daemon.
    /// </summary>
    protected abstract IReadOnlyList<IProjectionDaemon> ResolvedDaemons();

    /// <summary>
    /// Drop every daemon from the subclass cache. Called by <see cref="StopAsync"/> after it has
    /// disposed the resolved daemons (marten#5055): without this, the cache keeps handing back
    /// disposed daemons — a second Pause/Stop fans <c>StopAllAsync</c> out over them (one
    /// ObjectDisposedException error log per daemon), and a later <see cref="ResumeAsync"/> or
    /// daemon accessor returns a dead instance instead of rebuilding a fresh one. After this runs,
    /// <see cref="ResolvedDaemons"/> must return empty.
    /// </summary>
    protected abstract void ClearResolvedDaemons();

    /// <summary>
    /// marten#6348: drop the one cached daemon for <paramref name="databaseIdentifier" />, because that database has
    /// left the distribution: a tenant database that was evicted, or replaced by a new instance with the same
    /// identifier when the tenant was enabled again. Return true, with the daemon that was cached (or null when there
    /// was none), and the coordinator stops and disposes it; the next <see cref="ResolveDaemon" /> for that identifier
    /// must then build a new daemon over the new database.
    /// </summary>
    /// <remarks>
    /// The default returns false, meaning this store's cache can't drop a single daemon. The coordinator then starts
    /// over: it stops and disposes every resolved daemon, calls <see cref="ClearResolvedDaemons" /> and releases every
    /// lock, and the next pass of the loop builds and starts them again. Correct, but every database's projections
    /// pause for a pass, so a store with per-database daemons should override this.
    /// </remarks>
    protected virtual bool TryRemoveResolvedDaemon(string databaseIdentifier, out IProjectionDaemon? daemon)
    {
        daemon = null;
        return false;
    }

    /// <summary>
    /// marten#6420: the store's rollouts. The loop looks for new releases before every distribution, so a version
    /// registered with <see cref="AsyncOptions.StartWhenReleased"/> starts within a leadership polling cycle of its
    /// release. Null, the default, for a store without them. The distributor has to be built over
    /// <c>IEventStore&lt;TOperations, TQuerySession&gt;.StartableShards()</c>, which leaves held versions out.
    /// </summary>
    protected virtual ProjectionRollouts? Rollouts => null;

    /// <inheritdoc />
    public abstract IProjectionDaemon DaemonForMainDatabase();

    /// <inheritdoc />
    public abstract ValueTask<IProjectionDaemon> DaemonForDatabase(string databaseIdentifier);

    /// <inheritdoc />
    public abstract ValueTask<IReadOnlyList<IProjectionDaemon>> AllDaemonsAsync();

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // No distributor means there is nothing to coordinate (e.g. a Disabled async daemon).
        // The coordinator was constructed but should never spin up its leadership loop. See #352.
        if (Distributor == null)
        {
            return;
        }

        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await startRunnerAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    // Caller must hold _lifecycle.
    private async Task startRunnerAsync()
    {
        // #592: cancel AND drain any existing loop before starting another one. Disposing a
        // CancellationTokenSource does not cancel it, so the previous StartAsync used to leave
        // executeAsync polling forever against a token that never trips, over a task that no
        // drainRunner would ever await. A bare ResumeAsync (no preceding PauseAsync) orphaned a
        // live loop for the rest of the process, and that orphan then:
        //
        //  * re-attained the leadership lock right after StopAsync released it, so a stopped
        //    coordinator quietly held leadership again, and
        //  * stranded the advisory-lock handle it won after the lock's DisposeAsync had drained
        //    (JasperFx/weasel#396) — a permanent 'idle in transaction' session that Marten's
        //    high-water gap detection reads as a live pre-gap reserver (JasperFx/marten#5090).
        //
        // Draining here makes a double StartAsync equivalent to PauseAsync + StartAsync, which is
        // what every caller already assumes.
        await stopRunnerAsync().ConfigureAwait(false);

        // Captured locally so the runner never reads the field, which a later stop disposes and clears.
        var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        _runner = Task.Run(() => executeAsync(cancellation.Token), cancellation.Token);
    }

    // Cancel the leadership loop, wait for it to actually exit, and clear the bookkeeping so
    // nothing can await or cancel a dead runner twice. Caller must hold _lifecycle.
    private async Task stopRunnerAsync()
    {
        if (_cancellation == null && _runner == null) return;

        if (_cancellation != null)
        {
            await _cancellation.CancelAsync().ConfigureAwait(false);
        }

        await drainRunner().ConfigureAwait(false);

        _cancellation?.SafeDispose();
        _cancellation = null;
        _runner = null;
    }

    /// <inheritdoc />
    public async Task PauseAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await pauseCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    // Caller must hold _lifecycle.
    private async Task pauseCoreAsync()
    {
        _logger.LogInformation("Pausing ProjectionCoordinator");

        // #592: same cancel-then-drain the start path uses, so the loop is provably gone before
        // anything downstream (StopAsync's ReleaseAllLocks) runs, and the spent source is not left
        // behind for a later call to cancel or dispose a second time.
        await stopRunnerAsync().ConfigureAwait(false);

        foreach (var daemon in ResolvedDaemons())
        {
            try
            {
                await daemon.StopAllAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException exception)
            {
                // marten#5055: at shutdown a second Pause/Stop can fan out over daemons the first
                // pass already disposed. There is nothing left to stop, so this is not an error —
                // same philosophy as the jasperfx#499 disposed-data-source handling in executeAsync.
                _logger.LogDebug(exception,
                    "Projection daemon was already disposed while pausing; this is benign during shutdown");
            }
            catch (OperationCanceledException exception)
            {
                // jasperfx#1425: stopping a daemon's agents while pausing can surface their own cancellation.
                // The pause asked for exactly that, so it is not an error either.
                _logger.LogDebug(exception,
                    "Projection daemon agents were cancelled while pausing; this is benign during a pause or shutdown");
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Error while trying to stop daemon agents");
            }
        }
    }

    /// <inheritdoc />
    public Task ResumeAsync()
    {
        return StartAsync(default);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Safe to call concurrently with itself and with <see cref="StartAsync"/>, <see cref="PauseAsync"/>
    /// and <see cref="ResumeAsync"/>: lifecycle calls are serialized, so an overlapping stop waits for the
    /// one in flight and then finds nothing left to tear down (#1148). The token is deliberately not used
    /// for that wait, so a shutdown always completes its teardown.
    /// </remarks>
    public virtual async Task StopAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await stopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    // Caller must hold _lifecycle.
    private async Task stopCoreAsync()
    {
        await pauseCoreAsync().ConfigureAwait(false);

        foreach (var daemon in ResolvedDaemons())
        {
            daemon.SafeDispose();
        }

        // marten#5055: the daemons above are dead; purge them from the subclass cache so a second
        // StopAsync has nothing to fan out over and a later ResumeAsync builds fresh daemons.
        ClearResolvedDaemons();
        _distributedDatabases = new Dictionary<string, IProjectionDatabase>();

        var distributor = Distributor;
        if (distributor != null)
        {
            try
            {
                await distributor.ReleaseAllLocks().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error trying to release subscription agent locks");
            }
        }
    }

    private async Task drainRunner()
    {
        if (_runner == null) return;

        try
        {
#pragma warning disable VSTHRD003
            await _runner.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (TaskCanceledException)
        {
            // Nothing, just from shutting down
        }
        catch (OperationCanceledException)
        {
            // Nothing, just from shutting down
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error while trying to stop the ProjectionCoordinator");
        }
    }

    private async Task executeAsync(CancellationToken stoppingToken)
    {
        // StartAsync only reaches here with a non-null distributor; capture it locally so the
        // null-state flows cleanly through the loop and the nested start path.
        var distributor = Distributor;
        if (distributor == null) return;

        await distributor.RandomWait(stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (Rollouts is { } rollouts)
                {
                    await rollouts.RefreshAsync(stoppingToken).ConfigureAwait(false);
                }

                var sets = await distributor.BuildDistributionAsync().ConfigureAwait(false);

                // marten#6348: before anything resolves a daemon or a lock by database identifier, retire the ones
                // that belong to a database that has left the distribution or been replaced
                await retireDepartedDatabasesAsync(distributor, sets).ConfigureAwait(false);

                foreach (var set in sets)
                {
                    if (stoppingToken.IsCancellationRequested) return;

                    // Is it already running here?
                    if (distributor.HasLock(set))
                    {
                        var daemon = ResolveDaemon(set);
                        await startAgentsIfNecessaryAsync(distributor, set, daemon, stoppingToken).ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        if (await distributor.TryAttainLockAsync(set, stoppingToken).ConfigureAwait(false))
                        {
                            var daemon = ResolveDaemon(set);
                            await startAgentsIfNecessaryAsync(distributor, set, daemon, stoppingToken).ConfigureAwait(false);
                        }
                        else
                        {
                            // We don't hold the lock, so we might've lost it due to a database
                            // outage. Make sure any agents are no longer running on this node.
                            var daemon = ResolveDaemon(set);
                            await stopAgentsIfNecessaryAsync(set, daemon).ConfigureAwait(false);
                        }
                    }
                    catch (ObjectDisposedException e)
                    {
                        // Shutdown drain race (jasperfx#499 / marten#4874 case B): the underlying
                        // data source (e.g. NpgsqlDataSource) is being disposed out from under an
                        // in-flight lock attempt. Re-polling would hammer a dead pool and amplify
                        // one racing OpenAsync into the burst of ObjectDisposedException aborts that
                        // #4874 measured. The data source is gone for good, so terminate the loop
                        // instead of treating this as a transient "will retry later" error.
                        _logger.LogInformation(e,
                            "Data source disposed while attaining a lock for set {Name} and lock id {LockId}; stopping the projection coordinator loop",
                            set.Names.Select(x => x.Identity).Join(", "), set.LockId);
                        return;
                    }
                    catch (Exception e)
                    {
                        // A cancellation that surfaces wrapped (not a bare OperationCanceledException)
                        // must terminate the loop the same way the outer catch does, rather than being
                        // logged as a lock error and re-polled against a shutting-down data source.
                        if (stoppingToken.IsCancellationRequested)
                        {
                            return;
                        }

                        // jasperfx#1409: Warning, not Error. The loop retries on its next pass and recovers by
                        // itself once the database answers again (a transient connection failure is the usual
                        // cause), so an Error here made a handled condition look like a service failure.
                        _logger.LogWarning(e,
                            "Error trying to attain a lock for set {Name} and lock id {LockId}. Will retry later",
                            set.Names.Select(x => x.Identity).Join(", "), set.LockId);
                        await Task.Delay(_leadershipPollingTime, stoppingToken).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception e)
            {
                if (stoppingToken.IsCancellationRequested)
                {
                    return;
                }

                // Only really expect any errors if there are dynamic tenants in place
                _logger.LogError(e, "Error trying to resolve projection distributions");
            }

            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                if (ResolvedDaemons().Any(x => x.HasAnyPaused()))
                {
                    await Task.Delay(_agentPauseTime, stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(_leadershipPollingTime, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (TaskCanceledException)
            {
                // just get out of here, this signals a graceful shutdown attempt
            }
            catch (OperationCanceledException)
            {
                // Nothing, just from shutting down
            }
        }
    }

    /// <summary>
    /// marten#6348: a database that was in the last distribution and isn't in this one (a tenant database that was
    /// evicted), or is in it as a different instance (the tenant was enabled again, and a new database object took the
    /// old identifier), leaves behind the daemon and the lock built for the old instance. Both are cached by
    /// identifier, so without this the new database would get the old database's daemon, whose agents never advance
    /// once that database is disposed, and its lock, which may sit on a disposed data source.
    /// </summary>
    private async Task retireDepartedDatabasesAsync(IProjectionDistributor distributor, IReadOnlyList<IProjectionSet> sets)
    {
        var current = new Dictionary<string, IProjectionDatabase>(sets.Count);
        foreach (var set in sets)
        {
            current.TryAdd(set.Database.Identifier, set.Database);
        }

        var previous = _distributedDatabases;
        _distributedDatabases = current;

        List<string>? departed = null;
        foreach (var (identifier, database) in previous)
        {
            if (current.TryGetValue(identifier, out var now) && ReferenceEquals(now, database)) continue;

            departed ??= new List<string>();
            departed.Add(identifier);
        }

        if (departed == null) return;

        foreach (var identifier in departed)
        {
            _logger.LogInformation(
                "Database {Database} left the projection distribution (evicted, or replaced by a new instance); retiring its projection daemon and lock",
                identifier);

            if (!TryRemoveResolvedDaemon(identifier, out var daemon))
            {
                // This store's daemon cache can't drop one daemon, so start every one over. Once is enough for all of
                // this pass's departures.
                await restartAllDaemonsAsync(distributor).ConfigureAwait(false);
                return;
            }

            if (daemon != null)
            {
                await stopAndDisposeAsync(daemon).ConfigureAwait(false);
            }

            try
            {
                await distributor.ForgetDatabaseAsync(identifier).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Error releasing the projection lock of departed database {Database}", identifier);
            }
        }
    }

    private async Task restartAllDaemonsAsync(IProjectionDistributor distributor)
    {
        foreach (var daemon in ResolvedDaemons())
        {
            await stopAndDisposeAsync(daemon).ConfigureAwait(false);
        }

        ClearResolvedDaemons();

        try
        {
            await distributor.ReleaseAllLocks().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Error releasing projection locks while restarting the projection daemons");
        }
    }

    private async Task stopAndDisposeAsync(IProjectionDaemon daemon)
    {
        try
        {
            await daemon.StopAllAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The daemon's database may already be disposed, which is why it is being retired
            _logger.LogDebug(e, "Error stopping the agents of a retired projection daemon");
        }

        daemon.SafeDispose();
    }

    private async Task startAgentsIfNecessaryAsync(IProjectionDistributor distributor, IProjectionSet set,
        IProjectionDaemon daemon, CancellationToken stoppingToken)
    {
        // jasperfx#489: reconcile before starting. Under per-tenant agent distribution the
        // set's Names are re-expanded from the current tenant list on every leadership
        // cycle, so an agent whose identity no longer appears in Names is stale — a
        // removed tenant's agent, or the store-global agent left over from a
        // pre-expansion cycle (the transition edge; same shape as Wolverine's #3328
        // stale-agent retirement). Reap it FIRST so a store-global agent never runs
        // concurrently with the per-tenant agents that replace it. For sets whose Names
        // match the running agents exactly (every non-partitioned store), this finds
        // nothing and the pass is inert.
        await reapOrphanedAgentsAsync(set, daemon).ConfigureAwait(false);

        foreach (var name in set.Names)
        {
            var agent = daemon.CurrentAgents().FirstOrDefault(x => x.Name.Equals(name));
            if (agent == null)
            {
                await tryStartAgent(distributor, stoppingToken, daemon, name, set).ConfigureAwait(false);
            }
            else if (agent is { Status: AgentStatus.Paused, PausedTime: not null } &&
                     _timeProvider.GetUtcNow().Subtract(agent.PausedTime.Value) > _healthCheckPollingTime)
            {
                await tryStartAgent(distributor, stoppingToken, daemon, name, set).ConfigureAwait(false);
            }
        }
    }

    private async Task stopAgentsIfNecessaryAsync(IProjectionSet set, IProjectionDaemon daemon)
    {
        foreach (var shardName in set.Names)
        {
            var status = daemon.StatusFor(shardName.Identity);
            if (status == AgentStatus.Running)
            {
                await daemon.StopAgentAsync(shardName.Identity).ConfigureAwait(false);
            }
        }

        // jasperfx#489: also stop stale agents that belong to this set's store-global
        // shards but whose identity fell out of the freshly expanded Names (a tenant
        // that was removed since this node last held the lock). The identity loop
        // above can't see them because they're no longer in Names.
        await reapOrphanedAgentsAsync(set, daemon).ConfigureAwait(false);
    }

    /// <summary>
    /// jasperfx#489: stop agents currently running for this set's store-global shards
    /// whose identity is NOT in the set's current Names. Identities are matched on the
    /// tenant-neutral base (same store-global shard) so agents belonging to other
    /// projections — or other sets on the same daemon — are never touched.
    /// </summary>
    private async Task reapOrphanedAgentsAsync(IProjectionSet set, IProjectionDaemon daemon)
    {
        var currentIdentities = set.Names.Select(x => x.Identity).ToHashSet();
        var baseIdentities = set.Names.Select(tenantNeutralIdentity).ToHashSet();

        foreach (var agent in daemon.CurrentAgents().ToArray())
        {
            var identity = agent.Name.Identity;
            if (currentIdentities.Contains(identity)) continue;
            if (!baseIdentities.Contains(tenantNeutralIdentity(agent.Name))) continue;

            try
            {
                await daemon.StopAgentAsync(identity).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogError(e,
                    "Error trying to stop orphaned subscription agent {Name} on database {Database}",
                    identity, set.Database.Identifier);
            }
        }
    }

    /// <summary>
    /// The store-global (tenant-neutral) identity for a shard name — the identity with
    /// the trailing tenant slot removed. A store-global name is its own base.
    /// </summary>
    private static string tenantNeutralIdentity(ShardName name)
    {
        return name.TenantId == null
            ? name.Identity
            : ShardName.Compose(name.Name, name.ShardKey, null, name.Version).Identity;
    }

    private async Task tryStartAgent(IProjectionDistributor distributor, CancellationToken stoppingToken,
        IProjectionDaemon daemon, ShardName name, IProjectionSet set)
    {
        try
        {
            await _resilience.ExecuteAsync(
                static (x, t) => new ValueTask(x.Daemon.StartAgentAsync(x.Name.Identity, t)),
                new DaemonShardName(daemon, name), stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (stoppingToken.IsCancellationRequested)
        {
            // jasperfx#1425: PauseAsync/StopAsync cancelled the loop while this shard was starting. That is
            // the pause doing its job, not a failed start, so it is logged at Debug. The shard is still
            // cleaned up and the lock released exactly as for a failed start, so another node can take it.
            _logger.LogDebug(e,
                "Start of subscription {Name} on database {Database} was cancelled by the projection coordinator pausing or stopping",
                name.Identity, set.Database.Identifier);
            await releaseAfterUnstartedAgentAsync(distributor, daemon, name, set).ConfigureAwait(false);
        }
        catch (ShardStartException e) when (e.WasReportedByDaemon)
        {
            // jasperfx#1321: the shard is stopped on purpose, and may be for days. The daemon has warned about it once
            // for the state it found. Every other node would refuse it too, so the lock stays here, and the next pass
            // asks again.
            _logger.LogDebug(e, "Subscription {Name} on database {Database} is not started", name.Identity,
                set.Database.Identifier);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to start subscription {Name} on database {Database}", name.Identity,
                set.Database.Identifier);
            await releaseAfterUnstartedAgentAsync(distributor, daemon, name, set).ConfigureAwait(false);
        }
    }

    private static async Task releaseAfterUnstartedAgentAsync(IProjectionDistributor distributor,
        IProjectionDaemon daemon, ShardName name, IProjectionSet set)
    {
        if (daemon.StatusFor(name.Identity) == AgentStatus.Paused)
        {
            // jasperfx#1414: the daemon checks the status again under its registry lock
            await daemon.EjectPausedShardAsync(name.Identity).ConfigureAwait(false);
        }

        await distributor.ReleaseLockAsync(set).ConfigureAwait(false);
    }

    private record DaemonShardName(IProjectionDaemon Daemon, ShardName Name);
}
