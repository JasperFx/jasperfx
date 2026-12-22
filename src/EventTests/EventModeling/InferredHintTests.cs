using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling;

/// <summary>
/// jasperfx#1308 — <c>Inferred()</c> marks the hint written just before it as a guess: the markable hints, the
/// refusal when there is none, the descriptor member and its wire, the hotspot and what does and does not clear
/// it, and the merge.
/// </summary>
public class InferredHintTests
{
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

    private static EventModelSliceDescriptor build(Action<EventModelBuilder> configure)
    {
        var model = new EventModelBuilder();
        configure(model);
        return model.BuildSlices().Single();
    }

    private static InferredHintDescriptor hint(EventModelRole role, string value, TypeDescriptor? type = null)
        => new(role, value) { Type = type };

    // ---- each markable hint ---------------------------------------------------------------------

    [Fact]
    public void against_is_markable_by_type_and_by_name()
    {
        build(m => m.Slice("Confirm").Against<Appointment>().Inferred())
            .InferredHints.ShouldBe([hint(EventModelRole.AggregateTypes, "Appointment", T<Appointment>())]);

        build(m => m.Slice("Confirm").Against("Appointment").Inferred())
            .InferredHints.ShouldBe([hint(EventModelRole.AggregateTypes, "Appointment", new TypeDescriptor("Appointment", "Appointment", ""))]);

        build(m => m.Slice("Confirm").UsesAggregate<Appointment>().Inferred())
            .InferredHints.ShouldHaveSingleItem().Role.ShouldBe(EventModelRole.AggregateTypes);
    }

    [Fact]
    public void starts_stream_is_markable_and_is_its_own_hint()
    {
        var slice = build(m => m.Slice("Request").StartsStream<HomeCheck>().Inferred());

        // one hint, one marker: starting the stream also records the aggregate, and that is not marked as an Against
        slice.InferredHints.ShouldBe([hint(EventModelRole.StartsStream, "HomeCheck", T<HomeCheck>())]);
        slice.AggregateTypes.ShouldBe([T<HomeCheck>()]);
        slice.IsInferred(EventModelRole.StartsStream).ShouldBeTrue();
        slice.IsInferred(EventModelRole.AggregateTypes).ShouldBeFalse();

        build(m => m.Slice("Request").StartsStream("HomeCheck").Inferred())
            .InferredHints.ShouldHaveSingleItem().ToString().ShouldBe("StartsStream HomeCheck");
    }

    [Fact]
    public void pattern_is_markable_directly_and_straight_after_an_opener()
    {
        build(m => m.Slice("Notify").Pattern(SlicePattern.Automation).Inferred())
            .InferredHints.ShouldBe([hint(EventModelRole.Pattern, "Automation")]);

        // The opener states the pattern, so Inferred() straight after it marks that
        build(m => m.Command<ConfirmAppointment>().Inferred())
            .InferredHints.ShouldBe([hint(EventModelRole.Pattern, "Command")]);
        build(m => m.Command("ConfirmAppointment").Inferred()).InferredHints.ShouldBe([hint(EventModelRole.Pattern, "Command")]);
        build(m => m.View<Schedule>().Inferred()).InferredHints.ShouldBe([hint(EventModelRole.Pattern, "View")]);
        build(m => m.View("Schedule").Inferred()).InferredHints.ShouldBe([hint(EventModelRole.Pattern, "View")]);
        build(m => m.Automation("Remind").Inferred()).InferredHints.ShouldBe([hint(EventModelRole.Pattern, "Automation")]);
        build(m => m.Automation<ConfirmAppointment>().Inferred()).InferredHints.ShouldBe([hint(EventModelRole.Pattern, "Automation")]);
        build(m => m.Translation("Import").Inferred()).InferredHints.ShouldBe([hint(EventModelRole.Pattern, "Translation")]);
        build(m => m.Query("GetSchedule").Inferred()).InferredHints.ShouldBe([hint(EventModelRole.Pattern, "Query")]);
        build(m => m.Query<Schedule>().Inferred()).InferredHints.ShouldBe([hint(EventModelRole.Pattern, "Query")]);
        build(m => m.Query<Schedule>("GetSchedule").Inferred()).InferredHints.ShouldBe([hint(EventModelRole.Pattern, "Query")]);
    }

