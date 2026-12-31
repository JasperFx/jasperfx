namespace JasperFx.Events.Daemon;

/// <summary>
///     Why a projection shard failed to start, as a value rather than as prose. Carried on
///     <see cref="ShardStartException.Reason" />.
/// </summary>
/// <remarks>
///     <para>
///     The four <see cref="JasperFxAsyncDaemon{TOperations,TQuerySession,TProjection}" /> start-failure cases
///     were already distinguished, but only in the exception's message — so the one thing a caller has to
///     decide (retry, or don't) could only be recovered by matching English text, which is not a contract.
///     See <see href="https://github.com/JasperFx/jasperfx/issues/912">#912</see>.
///     </para>
///     <para>
///     The responses genuinely differ. <see cref="HighWaterNotRunning" /> and <see cref="StartRace" /> are
///     races that a retry resolves; <see cref="ShardNotRegistered" /> is a configuration error that no
///     number of retries will fix, and retrying it is the permanent retry loop of wolverine#3519;
///     <see cref="AgentPaused" /> wants the pause reason surfaced rather than a restart.
///     <see cref="ShardStartException.IsTransient" /> encodes that split so every consumer does not have to
///     re-derive it.
///     </para>
/// </remarks>
public enum ShardStartFailureReason
{
    /// <summary>
    ///     Not classified. The default so that a <c>default(ShardStartFailureReason)</c> does not claim to be
    ///     one of the real cases, and so an exception built by a caller that has no classification to offer is
    ///     honest about it. Treated as non-transient — nothing auto-retries a failure it could not identify.
    /// </summary>
    Unknown,

    /// <summary>
    ///     An agent IS registered for this shard, in a status other than running. Almost always a shard that
    ///     an error paused. The useful response is to surface the pause reason; a restart only helps once the
    ///     underlying cause is resolved.
    /// </summary>
    AgentPaused,

    /// <summary>
    ///     High-water detection is not running yet, so the shard could not be positioned. A transient startup
    ///     race, most often on multi-store or Wolverine-managed hosts. Retry.
    /// </summary>
    HighWaterNotRunning,

    /// <summary>
    ///     No shard is registered with this store under the requested identity. A configuration error — the
    ///     name is wrong, or the projection was never registered. Never retry this one; report it as
    ///     configuration.
    /// </summary>
    ShardNotRegistered,

    /// <summary>
    ///     The shard is registered but did not start and reported no error, which points at a race between
    ///     concurrent agent starts on the same daemon. Retry.
    /// </summary>
    StartRace,

    /// <summary>
    ///     A start attempt faulted outright, and the cause is this exception's
    ///     <see cref="Exception.InnerException" />. Whether a retry helps depends on that inner exception, so
    ///     this is deliberately NOT reported as transient.
    /// </summary>
    Faulted,

    /// <summary>
    ///     The shard's projection is being rebuilt on this daemon right now (jasperfx#1009). The rebuild's
    ///     replay agent is not registered while it replays, so without this a continuous start would run a
    ///     second agent over the same progression row. Retry once the rebuild finishes; see
    ///     <see cref="IProjectionDaemon.IsRebuilding" />.
    /// </summary>
    Rebuilding,

    /// <summary>
    ///     The shard's version is registered with <see cref="Projections.AsyncOptions.StartWhenReleased" /> and has
    ///     not been released (marten#6420). Not transient: it starts after somebody releases it, and a held shard is
    ///     not in <see cref="IEventStore.RegisteredShardNames()" /> until then.
    /// </summary>
    Held,

    /// <summary>
    ///     A rebuild by identity of this shard was started and has not finished (jasperfx#1321), here or on another
    ///     node. Its documents are partly rebuilt, up to a ceiling its progression doesn't have yet, so running it
    ///     would apply events twice. Not transient: finish it with
    ///     <see cref="IProjectionDaemon.ResumeRebuildAsync(string, string?, TimeSpan, CancellationToken)" />, or start
    ///     over with a plain rebuild. Also the reason after <see cref="IProjectionDaemon.AbandonRebuildAsync" />, which
    ///     leaves the projection empty: a plain rebuild is then the only way on, because the shard would otherwise
    ///     apply every event from the first one with side effects.
    /// </summary>
    RebuildIncomplete,

    /// <summary>
    ///     The store refused to start the shard, because the definition of its projection changed without a new
    ///     version (marten#6006), so its documents would become a mix of two definitions. The store's
    ///     <see cref="Projections.Definitions.ProjectionDefinitionChangedException" /> is the
    ///     <see cref="Exception.InnerException" /> and says what changed. Not transient: rebuild the projection, give
    ///     it a new version, or accept the definition with
    ///     <see cref="IEventStore.AcceptProjectionDefinitionAsync" />.
    /// </summary>
    DefinitionChanged,

    /// <summary>
    ///     The projection's <see cref="Projections.AsyncOptions.ShardCount" /> changed without a new version
    ///     (marten#6005), and the shards of the other layout have progress in this database. Both layouts own the same
    ///     streams, so running this shard would apply events a second time. The
    ///     <see cref="Projections.ShardCountChangedException" /> is the <see cref="Exception.InnerException" />. Not
    ///     transient: give the projection a new version, rebuild it, or set the shard count back. Unlike
    ///     <see cref="DefinitionChanged" /> it can't be accepted.
    /// </summary>
    ShardCountChanged,

    /// <summary>
    ///     The projection's tables are being switched right now (jasperfx#1572), on this node or on another one. The
    ///     shard starts by itself when that is done or given up, which takes a few seconds and has a time limit
    ///     (<see cref="Projections.Switchovers.SwitchoverOptions.CatchUpTimeout" />). Not a failure.
    /// </summary>
    Switching
}
