using System.Text.Json;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Definitions;
using Shouldly;

namespace EventTests.Projections.Definitions;

/// <summary>
/// marten#5247: which members of a composite could keep their documents under a new version of it, and why the others
/// couldn't. The members come from this build. The earlier definition is this build's own with something changed in it.
/// </summary>
public class CompositeKeepReportTests
{
    private readonly KeepOrderProjection theOrder = new();
    private readonly KeepReturnProjection theReturn = new();
    private readonly KeepRegionProjection theRegion = new();
    private readonly KeepLabelProjection theLabel = new();

    private static CompositeProjection<FakeOperations, FakeSession> composite(uint version,
        params (int Stage, IProjectionSource<FakeOperations, FakeSession> Member)[] members)
    {
        var composite = new CompositeProjection<FakeOperations, FakeSession>("Orders") { Version = version };
        foreach (var (stage, member) in members)
        {
            if (member is ProjectionBase projection) projection.AssembleAndAssertValidity();
            composite.StageFor(stage).Add(member);

            // As Marten does it
            member.OverwriteVersion(version);
        }

        return composite;
    }

    // The same composite at version 3, with some components of some members other than they are now
    private static ProjectionDefinition earlier(CompositeProjection<FakeOperations, FakeSession> composite,
        Action<string, Dictionary<string, string>>? change = null, params string[] without)
    {
        var now = ProjectionDefinition.For(composite);
        return at(now, now.Members.Where(x => !without.Contains(x.Name)).Select(x => at(x, null)));

        ProjectionDefinition at(ProjectionDefinition x, IEnumerable<ProjectionDefinition>? members)
        {
            var components = x.Components.ToDictionary(p => p.Key, p => p.Value);
            change?.Invoke(x.Name, components);
            return new ProjectionDefinition(x.Name, 3, x.Scheme, x.Code, x.CodeNotes, components, members);
        }
    }

    // Another handler body, as the source generator would have hashed it
    private static void anotherHandler(Dictionary<string, string> components)
    {
        var key = components.Keys.First(x => DefinitionKeys.IsCode(x) && x.Contains("Apply("));
        components[key] = "0000000000000000";
    }

    private static CompositeMemberKeepReport member(CompositeKeepReport report, string name)
        => report.Members.Single(x => x.Name == name);

    [Fact]
    public void members_that_did_not_change_could_keep_their_documents()
    {
        var now = composite(4, (1, theOrder), (1, theReturn));

        var report = CompositeKeepReport.For(now, earlier(now, (name, x) =>
        {
            if (name == "Return") anotherHandler(x);
        }))!;

        report.FromVersion.ShouldBe(3u);
        report.ToVersion.ShouldBe(4u);
        report.CouldKeep.ShouldBe(1);
        member(report, "Order").CouldKeep.ShouldBeTrue();

        var changed = member(report, "Return");
        changed.CouldKeep.ShouldBeFalse();
        changed.Reasons.Single().Kind.ShouldBe(CompositeKeepReasonKind.Changed);
        changed.Reasons.Single().Text.ShouldStartWith("changed: Apply(");
    }

    [Fact]
    public void every_report_says_that_nothing_is_kept_yet()
    {
        var now = composite(4, (1, theOrder), (1, theReturn));
        var report = CompositeKeepReport.For(now, earlier(now))!;

        report.CouldKeep.ShouldBe(2);
        report.KeepsDocuments.ShouldBeFalse();
        report.Describe().Split('\n')[1].ShouldBe(CompositeKeepReport.NothingIsKept);

        var json = JsonDocument.Parse(CompositeKeepReport.ToJson([report])).RootElement;
        json.GetProperty("keepsDocuments").GetBoolean().ShouldBeFalse();
        json.GetProperty("message").GetString().ShouldBe(CompositeKeepReport.NothingIsKept);
        json.GetProperty("composites")[0].GetProperty("couldKeep").GetInt32().ShouldBe(2);
    }

