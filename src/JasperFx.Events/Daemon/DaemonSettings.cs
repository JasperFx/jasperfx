using System.Diagnostics;
using JasperFx.Core;
using JasperFx.Events.Daemon.HighWater;

namespace JasperFx.Events.Daemon;

public interface IReadOnlyDaemonSettings
{
    /// <summary>
    ///     If the projection daemon detects a "stale" event sequence that is probably cause
    ///     by sequence numbers being reserved, but never committed, this is the threshold to say
    ///     "just look for the highest contiguous sequence number newer than X amount of time" to trigger
    ///     the daemon to continue advancing. The default is 3 seconds.
    /// </summary>
    TimeSpan StaleSequenceThreshold { get; }

    /// <summary>
    ///     Polling time between looking for a new high water sequence mark
    ///     if the daemon detects low activity. The default is 1 second.
    /// </summary>
    TimeSpan SlowPollingTime { get; }

    /// <summary>
    ///     Polling time between looking for a new high water sequence mark
    ///     if the daemon detects high activity. The default is 250ms
    /// </summary>
    TimeSpan FastPollingTime { get; }

    /// <summary>
    ///     Polling time for the running projection daemon to determine the health
    ///     of its activities and try to restart anything that is not currently running
    /// </summary>
    TimeSpan HealthCheckPollingTime { get; }

    /// <summary>
    ///     How long the high-water agent's poll loop may go without completing a cycle (its liveness
    ///     heartbeat) before the health-check watchdog treats it as wedged and restarts it. This is
    ///     measured against heartbeat age — the loop cycling — NOT against the mark advancing, so a
    ///     quiet store with no new events is never considered stale. The default is 30 seconds.
    /// </summary>
    TimeSpan HighWaterStalenessThreshold { get; }

    /// <summary>
    ///     jasperfx#1027: how long the high-water mark may go without advancing, while the database holds
    ///     committed events above it, before the health-check watchdog restarts the high-water agent. Unlike
    ///     <see cref="HighWaterStalenessThreshold"/> this is measured against the mark itself, using a probe
    ///     of the committed ceiling that is independent of the poll loop. Null or non-positive disables it.
    ///     A default interface member so an implementation compiled before it existed keeps loading.
    /// </summary>
    TimeSpan? HighWaterProgressStallThreshold => null;

    /// <summary>
    ///     jasperfx#622: cadence of the PERIODIC per-shard extended progression heartbeat write.
    ///     Null (the default) or any non-positive value means no periodic write at all — only agent
    ///     status transitions (Started/Paused/Stopped) are persisted, which is what the extended
    ///     columns are actually read for. A positive value restores the pre-#622 behavior at that
    ///     cadence and is a compatibility hatch, not the recommended shape: the periodic beat costs
    ///     one pooled connection and one transaction per database per node per interval, and nothing
    ///     in JasperFx, Marten or CritterWatch reads the persisted heartbeat (marten#5167).
    ///     Only consulted when <c>IEventStore.ExtendedProgressionEnabled</c> is on.
    /// </summary>
    TimeSpan? ExtendedProgressionHeartbeatInterval { get; }

    /// <summary>
    ///     jasperfx#1478: how often each running subscription or projection shard beats. The beat publishes
    ///     the shard's state with its <c>LastHeartbeat</c>, runs durable parked-identity replay and discard
    ///     requests, and prunes the slice index kept for parking. The default is 10 seconds. This is not
    ///     <see cref="ExtendedProgressionHeartbeatInterval"/>, which is the separate, opt-in periodic write of
    ///     extended progression.
    ///     <para>
    ///     A shorter interval means a durable request or a prune is picked up sooner, at the cost of more
    ///     frequent parked-request queries while a shard holds parked identities. It is a testing and latency
    ///     knob, not a throughput one. See <see cref="DaemonSettings.ShardHeartbeatInterval"/> for the limits.
    ///     </para>
    ///     A default interface member so an implementation compiled before it existed keeps loading.
    /// </summary>
    TimeSpan ShardHeartbeatInterval => DaemonSettings.DefaultShardHeartbeatInterval;

    /// <summary>
    ///     How long the daemon will wait for a single subscription or projection shard to gracefully
    ///     finish its in-flight page and flush its progression when that agent is stopped. Exceeding
    ///     this bound cancels the drain mid-flight, which abandons the progression flush. The default
    ///     is 5 seconds. <see cref="Timeout.InfiniteTimeSpan"/> or any non-positive value means
    ///     "no separate bound" — the drain is then only limited by the daemon's own cancellation.
    /// </summary>
    TimeSpan StopAndDrainTimeout { get; }

