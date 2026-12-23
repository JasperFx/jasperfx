using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections.Composite;

/// <summary>
/// marten#6420: a composite projection that runs its prior version next to the version the code is moving to
/// </summary>
public class CompositeKeepPriorVersionTests
{
    private readonly FakeGraph theGraph = new();
    private readonly CompositeProjection<FakeOperations, FakeSession> theComposite = new("Claims") { Version = 3 };

    public CompositeKeepPriorVersionTests() => theGraph.All.Add(theComposite);

    private void add(int stage, params IProjectionSource<FakeOperations, FakeSession>[] members)
    {
        foreach (var member in members)
        {
            member.OverwriteVersion(3);
            theComposite.StageFor(stage).Add(member);
        }
    }

    private void theMembers() => add(1, new AProjection(), new BProjection());

    private string theProblem()
        => Should.Throw<InvalidProjectionException>(() => theGraph.AssertValidity("options")).Message;

    private Dictionary<string, string[]> theProgressionRows()
    {
        theGraph.AssertValidity("options");
        return theGraph.AllShards().ToDictionary(x => x.Name.Identity,
            x => ((CompositeProjection<FakeOperations, FakeSession>)x.Factory).ConstituentShardNames(x.Name)
                .Select(name => $"{name.StageNumber} {shortened(name)}").ToArray());
    }

    // The name of an aggregate projection is the name of its document
    private static string shortened(ShardName name) => name.Identity.Replace("CompositeKeepPriorVersionTests.", "");

    [Fact]
    public void every_member_runs_in_both_versions()
    {
        // The order in which this is configured makes no difference
        theComposite.KeepPriorVersion(2);
        theMembers();
        add(2, new CProjection());

        var rows = theProgressionRows();
        rows["Claims:V3:All"].ShouldBe(["1 A:V3:All", "1 B:V3:All", "2 C:V3:All"]);
        rows["Claims:V2:All"].ShouldBe(["1 A:V2:All", "1 B:V2:All", "2 C:V2:All"]);

        theGraph.AllShards().Where(x => x.PriorVersion == 2).Select(x => x.Name.Identity).ShouldBe(["Claims:V3:All"]);
        theGraph.AllShards().Where(x => x.NextVersion == 3).Select(x => x.Name.Identity).ShouldBe(["Claims:V2:All"]);
    }

    [Fact]
    public void the_first_version_is_a_prior_version_too()
    {
        theComposite.KeepPriorVersion(1);
        theMembers();

        theProgressionRows()["Claims:All"].ShouldBe(["1 A:All", "1 B:All"]);
    }

    [Fact]
    public void the_names_for_a_tenant()
    {
        theComposite.KeepPriorVersion(2);
        theMembers();
        theGraph.AssertValidity("options");

        theComposite.ConstituentShardNames(ShardName.Compose("Claims", tenantId: "blue", version: 2))
            .Select(shortened).ShouldBe(["A:V2:All:blue", "B:V2:All:blue"]);
    }

    [Fact]
    public void replace_a_member()
    {
        theMembers();
        theComposite.KeepPriorVersion(2, prior => prior.Replace<BProjection, OldBProjection>());

        // The old projection has the progression of the member it was
        theProgressionRows()["Claims:V2:All"].ShouldBe(["1 A:V2:All", "1 B:V2:All"]);
        theComposite.PriorProjections()[1].ShouldBeOfType<OldBProjection>();
        theComposite.AllProjections()[1].ShouldBeOfType<BProjection>();
    }

    [Fact]
    public void replace_a_member_that_had_another_document()
    {
        theMembers();
        theComposite.KeepPriorVersion(2, prior => prior.Replace<BProjection, FormerBProjection>());

        theProgressionRows()["Claims:V2:All"].ShouldBe(["1 A:V2:All", "1 B:V2:All"]);

        // Each document is in one version only, and they are about the same thing
        theGraph.FindKeptDocument(typeof(FormerB))!.Current.ShouldBeNull();
        theGraph.FindKeptDocument(typeof(FormerB))!.Replacement.ShouldBeOfType<BProjection>();
        theGraph.FindKeptDocument(typeof(B))!.Prior.ShouldBeNull();
        theGraph.FindKeptDocument(typeof(B))!.Replacement.ShouldBeOfType<FormerBProjection>();
    }

    [Fact]
    public void a_replacement_that_had_another_name()
    {
        theMembers();
        theComposite.KeepPriorVersion(2, prior => prior.Replace<BProjection>(new OldBProjection { Name = "Former" }));

        theProgressionRows()["Claims:V2:All"].ShouldBe(["1 A:V2:All", "1 Former:V2:All"]);
    }

