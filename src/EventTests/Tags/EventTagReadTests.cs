using JasperFx.Events;
using Shouldly;
using Xunit;

namespace EventTests.Tags;

/// <summary>
/// jasperfx#1318: the abstraction side of reading tags back. <see cref="EventQuery.IncludeTags" /> is not a
/// filter, and <see cref="IEvent.ReplaceTags" /> is how a store tells "read, none" from "not read".
/// </summary>
public class EventTagReadTests
{
    public record CourseId(Guid Value);

    public record StudentId(Guid Value);

    [Fact]
    public void include_tags_defaults_to_false()
        => new EventQuery().IncludeTags.ShouldBeFalse();

    [Fact]
    public void include_tags_is_not_a_filter()
    {
        var query = new EventQuery { IncludeTags = true };

        query.SpecifiedFilters.ShouldBe(EventQueryFilters.None);

        // So a store that declares none of the filters still accepts it
        query.AssertFiltersAreSupported(EventQueryFilters.None);
    }

    [Fact]
    public void an_event_whose_tags_were_never_set_has_null_tags()
        => new Event<string>("x").Tags.ShouldBeNull();

    [Fact]
    public void replacing_with_none_reads_as_read_and_empty()
    {
        IEvent @event = new Event<string>("x");

        @event.ReplaceTags([]);

        @event.Tags.ShouldNotBeNull();
        @event.Tags.ShouldBeEmpty();
    }

    [Fact]
    public void replacing_sets_exactly_the_tags_given_once_each()
    {
        var course = new CourseId(Guid.NewGuid());
        var student = new StudentId(Guid.NewGuid());
        IEvent @event = new Event<string>("x");
        @event.AddTag(new CourseId(Guid.NewGuid()));

        @event.ReplaceTags([
            new EventTag(typeof(CourseId), course),
            new EventTag(typeof(StudentId), student),
            new EventTag(typeof(CourseId), course)
        ]);

        @event.Tags.ShouldBe([new EventTag(typeof(CourseId), course), new EventTag(typeof(StudentId), student)]);
    }

    [Fact]
    public void a_tag_added_after_replacing_is_kept()
    {
        var course = new CourseId(Guid.NewGuid());
        IEvent @event = new Event<string>("x");

        @event.ReplaceTags([]);
        @event.AddTag(course);

        @event.Tags.ShouldBe([new EventTag(typeof(CourseId), course)]);
    }
}
