using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling;

/// <summary>
/// jasperfx#1307 — Example Mapping on the slice: rules declared on the model, the rule a specification claims,
/// the join by text and the hotspots it raises, questions, and the per-rule reading.
/// </summary>
public class ExampleMappingTests
{
    private const string Balance = "Cannot withdraw more than the balance";
    private const string Frozen = "A frozen account refuses every withdrawal";
    private const string Limit = "A daily limit applies";

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static readonly JsonSerializerOptions CritterWatchWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static IEnumerable<object[]> Options() =>
    [
        [CritterWatchWire],
        [new JsonSerializerOptions()],
    ];

    private static EventModelSliceDescriptor declared(params string[] rules)
        => EventModelSliceDescriptor.Named("WithdrawFunds") with
        {
            Provenance = EventModelProvenance.Declared,
            CommandType = T<WithdrawFunds>(),
            Rules = rules.Select(x => new RuleDescriptor(x)).ToList(),
        };

    private static SpecificationDescriptor claiming(string identity, string? rule)
        => new(identity) { Rule = rule };

    // ---- the builder ----------------------------------------------------------------------------

    [Fact]
    public void rules_are_declared_on_the_slice_once_each_in_order()
    {
        var model = new EventModelBuilder();
        model.Command<WithdrawFunds>()
            .Rule(Balance)
            .Rule($"  {Balance} ")
            .Rule(Frozen);

        var slice = model.BuildSlices().Single();

        slice.Rules.ShouldBe([new RuleDescriptor(Balance), new RuleDescriptor(Frozen)]);
        // unstamped straight from the definition: a rule's rung is its slice's, and an unattributed slice is Declared
        slice.Rules.ShouldAllBe(x => x.Provenance == null);
        slice.ProvenanceOf(slice.Rules[0]).ShouldBe(EventModelProvenance.Declared);
        slice.WithProvenance(EventModelProvenance.Specified).ProvenanceOf(slice.Rules[0]).ShouldBe(EventModelProvenance.Specified);
        slice.Hotspots.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void a_rule_or_a_question_needs_text(string text)
    {
        var model = new EventModelBuilder();
        Should.Throw<ArgumentException>(() => model.Command<WithdrawFunds>().Rule(text));
        Should.Throw<ArgumentException>(() => model.Command<WithdrawFunds>().Question(text));
    }

    [Fact]
    public void a_question_is_a_prose_hotspot_marked_as_a_question()
    {
        var model = new EventModelBuilder();
        model.Command<WithdrawFunds>()
            .Hotspot("Overdraft fees are out of scope for now")
            .Question("Does a pending deposit count toward the balance?")
            .Question(" Does a pending deposit count toward the balance? ")
            .Question("Who can lift a freeze?");

        var slice = model.BuildSlices().Single();

        slice.Hotspots.Count.ShouldBe(3);
        slice.Hotspots.ShouldAllBe(x => x.Origin == HotspotOrigin.Prose);
        slice.Hotspots.Select(x => x.IsQuestion).ShouldBe([false, true, true]);
        slice.Hotspots[1].ShouldBe(HotspotDescriptor.Question("Does a pending deposit count toward the balance?"));
        slice.ExampleMap.Questions.ShouldBe(["Does a pending deposit count toward the balance?", "Who can lift a freeze?"]);

        // a stored hotspot, so it is on the rendering contract like every other one: a viewer that knows
        // nothing of questions still draws the sticky
        slice.Elements.Count(x => x.Kind == EventModelElementKind.Hotspot).ShouldBe(3);
        slice.Elements.ShouldContain(x => x.Kind == EventModelElementKind.Hotspot && x.Label == "Who can lift a freeze?");
    }

    [Fact]
    public void a_question_and_a_note_with_the_same_text_are_different_hotspots_to_equality()
    {
        HotspotDescriptor.Question("Why?").ShouldNotBe(HotspotDescriptor.Prose("Why?"));
        HotspotDescriptor.Question("Why?").ShouldBe(HotspotDescriptor.Question("Why?"));
        HotspotDescriptor.Question("Why?").GetHashCode().ShouldBe(HotspotDescriptor.Question("Why?").GetHashCode());
        HotspotDescriptor.UnclaimedRule("a").ShouldBe(HotspotDescriptor.UnclaimedRule("a"));
        (HotspotDescriptor.UnclaimedRule("a") with { Rule = "b" }).ShouldNotBe(HotspotDescriptor.UnclaimedRule("a"));
        HotspotDescriptor.Prose("Why?").IsQuestion.ShouldBeFalse();
    }

    // ---- the rule a specification claims --------------------------------------------------------

    [Fact]
    public void a_specification_claims_a_rule_without_a_body()
    {
        var specification = new SpecificationDescriptor("Withdraw Funds/Refuses an overdraft") { Rule = $" {Balance} " };

        specification.Rule.ShouldBe(Balance);
        specification.ClaimedRule.ShouldBe(Balance);
        specification.Body.ShouldBeNull();
    }

    [Fact]
    public void a_body_s_rule_is_the_claim_when_the_binding_states_none()
    {
        var specification = new SpecificationDescriptor("Withdraw Funds/Refuses an overdraft")
        {
            Body = new SpecificationBody { Rule = $"{Balance}  " },
        };

        specification.Rule.ShouldBeNull();
        specification.ClaimedRule.ShouldBe(Balance);
    }

    [Fact]
    public void the_binding_s_rule_wins_over_the_body_s_and_the_body_reads_back_in_agreement()
    {
        var specification = new SpecificationDescriptor("Withdraw Funds/Refuses an overdraft")
        {
            Body = new SpecificationBody { Rule = "An older wording of the rule", Note = "kept" },
            Rule = Balance,
        };

        specification.ClaimedRule.ShouldBe(Balance);
        var body = specification.Body.ShouldNotBeNull();
        body.Rule.ShouldBe(Balance);
        body.Note.ShouldBe("kept");

        // and so does the wire, for a reader that only knows body.rule
        var json = JsonSerializer.Serialize(specification, CritterWatchWire);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("rule").GetString().ShouldBe(Balance);
        doc.RootElement.GetProperty("body").GetProperty("rule").GetString().ShouldBe(Balance);
        doc.RootElement.TryGetProperty("claimedRule", out _).ShouldBeFalse();

        var back = JsonSerializer.Deserialize<SpecificationDescriptor>(json, CritterWatchWire)!;
        back.ClaimedRule.ShouldBe(Balance);
        back.Body!.Rule.ShouldBe(Balance);
    }

    [Fact]
    public void a_blank_rule_claims_nothing()
    {
        new SpecificationDescriptor("a/b") { Rule = "  " }.Rule.ShouldBeNull();
        new SpecificationDescriptor("a/b") { Rule = "  " }.ClaimedRule.ShouldBeNull();
        new SpecificationDescriptor("a/b") { Body = new SpecificationBody { Rule = " " } }.ClaimedRule.ShouldBeNull();
        new SpecificationDescriptor("a/b").ClaimedRule.ShouldBeNull();
    }

    [Fact]
    public void an_agreeing_body_is_not_copied()
    {
        var body = new SpecificationBody { Rule = Balance };
        new SpecificationDescriptor("a/b") { Body = body, Rule = Balance }.Body.ShouldBeSameAs(body);
        new SpecificationDescriptor("a/b") { Body = body }.Body.ShouldBeSameAs(body);
    }

    // ---- the wire -------------------------------------------------------------------------------

    private static EventModelSliceDescriptor mapped() => declared(Balance, Frozen) with
    {
        Hotspots = [HotspotDescriptor.Question("Who can lift a freeze?"), HotspotDescriptor.Prose("Fees are out of scope")],
        Specifications =
        [
            claiming("Withdraw Funds/Refuses an overdraft", Balance),
            new SpecificationDescriptor("Withdraw Funds/Allows the whole balance") { Body = new SpecificationBody { Rule = Balance } },
            claiming("Withdraw Funds/Applies the daily limit", Limit),
            claiming("Withdraw Funds/Withdraws", null),
        ],
    };

    [Theory]
    [MemberData(nameof(Options))]
    public void rules_claims_and_questions_round_trip(JsonSerializerOptions options)
    {
        var slice = mapped();

        var json = JsonSerializer.Serialize(slice, options);
        var back = JsonSerializer.Deserialize<EventModelSliceDescriptor>(json, options)!;

        back.Rules.ShouldBe(slice.Rules);
        back.Hotspots.ShouldBe(slice.Hotspots);
        back.Hotspots[0].IsQuestion.ShouldBeTrue();
        back.Specifications.Select(x => x.Rule).ShouldBe([Balance, null, Limit, null]);
        back.Specifications.Select(x => x.ClaimedRule).ShouldBe([Balance, Balance, Limit, null]);

        // the computed reading comes back the same, recomputed from the members that did travel
        back.ExampleMap.ShouldBe(slice.ExampleMap);
        back.RuleHotspots.ShouldBe(slice.RuleHotspots);
        JsonSerializer.Serialize(back, options).ShouldBe(json);
    }

    [Fact]
    public void the_critterwatch_wire_carries_the_rules_and_the_reading()
    {
        var json = JsonSerializer.Serialize(mapped(), CritterWatchWire);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var rules = root.GetProperty("rules");
        rules.GetArrayLength().ShouldBe(2);
        rules[0].GetProperty("text").GetString().ShouldBe(Balance);
        rules[0].GetProperty("provenance").ValueKind.ShouldBe(JsonValueKind.Null);

        root.GetProperty("hotspots")[0].GetProperty("origin").GetString().ShouldBe("prose");
        root.GetProperty("hotspots")[0].GetProperty("isQuestion").GetBoolean().ShouldBeTrue();
        root.GetProperty("hotspots")[1].GetProperty("isQuestion").GetBoolean().ShouldBeFalse();

        var map = root.GetProperty("exampleMap");
        var first = map.GetProperty("rules")[0];
        first.GetProperty("text").GetString().ShouldBe(Balance);
        first.GetProperty("declared").GetBoolean().ShouldBeTrue();
        first.GetProperty("provenance").GetString().ShouldBe("declared");
        first.GetProperty("hasExamples").GetBoolean().ShouldBeTrue();
        first.GetProperty("specifications").EnumerateArray().Select(x => x.GetString())
            .ShouldBe(["Withdraw Funds/Refuses an overdraft", "Withdraw Funds/Allows the whole balance"]);
        map.GetProperty("specificationsWithoutRule")[0].GetString().ShouldBe("Withdraw Funds/Withdraws");
        map.GetProperty("questions")[0].GetString().ShouldBe("Who can lift a freeze?");
        map.GetProperty("isSplitCandidate").GetBoolean().ShouldBeFalse();

        var hotspots = root.GetProperty("ruleHotspots");
        hotspots.EnumerateArray().Select(x => x.GetProperty("origin").GetString()).ShouldBe(["unclaimedRule", "undeclaredRule"]);
        hotspots[0].GetProperty("role").ValueKind.ShouldBe(JsonValueKind.Null);
        hotspots[0].GetProperty("sliceName").GetString().ShouldBe("WithdrawFunds");
        hotspots[0].GetProperty("rule").GetString().ShouldBe(Frozen);
        hotspots[1].GetProperty("rule").GetString().ShouldBe(Limit);
    }

    [Theory]
    [MemberData(nameof(Options))]
    public void a_payload_from_before_rules_reads_as_a_slice_with_none(JsonSerializerOptions options)
    {
        // What 3.18 wrote: no rules member, hotspots with no isQuestion, specifications with no rule
        var older = EventModelSliceDescriptor.Named("WithdrawFunds") with
        {
            Hotspots = [HotspotDescriptor.Prose("Fees are out of scope")],
            Specifications = [new SpecificationDescriptor("Withdraw Funds/Withdraws")],
        };

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(older, options));
        var stripped = strip(doc.RootElement, "rules", "Rules", "exampleMap", "ExampleMap", "ruleHotspots", "RuleHotspots",
            "isQuestion", "IsQuestion", "rule", "Rule");
        stripped.ShouldNotContain("ules\"");
        stripped.ShouldNotContain("uestion\"");

        var back = JsonSerializer.Deserialize<EventModelSliceDescriptor>(stripped, options)!;

        back.Rules.ShouldBeEmpty();
        back.Hotspots.ShouldHaveSingleItem().IsQuestion.ShouldBeFalse();
        back.Specifications.ShouldHaveSingleItem().ClaimedRule.ShouldBeNull();
        back.RuleHotspots.ShouldBeEmpty();
        back.ExampleMap.IsEmpty.ShouldBeTrue();
        back.ExampleMap.Rules.ShouldBeEmpty();
        back.ExampleMap.SpecificationsWithoutRule.ShouldBe(["Withdraw Funds/Withdraws"]);
    }