    [Fact]
    public void the_openers_declare_what_they_always_did()
    {
        // jasperfx#1308 reordered the openers so the pattern is written last. Nothing else about them moved.
        var command = build(m => m.Command<ConfirmAppointment>());
        command.Name.ShouldBe("ConfirmAppointment");
        command.Pattern.ShouldBe(SlicePattern.Command);
        command.CommandType.ShouldBe(T<ConfirmAppointment>());
        command.InferredHints.ShouldBeEmpty();

        var automation = build(m => m.Automation<ConfirmAppointment>());
        automation.Pattern.ShouldBe(SlicePattern.Automation);
        automation.TriggerKind.ShouldBe(TriggerKind.JobScheduler);
        automation.CommandType.ShouldBe(T<ConfirmAppointment>());

        var view = build(m => m.View<Schedule>());
        view.Pattern.ShouldBe(SlicePattern.View);
        view.ReadModelTypes.ShouldBe([T<Schedule>()]);

        var query = build(m => m.Query<Schedule>().By<AppointmentId>());
        query.Name.ShouldBe("GetSchedule");
        query.Pattern.ShouldBe(SlicePattern.Query);
        query.ReadsFrom.ShouldBe([T<Schedule>()]);
        query.Reads.ShouldHaveSingleItem().Tag.ShouldBe("appointmentId");
    }

    [Fact]
    public void triggered_by_is_markable_in_every_form()
    {
        build(m => m.Slice("Confirm").TriggeredBy(TriggerKind.Http).Inferred())
            .InferredHints.ShouldBe([hint(EventModelRole.TriggerKind, "Http")]);
        build(m => m.Slice("Confirm").TriggeredBy("Clerk clicks Confirm", TriggerKind.Human).Inferred())
            .InferredHints.ShouldBe([hint(EventModelRole.TriggerKind, "Human")]);
        build(m => m.Slice("Confirm").TriggeredBy<ConfirmAppointment>(TriggerKind.MessageHandler).Inferred())
            .InferredHints.ShouldBe([hint(EventModelRole.TriggerKind, "MessageHandler")]);

        // a label alone is the trigger too; there is no kind to name, so the role is the label's
        build(m => m.Slice("Confirm").TriggeredBy("Clerk clicks Confirm").Inferred())
            .InferredHints.ShouldBe([hint(EventModelRole.TriggerLabel, "Clerk clicks Confirm")]);
    }

    [Fact]
    public void decides_is_markable_with_or_without_its_tag_and_by_its_synonyms()
    {
        var expected = hint(EventModelRole.DeciderModel, "AgentWorkload", T<AgentWorkload>());

        build(m => m.Slice("Assign").Decides<AgentWorkload>().Inferred()).InferredHints.ShouldBe([expected]);
        build(m => m.Slice("Assign").DeciderModel<AgentWorkload>().Inferred()).InferredHints.ShouldBe([expected]);
        build(m => m.Slice("Assign").DcbModel<AgentWorkload>().Inferred()).InferredHints.ShouldBe([expected]);
        build(m => m.Slice("Assign").Decides("AgentWorkload").Inferred())
            .InferredHints.ShouldHaveSingleItem().ToString().ShouldBe("Decides AgentWorkload");

        // the tag is detail of the Decides it follows, so the hint is still the one straight before
        var tagged = build(m => m.Slice("Assign").Decides<AgentWorkload>().ByTag<AppointmentId>("AppointmentId").Inferred());
        tagged.InferredHints.ShouldBe([expected]);
        tagged.Reads.ShouldHaveSingleItem().Tag.ShouldBe("appointmentId");
    }

    [Fact]
    public void two_against_with_one_marked_marks_that_one()
    {
        var slice = build(m => m.Command<ConfirmAppointment>()
            .Against<Appointment>()
            .Against<HomeCheck>().Inferred());

        slice.AggregateTypes.ShouldBe([T<Appointment>(), T<HomeCheck>()]);
        slice.InferredHints.ShouldBe([hint(EventModelRole.AggregateTypes, "HomeCheck", T<HomeCheck>())]);
        slice.IsInferred(EventModelRole.AggregateTypes, T<HomeCheck>()).ShouldBeTrue();
        slice.IsInferred(EventModelRole.AggregateTypes, T<Appointment>()).ShouldBeFalse();
        slice.IsInferred(EventModelRole.AggregateTypes).ShouldBeTrue();
        slice.IsInferred(EventModelRole.Pattern).ShouldBeFalse();
    }

    [Fact]
    public void several_hints_on_one_slice_are_each_recorded_once()
    {
        var slice = build(m => m.Command<ConfirmAppointment>().Inferred()
            .TriggeredBy(TriggerKind.Http).Inferred()
            .Against<Appointment>().Inferred().Inferred()
            .StartsStream<HomeCheck>().Inferred()
            .Against<Appointment>().Inferred());

        slice.InferredHints.Select(x => x.ToString()).ShouldBe([
            "Pattern Command", "TriggeredBy Http", "Against Appointment", "StartsStream HomeCheck",
        ]);
    }

