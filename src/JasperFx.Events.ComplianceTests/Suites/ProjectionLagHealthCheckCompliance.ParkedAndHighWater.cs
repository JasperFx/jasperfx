using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// jasperfx#1532: the two health checks lifted beside <see cref="ProjectionLagHealthCheck" />, the shared
/// <see cref="ParkedIdentityHealthCheck" /> and <see cref="HighWaterMarkHealthCheck" />, as each store registers them,
/// against a real daemon. In this suite rather than one of their own, so a store taking the package does not find a new
/// suite to enroll; each half has its own flag.
/// </summary>
/// <remarks>
/// <para>
/// The high-water facts freeze the mark by stopping the daemon after it caught up, append past it, and move the suite's
/// clock. They judge the store-global mark by the sequence gap, the signal every store has. A store's own reading of
/// its rows (Marten's per-tenant poll times, Fisher's liveness interval, database filters) and its registration API
/// stay in its own tests, with the restart through the coordinator, which JasperFx's unit tests cover.
/// </para>
/// <para>
/// The parked facts park identities of <see cref="ParkingWatchtowerProjection" />, the projection
/// <see cref="ParkedIdentityCompliance{TFixture,TOperations,TQuerySession}" /> uses. Natural keys in the listing are
/// covered by JasperFx's unit tests of the check, not here.
/// </para>
/// </remarks>
public abstract partial class ProjectionLagHealthCheckCompliance<TFixture, TOperations, TQuerySession>
{
    private static readonly TimeSpan StaleThreshold = TimeSpan.FromSeconds(30);

    private static readonly Action<ComplianceStoreConfig> _parkingConfiguration = config =>
    {
        config.SchemaName = "compliance_parked_health";
        config.AddEventType<ParkStarted>();
        config.AddEventType<ParkTicked>();
        config.AddEventType<ParkPoisoned>();
        config.AddEventType<ParkSideEffectRecorded>();
        config.AddProjection(new ParkingWatchtowerProjection(), ProjectionLifecycle.Async);
    };

    #region high water

    private void SkipUnlessHighWaterIsSupported()
    {
        Assert.SkipUnless(theFixture.SupportsHighWaterMarkHealthCheck,
            "This event store's high-water health check is not the shared HighWaterMarkHealthCheck (jasperfx#1532).");
    }

    private HealthCheckRegistration HighWaterRegistrationWith(HighWaterMarkHealthSettings settings)
    {
        var registration = theFixture.HighWaterMarkHealthCheckRegistration(settings);
        registration.Name.ShouldStartWith(HighWaterMarkHealthCheck.DefaultName);
        return registration;
    }

    private async Task<HealthCheckResult> ProbeAsync<TCheck>(HealthCheckRegistration registration)
    {
        var check = registration.Factory(new StoreServices(EventStore, _clock, _daemon));

        // The store's check is the shared one, or a store-named subclass of it
        check.ShouldBeAssignableTo<TCheck>();

        return await check.CheckHealthAsync(new HealthCheckContext { Registration = registration }, Cancellation);
    }

    private async Task<long> HighestSequenceAsync()
        => await (await EventStore.AllDatabases()).First().FetchHighestEventSequenceNumber(Cancellation);

    /// <summary>
    /// Runs the daemon until the mark has reached every event, then stops it, so the mark stays where it is while the
    /// fact appends past it. Returns the frozen mark.
    /// </summary>
    private async Task<long> FreezeTheMarkAsync()
    {
        _daemon = await StartDaemonAsync();
        await AppendAsync(1);

        var highest = await HighestSequenceAsync();
        await _daemon.Tracker.WaitForHighWaterMark(highest, Generous);
        await WaitForNonStaleProjectionDataAsync(Generous);
        await _daemon.StopAllAsync();

        return highest;
    }

    [Fact]
    public async Task the_high_water_check_is_healthy_before_the_daemon_has_written_a_mark()
    {
        SkipUnlessHighWaterIsSupported();
        await AppendAsync(3);

        var result = await ProbeAsync<HighWaterMarkHealthCheck>(
            HighWaterRegistrationWith(new HighWaterMarkHealthSettings(StaleThreshold)));

        result.Status.ShouldBe(HealthStatus.Healthy);
        result.Description.ShouldBe(HighWaterMarkHealth.Healthy);
    }

