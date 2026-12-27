using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

/// <summary>
/// jasperfx#1532: the parked-identities health check lifted out of Marten, Polecat and Fisher, over hand-set parked
/// rows and progression. The same behaviour against a real store and daemon is in
/// <c>ProjectionLagHealthCheckCompliance</c>.
/// </summary>
public class ParkedIdentityHealthCheckTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Database
    {
        private readonly List<ParkedIdentity> _parked = new();
        private readonly List<ShardState> _progress = new();

        public Database(string identifier = "main")
        {
            Instance = Substitute.For<IEventDatabase>();
            Instance.Identifier.Returns(identifier);
            Instance.AllProjectionProgress(Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<ShardState>>(_progress.ToList()));
            Instance.FetchParkedCountsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<ParkedShardCount>>(_parked
                    .GroupBy(x => (x.ProjectionName, x.ProjectionVersion, x.ShardKey, x.TenantId))
                    .Select(x => new ParkedShardCount(x.Key.ProjectionName, x.Key.ProjectionVersion, x.Key.ShardKey,
                        x.Key.TenantId, x.Count()))
                    .ToList()));
            Instance.FetchParkedIdentitiesAsync(Arg.Any<ParkedIdentityQuery>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var query = call.Arg<ParkedIdentityQuery>();
                    return Task.FromResult<IReadOnlyList<ParkedIdentity>>(_parked
                        .Where(x => query.ProjectionName == null || x.ProjectionName == query.ProjectionName)
                        .Take(query.Limit).ToList());
                });
        }

        public IEventDatabase Instance { get; }

        public Database Park(string projection, string id, string? naturalKey = null, string tenant = "*DEFAULT*")
        {
            _parked.Add(new ParkedIdentity
            {
                ProjectionName = projection,
                ShardKey = ShardName.All,
                TenantId = tenant,
                Identity = id,
                IdentityText = id,
                IdentityType = "string",
                NaturalKey = naturalKey
            });
            return this;
        }

        public Database Progress(string shard, ShardFailureCategory? category = null)
        {
            _progress.Add(new ShardState(shard, 10) { Failure = category == null ? null : failure(category.Value) });
            return this;
        }
    }

    private static ShardFailure failure(ShardFailureCategory category) => new()
    {
        Category = category,
        ExceptionType = "X",
        RootExceptionType = "X",
        Message = "boom",
        Detail = "boom",
        OccurredAt = DateTimeOffset.UtcNow
    };

    private static ParkedIdentityHealthCheck checkFor(params Database[] databases)
        => new(_ => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>(databases.Select(x => x.Instance).ToList()));

    private static Task<HealthCheckResult> probe(IHealthCheck check)
        => check.CheckHealthAsync(new HealthCheckContext(), Token);

    [Fact]
    public async Task healthy_with_nothing_parked()
    {
        var result = await probe(checkFor(new Database().Progress("Trip:All")));

        result.Status.ShouldBe(HealthStatus.Healthy);
        result.Description.ShouldBe(ParkedIdentityHealthCheck.NothingParked);
    }

    [Fact]
    public async Task degraded_while_an_identity_is_parked_naming_it_with_its_natural_key()
    {
        var result = await probe(checkFor(new Database()
            .Park("Order", "a", "ORD-1")
            .Park("Order", "b")
            .Park("Badge", "c")));

        result.Status.ShouldBe(HealthStatus.Degraded);
        result.Description.ShouldBe(
            "3 projection identities are parked: Order (tenant *DEFAULT*): 2, Badge (tenant *DEFAULT*): 1. " +
            "Parked identities: Badge: c; Order: a (ORD-1), b");
        result.Data["Order"].ShouldBe(new[] { "a (ORD-1)", "b" });
        result.Data["Badge"].ShouldBe(new[] { "c" });
    }

    [Fact]
    public async Task one_parked_identity_is_singular()
    {
        var result = await probe(checkFor(new Database().Park("Order", "a")));
        result.Description.ShouldNotBeNull().ShouldStartWith("1 projection identity is parked: ");
    }

    [Fact]
    public async Task lists_at_most_ten_identities_of_a_projection_across_databases()
    {
        var first = new Database("one");
        var second = new Database("two");
        for (var i = 0; i < 7; i++) first.Park("Order", $"one-{i}");
        for (var i = 0; i < 6; i++) second.Park("Order", $"two-{i}");

        var result = await probe(checkFor(first, second));

        result.Status.ShouldBe(HealthStatus.Degraded);
        result.Description.ShouldNotBeNull().ShouldStartWith("13 projection identities are parked: ");
        result.Description.ShouldEndWith(" and 3 more");
        var listed = result.Data["Order"].ShouldBeOfType<string[]>();
        listed.Length.ShouldBe(ParkedIdentityHealthCheck.IdentitiesListedPerProjection);
        listed.Count(x => x.StartsWith("one-")).ShouldBe(7);
    }

    [Fact]
    public async Task unhealthy_when_the_progression_says_a_shard_is_paused_at_the_cap()
    {
        var result = await probe(checkFor(new Database()
            .Park("Order", "a")
            .Progress("Order:All", ShardFailureCategory.ParkedLimitReached)
            .Progress("Badge:All", ShardFailureCategory.ApplyEvent)));

        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldBe(
            "Paused at the parking cap: Order:All. Fix the projection, replay or discard what's parked, then restart the shard.");
        result.Exception.ShouldBeNull();
    }

    [Fact]
    public async Task unhealthy_when_a_running_daemon_has_a_shard_paused_at_the_cap_reported_once()
    {
        var agent = Substitute.For<ISubscriptionAgent>();
        agent.Name.Returns(ShardName.Compose("Order"));
        agent.Failure.Returns(failure(ShardFailureCategory.ParkedLimitReached));
        var daemon = Substitute.For<IProjectionDaemon>();
        daemon.CurrentAgents().Returns([agent]);

        var database = new Database().Progress("Order:All", ShardFailureCategory.ParkedLimitReached);
        var check = new ParkedIdentityHealthCheck(
            _ => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([database.Instance]),
            _ => ValueTask.FromResult<IReadOnlyList<IProjectionDaemon>>([daemon]));

        var result = await probe(check);
        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldNotBeNull().ShouldStartWith("Paused at the parking cap: Order:All. ");
    }

    [Fact]
    public async Task a_failure_is_unhealthy_with_the_exception()
    {
        var database = new Database();
        database.Instance.FetchParkedCountsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<ParkedShardCount>>>(_ => throw new InvalidOperationException("down"));

        var result = await probe(checkFor(database));
        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldBe("Unhealthy: down");
        result.Exception.ShouldBeOfType<InvalidOperationException>();
    }

    [Fact]
    public void describe_puts_the_natural_key_beside_the_id()
    {
        var parked = new ParkedIdentity
        {
            ProjectionName = "Order", ShardKey = ShardName.All, TenantId = "t", Identity = "a", IdentityText = "a",
            IdentityType = "string", NaturalKey = "ORD-1"
        };

        ParkedIdentityHealthCheck.Describe(parked).ShouldBe("a (ORD-1)");
        ParkedIdentityHealthCheck.Describe(parked with { NaturalKey = null }).ShouldBe("a");
    }

    [Fact]
    public void names_follow_the_stores_convention()
    {
        ParkedIdentityHealthCheck.DefaultName.ShouldBe("ParkedIdentitiesHealthCheck");
        ParkedIdentityHealthCheck.NameFor(typeof(IServiceProvider)).ShouldBe("ParkedIdentitiesHealthCheck:IServiceProvider");
    }

    [Fact]
    public async Task a_registration_builds_the_check_over_the_store_in_the_container()
    {
        var database = new Database().Park("Order", "a");
        var services = new ServiceCollection().AddSingleton(database).BuildServiceProvider();

        var registration = ParkedIdentityHealthCheck.CreateRegistration<Database>("Parked:Test",
            (store, _) => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([store.Instance]), null, ["Parked"]);

        registration.Name.ShouldBe("Parked:Test");
        registration.Tags.ShouldContain("Parked");
        (await probe(registration.Factory(services))).Status.ShouldBe(HealthStatus.Degraded);
    }
}