    [Fact]
    public void a_hint_written_again_is_a_new_hint_and_the_old_marker_goes_with_the_old_value()
    {
        build(m => m.Slice("Confirm").Pattern(SlicePattern.Command).Inferred().Pattern(SlicePattern.Automation))
            .InferredHints.ShouldBeEmpty();
        build(m => m.Slice("Confirm").TriggeredBy(TriggerKind.Http).Inferred().TriggeredBy("Clerk clicks Confirm"))
            .InferredHints.ShouldBeEmpty();
        build(m => m.Slice("Confirm").Decides<AgentWorkload>().Inferred().Decides<Appointment>())
            .InferredHints.ShouldBeEmpty();

        // saying the same thing again changes nothing, and marking the new value marks the new value
        build(m => m.Slice("Confirm").Decides<AgentWorkload>().Inferred().Decides<AgentWorkload>())
            .InferredHints.ShouldHaveSingleItem();
        build(m => m.Slice("Confirm").Pattern(SlicePattern.Command).Inferred().Pattern(SlicePattern.Automation).Inferred())
            .InferredHints.ShouldBe([hint(EventModelRole.Pattern, "Automation")]);
    }

    // ---- nothing markable before it -------------------------------------------------------------

    [Fact]
    public void inferred_with_no_hint_before_it_throws_naming_the_hints_it_can_follow()
    {
        var ex = Should.Throw<InvalidOperationException>(() => new EventModelSliceBuilder("Confirm").Inferred());

        ex.Message.ShouldBe(
            "Slice 'Confirm' calls Inferred() with no hint straight before it to mark. Inferred() marks the hint written just before it, and can follow Against(), StartsStream(), StartsOrAppendsTo(), Pattern(), TriggeredBy() or Decides()");
    }

    [Fact]
    public void inferred_after_a_verb_that_is_not_a_hint_throws_rather_than_marking_an_earlier_one()
    {
        var model = new EventModelBuilder();

        Should.Throw<InvalidOperationException>(() => model.Command<ConfirmAppointment>().Against<Appointment>().Emits<AppointmentConfirmed>().Inferred())
            .Message.ShouldContain("Against(), StartsStream(), StartsOrAppendsTo(), Pattern(), TriggeredBy() or Decides()");
        Should.Throw<InvalidOperationException>(() => model.Command<ConfirmAppointment>().InChapter("Booking").Inferred());
        Should.Throw<InvalidOperationException>(() => model.Slice("Assign").Reads<Schedule>().By<AppointmentId>().Inferred());
        Should.Throw<InvalidOperationException>(() => model.Slice("Assign").Against<Appointment>().NoteOnly().Inferred());
    }

    /// <summary>
    /// The guard for the rule above: every verb on the builder that is not a markable hint has to end the hint
    /// before it. A verb added later that forgets to would let Inferred() mark something written several calls
    /// earlier, silently; this test fails on it instead.
    /// </summary>
    [Fact]
    public void every_verb_that_is_not_a_markable_hint_ends_the_hint_before_it()
    {
        string[] markable = ["Against", "UsesAggregate", "StartsStream", "StartsOrAppendsTo", "Pattern", "TriggeredBy", "Decides", "DeciderModel", "DcbModel"];

        var verbs = typeof(EventModelSliceBuilder)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(x => x.ReturnType == typeof(EventModelSliceBuilder) && x.Name != nameof(EventModelSliceBuilder.Inferred))
            .ToList();

        verbs.Count.ShouldBeGreaterThan(60);

        var checkedVerbs = 0;
        foreach (var verb in verbs.Where(x => !markable.Contains(x.Name)))
        {
            // Something to tag, to put on a stream, to call external, to read by and to narrow (Of), then a markable hint
            var builder = new EventModelSliceBuilder("Slice").Emits("Emitted").On("Consumed").Reads("ReadModel").By("tag").Pattern(SlicePattern.Command);

            var method = verb.IsGenericMethodDefinition
                ? verb.MakeGenericMethod(verb.GetGenericArguments().Select(_ => typeof(Stub)).ToArray())
                : verb;

            method.Invoke(builder, method.GetParameters().Select(argumentFor).ToArray());

            Should.Throw<InvalidOperationException>(() => builder.Inferred(),
                $"{verb} is not a markable hint, so Inferred() straight after it has nothing to mark");
            checkedVerbs++;
        }

        checkedVerbs.ShouldBeGreaterThan(50);

        // and the other side of it: every markable verb is followed by an Inferred() that works
        foreach (var verb in verbs.Where(x => markable.Contains(x.Name)))
        {
            var builder = new EventModelSliceBuilder("Slice");
            var method = verb.IsGenericMethodDefinition
                ? verb.MakeGenericMethod(verb.GetGenericArguments().Select(_ => typeof(Stub)).ToArray())
                : verb;

            method.Invoke(builder, method.GetParameters().Select(argumentFor).ToArray());
            Should.NotThrow(() => builder.Inferred(), $"{verb} is a markable hint");
        }
    }

