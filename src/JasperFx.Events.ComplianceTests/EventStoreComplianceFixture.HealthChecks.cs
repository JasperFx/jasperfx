using System;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1532: the seams for the parked-identities and high-water health checks lifted beside ProjectionLagHealthCheck.
// Kept in their own file so the workstreams adding suites in parallel do not edit one member list.
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// True in a store whose parked-identities health check, its <c>Add*ParkedIdentitiesHealthCheck</c>, is the shared
    /// <see cref="ParkedIdentityHealthCheck" /> (jasperfx#1532), and whose fixture implements
    /// <see cref="ParkedIdentityHealthCheckRegistration" />. Gates the parked-identities facts of
    /// <see cref="ProjectionLagHealthCheckCompliance{TFixture,TOperations,TQuerySession}" />, which also need
    /// <see cref="SupportsParkedIdentities" />. Default false.
    /// </summary>
    public virtual bool SupportsParkedIdentityHealthCheck => false;

    /// <summary>
    /// The health check registration the store's own <c>Add*ParkedIdentitiesHealthCheck</c> adds for the store under
    /// test (jasperfx#1532). Build it the way the store's registration does, normally by calling the same
    /// <see cref="ParkedIdentityHealthCheck.CreateRegistration{TStore}" />.
    /// </summary>
    /// <remarks>
    /// The suite runs the registration's factory over a service provider that answers <see cref="TimeProvider" /> with
    /// the suite's clock, any type <see cref="EventStore" /> implements with <see cref="EventStore" />, and
    /// <see cref="IProjectionDaemon" /> with the daemon the fact started, for a store whose progression does not carry a
    /// shard's failure and so needs the running daemon to see a shard paused at the parking cap. It answers nothing else.
    /// </remarks>
    public virtual HealthCheckRegistration ParkedIdentityHealthCheckRegistration()
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement ParkedIdentityHealthCheckRegistration; leave SupportsParkedIdentityHealthCheck false.");

    /// <summary>
    /// True in a store whose high-water health check, its <c>Add*HighWaterHealthCheck</c>, is the shared
    /// <see cref="HighWaterMarkHealthCheck" /> (jasperfx#1532), and whose fixture implements
    /// <see cref="HighWaterMarkHealthCheckRegistration" />. Gates the high-water facts of
    /// <see cref="ProjectionLagHealthCheckCompliance{TFixture,TOperations,TQuerySession}" />. Default false.
    /// </summary>
    /// <remarks>
    /// The facts judge the store-global mark by the sequence gap: they stop the daemon, append past the frozen mark
    /// and move the suite's clock. A store that judges its marks by a poll time instead (Fisher with
    /// <c>HighWaterLivenessInterval</c> on) runs them with that interval off.
    /// </remarks>
    public virtual bool SupportsHighWaterMarkHealthCheck => false;

    /// <summary>
    /// The health check registration the store's own <c>Add*HighWaterHealthCheck</c> adds for the store under test,
    /// with <paramref name="settings" /> (jasperfx#1532). Build it the way the store's registration does, normally by
    /// calling the same <see cref="HighWaterMarkHealthCheck.CreateRegistration{TStore}" />. Each call is one
    /// registration, so it must carry a tracker of its own. The suite's service provider is the one described on
    /// <see cref="ParkedIdentityHealthCheckRegistration" />.
    /// </summary>
    public virtual HealthCheckRegistration HighWaterMarkHealthCheckRegistration(HighWaterMarkHealthSettings settings)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement HighWaterMarkHealthCheckRegistration; leave SupportsHighWaterMarkHealthCheck false.");
}