    [Fact]
    public void a_member_is_also_known_by_its_document_or_its_name()
    {
        theMembers();
        theComposite.KeepPriorVersion(2, prior =>
        {
            prior.Without<A>();
            prior.Replace("compositekeeppriorversiontests.b", new OldBProjection());
        });

        theProgressionRows()["Claims:V2:All"].ShouldBe(["1 B:V2:All"]);
    }

    [Fact]
    public void a_new_member_and_one_that_is_gone()
    {
        theMembers();
        theComposite.KeepPriorVersion(2, prior =>
        {
            prior.Without<AProjection>();
            prior.Add<CProjection>(4);
        });

        var rows = theProgressionRows();
        rows["Claims:V3:All"].ShouldBe(["1 A:V3:All", "1 B:V3:All"]);
        rows["Claims:V2:All"].ShouldBe(["1 B:V2:All", "4 C:V2:All"]);
    }

    [Fact]
    public void who_builds_a_document()
    {
        theMembers();
        theComposite.KeepPriorVersion(2, prior =>
        {
            prior.Without<AProjection>();
            prior.Add<CProjection>();
        });
        theGraph.AssertValidity("options");

        var isNew = theGraph.FindKeptDocument(typeof(A))!;
        isNew.Current.ShouldBeOfType<AProjection>();
        isNew.Prior.ShouldBeNull();
        (isNew.Version, isNew.PriorVersion).ShouldBe((3u, 2u));

        var both = theGraph.FindKeptDocument(typeof(B))!;
        both.Current.ShouldBeSameAs(both.Prior);

        var isGone = theGraph.FindKeptDocument(typeof(C))!;
        isGone.Current.ShouldBeNull();
        isGone.Prior.ShouldBeOfType<CProjection>();

        theGraph.FindKeptDocument(typeof(string)).ShouldBeNull();
        theGraph.AllPublishedTypes().ShouldBe([typeof(A), typeof(B), typeof(C)], ignoreOrder: true);
        theGraph.TryFindAggregate(typeof(C), out _).ShouldBeTrue();
    }

    [Fact]
    public void readers_wait_for_the_version_that_has_their_document()
    {
        theMembers();
        theComposite.KeepPriorVersion(2, prior =>
        {
            prior.Without<AProjection>();
            prior.Add<CProjection>();
        });
        theGraph.AssertValidity("options");

        // Only the new version has this one
        theGraph.AsyncShardsPublishingType(typeof(A)).Single().Identity.ShouldBe("Claims:V3:All");
        theGraph.AsyncShardsPublishingType(typeof(B)).Single().Identity.ShouldBe("Claims:V2:All");
        theGraph.AsyncShardsPublishingType(typeof(C)).Single().Identity.ShouldBe("Claims:V2:All");
    }

    [Fact]
    public void events_are_applied_by_the_projection_of_the_version_that_is_read()
    {
        theMembers();
        theComposite.KeepPriorVersion(2, prior => prior.Replace<BProjection, OldBProjection>());
        theGraph.AssertValidity("options");

        theGraph.AggregatorFor<B>().ShouldBeOfType<OldBProjection>();
        theGraph.NewVersionAggregatorFor<B>().ShouldBeOfType<BProjection>();
        theGraph.NewVersionAggregatorFor<A>().ShouldBeSameAs(theGraph.AggregatorFor<A>());
    }

    [Fact]
    public void a_member_that_can_be_created_again_is_not_shared_between_the_versions()
    {
        AProjection another() => new() { Name = "ignored" };
        var member = new AProjection { Name = "Mine" };
        member.OverwriteVersion(3);
        theComposite.StageFor(1).Add(member, another);
        theComposite.KeepPriorVersion(2);

        theProgressionRows()["Claims:V2:All"].ShouldBe(["1 Mine:V2:All"]);

        var prior = theComposite.PriorProjections().Single();
        prior.ShouldNotBeSameAs(member);
        prior.Version.ShouldBe(2u);
        member.Version.ShouldBe(3u);

        // and it is the same one every time
        theComposite.PriorProjections().Single().ShouldBeSameAs(prior);
    }

    [Fact]
    public void the_prior_version_reads_the_same_events()
    {
        theMembers();
        theComposite.KeepPriorVersion(2);
        theComposite.IncludeType<string>();
        theComposite.StreamType = typeof(B);
        theComposite.IncludeArchivedEvents = true;
        theComposite.Options.BatchSize = 77;
        theGraph.AssertValidity("options");

        var shard = theGraph.AllShards().Single(x => x.Name.Version == 2);
        shard.Filters.IncludedEventTypes.ShouldBe([typeof(string)]);
        shard.Filters.StreamType.ShouldBe(typeof(B));
        shard.Filters.IncludeArchivedEvents.ShouldBeTrue();
        shard.Options.ShouldBeSameAs(theComposite.Options);
    }