    private static object? argumentFor(ParameterInfo parameter)
    {
        var type = parameter.ParameterType;

        if (type == typeof(string)) return "Something";
        if (type == typeof(string[])) return new[] { "Something" };
        if (type == typeof(TimeSpan)) return TimeSpan.FromMinutes(5);
        if (type == typeof(SpecificationBody)) return new SpecificationBody();
        if (type == typeof(Action<ExternallyOwnedRoles>)) return (Action<ExternallyOwnedRoles>)(_ => { });
        if (type.IsEnum) return Enum.GetValues(type).GetValue(0);
        if (type == typeof(Expression<Func<Stub, object?>>))
        {
            var stub = Expression.Parameter(typeof(Stub), "x");
            return Expression.Lambda<Func<Stub, object?>>(Expression.Property(stub, nameof(Stub.Member)), stub);
        }

        if (Nullable.GetUnderlyingType(type) is not null || parameter.HasDefaultValue) return parameter.DefaultValue;

        throw new InvalidOperationException($"The guard test has no argument for {parameter} of {parameter.Member}; teach argumentFor()");
    }

    // ---- the chapter default --------------------------------------------------------------------

    [Fact]
    public void an_inferred_for_aggregate_default_marks_every_slice_that_takes_it_and_no_other()
    {
        var model = new EventModelBuilder();
        model.ForAggregate<Appointment>().IdentifiedBy<AppointmentId>().Inferred();

        model.Command<ConfirmAppointment>();
        model.Command("CancelAppointment");
        model.Command("RequestHomeCheck").StartsStream<HomeCheck>();
        model.Command("Reassign").Against<HomeCheck>();
        model.Command("Ping").NoAggregate();
        model.View<Schedule>();

        var slices = model.BuildSlices();
        var expected = hint(EventModelRole.AggregateTypes, "Appointment", T<Appointment>());

        slices[0].AggregateDeclaration.ShouldBe(AggregateDeclaration.Default);
        slices[0].InferredHints.ShouldBe([expected]);
        slices[1].InferredHints.ShouldBe([expected]);
        // a slice that says its own aggregate, or that it has none, did not take the guess; a view never takes a default
        slices[2].InferredHints.ShouldBeEmpty();
        slices[3].InferredHints.ShouldBeEmpty();
        slices[4].InferredHints.ShouldBeEmpty();
        slices[5].InferredHints.ShouldBeEmpty();

        slices[0].InferredHintHotspots.ShouldHaveSingleItem().Text
            .ShouldBe("Against Appointment is inferred: a guess, not a decision. Decide it, then delete the .Inferred() after ForAggregate");
    }

    [Fact]
    public void a_default_that_is_not_marked_marks_nothing_and_a_new_default_starts_unmarked()
    {
        var model = new EventModelBuilder();
        model.ForAggregate<Appointment>().Inferred();
        model.Command<ConfirmAppointment>();
        model.ForAggregate<HomeCheck>();
        model.Command("RequestHomeCheck");

        var slices = model.BuildSlices();
        slices[0].InferredHints.ShouldHaveSingleItem().Value.ShouldBe("Appointment");
        slices[1].AggregateTypes.ShouldBe([T<HomeCheck>()]);
        slices[1].InferredHints.ShouldBeEmpty();
    }

    [Fact]
    public void a_slice_can_mark_its_own_hint_beside_an_inferred_default()
    {
        var model = new EventModelBuilder();
        model.ForAggregate<Appointment>().Inferred();
        model.Command<ConfirmAppointment>().Inferred();

        model.BuildSlices().Single().InferredHints.Select(x => x.ToString()).ShouldBe(["Pattern Command", "Against Appointment"]);
    }