    [Fact]
    public void a_payload_whose_reading_disagrees_with_its_rules_has_it_ignored_and_recomputed()
    {
        const string json = """
            {
              "name": "WithdrawFunds",
              "rules": [ { "text": "Cannot withdraw more than the balance" } ],
              "exampleMap": { "rules": [ { "text": "Something else", "declared": true, "specifications": [ "a/b" ] } ], "specificationsWithoutRule": [], "questions": [ "?" ] },
              "ruleHotspots": []
            }
            """;

        var slice = JsonSerializer.Deserialize<EventModelSliceDescriptor>(json, CritterWatchWire)!;

        slice.ExampleMap.Rules.ShouldHaveSingleItem().Text.ShouldBe(Balance);
        slice.ExampleMap.Questions.ShouldBeEmpty();
        slice.RuleHotspots.ShouldHaveSingleItem().Origin.ShouldBe(HotspotOrigin.UnclaimedRule);
    }

    [Fact]
    public void the_reading_types_tolerate_null_lists()
    {
        var map = new ExampleMapDescriptor(null!, null!, null!);
        map.Rules.ShouldBeEmpty();
        map.SpecificationsWithoutRule.ShouldBeEmpty();
        map.Questions.ShouldBeEmpty();
        new ExampleMapRule("r", null!).Specifications.ShouldBeEmpty();
    }

