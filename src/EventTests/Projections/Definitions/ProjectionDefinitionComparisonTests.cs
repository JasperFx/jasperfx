using JasperFx.Events.Projections.Definitions;
using Shouldly;

namespace EventTests.Projections.Definitions;

// jasperfx#1575: one test per row of the design's table of what differs and what it needs, and the caveats each
// answer has to print.
public class ProjectionDefinitionComparisonTests
{
    private static ProjectionDefinition definition(Action<Dictionary<string, string>>? change = null, uint version = 1,
        int scheme = 1, ProjectionCodeVisibility code = ProjectionCodeVisibility.Visible, string[]? notes = null,
        ProjectionDefinition[]? members = null)
    {
        var components = new Dictionary<string, string>
        {
            ["kind"] = "MultiStreamProjection",
            ["lifecycle"] = "Async",
            ["document"] = "App.Order",
            ["document.member:Id"] = "System.Guid",
            ["document.member:Total"] = "decimal",
            ["identity"] = "System.Guid",
            ["identity.access"] = "ScanOnly",
            ["identity.rule:App.OrderPlaced"] = "Identity",
            ["event:App.OrderPlaced"] = "Create",
            ["event:App.OrderShipped"] = "Apply,ShouldDelete",
            ["code:App.Order:Create(OrderPlaced)"] = "aaaaaaaaaaaaaaaa",
            ["code:App.Order:Apply(OrderShipped)"] = "bbbbbbbbbbbbbbbb",
            ["code:App.Order:class"] = "cccccccccccccccc",
            ["code:App.OrderProjection:class"] = "dddddddddddddddd"
        };

        change?.Invoke(components);

        if (code == ProjectionCodeVisibility.NotVisible)
        {
            foreach (var key in components.Keys.Where(DefinitionKeys.IsCode).ToArray()) components.Remove(key);
        }

        return new ProjectionDefinition("orders", version, code == ProjectionCodeVisibility.NotVisible ? 0 : scheme, code,
            notes ?? (code == ProjectionCodeVisibility.Visible ? [] : ["App.Order was not seen by the source generator"]),
            components, members);
    }

    private static ProjectionDefinitionComparison compare(Action<Dictionary<string, string>> change)
    {
        return ProjectionDefinitionComparison.Compare(definition(), definition(change));
    }

    // ---- Nothing ----