    // The member it takes documents of changed, or it changed itself: either way both are rebuilt
    [Theory]
    [InlineData("Return", "Region", CompositeKeepReasonKind.Reads)]
    [InlineData("Region", "Return", CompositeKeepReasonKind.ReadBy)]
    public void members_that_read_each_other_are_rebuilt_together(string changed, string other, CompositeKeepReasonKind why)
    {
        var now = composite(4, (1, theOrder), (1, theReturn), (2, theRegion));

        var report = CompositeKeepReport.For(now, earlier(now, (name, x) =>
        {
            if (name == changed) anotherHandler(x);
        }))!;

        member(report, "Order").CouldKeep.ShouldBeTrue();
        member(report, other).Reasons.Single().Kind.ShouldBe(why);
        member(report, other).Reasons.Single().Members.ShouldBe([changed]);
        member(report, other).CouldKeepOnceDeclared.ShouldBeFalse();
        member(report, other).ConnectedTo.ShouldBe([changed]);
    }

    // Stage 1 reads what stage 2 writes
    [Fact]
    public void a_declared_read_connects_members_whatever_their_stages()
    {
        theLabel.Options.ReadsDocumentsOf<KeepReturn>();
        var now = composite(4, (1, theOrder), (1, theLabel), (2, theReturn));

        var report = CompositeKeepReport.For(now, earlier(now, (name, x) =>
        {
            if (name == "Return") anotherHandler(x);
        }))!;

        member(report, "Label").Reasons.Single().Text.ShouldBe("reads Return");
        member(report, "Order").CouldKeep.ShouldBeTrue();
    }

    [Fact]
    public void a_member_that_says_nothing_about_its_reads_takes_all_of_them_with_it()
    {
        var now = composite(4, (1, theOrder), (1, theLabel), (1, theReturn));

        var report = CompositeKeepReport.For(now, earlier(now, (name, x) =>
        {
            if (name == "Return") anotherHandler(x);
        }))!;

        report.CouldKeep.ShouldBe(0);
        report.CouldKeepOnceDeclared.ShouldBe(2);

        member(report, "Label").Reasons.Single().Kind.ShouldBe(CompositeKeepReasonKind.SaysNothingAboutReads);
        member(report, "Label").CouldReadBecause.ShouldBe("it overrides EnrichEventsAsync()");
        member(report, "Order").Reasons.Single().Kind.ShouldBe(CompositeKeepReasonKind.CouldBeRead);
        member(report, "Order").CouldReadBecause.ShouldBeNull();

        report.Describe().ShouldContain("At most 2 of 3 could, once these members say what they read:");
        report.Describe().ShouldContain(nameof(AsyncOptions.ReadsNoOtherMember));
    }

    [Fact]
    public void saying_that_it_reads_no_other_member_frees_the_rest()
    {
        theLabel.Options.ReadsNoOtherMember();
        var now = composite(4, (1, theOrder), (1, theLabel), (1, theReturn));

        // The earlier version didn't say so yet. That changes no document
        var report = CompositeKeepReport.For(now, earlier(now, (name, x) =>
        {
            if (name == "Return") anotherHandler(x);
            x.Remove(DefinitionKeys.ReadsDocumentsOf);
        }))!;

        report.CouldKeep.ShouldBe(2);
        member(report, "Label").CouldKeep.ShouldBeTrue();
    }

    [Fact]
    public void nothing_changed_so_a_silent_member_stops_nobody()
    {
        var now = composite(4, (1, theOrder), (1, theLabel));
        var report = CompositeKeepReport.For(now, earlier(now))!;

        report.CouldKeep.ShouldBe(2);
        member(report, "Label").CouldReadBecause.ShouldNotBeNull();
    }

