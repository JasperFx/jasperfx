using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// How <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.StartCoordinatorHostAsync(ComplianceStoreConfig, ComplianceCoordinatorHostOptions)" />
/// should register the store's daemon on the host it starts (jasperfx#1493). The defaults are the host every
/// <see cref="ProjectionCoordinatorCompliance{TFixture,TOperations,TQuerySession}" /> fact had before: the primary store
/// only, its daemon registered once, in <see cref="DaemonMode.Solo" />.
/// </summary>
/// <remarks>
/// Each member other than <see cref="IncludeAncillaryStore" /> is only ever set by a fact gated on the capability flag
/// that names it, so a fixture honours only what it claims to.
/// </remarks>
public sealed class ComplianceCoordinatorHostOptions
{
    /// <summary>
    /// The mode handed to the store's documented daemon registration (<c>AddAsyncDaemon(mode)</c> and its siblings).
    /// Anything but <see cref="DaemonMode.Solo" /> is gated: <see cref="DaemonMode.Disabled" /> and
    /// <see cref="DaemonMode.ExternallyManaged" /> on
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsCoordinatorHostDaemonModes" />,
    /// <see cref="DaemonMode.HotCold" /> on
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsHotColdCoordinatorHosts" />.
    /// </summary>
    public DaemonMode Mode { get; init; } = DaemonMode.Solo;

    /// <summary>
    /// Additionally register one ancillary store with its documented daemon registration, as the existing
    /// <c>includeAncillaryStore</c> argument does. Only set when
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsAncillaryCoordinators" /> is true.
    /// </summary>
    public bool IncludeAncillaryStore { get; init; }

    /// <summary>
    /// Call the store's documented daemon registration twice, for the primary store and for the ancillary store when
    /// <see cref="IncludeAncillaryStore" /> is set, the way an application that registers the daemon from two places
    /// does. Only set when
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsRepeatedDaemonRegistration" /> is true.
    /// </summary>
    public bool RegisterDaemonTwice { get; init; }

    /// <summary>
    /// Run the coordinator's loop fast: apply <see cref="ComplianceDaemonTimings.ApplyCoordinatorTimings" /> to the
    /// hosted store's daemon settings, on top of the usual <see cref="ComplianceDaemonTimings.Apply" />. Set by the facts
    /// that wait on the coordinator's own loop (a <see cref="DaemonMode.HotCold" /> node taking over, a paused shard
    /// restarted). Left false everywhere else, so the facts that observe a paused shard keep the default restart delay.
    /// </summary>
    public bool FastCoordinatorLoop { get; init; }

    /// <summary>
    /// A logging provider to add to the host's logging, the way an application adds its own (<c>AddProvider</c> on the
    /// host builder's logging), leaving the host's other providers and filters as they are. The store's daemon is then
    /// expected to log through the host's <c>ILoggerFactory</c>. Only set when
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsCoordinatorHostLogging" /> is true.
    /// </summary>
    public ILoggerProvider? LoggerProvider { get; init; }
}
