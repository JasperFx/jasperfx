using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling;

/// <summary>
/// jasperfx#1300 — a specification's body on the descriptor: the wire shape, the rung rule in a merge, the
/// join from a manifest, and the fluent form an import writes.
/// </summary>
public class SpecificationBodyTests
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

    private static Dictionary<string, string> values(params (string, string)[] pairs)
        => pairs.ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);

    /// <summary>Every kind of given, act and outcome, so a round trip proves every member.</summary>
    internal static SpecificationBody fullBody() => new()
    {
        Status = SpecificationStatus.Pending,
        Rule = "A course has a fixed number of seats",
        Note = "Seats are released on withdrawal",
        Clock = "2026-01-05T09:00:00Z",
        Tenant = "school-1",
        Actor = "Student",
        GivenEvents =
        [
            new GivenEventDescriptor("CourseOpened") { Values = values(("CourseId", "c-1"), ("Seats", "1")), Stream = "CourseEnrolment", Tags = values(("courseId", "c-1")) },
            new GivenEventDescriptor("StudentEnrolled") { Values = values(("CourseId", "c-1"), ("StudentId", "s-1")) },
        ],
        Context =
        [
            new ContextReadModelDescriptor("StudentSchedule") { Values = values(("Id", "s-2")) },
            new ContextReadModelDescriptor("CourseList") { Rows = [values(("Id", "c-1")), values(("Id", "c-2"))] },
        ],
        Act = SpecificationActDescriptor.HttpRequest("POST", "/courses/{courseId}/enrol", "EnrolStudent",
            values(("StudentId", "s-2")), values(("courseId", "c-1"))),
        Outcomes =
        [
            SpecificationOutcomeDescriptor.EventEmitted("StudentEnrolled", values(("CourseId", "c-1"), ("StudentId", "s-2"))) with
            {
                Stream = "CourseEnrolment", Tags = values(("courseId", "c-1"), ("studentId", "s-2")), IgnoredMembers = ["EnrolledAt"],
            },
            SpecificationOutcomeDescriptor.ReadModel("StudentSchedule", SpecificationReadModelShape.Rows, SpecificationMatchMode.Exact) with
            {
                Rows = [values(("CourseId", "c-1"))], Id = "s-2",
            },
            SpecificationOutcomeDescriptor.ReadModel("CourseList", SpecificationReadModelShape.None, SpecificationMatchMode.Subset),
            SpecificationOutcomeDescriptor.Refusal("Course is full", SpecificationRefusalKind.ProblemDetails, ["c-1"]),
            SpecificationOutcomeDescriptor.MessageCaused("SendWelcome", values(("StudentId", "s-2")), scheduled: true),
            SpecificationOutcomeDescriptor.BoundaryExpectation("{ types: [StudentEnrolled], tags: [courseId:c-1] }", ["StudentEnrolled"], ["StudentWithdrew"]),
            SpecificationOutcomeDescriptor.NothingEmitted(),
        ],
    };

    // ---- the wire -------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Options))]
    public void a_body_round_trips_whole(JsonSerializerOptions options)
    {
        var specification = new SpecificationDescriptor("Enrol Student/Refuses a full course", [T<EnrolStudent>()]) { Body = fullBody() };

        var json = JsonSerializer.Serialize(specification, options);
        var back = JsonSerializer.Deserialize<SpecificationDescriptor>(json, options)!;

        // The records compare collections by reference, so the proof is a byte-identical second trip
        JsonSerializer.Serialize(back, options).ShouldBe(json);

        var body = back.Body.ShouldNotBeNull();
        body.Status.ShouldBe(SpecificationStatus.Pending);
        body.Rule.ShouldBe("A course has a fixed number of seats");
        body.Actor.ShouldBe("Student");
        body.GivenEvents.Count.ShouldBe(2);
        body.GivenEvents[0].Stream.ShouldBe("CourseEnrolment");
        body.GivenEvents[0].Tags["courseId"].ShouldBe("c-1");
        body.Context[1].Rows.ShouldNotBeNull().Count.ShouldBe(2);
        body.Act.ShouldNotBeNull().Kind.ShouldBe(SpecificationActKind.HttpRequest);
        body.Act.Method.ShouldBe("POST");
        body.Act.RouteValues["courseId"].ShouldBe("c-1");
        body.Outcomes.Select(x => x.Kind).ShouldBe([
            SpecificationOutcomeKind.EventEmitted, SpecificationOutcomeKind.ReadModel, SpecificationOutcomeKind.ReadModel,
            SpecificationOutcomeKind.Refusal, SpecificationOutcomeKind.MessageCaused, SpecificationOutcomeKind.BoundaryExpectation,
            SpecificationOutcomeKind.NothingEmitted,
        ]);
        body.Outcomes[0].IgnoredMembers.ShouldBe(["EnrolledAt"]);
        body.Outcomes[1].Shape.ShouldBe(SpecificationReadModelShape.Rows);
        body.Outcomes[1].Match.ShouldBe(SpecificationMatchMode.Exact);
        body.Outcomes[3].RefusalKind.ShouldBe(SpecificationRefusalKind.ProblemDetails);
        body.Outcomes[3].Mentioned.ShouldBe(["c-1"]);
        body.Outcomes[4].Scheduled.ShouldBeTrue();
        body.Outcomes[5].Conflicting.ShouldBe(["StudentEnrolled"]);
        body.Refuses.ShouldBeTrue();
    }

    [Fact]
    public void the_critterwatch_wire_is_camel_case_with_string_kinds()
    {
        var specification = new SpecificationDescriptor("Enrol Student/Enrols") { Body = fullBody() };
        var json = JsonSerializer.Serialize(specification, CritterWatchWire);

        json.ShouldContain("\"body\":{");
        json.ShouldContain("\"status\":\"pending\"");
        json.ShouldContain("\"kind\":\"httpRequest\"");
        json.ShouldContain("\"shape\":\"rows\"");
        json.ShouldContain("\"refusalKind\":\"problemDetails\"");
        // values keep their own casing: they are the board's field names, not descriptor members
        json.ShouldContain("\"CourseId\":\"c-1\"");
        // the computed members stay off the wire
        json.ShouldNotContain("\"refuses\"");
        json.ShouldNotContain("\"isEmpty\"");
    }

    [Fact]
    public void a_specification_with_no_body_has_none_on_the_wire_and_reads_back_as_none()
    {
        var json = JsonSerializer.Serialize(new SpecificationDescriptor("Enrol Student/Enrols"), CritterWatchWire);
        json.ShouldContain("\"body\":null");

        JsonSerializer.Deserialize<SpecificationDescriptor>("{\"identity\":\"Enrol Student/Enrols\"}", CritterWatchWire)!
            .Body.ShouldBeNull();
    }

    [Fact]
    public void a_payload_that_omits_or_nulls_the_collections_leaves_them_empty()
    {
        const string json = """
            {
              "identity": "Enrol Student/Enrols",
              "body": {
                "givenEvents": null,
                "context": [ { "readModel": "StudentSchedule", "values": null } ],
                "act": { "kind": "messageReceived", "subject": "EnrolStudent", "values": null, "routeValues": null },
                "outcomes": [ { "kind": "eventEmitted", "subject": "StudentEnrolled", "tags": null, "ignoredMembers": null, "rows": null, "mentioned": null, "conflicting": null, "notConflicting": null } ]
              }
            }
            """;

        var body = JsonSerializer.Deserialize<SpecificationDescriptor>(json, CritterWatchWire)!.Body.ShouldNotBeNull();

        body.GivenEvents.ShouldBeEmpty();
        body.Context[0].Values.ShouldBeEmpty();
        body.Act!.Values.ShouldBeEmpty();
        body.Act.RouteValues.ShouldBeEmpty();
        var outcome = body.Outcomes.ShouldHaveSingleItem();
        outcome.Tags.ShouldBeEmpty();
        outcome.IgnoredMembers.ShouldBeEmpty();
        outcome.Rows.ShouldBeEmpty();
        outcome.Mentioned.ShouldBeEmpty();
        outcome.Conflicting.ShouldBeEmpty();
        outcome.NotConflicting.ShouldBeEmpty();
        outcome.Shape.ShouldBeNull();
        body.Status.ShouldBe(SpecificationStatus.Normal);
        body.Refuses.ShouldBeFalse();
    }

    [Fact]
    public void an_unknown_act_kind_from_a_newer_producer_still_reads_under_the_defaults()
    {
        // Integers on the wire by default, so a kind this build has no member for is a value, not a failure
        var json = "{\"Identity\":\"a/b\",\"Body\":{\"Act\":{\"Kind\":99,\"Subject\":\"Later\"}}}";
        var back = JsonSerializer.Deserialize<SpecificationDescriptor>(json)!;
        ((int)back.Body!.Act!.Kind).ShouldBe(99);
        back.Body.Act.ToString().ShouldBe("99");
    }

    [Fact]
    public void an_empty_body_says_so()
    {
        new SpecificationBody().IsEmpty.ShouldBeTrue();
        new SpecificationBody { Actor = "Student" }.IsEmpty.ShouldBeFalse();
        fullBody().IsEmpty.ShouldBeFalse();
    }

    [Fact]
    public void display_forms_read_as_lines()
    {
        var body = fullBody();
        body.GivenEvents[0].ToString().ShouldBe("CourseOpened { CourseId: c-1, Seats: 1 } on CourseEnrolment");
        body.Context[1].ToString().ShouldBe("CourseList (2 rows)");
        body.Act!.ToString().ShouldBe("POST /courses/{courseId}/enrol EnrolStudent { StudentId: s-2 }");
        body.Outcomes[0].ToString().ShouldBe("StudentEnrolled { CourseId: c-1, StudentId: s-2 } on CourseEnrolment");
        body.Outcomes[1].ToString().ShouldBe("StudentSchedule exactly 1 rows");
        body.Outcomes[2].ToString().ShouldBe("no CourseList");
        body.Outcomes[3].ToString().ShouldBe("refused: Course is full");
        body.Outcomes[4].ToString().ShouldBe("SendWelcome { StudentId: s-2 } scheduled");
        body.Outcomes[6].ToString().ShouldBe("nothing emitted");
        SpecificationActDescriptor.MessageReceived("EnrolStudent").ToString().ShouldBe("EnrolStudent received");
        SpecificationActDescriptor.TimeAdvances("2 days").ToString().ShouldBe("time advances by 2 days");
        SpecificationActDescriptor.ScheduledMessagesExecute().ToString().ShouldBe("scheduled messages execute");
    }

    // ---- the merge ------------------------------------------------------------------------------

    private static EventModelSliceDescriptor slice(EventModelProvenance rung, params SpecificationDescriptor[] specifications)
        => EventModelSliceDescriptor.Named("EnrolStudent") with { Provenance = rung, Specifications = specifications };

    private static SpecificationBody declaredBody() => new()
    {
        Act = SpecificationActDescriptor.MessageReceived("EnrolStudent", values(("CourseId", "c-1"))),
        Outcomes = [SpecificationOutcomeDescriptor.EventEmitted("StudentEnrolled")],
    };

    private static SpecificationBody specifiedBody() => new()
    {
        Act = SpecificationActDescriptor.HttpRequest("POST", "/courses/c-1/enrol", "EnrolStudent", values(("CourseId", "c-1"))),
        Outcomes = [SpecificationOutcomeDescriptor.EventEmitted("StudentEnrolled", values(("CourseId", "c-1")))],
    };

    [Fact]
    public void a_specified_body_replaces_a_declared_one_without_a_disagreement()
    {
        var declared = slice(EventModelProvenance.Declared, new SpecificationDescriptor("Enrol Student/Enrols") { Body = declaredBody() });
        var specified = slice(EventModelProvenance.Specified, new SpecificationDescriptor("Enrol Student/Enrols", [T<EnrolStudent>()]) { Body = specifiedBody() });

        foreach (var merged in new[] { declared.Merge(specified), specified.Merge(declared) })
        {
            var specification = merged.Specifications.ShouldHaveSingleItem();
            specification.Body.ShouldNotBeNull().Act!.Kind.ShouldBe(SpecificationActKind.HttpRequest);
            specification.ResolvedTypes.ShouldBe([T<EnrolStudent>()]);
            merged.Hotspots.ShouldBeEmpty();
            merged.ProvenanceFor(EventModelRole.Specifications).ShouldBe(EventModelProvenance.Specified);
        }
    }

    [Fact]
    public void a_declared_body_is_carried_when_the_specified_entry_has_none()
    {
        var declared = slice(EventModelProvenance.Declared, new SpecificationDescriptor("Enrol Student/Enrols") { Body = declaredBody() });
        var specified = slice(EventModelProvenance.Specified, new SpecificationDescriptor("Enrol Student/Enrols", [T<EnrolStudent>()]));

        foreach (var merged in new[] { declared.Merge(specified), specified.Merge(declared) })
        {
            var specification = merged.Specifications.ShouldHaveSingleItem();
            specification.Body.ShouldNotBeNull().Act!.Kind.ShouldBe(SpecificationActKind.MessageReceived);
            // the entry itself is still the Specified rung's: its resolved types came along
            specification.ResolvedTypes.ShouldBe([T<EnrolStudent>()]);
            merged.Hotspots.ShouldBeEmpty();
        }
    }

    [Fact]
    public void bodies_never_disagree_but_the_identities_still_do()
    {
        // Two rungs naming different specs disagree about the LIST, exactly as before; the bodies add nothing to it
        var declared = slice(EventModelProvenance.Declared, new SpecificationDescriptor("Enrol Student/old name") { Body = declaredBody() });
        var specified = slice(EventModelProvenance.Specified, new SpecificationDescriptor("Enrol Student/Enrols") { Body = specifiedBody() });

        var merged = declared.Merge(specified);

        merged.Specifications.ShouldHaveSingleItem().Identity.ShouldBe("Enrol Student/Enrols");
        var hotspot = merged.Hotspots.ShouldHaveSingleItem();
        hotspot.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
        hotspot.Role.ShouldBe(EventModelRole.Specifications);
        hotspot.Text.ShouldNotContain("Body");
    }

    [Fact]
    public void on_one_rung_the_first_body_is_kept_and_a_missing_one_is_filled()
    {
        var first = slice(EventModelProvenance.Declared,
            new SpecificationDescriptor("Enrol Student/Enrols"),
            new SpecificationDescriptor("Enrol Student/Refuses") { Body = declaredBody() });
        var second = slice(EventModelProvenance.Declared,
            new SpecificationDescriptor("Enrol Student/Enrols") { Body = specifiedBody() },
            new SpecificationDescriptor("Enrol Student/Refuses") { Body = specifiedBody() });

        var merged = first.Merge(second);

        merged.Specifications.Select(x => x.Identity).ShouldBe(["Enrol Student/Enrols", "Enrol Student/Refuses"]);
        merged.Specifications[0].Body.ShouldNotBeNull().Act!.Kind.ShouldBe(SpecificationActKind.HttpRequest);
        merged.Specifications[1].Body.ShouldNotBeNull().Act!.Kind.ShouldBe(SpecificationActKind.MessageReceived);
        merged.Hotspots.ShouldBeEmpty();
    }

    [Fact]
    public void a_merge_with_no_bodies_anywhere_is_unchanged()
    {
        var declared = slice(EventModelProvenance.Declared, new SpecificationDescriptor("Enrol Student/Enrols"));
        var specified = slice(EventModelProvenance.Specified, new SpecificationDescriptor("Enrol Student/Enrols"));

        declared.Merge(specified).Specifications.ShouldHaveSingleItem().Body.ShouldBeNull();
    }

    // ---- the join and the fluent form -----------------------------------------------------------

    [Fact]
    public void the_manifest_join_carries_the_body_onto_the_linked_specification()
    {
        var model = new EventModelDescriptor("School", [
            EventModelSliceDescriptor.Named("EnrolStudent") with { CommandType = T<EnrolStudent>(), Provenance = EventModelProvenance.Derived },
        ]);

        var linked = EventModelSpecifications.Link(model, [
            new SpecificationBindingDescriptor("Enrol Student/Enrols") { CommandType = T<EnrolStudent>(), Body = specifiedBody() },
        ]);

        var specification = linked.Slices.Single().Specifications.ShouldHaveSingleItem();
        specification.Body.ShouldNotBeNull().Act!.Route.ShouldBe("/courses/c-1/enrol");
        linked.Slices.Single().ProvenanceFor(EventModelRole.Specifications).ShouldBe(EventModelProvenance.Specified);
    }

    [Fact]
    public void an_import_declares_the_body_with_the_link()
    {
        var model = new EventModelBuilder();
        model.Command<EnrolStudent>()
            .LinksToSpecification("Enrol Student/Enrols", declaredBody())
            .LinksToSpecification<enrol_student>(nameof(enrol_student.refuses_a_full_course), new SpecificationBody
            {
                Outcomes = [SpecificationOutcomeDescriptor.Refusal("Course is full")],
            });

        var specifications = model.BuildSlices().Single().Specifications;
        specifications.Count.ShouldBe(2);
        specifications[0].Identity.ShouldBe("Enrol Student/Enrols");
        specifications[0].Body.ShouldNotBeNull().Act!.Subject.ShouldBe("EnrolStudent");
        specifications[1].Identity.ShouldBe("enrol student/refuses a full course");
        specifications[1].Body.ShouldNotBeNull().Refuses.ShouldBeTrue();
    }

    // ---- events another writer saves while the act runs (jasperfx#1547) ---------------------------

    private static SpecificationBody raceBody() => new()
    {
        ConcurrentEvents =
        [
            new GivenEventDescriptor("CabCommissioned") { Values = values(("Number", "12")), Stream = "Cab", Tags = values(("cabNumber", "12")) },
        ],
        Act = SpecificationActDescriptor.HttpRequest("POST", "/cabs", "CommissionCab", values(("Number", "12"))),
        Outcomes = [SpecificationOutcomeDescriptor.Refusal("There is already a cab 12")],
    };

    [Theory]
    [MemberData(nameof(Options))]
    public void concurrent_events_round_trip_apart_from_the_givens(JsonSerializerOptions options)
    {
        var specification = new SpecificationDescriptor("CommissionCab/refuses the second of two at the same instant") { Body = raceBody() };

        var json = JsonSerializer.Serialize(specification, options);
        var back = JsonSerializer.Deserialize<SpecificationDescriptor>(json, options)!;

        JsonSerializer.Serialize(back, options).ShouldBe(json);

        var body = back.Body.ShouldNotBeNull();
        body.GivenEvents.ShouldBeEmpty();
        var concurrent = body.ConcurrentEvents.ShouldNotBeNull().ShouldHaveSingleItem();
        concurrent.Event.ShouldBe("CabCommissioned");
        concurrent.Values["Number"].ShouldBe("12");
        concurrent.Stream.ShouldBe("Cab");
        concurrent.Tags["cabNumber"].ShouldBe("12");
        body.Refuses.ShouldBeTrue();
    }

    [Fact]
    public void concurrent_events_go_on_the_critterwatch_wire_in_camel_case()
    {
        var json = JsonSerializer.Serialize(new SpecificationDescriptor("CommissionCab/races") { Body = raceBody() }, CritterWatchWire);

        json.ShouldContain("\"concurrentEvents\":[{\"event\":\"CabCommissioned\"");
    }

    [Theory]
    [MemberData(nameof(Options))]
    public void a_body_without_concurrent_events_goes_on_the_wire_as_before(JsonSerializerOptions options)
    {
        // Consumers pin the wire byte for byte (UnlabelledWireTests), so the new member is absent, not [] or null
        var json = JsonSerializer.Serialize(fullBody(), options);

        json.ShouldNotContain("concurrentEvents", Case.Insensitive);
        JsonSerializer.Deserialize<SpecificationBody>(json, options)!.ConcurrentEvents.ShouldBeNull();
    }

    [Fact]
    public void an_empty_list_of_concurrent_events_is_none()
    {
        var body = new SpecificationBody { ConcurrentEvents = [] };

        body.ConcurrentEvents.ShouldBeNull();
        body.IsEmpty.ShouldBeTrue();
        JsonSerializer.Serialize(body, CritterWatchWire).ShouldNotContain("concurrentEvents");
    }

    [Fact]
    public void a_body_with_only_concurrent_events_is_not_empty()
    {
        new SpecificationBody { ConcurrentEvents = [new GivenEventDescriptor("CabCommissioned")] }.IsEmpty.ShouldBeFalse();
    }

    [Fact]
    public void an_import_declares_concurrent_events_with_the_link()
    {
        var model = new EventModelBuilder();
        model.Command<EnrolStudent>()
            .LinksToSpecification("Enrol Student/Refuses the second of two at once", new SpecificationBody
            {
                ConcurrentEvents = [new GivenEventDescriptor("StudentEnrolled") { Values = values(("CourseId", "c-1")) }],
                Outcomes = [SpecificationOutcomeDescriptor.Refusal("Course is full")],
            });

        var body = model.BuildSlices().Single().Specifications.Single().Body.ShouldNotBeNull();
        body.GivenEvents.ShouldBeEmpty();
        body.ConcurrentEvents.ShouldNotBeNull().Single().Event.ShouldBe("StudentEnrolled");
    }

    public record EnrolStudent(string CourseId, string StudentId);

    public class enrol_student
    {
        public void refuses_a_full_course() { }
    }
}