    [Fact]
    public void inferred_on_the_model_needs_a_for_aggregate_default_nobody_has_used_yet()
    {
        Should.Throw<InvalidOperationException>(() => new EventModelBuilder().Inferred())
            .Message.ShouldBe(
                "Inferred() on the model marks the ForAggregate() default written before it, and has to come before any slice is opened under that default. To mark a hint on a slice, call Inferred() on the slice straight after Against(), StartsStream(), Pattern(), TriggeredBy() or Decides()");

        var model = new EventModelBuilder();
        model.ForAggregate<Appointment>();
        model.Command<ConfirmAppointment>();
        Should.Throw<InvalidOperationException>(() => model.Inferred());
    }

    // ---- the wire -------------------------------------------------------------------------------

    private static EventModelSliceDescriptor marked() => build(m => m.Command<ConfirmAppointment>().Inferred()
        .TriggeredBy(TriggerKind.Http).Inferred()
        .Against<Appointment>().Inferred()
        .Against<HomeCheck>()
        .Decides<AgentWorkload>().Inferred()
        .Emits<AppointmentConfirmed>());

    [Theory]
    [MemberData(nameof(Options))]
    public void the_markers_round_trip(JsonSerializerOptions options)
    {
        var slice = marked();

        var json = JsonSerializer.Serialize(slice, options);
        var back = JsonSerializer.Deserialize<EventModelSliceDescriptor>(json, options)!;

        back.InferredHints.ShouldBe(slice.InferredHints);
        back.InferredHints.Count.ShouldBe(4);
        back.InferredHintHotspots.ShouldBe(slice.InferredHintHotspots);
        back.Elements.ShouldBe(slice.Elements);
        JsonSerializer.Serialize(back, options).ShouldBe(json);
    }