    // Writes the element back without the named members, at any depth: the payload an older producer sends
    private static string strip(JsonElement element, params string[] members)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            write(element);

            void write(JsonElement current)
            {
                switch (current.ValueKind)
                {
                    case JsonValueKind.Object:
                        writer.WriteStartObject();
                        foreach (var property in current.EnumerateObject())
                        {
                            if (members.Contains(property.Name)) continue;
                            writer.WritePropertyName(property.Name);
                            write(property.Value);
                        }

                        writer.WriteEndObject();
                        break;
                    case JsonValueKind.Array:
                        writer.WriteStartArray();
                        foreach (var item in current.EnumerateArray()) write(item);
                        writer.WriteEndArray();
                        break;
                    default:
                        current.WriteTo(writer);
                        break;
                }
            }
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    // ---- the per-rule reading -------------------------------------------------------------------

    [Fact]
    public void specifications_are_grouped_under_the_rule_they_claim()
    {
        var map = mapped().ExampleMap;

        map.Rules.Select(x => x.Text).ShouldBe([Balance, Frozen, Limit]);
        map.Rules.Select(x => x.Declared).ShouldBe([true, true, false]);
        map.Rules[0].Specifications.ShouldBe(["Withdraw Funds/Refuses an overdraft", "Withdraw Funds/Allows the whole balance"]);
        map.Rules[1].Specifications.ShouldBeEmpty();
        map.Rules[1].HasExamples.ShouldBeFalse();
        map.Rules[2].Specifications.ShouldBe(["Withdraw Funds/Applies the daily limit"]);
        map.SpecificationsWithoutRule.ShouldBe(["Withdraw Funds/Withdraws"]);
        map.Questions.ShouldBe(["Who can lift a freeze?"]);
        map.IsEmpty.ShouldBeFalse();

        map.RuleOf("Withdraw Funds/Allows the whole balance")!.Text.ShouldBe(Balance);
        map.RuleOf("Withdraw Funds/Withdraws").ShouldBeNull();
        map.RuleOf("no such/spec").ShouldBeNull();
    }