    [Fact]
    public async Task the_high_water_check_is_healthy_while_the_mark_keeps_up()
    {
        SkipUnlessHighWaterIsSupported();
        await RunTheDaemonAsync();
        var registration = HighWaterRegistrationWith(new HighWaterMarkHealthSettings(StaleThreshold));

        await AppendAsync(10);
        await _daemon!.Tracker.WaitForHighWaterMark(await HighestSequenceAsync(), Generous);
        (await ProbeAsync<HighWaterMarkHealthCheck>(registration)).Status.ShouldBe(HealthStatus.Healthy);

        _clock.Advance(StaleThreshold * 2);
        (await ProbeAsync<HighWaterMarkHealthCheck>(registration)).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task the_high_water_check_is_unhealthy_once_the_mark_sits_still_past_the_threshold_with_events_behind_it()
    {
        SkipUnlessHighWaterIsSupported();
        var mark = await FreezeTheMarkAsync();
        var registration = HighWaterRegistrationWith(new HighWaterMarkHealthSettings(StaleThreshold));

        await AppendAsync(3);

        // The first probe to see the mark behind only starts the clock
        (await ProbeAsync<HighWaterMarkHealthCheck>(registration)).Status.ShouldBe(HealthStatus.Healthy);

        _clock.Advance(StaleThreshold - TimeSpan.FromSeconds(1));
        (await ProbeAsync<HighWaterMarkHealthCheck>(registration)).Status.ShouldBe(HealthStatus.Healthy);

        _clock.Advance(TimeSpan.FromSeconds(1));
        var result = await ProbeAsync<HighWaterMarkHealthCheck>(registration);
        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldNotBeNull().ShouldContain($"has been stuck at {mark} with 3 later event(s)");
        result.Exception.ShouldBeNull();
    }

    [Fact]
    public async Task the_high_water_check_ignores_a_gap_within_the_minimum()
    {
        SkipUnlessHighWaterIsSupported();
        await FreezeTheMarkAsync();
        var registration = HighWaterRegistrationWith(new HighWaterMarkHealthSettings(StaleThreshold, MinimumGap: 2));

        await AppendAsync(2);

        (await ProbeAsync<HighWaterMarkHealthCheck>(registration)).Status.ShouldBe(HealthStatus.Healthy);
        _clock.Advance(StaleThreshold * 2);
        (await ProbeAsync<HighWaterMarkHealthCheck>(registration)).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task a_mark_that_moves_before_the_threshold_starts_the_high_water_clock_again()
    {
        SkipUnlessHighWaterIsSupported();
        await FreezeTheMarkAsync();
        var registration = HighWaterRegistrationWith(new HighWaterMarkHealthSettings(StaleThreshold));
        await AppendAsync(3);
        await ProbeAsync<HighWaterMarkHealthCheck>(registration);
        _clock.Advance(TimeSpan.FromSeconds(20));

        // The agent runs again, moves the mark, and stops again, with events behind the new mark
        await FreezeTheMarkAsync();
        await AppendAsync(3);
        (await ProbeAsync<HighWaterMarkHealthCheck>(registration)).Status.ShouldBe(HealthStatus.Healthy);

        // Forty seconds after the first sighting, but timed from the probe that saw the mark move
        _clock.Advance(TimeSpan.FromSeconds(20));
        (await ProbeAsync<HighWaterMarkHealthCheck>(registration)).Status.ShouldBe(HealthStatus.Healthy);

        _clock.Advance(TimeSpan.FromSeconds(10));
        (await ProbeAsync<HighWaterMarkHealthCheck>(registration)).Status.ShouldBe(HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task each_high_water_registration_keeps_its_own_tracker()
    {
        SkipUnlessHighWaterIsSupported();
        await FreezeTheMarkAsync();
        await AppendAsync(3);

        var settings = new HighWaterMarkHealthSettings(StaleThreshold);
        var first = HighWaterRegistrationWith(settings);
        var second = HighWaterRegistrationWith(settings);

        (await ProbeAsync<HighWaterMarkHealthCheck>(first)).Status.ShouldBe(HealthStatus.Healthy);

        _clock.Advance(StaleThreshold);
        (await ProbeAsync<HighWaterMarkHealthCheck>(second)).Status.ShouldBe(HealthStatus.Healthy);
        (await ProbeAsync<HighWaterMarkHealthCheck>(first)).Status.ShouldBe(HealthStatus.Unhealthy);

        _clock.Advance(StaleThreshold);
        (await ProbeAsync<HighWaterMarkHealthCheck>(second)).Status.ShouldBe(HealthStatus.Unhealthy);
    }

    #endregion

    #region parked identities

    private void SkipUnlessParkedIsSupported()
    {
        Assert.SkipUnless(theFixture.SupportsParkedIdentityHealthCheck && theFixture.SupportsParkedIdentities,
            "This event store's parked-identities health check is not the shared ParkedIdentityHealthCheck (jasperfx#1532), or it does not park identities.");
    }

    private HealthCheckRegistration ParkedRegistration()
    {
        var registration = theFixture.ParkedIdentityHealthCheckRegistration();
        registration.Name.ShouldStartWith(ParkedIdentityHealthCheck.DefaultName);
        return registration;
    }

    private async Task ParkAsync(Action<ErrorHandlingOptions>? alter = null)
    {
        await theFixture.ConfigureAsync(_parkingConfiguration);
        await theFixture.CleanEventDataAsync();

        var store = (IEventStore<TOperations, TQuerySession>)EventStore;
        store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Park;
        alter?.Invoke(store.ContinuousErrors);
    }

    private async Task<Guid> ATowerAsync()
    {
        var id = Guid.NewGuid();
        await using var session = OpenSession();
        EventsFor(session).StartStream<ComplianceWatchtower>(id, new ParkStarted(), new ParkTicked());
        await SaveChangesAsync(session);
        return id;
    }

    private async Task PoisonAsync(IReadOnlyList<Guid> towers)
    {
        foreach (var tower in towers) ParkingPoison.On(tower);

        await using var session = OpenSession();
        foreach (var tower in towers) EventsFor(session).Append(tower, new ParkPoisoned());
        await SaveChangesAsync(session);
    }

    private async Task<int> ParkedCountAsync()
    {
        var counts = await (await EventStore.AllDatabases()).First().FetchParkedCountsAsync(null, Cancellation);
        return counts.Sum(x => x.Count);
    }

    private async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTimeOffset.UtcNow.Add(Generous);
        while (!await condition())
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline, what);
            await Task.Delay(100, Cancellation);
        }
    }

    /// <summary>
    /// jasperfx#1564: true once the shard is paused AND the pause is recorded as
    /// <see cref="ShardFailureCategory.ParkedLimitReached" /> where the store's check reads it. A store with extended
    /// progression (Marten) reads the progression row, which <see cref="ExtendedProgressionWriter" /> writes in the
    /// background after the agent flips to Paused, so under CI load the status alone came first and the probe read
    /// Degraded. A store without it (the in-memory store) reads the running agent, whose failure is set before its status.
    /// </summary>
    private async Task<bool> theCapIsRecordedAsync(string shard)
    {
        if (_daemon!.StatusFor(shard) != AgentStatus.Paused) return false;

        if (!EventStore.ExtendedProgressionEnabled)
        {
            return _daemon.CurrentAgents().Any(x =>
                x.Name.Identity == shard && x.Failure?.Category == ShardFailureCategory.ParkedLimitReached);
        }

        foreach (var database in await EventStore.AllDatabases())
        {
            var progress = await database.AllProjectionProgress(Cancellation);
            if (progress.Any(x =>
                    x.ShardName == shard && x.Failure?.Category == ShardFailureCategory.ParkedLimitReached))
            {
                return true;
            }
        }

        return false;
    }

    [Fact]
    public async Task the_parked_identities_check_is_healthy_with_nothing_parked()
    {
        SkipUnlessParkedIsSupported();
        await ParkAsync();
        _daemon = await StartDaemonAsync();
        await ATowerAsync();
        await WaitForNonStaleProjectionDataAsync(Generous);

        var result = await ProbeAsync<ParkedIdentityHealthCheck>(ParkedRegistration());

        result.Status.ShouldBe(HealthStatus.Healthy);
        result.Description.ShouldBe(ParkedIdentityHealthCheck.NothingParked);
    }

    [Fact]
    public async Task the_parked_identities_check_is_degraded_while_an_identity_is_parked_and_healthy_once_it_is_discarded()
    {
        SkipUnlessParkedIsSupported();
        await ParkAsync();
        _daemon = await StartDaemonAsync();
        var parked = await ATowerAsync();
        await ATowerAsync();
        await WaitForNonStaleProjectionDataAsync(Generous);
        var registration = ParkedRegistration();

        try
        {
            await PoisonAsync([parked]);
            await EventuallyAsync(async () => await ParkedCountAsync() == 1, "the tower never parked");

            var degraded = await ProbeAsync<ParkedIdentityHealthCheck>(registration);
            degraded.Status.ShouldBe(HealthStatus.Degraded);

            var identity = ParkedIdentityText.Format(parked);
            var description = degraded.Description.ShouldNotBeNull();
            description.ShouldStartWith($"1 projection identity is parked: {ParkingWatchtowerProjection.ProjectionName} (tenant ");
            description.ShouldEndWith($"Parked identities: {ParkingWatchtowerProjection.ProjectionName}: {identity}");
            degraded.Data[ParkingWatchtowerProjection.ProjectionName].ShouldBeOfType<string[]>()
                .ShouldHaveSingleItem().ShouldBe(identity);

            (await _daemon.DiscardParkedIdentityAsync(ParkingWatchtowerProjection.ProjectionName, null, parked,
                Cancellation)).Outcome.ShouldBe(ParkedReplayOutcome.Discarded);

            var healthy = await ProbeAsync<ParkedIdentityHealthCheck>(registration);
            healthy.Status.ShouldBe(HealthStatus.Healthy);
            healthy.Description.ShouldBe(ParkedIdentityHealthCheck.NothingParked);
        }
        finally
        {
            ParkingPoison.Off(parked);
        }
    }

    [Fact]
    public async Task the_parked_identities_check_lists_at_most_ten_identities_of_a_projection()
    {
        SkipUnlessParkedIsSupported();
        await ParkAsync();
        _daemon = await StartDaemonAsync();

        var towers = new List<Guid>();
        for (var i = 0; i < 12; i++) towers.Add(await ATowerAsync());
        await WaitForNonStaleProjectionDataAsync(Generous);

        try
        {
            // Twelve of twelve in one batch is still under ErrorHandlingOptions.ParkedTripMinimum, so all of them park
            await PoisonAsync(towers);
            await EventuallyAsync(async () => await ParkedCountAsync() == 12, "the towers never all parked");

            var result = await ProbeAsync<ParkedIdentityHealthCheck>(ParkedRegistration());
            result.Status.ShouldBe(HealthStatus.Degraded);

            var description = result.Description.ShouldNotBeNull();
            description.ShouldStartWith("12 projection identities are parked: ");
            description.ShouldEndWith(" and 2 more");

            var listed = result.Data[ParkingWatchtowerProjection.ProjectionName].ShouldBeOfType<string[]>();
            listed.Length.ShouldBe(ParkedIdentityHealthCheck.IdentitiesListedPerProjection);
            listed.ShouldAllBe(x => towers.Select(t => ParkedIdentityText.Format(t)).Contains(x));
        }
        finally
        {
            foreach (var tower in towers) ParkingPoison.Off(tower);
        }
    }

    [Fact]
    public async Task the_parked_identities_check_is_unhealthy_while_a_shard_is_paused_at_the_parking_cap()
    {
        SkipUnlessParkedIsSupported();
        await ParkAsync(x => x.MaxParkedIdentitiesPerShard = 1);
        _daemon = await StartDaemonAsync();
        var first = await ATowerAsync();
        var second = await ATowerAsync();
        await WaitForNonStaleProjectionDataAsync(Generous);
        var shard = EventStore.RegisteredShardNames()
            .Single(x => x.Name == ParkingWatchtowerProjection.ProjectionName).Identity;
        var registration = ParkedRegistration();

        try
        {
            await PoisonAsync([first]);
            await EventuallyAsync(async () => await ParkedCountAsync() == 1, "the first tower never parked");
            (await ProbeAsync<ParkedIdentityHealthCheck>(registration)).Status.ShouldBe(HealthStatus.Degraded);

            await PoisonAsync([second]);
            await EventuallyAsync(() => theCapIsRecordedAsync(shard),
                "the shard never paused at the parking cap, or the pause was never recorded as ParkedLimitReached");

            var result = await ProbeAsync<ParkedIdentityHealthCheck>(registration);
            result.Status.ShouldBe(HealthStatus.Unhealthy);
            result.Description.ShouldNotBeNull().ShouldStartWith($"Paused at the parking cap: {shard}.");
            result.Exception.ShouldBeNull();
        }
        finally
        {
            ParkingPoison.Off(first);
            ParkingPoison.Off(second);
        }
    }

    #endregion
}