    [Fact]
    public void nothing_differs()
    {
        var comparison = ProjectionDefinitionComparison.Compare(definition(), definition());

        comparison.Status.ShouldBe(ProjectionDefinitionStatus.Same);
        comparison.IsSame.ShouldBeTrue();
        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Nothing);
        comparison.Changes.ShouldBeEmpty();
        comparison.CodeCompared.ShouldBeTrue();
        comparison.Notes.ShouldBeEmpty();
    }

    [Fact]
    public void the_blind_spots_of_nothing_are_spelled_out()
    {
        ProjectionDefinitionComparison.BlindSpots.ShouldContain("does not see code in any other class that they use: a helper");
        ProjectionDefinitionComparison.BlindSpots.ShouldContain("a helper that several groupers share");
        ProjectionDefinitionComparison.BlindSpots.ShouldContain("the class of a document's member");
        ProjectionDefinitionComparison.BlindSpots.ShouldContain("base classes in other assemblies");
        ProjectionDefinitionComparison.BlindSpots.ShouldContain("lambdas passed at registration");
        ProjectionDefinitionComparison.BlindSpots.ShouldContain("F#");
    }

    [Theory]
    [InlineData("lifecycle", "Inline")]
    [InlineData("identity.access", "SliceIndex")]
    public void a_change_that_touches_no_stored_document_needs_nothing_and_is_still_listed(string key, string value)
    {
        var comparison = compare(x => x[key] = value);

        comparison.Status.ShouldBe(ProjectionDefinitionStatus.Changed);
        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Nothing);
        comparison.Changes.Single().Key.ShouldBe(key);
        comparison.Advice.ShouldStartWith("Nothing:");
    }

    // An async projection without progress starts at event 0, over the documents the inline one wrote
    [Fact]
    public void from_inline_to_async_names_the_option_that_it_takes()
    {
        static void inline(Dictionary<string, string> x) => x["lifecycle"] = "Inline";

        var comparison = ProjectionDefinitionComparison.Compare(definition(inline), definition());
        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Unknown);
        comparison.Advice.ShouldContain("SubscribeAsInlineToAsync()");

        // Beside a change that needs more
        comparison = ProjectionDefinitionComparison.Compare(definition(inline),
            definition(x => x.Remove("document.member:Total")));
        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        comparison.Notes.Single().ShouldContain("SubscribeAsInlineToAsync()");
    }

    // ---- The version ----

    [Fact]
    public void the_version_differs()
    {
        var comparison = ProjectionDefinitionComparison.Compare(definition(), definition(version: 2));

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.NewVersion);
        comparison.Advice.ShouldContain("already declared: 1 -> 2");
        comparison.Changes.Single().Key.ShouldBe("version");
    }

    [Fact]
    public void a_version_bump_does_not_hide_what_else_changed()
    {
        var comparison = ProjectionDefinitionComparison.Compare(definition(),
            definition(x => x["code:App.Order:Apply(OrderShipped)"] = "1111111111111111", version: 2));

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.NewVersion);
        comparison.Changes.Select(x => x.Key).ShouldBe(["version", "code:App.Order:Apply(OrderShipped)"]);
        comparison.CodeCompared.ShouldBeTrue();

        var besides = comparison.BesidesTheVersion.ShouldNotBeNull();
        besides.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        besides.Changes.Single().Key.ShouldBe("code:App.Order:Apply(OrderShipped)");
        comparison.Recommendation.ShouldBe("Without the new version, this change would have needed: Re-fold.");
    }

    [Fact]
    public void a_version_bump_with_nothing_else_was_probably_not_needed()
    {
        var comparison = ProjectionDefinitionComparison.Compare(definition(), definition(version: 2));

        comparison.BesidesTheVersion.ShouldNotBeNull().IsSame.ShouldBeTrue();
        comparison.Recommendation.ShouldStartWith("Nothing else changed as far as the definition shows, so the new version was probably not needed. Unless you changed something that a definition doesn't see");
    }

    [Fact]
    public void a_version_bump_for_added_event_types_depends_on_the_stored_events()
    {
        var comparison = ProjectionDefinitionComparison.Compare(definition(),
            definition(x =>
            {
                x["event:App.OrderNoted"] = "Apply";
                x["code:App.Order:Apply(OrderNoted)"] = "1111111111111111";
            }, version: 2));

        comparison.Recommendation.ShouldBe("The new version is only needed when the store holds events of the added types (App.OrderNoted), as far as the definition shows. Without them, only new events are affected.");
    }

    [Theory]
    [InlineData("code:App.OrderProjection:options")]
    [InlineData("code:App.OrderProjection:RaiseSideEffects(FakeOperations, IEventSlice<Order>)")]
    public void side_effects_and_runtime_options_are_reported_and_need_nothing(string key)
    {
        foreach (var comparison in new[]
                 {
                     compare(x => x[key] = "1111111111111111"),
                     ProjectionDefinitionComparison.Compare(definition(x => x[key] = "2222222222222222"), definition(x => x[key] = "1111111111111111")),
                     ProjectionDefinitionComparison.Compare(definition(x => x[key] = "2222222222222222"), definition())
                 })
        {
            comparison.Answer.ShouldBe(ProjectionChangeAnswer.Nothing);
            comparison.Status.ShouldBe(ProjectionDefinitionStatus.Changed);
            comparison.Changes.Single().Key.ShouldBe(key);
            comparison.Recommendation.ShouldStartWith("Keep the version.");
        }
    }

    [Fact]
    public void side_effects_do_not_hide_a_changed_handler_beside_them()
    {
        var comparison = compare(x =>
        {
            x["code:App.OrderProjection:RaiseSideEffects(FakeOperations, IEventSlice<Order>)"] = "1111111111111111";
            x["code:App.Order:Apply(OrderShipped)"] = "1111111111111111";
        });

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        comparison.Advice.ShouldNotContain("RaiseSideEffects");
        comparison.Recommendation.ShouldBe("A new version or a rebuild, unless the change gives the same documents for the same events.");
    }

    [Fact]
    public void code_hashed_by_another_source_generator_in_one_assembly_is_not_compared()
    {
        var comparison = ProjectionDefinitionComparison.Compare(
            definition(x => x["code:App.Order:class"] = "1:cccccccccccccccc", scheme: 2), definition(scheme: 2));

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Unknown);
        comparison.Changes.ShouldBeEmpty();
        comparison.OnlyTheFormatDiffers.ShouldBeFalse();
        comparison.Notes.ShouldContain("The code of App.Order was hashed by another version of the source generator, so it was not compared.");
    }

    private static ProjectionDefinition compositeOf(uint version, params (string Name, Action<Dictionary<string, string>>? Change)[] members)
        => new("reporting", version, 0, ProjectionCodeVisibility.Visible, [],
            new Dictionary<string, string>
            {
                ["kind"] = "CompositeProjection",
                ["composite.stage:1"] = string.Join(",", members.Select(x => x.Name)),
                [DefinitionKeys.EventTypeFilter] = DefinitionKeys.EveryEventType
            },
            members.Select(x =>
            {
                var member = definition(x.Change, version);
                return new ProjectionDefinition(x.Name, version, member.Scheme, member.Code, member.CodeNotes, member.Components);
            }));

    [Fact]
    public void a_version_bump_of_a_composite_says_which_members_changed()
    {
        var before = compositeOf(1, ("a", null), ("b", null), ("c", null), ("d", null));
        var after = compositeOf(2, ("a", null), ("b", x => x["code:App.Order:Apply(OrderShipped)"] = "1111111111111111"),
            ("c", x => x["code:App.OrderProjection:options"] = "1111111111111111"), ("d", null));

        var comparison = ProjectionDefinitionComparison.Compare(before, after);

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.NewVersion);
        comparison.Changes.Single().Key.ShouldBe("version");
        comparison.Members.Select(x => $"{x.Name}: {x.Answer}").ShouldBe(["b: Refold", "c: Nothing"]);
        comparison.Recommendation.ShouldBe("2 of 4 members changed (1 of them in a way that changes no document), 2 are rebuilt without a change, as far as the definition shows.");

        // A member has no version to decide about
        comparison.Members.ShouldAllBe(x => x.Recommendation == string.Empty);
        comparison.Describe().ShouldContain("  Recommendation: 2 of 4 members changed");
    }

    [Fact]
    public void a_version_bump_of_a_composite_without_a_change()
    {
        ProjectionDefinitionComparison.Compare(compositeOf(1, ("a", null), ("b", null)), compositeOf(2, ("a", null), ("b", null)))
            .Recommendation.ShouldStartWith("0 of 2 members changed, 2 are rebuilt without a change, as far as the definition shows. So the new version was probably not needed.");
    }

    [Fact]
    public void a_change_to_one_member_without_a_version_bump()
    {
        ProjectionDefinitionComparison.Compare(compositeOf(1, ("a", null), ("b", null)),
                compositeOf(1, ("a", null), ("b", x => x["code:App.Order:Apply(OrderShipped)"] = "1111111111111111")))
            .Recommendation.ShouldBe("1 of 2 members changed, as far as the definition shows. A composite has one version, so a new one rebuilds all 2.");
    }

    // ---- Only added event types and their handlers ----

    [Fact]
    public void only_added_event_types_and_their_handlers()
    {
        var comparison = compare(x =>
        {
            x["event:App.OrderNoted"] = "Apply";
            x["code:App.Order:Apply(OrderNoted)"] = "eeeeeeeeeeeeeeee";
        });

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        comparison.DependsOnStoredEvents.ShouldBeTrue();
        comparison.AddedEventTypes.ShouldBe(["App.OrderNoted"]);
        comparison.Advice.ShouldBe(
            "Nothing if the store holds no events of the added types (App.OrderNoted), otherwise re-fold. This check has no database, so it cannot tell which.");
        comparison.Describe().ShouldContain("orders (version 1): Nothing or Re-fold");
    }

    [Fact]
    public void a_store_settles_added_event_types_with_what_it_holds()
    {
        var comparison = compare(x => x["event:App.OrderNoted"] = "Apply");

        var none = comparison.WithStoredEvents(false);
        none.Answer.ShouldBe(ProjectionChangeAnswer.Nothing);
        none.DependsOnStoredEvents.ShouldBeFalse();
        none.Advice.ShouldContain("the store holds no events of those types");
        none.Changes.ShouldBe(comparison.Changes);

        var some = comparison.WithStoredEvents(true);
        some.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        some.DependsOnStoredEvents.ShouldBeFalse();
        some.Advice.ShouldStartWith("Re-fold:");
    }

    [Fact]
    public void with_stored_events_leaves_another_answer_alone()
    {
        var comparison = compare(x => x["document.member:Total"] = "int");

        comparison.WithStoredEvents(false).ShouldBeSameAs(comparison);
    }

    [Fact]
    public void an_identity_rule_for_an_added_event_type_is_part_of_the_addition()
    {
        var comparison = compare(x =>
        {
            x["event:App.OrderNoted"] = "Apply";
            x["identity.rule:App.OrderNoted"] = "Identity";
            x["code:App.Order:Apply(OrderNoted)"] = "eeeeeeeeeeeeeeee";
        });

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        comparison.DependsOnStoredEvents.ShouldBeTrue();
    }

    [Fact]
    public void an_added_event_type_with_a_changed_constructor_is_a_refold()
    {
        // The Identity<T>() lambda is in the class's constructor, so the class hash moves with it
        var comparison = compare(x =>
        {
            x["event:App.OrderNoted"] = "Apply";
            x["identity.rule:App.OrderNoted"] = "Identity";
            x["code:App.OrderProjection:class"] = "ffffffffffffffff";
        });

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        comparison.DependsOnStoredEvents.ShouldBeFalse();
        comparison.Advice.ShouldStartWith("Re-fold if behaviour changed");
    }

    // ---- Document members added, plus changed handlers, nothing removed ----

    [Fact]
    public void members_added_with_changed_handlers_and_nothing_removed()
    {
        var comparison = compare(x =>
        {
            x["document.member:Carrier"] = "string";
            x["code:App.Order:Apply(OrderShipped)"] = "1111111111111111";
            x["code:App.Order:class"] = "2222222222222222";
        });

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.BackfillMember);
        comparison.AddedMembers.ShouldBe(["Carrier"]);
        comparison.Advice.ShouldStartWith("Backfill a member: Carrier added, nothing removed.");
        comparison.Advice.ShouldContain("code:App.Order:Apply(OrderShipped)");
        comparison.Advice.ShouldContain("This is advice: the check cannot tell whether the changed handlers only set the new member.");

        // Until marten#5632 ships
        comparison.Advice.ShouldContain("re-fold the projection or bump its version");
        comparison.Advice.ShouldContain("marten#5632");
        ProjectionDefinitionComparison.Label(comparison.Answer).ShouldBe("Backfill a member");
    }

    [Fact]
    public void a_member_added_and_nothing_else()
    {
        compare(x => x["document.member:Carrier"] = "string").Answer.ShouldBe(ProjectionChangeAnswer.BackfillMember);
    }

    [Fact]
    public void a_member_added_and_one_removed_is_a_refold()
    {
        var comparison = compare(x =>
        {
            x["document.member:Carrier"] = "string";
            x.Remove("document.member:Total");
        });

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
    }

    // ---- Handler bodies or the class component changed, structure the same ----

    [Theory]
    [InlineData("code:App.Order:Apply(OrderShipped)")]
    [InlineData("code:App.Order:class")]
    [InlineData("code:App.OrderProjection:class")]
    public void a_handler_body_or_the_class_changed_and_the_structure_is_the_same(string key)
    {
        var comparison = compare(x => x[key] = "9999999999999999");

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        comparison.DependsOnStoredEvents.ShouldBeFalse();
        comparison.Changes.Single().Key.ShouldBe(key);
        comparison.Changes.Single().Kind.ShouldBe(ComponentChangeKind.Changed);

        // It cannot tell a refactor from a behaviour change, and says so
        comparison.Advice.ShouldStartWith("Re-fold if behaviour changed:");
        comparison.Advice.ShouldContain("cannot tell a refactor from a change in behaviour");
        comparison.Advice.ShouldContain("a rename trips it too");
    }

    [Fact]
    public void a_handler_overload_added_for_an_event_type_already_handled()
    {
        var comparison = compare(x => x["code:App.Order:Apply(IEvent<OrderShipped>)"] = "9999999999999999");

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        comparison.Advice.ShouldStartWith("Re-fold if behaviour changed:");
    }

    // ---- Document member removed or renamed ----

    [Fact]
    public void a_document_member_removed()
    {
        var comparison = compare(x => x.Remove("document.member:Total"));

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        comparison.Advice.ShouldBe(
            "Re-fold: document.member:Total removed or renamed. Stored documents still carry the old member until they are folded again. Old JSON still reads.");
    }

    [Fact]
    public void a_document_member_renamed()
    {
        var comparison = compare(x =>
        {
            x.Remove("document.member:Total");
            x["document.member:Amount"] = "decimal";
        });

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        comparison.Changes.Select(x => x.Kind).ShouldBe([ComponentChangeKind.Added, ComponentChangeKind.Removed]);
    }

    // ---- Structure that affects every document ----

    public static TheoryData<string, string, string?> StructuralChanges => new()
    {
        { "a document member's type changed", "document.member:Total", "int" },
        { "the identity type changed", "identity", "string" },
        { "the document type changed", "document", "App.OrderView" },
        { "the kind of projection changed", "kind", "SingleStreamProjection" },
        { "an identity rule changed in kind", "identity.rule:App.OrderPlaced", "IdentityFromStream" },
        { "an identity rule removed", "identity.rule:App.OrderPlaced", null },
        { "an identity rule added for an event type already handled", "identity.rule:App.OrderShipped", "Identity" },
        { "a tag rule added", "identity.rule:tag:App.CustomerId", "IdentityFromTag" },
        { "a handled event type removed", "event:App.OrderShipped", null },
        { "a kind of handler removed", "event:App.OrderShipped", "Apply" },
        { "a stream type filter added", "filter.streamType", "App.Order" }
    };

    [Theory]
    [MemberData(nameof(StructuralChanges))]
    public void a_structural_change_that_affects_every_document(string what, string key, string? value)
    {
        var comparison = compare(x =>
        {
            if (value == null) x.Remove(key);
            else x[key] = value;
        });

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.NewVersion, what);
        comparison.Advice.ShouldStartWith("New version, or a rebuild in place: " + key);
        comparison.Advice.ShouldContain("That much is exact.");
        comparison.Advice.ShouldContain("deployment choice");
    }

    [Fact]
    public void a_kind_of_handler_added_for_an_event_type_already_handled_is_a_refold()
    {
        var comparison = compare(x => x["event:App.OrderPlaced"] = "Apply,Create");

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        comparison.DependsOnStoredEvents.ShouldBeFalse();
    }

    [Fact]
    public void a_structural_change_wins_over_everything_beside_it()
    {
        var comparison = compare(x =>
        {
            x["document.member:Carrier"] = "string";
            x["code:App.Order:class"] = "9999999999999999";
            x["event:App.OrderNoted"] = "Apply";
            x["identity"] = "string";
        });

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.NewVersion);
        comparison.Changes.Count.ShouldBe(4);
    }

    [Theory]
    [InlineData("filter.includeArchived", "true")]
    [InlineData("table.column:total", "numeric")]
    public void which_events_are_read_and_a_component_this_version_does_not_know_are_a_refold(string key, string value)
    {
        compare(x => x[key] = value).Answer.ShouldBe(ProjectionChangeAnswer.Refold);
    }

    [Fact]
    public void from_some_event_types_to_every_event_type_and_back()
    {
        compare(x => x["events"] = "all").Answer.ShouldBe(ProjectionChangeAnswer.Refold);

        ProjectionDefinitionComparison.Compare(definition(x => x["events"] = "all"), definition())
            .Answer.ShouldBe(ProjectionChangeAnswer.NewVersion);
    }

    // ---- Code half missing on either side ----

    [Fact]
    public void the_code_half_is_missing_now_and_the_structure_is_the_same()
    {
        var comparison = ProjectionDefinitionComparison.Compare(definition(),
            definition(code: ProjectionCodeVisibility.NotVisible));

        // Not a silent pass: the definitions differ, and the comparison says it could not look
        comparison.Status.ShouldBe(ProjectionDefinitionStatus.Changed);
        comparison.IsSame.ShouldBeFalse();
        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Unknown);
        comparison.CodeCompared.ShouldBeFalse();
        comparison.Changes.ShouldBeEmpty();
        comparison.Notes.Single().ShouldStartWith("Code not compared: the definition now has no code hashes.");
        comparison.Notes.Single().ShouldContain("App.Order was not seen by the source generator");
        comparison.Advice.ShouldContain("Whether the code changed is unknown");
    }

    [Fact]
    public void the_code_half_is_missing_before_and_the_structure_changed()
    {
        var comparison = ProjectionDefinitionComparison.Compare(definition(code: ProjectionCodeVisibility.NotVisible),
            definition(x => x.Remove("document.member:Total")));

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        comparison.CodeCompared.ShouldBeFalse();
        comparison.Changes.Single().Key.ShouldBe("document.member:Total");
        comparison.Notes.Single().ShouldStartWith("Code not compared: the earlier definition has no code hashes.");
        comparison.Advice.ShouldContain("The code was not compared, so a changed handler is not in this answer.");
    }

    [Fact]
    public void no_code_on_either_side_is_the_same_and_says_what_it_did_not_see()
    {
        var comparison = ProjectionDefinitionComparison.Compare(definition(code: ProjectionCodeVisibility.NotVisible),
            definition(code: ProjectionCodeVisibility.NotVisible));

        comparison.IsSame.ShouldBeTrue();
        comparison.CodeCompared.ShouldBeFalse();
        comparison.Advice.ShouldBe("The structure is the same. The code was not compared.");
        comparison.Notes.Single().ShouldStartWith("Code not compared: the source generator did not see this projection's code.");
    }

    [Fact]
    public void a_changed_hashing_scheme_is_unknown_and_never_changed()
    {
        var comparison = ProjectionDefinitionComparison.Compare(definition(),
            definition(x =>
            {
                foreach (var key in x.Keys.Where(DefinitionKeys.IsCode).ToArray()) x[key] = "0000000000000000";
            }, scheme: 2));

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Unknown);
        comparison.Changes.ShouldBeEmpty();
        comparison.CodeCompared.ShouldBeFalse();
        comparison.Status.ShouldBe(ProjectionDefinitionStatus.Changed);
        comparison.OnlyTheFormatDiffers.ShouldBeTrue();
        comparison.Advice.ShouldStartWith("Unknown for the code: another version of JasperFx.Events recorded the earlier definition");
        comparison.Notes.Single().ShouldContain("the way of hashing it changed (1 -> 2)");
        comparison.Notes.Single().ShouldContain("That is no change to the projection.");
    }

    [Fact]
    public void code_of_a_class_only_one_definition_has_is_not_compared()
    {
        var comparison = ProjectionDefinitionComparison.Compare(
            definition(x => x.Remove("code:App.OrderProjection:class"), code: ProjectionCodeVisibility.Partial,
                notes: ["App.OrderProjection was not seen by the source generator"]),
            definition(x => x["code:App.Order:class"] = "9999999999999999"));

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        comparison.Changes.Single().Key.ShouldBe("code:App.Order:class");
        comparison.Notes.ShouldContain("The code of App.OrderProjection is in one definition and not in the other, so it was not compared.");
        comparison.Notes.ShouldContain(x => x.StartsWith("Code partly compared:"));
    }

    private static void renameTheClass(Dictionary<string, string> x)
    {
        x.Remove("code:App.OrderProjection:class");
        x["code:App.OrdersProjection:class"] = "eeeeeeeeeeeeeeee";
    }

    [Fact]
    public void a_renamed_projection_class_is_unknown()
    {
        var comparison = compare(renameTheClass);

        comparison.IsSame.ShouldBeFalse();
        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Unknown);
        comparison.Changes.ShouldBeEmpty();
        comparison.Advice.ShouldContain("If only its name changed, nothing is needed");
        comparison.Notes.Count.ShouldBe(2);
        comparison.Describe().ShouldStartWith("orders (version 1): Unknown");
    }

    [Fact]
    public void a_renamed_class_does_not_hide_a_known_change_and_a_harmless_one_does_not_hide_the_rename()
    {
        compare(x =>
        {
            renameTheClass(x);
            x.Remove("document.member:Total");
        }).Answer.ShouldBe(ProjectionChangeAnswer.Refold);

        compare(x =>
        {
            renameTheClass(x);
            x["identity.access"] = "SliceIndex";
        }).Answer.ShouldBe(ProjectionChangeAnswer.Unknown);

        var added = compare(x =>
        {
            renameTheClass(x);
            x["event:App.OrderNoted"] = "Apply";
        });
        added.WithStoredEvents(true).Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        added.WithStoredEvents(false).Answer.ShouldBe(ProjectionChangeAnswer.Unknown);
    }

    // marten#6532: what was recorded for a member of a composite that is registered with services
    [Fact]
    public void an_earlier_definition_that_holds_nothing_is_unknown_and_not_a_change()
    {
        var before = new ProjectionDefinition("orders", 1, 0, ProjectionCodeVisibility.NotVisible,
            ["App.OrderProjection is not an aggregation or event projection the source generator hashes"],
            new Dictionary<string, string> { ["kind"] = "MultiStreamProjection", ["lifecycle"] = "Async" });

        var comparison = ProjectionDefinitionComparison.Compare(before, definition());

        comparison.IsSame.ShouldBeFalse();
        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Unknown);
        comparison.Changes.ShouldBeEmpty();
        comparison.Advice.ShouldContain("holds nothing about this projection");

        // Another kind of projection is a change that can be seen
        ProjectionDefinitionComparison.Compare(before, definition(x => x["kind"] = "SingleStreamProjection")).Answer
            .ShouldBe(ProjectionChangeAnswer.NewVersion);
    }

    [Fact]
    public void a_composite_is_unknown_when_a_member_is_and_nothing_else_needs_more()
    {
        ProjectionDefinition composite(params ProjectionDefinition[] members) => new("reporting", 1, 0,
            ProjectionCodeVisibility.Visible, [],
            new Dictionary<string, string> { ["kind"] = "CompositeProjection" }, members);

        ProjectionDefinition other(string total) => new("totals", 1, 0, ProjectionCodeVisibility.Visible, [],
            new Dictionary<string, string> { ["kind"] = "MultiStreamProjection", ["document.member:Total"] = total });

        ProjectionDefinitionComparison.Compare(composite(definition(), other("int")),
            composite(definition(renameTheClass), other("int"))).Answer.ShouldBe(ProjectionChangeAnswer.Unknown);
        ProjectionDefinitionComparison.Compare(composite(definition(), other("int")),
            composite(definition(renameTheClass), other("long"))).Answer.ShouldBe(ProjectionChangeAnswer.NewVersion);
    }

    // ---- New and removed projections ----

    [Fact]
    public void a_new_projection()
    {
        var comparison = ProjectionDefinitionComparison.Compare(null, definition());

        comparison.Status.ShouldBe(ProjectionDefinitionStatus.Added);
        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Nothing);
        comparison.IsSame.ShouldBeFalse();
        comparison.Describe().ShouldStartWith("orders (version 1): new projection");
    }

    [Fact]
    public void a_removed_projection()
    {
        var comparison = ProjectionDefinitionComparison.Compare(definition(), null);

        comparison.Status.ShouldBe(ProjectionDefinitionStatus.Removed);
        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Nothing);
        comparison.Describe().ShouldStartWith("orders (version 1): removed");
    }

    // ---- Composites ----

    [Fact]
    public void a_composite_needs_what_its_member_needs_most()
    {
        ProjectionDefinition composite(ProjectionDefinition member) => new("reporting", 1, 0,
            ProjectionCodeVisibility.Visible, [],
            new Dictionary<string, string> { ["kind"] = "CompositeProjection", ["composite.stage:1"] = "orders" },
            [member]);

        var comparison = ProjectionDefinitionComparison.Compare(composite(definition()),
            composite(definition(x => x["identity"] = "string")));

        comparison.Status.ShouldBe(ProjectionDefinitionStatus.Changed);
        comparison.Answer.ShouldBe(ProjectionChangeAnswer.NewVersion);
        comparison.Changes.ShouldBeEmpty();
        comparison.Members.Single().Name.ShouldBe("orders");
        comparison.Members.Single().Answer.ShouldBe(ProjectionChangeAnswer.NewVersion);
        comparison.Advice.ShouldContain("Member orders needs the most: New version.");
        comparison.Describe().ShouldContain("  orders (version 1): New version");
    }

    [Fact]
    public void a_member_added_to_a_composite_is_a_refold()
    {
        ProjectionDefinition composite(string stage, params ProjectionDefinition[] members) => new("reporting", 1, 0,
            ProjectionCodeVisibility.Visible, [],
            new Dictionary<string, string> { ["kind"] = "CompositeProjection", ["composite.stage:1"] = stage },
            members);

        var other = new ProjectionDefinition("totals", 1, 0, ProjectionCodeVisibility.Visible, [],
            new Dictionary<string, string> { ["kind"] = "MultiStreamProjection" });

        var comparison = ProjectionDefinitionComparison.Compare(composite("orders", definition()),
            composite("orders,totals", definition(), other));

        comparison.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        comparison.Members.Single().Status.ShouldBe(ProjectionDefinitionStatus.Added);
    }

    // ---- The text ----

    [Fact]
    public void describe_lists_each_changed_component_on_its_own_line()
    {
        var comparison = compare(x =>
        {
            x["code:App.Order:Apply(OrderShipped)"] = "1111111111111111";
            x.Remove("document.member:Total");
            x["document.member:Amount"] = "decimal";
        });

        comparison.Describe().ShouldBe(
            """
            orders (version 1): Re-fold
              changed  code:App.Order:Apply(OrderShipped): bbbbbbbbbbbbbbbb -> 1111111111111111
              added    document.member:Amount = decimal
              removed  document.member:Total (was decimal)
              Re-fold: document.member:Total removed or renamed. Stored documents still carry the old member until they are folded again. Old JSON still reads.
              Recommendation: A new version or a rebuild.
            """.ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("code:App.Order:Apply(OrderShipped)", "App.Order", "Apply(OrderShipped)")]
    [InlineData("code:App.Order:class", "App.Order", "class")]
    [InlineData("code:App.Outer.Inner<App.A, System.Guid>:Apply(IEvent<A>, Inner<A, Guid>)", "App.Outer.Inner<App.A, System.Guid>", "Apply(IEvent<A>, Inner<A, Guid>)")]
    public void a_code_key_splits_into_its_owner_and_its_component(string key, string owner, string component)
    {
        DefinitionKeys.IsCode(key).ShouldBeTrue();
        DefinitionKeys.CodeOwner(key).ShouldBe(owner);
        DefinitionKeys.CodeComponent(key).ShouldBe(component);
    }
}
