using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

/// <summary>
///     marten#6420: the limit on how many new projection versions build at the same time on one database server, which the
///     nodes of a cluster divide between them.
/// </summary>
public class ProjectionBuildSlotsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly Uri FirstDatabase = new("postgresql://server/one");
    private static readonly Uri SecondDatabase = new("postgresql://server/two");
    private static readonly Uri OtherServer = new("postgresql://other/one");

    private readonly InMemorySlots _storage = new();
    private static CancellationToken token => TestContext.Current.CancellationToken;

    private ProjectionBuildGovernor node(int limit, IProjectionBuildSlotStorage? storage, ILogger? logger = null) =>
        new(new DaemonSettings { MaxConcurrentBuildsPerDatabaseServer = limit }, () => storage, TimeProvider.System,
            logger ?? NullLogger.Instance)
        {
            WaitingInterval = TimeSpan.FromMilliseconds(20), RenewalInterval = TimeSpan.FromMilliseconds(50)
        };

    [Fact]
    public void two_database_servers_on_one_host_each_have_their_own_limit()
    {
        // The uri of a database has no port
        var databases = new[] { "server:5432", "server:5433" }.Select(key =>
        {
            var database = Substitute.For<IEventDatabase>();
            database.DatabaseUri.Returns(FirstDatabase);
            database.ServerKey.Returns(key);
            return database;
        }).ToArray();

        var governor = node(1, null);
        governor.ForDatabase(databases[0]).GateFor(true).TryEnter().ShouldBeTrue();
        governor.ForDatabase(databases[1]).GateFor(true).TryEnter().ShouldBeTrue();
    }

    [Fact]
    public async Task the_databases_of_one_server_share_its_limit()
    {
        var governor = node(1, null);
        var first = governor.ForDatabase(() => FirstDatabase.Authority).GateFor(true);
        var second = governor.ForDatabase(() => SecondDatabase.Authority).GateFor(true);
        var elsewhere = governor.ForDatabase(() => OtherServer.Authority).GateFor(true);

        first.TryEnter().ShouldBeTrue();
        second.TryEnter().ShouldBeFalse();
        elsewhere.TryEnter().ShouldBeTrue();

        var waiting = second.WaitAsync(token);
        first.Release();
        await waiting.WaitAsync(Timeout, token);
    }

    [Fact]
    public async Task nodes_together_never_build_more_than_the_limit_and_all_get_a_turn()
    {
        const int limit = 4;
        var building = 0;
        var most = 0;

        async Task buildAsync(IProjectionBuildGate gate)
        {
            await gate.WaitAsync(token);
            var now = Interlocked.Increment(ref building);
            InterlockedMax(ref most, now);
            await Task.Delay(Random.Shared.Next(1, 15), token);
            Interlocked.Decrement(ref building);
            gate.Release();
        }

        var builds = Enumerable.Range(0, 3)
            .Select(_ => node(limit, _storage).ForDatabase(() => FirstDatabase.Authority))
            .SelectMany(slots => Enumerable.Range(0, 40).Select(_ => buildAsync(slots.GateFor(true))))
            .ToArray();

        await Task.WhenAll(builds).WaitAsync(TimeSpan.FromSeconds(30), token);

        most.ShouldBe(limit);

        // And whoever is done keeps nothing
        await waitFor(() => _storage.Claims.All(x => x.Wanted == 0), "the claims to end");
    }

    [Fact]
    public async Task a_node_that_joins_gets_its_share_of_a_build_that_goes_on()
    {
        var first = node(4, _storage).ForDatabase(() => FirstDatabase.Authority);
        var running = Enumerable.Range(0, 6).Select(_ => first.GateFor(true)).ToArray();
        var admitted = running.Select(x => x.WaitAsync(token)).ToArray();
        await waitFor(() => admitted.Count(x => x.IsCompletedSuccessfully) == 4, "the first node to use every slot");

        var second = node(4, _storage).ForDatabase(() => FirstDatabase.Authority);
        var joining = Enumerable.Range(0, 6).Select(_ => second.GateFor(true).WaitAsync(token)).ToArray();

        // The shards of the first node ask between two pages whether they can go on
        var gaveUp = 0;
        await waitFor(() =>
        {
            for (var i = 0; i < running.Length; i++)
            {
                if (admitted[i].IsCompletedSuccessfully && gaveUp < 6 && running[i].ReleaseWhenOverLimit())
                {
                    gaveUp++;
                    admitted[i] = running[i].WaitAsync(token);
                }
            }

            return joining.Count(x => x.IsCompletedSuccessfully) == 2;
        }, "the second node to get half of the slots");

        gaveUp.ShouldBe(2);
        await Task.Delay(200, token);
        joining.Count(x => x.IsCompletedSuccessfully).ShouldBe(2);
        admitted.Count(x => x.IsCompletedSuccessfully).ShouldBe(2);
    }

    [Fact]
    public async Task limits_can_be_set_for_the_whole_store_while_it_runs()
    {
        // The application itself sets no limit
        var slots = node(0, _storage).ForDatabase(() => FirstDatabase.Authority);
        await _storage.SetLimitsAsync(new ProjectionBuildLimits(null, 1), token);

        var builds = Enumerable.Range(0, 4).Select(_ => slots.GateFor(true).WaitAsync(token)).ToArray();
        await waitFor(() => builds.Any(x => x.IsCompletedSuccessfully), "the first build");
        await Task.Delay(200, token);
        builds.Count(x => x.IsCompletedSuccessfully).ShouldBe(1);

        await _storage.SetLimitsAsync(new ProjectionBuildLimits(3, 0), token);
        await waitFor(() => builds.Count(x => x.IsCompletedSuccessfully) == 4, "no limit on the server any more");

        // What waits from now on has the limit per database to deal with
        slots.Throttle.Limit.ShouldBe(3);
        slots.GateFor(true).TryEnter().ShouldBeFalse();
    }

    [Fact]
    public void nothing_is_stored_for_an_application_that_keeps_no_prior_version_and_sets_no_limit()
    {
        var gate = node(0, _storage).ForDatabase(() => FirstDatabase.Authority).GateFor(besidePriorVersion: false);

        gate.TryEnter().ShouldBeTrue();
        gate.ReleaseWhenOverLimit().ShouldBeFalse();
        gate.Release();
        _storage.Claims.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_build_waits_as_long_as_the_slots_can_not_be_asked_for()
    {
        _storage.Fails = true;
        var build = node(2, _storage).ForDatabase(() => FirstDatabase.Authority).GateFor(true).WaitAsync(token);
        await Task.Delay(200, token);
        build.IsCompleted.ShouldBeFalse();

        _storage.Fails = false;
        await build.WaitAsync(Timeout, token);
    }

    [Fact]
    public async Task a_shard_that_stops_waiting_leaves_its_turn_to_the_next()
    {
        var throttle = new AdjustableThrottle(1);
        throttle.TryEnter().ShouldBeTrue();

        using var stopping = new CancellationTokenSource();
        var stopped = throttle.WaitAsync(stopping.Token);
        var next = throttle.WaitAsync(token);
        await stopping.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => stopped);

        throttle.Release();
        await next.WaitAsync(Timeout, token);
        throttle.InUse.ShouldBe(1);
        throttle.Waiting.ShouldBe(0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(8)]
    public void the_nodes_divide_every_slot_and_never_more_whatever_order_they_ask_in(int limit)
    {
        var random = new Random(limit);
        for (var round = 0; round < 200; round++)
        {
            var nodes = Enumerable.Range(0, random.Next(1, 7))
                .Select(_ => new ProjectionBuildClaim("server", Guid.NewGuid(), 0, 0)).ToArray();

            for (var step = 0; step < 60; step++)
            {
                // The last steps nothing changes any more
                var i = step < 30 ? random.Next(nodes.Length) : step % nodes.Length;
                var wanted = step < 30 ? random.Next(0, 12) : nodes[i].Wanted;
                var running = Math.Min(nodes[i].Running, wanted);
                var claim = nodes[i] with { Running = running, Wanted = wanted };
                var slots = ProjectionBuildGrant.SlotsFor(limit, claim, nodes.Where((_, n) => n != i).ToArray())!.Value;
                nodes[i] = claim with { Granted = slots, Running = slots };

                nodes.Sum(x => x.Running).ShouldBeLessThanOrEqualTo(limit);
            }

            nodes.Sum(x => x.Running).ShouldBe(Math.Min(limit, nodes.Sum(x => x.Wanted)));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task storage_that_is_gone_is_only_worth_a_warning_when_something_waits_for_it(bool waits)
    {
        var logger = Substitute.For<ILogger>();
        var slots = node(1, _storage, logger).ForDatabase(() => FirstDatabase.Authority);
        var building = slots.GateFor(true);
        await building.WaitAsync(token).WaitAsync(Timeout, token);

        // A node that stops gives its slots back when its database connections are closed already
        _storage.Fails = true;
        if (waits) _ = slots.GateFor(true).WaitAsync(token);
        building.Release();

        await waitFor(() => _storage.Failures > 0, "the claim to fail");
        await Task.Delay(100, token);
        logger.ReceivedCalls().Any(x => x.GetMethodInfo().Name == nameof(ILogger.Log)).ShouldBe(waits);
        if (!waits) _storage.Failures.ShouldBe(1);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) &&
               Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    private static async Task waitFor(Func<bool> condition, string description)
    {
        using var cancellation = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            if (cancellation.IsCancellationRequested) throw new TimeoutException($"Timed out waiting for {description}");
            await Task.Delay(10, CancellationToken.None);
        }
    }

    private sealed class InMemorySlots : IProjectionBuildSlotStorage
    {
        private readonly Dictionary<Guid, ProjectionBuildClaim> _claims = new();
        private ProjectionBuildLimits _limits = new(null, null);

        public volatile bool Fails;
        public volatile int Failures;

        public ProjectionBuildClaim[] Claims
        {
            get { lock (_claims) return _claims.Values.ToArray(); }
        }

        public Task<ProjectionBuildGrant> ClaimAsync(ProjectionBuildClaim claim, int? defaultLimit, TimeSpan lease,
            CancellationToken token)
        {
            if (Fails)
            {
                Failures++;
                throw new InvalidOperationException("The database is not there");
            }

            lock (_claims)
            {
                var slots = ProjectionBuildGrant.SlotsFor(_limits.PerDatabaseServer ?? defaultLimit, claim,
                    _claims.Values.Where(x => x.Owner != claim.Owner && x.Server == claim.Server).ToArray());
                _claims[claim.Owner] = claim with { Granted = slots ?? 0 };
                return Task.FromResult(new ProjectionBuildGrant(slots, _limits));
            }
        }

        public Task<ProjectionBuildLimits> FetchLimitsAsync(CancellationToken token) => Task.FromResult(_limits);

        public Task SetLimitsAsync(ProjectionBuildLimits limits, CancellationToken token)
        {
            lock (_claims) _limits = limits;
            return Task.CompletedTask;
        }
    }
}
