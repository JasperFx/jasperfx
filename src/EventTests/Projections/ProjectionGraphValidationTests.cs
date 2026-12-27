using System.Linq;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections;

/// <summary>
/// jasperfx#1533: the projection registrations Marten, Polecat and Fisher each refused or warned about with a copy of
/// their own, now one copy on <see cref="ProjectionGraph{TProjection,TOperations,TQuerySession}" />.
/// </summary>
public class ProjectionGraphValidationTests
{
    private const string Url = "https://github.com/JasperFx/somestore/issues/1";

    // ---- natural keys of the stream identity's type ----

    [Fact]
    public void a_bare_string_natural_key_on_a_string_identity_store_is_refused()
    {
        var graph = new ValidationGraph();
        graph.All.Add(new PgvStringKeyProjection());

        var ex = Should.Throw<InvalidProjectionException>(
            () => graph.AssertNaturalKeysAreNotStreamIdentities(StreamIdentity.AsString));

        ex.Message.ShouldContain($"{nameof(PgvStringKeyed)}.{nameof(PgvStringKeyed.Key)}");
        ex.Message.ShouldContain("same type as this store's stream identity (AsString)");
    }

    [Fact]
    public void a_bare_string_natural_key_on_a_guid_identity_store_is_left_alone()
    {
        var graph = new ValidationGraph();
        graph.All.Add(new PgvStringKeyProjection());

        graph.NaturalKeysOfTheStreamIdentityType(StreamIdentity.AsGuid).ShouldBeEmpty();
        graph.AssertNaturalKeysAreNotStreamIdentities(StreamIdentity.AsGuid);
    }

    [Fact]
    public void a_wrapped_natural_key_is_left_alone_on_either_store()
    {
        var graph = new ValidationGraph();
        graph.All.Add(new MnkOrderProjection());

        graph.NaturalKeysOfTheStreamIdentityType(StreamIdentity.AsString).ShouldBeEmpty();
        graph.NaturalKeysOfTheStreamIdentityType(StreamIdentity.AsGuid).ShouldBeEmpty();
    }

    [Fact]
    public void a_natural_key_inside_a_composite_is_checked_too()
    {
        var graph = new ValidationGraph();
        var composite = new CompositeProjection<FakeOperations, FakeSession>("Keys");
        composite.StageFor(1).Add(new PgvStringKeyProjection());
        graph.All.Add(composite);

        graph.NaturalKeysOfTheStreamIdentityType(StreamIdentity.AsString).ShouldHaveSingleItem()
            .ShouldContain(nameof(PgvStringKeyed));
    }

    // ---- SubscribeFromPriorVersionMark on a new version of an aggregate ----

    [Fact]
    public void a_version_bumped_async_aggregate_on_the_prior_mark_is_refused_naming_the_store()
    {
        var graph = new ValidationGraph();
        graph.All.Add(new PgvTallyProjection(version: 2, mark: true));

        var ex = Should.Throw<InvalidProjectionException>(
            () => graph.AssertNoPriorVersionMarkOnVersionedAggregates("SomeStore", Url, false));

        ex.Message.ShouldContain($"Aggregate projection for {typeof(PgvTally).FullName}");
        ex.Message.ShouldContain("is at Version 2");
        ex.Message.ShouldContain($"SomeStore does not run projection backfills ({Url})");
    }

    [Theory]
    [InlineData(1u, true, ProjectionLifecycle.Async)]
    [InlineData(2u, false, ProjectionLifecycle.Async)]
    [InlineData(2u, true, ProjectionLifecycle.Inline)]
    public void the_neighbouring_registrations_are_accepted(uint version, bool mark, ProjectionLifecycle lifecycle)
    {
        var graph = new ValidationGraph();
        graph.All.Add(new PgvTallyProjection(version, mark) { Lifecycle = lifecycle });

        graph.PriorVersionMarksOnVersionedAggregates("SomeStore", Url, false).ShouldBeEmpty();
        graph.PriorVersionMarksOnVersionedAggregates("SomeStore", Url, true).ShouldBeEmpty();
    }

