using System.Diagnostics.Metrics;
using System.Reflection;
using EventTests.Projections;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Daemon.HighWater;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Timer = System.Timers.Timer;

namespace EventTests.Daemon;

// wolverine#3280: under node-distributed daemons (Wolverine-managed event-subscription distribution
// against a store that partitions events per tenant), a single tenant-bearing shard identity like
// "Trip:All:t1" is requested individually via StartAgentAsync(string, ...). AllShards() only carries the
// store-global identities, so the daemon must resolve the BASE shard, prime that tenant's high-water
// ceiling in the TenantedHighWaterCoordinator BEFORE starting, and then fan out a tenant-scoped agent —
// otherwise a SubscribeFromPresent subscription resolves "present" against high-water 0 and rewinds its
// progression row to the beginning, replaying the tenant's entire history. These tests pin the behavior
// of that per-tenant branch in isolation with a substituted store/database and a stub detector.
public class PerTenantStartAgentAsyncTests
{
    private static AsyncShard<FakeOperations, FakeSession> shardFor(ShardName name, AsyncOptions? options = null)
    {
        // The factory's BuildExecution auto-returns a substituted ISubscriptionExecution whose
        // TryBuildReplayExecutor is false, so a started agent runs the plain continuous path.
        var factory = Substitute.For<ISubscriptionFactory<FakeOperations, FakeSession>>();

        return new AsyncShard<FakeOperations, FakeSession>(options ?? new AsyncOptions(), ShardRole.Projection,
            name, factory, new EventFilterable());
    }