    /// <summary>
    ///     No longer used. The blue/green side-effect gate's warm-up no longer runs as a bounded replay
    ///     inside the agent start path, so there is nothing left for a start-blocking timeout to bound.
    ///     See <see cref="DaemonSettings.SideEffectGateTimeout"/>.
    /// </summary>
    [Obsolete(
        "jasperfx#598/#610: the side-effect gate warm-up no longer blocks the agent start, so this timeout is ignored. Use MaxConcurrentSideEffectGateWarmupsPerDatabase to pace warm-ups instead.")]
    TimeSpan SideEffectGateTimeout { get; }

    /// <summary>
    ///     jasperfx#598/#610: cap on how many shards may be inside the blue/green side-effect gate's
    ///     warm-up window AND actively loading against one database at the same time. Zero or negative
    ///     (the default) is unbounded. See
    ///     <see cref="DaemonSettings.MaxConcurrentSideEffectGateWarmupsPerDatabase"/>.
    /// </summary>
    int MaxConcurrentSideEffectGateWarmupsPerDatabase { get; }

    /// <summary>
    ///     marten#6420: cap on how many shards may catch up with a prior version of their projection at the same time
    ///     on all databases of one database server. Zero (the default) is unbounded. See
    ///     <see cref="DaemonSettings.MaxConcurrentBuildsPerDatabaseServer"/>. A default interface member so an
    ///     implementation compiled before it existed keeps loading.
    /// </summary>
    int MaxConcurrentBuildsPerDatabaseServer => 0;

    /// <summary>
    ///     Under per-tenant agent distribution, build and commit each projection's tenant batches one at a
    ///     time per store on this node. False (the default) leaves every tenant agent building its own batch.
    ///     See <see cref="DaemonSettings.SerializeTenantProjectionBatches"/>. A default interface member so an
    ///     implementation compiled before it existed keeps loading.
    /// </summary>
    bool SerializeTenantProjectionBatches => false;

    /// <summary>
    ///     Under per-tenant agent distribution, how many events this store's tenant agents may hold loaded but
    ///     uncommitted on this node, rotating which tenants may load when it is tight. Zero or negative (the
    ///     default) is unbounded. See <see cref="DaemonSettings.TenantLoadBudget"/>. A default interface member so
    ///     an implementation compiled before it existed keeps loading.
    /// </summary>
    int TenantLoadBudget => 0;

    /// <summary>
    ///     The fraction of the GC's high memory load threshold at which the tenant load budget stops handing out
    ///     new pages until in-flight events drain. Null = the event budget only. See
    ///     <see cref="DaemonSettings.TenantLoadMemoryThreshold"/>.
    /// </summary>
    double? TenantLoadMemoryThreshold => 0.9;

    /// <summary>
    ///     Projection Daemon mode. The default is Disabled
    /// </summary>
    DaemonMode AsyncMode { get; }
}

public class DaemonSettings: IReadOnlyDaemonSettings
{
    /// <summary>
    /// All daemon related metrics and activity spans will use this prefix
    /// </summary>
    public string OtelPrefix { get; set; }
    
    /// <summary>
    /// For Open Telemetry tracing. May be null to denote disabled Activity tracking within the Daemon
    /// </summary>
    public ActivitySource? ActivitySource { get; set; }
    
    public const int RebuildBatchSize = 1000;

    /// <summary>
    ///     This is used to establish a global lock id for the async daemon and should
    ///     be unique for any applications that target the same database.
    /// </summary>
    public int DaemonLockId { get; set; } = 4444;

    /// <summary>
    ///     Time in milliseconds to poll for leadership election in the async projection daemon
    /// </summary>
    public int LeadershipPollingTime { get; set; } = 5000;

    /// <summary>
    ///     If the projection daemon detects a "stale" event sequence that is probably cause
    ///     by sequence numbers being reserved, but never committed, this is the threshold to say
    ///     "just look for the highest contiguous sequence number newer than X amount of time" to trigger
    ///     the daemon to continue advancing. The default is 3 seconds.
    /// </summary>
    public TimeSpan StaleSequenceThreshold { get; set; } = 3.Seconds();

