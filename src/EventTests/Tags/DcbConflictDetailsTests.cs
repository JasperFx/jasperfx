using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Shouldly;
using Xunit;

namespace EventTests.Tags;

/// <summary>
/// jasperfx#1316: a DCB violation says where the boundary moved, in its properties and in its message, which is
/// all a dead letter keeps. Additive: the original constructor and message are unchanged.
/// </summary>
public class DcbConflictDetailsTests
{
    public record CourseId(Guid Value);

    public record StudentId(Guid Value);

    private static readonly EventTagQuery Query = new EventTagQuery().Or(new CourseId(Guid.NewGuid()));

    [Fact]
    public void the_original_constructor_keeps_its_message_and_says_nothing_more()
    {
        var ex = new DcbConcurrencyException(Query, 48190);

        ex.Message.ShouldBe(
            "DCB consistency violation: new events matching the tag query were appended after sequence 48190".WithSeeLine("dcb-concurrency-exception"));
        ex.ConflictingSequence.ShouldBeNull();
        ex.ConflictingTags.ShouldBeEmpty();
        ex.ConflictingEventType.ShouldBeNull();
        ex.ShouldBeAssignableTo<ConcurrencyException>();
    }

    [Fact]
    public void no_details_at_all_is_the_original_message()
        => new DcbConcurrencyException(Query, 7, null, [], null).Message
            .ShouldBe("DCB consistency violation: new events matching the tag query were appended after sequence 7".WithSeeLine("dcb-concurrency-exception"));

    [Fact]
    public void every_detail_is_carried_and_written_into_the_message()
    {
        var course = new CourseId(Guid.NewGuid());

        var ex = new DcbConcurrencyException(Query, 48190, 48211, [new EventTag(typeof(CourseId), course)],
            "course_capacity_changed");

        ex.Query.ShouldBeSameAs(Query);
        ex.LastSeenSequence.ShouldBe(48190);
        ex.ConflictingSequence.ShouldBe(48211);
        ex.ConflictingTags.ShouldBe([new EventTag(typeof(CourseId), course)]);
        ex.ConflictingEventType.ShouldBe("course_capacity_changed");

        ex.Message.ShouldBe(
            $"DCB consistency violation: an event matching {course} (course_capacity_changed, sequence 48211) was appended after sequence 48190".WithSeeLine("dcb-concurrency-exception"));
    }

    [Fact]
    public void a_strong_typed_tag_renders_with_its_type_and_value()
    {
        var course = new CourseId(Guid.NewGuid());

        var ex = new DcbConcurrencyException(Query, 1, 2, [new EventTag(typeof(CourseId), course)]);

        ex.Message.ShouldContain(nameof(CourseId));
        ex.Message.ShouldContain(course.Value.ToString());
    }

    [Fact]
    public void a_primitive_tag_value_renders_as_name_equals_value()
    {
        var ex = new DcbConcurrencyException(Query, 1, 2, [new EventTag(typeof(string), "C-12")]);

        ex.Message.ShouldBe(
            "DCB consistency violation: an event matching String=C-12 (sequence 2) was appended after sequence 1".WithSeeLine("dcb-concurrency-exception"));
    }

    [Fact]
    public void several_tags_are_all_named()
    {
        var course = new CourseId(Guid.NewGuid());
        var student = new StudentId(Guid.NewGuid());

        var ex = new DcbConcurrencyException(Query, 1, 2,
            [new EventTag(typeof(CourseId), course), new EventTag(typeof(StudentId), student)]);

        ex.Message.ShouldContain($"matching {course}, {student} (sequence 2)");
    }

    [Fact]
    public void a_sequence_without_tags_names_the_tag_query()
        => new DcbConcurrencyException(Query, 10, 12).Message
            .ShouldBe("DCB consistency violation: an event matching the tag query (sequence 12) was appended after sequence 10".WithSeeLine("dcb-concurrency-exception"));

    [Fact]
    public void an_event_type_without_a_sequence_is_still_named()
        => new DcbConcurrencyException(Query, 10, null, null, "enrolled").Message
            .ShouldBe("DCB consistency violation: an event matching the tag query (enrolled) was appended after sequence 10".WithSeeLine("dcb-concurrency-exception"));

    [Fact]
    public void sequences_are_written_without_grouping_in_any_culture()
    {
        var culture = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");

            new DcbConcurrencyException(Query, 1234567, 1234568).Message
                .ShouldContain("(sequence 1234568) was appended after sequence 1234567");
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = culture;
        }
    }
}
