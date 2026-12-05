using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Tags;
using NSubstitute;
using Shouldly;

namespace EventTests.Tags;

public record DcbStudentId(Guid Value);

public record DcbCourseId(Guid Value);

public readonly record struct DcbTermId(Guid Value);

public record DcbUnregisteredId(Guid Value);

public record DcbRosterUpdated(
    [property: DcbTag] DcbStudentId Student,
    [property: DcbTag] DcbCourseId Course,
    string Note);

public record DcbTermNoted([property: DcbTag] DcbTermId? Term, string Note);

public abstract record DcbCourseEvent([property: DcbTag] DcbCourseId Course);

public record DcbSeatReserved(DcbCourseId Course, [property: DcbTag] DcbStudentId Student) : DcbCourseEvent(Course);

public record DcbCoursesMerged([property: DcbTag] DcbCourseId From, [property: DcbTag] DcbCourseId Into);

public class DcbFieldTagged
{
    [DcbTag] public DcbStudentId? Student;

    [DcbTag] internal DcbCourseId? Course;
}

public record DcbUnregisteredMember([property: DcbTag] DcbUnregisteredId Section);

public record DcbPlainEvent(string Text);

/// <summary>A generic event type, which the source generator cannot name, so it is read by reflection.</summary>
public record DcbWrapped<T>([property: DcbTag] DcbCourseId Course, T Payload);

/// <summary>
/// jasperfx#1342 / #1343: [DcbTag] members, the tag rules lifted from Marten, and the one place that applies them,
/// <see cref="EventRegistry.ApplyEventTags" />.
/// </summary>
public class DcbTagTests
{
    private readonly EventRegistry theRegistry = new();

    private static readonly DcbStudentId Student = new(Guid.NewGuid());
    private static readonly DcbCourseId Course = new(Guid.NewGuid());

    public DcbTagTests()
    {
        theRegistry.RegisterTagType<DcbStudentId, Guid>(x => x.Value, "student");
        theRegistry.RegisterTagType<DcbCourseId, Guid>(x => x.Value, "course");
        theRegistry.RegisterTagType<DcbTermId, Guid>(x => x.Value, "term");
    }

    // ---- reading the members ----

    [Fact]
    public void the_source_generator_registered_this_assembly_and_its_readers()
    {
        DcbTagMembers.For(typeof(DcbRosterUpdated)).Count.ShouldBe(2);

        DcbTagMembers.IsGeneratedAssembly(typeof(DcbRosterUpdated).Assembly).ShouldBeTrue();
        DcbTagMembers.HasGeneratedReaders(typeof(DcbRosterUpdated)).ShouldBeTrue();
        DcbTagMembers.HasGeneratedReaders(typeof(DcbFieldTagged)).ShouldBeTrue();
    }

    [Fact]
    public void members_are_read_in_declaration_order()
    {
        var members = DcbTagMembers.For(typeof(DcbRosterUpdated));

        members.Select(x => (x.MemberName, x.TagType)).ShouldBe([
            ("Student", typeof(DcbStudentId)),
            ("Course", typeof(DcbCourseId))
        ]);

        members[0].Read(new DcbRosterUpdated(Student, Course, "x")).ShouldBe(Student);
    }

    [Fact]
    public void a_nullable_value_type_member_is_tagged_by_its_underlying_type()
    {
        DcbTagMembers.For(typeof(DcbTermNoted)).ShouldHaveSingleItem().TagType.ShouldBe(typeof(DcbTermId));
    }

    [Fact]
    public void a_derived_event_reports_its_base_types_members_first()
    {
        DcbTagMembers.For(typeof(DcbSeatReserved)).Select(x => (x.DeclaringType, x.MemberName)).ShouldBe([
            (typeof(DcbCourseEvent), "Course"),
            (typeof(DcbSeatReserved), "Student")
        ]);
    }

    [Fact]
    public void public_and_internal_fields_are_read()
    {
        DcbTagMembers.For(typeof(DcbFieldTagged)).Select(x => x.MemberName).ShouldBe(["Student", "Course"]);
    }

    [Fact]
    public void a_generic_event_type_is_read_by_reflection()
    {
        DcbTagMembers.HasGeneratedReaders(typeof(DcbWrapped<int>)).ShouldBeFalse();

        var member = DcbTagMembers.For(typeof(DcbWrapped<int>)).ShouldHaveSingleItem();
        member.TagType.ShouldBe(typeof(DcbCourseId));
        member.Read(new DcbWrapped<int>(Course, 3)).ShouldBe(Course);
    }

    [Fact]
    public void an_event_without_members_has_none()
    {
        DcbTagMembers.For(typeof(DcbPlainEvent)).ShouldBeEmpty();
        DcbTagMembers.TagTypesOf(typeof(DcbPlainEvent)).ShouldBeEmpty();
    }

