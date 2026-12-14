using System.Collections.Generic;
using JasperFx.Events;
using Shouldly;

namespace EventTests.Tags;

/// <summary>
/// jasperfx#1418: <c>WithTag</c> has no collection form, so <c>e.WithTag(listOfIds)</c> bound to the generic
/// <c>WithTag&lt;List&lt;T&gt;&gt;</c> and tagged the event with the list itself, which only failed at append
/// time as an unregistered tag type. <c>WithTags</c> tags each element; <c>WithTag</c> refuses a collection.
/// </summary>
public class WithTagsTests
{
    public record struct MemberId(Guid Value);

    [Fact]
    public void with_tags_tags_every_element_with_the_element_type()
    {
        var members = new List<MemberId> { new(Guid.NewGuid()), new(Guid.NewGuid()), new(Guid.NewGuid()) };

        var e = Event.For(new AEvent()).WithTags(members);

        e.Tags.ShouldNotBeNull();
        e.Tags.Count.ShouldBe(3);
        for (var i = 0; i < members.Count; i++)
        {
            e.Tags[i].TagType.ShouldBe(typeof(MemberId));
            e.Tags[i].Value.ShouldBe(members[i]);
        }
    }

    [Fact]
    public void with_tags_on_reference_type_tags_uses_the_element_type()
    {
        IEnumerable<StudentId> students = [new StudentId("s-1"), new StudentId("s-2")];

        var e = Event.For(new AEvent()).WithTags(students);

        e.Tags!.Count.ShouldBe(2);
        e.Tags.ShouldAllBe(x => x.TagType == typeof(StudentId));
    }

    [Fact]
    public void non_generic_with_tags_uses_each_tag_runtime_type()
    {
        IEnumerable<object> tags = [new StudentId("s-1"), new CourseId("c-1")];

        var e = Event.For(new AEvent()).WithTags(tags);

        e.Tags!.Count.ShouldBe(2);
        e.Tags[0].TagType.ShouldBe(typeof(StudentId));
        e.Tags[1].TagType.ShouldBe(typeof(CourseId));
    }

    [Fact]
    public void with_tags_of_an_empty_collection_adds_nothing()
    {
        var e = Event.For(new AEvent()).WithTags(new List<MemberId>());

        (e.Tags ?? []).Count.ShouldBe(0);
    }

    [Fact]
    public void with_tags_refuses_a_null_collection()
    {
        Should.Throw<ArgumentNullException>(() => Event.For(new AEvent()).WithTags((IEnumerable<MemberId>)null!));
        Should.Throw<ArgumentNullException>(() => Event.For(new AEvent()).WithTags((IEnumerable<object>)null!));
    }

    [Fact]
    public void with_tag_refuses_a_collection_and_points_to_with_tags()
    {
        var members = new List<MemberId> { new(Guid.NewGuid()) };
        var e = Event.For(new AEvent());

        // Binds to WithTag<List<MemberId>>, the shape in the issue
        var ex = Should.Throw<ArgumentException>(() => e.WithTag(members));

        ex.Message.ShouldContain("WithTags");
        ex.Message.ShouldContain(typeof(List<MemberId>).ToString().Split('`')[0]);
        (e.Tags ?? []).Count.ShouldBe(0);
    }

    [Fact]
    public void with_tag_refuses_an_array()
    {
        var e = Event.For(new AEvent());

        Should.Throw<ArgumentException>(() => e.WithTag(new[] { new MemberId(Guid.NewGuid()) }))
            .Message.ShouldContain("WithTags");
    }

    [Fact]
    public void with_tag_refuses_a_collection_among_params_tags()
    {
        var e = Event.For(new AEvent());

        Should.Throw<ArgumentException>(() => e.WithTag(new StudentId("s-1"), new List<CourseId> { new("c-1") }))
            .Message.ShouldContain("WithTags");
    }

    [Fact]
    public void with_tag_still_accepts_a_string_tag()
    {
        var e = Event.For(new AEvent()).WithTag("plain-text");

        e.Tags!.Count.ShouldBe(1);
        e.Tags[0].TagType.ShouldBe(typeof(string));
    }
}