    [Fact]
    public void a_member_with_a_new_version_of_its_own_is_rebuilt()
    {
        theOrder.Version = 2;
        var now = composite(4, (1, theOrder), (1, theReturn));

        var report = CompositeKeepReport.For(now, earlier(now, (name, x) =>
        {
            if (name == "Order") x[DefinitionKeys.MemberVersion] = "1";
        }))!;

        member(report, "Order").Reasons.Single().Text.ShouldBe("has a new version of its own: 1 -> 2");
        member(report, "Return").CouldKeep.ShouldBeTrue();
    }

    [Fact]
    public void new_and_removed_members()
    {
        var now = composite(4, (1, theOrder), (1, theReturn));

        var added = CompositeKeepReport.For(now, earlier(now, null, "Return"))!;
        member(added, "Return").Reasons.Single().Kind.ShouldBe(CompositeKeepReasonKind.NewMember);
        member(added, "Order").CouldKeep.ShouldBeTrue();

        // Region took documents of Return, which isn't there any more
        var before = composite(3, (1, new KeepReturnProjection()), (2, new KeepRegionProjection()));
        var without = composite(4, (2, theRegion));
        var removed = CompositeKeepReport.For(without, ProjectionDefinition.For(before))!;

        member(removed, "Region").Reasons.Single().Kind.ShouldBe(CompositeKeepReasonKind.ReadsRemovedMember);
        removed.Notes.ShouldContain("No longer in the composite: Return.");
    }

    [Fact]
    public void another_filter_of_the_composite_reaches_every_member()
    {
        var now = composite(4, (1, theOrder), (1, theReturn));
        var before = earlier(now);
        now.IncludeType<KeepOpened>();

        var report = CompositeKeepReport.For(now, before)!;

        report.CouldKeep.ShouldBe(0);
        report.Members.ShouldAllBe(x => x.Reasons.Single().Kind == CompositeKeepReasonKind.CompositeChanged);
    }

    [Fact]
    public void a_member_that_moved_to_another_stage()
    {
        var now = composite(4, (1, theOrder), (1, theReturn), (3, theRegion));

        var report = CompositeKeepReport.For(now, earlier(now, (name, x) =>
        {
            if (!x.Remove("composite.stage:3")) return;
            x["composite.stage:2"] = "Region";
        }))!;

        member(report, "Region").Reasons.Single().Text.ShouldBe("moved from stage 2 to 3");
        member(report, "Return").CouldKeep.ShouldBeFalse();
        member(report, "Order").CouldKeep.ShouldBeTrue();
    }

    [Fact]
    public void mixed_documents_are_kept_by_nobody()
    {
        var now = composite(4, (1, theOrder), (1, theReturn));
        var report = CompositeKeepReport.For(now, earlier(now), mixed: true)!;

        report.CouldKeep.ShouldBe(0);
        report.Members.ShouldAllBe(x => x.Reasons.Single().Kind == CompositeKeepReasonKind.Mixed);
    }

    [Fact]
    public void a_projection_whose_code_is_not_visible_and_one_that_is_no_aggregation()
    {
        var bare = new CompositeProjectionSource<FakeOperations, FakeSession>(new DefExplicitProjection()) { Name = "Bare" };
        bare.Options.ReadsNoOtherMember();
        var now = composite(4, (1, theOrder), (1, theReturn), (1, bare));

        var before = earlier(now);
        before = new ProjectionDefinition(before.Name, 3, before.Scheme, before.Code, before.CodeNotes, before.Components,
            before.Members.Select(x => x.Name != "Return"
                ? x
                : new ProjectionDefinition(x.Name, 3, 0, ProjectionCodeVisibility.NotVisible, ["not seen"],
                    x.Components.Where(p => !DefinitionKeys.IsCode(p.Key)))));

        var report = CompositeKeepReport.For(now, before)!;

        member(report, "Bare").Reasons.Single().Kind.ShouldBe(CompositeKeepReasonKind.NotAnAggregation);
        member(report, "Return").Reasons.Single().Kind.ShouldBe(CompositeKeepReasonKind.CodeNotVisible);
        member(report, "Order").CouldKeep.ShouldBeTrue();
    }

