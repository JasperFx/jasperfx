using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Definitions;
using Shouldly;

namespace EventTests.Projections.Definitions;

/// <summary>
/// marten#5247: what 3.44 added to the definition of a composite, and that a definition recorded before, in a lock file or
/// by a store, doesn't look changed because of it.
/// </summary>
public class CompositeDefinitionAdditionsTests
{
    private static CompositeProjection<FakeOperations, FakeSession> theComposite(uint ownVersion = 1)
    {
        var composite = new CompositeProjection<FakeOperations, FakeSession>("Orders") { Version = 3 };
        var order = DefinitionFixtures.Validated(new KeepOrderProjection { Version = ownVersion });
        composite.StageFor(1).Add(order);

        // A store may do this more than once for the same composite
        order.OverwriteVersion(3);
        order.OverwriteVersion(3);
        return composite;
    }

    // As the alphas of 3.44 recorded it
    private static ProjectionDefinition recordedBefore(ProjectionDefinition definition)
        => new(definition.Name, definition.Version, definition.Scheme, definition.Code, definition.CodeNotes,
            definition.Components.Where(x => x.Key != DefinitionKeys.EventTypeFilter && x.Key != DefinitionKeys.MemberVersion),
            definition.Members.Select(recordedBefore));

    private static ProjectionDefinitionLock lockOf(ProjectionDefinition definition)
        => new([new ProjectionDefinitionLock.Entry("marten://main", definition)]);

    [Fact]
    public void a_composite_records_the_event_types_it_is_limited_to()
    {
        var composite = theComposite();
        ProjectionDefinition.For(composite).Components[DefinitionKeys.EventTypeFilter].ShouldBe("all");

        composite.IncludeType<KeepReturned>();
        composite.IncludeType<KeepOpened>();
        ProjectionDefinition.For(composite).Components[DefinitionKeys.EventTypeFilter]
            .ShouldBe("EventTests.Projections.Definitions.KeepOpened,EventTests.Projections.Definitions.KeepReturned");
    }

    [Fact]
    public void a_member_records_the_version_it_was_given_itself()
    {
        var member = ProjectionDefinition.For(theComposite(ownVersion: 2)).Members.Single();
        member.Version.ShouldBe(3u);
        member.Components[DefinitionKeys.MemberVersion].ShouldBe("2");

        ProjectionDefinition.For(theComposite()).Members.Single().Components[DefinitionKeys.MemberVersion].ShouldBe("1");
    }

    [Fact]
    public void what_is_no_composite_and_no_member_of_one_is_recorded_as_before()
    {
        var definition = ProjectionDefinition.For(DefinitionFixtures.SelfAggregating());

        definition.Components.Keys.ShouldNotContain(DefinitionKeys.EventTypeFilter);
        definition.Components.Keys.ShouldNotContain(DefinitionKeys.MemberVersion);
        definition.Components.Keys.ShouldNotContain(DefinitionKeys.ReadsDocumentsOf);
    }

    // A bare projection is no aggregation, and it can read as well as one
    [Fact]
    public void every_kind_of_member_records_what_it_says_it_reads()
    {
        var bare = new CompositeProjectionSource<FakeOperations, FakeSession>(new DefExplicitProjection());
        bare.Options.ReadsDocumentsOf<KeepReturn>().ReadsDocumentsOf<KeepOrder>();
        ProjectionDefinition.For(bare).Components[DefinitionKeys.ReadsDocumentsOf]
            .ShouldBe("EventTests.Projections.Definitions.KeepOrder,EventTests.Projections.Definitions.KeepReturn");

        var order = DefinitionFixtures.Validated(new KeepOrderProjection());
        order.Options.ReadsNoOtherMember();
        ProjectionDefinition.For(order).Components[DefinitionKeys.ReadsDocumentsOf].ShouldBe("none");
    }