    /// <summary>
    ///     Polling time between looking for a new high water sequence mark
    ///     if the daemon detects low activity. The default is 1 second.
    /// </summary>
    public TimeSpan SlowPollingTime { get; set; } = 1.Seconds();

    /// <summary>
    ///     jasperfx#622: cadence of the PERIODIC per-shard extended progression heartbeat write. Null
    ///     (the default) or any non-positive value means no periodic write at all — only agent status
    ///     transitions are persisted. A positive value restores the pre-#622 5 second beat at that
    ///     cadence; see <see cref="IReadOnlyDaemonSettings.ExtendedProgressionHeartbeatInterval" />
    ///     for why that is a compatibility hatch rather than a recommendation.
    /// </summary>
    public TimeSpan? ExtendedProgressionHeartbeatInterval { get; set; }

    /// <summary>
    ///     jasperfx#1478: the default <see cref="ShardHeartbeatInterval"/>, 10 seconds.
    /// </summary>
    public static readonly TimeSpan DefaultShardHeartbeatInterval = 10.Seconds();

    /// <summary>
    ///     jasperfx#1478: the longest <see cref="ShardHeartbeatInterval"/> allowed, a third of
    ///     <see cref="IdentityRebuildGuard.DefaultLiveWindow"/> (10 seconds). Anything that asks whether a shard is
    ///     running on some node, from this process or another one, reads the shard's last heartbeat against that
    ///     window, so a longer beat would make a running shard look stopped.
    /// </summary>
    public static readonly TimeSpan MaximumShardHeartbeatInterval =
        TimeSpan.FromTicks(IdentityRebuildGuard.DefaultLiveWindow.Ticks / 3);

    private TimeSpan _shardHeartbeatInterval = DefaultShardHeartbeatInterval;

    /// <summary>
    ///     jasperfx#1478: how often each running subscription or projection shard beats. The beat publishes
    ///     the shard's state with its <c>LastHeartbeat</c>, runs durable parked-identity replay and discard
    ///     requests (from the CLI or any other process), and prunes the slice index kept for parking. The
    ///     default is 10 seconds, the interval that was hard-coded before this setting existed. This is not
    ///     <see cref="ExtendedProgressionHeartbeatInterval"/>, which is the separate, opt-in periodic write of
    ///     extended progression.
    ///     <para>
    ///     A shorter interval means a durable request or a prune is picked up sooner, at the cost of more
    ///     frequent parked-request queries while a shard holds parked identities. Treat it as a testing and
    ///     latency knob, not a throughput one. The compliance suites set it to half a second.
    ///     </para>
    ///     <para>
    ///     Zero or a negative value is refused, and so is anything above
    ///     <see cref="MaximumShardHeartbeatInterval"/> (10 seconds), which would let a running shard look
    ///     stopped to <see cref="IdentityRebuildGuard.IsLive"/> under the
    ///     <see cref="IdentityRebuildGuard.DefaultLiveWindow"/> of 30 seconds.
    ///     </para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero, negative or above <see cref="MaximumShardHeartbeatInterval"/>.</exception>
    public TimeSpan ShardHeartbeatInterval
    {
        get => _shardHeartbeatInterval;
        set
        {
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value,
                    "The shard heartbeat interval must be positive.");
            }

