using System;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;

namespace JasperFx.Events.ComplianceTests;

public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// jasperfx#1493: start the coordinator host the way <paramref name="options" /> describes: the daemon mode handed to
    /// the store's documented daemon registration, whether that registration is called twice, whether an ancillary
    /// store is registered too, and whether the coordinator's loop runs fast. Everything else is as
    /// <see cref="StartCoordinatorHostAsync(ComplianceStoreConfig, bool)" /> describes: the same database and schema as
    /// the fixture's own store, the suite's configuration replayed, and a wrapper whose disposal stops the host.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The default hands the original host shape (Solo, registered once, default loop) to
    /// <see cref="StartCoordinatorHostAsync(ComplianceStoreConfig, bool)" />, so a store that implements only that seam
    /// keeps running every coordinator fact it ran before, and throws for any other shape. A store that overrides this
    /// one can route the original seam through it, or leave the original alone: nothing in the library calls the
    /// two-argument seam except this default.
    /// </para>
    /// <para>
    /// Each option other than <see cref="ComplianceCoordinatorHostOptions.IncludeAncillaryStore" /> is set only by facts
    /// gated on its own flag: <see cref="SupportsCoordinatorHostDaemonModes" />, <see cref="SupportsHotColdCoordinatorHosts" />,
    /// <see cref="SupportsRepeatedDaemonRegistration" />, <see cref="SupportsCoordinatorPausedShardRestart" /> and
    /// <see cref="SupportsCoordinatorHostLogging" />.
    /// </para>
    /// </remarks>
    protected virtual Task<IComplianceCoordinatorHost<TOperations>> StartCoordinatorHostAsync(
        ComplianceStoreConfig config, ComplianceCoordinatorHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.Mode == DaemonMode.Solo && !options.RegisterDaemonTwice && !options.FastCoordinatorLoop &&
            options.LoggerProvider == null)
        {
            return StartCoordinatorHostAsync(config, options.IncludeAncillaryStore);
        }

        throw new NotSupportedException(
            $"{GetType().FullName} does not implement StartCoordinatorHostAsync(ComplianceStoreConfig, ComplianceCoordinatorHostOptions), so it cannot start a coordinator host in {options.Mode} mode, with the daemon registered twice, with a fast coordinator loop, or with a logging provider (jasperfx#1493).");
    }

    /// <summary>
    /// Start the coordinator host for the suite's current configuration with <paramref name="options" />. See
    /// <see cref="StartCoordinatorHostAsync(ComplianceStoreConfig, ComplianceCoordinatorHostOptions)" />.
    /// </summary>
    public Task<IComplianceCoordinatorHost<TOperations>> StartCoordinatorHostAsync(
        ComplianceCoordinatorHostOptions options)
    {
        if (CurrentConfig == null)
        {
            throw new InvalidOperationException(
                "ConfigureAsync must run before a coordinator host can be started.");
        }

        return StartCoordinatorHostAsync(CurrentConfig, options);
    }

    /// <summary>
    /// jasperfx#1493: true in a store whose coordinator host honours
    /// <see cref="ComplianceCoordinatorHostOptions.Mode" /> set to <see cref="DaemonMode.Disabled" /> or
    /// <see cref="DaemonMode.ExternallyManaged" />: the store's documented daemon registration is called with that mode,
    /// and the host then hosts no coordinator and runs no projection. Gates
    /// <c>ProjectionCoordinatorCompliance.a_mode_that_hosts_nothing_registers_no_coordinator_and_projects_nothing</c>.
    /// </summary>
    /// <remarks>Defaults to <strong>false</strong>. Requires the options overload of <c>StartCoordinatorHostAsync</c>.</remarks>
    public virtual bool SupportsCoordinatorHostDaemonModes => false;

    /// <summary>
    /// jasperfx#1493: true in a store whose coordinator host honours <see cref="DaemonMode.HotCold" />, so that two hosts
    /// on one database elect one leader and a second node takes over once the first stops. Gates
    /// <c>ProjectionCoordinatorCompliance.a_second_hot_cold_node_runs_nothing_until_the_first_one_goes_away</c>. Fisher,
    /// which refuses <see cref="DaemonMode.HotCold" />, leaves it false.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>. The host must apply <see cref="ComplianceDaemonTimings.ApplyCoordinatorTimings" />
    /// when <see cref="ComplianceCoordinatorHostOptions.FastCoordinatorLoop" /> is set, or the default five-second
    /// leadership poll makes the takeover slow.
    /// </remarks>
    public virtual bool SupportsHotColdCoordinatorHosts => false;

    /// <summary>
    /// jasperfx#1493: true in a store whose coordinator host honours
    /// <see cref="ComplianceCoordinatorHostOptions.RegisterDaemonTwice" /> by calling its documented daemon registration
    /// twice, for the ancillary store as well when one is included. Gates
    /// <c>ProjectionCoordinatorCompliance.registering_the_daemon_twice_still_hosts_one_coordinator</c>.
    /// </summary>
    /// <remarks>Defaults to <strong>false</strong>.</remarks>
    public virtual bool SupportsRepeatedDaemonRegistration => false;

    /// <summary>
    /// jasperfx#1493: true in a store whose coordinator host, started with
    /// <see cref="ComplianceCoordinatorHostOptions.IncludeAncillaryStore" />, replays the suite's configuration onto the
    /// ancillary store too and implements <see cref="IComplianceCoordinatorHost{TOperations}.OpenAncillarySession" />.
    /// Gates <c>ProjectionCoordinatorCompliance.an_ancillary_stores_coordinator_runs_its_own_stores_projections</c>, and is
    /// only read when <see cref="SupportsAncillaryCoordinators" /> is true.
    /// </summary>
    /// <remarks>Defaults to <strong>false</strong>.</remarks>
    public virtual bool SupportsAncillaryCoordinatorSessions => false;

    /// <summary>
    /// jasperfx#1493: true in a store whose hosted coordinator restarts a shard the daemon paused (after
    /// <see cref="DaemonSettings.AgentPauseTime" />, on its health check), and whose coordinator host honours
    /// <see cref="ComplianceCoordinatorHostOptions.FastCoordinatorLoop" /> and exposes
    /// <see cref="IComplianceCoordinatorHost{TOperations}.EventStore" />. Gates
    /// <c>ProjectionCoordinatorCompliance.a_paused_shard_is_restarted_by_the_coordinator</c>.
    /// </summary>
    /// <remarks>Defaults to <strong>false</strong>.</remarks>
    public virtual bool SupportsCoordinatorPausedShardRestart => false;
}