    [Fact]
    public void tag_types_are_listed_once_each()
    {
        DcbTagMembers.TagTypesOf(typeof(DcbCoursesMerged)).ShouldBe([typeof(DcbCourseId)]);
    }

    [Fact]
    public void the_generator_rule_for_nameable_types()
    {
        DcbTagMembers.GeneratorCouldName(typeof(DcbRosterUpdated)).ShouldBeTrue();
        DcbTagMembers.GeneratorCouldName(typeof(DcbWrapped<int>)).ShouldBeFalse();
        DcbTagMembers.GeneratorCouldName(typeof(Hidden)).ShouldBeFalse();
        DcbTagMembers.GeneratorCouldName(typeof(Nested)).ShouldBeTrue();
    }

    private class Hidden;

    internal class Nested;

    // ---- applying them ----

    [Fact]
    public void building_an_event_adds_its_declared_tags()
    {
        var e = theRegistry.BuildEvent(new DcbRosterUpdated(Student, Course, "x"));

        e.Tags.ShouldBe([new EventTag(typeof(DcbStudentId), Student), new EventTag(typeof(DcbCourseId), Course)]);
    }

    [Fact]
    public void a_null_member_adds_no_tag()
    {
        theRegistry.BuildEvent(new DcbTermNoted(null, "x")).Tags.ShouldBeNull();

        var term = new DcbTermId(Guid.NewGuid());
        theRegistry.BuildEvent(new DcbTermNoted(term, "x")).Tags.ShouldBe([new EventTag(typeof(DcbTermId), term)]);
    }

    [Fact]
    public void an_explicit_tag_of_the_same_type_wins()
    {
        var other = new DcbCourseId(Guid.NewGuid());
        var e = new Event<DcbRosterUpdated>(new DcbRosterUpdated(Student, Course, "x"));
        e.WithTag(other);

        theRegistry.ApplyEventTags(e);

        e.Tags.ShouldBe([new EventTag(typeof(DcbCourseId), other), new EventTag(typeof(DcbStudentId), Student)]);
    }

    [Fact]
    public void two_members_of_one_tag_type_both_add_their_value()
    {
        var into = new DcbCourseId(Guid.NewGuid());

        theRegistry.BuildEvent(new DcbCoursesMerged(Course, into)).Tags.ShouldBe([
            new EventTag(typeof(DcbCourseId), Course), new EventTag(typeof(DcbCourseId), into)
        ]);

        // ...but one value is added once
        theRegistry.BuildEvent(new DcbCoursesMerged(Course, Course)).Tags.ShouldBe([
            new EventTag(typeof(DcbCourseId), Course)
        ]);
    }

    [Fact]
    public void applying_twice_adds_nothing_the_second_time()
    {
        var e = theRegistry.BuildEvent(new DcbCoursesMerged(Course, new DcbCourseId(Guid.NewGuid())));
        var tags = e.Tags!.ToArray();

        theRegistry.ApplyEventTags(e);

        e.Tags.ShouldBe(tags);
    }

    [Fact]
    public void a_member_of_an_unregistered_tag_type_throws_whatever_its_value()
    {
        var ex = Should.Throw<InvalidOperationException>(
            () => theRegistry.BuildEvent(new DcbUnregisteredMember(new DcbUnregisteredId(Guid.NewGuid()))));

        ex.Message.ShouldContain("DcbUnregisteredMember.Section");
        ex.Message.ShouldContain("not a registered tag type");
        ex.Message.ShouldContain("RegisterTagType<DcbUnregisteredId, Guid>(x => x.Value");

        Should.Throw<InvalidOperationException>(() => theRegistry.BuildEvent(new DcbUnregisteredMember(null!)));
    }

    [Fact]
    public void an_explicit_tag_of_an_unregistered_type_throws_when_the_event_is_built_again()
    {
        // marten#6226: a store that does not know the tag type drops it on write
        var e = theRegistry.BuildEvent(new DcbPlainEvent("x"));
        e.WithTag(new DcbUnregisteredId(Guid.NewGuid()));

        Should.Throw<InvalidOperationException>(() => theRegistry.ApplyEventTags(e))
            .Message.ShouldContain("DcbUnregisteredId, which is not a registered tag type");
    }

    // ---- tag rules ----

    [Fact]
    public void a_rule_tags_the_events_assignable_to_its_type()
    {
        theRegistry.TagWith<DcbCourseEvent>(e => new DcbStudentId(e.Course.Value));

        var reserved = theRegistry.BuildEvent(new DcbSeatReserved(Course, Student));

        // The declared Student member came first, so the rule's student tag is left alone
        reserved.Tags.ShouldBe([
            new EventTag(typeof(DcbCourseId), Course), new EventTag(typeof(DcbStudentId), Student)
        ]);

        theRegistry.TagRules.ShouldHaveSingleItem().Description.ShouldBe(typeof(DcbCourseEvent).FullName);
    }

