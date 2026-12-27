using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections;

/// <summary>
/// marten#6420: one registration runs a projection's current version and the prior version it keeps.
/// </summary>
public class KeepPriorVersionTests
{
    private readonly FakeGraph _graph = new();

    private static CountingProjection projection(uint version, uint? priorVersion = null)
    {
        var projection = new CountingProjection { Version = version };
        if (priorVersion.HasValue) projection.KeepPriorVersion(priorVersion.Value);
        return projection;
    }

    private string messageFor(CountingProjection projection, ProjectionLifecycle lifecycle = ProjectionLifecycle.Async)
    {
        _graph.Add(projection, lifecycle);
        return Should.Throw<InvalidProjectionException>(() => _graph.AssertValidity("options")).Message;
    }

    [Fact]
    public void both_versions_run_and_know_each_other()
    {
        _graph.Add(projection(3, 2), ProjectionLifecycle.Async);
        _graph.AssertValidity("options");

        _graph.AllShards().Select(x => (x.Name.Identity, x.PriorVersion, x.NextVersion)).ShouldBe(
            [("Counting:V3:All", 2u, null), ("Counting:V2:All", null, 3u)], ignoreOrder: true);
    }

    [Fact]
    public void only_the_new_version_waits_for_a_release()
    {
        var waiting = projection(3, 2);
        waiting.Options.StartWhenReleased();
        _graph.Add(waiting, ProjectionLifecycle.Async);
        _graph.AssertValidity("options");

        _graph.AllShards().Select(x => (x.Name.Version, x.WaitsForRelease)).ShouldBe([(3u, true), (2u, false)],
            ignoreOrder: true);
    }

    [Fact]
    public void the_two_versions_are_known_as_a_pair()
    {
        _graph.Add(projection(3, 2), ProjectionLifecycle.Async);
        _graph.AssertValidity("options");

        var pair = ShardVersionPair.FindAll(_graph.AllShards(), null).ShouldHaveSingleItem();
        pair.Current.Identity.ShouldBe("Counting:V3:All");
        pair.Prior.Identity.ShouldBe("Counting:V2:All");
    }

    [Fact]
    public void readers_wait_for_the_prior_version()
    {
        _graph.Add(projection(2, 1), ProjectionLifecycle.Async);
        _graph.AssertValidity("options");

        _graph.AsyncShardsPublishingType(typeof(Counting)).Select(x => x.Identity).ShouldBe(["Counting:All"]);
    }

    [Fact]
    public void nothing_changes_without_a_prior_version()
    {
        _graph.Add(projection(2), ProjectionLifecycle.Async);
        _graph.AssertValidity("options");

        var shard = _graph.AllShards().ShouldHaveSingleItem();
        shard.Name.Identity.ShouldBe("Counting:V2:All");
        shard.PriorVersion.ShouldBeNull();
        shard.NextVersion.ShouldBeNull();
        _graph.AsyncShardsPublishingType(typeof(Counting)).ShouldBe([shard.Name]);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(2, 3)]
    [InlineData(2, 0)]
    public void the_prior_version_has_to_be_a_lower_version(uint version, uint priorVersion)
    {
        messageFor(projection(version, priorVersion))
            .ShouldContain($"Projection 'Counting' is version {version} and keeps prior version {priorVersion}");
    }

    [Theory]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Live)]
    public void only_for_asynchronous_projections(ProjectionLifecycle lifecycle)
    {
        messageFor(projection(2, 1), lifecycle).ShouldContain($"its lifecycle is {lifecycle}");
    }

    [Fact]
    public void not_for_a_member_of_a_composite()
    {
        var composite = new CompositeProjection<FakeOperations, FakeSession>("Everything");
        composite.StageFor(1).Add(projection(2, 1));
        _graph.All.Add(composite);

        Should.Throw<InvalidProjectionException>(() => _graph.AssertValidity("options"))
            .Message.ShouldContain("member of the composite projection 'Everything'");
    }

    [Fact]
    public void only_for_an_event_store_that_keeps_the_versions_apart()
    {
        _graph.KeepsVersionsApart = false;

        messageFor(projection(2, 1)).ShouldContain("this event store does not keep the documents of two versions");
    }

    public record Counting(Guid Id, int Count);

    private sealed class CountingProjection : SingleStreamProjection<Counting, Guid>
    {
        public CountingProjection() => ((ProjectionBase)this).Name = "Counting";

        public override Counting? Evolve(Counting? snapshot, Guid id, IEvent e) => new(id, (snapshot?.Count ?? 0) + 1);
    }

    private sealed class FakeGraph : ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession>
    {
        public FakeGraph() : base(Substitute.For<IEventRegistry>(), "tests")
        {
        }

        public bool KeepsVersionsApart { get; set; } = true;

        protected override bool CanKeepPriorVersions => KeepsVersionsApart;

        protected override bool CanStoreRollouts => true;

        protected override void onAddProjection(object projection)
        {
            // Nothing
        }
    }
}