    [Fact]
    public void the_reading_says_which_rung_each_rule_comes_from()
    {
        var linked = EventModelSpecifications.Link(new EventModelDescriptor("Bank", [declared(Balance)]),
        [
            new SpecificationBindingDescriptor("Withdraw Funds/Applies the daily limit") { CommandType = T<WithdrawFunds>(), Rule = Limit },
        ]);

        var rules = linked.Slices.Single().ExampleMap.Rules;

        rules.Select(x => (x.Text, x.Declared, x.Provenance)).ShouldBe([
            (Balance, true, EventModelProvenance.Declared),
            (Limit, false, EventModelProvenance.Specified),
        ]);
    }

    [Fact]
    public void a_slice_with_nothing_said_has_the_empty_reading()
    {
        var slice = EventModelSliceDescriptor.Named("WithdrawFunds");

        slice.ExampleMap.ShouldBeSameAs(ExampleMapDescriptor.Empty);
        slice.ExampleMap.IsEmpty.ShouldBeTrue();
        slice.ExampleMap.IsSplitCandidate.ShouldBeFalse();
        slice.RuleHotspots.ShouldBeEmpty();
    }

    [Fact]
    public void many_rules_flag_the_slice_as_a_split_candidate_without_raising_a_hotspot()
    {
        ExampleMapDescriptor.SplitCandidateRuleCount.ShouldBe(5);

        var four = declared("one", "two", "three", "four");
        var five = declared("one", "two", "three", "four", "five");

        four.ExampleMap.IsSplitCandidate.ShouldBeFalse();
        five.ExampleMap.IsSplitCandidate.ShouldBeTrue();

        // a flag, not a hotspot: the only hotspots are the five rules with no example
        five.Hotspots.ShouldBeEmpty();
        five.RuleHotspots.ShouldAllBe(x => x.Origin == HotspotOrigin.UnclaimedRule);
        five.RuleHotspots.Count.ShouldBe(5);

        // a rule only a specification claims counts: it is a rule of the slice all the same
        (four with { Specifications = [claiming("a/b", "five")] }).ExampleMap.IsSplitCandidate.ShouldBeTrue();
    }

    [Fact]
    public void the_reading_has_value_equality()
    {
        mapped().ExampleMap.ShouldBe(mapped().ExampleMap);
        mapped().ExampleMap.GetHashCode().ShouldBe(mapped().ExampleMap.GetHashCode());
        mapped().ExampleMap.ShouldNotBe(declared(Balance).ExampleMap);
        new ExampleMapRule(Balance, ["a/b"]).ShouldBe(new ExampleMapRule(Balance, ["a/b"]));
        new ExampleMapRule(Balance, ["a/b"]).ShouldNotBe(new ExampleMapRule(Balance, ["a/c"]));
        new ExampleMapRule(Balance, ["a/b"]) { Declared = true }.ShouldNotBe(new ExampleMapRule(Balance, ["a/b"]));
    }

    [Fact]
    public void rules_match_by_text_once_trimmed_and_nothing_looser()
    {
        RuleDescriptor.SameText(Balance, $"  {Balance}\t").ShouldBeTrue();
        RuleDescriptor.SameText(Balance, Balance.ToLowerInvariant()).ShouldBeFalse();
        RuleDescriptor.SameText(Balance, "Cannot withdraw more than the  balance").ShouldBeFalse();
        RuleDescriptor.SameText(null, null).ShouldBeFalse();
        RuleDescriptor.SameText(" ", "").ShouldBeFalse();
        RuleDescriptor.Normalize("  ").ShouldBeNull();
        new RuleDescriptor(Balance).ToString().ShouldBe(Balance);
    }

