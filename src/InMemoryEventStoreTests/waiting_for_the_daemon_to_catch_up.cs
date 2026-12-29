using JasperFx;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.Projections;
using NSubstitute;
using Shouldly;

namespace InMemoryEventStoreTests;

/// <summary>
/// The suites' own <c>WaitForTheDaemonToCatchUpAsync</c> over a store with a sequence per tenant, which the in-memory
/// store hasn't got: the store and the daemon are substitutes here. It used to hold every shard against the highest
/// sequence of the database, which a tenant with fewer events than another never reaches (marten#6518).
/// </summary>
public class waiting_for_the_daemon_to_catch_up
    : EventStoreComplianceSuite<waiting_for_the_daemon_to_catch_up.TwoTenantFixture, IInMemoryDocumentSession,
        IInMemoryQuerySession>
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    public class TwoTenantFixture : InMemoryComplianceFixture
    {
        public IEventDatabase Database { get; } = Substitute.For<IEventDatabase>();
        private readonly IEventStore _store = Substitute.For<IEventStore>();

        public TwoTenantFixture()
        {
            _store.AllDatabases().Returns(new ValueTask<IReadOnlyList<IEventDatabase>>([Database]));
            Database.FetchHighestEventSequenceNumber(Arg.Any<CancellationToken>()).Returns(3L);
        }

        public override IEventStore EventStore => _store;

        public override Task WaitForNonStaleProjectionDataAsync(TimeSpan timeout) => Task.CompletedTask;
    }

    protected override Action<ComplianceStoreConfig> Configuration { get; } = _ => { };

    private ISubscriptionAgent anAgent(string tenantId, long stored, Func<long> position)
    {
        var name = new ShardName("Trip").ForTenant(tenantId);
        theFixture.Database.ProjectionProgressFor(name, Arg.Any<CancellationToken>()).Returns(stored);

        var agent = Substitute.For<ISubscriptionAgent>();
        agent.Name.Returns(name);
        agent.Status.Returns(AgentStatus.Running);
        agent.Position.Returns(_ => position());
        return agent;
    }

    private static IProjectionDaemon aDaemonWith(params ISubscriptionAgent[] agents)
    {
        var daemon = Substitute.For<IProjectionDaemon>();
        daemon.CurrentAgents().Returns(agents);
        return daemon;
    }

    [Fact]
    public async Task every_tenants_shard_is_held_against_its_own_sequence()
    {
        // The third is a tenant another suite registered and never appended to
        var daemon = aDaemonWith(anAgent("t1", 3, () => 3), anAgent("t2", 2, () => 2), anAgent("t3", 0, () => 0));

        await WaitForTheDaemonToCatchUpAsync(daemon, Timeout);
    }

    // What the wait is for (jasperfx#1499): the store has the batch, and the shard has not published it yet
    [Fact]
    public async Task a_shard_behind_its_own_stored_progress_is_waited_for()
    {
        var asked = 0;
        var daemon = aDaemonWith(anAgent("t1", 3, () => 3), anAgent("t2", 2, () => ++asked < 4 ? 1 : 2));

        await WaitForTheDaemonToCatchUpAsync(daemon, TimeSpan.FromSeconds(30));
        asked.ShouldBeGreaterThanOrEqualTo(4);

        var stuck = aDaemonWith(anAgent("t2", 2, () => 1));
        (await Should.ThrowAsync<TimeoutException>(() => WaitForTheDaemonToCatchUpAsync(stuck, Timeout)))
            .Message.ShouldContain("Trip:All:t2 at 1 of 2");
    }
}
