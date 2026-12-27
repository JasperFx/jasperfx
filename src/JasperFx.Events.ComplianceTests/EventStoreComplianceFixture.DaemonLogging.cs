namespace JasperFx.Events.ComplianceTests;

public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// jasperfx#1493: true in a store whose coordinator host honours
    /// <see cref="ComplianceCoordinatorHostOptions.LoggerProvider" />: the provider is added to the host's logging, and
    /// the store's daemon logs through the host's <c>ILoggerFactory</c>, both the hosted daemon and a daemon built through
    /// <see cref="IEventStore.BuildProjectionDaemonAsync(JasperFx.Descriptors.DatabaseId)" /> the way Wolverine's managed
    /// distribution builds one (fisher#658, polecat#1109). Gates the daemon logging facts of
    /// <see cref="ProjectionCoordinatorCompliance{TFixture,TOperations,TQuerySession}" />, which are also gated on
    /// <see cref="SupportsParkedIdentities" />, and the second also on <see cref="SupportsCoordinatorHostDaemonModes" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>. The facts read only what JasperFx's shared daemon code logs (a parked
    /// identity, and the <see cref="JasperFx.Events.Daemon.ParkedLimitReachedException" /> that pauses a shard past the
    /// cap), so the store's own messages, categories and levels stay its own.
    /// </remarks>
    public virtual bool SupportsCoordinatorHostLogging => false;
}