    [Fact]
    public void a_version_bumped_composite_names_every_aggregate_member_when_members_move_with_it()
    {
        var graph = new ValidationGraph();
        graph.All.Add(composite(version: 2, mark: true, memberVersion: 1));

        var message = graph.PriorVersionMarksOnVersionedAggregates("SomeStore", Url, false).ShouldHaveSingleItem();
        message.ShouldContain($"Composite projection 'Tallies', which projects {typeof(PgvTally).FullName},");
    }

    [Fact]
    public void members_that_keep_their_own_version_one_are_not_named()
    {
        var graph = new ValidationGraph();
        graph.All.Add(composite(version: 2, mark: true, memberVersion: 1));

        graph.PriorVersionMarksOnVersionedAggregates("SomeStore", Url, true).ShouldBeEmpty();
    }

    [Fact]
    public void a_member_that_keeps_its_own_bumped_version_is_named()
    {
        var graph = new ValidationGraph();
        graph.All.Add(composite(version: 2, mark: true, memberVersion: 2));

        graph.PriorVersionMarksOnVersionedAggregates("SomeStore", Url, true).ShouldHaveSingleItem()
            .ShouldContain(typeof(PgvTally).FullName!);
    }

    [Fact]
    public void an_inline_composite_and_a_composite_without_the_mark_are_accepted()
    {
        var inline = composite(version: 2, mark: true, memberVersion: 2);
        inline.Lifecycle = ProjectionLifecycle.Inline;

        var graph = new ValidationGraph();
        graph.All.Add(inline);
        graph.All.Add(composite(version: 2, mark: false, memberVersion: 2, name: "Unmarked"));

        graph.PriorVersionMarksOnVersionedAggregates("SomeStore", Url, false).ShouldBeEmpty();
    }

    private static CompositeProjection<FakeOperations, FakeSession> composite(uint version, bool mark,
        uint memberVersion, string name = "Tallies")
    {
        var composite = new CompositeProjection<FakeOperations, FakeSession>(name) { Version = version };
        if (mark) composite.Options.SubscribeFromPriorVersionMark("tallies-v1");
        composite.StageFor(1).Add(new PgvTallyProjection(memberVersion, false));
        return composite;
    }

    // ---- inline projections that raise side effects ----

    [Fact]
    public void an_inline_projection_overriding_raise_side_effects_is_named()
    {
        var graph = new ValidationGraph();
        graph.All.Add(new PgvSideEffectProjection { Lifecycle = ProjectionLifecycle.Inline, Name = "Effects" });
        graph.All.Add(new PgvTallyProjection(1, false) { Lifecycle = ProjectionLifecycle.Inline, Name = "Quiet" });
        graph.All.Add(new PgvSideEffectProjection { Lifecycle = ProjectionLifecycle.Async, Name = "AsyncEffects" });

        graph.InlineProjectionsThatRaiseSideEffects(typeof(string).Assembly).ShouldBe(["Effects"]);
    }

    [Fact]
    public void an_override_declared_in_the_store_assembly_is_not_the_applications()
    {
        var graph = new ValidationGraph();
        graph.All.Add(new PgvSideEffectProjection { Lifecycle = ProjectionLifecycle.Inline, Name = "Effects" });

        graph.InlineProjectionsThatRaiseSideEffects(typeof(PgvSideEffectProjection).Assembly).ShouldBeEmpty();
    }

    // ---- BuildEvent over an envelope that is already built ----

    [Fact]
    public void build_event_hands_an_envelope_back_with_its_type_names_set()
    {
        var registry = new EventRegistry();
        var envelope = new Event<PgvCounted>(new PgvCounted());

        var built = registry.BuildEvent(envelope);

        built.ShouldBeSameAs(envelope);
        var mapping = registry.EventMappingFor(typeof(PgvCounted));
        built.EventTypeName.ShouldBe(mapping.EventTypeName);
        built.DotNetTypeName.ShouldBe(mapping.DotNetTypeName);
    }