    [Fact]
    public void nothing_changes_without_a_prior_version()
    {
        theMembers();

        theProgressionRows().Keys.ShouldBe(["Claims:V3:All"]);
        theGraph.AllShards().Single().PriorVersion.ShouldBeNull();
        theComposite.PriorProjections().ShouldBeEmpty();
        theGraph.FindKeptDocument(typeof(A)).ShouldBeNull();
    }

    [Fact]
    public void members_the_prior_version_gave_up_on()
    {
        theMembers();
        theComposite.KeepPriorVersion(2, prior =>
        {
            prior.Without("CompositeKeepPriorVersionTests.B");
            prior.Without("LongGone");
        });

        theProgressionRows()["Claims:V2:All"].ShouldBe(["1 A:V2:All"]);
        theComposite.AbandonedPriorMembers.ShouldBe(["LongGone"]);
    }

    [Fact]
    public void something_that_is_not_a_member()
    {
        theMembers();
        theComposite.KeepPriorVersion(2, prior =>
        {
            prior.Without<CProjection>();
            prior.Replace<C, CProjection>();
        });

        var problem = theProblem();
        problem.ShouldContain("Without() names EventTests.Projections.Composite.CompositeKeepPriorVersionTests.CProjection, which is not a member");
        problem.ShouldContain("Replace() names EventTests.Projections.Composite.CompositeKeepPriorVersionTests.C, which is not a member");
        problem.ShouldContain("The members are 'CompositeKeepPriorVersionTests.A', 'CompositeKeepPriorVersionTests.B'");
    }

    [Fact]
    public void two_instructions_for_one_member()
    {
        theMembers();
        theComposite.KeepPriorVersion(2, prior =>
        {
            prior.Without<BProjection>();
            prior.Replace<BProjection, OldBProjection>();
        });

        theProblem().ShouldContain("told more than once what to do with member 'CompositeKeepPriorVersionTests.B'");
    }

    [Fact]
    public void a_type_that_more_than_one_member_has()
    {
        add(1, new AProjection { Name = "First" }, new AProjection { Name = "Second" });
        theComposite.KeepPriorVersion(2, prior => prior.Without<AProjection>());

        theProblem().ShouldContain("more than one member is that: 'First', 'Second'. Use the name of the member instead");
    }

    [Fact]
    public void a_member_with_a_version_of_its_own()
    {
        theMembers();
        theComposite.StageFor(1).Add(new CProjection { Version = 7 });
        theComposite.KeepPriorVersion(2);

        theProblem().ShouldContain("its member 'CompositeKeepPriorVersionTests.C' is version 7 and the composite is version 3");
    }

    [Fact]
    public void two_members_with_one_name()
    {
        theMembers();
        theComposite.KeepPriorVersion(2, prior => prior.Add(new CProjection { Name = "CompositeKeepPriorVersionTests.A" }));

        theProblem().ShouldContain("more than one member of that version is named 'CompositeKeepPriorVersionTests.A'");
    }

    [Fact]
    public void a_composite_in_a_composite()
    {
        var nested = new CompositeProjection<FakeOperations, FakeSession>("Nested");
        nested.StageFor(1).Add(new AProjection());
        add(1, nested);
        theComposite.KeepPriorVersion(2);

        theProblem().ShouldContain("its member 'Nested' is a composite projection too");
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(0)]
    public void the_prior_version_has_to_be_a_lower_version(uint prior)
    {
        theMembers();
        theComposite.KeepPriorVersion(prior);

        theProblem().ShouldContain($"Projection 'Claims' is version 3 and keeps prior version {prior}");
    }

    public record A(Guid Id);

    public record B(Guid Id);

    public record C(Guid Id);

    private sealed class AProjection : SingleStreamProjection<A, Guid>
    {
        public override A? Evolve(A? snapshot, Guid id, IEvent e) => new(id);
    }

    private sealed class BProjection : SingleStreamProjection<B, Guid>
    {
        public override B? Evolve(B? snapshot, Guid id, IEvent e) => new(id);
    }

    private sealed class OldBProjection : SingleStreamProjection<B, Guid>
    {
        public override B? Evolve(B? snapshot, Guid id, IEvent e) => new(id);
    }

    public record FormerB(Guid Id);

    private sealed class FormerBProjection : SingleStreamProjection<FormerB, Guid>
    {
        public override FormerB? Evolve(FormerB? snapshot, Guid id, IEvent e) => new(id);
    }

    private sealed class CProjection : SingleStreamProjection<C, Guid>
    {
        public override C? Evolve(C? snapshot, Guid id, IEvent e) => new(id);
    }

    private sealed class FakeGraph : ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession>
    {
        public FakeGraph() : base(Substitute.For<IEventRegistry>(), "tests")
        {
        }

        protected override bool CanKeepPriorVersions => true;

        protected override void onAddProjection(object projection)
        {
            // Nothing
        }
    }
}