    // ---- the hotspots ---------------------------------------------------------------------------

    [Fact]
    public void a_declared_rule_no_specification_claims_is_a_hotspot()
    {
        var slice = declared(Balance, Frozen) with { Specifications = [claiming("Withdraw Funds/Refuses an overdraft", Balance)] };

        var hotspot = slice.RuleHotspots.ShouldHaveSingleItem();
        hotspot.Origin.ShouldBe(HotspotOrigin.UnclaimedRule);
        hotspot.Role.ShouldBeNull();
        hotspot.SliceName.ShouldBe("WithdrawFunds");
        hotspot.SpecificationIdentity.ShouldBeNull();
        // the structured form: a viewer marks the rule by this, never by reading the sentence
        hotspot.Rule.ShouldBe(Frozen);
        hotspot.Text.ShouldBe($"The rule '{Frozen}' has no example: no specification claims it");
    }

    [Fact]
    public void a_rule_is_claimed_by_a_pending_specification_or_through_a_body_just_the_same()
    {
        var slice = declared(Balance, Frozen) with
        {
            Specifications =
            [
                new SpecificationDescriptor("Withdraw Funds/Refuses an overdraft")
                {
                    Body = new SpecificationBody { Rule = Balance, Status = SpecificationStatus.Pending },
                },
                claiming("Withdraw Funds/Refuses when frozen", Frozen),
            ],
        };

        slice.RuleHotspots.ShouldBeEmpty();
    }

    [Fact]
    public void a_rule_a_specification_claims_that_the_slice_does_not_declare_is_a_hotspot_which_catches_a_typo()
    {
        const string typo = "Cannot withdraw more then the balance";
        var slice = declared(Balance) with
        {
            Specifications =
            [
                claiming("Withdraw Funds/Refuses an overdraft", typo),
                claiming("Withdraw Funds/Refuses a larger overdraft", typo),
            ],
        };

        slice.RuleHotspots.Select(x => x.Origin).ShouldBe([HotspotOrigin.UnclaimedRule, HotspotOrigin.UndeclaredRule]);

        // one per rule, naming the first specification that claims it
        var undeclared = slice.RuleHotspots[1];
        undeclared.SliceName.ShouldBe("WithdrawFunds");
        undeclared.SpecificationIdentity.ShouldBe("Withdraw Funds/Refuses an overdraft");
        undeclared.Rule.ShouldBe(typo);
        undeclared.Text.ShouldBe(
            $"A specification claims the rule '{typo}', which the slice does not declare. Declare it with Rule(\"{typo}\"), or correct the claim");
    }

    [Fact]
    public void a_slice_that_declares_no_rules_raises_nothing_for_a_claim()
    {
        var slice = EventModelSliceDescriptor.Named("WithdrawFunds") with
        {
            Provenance = EventModelProvenance.Derived,
            Specifications = [claiming("Withdraw Funds/Refuses an overdraft", Balance)],
        };

        slice.RuleHotspots.ShouldBeEmpty();

        // the claim is still read: the rule is on the map, marked as not declared
        var rule = slice.ExampleMap.Rules.ShouldHaveSingleItem();
        rule.Text.ShouldBe(Balance);
        rule.Declared.ShouldBeFalse();
    }

    [Fact]
    public void rule_hotspots_are_computed_so_they_are_neither_stored_nor_drawn_as_stickies()
    {
        var slice = declared(Balance, Frozen) with { Specifications = [claiming("a/b", Limit)] };

        slice.RuleHotspots.Count.ShouldBe(3);
        slice.Hotspots.ShouldBeEmpty();
        slice.Elements.ShouldNotContain(x => x.Kind == EventModelElementKind.Hotspot);

        // and they go when the model is fixed
        var corrected = slice with
        {
            Specifications = [claiming("a/b", Balance), claiming("a/c", Frozen)],
        };
        corrected.RuleHotspots.ShouldBeEmpty();
    }

    [Fact]
    public void the_factories_can_be_used_by_a_source_that_knows_the_specification()
    {
        var hotspot = HotspotDescriptor.UndeclaredRule(Limit, "Withdraw Funds/Applies the daily limit");

        hotspot.Origin.ShouldBe(HotspotOrigin.UndeclaredRule);
        hotspot.SpecificationIdentity.ShouldBe("Withdraw Funds/Applies the daily limit");
        hotspot.Text.ShouldContain($"Rule(\"{Limit}\")");
        HotspotDescriptor.UnclaimedRule(Limit).Origin.ShouldBe(HotspotOrigin.UnclaimedRule);
        HotspotDescriptor.Question("Why?").Origin.ShouldBe(HotspotOrigin.Prose);
    }