    [Fact]
    public void build_event_still_wraps_new_data()
    {
        var registry = new EventRegistry();

        var built = registry.BuildEvent(new PgvCounted());

        built.ShouldBeOfType<Event<PgvCounted>>();
        built.EventTypeName.ShouldBe(registry.EventMappingFor(typeof(PgvCounted)).EventTypeName);
    }

    // ---- StartWhenReleased() on a store without rollouts (jasperfx#1504 follow-up) ----

    [Fact]
    public void a_version_that_waits_for_a_release_is_refused_on_a_store_without_rollouts()
    {
        var graph = new ValidationGraph();
        var projection = new PgvTallyProjection();
        projection.Options.StartWhenReleased();
        graph.All.Add(projection);

        var ex = Should.Throw<InvalidProjectionException>(() => graph.AssertValidity(new object()));

        ex.Message.ShouldContain("does not store projection rollouts, so it could never be released");
    }

    [Fact]
    public void a_version_that_waits_for_a_release_is_accepted_on_a_store_that_stores_rollouts()
    {
        var graph = new RolloutGraph();
        var projection = new PgvTallyProjection();
        projection.Options.StartWhenReleased();
        graph.All.Add(projection);

        graph.AssertValidity(new object());
    }

    [Fact]
    public void an_inline_version_that_waits_gets_only_the_inline_message_on_a_store_without_rollouts()
    {
        var graph = new ValidationGraph();
        var projection = new PgvTallyProjection { Lifecycle = ProjectionLifecycle.Inline };
        projection.Options.StartWhenReleased();
        graph.All.Add(projection);

        var ex = Should.Throw<InvalidProjectionException>(() => graph.AssertValidity(new object()));

        ex.Message.ShouldContain("Only an asynchronous projection");
        ex.Message.ShouldNotContain("does not store projection rollouts");
    }

    private sealed class RolloutGraph : ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession>
    {
        public RolloutGraph() : base(Substitute.For<IEventRegistry>(), "tests")
        {
        }

        protected override bool CanStoreRollouts => true;

        protected override void onAddProjection(object projection)
        {
            // Nothing
        }
    }

    private sealed class ValidationGraph : ProjectionGraph<IJasperFxProjection<FakeOperations>, FakeOperations, FakeSession>
    {
        public ValidationGraph() : base(Substitute.For<IEventRegistry>(), "tests")
        {
        }

        protected override void onAddProjection(object projection)
        {
            // Nothing
        }
    }
}

// ───────────────────────── fixtures ─────────────────────────

public record PgvCounted;

public record PgvKeyAssigned(string Key);

public sealed class PgvTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

public sealed class PgvStringKeyed
{
    public string Id { get; set; } = string.Empty;

    [NaturalKey]
    public string Key { get; set; } = string.Empty;

    [NaturalKeySource]
    public void Apply(PgvKeyAssigned e) => Key = e.Key;
}

public class PgvStringKeyProjection : SingleStreamProjection<PgvStringKeyed, string>
{
    public override PgvStringKeyed? Evolve(PgvStringKeyed? snapshot, string id, IEvent e) => snapshot;
}

public class PgvTallyProjection : SingleStreamProjection<PgvTally, Guid>
{
    public PgvTallyProjection() : this(1, false)
    {
    }

    public PgvTallyProjection(uint version, bool mark)
    {
        Name = "Tally";
        Version = version;
        Lifecycle = ProjectionLifecycle.Async;
        if (mark) Options.SubscribeFromPriorVersionMark("tally-v1");
    }

    public override PgvTally? Evolve(PgvTally? snapshot, Guid id, IEvent e) => snapshot;
}

public class PgvSideEffectProjection : SingleStreamProjection<PgvTally, Guid>
{
    public override PgvTally? Evolve(PgvTally? snapshot, Guid id, IEvent e) => snapshot;

    public override ValueTask RaiseSideEffects(FakeOperations operations, IEventSlice<PgvTally> slice)
        => ValueTask.CompletedTask;
}