    [Fact]
    public void the_critterwatch_wire_names_the_role_and_the_type()
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(marked(), CritterWatchWire));
        var hints = doc.RootElement.GetProperty("inferredHints");

        hints.GetArrayLength().ShouldBe(4);
        hints.EnumerateArray().Select(x => x.GetProperty("role").GetString())
            .ShouldBe(["pattern", "triggerKind", "aggregateTypes", "deciderModel"]);
        hints.EnumerateArray().Select(x => x.GetProperty("value").GetString())
            .ShouldBe(["Command", "Http", "Appointment", "AgentWorkload"]);
        hints[0].GetProperty("type").ValueKind.ShouldBe(JsonValueKind.Null);
        hints[2].GetProperty("type").GetProperty("fullName").GetString().ShouldBe(typeof(Appointment).FullName);
        // the display verb is derived, and stays off the wire
        hints[0].TryGetProperty("verb", out _).ShouldBeFalse();

        var hotspots = doc.RootElement.GetProperty("inferredHintHotspots");
        hotspots.GetArrayLength().ShouldBe(4);
        hotspots[2].GetProperty("origin").GetString().ShouldBe("inferredHint");
        hotspots[2].GetProperty("role").GetString().ShouldBe("aggregateTypes");
        hotspots[2].GetProperty("sliceName").GetString().ShouldBe("ConfirmAppointment");
    }

    [Theory]
    [MemberData(nameof(Options))]
    public void a_payload_from_before_the_marker_reads_as_a_slice_with_none(JsonSerializerOptions options)
    {
        var slice = build(m => m.Command<ConfirmAppointment>().Against<Appointment>());
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(slice, options));

        // what 3.18 wrote: no inferredHints member at all
        var names = doc.RootElement.EnumerateObject().Select(x => x.Name).ToList();
        var older = "{" + string.Join(",", doc.RootElement.EnumerateObject()
            .Where(x => !x.Name.StartsWith("inferredHint", StringComparison.OrdinalIgnoreCase))
            .Select(x => $"\"{x.Name}\":{x.Value.GetRawText()}")) + "}";
        names.ShouldContain(x => x.StartsWith("inferredHint", StringComparison.OrdinalIgnoreCase));
        using (var stripped = JsonDocument.Parse(older))
        {
            stripped.RootElement.EnumerateObject()
                .ShouldNotContain(x => x.Name.StartsWith("inferredHint", StringComparison.OrdinalIgnoreCase));
        }

        var back = JsonSerializer.Deserialize<EventModelSliceDescriptor>(older, options)!;

        back.InferredHints.ShouldBeEmpty();
        back.InferredHintHotspots.ShouldBeEmpty();
        back.IsInferred(EventModelRole.AggregateTypes).ShouldBeFalse();
        back.AggregateTypes.ShouldBe([T<Appointment>()]);
    }

    [Fact]
    public void a_payload_whose_hotspots_disagree_with_its_markers_has_them_ignored_and_recomputed()
    {
        const string json = """
            {
              "name": "ConfirmAppointment",
              "inferredHints": [ { "role": "pattern", "value": "Command" } ],
              "inferredHintHotspots": [ { "origin": "inferredHint", "text": "something stale" }, { "origin": "inferredHint", "text": "and another" } ]
            }
            """;

        var slice = JsonSerializer.Deserialize<EventModelSliceDescriptor>(json, CritterWatchWire)!;

        slice.InferredHintHotspots.ShouldHaveSingleItem().Text.ShouldStartWith("Pattern Command is inferred");
    }

    [Fact]
    public void the_new_origin_is_appended_and_no_role_is_added()
    {
        ((int)HotspotOrigin.UnclaimedRule).ShouldBe(10);
        ((int)HotspotOrigin.InferredHint).ShouldBe(11);
        // jasperfx#1429 appended ViewLifecycle and ReadKeys after Fields; nothing since
        Enum.GetValues<EventModelRole>().Max().ShouldBe(EventModelRole.ReadKeys);
    }

    // ---- the hotspot ----------------------------------------------------------------------------

    [Fact]
    public void each_marker_raises_one_hotspot_drawn_like_any_other_on_the_slice()
    {
        var slice = build(m => m.Command<ConfirmAppointment>()
            .Against<Appointment>().Inferred()
            .StartsStream<HomeCheck>().Inferred());

        slice.InferredHintHotspots.Select(x => x.Text).ShouldBe([
            "Against Appointment is inferred: a guess, not a decision. Decide it, then delete .Inferred()",
            "StartsStream HomeCheck is inferred: a guess, not a decision. Decide it, then delete .Inferred()",
        ]);
        slice.InferredHintHotspots.ShouldAllBe(x => x.Origin == HotspotOrigin.InferredHint && x.SliceName == "ConfirmAppointment");
        slice.InferredHintHotspots.Select(x => x.Role).ShouldBe([EventModelRole.AggregateTypes, EventModelRole.StartsStream]);

        // computed, so not among the stored hotspots; drawn, so on the rendering contract for every canvas
        slice.Hotspots.ShouldBeEmpty();
        var stickies = slice.Elements.Where(x => x.Kind == EventModelElementKind.Hotspot).ToList();
        stickies.Select(x => x.Label).ShouldBe(slice.InferredHintHotspots.Select(x => x.Text));
        stickies.ShouldAllBe(x => x.Lane == EventModelLane.Wireframe && x.Provenance == EventModelProvenance.Declared);
    }

    [Fact]
    public void deleting_the_marker_clears_the_hotspot()
    {
        build(m => m.Command<ConfirmAppointment>().Against<Appointment>().Inferred()).InferredHintHotspots.Count.ShouldBe(1);

        var decided = build(m => m.Command<ConfirmAppointment>().Against<Appointment>());
        decided.InferredHints.ShouldBeEmpty();
        decided.InferredHintHotspots.ShouldBeEmpty();
        decided.Elements.ShouldNotContain(x => x.Kind == EventModelElementKind.Hotspot);
    }

    [Fact]
    public void a_slice_with_no_markers_has_the_elements_it_always_had()
    {
        var before = build(m => m.Command<ConfirmAppointment>().Against<Appointment>().Emits<AppointmentConfirmed>());
        var with = build(m => m.Command<ConfirmAppointment>().Against<Appointment>().Inferred().Emits<AppointmentConfirmed>());

        with.Elements.Where(x => x.Kind != EventModelElementKind.Hotspot).ShouldBe(before.Elements);
        with.Edges.ShouldBe(before.Edges);
        with.Elements.Count.ShouldBe(before.Elements.Count + 1);
    }

    // ---- the merge and the ladder ---------------------------------------------------------------

    private static EventModelSliceDescriptor declared()
        => build(m => m.Command<ConfirmAppointment>().Against<Appointment>().Inferred()).WithProvenance(EventModelProvenance.Declared);

    private static EventModelSliceDescriptor derived(Type aggregate) => EventModelSliceDescriptor.Named("ConfirmAppointment") with
    {
        Provenance = EventModelProvenance.Derived,
        Pattern = SlicePattern.Command,
        CommandType = T<ConfirmAppointment>(),
        HandlerType = T<ConfirmAppointmentHandler>(),
        AggregateTypes = [TypeDescriptor.For(aggregate)],
    };

    [Fact]
    public void code_that_agrees_with_the_guess_confirms_it_but_does_not_clear_it()
    {
        foreach (var merged in new[] { declared().Merge(derived(typeof(Appointment))), derived(typeof(Appointment)).Merge(declared()) })
        {
            merged.ProvenanceFor(EventModelRole.AggregateTypes).ShouldBe(EventModelProvenance.Derived);

            var hint = merged.InferredHints.ShouldHaveSingleItem();
            hint.ShouldBe(InferredHintTests.hint(EventModelRole.AggregateTypes, "Appointment", T<Appointment>()));
            merged.IsConfirmed(hint).ShouldBeTrue();

            // still a hotspot: the code may well have been scaffolded from the guess. What it asks for changes.
            merged.InferredHintHotspots.ShouldHaveSingleItem().Text
                .ShouldBe("Against Appointment is inferred, and the Derived model agrees. Delete .Inferred() to confirm it");
            merged.Hotspots.ShouldBeEmpty();
        }
    }

    [Fact]
    public void code_that_says_otherwise_leaves_the_marker_beside_the_disagreement()
    {
        foreach (var merged in new[] { declared().Merge(derived(typeof(HomeCheck))), derived(typeof(HomeCheck)).Merge(declared()) })
        {
            merged.AggregateTypes.ShouldBe([T<HomeCheck>()]);

            var hint = merged.InferredHints.ShouldHaveSingleItem();
            merged.IsConfirmed(hint).ShouldBeFalse();
            merged.InferredHintHotspots.ShouldHaveSingleItem().Text
                .ShouldBe("Against Appointment is inferred, and the Derived model says otherwise. Correct it, then delete .Inferred()");

            // the merge records the dropped claim exactly as it does for a hint nobody marked
            var disagreement = merged.Hotspots.ShouldHaveSingleItem();
            disagreement.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
            disagreement.Role.ShouldBe(EventModelRole.AggregateTypes);
        }
    }

    [Fact]
    public void a_guess_nothing_above_the_declaration_speaks_to_is_neither_confirmed_nor_contradicted()
    {
        var slice = declared();
        slice.IsConfirmed(slice.InferredHints.Single()).ShouldBeFalse();

        // the specifications say nothing about which aggregate, so linking them changes nothing here
        var linked = EventModelSpecifications.Link(new EventModelDescriptor("Clinic", [slice]),
            [new SpecificationBindingDescriptor("Confirm Appointment/Confirms") { CommandType = T<ConfirmAppointment>() }]).Slices.Single();

        linked.InferredHints.ShouldBe(slice.InferredHints);
        linked.IsConfirmed(linked.InferredHints.Single()).ShouldBeFalse();
        linked.InferredHintHotspots.ShouldHaveSingleItem().Text.ShouldStartWith("Against Appointment is inferred: a guess");
    }

    [Fact]
    public void every_kind_of_hint_is_confirmed_by_the_same_value_on_a_higher_rung_and_only_by_that()
    {
        var guesses = build(m => m.Slice("ConfirmAppointment")
            .Pattern(SlicePattern.Command).Inferred()
            .TriggeredBy(TriggerKind.Http).Inferred()
            .StartsStream<Appointment>().Inferred()
            .Decides<AgentWorkload>().Inferred()).WithProvenance(EventModelProvenance.Declared);

        var agreeing = EventModelSliceDescriptor.Named("ConfirmAppointment") with
        {
            Provenance = EventModelProvenance.Derived,
            Pattern = SlicePattern.Command,
            TriggerKind = TriggerKind.Http,
            StartsStream = T<Appointment>(),
            AggregateTypes = [T<Appointment>()],
            DeciderModel = T<AgentWorkload>(),
        };
        var merged = guesses.Merge(agreeing);
        merged.InferredHints.Count.ShouldBe(4);
        merged.InferredHints.ShouldAllBe(x => merged.IsConfirmed(x));

        var differing = agreeing with
        {
            Pattern = SlicePattern.Automation, TriggerKind = TriggerKind.MessageHandler, StartsStream = T<HomeCheck>(),
            AggregateTypes = [T<HomeCheck>()], DeciderModel = T<Schedule>(),
        };
        var contradicted = guesses.Merge(differing);
        contradicted.InferredHints.Count.ShouldBe(4);
        contradicted.InferredHints.ShouldAllBe(x => !contradicted.IsConfirmed(x));
        contradicted.InferredHintHotspots.ShouldAllBe(x => x.Text.Contains("says otherwise"));
    }

    [Fact]
    public void a_declared_human_trigger_is_not_confirmed_by_the_route_the_code_receives_it_on()
    {
        // who versus how: the code's Http does not contradict a declared Human, and it does not confirm it either
        var guess = build(m => m.Slice("ConfirmAppointment").TriggeredBy("Clerk clicks Confirm", TriggerKind.Human).Inferred())
            .WithProvenance(EventModelProvenance.Declared);
        var code = EventModelSliceDescriptor.Named("ConfirmAppointment") with { Provenance = EventModelProvenance.Derived, TriggerKind = TriggerKind.Http };

        var merged = guess.Merge(code);

        merged.TriggeredBy.ShouldBe(TriggerKind.Human);
        merged.IsConfirmed(merged.InferredHints.Single()).ShouldBeFalse();
        merged.Hotspots.ShouldBeEmpty();
    }

    [Fact]
    public void the_markers_union_in_a_merge_and_never_enter_claimed_by()
    {
        var first = build(m => m.Command<ConfirmAppointment>().Against<Appointment>().Inferred()).WithProvenance(EventModelProvenance.Declared);
        var second = build(m => m.Command<ConfirmAppointment>().Inferred().Against<Appointment>().Inferred().Against("HomeCheck").Inferred())
            .WithProvenance(EventModelProvenance.Declared);

        var merged = first.Merge(second).Merge(derived(typeof(Appointment)));

        merged.InferredHints.Select(x => x.ToString()).ShouldBe(["Against Appointment", "Pattern Command", "Against HomeCheck"]);
        merged.ClaimedBy.Keys.ShouldAllBe(x => (int)x <= (int)EventModelRole.ReadKeys);
    }

    [Fact]
    public void a_marker_by_name_and_a_marker_by_type_are_one_marker_once_the_type_exists()
    {
        var byName = build(m => m.Command("ConfirmAppointment").Against("Appointment").Inferred()).WithProvenance(EventModelProvenance.Declared);

        var merged = byName.Merge(derived(typeof(Appointment)));

        // the declared name is the real type once the code exists (jasperfx#798), and the guess is confirmed by it
        merged.IsConfirmed(merged.InferredHints.ShouldHaveSingleItem()).ShouldBeTrue();
        merged.IsInferred(EventModelRole.AggregateTypes, T<Appointment>()).ShouldBeTrue();
    }

    [Fact]
    public void a_consumer_from_before_the_marker_meets_no_enum_name_it_does_not_know_in_a_member_it_reads()
    {
        var merged = declared().Merge(derived(typeof(HomeCheck)));

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(merged, CritterWatchWire));
        var slice = doc.RootElement;

        // the stored hotspots are the disagreement and nothing new; the new origin is only on the computed member
        slice.GetProperty("hotspots").EnumerateArray().Select(x => x.GetProperty("origin").GetString()).ShouldBe(["sourceDisagreement"]);
        slice.GetProperty("claimedBy").EnumerateObject().Select(x => x.Name).ShouldNotContain("inferredHints");
        slice.GetProperty("inferredHintHotspots").EnumerateArray().Select(x => x.GetProperty("origin").GetString()).ShouldBe(["inferredHint"]);
        // and the sticky is on the rendering contract as a plain Hotspot element, which every viewer already draws
        slice.GetProperty("elements").EnumerateArray()
            .Count(x => x.GetProperty("kind").GetString() == "hotspot").ShouldBe(2);
    }

    [Fact]
    public void display_and_identity_of_a_hint()
    {
        hint(EventModelRole.AggregateTypes, "Appointment", T<Appointment>()).ToString().ShouldBe("Against Appointment");
        hint(EventModelRole.TriggerLabel, "Clerk clicks Confirm").Verb.ShouldBe("TriggeredBy");
        hint(EventModelRole.DeciderModel, "AgentWorkload").Verb.ShouldBe("Decides");

        hint(EventModelRole.AggregateTypes, "Appointment", T<Appointment>())
            .SameHint(hint(EventModelRole.AggregateTypes, "Appointment", new TypeDescriptor("Appointment", "Appointment", ""))).ShouldBeTrue();
        hint(EventModelRole.AggregateTypes, "Appointment", T<Appointment>())
            .SameHint(hint(EventModelRole.StartsStream, "Appointment", T<Appointment>())).ShouldBeFalse();
        hint(EventModelRole.Pattern, "Command").SameHint(hint(EventModelRole.Pattern, "View")).ShouldBeFalse();
    }

    public record ConfirmAppointment(Guid AppointmentId);
    public record AppointmentConfirmed(Guid AppointmentId);
    public record AppointmentId(Guid Value);
    public class ConfirmAppointmentHandler;
    public class Appointment;
    public class HomeCheck;
    public class AgentWorkload;
    public class Schedule;

    public record Stub(string Member);
}

internal static class InferredHintTestVerbs
{
    /// <summary>A verb that is not a hint, for the test that Inferred() refuses to reach past one.</summary>
    public static EventModelSliceBuilder NoteOnly(this EventModelSliceBuilder builder) => builder.Hotspot("a note");
}