    [Fact]
    public void the_new_origins_are_appended_and_no_role_is_added()
    {
        // No role for rules: a role is a dictionary key in ClaimedBy, and an older consumer cannot read a key it
        // has no member for. A rule carries its own rung instead (RuleDescriptor.Provenance).
        Enum.GetValues<EventModelRole>().Max().ShouldBe(EventModelRole.ReadKeys);
        ((int)EventModelRole.Fields).ShouldBe(36);

        ((int)HotspotOrigin.IncompleteInformation).ShouldBe(8);
        ((int)HotspotOrigin.UndeclaredRule).ShouldBe(9);
        ((int)HotspotOrigin.UnclaimedRule).ShouldBe(10);
    }

    // ---- the merge ------------------------------------------------------------------------------

    [Fact]
    public void rules_union_by_text_on_one_rung()
    {
        var first = declared(Balance, Frozen);
        var second = declared($" {Frozen}", Limit);

        var merged = first.Merge(second);

        merged.Rules.Select(x => x.Text).ShouldBe([Balance, Frozen, Limit]);
        // a merge stamps every rule with the rung that stated it
        merged.Rules.ShouldAllBe(x => x.Provenance == EventModelProvenance.Declared);
        // and that is the only place a rule's rung is recorded: the one role claimed here is the command's
        merged.ClaimedBy.Keys.ShouldBe([EventModelRole.CommandType]);
        merged.Hotspots.ShouldBeEmpty();
    }

    [Fact]
    public void rules_union_by_text_across_rungs_and_each_keeps_the_rung_that_stated_it()
    {
        var model = declared(Balance, Frozen);
        var specified = EventModelSliceDescriptor.Named("WithdrawFunds") with
        {
            Provenance = EventModelProvenance.Specified,
            Rules = [new RuleDescriptor(Frozen), new RuleDescriptor(Limit)],
        };

        foreach (var merged in new[] { model.Merge(specified), specified.Merge(model) })
        {
            merged.Rules.Select(x => x.Text).ShouldBe([Balance, Frozen, Limit], ignoreOrder: true);
            merged.Rules.Single(x => x.Text == Balance).Provenance.ShouldBe(EventModelProvenance.Declared);
            // stated on both rungs: the higher one, as the ladder has it
            merged.Rules.Single(x => x.Text == Frozen).Provenance.ShouldBe(EventModelProvenance.Specified);
            merged.Rules.Single(x => x.Text == Limit).Provenance.ShouldBe(EventModelProvenance.Specified);
            merged.ProvenanceOf(merged.Rules.Single(x => x.Text == Balance)).ShouldBe(EventModelProvenance.Declared);

            // vocabulary, not competing facts: nothing was lost, so nothing is recorded
            merged.Hotspots.ShouldBeEmpty();
        }
    }

    [Fact]
    public void the_code_takes_nothing_away_from_the_declared_rules()
    {
        var derived = EventModelSliceDescriptor.Named("WithdrawFunds") with
        {
            Provenance = EventModelProvenance.Derived, CommandType = T<WithdrawFunds>(), HandlerType = T<WithdrawFundsHandler>(),
        };

        foreach (var merged in new[] { declared(Balance).Merge(derived), derived.Merge(declared(Balance)) })
        {
            // the slice's summary rung is now the code's, and the rule still says who stated it
            merged.Provenance.ShouldBe(EventModelProvenance.Derived);
            merged.Rules.ShouldBe([new RuleDescriptor(Balance) { Provenance = EventModelProvenance.Declared }]);
            merged.ProvenanceOf(merged.Rules[0]).ShouldBe(EventModelProvenance.Declared);
            merged.ProvenanceFor(EventModelRole.HandlerType).ShouldBe(EventModelProvenance.Derived);
            merged.Hotspots.ShouldBeEmpty();
        }
    }

