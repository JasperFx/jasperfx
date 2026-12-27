using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Descriptors;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

public record WingOpened(string Name);

/// <summary>
/// jasperfx#1493: an inspection of a wing, which fails while <see cref="TransientBatchFaults" /> says its stream should,
/// so the paused-shard fact can pause the shard and then let it recover. No other fact appends one.
/// </summary>
public record WingInspected;

/// <summary>
/// A deliberately plain self-aggregating snapshot type for the coordinator suite. The daemon has to
/// be projecting <em>something</em> for reachability and pause/resume to be observable facts rather
/// than claims about registration alone.
/// </summary>
public partial class WingRoster
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public int Inspections { get; set; }

    public void Apply(WingOpened e) => Name = e.Name;

    public void Apply(IEvent<WingInspected> e)
    {
        TransientBatchFaults.Visit(e.StreamId);
        Inspections++;
    }
}

/// <summary>
/// Proves a store registers a REACHABLE <see cref="IProjectionCoordinator"/> over a host built the
/// documented way — the product's own DI registration plus its documented async daemon
/// registration — and that both documented routes to it land on one instance (jasperfx#732).
/// </summary>
/// <remarks>
/// <para>
/// Every other daemon suite drives a daemon the fixture constructed by hand, which can never
/// observe whether the documented registration produces a coordinator application code can reach.
/// fisher#138 shipped exactly that gap: the store registered only an <c>IHostedService</c> over an
/// internal class implementing nothing else, so <c>GetRequiredService&lt;IProjectionCoordinator&gt;()</c>
/// threw and the <c>GetServices&lt;IHostedService&gt;().OfType&lt;IProjectionCoordinator&gt;()</c>
/// fallback found nothing — and the store passed all 37 suites the whole time. This is the third
/// instance of one pattern (jasperfx#700's unfilled usage slots, jasperfx#718's identity-carrying
/// DCB aggregates): the store is silently the odd one out, nothing dialect-specific prompts a look,
/// and the symptom surfaces in a downstream consumer.
/// </para>
/// <para>
/// Which is why this suite deliberately carries NO capability gate. The fixture seam
/// (<c>StartCoordinatorHostAsync</c>) has a throwing default so consumers keep compiling across the
/// bump, but a store that enrolls the suite without implementing it fails every fact rather than
/// skipping — a skippable registration check recreates the silent gap the suite exists to close.
/// The one gated fact is the ancillary marker-typed coordinator, gated on
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsAncillaryCoordinators"/>
/// because not every store has ancillary registration at all.
/// </para>
/// <para>
/// The same-instance fact is a correctness matter and not just tidiness: two registrations of one
/// coordinator are two daemons over one database, which for a single-writer store is two writers
/// contending for the same lock. And the pause/resume fact is the one that would have caught
/// fisher#138's real bug — its <c>StartAsync</c> only started daemons for databases not already
/// running, so a naive <c>ResumeAsync</c> restarted nothing. The first append-and-wait round
/// before the pause is load-bearing for the same reason: it proves the daemon was genuinely
/// running, so a post-resume timeout indicts resume rather than startup.
/// </para>
/// </remarks>
public abstract class ProjectionCoordinatorCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_coordinator";

        config.AddEventType<WingOpened>();
        config.AddEventType<WingInspected>();

        config.Snapshot<WingRoster>(SnapshotLifecycle.Async);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private async Task<Guid> OpenWingAsync(IComplianceCoordinatorHost<TOperations> host, string name)
    {
        var id = Guid.NewGuid();

        await using (var session = host.OpenSession())
        {
            EventsFor(session).StartStream<WingRoster>(id, new WingOpened(name));
            await SaveChangesAsync(session);
        }

        return id;
    }

    [Fact]
    public async Task the_coordinator_resolves_from_the_container()
    {
        await using var host = await StartCoordinatorHostAsync();

        host.Services.GetRequiredService<IProjectionCoordinator>().ShouldNotBeNull();
    }

    /// <summary>
    /// The documented fallback for a host that resolves hosted services rather than the interface —
    /// walking <c>GetServices&lt;IHostedService&gt;()</c> and casting — must find the SAME instance
    /// the container hands out, and exactly one of it. Two instances would be two daemons over one
    /// database; none is fisher#138. The strict single-item walk is why the default host registers
    /// only the primary store — an ancillary coordinator would be a second, legitimate item.
    /// </summary>
    [Fact]
    public async Task the_hosted_service_and_the_resolved_coordinator_are_one_instance()
    {
        await using var host = await StartCoordinatorHostAsync();

        var resolved = host.Services.GetRequiredService<IProjectionCoordinator>();

        var walked = host.Services.GetServices<IHostedService>()
            .OfType<IProjectionCoordinator>()
            .ShouldHaveSingleItem();

        walked.ShouldBeSameAs(resolved);
    }

    [Fact]
    public async Task the_main_database_daemon_is_reachable_and_projecting()
    {
        await using var host = await StartCoordinatorHostAsync();
        var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();

        var id = await OpenWingAsync(host, "East Wing");

        var daemon = coordinator.DaemonForMainDatabase();
        daemon.ShouldNotBeNull();
        await daemon.WaitForNonStaleData(_timeout);

        await using var query = host.OpenSession();
        var roster = await LoadDocumentAsync<WingRoster>(query, id);
        roster.ShouldNotBeNull();
        roster.Name.ShouldBe("East Wing");
    }

    /// <summary>
    /// Reference identity on purpose: the coordinator's whole job is to HOLD its daemons, which is
    /// what pause and resume operate on. A coordinator constructing a fresh daemon per call would
    /// pass a value-equality check while running two daemons over one database.
    /// </summary>
    [Fact]
    public async Task all_daemons_includes_the_main_database_daemon()
    {
        await using var host = await StartCoordinatorHostAsync();
        var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();

        var daemon = coordinator.DaemonForMainDatabase();

        var all = await coordinator.AllDaemonsAsync();
        all.Any(x => ReferenceEquals(x, daemon)).ShouldBeTrue();
    }

    /// <summary>
    /// The fact that would have caught fisher#138's real bug: pause must stop agents without
    /// disposing the daemons, and resume must restart agents on the daemons already held — a
    /// <c>StartAsync</c> that only starts daemons for databases not already running restarts
    /// nothing after a pause, and the second wait here times out naming shards that recorded no
    /// progress.
    /// </summary>
    [Fact]
    public async Task pause_then_resume_leaves_the_daemon_projecting()
    {
        await using var host = await StartCoordinatorHostAsync();
        var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();

        var before = await OpenWingAsync(host, "Before Pause");
        await coordinator.DaemonForMainDatabase().WaitForNonStaleData(_timeout);

        await coordinator.PauseAsync();
        await coordinator.ResumeAsync();

        var after = await OpenWingAsync(host, "After Resume");
        await coordinator.DaemonForMainDatabase().WaitForNonStaleData(_timeout);

        await using var query = host.OpenSession();

        var resumed = await LoadDocumentAsync<WingRoster>(query, after);
        resumed.ShouldNotBeNull();
        resumed.Name.ShouldBe("After Resume");

        var original = await LoadDocumentAsync<WingRoster>(query, before);
        original.ShouldNotBeNull();
        original.Name.ShouldBe("Before Pause");
    }

    /// <summary>
    /// jasperfx#1482, from Marten's <c>Bug_5055_5056_coordinator_double_stop.stopping_the_coordinator_twice_is_quiet_and_safe</c>:
    /// at shutdown a coordinator is routinely stopped twice (a double hosted-service registration, a user's pause
    /// followed by the host's stop, Wolverine quiescing before the host stops). The second stop finds nothing to stop
    /// and must not throw over daemons the first one already disposed. Marten's check of its own error log stays in
    /// Marten.
    /// </summary>
    [Fact]
    public async Task stopping_the_coordinator_twice_is_quiet_and_safe()
    {
        await using var host = await StartCoordinatorHostAsync();
        var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();

        // Get the coordinator genuinely running agents before stopping it
        await OpenWingAsync(host, "Before Stop");
        await coordinator.DaemonForMainDatabase().WaitForNonStaleData(_timeout);

        var hosted = (IHostedService)coordinator;
        await hosted.StopAsync(default);
        await Should.NotThrowAsync(() => hosted.StopAsync(default));
    }

    /// <summary>
    /// jasperfx#1482, from Fisher's <c>overlapping_daemon_lifecycle.overlapping_stops_and_pauses_never_throw</c> and
    /// Marten's <c>Bug_5842_explicit_coordinator_overlapping_lifecycle</c>: stops and pauses racing each other, round
    /// after round with a resume between, never throw. Added here: after the last round a resume leaves the coordinator
    /// projecting, so a race that left the coordinator holding a disposed daemon shows as a timeout rather than passing.
    /// </summary>
    [Fact]
    public async Task overlapping_stops_and_pauses_never_throw_and_a_resume_projects_again()
    {
        await using var host = await StartCoordinatorHostAsync();
        var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();
        var hosted = (IHostedService)coordinator;

        for (var round = 0; round < 20; round++)
        {
            await coordinator.ResumeAsync();

            await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() => i % 2 == 0
                ? hosted.StopAsync(default)
                : coordinator.PauseAsync())));
        }

        await coordinator.ResumeAsync();

        var id = await OpenWingAsync(host, "After The Race");
        await coordinator.DaemonForMainDatabase().WaitForNonStaleData(_timeout);

        await using var query = host.OpenSession();
        (await LoadDocumentAsync<WingRoster>(query, id)).ShouldNotBeNull().Name.ShouldBe("After The Race");
    }

    /// <summary>
    /// The one gated fact, because not every store has ancillary store registration. When it does,
    /// the ancillary coordinator must be its own instance — one non-generic coordinator can only
    /// mean one store — and must itself be registered as a hosted service exactly once, for the
    /// same two-daemons reason as the main one.
    /// </summary>
    [Fact]
    public async Task an_ancillary_store_registers_a_marker_typed_coordinator()
    {
        Assert.SkipUnless(theFixture.SupportsAncillaryCoordinators,
            "This event store does not support ancillary store registration with marker-typed coordinators");

        await using var host = await StartCoordinatorHostAsync(includeAncillaryStore: true);

        var main = host.Services.GetRequiredService<IProjectionCoordinator>();
        var ancillary = theFixture.AncillaryCoordinatorFrom(host.Services);

        ancillary.ShouldNotBeNull();
        ancillary.ShouldNotBeSameAs(main);

        host.Services.GetServices<IHostedService>()
            .OfType<IProjectionCoordinator>()
            .Count(x => ReferenceEquals(x, ancillary))
            .ShouldBe(1);
    }

    #region the host seam's options (jasperfx#1493)

    private static readonly TimeSpan _quietPeriod = TimeSpan.FromSeconds(1);

    private string theShard => EventStore.RegisteredShardNames().Single().Identity;

    private static async Task<bool> runsAsync(IComplianceCoordinatorHost<TOperations> host, string shard)
    {
        var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();

        return (await coordinator.AllDaemonsAsync())
            .SelectMany(x => x.CurrentAgents())
            .Any(x => x.Name.Identity == shard && x.Status == AgentStatus.Running);
    }

    private static async Task<AgentStatus?> statusAsync(IComplianceCoordinatorHost<TOperations> host, string shard)
    {
        var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();

        return (await coordinator.AllDaemonsAsync())
            .SelectMany(x => x.CurrentAgents())
            .FirstOrDefault(x => x.Name.Identity == shard)?.Status;
    }

    private async Task waitUntilAsync(Func<Task<bool>> condition, string description)
    {
        var deadline = DateTimeOffset.UtcNow.Add(_timeout);
        while (!await condition())
        {
            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline, $"Timed out waiting until {description}");
            await Task.Delay(50, Cancellation);
        }
    }

    /// <summary>
    /// jasperfx#1493, from Polecat's <c>add_async_daemon_hosting_tests.a_mode_that_hosts_nothing_starts_nothing</c>,
    /// Fisher's <c>service_registration.a_disabled_daemon_registers_no_hosted_service</c> and
    /// <c>an_externally_managed_daemon_registers_no_hosted_service</c>, and Marten's
    /// <c>daemon_mode_externally_managed.add_async_daemon_with_externally_managed_registers_no_coordination</c>.
    /// <see cref="DaemonMode.Disabled" /> hosts nothing, and <see cref="DaemonMode.ExternallyManaged" /> means another
    /// system (Wolverine's managed distribution) runs the shards. Either way the documented daemon registration
    /// registers no coordinator, and nothing on the host projects.
    /// </summary>
    [Theory]
    [InlineData(DaemonMode.Disabled)]
    [InlineData(DaemonMode.ExternallyManaged)]
    public async Task a_mode_that_hosts_nothing_registers_no_coordinator_and_projects_nothing(DaemonMode mode)
    {
        Assert.SkipUnless(theFixture.SupportsCoordinatorHostDaemonModes,
            "This event store's coordinator host does not take a daemon mode (jasperfx#1493)");

        await using var host = await StartCoordinatorHostAsync(new ComplianceCoordinatorHostOptions { Mode = mode });

        host.Services.GetService<IProjectionCoordinator>().ShouldBeNull();
        host.Services.GetServices<IHostedService>().OfType<IProjectionCoordinator>().ShouldBeEmpty();

        var id = await OpenWingAsync(host, "Nobody Home");
        await Task.Delay(_quietPeriod, Cancellation);

        await using var query = host.OpenSession();
        (await LoadDocumentAsync<WingRoster>(query, id)).ShouldBeNull();
    }

    /// <summary>
    /// jasperfx#1493, from Polecat's <c>add_async_daemon_hosting_tests.a_second_hot_cold_node_runs_nothing_until_the_first_one_goes_away</c>
    /// and Marten's manual-only <c>HotCold_leadership_election</c>: two <see cref="DaemonMode.HotCold" /> hosts on one
    /// database elect one leader. The second runs nothing while the first holds the shard, and takes it over, and
    /// projects, once the first stops.
    /// </summary>
    [Fact]
    public async Task a_second_hot_cold_node_runs_nothing_until_the_first_one_goes_away()
    {
        Assert.SkipUnless(theFixture.SupportsHotColdCoordinatorHosts,
            "This event store's coordinator host does not run HotCold (jasperfx#1493)");

        var options = new ComplianceCoordinatorHostOptions { Mode = DaemonMode.HotCold, FastCoordinatorLoop = true };
        var shard = theShard;

        var first = await StartCoordinatorHostAsync(options);
        var firstStopped = false;
        try
        {
            await waitUntilAsync(() => runsAsync(first, shard), "the first node ran the shard");

            await using var second = await StartCoordinatorHostAsync(options);

            // Ten leadership polls: plenty for a node that was going to start something to have started it
            await Task.Delay(_quietPeriod, Cancellation);
            (await runsAsync(second, shard)).ShouldBeFalse();

            await first.DisposeAsync();
            firstStopped = true;

            await waitUntilAsync(() => runsAsync(second, shard), "the second node took the shard over");

            var id = await OpenWingAsync(second, "Night Shift");
            await second.Services.GetRequiredService<IProjectionCoordinator>().DaemonForMainDatabase()
                .WaitForNonStaleData(_timeout);

            await using var query = second.OpenSession();
            (await LoadDocumentAsync<WingRoster>(query, id)).ShouldNotBeNull().Name.ShouldBe("Night Shift");
        }
        finally
        {
            if (!firstStopped) await first.DisposeAsync();
        }
    }

    /// <summary>
    /// jasperfx#1493, from Polecat's <c>add_async_daemon_hosting_tests.registering_twice_still_hosts_one_coordinator</c>
    /// and <c>ancillary_store_coordinator_tests.a_marked_store_hosts_one_coordinator_however_often_it_is_asked</c>, and
    /// Marten's <c>Bug_5055_5056_coordinator_double_stop.add_async_daemon_twice_registers_a_single_hosted_coordinator</c>
    /// and <c>add_async_daemon_twice_on_a_separate_store_registers_a_single_hosted_coordinator</c>. A host that calls the
    /// daemon registration twice (from two places in an application, say) hosts exactly what a host that called it once
    /// does: one coordinator per store, resolved and hosted as one instance. Two would be two daemons over one database,
    /// and a host stopping one coordinator twice (marten#5055).
    /// </summary>
    [Fact]
    public async Task registering_the_daemon_twice_still_hosts_one_coordinator()
    {
        Assert.SkipUnless(theFixture.SupportsRepeatedDaemonRegistration,
            "This event store's coordinator host cannot register its daemon twice (jasperfx#1493)");

        var ancillary = theFixture.SupportsAncillaryCoordinators;

        int hostedOnce;
        await using (var once = await StartCoordinatorHostAsync(
                         new ComplianceCoordinatorHostOptions { IncludeAncillaryStore = ancillary }))
        {
            hostedOnce = once.Services.GetServices<IHostedService>().Count();
        }

        await using var host = await StartCoordinatorHostAsync(new ComplianceCoordinatorHostOptions
        {
            IncludeAncillaryStore = ancillary, RegisterDaemonTwice = true
        });

        host.Services.GetServices<IHostedService>().Count().ShouldBe(hostedOnce);

        var main = host.Services.GetServices<IProjectionCoordinator>().ShouldHaveSingleItem();
        var hosted = host.Services.GetServices<IHostedService>().OfType<IProjectionCoordinator>().ToArray();
        hosted.Count(x => ReferenceEquals(x, main)).ShouldBe(1);

        if (ancillary)
        {
            var marked = theFixture.AncillaryCoordinatorFrom(host.Services);
            hosted.Count(x => ReferenceEquals(x, marked)).ShouldBe(1);
            hosted.Length.ShouldBe(2);
        }
        else
        {
            hosted.ShouldHaveSingleItem();
        }

        // ... and the one coordinator projects
        var id = await OpenWingAsync(host, "Registered Twice");
        await main.DaemonForMainDatabase().WaitForNonStaleData(_timeout);

        await using var query = host.OpenSession();
        (await LoadDocumentAsync<WingRoster>(query, id)).ShouldNotBeNull().Name.ShouldBe("Registered Twice");
    }

    /// <summary>
    /// jasperfx#1493, from Polecat's <c>ancillary_store_coordinator_tests.a_marked_coordinator_runs_its_own_stores_projections</c>
    /// (polecat#847, where the marked store's coordinator ran nothing): an ancillary store's coordinator runs that
    /// store's projections, over that store's events, and writes nothing into the primary store.
    /// </summary>
    [Fact]
    public async Task an_ancillary_stores_coordinator_runs_its_own_stores_projections()
    {
        Assert.SkipUnless(theFixture.SupportsAncillaryCoordinators && theFixture.SupportsAncillaryCoordinatorSessions,
            "This event store's coordinator host cannot open sessions on an ancillary store (jasperfx#1493)");

        await using var host = await StartCoordinatorHostAsync(
            new ComplianceCoordinatorHostOptions { IncludeAncillaryStore = true });
        var ancillary = theFixture.AncillaryCoordinatorFrom(host.Services);

        var id = Guid.NewGuid();
        await using (var session = host.OpenAncillarySession())
        {
            EventsFor(session).StartStream<WingRoster>(id, new WingOpened("Annex"));
            await SaveChangesAsync(session);
        }

        await ancillary.DaemonForMainDatabase().WaitForNonStaleData(_timeout);

        await using (var query = host.OpenAncillarySession())
        {
            (await LoadDocumentAsync<WingRoster>(query, id)).ShouldNotBeNull().Name.ShouldBe("Annex");
        }

        await using (var query = host.OpenSession())
        {
            (await LoadDocumentAsync<WingRoster>(query, id)).ShouldBeNull();
        }
    }

    /// <summary>
    /// jasperfx#1493, from Polecat's <c>add_async_daemon_hosting_tests.a_paused_shard_resumes_on_its_own</c>
    /// (marten#5754): a failure the daemon cannot get past pauses the shard, and only the coordinator's loop restarts a
    /// paused shard. Once the cause has gone, a hosted coordinator restarts it on its own, with nothing calling resume,
    /// and the shard carries on from the event that failed.
    /// </summary>
    [Fact]
    public async Task a_paused_shard_is_restarted_by_the_coordinator()
    {
        Assert.SkipUnless(theFixture.SupportsCoordinatorPausedShardRestart,
            "This event store's hosted coordinator does not restart a paused shard (jasperfx#1493)");

        await using var host = await StartCoordinatorHostAsync(
            new ComplianceCoordinatorHostOptions { FastCoordinatorLoop = true });
        var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();
        var shard = theShard;

        // Pause on an apply error rather than skipping past it
        ((IEventStore<TOperations, TQuerySession>)host.EventStore).ContinuousErrors.ApplyErrors =
            ProjectionErrorAction.Pause;

        var id = await OpenWingAsync(host, "Under Inspection");
        await coordinator.DaemonForMainDatabase().WaitForNonStaleData(_timeout);

        TransientBatchFaults.Fail(id, int.MaxValue, () => new InvalidOperationException("The inspector is out"));
        try
        {
            await using (var session = host.OpenSession())
            {
                EventsFor(session).Append(id, new WingInspected());
                await SaveChangesAsync(session);
            }

            await waitUntilAsync(async () => await statusAsync(host, shard) == AgentStatus.Paused, "the shard paused");

            // The cause goes away. Nothing calls resume: the coordinator has to notice on its own
            TransientBatchFaults.Forget(id);

            await waitUntilAsync(async () =>
            {
                await using var query = host.OpenSession();
                return (await LoadDocumentAsync<WingRoster>(query, id))?.Inspections == 1;
            }, "the restarted shard applied the inspection");

            (await statusAsync(host, shard)).ShouldBe(AgentStatus.Running);
        }
        finally
        {
            TransientBatchFaults.Forget(id);
        }
    }

    #endregion

    #region the host's logging (jasperfx#1493)

    private async Task<int> parkedOnAsync(IComplianceCoordinatorHost<TOperations> host)
    {
        var count = 0;
        foreach (var database in await host.EventStore.AllDatabases())
        {
            count += (await database.FetchParkedIdentitiesAsync(new ParkedIdentityQuery(), Cancellation)).Count;
        }

        return count;
    }

    private async Task InspectAsync(IComplianceCoordinatorHost<TOperations> host, Guid wing)
    {
        await using var session = host.OpenSession();
        EventsFor(session).Append(wing, new WingInspected());
        await SaveChangesAsync(session);
    }

    private async Task waitForLogAsync(ComplianceLogCapture log, Func<ComplianceLogEntry, bool> entry,
        string description)
    {
        var deadline = DateTimeOffset.UtcNow.Add(_timeout);
        while (!log.Entries.Any(entry))
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new ShouldAssertException(
                    $"Timed out waiting until {description}. Logged:{System.Environment.NewLine}{log.Dump()}");
            }

            await Task.Delay(50, Cancellation);
        }
    }

    // The warning JasperFx's shared aggregation runner logs for each identity it parks, with the apply failure attached
    private static Func<ComplianceLogEntry, bool> aParkOf(Guid wing)
        => x => x.Level == LogLevel.Warning
                && x.Message.Contains("parked " + ParkedIdentityText.Format(wing))
                && x.Exception != null;

    /// <summary>
    /// jasperfx#1493, from Polecat's and Fisher's <c>daemon_logging.the_hosted_daemon_logs_its_parking</c>: the daemon a
    /// coordinator hosts logs through the host's <c>ILoggerFactory</c>, so an identity it parks reaches the application's
    /// logging. The fact reads the warning JasperFx's shared daemon code writes for a park; the lines a store writes on
    /// its own stay with the store.
    /// </summary>
    [Fact]
    public async Task the_hosted_daemon_logs_a_parked_identity_through_the_hosts_logging()
    {
        Assert.SkipUnless(theFixture.SupportsCoordinatorHostLogging && theFixture.SupportsParkedIdentities,
            "This event store's coordinator host does not take a logging provider, or the store does not park (jasperfx#1493)");

        var log = new ComplianceLogCapture();
        await using var host = await StartCoordinatorHostAsync(new ComplianceCoordinatorHostOptions { LoggerProvider = log });
        var coordinator = host.Services.GetRequiredService<IProjectionCoordinator>();

        ((IEventStore<TOperations, TQuerySession>)host.EventStore).ContinuousErrors.ApplyErrors =
            ProjectionErrorAction.Park;

        var id = await OpenWingAsync(host, "Logged Wing");
        await coordinator.DaemonForMainDatabase().WaitForNonStaleData(_timeout);

        TransientBatchFaults.Fail(id, int.MaxValue, () => new InvalidOperationException("The inspector is out"));
        try
        {
            await InspectAsync(host, id);

            await waitUntilAsync(async () => await parkedOnAsync(host) == 1, "the wing was parked");
            await waitForLogAsync(log, aParkOf(id), "the park was logged through the host's logging");
        }
        finally
        {
            TransientBatchFaults.Forget(id);
        }
    }

    /// <summary>
    /// jasperfx#1493, from Polecat's and Fisher's
    /// <c>daemon_logging.a_daemon_built_and_started_the_way_wolverine_does_it_logs_its_parking</c> (fisher#658,
    /// polecat#1109): with the daemon <see cref="DaemonMode.ExternallyManaged" />, Wolverine's managed distribution builds
    /// each daemon through <see cref="IEventStore.BuildProjectionDaemonAsync(DatabaseId)" />, for the
    /// <see cref="DatabaseId" /> it reads from the store's database descriptor, and starts one agent at a time. That seam
    /// takes no logger, and both stores once handed such a daemon <c>NullLogger</c>, so every park and the
    /// <see cref="ParkedLimitReachedException" /> that pauses a shard past the cap went nowhere. Both must reach the
    /// host's logging.
    /// </summary>
    [Fact]
    public async Task a_daemon_built_for_a_database_the_way_wolverine_does_logs_through_the_hosts_logging()
    {
        Assert.SkipUnless(theFixture.SupportsCoordinatorHostLogging && theFixture.SupportsCoordinatorHostDaemonModes &&
                          theFixture.SupportsParkedIdentities,
            "This event store's coordinator host does not take a logging provider or a daemon mode, or the store does not park (jasperfx#1493)");

        var log = new ComplianceLogCapture();
        await using var host = await StartCoordinatorHostAsync(new ComplianceCoordinatorHostOptions
        {
            Mode = DaemonMode.ExternallyManaged, LoggerProvider = log
        });

        var store = host.EventStore;
        var errors = ((IEventStore<TOperations, TQuerySession>)store).ContinuousErrors;
        errors.ApplyErrors = ProjectionErrorAction.Park;

        // So the second park passes the cap and pauses the shard
        errors.MaxParkedIdentitiesPerShard = 1;

        // The same descriptor, and the same id, Wolverine builds its agents from
        var usage = (await store.TryDescribeDatabasesAsync(Cancellation)).ShouldNotBeNull();
        var database = usage.MainDatabase ?? usage.Databases.ShouldHaveSingleItem();
        var shard = store.RegisteredShardNames().Single();

        var first = await OpenWingAsync(host, "First Wing");
        var second = await OpenWingAsync(host, "Second Wing");
        TransientBatchFaults.Fail(first, int.MaxValue, () => new InvalidOperationException("The inspector is out"));
        TransientBatchFaults.Fail(second, int.MaxValue, () => new InvalidOperationException("The inspector is out"));

        var daemon = await store.BuildProjectionDaemonAsync(new DatabaseId(database.ServerName, database.DatabaseName));
        try
        {
            await daemon.StartAgentAsync(shard, Cancellation);

            await InspectAsync(host, first);
            await waitUntilAsync(async () => await parkedOnAsync(host) == 1, "the first wing was parked");
            await waitForLogAsync(log, aParkOf(first), "the park was logged through the host's logging");

            await InspectAsync(host, second);
            await waitUntilAsync(() => Task.FromResult(daemon.StatusFor(shard.Identity) == AgentStatus.Paused),
                "the shard paused past the cap");
            await waitForLogAsync(log, x => x.Exception is ParkedLimitReachedException,
                "the ParkedLimitReachedException was logged through the host's logging");
        }
        finally
        {
            TransientBatchFaults.Forget(first);
            TransientBatchFaults.Forget(second);
            await daemon.StopAllAsync();
            daemon.Dispose();
        }
    }

    #endregion
}