            if (value > MaximumShardHeartbeatInterval)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value,
                    $"The shard heartbeat interval can be at most {MaximumShardHeartbeatInterval}, a third of IdentityRebuildGuard.DefaultLiveWindow ({IdentityRebuildGuard.DefaultLiveWindow}), or a running shard could look stopped.");
            }

            _shardHeartbeatInterval = value;
        }
    }

    /// <summary>
    ///     Polling time between looking for a new high water sequence mark
    ///     if the daemon detects high activity. The default is 250ms
    /// </summary>
    public TimeSpan FastPollingTime { get; set; } = 250.Milliseconds();

    /// <summary>
    ///     Polling time for the running projection daemon to determine the health
    ///     of its activities and try to restart anything that is not currently running
    /// </summary>
    public TimeSpan HealthCheckPollingTime { get; set; } = 5.Seconds();

    /// <summary>
    ///     jasperfx#539: how long the high-water agent's poll loop may go without completing a cycle (its
    ///     liveness heartbeat) before the health-check watchdog treats it as wedged and restarts it. Measured
    ///     against heartbeat age — the loop cycling — NOT against the mark advancing, so a quiet store with no
    ///     new events is never considered stale. The default of 30 seconds sits comfortably above
    ///     <see cref="SlowPollingTime"/> × several cycles plus <see cref="StaleSequenceThreshold"/>.
    /// </summary>
    public TimeSpan HighWaterStalenessThreshold { get; set; } = 30.Seconds();

    /// <summary>
    ///     jasperfx#1027: how long the high-water mark may go without advancing, while the database holds
    ///     committed events above it, before the health-check watchdog restarts the high-water agent.
    ///     <see cref="HighWaterStalenessThreshold"/> only proves the poll loop is cycling; this proves it is
    ///     getting somewhere. Once the mark has been still for this long, the watchdog asks the detector for
    ///     its committed ceiling (<see cref="IHighWaterDetector.FetchCommittedHighWaterCeilingAsync"/>,
    ///     <c>max(seq_id)</c> in Marten) at most once per window, outside the poll loop, and restarts the
    ///     agent if events are committed above the mark. A quiet store costs one such query per window.
    ///     <para>
    ///     A restart re-reads the mark and never advances it, so this can never skip an event. It also
    ///     cannot release a mark that the detector is holding on purpose: a sequence gap reserved by a
    ///     transaction that is still open keeps the mark where it is through any number of restarts, and
    ///     the warning logged on each one is the signal to go and look for that transaction.
    ///     </para>
    ///     Null or any non-positive value disables the check. The default is 2 minutes.
    /// </summary>
    public TimeSpan? HighWaterProgressStallThreshold { get; set; } = 2.Minutes();

    /// <summary>
    /// If a subscription has been paused for any reason
    /// </summary>
    public TimeSpan AgentPauseTime { get; set; } = 1.Seconds();

    /// <summary>
    ///     jasperfx#564: how long the daemon will wait for a single subscription or projection shard to
    ///     gracefully finish its in-flight page and flush its progression when that agent is stopped
    ///     (StopAgentAsync, StopAllAsync, and the internal stop-if-running replacement path). Exceeding
    ///     this bound cancels the drain mid-flight, abandoning the progression flush — which surfaces as
    ///     a <see cref="ProgressionProgressOutOfOrderException"/> on the next start. Deployments with a
    ///     large agent universe (e.g. database-per-tenant with thousands of shards) and a generous
    ///     termination grace period can raise this to match. The default is 5 seconds.
    ///     <see cref="Timeout.InfiniteTimeSpan"/> or any non-positive value means "no separate bound" —
    ///     the drain is then only limited by the daemon's own cancellation.
    /// </summary>
    public TimeSpan StopAndDrainTimeout { get; set; } = 5.Seconds();

    /// <summary>
    ///     marten#6420: how often the daemon of a database compares the two versions of a projection that keeps a prior
    ///     version, while the new one is on its way. One query for each such projection. Once the new version has taken
    ///     over everywhere it is six times as slow. A daemon that runs one version while the version with the side effects
    ///     runs on another node looks every second, because it may not get past that one. The default is 5 seconds.
    /// </summary>
    public TimeSpan VersionComparisonTime { get; set; } = 5.Seconds();

    /// <summary>
    ///     marten#6420: of two versions of a projection, the one that performs the side effects may stand still this long
    ///     while there are events for it, before the other one takes over. Too short costs a restart of both agents,
    ///     never a message. The default is 30 seconds.
    /// </summary>
    public TimeSpan VersionTakeoverTime { get; set; } = 30.Seconds();

    /// <summary>
    ///     jasperfx#594, retired by jasperfx#598/#610 and now IGNORED. It bounded the side-effect gate's
    ///     warm-up replay while that replay still ran synchronously inside the agent start path. The
    ///     warm-up now runs as ordinary continuous catch-up on an already-started, already-assignable
    ///     agent (with side effects suppressed until it reaches the prior version's mark), so there is
    ///     no start-blocking wait left to time out and nothing that a timeout could usefully abandon.
    ///     Left in place so existing configuration still compiles. To pace warm-up load, use
    ///     <see cref="MaxConcurrentSideEffectGateWarmupsPerDatabase"/>.
    /// </summary>
    [Obsolete(
        "jasperfx#598/#610: the side-effect gate warm-up no longer blocks the agent start, so this timeout is ignored. Use MaxConcurrentSideEffectGateWarmupsPerDatabase to pace warm-ups instead.")]
    public TimeSpan SideEffectGateTimeout { get; set; } = 5.Minutes();

    /// <summary>
    ///     jasperfx#598/#610: cap on how many shards may be inside the blue/green side-effect gate's
    ///     warm-up window (jasperfx#480, <c>AsyncOptions.GateSideEffectsBehindPriorVersion</c>) AND
    ///     actively loading against one database at the same time. Zero or negative (the default) is
    ///     unbounded.
    ///
    ///     <para>
    ///     Before #598 the number of simultaneous warm-ups was emergent rather than chosen: it was
    ///     however many gate-needing shards happened to land in whatever chunk the distribution layer
    ///     was starting, which made it a function of the host's agent-start batch size and of what
    ///     fraction of the fleet belonged to the bumped projection. A field deployment measured 65
    ///     concurrent warm-ups that way, with no setting an operator could turn.
    ///     </para>
    ///
    ///     <para>
    ///     Unbounded is a reasonable default now that a warm-up is ordinary catch-up work, already
    ///     paced by <see cref="MaxConcurrentEventLoadsPerDatabase"/> and
    ///     <see cref="MaxConcurrentBatchWritesPerDatabase"/>. Set it when you would rather warm-ups
    ///     converged shard by shard than crept forward together: with a bound of N, N shards reach the
    ///     prior version's mark and start emitting side effects promptly while the rest wait their
    ///     turn, instead of every shard finishing at roughly the same late moment. Waiting for a slot
    ///     never blocks the agent — it is started, assigned and observable throughout.
    ///     </para>
    /// </summary>
    public int MaxConcurrentSideEffectGateWarmupsPerDatabase { get; set; } = 0;

    /// <summary>
    ///     marten#6420: the same cap as <see cref="MaxConcurrentSideEffectGateWarmupsPerDatabase" />, for all databases
    ///     on one database server and over all nodes together. Zero or negative (the default) is unbounded.
    ///
    ///     <para>
    ///     Many databases on one server share its processors and disks, so a limit per database lets a new version of a
    ///     projection build on all of them at once. With this one the databases take turns. A shard that waits for its
    ///     turn is started, assigned and observable, and the version that is served is not affected by either limit.
    ///     </para>
    ///
    ///     <para>
    ///     The nodes divide the slots through a table in one database. An event store without
    ///     <see cref="IEventStore.ProjectionBuildSlots" /> applies the limit per node instead. Both limits can be changed
    ///     while the application runs, see <see cref="IProjectionBuildSlotStorage.SetLimitsAsync" />.
    ///     </para>
    /// </summary>
    public int MaxConcurrentBuildsPerDatabaseServer { get; set; }

    /// <summary>
    ///     Projection Daemon mode. The default is Disabled.
    /// </summary>
    public DaemonMode AsyncMode { get; set; } = DaemonMode.Disabled;

    /// <summary>
    /// Optional mechanism to wake the high water detection agent when new events
    /// are appended, instead of relying solely on polling. For example, a PostgreSQL
    /// LISTEN/NOTIFY implementation can signal immediately when events are written.
    /// When null, the agent falls back to polling with <see cref="FastPollingTime"/>
    /// and <see cref="SlowPollingTime"/>.
    /// </summary>
    public IDaemonWakeup? Wakeup { get; set; }

    /// <summary>
    /// jasperfx#1461: optional factory that builds a wakeup for one daemon, which runs against one
    /// database. Use it when a wakeup is tied to a database, such as a PostgreSQL LISTEN/NOTIFY wakeup
    /// that holds a connection of its own. The daemon calls the factory once, when it is built, owns
    /// what the factory returns and disposes it with the daemon. When the factory returns null, or is
    /// not set, the daemon falls back to the shared <see cref="Wakeup"/>, which no daemon ever disposes.
    /// </summary>
    public Func<IEventDatabase, IDaemonWakeup?>? WakeupFactory { get; set; }

    /// <summary>
    /// jasperfx#494 (epic #486 WS2): cap on how many subscription agents may execute
    /// IEventLoader.LoadAsync concurrently against one database. Every load opens its own
    /// store session, so without a bound the connection pool's high-water mark trends toward
    /// the number of running agents — under per-tenant event partitioning that is
    /// (projections × tenants) even though only a handful of loads are ever active at once.
    /// Applies per daemon instance (one daemon per store × database). Zero or negative
    /// disables the throttle.
    /// </summary>
    public int MaxConcurrentEventLoadsPerDatabase { get; set; } = 4;

    /// <summary>
    /// Epic #486 WS3: cap on how many projection batches may execute their SQL (the
    /// commit round-trip) concurrently against one database. Each agent's batch opens its
    /// own session to write documents + progression, so without a bound a burst of active
    /// agents — e.g. every (projection × tenant) agent committing its first batch right
    /// after daemon start — drives the connection pool's high-water mark toward the agent
    /// count. Measurement (jasperfx#494) attributed ~29 of ~35 steady-state daemon
    /// connections to these commit sessions. Applies per daemon instance (one daemon per
    /// store × database). Zero or negative disables the governor.
    /// </summary>
    public int MaxConcurrentBatchWritesPerDatabase { get; set; } = 4;

    /// <summary>
    /// Opt-in for per-tenant agent distribution, where every (projection x tenant) runs its own agent. When
    /// true, the tenant agents of one projection build and commit their batches one at a time through a
    /// single-threaded <see cref="TenantBatchQueue"/> shared by every daemon (database) of this store in the
    /// process, in turn, so the memory held in built batches is one batch per projection on the node instead
    /// of one per running tenant agent. The default is false.
    ///
    /// <para>
    /// <see cref="MaxConcurrentBatchWritesPerDatabase"/> cannot bound that memory: it is taken after a batch is
    /// built, so every agent can hold a built batch while it waits, and it applies per database. Turning this
    /// on trades throughput for memory: one projection's tenants no longer build in parallel on this node, in
    /// continuous mode as well as in rebuilds. Store-global shards (no tenant) are unaffected, and a composite
    /// projection takes one turn per page for all of its members.
    /// </para>
    /// </summary>
    public bool SerializeTenantProjectionBatches { get; set; }

    /// <summary>
    /// Opt-in for per-tenant agent distribution: how many events this store's tenant agents may hold in memory on
    /// this node, loaded but not yet committed, across every projection and every database of the store. Zero or
    /// negative (the default) is unbounded, which leaves each agent bounded only by its own
    /// <see cref="AsyncOptions.MaximumHopperSize"/>.
    ///
    /// <para>
    /// With per-tenant agents, a hopper per agent multiplies by the tenant count. With a budget, each agent reserves
    /// a page before it loads. While there is room, loads go straight through. When there isn't, agents wait in
    /// line and are let in one page at a time, in turn, so every tenant keeps moving and none falls behind
    /// indefinitely; a waiting agent stays running and assigned, it just doesn't load. A load is always allowed
    /// when nothing is in flight, so a budget smaller than a page slows the store down rather than stopping it.
    /// See <see cref="TenantLoadGovernor"/>. Set this before the first daemon of the store is built.
    /// </para>
    /// </summary>
    public int TenantLoadBudget { get; set; }

    /// <summary>
    /// With <see cref="TenantLoadBudget"/> set, the fraction of the GC's high memory load threshold
    /// (<see cref="GCMemoryInfo.HighMemoryLoadThresholdBytes"/>) at which no new pages are handed out until the
    /// in-flight events drain, whatever the budget still allows. The default is 0.9. Null = the event budget only.
    /// </summary>
    public double? TenantLoadMemoryThreshold { get; set; } = 0.9;

    /// <summary>
    /// jasperfx#420 (epic #486 WS3): cap on how many projection rebuild cells — the
    /// (projection × tenant/shard) cross product — may run concurrently within one database
    /// during a rebuild operation. Rebuild only; continuous catch-up is governed by
    /// <see cref="MaxConcurrentEventLoadsPerDatabase"/> and
    /// <see cref="MaxConcurrentBatchWritesPerDatabase"/> instead. Null means "derive a
    /// default store-side" — concrete stores fall back to a value derived from the
    /// connection pool size (Marten/Polecat use <c>max(1, poolSize / 8)</c>) via their
    /// <see cref="IEventStore.MaxConcurrentRebuildsPerDatabase"/> override; JasperFx.Events
    /// itself is store-agnostic and treats null as unbounded. Zero or negative disables the
    /// cap. The <c>projections rebuild --max-concurrent</c> CLI flag overrides per operation.
    /// </summary>
    public int? MaxConcurrentRebuildsPerDatabase { get; set; }
}