    [Fact]
    public void the_manifest_join_carries_the_claim_onto_the_specified_rung_and_the_model_reads_by_text()
    {
        var model = new EventModelDescriptor("Bank",
        [
            declared(Balance, Frozen).Merge(EventModelSliceDescriptor.Named("WithdrawFunds") with
            {
                Provenance = EventModelProvenance.Derived, CommandType = T<WithdrawFunds>(), HandlerType = T<WithdrawFundsHandler>(),
            }),
        ]);

        var linked = EventModelSpecifications.Link(model,
        [
            // a claim with no example, a claim beside an example, a claim only in the example, and a typo
            new SpecificationBindingDescriptor("Withdraw Funds/Refuses an overdraft") { CommandType = T<WithdrawFunds>(), Rule = Balance },
            new SpecificationBindingDescriptor("Withdraw Funds/Allows the whole balance")
            {
                CommandType = T<WithdrawFunds>(), Rule = Balance, Body = new SpecificationBody { Rule = "Older wording" },
            },
            new SpecificationBindingDescriptor("Withdraw Funds/Applies the daily limit")
            {
                CommandType = T<WithdrawFunds>(), Body = new SpecificationBody { Rule = Limit },
            },
            new SpecificationBindingDescriptor("Withdraw Funds/Withdraws") { CommandType = T<WithdrawFunds>() },
        ]);

        var slice = linked.Slices.Single();

        slice.ProvenanceFor(EventModelRole.Specifications).ShouldBe(EventModelProvenance.Specified);
        slice.Specifications.Select(x => x.Rule).ShouldBe([Balance, Balance, null, null]);
        slice.Specifications[1].Body!.Rule.ShouldBe(Balance);

        // the join declares nothing: the slice's rules are still the model's
        slice.Rules.Select(x => x.Text).ShouldBe([Balance, Frozen]);
        slice.Rules.ShouldAllBe(x => x.Provenance == EventModelProvenance.Declared);

        var map = slice.ExampleMap;
        map.Rules.Select(x => (x.Text, x.Specifications.Count)).ShouldBe([(Balance, 2), (Frozen, 0), (Limit, 1)]);
        map.SpecificationsWithoutRule.ShouldBe(["Withdraw Funds/Withdraws"]);

        slice.RuleHotspots.Select(x => (x.Origin, x.SpecificationIdentity)).ShouldBe([
            (HotspotOrigin.UnclaimedRule, null),
            (HotspotOrigin.UndeclaredRule, "Withdraw Funds/Applies the daily limit"),
        ]);
        slice.Hotspots.ShouldBeEmpty();
        linked.Hotspots.ShouldBeEmpty();
    }

    [Fact]
    public void linking_again_with_the_claim_corrected_retires_the_hotspot()
    {
        var model = new EventModelDescriptor("Bank", [declared(Balance)]);

        var wrong = EventModelSpecifications.Link(model,
            [new SpecificationBindingDescriptor("Withdraw Funds/Refuses an overdraft") { CommandType = T<WithdrawFunds>(), Rule = "Cannot overdraw" }]);
        wrong.Slices.Single().RuleHotspots.Count.ShouldBe(2);

        var right = EventModelSpecifications.Link(model,
            [new SpecificationBindingDescriptor("Withdraw Funds/Refuses an overdraft") { CommandType = T<WithdrawFunds>(), Rule = Balance }]);
        right.Slices.Single().RuleHotspots.ShouldBeEmpty();
    }

    [Fact]
    public void a_specified_claim_replaces_a_declared_one_for_the_same_specification()
    {
        var imported = declared(Balance, Limit) with
        {
            Specifications = [new SpecificationDescriptor("Withdraw Funds/Refuses an overdraft") { Body = new SpecificationBody { Rule = Limit } }],
        };
        var specified = EventModelSliceDescriptor.Named("WithdrawFunds") with
        {
            Provenance = EventModelProvenance.Specified,
            Specifications = [claiming("Withdraw Funds/Refuses an overdraft", Balance)],
        };

        foreach (var merged in new[] { imported.Merge(specified), specified.Merge(imported) })
        {
            var specification = merged.Specifications.ShouldHaveSingleItem();
            specification.ClaimedRule.ShouldBe(Balance);
            // the declared example is carried, and reads in agreement with the claim that won
            specification.Body.ShouldNotBeNull().Rule.ShouldBe(Balance);
            merged.Hotspots.ShouldBeEmpty();
        }
    }

    [Fact]
    public void an_entry_that_states_neither_a_body_nor_a_rule_takes_the_other_side_s_claim()
    {
        var specified = EventModelSliceDescriptor.Named("WithdrawFunds") with
        {
            Provenance = EventModelProvenance.Specified,
            Specifications = [new SpecificationDescriptor("Withdraw Funds/Refuses an overdraft", [T<WithdrawFunds>()])],
        };

        // carried beside the body, or on its own
        var withBody = declared(Balance) with
        {
            Specifications = [new SpecificationDescriptor("Withdraw Funds/Refuses an overdraft") { Body = new SpecificationBody { Rule = Balance } }],
        };
        var bare = declared(Balance) with { Specifications = [claiming("Withdraw Funds/Refuses an overdraft", Balance)] };

        foreach (var merged in new[] { withBody.Merge(specified), specified.Merge(withBody), bare.Merge(specified), specified.Merge(bare) })
        {
            var specification = merged.Specifications.ShouldHaveSingleItem();
            specification.ClaimedRule.ShouldBe(Balance);
            specification.ResolvedTypes.ShouldBe([T<WithdrawFunds>()]);
            merged.RuleHotspots.ShouldBeEmpty();
        }
    }