    // Its code is in both versions, under two names
    [Fact]
    public void a_renamed_class_can_not_keep_its_documents()
    {
        var now = composite(4, (1, theOrder), (1, theReturn));

        var report = CompositeKeepReport.For(now, earlier(now, (name, x) =>
        {
            if (name != "Return") return;
            foreach (var key in x.Keys.Where(DefinitionKeys.IsCode).ToArray())
            {
                x[key.Replace("KeepReturnProjection", "KeepReturnsProjection")] = x[key];
                x.Remove(key);
            }
        }))!;

        member(report, "Return").Reasons.Single().Kind.ShouldBe(CompositeKeepReasonKind.CodeNotVisible);
        member(report, "Return").Reasons.Single().Text.ShouldContain("KeepReturnsProjection");
        member(report, "Order").CouldKeep.ShouldBeTrue();
    }

    // marten#6532: recorded when the version of then could not see into a member that is registered with services
    [Fact]
    public void an_earlier_definition_that_holds_nothing_about_a_member()
    {
        var now = composite(4, (1, theOrder), (1, theReturn));
        var before = earlier(now);
        before = new ProjectionDefinition(before.Name, 3, before.Scheme, before.Code, before.CodeNotes, before.Components,
            before.Members.Select(x => x.Name != "Return"
                ? x
                : new ProjectionDefinition(x.Name, 3, 0, ProjectionCodeVisibility.NotVisible, ["not seen"],
                    x.Components.Where(p => p.Key is DefinitionKeys.Kind or DefinitionKeys.Lifecycle))));

        var report = CompositeKeepReport.For(now, before)!;

        member(report, "Return").Reasons.Single().Kind.ShouldBe(CompositeKeepReasonKind.CodeNotVisible);
        member(report, "Order").CouldKeep.ShouldBeTrue();
    }

    [Fact]
    public void the_event_store_can_say_no()
    {
        var now = composite(4, (1, theOrder), (1, theReturn));
        var report = CompositeKeepReport.For(now, earlier(now), false,
            x => x.Name == "Order" ? "keeps its documents somewhere else" : null)!;

        member(report, "Order").Reasons.Single().Kind.ShouldBe(CompositeKeepReasonKind.NotSupportedByStore);
    }

    [Fact]
    public void a_declaration_that_no_member_can_answer_is_noted()
    {
        theLabel.Options.ReadsDocumentsOf<DefOrder>();
        var now = composite(4, (1, theOrder), (1, theLabel));

        CompositeKeepReport.For(now, earlier(now))!.Notes
            .ShouldContain("Label says that it reads DefOrder, and no member of the composite writes that.");
    }

    [Fact]
    public void compared_with_the_version_before_or_else_with_the_same_one()
    {
        var now = composite(4, (1, theOrder));
        var definition = ProjectionDefinition.For(now);
        ProjectionDefinition at(uint version) => new("Orders", version, definition.Scheme, definition.Code, definition.CodeNotes,
            definition.Components, definition.Members);

        CompositeKeepReport.ForAll([now], [at(2), at(3), at(4), at(5)]).Single().FromVersion.ShouldBe(3u);
        CompositeKeepReport.ForAll([now], [at(5)]).ShouldBeEmpty();

        var same = CompositeKeepReport.ForAll([now], [at(4)]).Single();
        same.FromVersion.ShouldBe(4u);
        same.Describe().ShouldStartWith("Orders 4 -> the next version: 1 of 1 members could keep their documents.");
    }

    [Fact]
    public void no_composite_no_report()
    {
        CompositeKeepReport.For(DefinitionFixtures.SelfAggregating(), ProjectionDefinition.For(DefinitionFixtures.SelfAggregating()))
            .ShouldBeNull();
    }
}