    [Fact]
    public void a_rule_returning_null_tags_nothing()
    {
        theRegistry.TagWith<DcbPlainEvent>(_ => null);
        theRegistry.BuildEvent(new DcbPlainEvent("x")).Tags.ShouldBeNull();
    }

    [Fact]
    public void the_store_wide_rule_adds_several_tags()
    {
        theRegistry.TagEventsBy(data => data is DcbPlainEvent ? [Student, Course] : null);

        theRegistry.BuildEvent(new DcbPlainEvent("x")).Tags.ShouldBe([
            new EventTag(typeof(DcbStudentId), Student), new EventTag(typeof(DcbCourseId), Course)
        ]);

        theRegistry.BuildEvent(new DcbFieldTagged()).Tags.ShouldBeNull();
    }

    [Fact]
    public void rules_apply_in_registration_order_and_the_first_tag_of_a_type_wins()
    {
        var first = new DcbCourseId(Guid.NewGuid());
        var second = new DcbCourseId(Guid.NewGuid());

        theRegistry.TagWith<DcbPlainEvent>(_ => first);
        theRegistry.TagWith<DcbPlainEvent>(_ => second);

        theRegistry.BuildEvent(new DcbPlainEvent("x")).Tags.ShouldBe([new EventTag(typeof(DcbCourseId), first)]);
    }

    [Fact]
    public void a_rule_producing_an_unregistered_tag_type_throws()
    {
        theRegistry.TagWith<DcbPlainEvent>(_ => new DcbUnregisteredId(Guid.NewGuid()));

        var ex = Should.Throw<InvalidOperationException>(() => theRegistry.BuildEvent(new DcbPlainEvent("x")));
        ex.Message.ShouldContain("not a registered tag type");
        ex.Message.ShouldContain("RegisterTagType<DcbUnregisteredId>()");
    }

    [Fact]
    public void a_stub_event_stream_tags_without_a_registry_to_register_with()
    {
        var stream = new StubEventStream<object>(null);
        stream.AppendOne(new DcbUnregisteredMember(new DcbUnregisteredId(Guid.NewGuid())));
        stream.AppendOne(new DcbRosterUpdated(Student, Course, "x"));

        stream.Events[1].Tags.ShouldBe([
            new EventTag(typeof(DcbStudentId), Student), new EventTag(typeof(DcbCourseId), Course)
        ]);
        stream.Events[0].Tags.ShouldHaveSingleItem().TagType.ShouldBe(typeof(DcbUnregisteredId));
    }

    // ---- the boundary ----

    [Fact]
    public void a_boundary_appends_by_declared_tags_without_inferring()
    {
        var operations = Substitute.For<IEventOperations>();
        var boundary = new EventBoundary<object>(operations, theRegistry, theRegistry.TagTypes, null, []);

        boundary.AppendOne(new DcbRosterUpdated(Student, Course, "x"));

        var appended = operations.ReceivedCalls()
            .SelectMany(x => x.GetArguments())
            .OfType<object[]>()
            .SelectMany(x => x)
            .OfType<IEvent>()
            .ShouldHaveSingleItem();

        appended.Tags.ShouldBe([new EventTag(typeof(DcbStudentId), Student), new EventTag(typeof(DcbCourseId), Course)]);
    }

    // ---- the Event Model ----

    [Fact]
    public void an_emitted_event_reports_its_declared_tags_in_the_model()
    {
        var model = new EventModelBuilder();
        model.Command<DcbPlainEvent>().Emits<DcbRosterUpdated>();

        var descriptor = model.Build("Rosters");
        var slice = descriptor.Slices.Single();

        slice.TagsFor(TypeDescriptor.For(typeof(DcbRosterUpdated))).ShouldBe(["dcbStudentId", "dcbCourseId"]);
        descriptor.Tags.Select(x => x.Name).ShouldBe(["dcbStudentId", "dcbCourseId"], ignoreOrder: true);
    }

    [Fact]
    public void a_declared_tag_and_tagged_by_are_one_tag_in_the_model()
    {
        var model = new EventModelBuilder();
        model.Command<DcbPlainEvent>().Emits<DcbRosterUpdated>().TaggedBy<DcbCourseId>().TaggedBy<DcbTermId>();

        model.Build("Rosters").Slices.Single().TagsFor(TypeDescriptor.For(typeof(DcbRosterUpdated)))
            .ShouldBe(["dcbStudentId", "dcbCourseId", "dcbTermId"]);
    }
}