    [Fact]
    public void an_entry_with_an_example_of_its_own_keeps_what_that_example_says_about_a_rule()
    {
        // The specification states an example and names no rule; the declared link's claim does not come back
        var specified = EventModelSliceDescriptor.Named("WithdrawFunds") with
        {
            Provenance = EventModelProvenance.Specified,
            Specifications = [new SpecificationDescriptor("Withdraw Funds/Refuses an overdraft") { Body = new SpecificationBody { Note = "as run" } }],
        };
        var imported = declared(Balance) with { Specifications = [claiming("Withdraw Funds/Refuses an overdraft", Balance)] };

        foreach (var merged in new[] { imported.Merge(specified), specified.Merge(imported) })
        {
            merged.Specifications.ShouldHaveSingleItem().ClaimedRule.ShouldBeNull();
            merged.RuleHotspots.ShouldHaveSingleItem().Origin.ShouldBe(HotspotOrigin.UnclaimedRule);
        }
    }

    [Fact]
    public void questions_survive_a_merge_with_the_code_and_the_specs()
    {
        var model = new EventModelBuilder();
        model.Command<WithdrawFunds>().Rule(Balance).Question("Who can lift a freeze?");
        var slice = model.BuildSlices().Single().WithProvenance(EventModelProvenance.Declared);

        var derived = EventModelSliceDescriptor.Named(slice.Name) with
        {
            Provenance = EventModelProvenance.Derived, CommandType = T<WithdrawFunds>(), HandlerType = T<WithdrawFundsHandler>(),
        };

        var linked = EventModelSpecifications.Link(new EventModelDescriptor("Bank", [slice.Merge(derived)]),
            [new SpecificationBindingDescriptor("Withdraw Funds/Refuses an overdraft") { CommandType = T<WithdrawFunds>(), Rule = Balance }]);

        var merged = linked.Slices.Single();
        merged.ExampleMap.Questions.ShouldBe(["Who can lift a freeze?"]);
        merged.Hotspots.ShouldHaveSingleItem().IsQuestion.ShouldBeTrue();
        merged.RuleHotspots.ShouldBeEmpty();
    }

    [Fact]
    public void a_consumer_from_before_rules_meets_no_enum_name_it_does_not_know_in_a_member_it_reads()
    {
        // A declared slice with rules and a question, merged with the code and joined to its specifications:
        // everything this feature can put on the wire.
        var model = new EventModelBuilder();
        model.Command<WithdrawFunds>().Rule(Balance).Rule(Frozen).Question("Who can lift a freeze?");
        var declaredSlice = model.BuildSlices().Single().WithProvenance(EventModelProvenance.Declared);
        var derived = EventModelSliceDescriptor.Named(declaredSlice.Name) with
        {
            Provenance = EventModelProvenance.Derived, CommandType = T<WithdrawFunds>(), HandlerType = T<WithdrawFundsHandler>(),
        };
        var linked = EventModelSpecifications.Link(new EventModelDescriptor("Bank", [declaredSlice.Merge(derived)]),
            [new SpecificationBindingDescriptor("Withdraw Funds/Applies the daily limit") { CommandType = T<WithdrawFunds>(), Rule = Limit }]);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(linked.Slices.Single(), CritterWatchWire));
        var slice = doc.RootElement;

        // System.Text.Json refuses a dictionary key or an enum name it has no member for. What a 3.18 consumer
        // deserializes are the stored members: the roles in claimedBy, and the origins of the stored hotspots.
        string[] rolesBefore =
        [
            "triggerLabel", "triggerType", "triggerKind", "triggerOrigin", "pattern", "commandType", "handlerType",
            "aggregateTypes", "emittedEvents", "publishedMessages", "projectionTypes", "readModelTypes", "externalSystems",
            "hotspots", "specifications", "domain", "consumedEvents", "readsFrom", "chapter", "origin", "startsStream",
            "aggregateDeclaration", "deciderModel", "viewProjection", "aggregateIdentity", "triggeredBy", "eventTags",
            "reads", "untaggedProjections", "rejectionReasons", "tagType", "actor", "externalEvents", "schedule",
            "screen", "description", "fields",
        ];
        slice.GetProperty("claimedBy").EnumerateObject().Select(x => x.Name).ShouldBeSubsetOf(rolesBefore);
        slice.GetProperty("claimedBy").EnumerateObject().ShouldNotBeEmpty();

        var stored = slice.GetProperty("hotspots").EnumerateArray().ToList();
        stored.ShouldHaveSingleItem().GetProperty("origin").GetString().ShouldBe("prose");
        stored.ShouldAllBe(x => x.GetProperty("role").ValueKind == JsonValueKind.Null);

        // The new origins travel only on ruleHotspots, a member that consumer has never heard of and skips whole
        slice.GetProperty("ruleHotspots").EnumerateArray().Select(x => x.GetProperty("origin").GetString())
            .ShouldBe(["unclaimedRule", "unclaimedRule", "undeclaredRule"]);
        slice.GetProperty("rules").EnumerateArray().Select(x => x.GetProperty("provenance").GetString())
            .ShouldBe(["declared", "declared"]);
    }

    public record WithdrawFunds(string AccountId, decimal Amount);

    public class WithdrawFundsHandler;
}