    [Fact]
    public async Task starts_a_per_tenant_agent_for_a_tenant_bearing_identity()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);

        await using var harness = new DaemonHarness(detector, shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);

        var agent = harness.Daemon.CurrentAgents().ShouldHaveSingleItem();
        agent.Name.Identity.ShouldBe("Trip:All:t1");
        agent.Name.TenantId.ShouldBe("t1");
        agent.Status.ShouldBe(AgentStatus.Running);
    }

    [Fact]
    public async Task primes_the_tenant_ceiling_before_determining_the_starting_position()
    {
        // THE wolverine#3280 / SubscribeFromPresent regression pin. The FromPresent strategy resolves
        // "present" to the high-water mark it is handed. The store-global mark in this harness is pinned
        // at 0, so the ONLY way the rewind floor can be 42 is if the tenant's ceiling was polled and
        // primed in the coordinator BEFORE tryStartAgentAsync determined the starting position. Starting
        // first and polling after would compute "present" as sequence 0 and rewind the progression row
        // to the beginning, replaying the tenant's entire history.
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);

        var shard = shardFor(new ShardName("Sub"), new AsyncOptions().SubscribeFromPresent());
        await using var harness = new DaemonHarness(detector, shard);

        await harness.Daemon.StartAgentAsync("Sub:All:t1", CancellationToken.None);

        // FromPresent says ShouldUpdateProgressFirst, so the progress row is rewound to the PRIMED
        // per-tenant ceiling of 42...
        await harness.Store.Received(1).RewindSubscriptionProgressAsync(
            Arg.Any<IEventDatabase>(), "Sub:All:t1", Arg.Any<CancellationToken>(), 42L);

        // ... and never to the un-primed store-global mark of 0.
        await harness.Store.DidNotReceive().RewindSubscriptionProgressAsync(
            Arg.Any<IEventDatabase>(), "Sub:All:t1", Arg.Any<CancellationToken>(), 0L);
    }

    [Fact]
    public async Task tenant_agent_with_no_polled_ceiling_seeds_from_its_own_committed_position()
    {
        // Field failure, 2026-08-26, on a 2,100-tenant sharded Marten deployment under Wolverine-managed
        // distribution: during a rollout's agent-start storm the vectorized poll had not produced a
        // reading for this tenant yet, so tryStartAgentAsync seeded the agent through the `?? 0L`
        // fallback while the shard's own progression row stood at 973,739. Apply's Start branch then
        // threw "The last committed number (973739) cannot be higher than the high water mark (0)",
        // which pauses the shard -- and nothing restarts a Paused agent under a node-distributed daemon,
        // so that tenant's projection stayed dead for hours with perfectly intact data on both sides
        // (973,739 events, max seq_id 973739, and the tenant's own persisted high-water row at 973739,
        // written 207ms after the failing Start).
        var detector = new StubPartitionedDetector(); // deliberately no mark for t1 -> CeilingFor is null

        await using var harness = new DaemonHarness(detector, shardFor(new ShardName("Trip")));
        harness.Database.ProjectionProgressFor(Arg.Any<ShardName>(), Arg.Any<CancellationToken>())
            .Returns(973739L);

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);

        var agent = await startedAgentAsync(harness);

        agent.Failure.ShouldBeNull();
        agent.Status.ShouldBe(AgentStatus.Running);

        // Seeded at the position it is resuming from, never below it. Nothing is replayed or skipped:
        // loading starts above LastCommitted, so an agent whose mark equals its position simply waits
        // for the coordinator to route the tenant's real mark.
        agent.HighWaterMark.ShouldBe(973739);
        agent.LastCommitted.ShouldBe(973739);
    }

    [Fact]
    public async Task tenant_agent_with_a_polled_ceiling_behind_its_progression_still_starts()
    {
        // Same failure, second flavour, 13 minutes earlier on another shard of the same deployment: the
        // tenant's ceiling WAS polled (2,008,443) but sat 1,762 events below the shard's committed
        // progression (2,010,205), because a tenant's high-water holds at a sequence gap that an earlier
        // process had already been walked past. A committed position above a *seeded snapshot* of the
        // mark is not evidence of corruption and must not be fatal.
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 2008443);

        await using var harness = new DaemonHarness(detector, shardFor(new ShardName("Trip")));
        harness.Database.ProjectionProgressFor(Arg.Any<ShardName>(), Arg.Any<CancellationToken>())
            .Returns(2010205L);

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);

        var agent = await startedAgentAsync(harness);

        agent.Failure.ShouldBeNull();
        agent.Status.ShouldBe(AgentStatus.Running);
        agent.HighWaterMark.ShouldBe(2010205);
        agent.LastCommitted.ShouldBe(2010205);
    }

    [Fact]
    public async Task a_start_arriving_mid_priming_waits_for_the_mark_instead_of_seeding_from_zero()
    {
        // jasperfx#709. HighWaterAgent.IsRunning used to flip on the FIRST line of StartAsync, before the
        // Detect() it is meant to gate, so a second concurrent StartAgentAsync saw "running", skipped the
        // priming, and read Tracker.HighWaterMark while it was still 0.
        //
        // Asserted through a SubscribeFromPresent shard rather than through the seeded HighWaterMark,
        // and that choice is load-bearing. For a plain catch-up shard a wrong seed SELF-HEALS: the
        // daemon's IObserver<ShardState>.OnNext forwards the store-global mark to every registered agent
        // as soon as priming publishes it, so the agent is corrected moments later and the seed leaves no
        // trace. FromPresent is where the damage sticks -- it resolves "present" to whatever mark it is
        // handed and REWINDS the progression row to it, a database write that no later mark undoes.
        var detector = new GatedGlobalDetector();

        var blocker = shardFor(new ShardName("Trip"));
        var fromPresent = shardFor(new ShardName("Sub"), new AsyncOptions().SubscribeFromPresent());

        await using var harness = new DaemonHarness(detector, blocker, fromPresent);

        // First start enters Detect and blocks there, holding the priming window open.
        var first = harness.Daemon.StartAgentAsync("Trip:All", CancellationToken.None);
        (await detector.EnteredDetectAsync()).ShouldBeTrue();

        // Second start arrives mid-priming -- the exact window the bug lived in.
        var second = harness.Daemon.StartAgentAsync("Sub:All", CancellationToken.None);

        detector.Release(1000);
        await first;
        await second;

        // Primed once for both starters. 25-way parallel agent starts must not mean 25 concurrent
        // max(seq_id) scans either.
        detector.DetectCount.ShouldBe(1);

        // "Present" is the primed mark...
        await harness.Store.Received(1).RewindSubscriptionProgressAsync(
            Arg.Any<IEventDatabase>(), "Sub:All", Arg.Any<CancellationToken>(), 1000L);

        // ...and never sequence 0, which would replay the whole history.
        await harness.Store.DidNotReceive().RewindSubscriptionProgressAsync(
            Arg.Any<IEventDatabase>(), "Sub:All", Arg.Any<CancellationToken>(), 0L);
    }

    [Fact]
    public async Task a_tenant_stops_being_polled_once_its_last_agent_stops()
    {
        // The release half of the in-flight start pin: a tenant held in the polled set for the duration
        // of its start has to be let go again, or the coordinator keeps polling — and persisting
        // high-water rows for — a tenant this node runs nothing for.
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);
        detector.SetTenantMark("t2", 42);

        await using var harness = new DaemonHarness(detector,
            settings => settings.SlowPollingTime = 50.Milliseconds(),
            shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);
        await harness.Daemon.StartAgentAsync("Trip:All:t2", CancellationToken.None);

        await harness.Daemon.StopAgentAsync("Trip:All:t1");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (detector.LastPoll.Contains("t1") && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        detector.LastPoll.ShouldBe(["t2"]);
    }

    [Fact]
    public async Task a_re_added_tenant_is_not_seeded_from_the_mark_its_removed_incarnation_reached()
    {
        // Marten's RemoveTenantFromShardAsync drops a tenant's events and its per-tenant sequence, and the
        // coordinator's reconciliation reaps the tenant's agent. A later AddTenantToShardAsync gives the tenant
        // a fresh sequence that starts again at 1, and the coordinator starts a new agent for it, possibly
        // before its first append commits. That agent was seeded with the mark the removed incarnation had
        // reached, so it consumed (0, 2] as an empty range and never projected the new events numbered 1 and
        // 2 (Marten's dynamic_tenant_lifecycle_on_shard_during_daemon: "EventCount should be 3 but was 1").
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 2);

        await using var harness = new DaemonHarness(detector,
            settings => settings.SlowPollingTime = 50.Milliseconds(),
            shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);
        (await startedAgentAsync(harness)).HighWaterMark.ShouldBe(2);

        // Removed: the store drops the tenant's events, and the tenant's agent is reaped.
        detector.SetTenantMark("t1", 0);
        await harness.Daemon.StopAgentAsync("Trip:All:t1");

        // Re-added: the new agent starts before any of the tenant's new events commit...
        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);

        // ...and then the first one commits.
        detector.SetTenantMark("t1", 1);

        (await startedAgentAsync(harness)).HighWaterMark.ShouldBe(1);
    }

    [Fact]
    public async Task start_all_seeds_every_tenants_agents_from_its_primed_ceiling()
    {
        // StartAllAsync primes every registered tenant's ceiling in one poll, then starts the agents one at a
        // time. Each start reconciles the polled set with the agents already registered, so a tenant whose
        // agents have not started yet drops out of the set, and it rejoins when its first agent starts: here
        // t2 has left and rejoined by the time Sub's t2 agent is seeded. The primed reading has to survive
        // that, because a FromPresent subscription rewinds its progression row to the ceiling it is handed,
        // and with no ceiling that is sequence 0, a replay of the tenant's whole history.
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);
        detector.SetTenantMark("t2", 7);

        await using var harness = new DaemonHarness(detector, ["t1", "t2"], null,
            shardFor(new ShardName("Trip")),
            shardFor(new ShardName("Sub"), new AsyncOptions().SubscribeFromPresent()));

        await harness.Daemon.StartAllAsync();

        await harness.Store.Received(1).RewindSubscriptionProgressAsync(
            Arg.Any<IEventDatabase>(), "Sub:All:t1", Arg.Any<CancellationToken>(), 42L);
        await harness.Store.Received(1).RewindSubscriptionProgressAsync(
            Arg.Any<IEventDatabase>(), "Sub:All:t2", Arg.Any<CancellationToken>(), 7L);
    }

    // The Start command is applied on the agent's own command loop, so both the seeding and any failure
    // land just after StartAgentAsync returns. Wait for whichever arrives first rather than sleeping.
    private static async Task<SubscriptionAgent> startedAgentAsync(DaemonHarness harness)
    {
        var agent = harness.Daemon.CurrentAgents().ShouldHaveSingleItem().ShouldBeOfType<SubscriptionAgent>();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (agent.Failure == null && agent.HighWaterMark == 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        return agent;
    }

    [Fact]
    public async Task throws_for_a_tenant_identity_when_the_store_has_no_tenant_partitioning()
    {
        // Without per-tenant high-water tracking a tenant agent would seed from the store-global mark
        // and double-process events already covered by the store-global agent — fail loudly instead.
        await using var harness = new DaemonHarness(new GlobalOnlyStubDetector(), shardFor(new ShardName("Trip")));

        var ex = await Should.ThrowAsync<ArgumentOutOfRangeException>(
            () => harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None));

        ex.Message.ShouldContain("does not use per-tenant event partitioning");

        harness.Daemon.CurrentAgents().ShouldBeEmpty();
    }

    [Fact]
    public async Task throws_for_an_unknown_base_shard()
    {
        // Tenant-bearing identity on a partitioned store, but no registered shard matches the base
        // identity "Nope:All" — the error lists the valid registered options.
        await using var harness = new DaemonHarness(new StubPartitionedDetector(), shardFor(new ShardName("Trip")));

        var ex = await Should.ThrowAsync<ArgumentOutOfRangeException>(
            () => harness.Daemon.StartAgentAsync("Nope:All:t1", CancellationToken.None));

        ex.Message.ShouldContain("Unknown shard name 'Nope:All:t1'");
        ex.Message.ShouldContain("Trip:All");

        harness.Daemon.CurrentAgents().ShouldBeEmpty();
    }

    [Fact]
    public async Task an_exactly_registered_identity_wins_over_tenant_parsing()
    {
        // A registered store-global shard whose identity happens to carry enough segments to parse as
        // tenant-bearing must be started as-is, never hijacked by the per-tenant branch.
        var registered = new ShardName("Fancy:Weird"); // Identity "Fancy:Weird:All"

        // Sanity check the trap actually exists: this identity genuinely parses as tenant-bearing,
        // with the trailing "All" segment landing in the tenant slot.
        ShardName.TryParse(registered.Identity, out var parsed).ShouldBeTrue();
        parsed!.TenantId.ShouldBe("All");

        var detector = new StubPartitionedDetector();
        await using var harness = new DaemonHarness(detector, shardFor(registered));

        await harness.Daemon.StartAgentAsync("Fancy:Weird:All", CancellationToken.None);

        var agent = harness.Daemon.CurrentAgents().ShouldHaveSingleItem();
        agent.Name.Identity.ShouldBe("Fancy:Weird:All");
        agent.Name.TenantId.ShouldBeNull();
        agent.Status.ShouldBe(AgentStatus.Running);

        // The pseudo-tenant "All" was never activated in the coordinator's polled set.
        detector.PolledTenants().ShouldNotContain("All");
    }

    [Fact]
    public async Task resolves_versioned_tenant_identities()
    {
        // Versioned grammar: base shard "Trip:V2:All" + tenant slot -> "Trip:V2:All:t1".
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 7);

        await using var harness =
            new DaemonHarness(detector, shardFor(ShardName.Compose("Trip", "All", null, 2)));

        await harness.Daemon.StartAgentAsync("Trip:V2:All:t1", CancellationToken.None);

        var agent = harness.Daemon.CurrentAgents().ShouldHaveSingleItem();
        agent.Name.Identity.ShouldBe("Trip:V2:All:t1");
        agent.Name.TenantId.ShouldBe("t1");
        agent.Name.Version.ShouldBe(2u);
        agent.Status.ShouldBe(AgentStatus.Running);
    }

    [Fact]
    public async Task lagging_tenant_is_repolled_on_the_slow_polling_cadence_without_a_global_mark_change()
    {
        // jasperfx#492: OnNext(HighWaterMark) only fires when the STORE-GLOBAL mark changes. In this
        // harness the store-global detector reading is pinned at 0 forever, so after the initial
        // start-up publication no global tick will ever occur — exactly the quiet system where only a
        // lagging tenant appends. Before the fix the per-tenant poll ran once at agent start and then
        // never again; the daemon's SlowPollingTime timer must keep driving it.
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);

        await using var harness = new DaemonHarness(detector,
            settings => settings.SlowPollingTime = TimeSpan.FromMilliseconds(50),
            shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);

        var pollsAtStart = detector.TenantPollCount;

        // The tenant appends below the (frozen) global max — its mark advances, the global one doesn't
        detector.SetTenantMark("t1", 77);

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (detector.TenantPollCount < pollsAtStart + 3 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        detector.TenantPollCount.ShouldBeGreaterThanOrEqualTo(pollsAtStart + 3);
    }

    [Fact]
    public async Task agents_share_the_daemon_load_throttle_by_default()
    {
        // jasperfx#494: every agent loader the daemon builds is wrapped in the shared
        // ThrottledEventLoader so concurrent LoadAsync executions per database stay bounded.
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);
        detector.SetTenantMark("t2", 42);

        await using var harness = new DaemonHarness(detector, shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);
        await harness.Daemon.StartAgentAsync("Trip:All:t2", CancellationToken.None);

        var loaders = harness.Daemon.CurrentAgents()
            .Cast<SubscriptionAgent>()
            .Select(x => x.Loader)
            .ToArray();

        loaders.ShouldAllBe(x => x is ThrottledEventLoader);
    }

    [Fact]
    public async Task started_tenant_agents_of_a_projection_share_its_batch_queue_when_opted_in()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);
        detector.SetTenantMark("t2", 42);

        await using var harness = new DaemonHarness(detector,
            settings => settings.SerializeTenantProjectionBatches = true,
            shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);
        await harness.Daemon.StartAgentAsync("Trip:All:t2", CancellationToken.None);

        var agents = harness.Daemon.CurrentAgents();
        var queue = agents.First().TenantBatchQueue.ShouldNotBeNull();
        agents.ShouldAllBe(x => ReferenceEquals(x.TenantBatchQueue, queue));
    }

    [Fact]
    public async Task started_tenant_agents_share_the_store_load_budget_when_one_is_set()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);
        detector.SetTenantMark("t2", 42);

        await using var harness = new DaemonHarness(detector,
            settings => settings.TenantLoadBudget = 5000,
            shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);
        await harness.Daemon.StartAgentAsync("Trip:All:t2", CancellationToken.None);

        var agents = harness.Daemon.CurrentAgents();
        var governor = agents.First().TenantLoadGovernor.ShouldNotBeNull();
        governor.Budget.ShouldBe(5000);
        governor.MemoryLoadThreshold.ShouldBe(0.9);
        agents.ShouldAllBe(x => ReferenceEquals(x.TenantLoadGovernor, governor));
    }

    [Fact]
    public async Task started_tenant_agents_have_no_load_budget_by_default()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);

        await using var harness = new DaemonHarness(detector, shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);

        harness.Daemon.CurrentAgents().ShouldAllBe(x => x.TenantLoadGovernor == null);
    }

    [Fact]
    public async Task started_tenant_agents_have_no_batch_queue_by_default()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);

        await using var harness = new DaemonHarness(detector, shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);

        harness.Daemon.CurrentAgents().ShouldAllBe(x => x.TenantBatchQueue == null);
    }

    [Fact]
    public async Task started_agents_surface_the_daemon_batch_write_governor()
    {
        // Epic #486 WS3: the governor flows daemon (IDaemonRuntime) -> agent -> execution via
        // EventRange.Agent. The agent only learns its runtime at StartAsync, so assert on a
        // STARTED agent.
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);
        detector.SetTenantMark("t2", 42);

        await using var harness = new DaemonHarness(detector, shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);
        await harness.Daemon.StartAgentAsync("Trip:All:t2", CancellationToken.None);

        var agents = harness.Daemon.CurrentAgents();
        agents.ShouldAllBe(x => ReferenceEquals(x.BatchWriteThrottle, harness.Daemon.BatchWriteThrottle));
        harness.Daemon.BatchWriteThrottle.ShouldNotBeNull();
        harness.Daemon.BatchWriteThrottle!.CurrentCount.ShouldBe(4);
    }

    [Fact]
    public async Task batch_write_governor_is_disabled_by_a_nonpositive_setting()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);

        await using var harness = new DaemonHarness(detector,
            settings => settings.MaxConcurrentBatchWritesPerDatabase = 0,
            shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);

        harness.Daemon.BatchWriteThrottle.ShouldBeNull();
        harness.Daemon.CurrentAgents().ShouldAllBe(x => x.BatchWriteThrottle == null);
    }

    [Fact]
    public async Task load_throttle_is_disabled_by_a_nonpositive_setting()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);

        await using var harness = new DaemonHarness(detector,
            settings => settings.MaxConcurrentEventLoadsPerDatabase = 0,
            shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);

        var agent = harness.Daemon.CurrentAgents().Cast<SubscriptionAgent>().ShouldHaveSingleItem();
        agent.Loader.ShouldNotBeOfType<ThrottledEventLoader>();
    }

    [Fact]
    public async Task batch_write_governor_can_be_resized_at_runtime()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);

        await using var harness = new DaemonHarness(detector,
            settings => settings.MaxConcurrentBatchWritesPerDatabase = 4,
            shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);
        harness.Daemon.BatchWriteThrottle!.CurrentCount.ShouldBe(4);

        harness.Daemon.MaxConcurrentBatchWritesPerDatabase = 2;

        harness.Daemon.BatchWriteThrottle!.CurrentCount.ShouldBe(2);

        // The agents read this through a live pass-through rather than capturing it, so an ALREADY
        // running agent picks the new gate up - that is the half of the pacing story that has to work
        // without restarting anything.
        harness.Daemon.CurrentAgents()
            .ShouldAllBe(x => ReferenceEquals(x.BatchWriteThrottle, harness.Daemon.BatchWriteThrottle));
    }

    [Fact]
    public async Task batch_write_governor_can_be_disabled_at_runtime()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);

        await using var harness = new DaemonHarness(detector,
            settings => settings.MaxConcurrentBatchWritesPerDatabase = 4,
            shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);

        harness.Daemon.MaxConcurrentBatchWritesPerDatabase = 0;

        harness.Daemon.BatchWriteThrottle.ShouldBeNull();
        harness.Daemon.CurrentAgents().ShouldAllBe(x => x.BatchWriteThrottle == null);
    }

    [Fact]
    public async Task resizing_the_load_governor_applies_to_agents_built_afterwards()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);
        detector.SetTenantMark("t2", 42);

        await using var harness = new DaemonHarness(detector,
            settings => settings.MaxConcurrentEventLoadsPerDatabase = 0,
            shardFor(new ShardName("Trip")));

        // Started while the governor was off, so this one's loader is unthrottled for its lifetime -
        // the throttle is captured into the loader when the agent is built, not read per load.
        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);

        harness.Daemon.MaxConcurrentEventLoadsPerDatabase = 3;

        await harness.Daemon.StartAgentAsync("Trip:All:t2", CancellationToken.None);

        var agents = harness.Daemon.CurrentAgents().Cast<SubscriptionAgent>()
            .ToDictionary(x => x.Name.Identity);

        agents["Trip:All:t1"].Loader.ShouldNotBeOfType<ThrottledEventLoader>();
        agents["Trip:All:t2"].Loader.ShouldBeOfType<ThrottledEventLoader>();
    }

    // The timer is deliberately private; there is no observable seam for "is it still waking up?"
    // short of reaching for it, and the behavior below is worth pinning.
    private static Timer TenantTimerOf(
        JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>> daemon)
    {
        var field = daemon.GetType()
            .GetField("_tenantHighWaterTimer", BindingFlags.Instance | BindingFlags.NonPublic);
        return (Timer)field!.GetValue(daemon)!;
    }

    [Fact]
    public async Task tenant_high_water_timer_idles_when_the_daemon_has_no_agents()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);

        await using var harness = new DaemonHarness(detector, shardFor(new ShardName("Trip")));
        var timer = TenantTimerOf(harness.Daemon);

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);
        timer.Enabled.ShouldBeTrue();

        await harness.Daemon.StopAllAsync();

        // Used to run from construction until Dispose(), so a stopped daemon - or one whose database
        // moved to another node - kept waking every SlowPollingTime forever to do nothing.
        timer.Enabled.ShouldBeFalse();

        // ...and comes back with the workload
        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);
        timer.Enabled.ShouldBeTrue();
    }

    [Fact]
    public async Task tenant_high_water_timer_re_paces_when_slow_polling_time_changes()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);

        await using var harness = new DaemonHarness(detector,
            settings => settings.SlowPollingTime = 100.Milliseconds(),
            shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);

        var timer = TenantTimerOf(harness.Daemon);
        timer.Interval.ShouldBe(100);

        // The interval used to be captured at construction, so this timer kept the original cadence for
        // the daemon's whole life no matter what SlowPollingTime was re-paced to.
        harness.Projections.SlowPollingTime = 400.Milliseconds();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (Math.Abs(timer.Interval - 400) > 1 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        timer.Interval.ShouldBe(400);
    }

    [Fact]
    public async Task second_start_of_the_same_tenant_identity_is_idempotent()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);

        await using var harness = new DaemonHarness(detector, shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);
        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);

        // Still exactly one running agent for the identity; the duplicate was quietly disposed.
        var agent = harness.Daemon.CurrentAgents().ShouldHaveSingleItem();
        agent.Name.Identity.ShouldBe("Trip:All:t1");
        agent.Status.ShouldBe(AgentStatus.Running);
    }

    [Fact]
    public async Task rewind_leaves_the_restarted_agent_registered_and_running()
    {
        // wolverine#3520: RewindSubscriptionAsync stops the running continuous agents, rewinds progress,
        // then rebuilds and StartAsync-es fresh continuous agents. Before the fix those fresh agents were
        // never registered in the daemon's running set, so CurrentAgents() (and StartAgentAsync(ShardName)
        // via the same _agents lookup) still saw only the pre-rewind agent that stopRunningAgents() had
        // just HardStopped — the shard was effectively orphaned under Wolverine-managed distribution, and
        // a subsequent restart would spin up a DUPLICATE agent on the same progression row.
        await using var harness = new DaemonHarness(new GlobalOnlyStubDetector(), shardFor(new ShardName("Trip")));

        await harness.Daemon.StartAgentAsync("Trip:All", CancellationToken.None);
        var original = harness.Daemon.CurrentAgents().ShouldHaveSingleItem();
        original.Status.ShouldBe(AgentStatus.Running);

        await harness.Daemon.RewindSubscriptionAsync("Trip", CancellationToken.None, 0);

        // Exactly one agent registered for the shard — the freshly restarted one, running — not the
        // HardStopped pre-rewind instance, and never two agents on the same identity.
        var restarted = harness.Daemon.CurrentAgents().ShouldHaveSingleItem();
        restarted.Name.Identity.ShouldBe("Trip:All");
        restarted.Status.ShouldBe(AgentStatus.Running);
        ReferenceEquals(restarted, original).ShouldBeFalse();
    }

    // marten#6420: a version registered with StartWhenReleased() is held for every tenant until it is released
    private static (DaemonHarness Harness, RolloutDatabase Database) heldHarness()
    {
        var detector = new StubPartitionedDetector();
        detector.SetTenantMark("t1", 42);
        detector.SetTenantMark("t2", 42);

        var harness = new DaemonHarness(detector, ["t1", "t2"], null,
            shardFor(new ShardName("Trip"), new AsyncOptions().StartWhenReleased()), shardFor(new ShardName("Other")));
        var database = new RolloutDatabase("db1", harness.Database);

        harness.Store.AllDatabases()
            .Returns(ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([harness.Database]));
        var rollouts = ProjectionRollouts.For(harness.Store, new RolloutStorage(), new NulloLogger());
        harness.Store.ProjectionRollouts.Returns(rollouts);

        return (harness, database);
    }

    [Theory]
    [InlineData("Trip:All:t1")]
    [InlineData("Trip:All")]
    [InlineData("Trip")]
    public async Task a_held_version_is_not_started_however_it_is_named(string name)
    {
        var (harness, _) = heldHarness();
        await using var _ = harness;

        var failure = await Should.ThrowAsync<ShardStartException>(() =>
            harness.Daemon.StartAgentAsync(name, CancellationToken.None));

        failure.Reason.ShouldBe(ShardStartFailureReason.Held);
        failure.IsTransient.ShouldBeFalse();
        failure.Message.ShouldContain("projections release Trip --version 1");
        harness.Daemon.CurrentAgents().ShouldBeEmpty();
    }

    [Fact]
    public async Task start_all_starts_everything_except_the_held_version_and_all_of_it_after_the_release()
    {
        var (harness, _) = heldHarness();
        await using var _ = harness;

        await harness.Daemon.StartAllAsync();
        harness.Daemon.CurrentAgents().Select(x => x.Name.Identity).Order()
            .ShouldBe(["Other:All:t1", "Other:All:t2"]);

        (await harness.Store.ProjectionRollouts!.ReleaseAsync("Trip")).ShouldBeTrue();

        await harness.Daemon.StartAgentAsync("Trip:All:t1", CancellationToken.None);
        await harness.Daemon.StartAgentAsync("Trip:All:t2", CancellationToken.None);
        harness.Daemon.CurrentAgents().Count.ShouldBe(4);
    }

    [Fact]
    public async Task a_held_version_cannot_be_rewound_for_every_tenant_or_for_one()
    {
        var (harness, _) = heldHarness();
        await using var _ = harness;

        (await Should.ThrowAsync<ShardStartException>(() =>
                harness.Daemon.RewindSubscriptionAsync("Trip", CancellationToken.None)))
            .Reason.ShouldBe(ShardStartFailureReason.Held);
        (await Should.ThrowAsync<ShardStartException>(() =>
                harness.Daemon.RewindSubscriptionAsync("Trip", "t1", CancellationToken.None)))
            .Reason.ShouldBe(ShardStartFailureReason.Held);
    }

    [Fact]
    public async Task a_store_without_rollouts_never_starts_a_version_that_waits_and_says_why()
    {
        var detector = new StubPartitionedDetector();
        await using var harness = new DaemonHarness(detector,
            shardFor(new ShardName("Trip"), new AsyncOptions().StartWhenReleased()));

        (await Should.ThrowAsync<ShardStartException>(() =>
                harness.Daemon.StartAgentAsync("Trip:All", CancellationToken.None)))
            .Message.ShouldContain("does not support");
    }

    // Real daemon + real SubscriptionAgents over a substituted store/database. The store-global
    // high-water detector reading is pinned at mark 0, so any nonzero seed/floor a test observes can
    // only have come from the per-tenant coordinator.
    private sealed class DaemonHarness : IAsyncDisposable
    {
        public DaemonHarness(IHighWaterDetector detector, params AsyncShard<FakeOperations, FakeSession>[] shards)
            : this(detector, null, shards)
        {
        }

        public DaemonHarness(IHighWaterDetector detector, Action<DaemonSettings>? configureSettings,
            params AsyncShard<FakeOperations, FakeSession>[] shards)
            : this(detector, null, configureSettings, shards)
        {
        }

        // registeredTenants: the database doubles as the store's tenant registry (ICrossTenantRebuildSource,
        // as Marten's does), which is what StartAllAsync fans each shard out over.
        public DaemonHarness(IHighWaterDetector detector, IReadOnlyList<string>? registeredTenants,
            Action<DaemonSettings>? configureSettings, params AsyncShard<FakeOperations, FakeSession>[] shards)
        {
            Store = Substitute.For<IEventStore<FakeOperations, FakeSession>>();
            Store.Meter.Returns(new Meter("tests"));
            Store.TimeProvider.Returns(TimeProvider.System);
            // Keep StartHighWaterDetectionAsync away from EnsureStorageExistsAsync
            Store.AutoCreateSchemaObjects.Returns(AutoCreate.None);
            Store.ContinuousErrors.Returns(new ErrorHandlingOptions());
            Store.RebuildErrors.Returns(new ErrorHandlingOptions());
            Store.AllShards().Returns(shards);

            // The loader hands back an empty, already-caught-up page so a started agent stays healthy
            // (Status == Running) without any real event storage behind it.
            var loader = Substitute.For<IEventLoader>();
            loader.LoadAsync(Arg.Any<EventRequest>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var request = callInfo.Arg<EventRequest>();
                    var page = new EventPage(request.Floor);
                    page.CalculateCeiling(request.BatchSize, request.HighWater);
                    return Task.FromResult(page);
                });

            Store.BuildEventLoader(Arg.Any<IEventDatabase>(), Arg.Any<ILogger>(), Arg.Any<EventFilterable>(),
                Arg.Any<AsyncOptions>()).Returns(loader);
            Store.BuildEventLoader(Arg.Any<IEventDatabase>(), Arg.Any<ILogger>(), Arg.Any<EventFilterable>(),
                Arg.Any<AsyncOptions>(), Arg.Any<ShardName>()).Returns(loader);

            if (registeredTenants == null)
            {
                Database = Substitute.For<IEventDatabase>();
            }
            else
            {
                Database = Substitute.For<IEventDatabase, ICrossTenantRebuildSource>();
                ((ICrossTenantRebuildSource)Database)
                    .FindRebuildTenantsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(registeredTenants));
            }

            Database.Identifier.Returns("db1");
            Database.DatabaseUri.Returns(new Uri("fake://db1"));
            Database.Tracker.Returns(new ShardStateTracker(new NulloLogger()));

            Projections = new FakeProjectionGraph();
            configureSettings?.Invoke(Projections);

            Daemon = new JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>>(
                Store, Database, new NulloLogger(), detector, Projections);
        }

        public IEventStore<FakeOperations, FakeSession> Store { get; }
        public IEventDatabase Database { get; }
        public ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession> Projections { get; }
        public JasperFxAsyncDaemon<FakeOperations, FakeSession, IJasperFxProjection<FakeOperations>> Daemon { get; }

        public async ValueTask DisposeAsync()
        {
            await Daemon.StopAllAsync();
            Daemon.Dispose();
        }
    }

    // Minimal concrete ProjectionGraph — the daemon only consumes it as DaemonSettings on these code
    // paths (shard resolution goes through the substituted store's AllShards()).
    private sealed class FakeProjectionGraph :
        ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession>
    {
        public FakeProjectionGraph() : base(Substitute.For<IEventRegistry>(), "tests")
        {
        }

        protected override void onAddProjection(object projection)
        {
            // Nothing
        }
    }

    // A detector for a store WITH per-tenant event partitioning. The store-global Detect() stays pinned
    // at mark 0; per-tenant marks are whatever the test seeded via SetTenantMark.
    private sealed class StubPartitionedDetector : IHighWaterDetector
    {
        private readonly Dictionary<string, long> _marks = new();
        private readonly List<string[]> _tenantPolls = new();

        public Uri DatabaseUri { get; } = new("fake://db1");

        public bool SupportsTenantPartitioning => true;

        public void SetTenantMark(string tenantId, long mark)
        {
            _marks[tenantId] = mark;
        }

        // Every tenant id the vectorized poll was ever asked about
        public IReadOnlyList<string> PolledTenants()
        {
            lock (_tenantPolls)
            {
                return _tenantPolls.SelectMany(x => x).Distinct().ToList();
            }
        }

        // The tenant ids the most recent vectorized poll was asked about
        public string[] LastPoll
        {
            get
            {
                lock (_tenantPolls)
                {
                    return _tenantPolls.Count == 0 ? [] : _tenantPolls[^1];
                }
            }
        }

        // How many times the vectorized per-tenant poll has run
        public int TenantPollCount
        {
            get
            {
                lock (_tenantPolls)
                {
                    return _tenantPolls.Count;
                }
            }
        }

        public Task<HighWaterStatistics> Detect(CancellationToken token)
            => Task.FromResult(new HighWaterStatistics());

        public Task<HighWaterStatistics> DetectInSafeZone(CancellationToken token) => Detect(token);

        public Task<HighWaterVector> DetectForTenantsAsync(IReadOnlyCollection<string> tenantIds,
            CancellationToken token)
        {
            lock (_tenantPolls)
            {
                _tenantPolls.Add(tenantIds.ToArray());
            }

            var statistics = tenantIds.Select(tenantId =>
            {
                var mark = _marks.GetValueOrDefault(tenantId);
                return new HighWaterStatistics
                {
                    TenantId = tenantId, CurrentMark = mark, LastMark = mark, HighestSequence = mark
                };
            }).ToArray();

            return Task.FromResult(new HighWaterVector(statistics));
        }

        public Task<HighWaterVector> DetectInSafeZoneForTenantsAsync(IReadOnlyCollection<string> tenantIds,
            CancellationToken token)
            => DetectForTenantsAsync(tenantIds, token);
    }

    // jasperfx#709: a detector whose store-global Detect() blocks until released, so a test can hold a
    // start inside the priming window and send a second one in behind it. SupportsTenantPartitioning is
    // true only to keep HighWaterAgent's recurring poll loop from running — DetectCount then counts
    // primings and nothing else.
    private sealed class GatedGlobalDetector : IHighWaterDetector
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<long> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _detectCount;

        public Uri DatabaseUri { get; } = new("fake://db1");

        public bool SupportsTenantPartitioning => true;

        public int DetectCount => Volatile.Read(ref _detectCount);

        public async Task<bool> EnteredDetectAsync()
        {
            var winner = await Task.WhenAny(_entered.Task, Task.Delay(10.Seconds()));
            return winner == _entered.Task;
        }

        public void Release(long mark) => _release.TrySetResult(mark);

        public async Task<HighWaterStatistics> Detect(CancellationToken token)
        {
            Interlocked.Increment(ref _detectCount);
            _entered.TrySetResult();

            var mark = await _release.Task.ConfigureAwait(false);

            return new HighWaterStatistics { CurrentMark = mark, LastMark = mark, HighestSequence = mark };
        }

        public Task<HighWaterStatistics> DetectInSafeZone(CancellationToken token) => Detect(token);

        public Task<HighWaterVector> DetectForTenantsAsync(IReadOnlyCollection<string> tenantIds,
            CancellationToken token)
            => Task.FromResult(new HighWaterVector([]));

        public Task<HighWaterVector> DetectInSafeZoneForTenantsAsync(IReadOnlyCollection<string> tenantIds,
            CancellationToken token)
            => DetectForTenantsAsync(tenantIds, token);
    }

    // A detector for a store WITHOUT per-tenant event partitioning — SupportsTenantPartitioning stays on
    // its interface default of false, so the daemon never builds a TenantedHighWaterCoordinator.
    private sealed class GlobalOnlyStubDetector : IHighWaterDetector
    {
        public Uri DatabaseUri { get; } = new("fake://db1");

        public Task<HighWaterStatistics> Detect(CancellationToken token)
            => Task.FromResult(new HighWaterStatistics());

        public Task<HighWaterStatistics> DetectInSafeZone(CancellationToken token) => Detect(token);
    }
}