    // Also for a composite that has a filter and members with versions of their own: whether those changed isn't known
    [Fact]
    public void an_earlier_lock_file_still_passes_the_check()
    {
        var composite = theComposite(ownVersion: 2);
        composite.IncludeType<KeepOpened>();
        var now = ProjectionDefinition.For(composite);

        var recorded = ProjectionDefinitionLock.Parse(lockOf(recordedBefore(now)).ToJson());
        var check = lockOf(now).CheckAgainst(recorded);

        check.Fails(ProjectionCheckFailOn.Any).ShouldBeFalse();
        check.HasDifferences.ShouldBeFalse();
        check.Describe().ShouldContain("Orders: " + ProjectionDefinitionComparison.RecordedEarlier);

        // Written again there is nothing left to say
        lockOf(now).CheckAgainst(ProjectionDefinitionLock.Parse(lockOf(now).ToJson())).Describe()
            .ShouldNotContain(ProjectionDefinitionComparison.RecordedEarlier);
    }

    [Fact]
    public void a_real_change_against_an_earlier_lock_file_is_still_found()
    {
        var now = ProjectionDefinition.For(theComposite());
        var before = recordedBefore(now);
        before = new ProjectionDefinition(before.Name, before.Version, before.Scheme, before.Code, before.CodeNotes,
            before.Components.Append(new KeyValuePair<string, string>(DefinitionKeys.IncludeArchived, "true")), before.Members);

        var comparison = ProjectionDefinitionComparison.Compare(before, now);
        comparison.Status.ShouldBe(ProjectionDefinitionStatus.Changed);
        comparison.Changes.Single().Key.ShouldBe(DefinitionKeys.IncludeArchived);
    }

    [Fact]
    public void another_filter_needs_a_refold_and_another_version_of_a_member_needs_nothing()
    {
        var before = ProjectionDefinition.For(theComposite());

        var composite = theComposite();
        composite.IncludeType<KeepOpened>();
        ProjectionDefinitionComparison.Compare(before, ProjectionDefinition.For(composite)).Answer
            .ShouldBe(ProjectionChangeAnswer.Refold);

        var comparison = ProjectionDefinitionComparison.Compare(before, ProjectionDefinition.For(theComposite(ownVersion: 2)));
        comparison.IsSame.ShouldBeFalse();
        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Nothing);
    }

    [Fact]
    public void a_store_finds_nothing_changed_and_records_what_was_missing_once()
    {
        var now = ProjectionDefinition.For(theComposite(ownVersion: 2));
        var before = recordedBefore(now);

        var evaluation = StoredProjectionDefinition.Evaluate(new StoredProjectionDefinition(before, before), now);

        evaluation.Finding.ShouldBe(ProjectionDefinitionFinding.Unchanged);
        evaluation.AgainstClean.ShouldBeNull();
        evaluation.ToStore!.Clean.ShouldBe(now);
        evaluation.ToStore.Current.ShouldBe(now);
        // For a node of the version that recorded it, which may still run: it looks its own definition up in here
        evaluation.ToStore.History.ShouldBe([before]);

        StoredProjectionDefinition.Evaluate(evaluation.ToStore, now).ToStore.ShouldBeNull();
    }

    [Fact]
    public void a_mixed_state_and_a_superseded_definition_are_found_in_what_was_recorded_before()
    {
        var now = ProjectionDefinition.For(theComposite());
        var before = recordedBefore(now);
        var other = new ProjectionDefinition(before.Name, before.Version, before.Scheme, before.Code, before.CodeNotes,
            before.Components.Append(new KeyValuePair<string, string>(DefinitionKeys.IncludeArchived, "true")), before.Members);

        new StoredProjectionDefinition(before, now).IsMixed.ShouldBeFalse();

        StoredProjectionDefinition.Evaluate(new StoredProjectionDefinition(other, before), now).Finding
            .ShouldBe(ProjectionDefinitionFinding.StillMixed);
        StoredProjectionDefinition.Evaluate(new StoredProjectionDefinition(other, other, [before]), now).Finding
            .ShouldBe(ProjectionDefinitionFinding.Superseded);
    }
}
