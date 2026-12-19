using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region sample_compliance_dcb_tag_attribute_events

public record RosterStudentId(Guid Value);

public record RosterCourseId(Guid Value);

public record RosterTermId(Guid Value);

// The event declares its own tags: no WithTag() call, no tag rule
public record RosterUpdated(
    [property: DcbTag] RosterStudentId Student,
    [property: DcbTag] RosterCourseId Course,
    string Note);

#endregion

/// <summary>A <c>[DcbTag]</c> member that may be null, in which case the event carries no tag of its type.</summary>
public record RosterNoteAdded([property: DcbTag] RosterCourseId? Course, string Note);

/// <summary>A base type declaring the tag, inherited by <see cref="RosterSeatReserved" />.</summary>
public abstract record RosterCourseEvent([property: DcbTag] RosterCourseId Course);

public record RosterSeatReserved(RosterCourseId Course, int Seats) : RosterCourseEvent(Course);

/// <summary>A <c>[DcbTag]</c> field rather than a property.</summary>
public class RosterStudentFlagged
{
    [DcbTag] public RosterStudentId? Student;

    public string Reason { get; set; } = "";
}

/// <summary>A tag type the <c>[DcbTag]</c> suite never registers.</summary>
public record RosterSectionId(Guid Value);

public record RosterSectionMoved([property: DcbTag] RosterSectionId Section, string Room);

public record RosterAnnouncement(string Text);

// jasperfx#1451: a tag type nothing registers; discovery finds it on the [DcbTag] member of a known event type
public record RosterWingId(Guid Value);

public record RosterWingAssigned([property: DcbTag] RosterWingId Wing, string Room);

[BoundaryAggregate]
public class RosterWingLoad
{
    public int Assignments { get; set; }

    public void Apply(RosterWingAssigned e) => Assignments++;
}

/// <summary>The boundary aggregate the <c>[DcbTag]</c> suite fetches for writing.</summary>
[BoundaryAggregate]
public class RosterLoad
{
    public int Updates { get; set; }
    public int Seats { get; set; }

    public void Apply(RosterUpdated e) => Updates++;

    public void Apply(RosterSeatReserved e) => Seats += e.Seats;
}

/// <summary>
/// <c>[DcbTag]</c> (jasperfx#1342): an event type declares its own DCB tags on its properties and fields, and the shared
/// <see cref="EventRegistry.ApplyEventTags" /> turns them into tags wherever the event is built. Also pins the rule the
/// shared code applies to every tag source: a tag of a type the store never registered is refused, explicit
/// <c>WithTag</c> tags included (marten#6226).
/// </summary>
[RequiresCapability("SupportsSharedTagSources")]
public abstract class DcbTagAttributeCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static void baseConfiguration(ComplianceStoreConfig config)
    {
        config.SchemaName = "compliance_dcb_tag_attribute";

        config.AddEventType<RosterUpdated>();
        config.AddEventType<RosterNoteAdded>();
        config.AddEventType<RosterSeatReserved>();
        config.AddEventType<RosterStudentFlagged>();
        config.AddEventType<RosterAnnouncement>();

        // RosterSectionMoved is deliberately not registered: its tag type is the unregistered one the refusal facts
        // need, and a store that discovers [DcbTag] member types (jasperfx#1451) would register it from a known event

        #region sample_compliance_dcb_tag_attribute_registration

        // [DcbTag] never registers a tag type by itself
        config.RegisterTagType<RosterStudentId>("roster_student");
        config.RegisterTagType<RosterCourseId>("roster_course");
        config.RegisterTagType<RosterTermId>("roster_term");

        #endregion
    }

    private static readonly Action<ComplianceStoreConfig> _configuration = baseConfiguration;

    /// <summary>
    /// jasperfx#1451: an event type with a [DcbTag] member whose tag type nothing registers. Its own schema, because a
    /// discovered tag type is a tag table on a store with a schema.
    /// </summary>
    private static readonly Action<ComplianceStoreConfig> _discoveredMemberConfiguration = config =>
    {
        config.SchemaName = "compliance_dcb_tag_discovered";

        config.AutoDiscoverTagTypes();
        config.AddEventType<RosterWingAssigned>();
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private void SkipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsSharedTagSources,
            "This event store does not apply the shared EventRegistry.ApplyEventTags when it builds an event (jasperfx#1342).");

    private async Task<IReadOnlyList<IEvent>> queryAsync<TTag>(TTag tag) where TTag : notnull
    {
        await using var session = OpenSession();
        return await EventsFor(session).QueryByTagsAsync(new EventTagQuery().Or(tag), Cancellation);
    }

    private async Task appendAsync(params object[] events)
    {
        await using var session = OpenSession();
        foreach (var @event in events)
        {
            EventsFor(session).StartStream(Guid.NewGuid(), @event);
        }

        await SaveChangesAsync(session);
    }

    [Fact]
    public async Task dcb_tag_members_tag_an_ordinary_append()
    {
        SkipUnlessSupported();

        var student = new RosterStudentId(Guid.NewGuid());
        var course = new RosterCourseId(Guid.NewGuid());

        await using (var session = OpenSession())
        {
            var stream = Guid.NewGuid();
            EventsFor(session).StartStream(stream, new RosterUpdated(student, course, "enrolled"));
            await SaveChangesAsync(session);

            EventsFor(session).Append(stream, new RosterUpdated(student, course, "moved seat"));
            await SaveChangesAsync(session);
        }

        (await queryAsync(student)).Count.ShouldBe(2);
        (await queryAsync(course)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task an_envelope_built_first_carries_the_tags()
    {
        SkipUnlessSupported();

        var student = new RosterStudentId(Guid.NewGuid());
        var course = new RosterCourseId(Guid.NewGuid());

        await using var session = OpenSession();
        var built = EventsFor(session).BuildEvent(new RosterUpdated(student, course, "built"));

        built.Tags.ShouldNotBeNull();
        built.Tags.ShouldContain(new EventTag(typeof(RosterStudentId), student));
        built.Tags.ShouldContain(new EventTag(typeof(RosterCourseId), course));
    }

    [Fact]
    public async Task a_null_member_adds_no_tag()
    {
        SkipUnlessSupported();

        var course = new RosterCourseId(Guid.NewGuid());

        await appendAsync(new RosterNoteAdded(null, "no course yet"), new RosterNoteAdded(course, "for the course"));

        var found = await queryAsync(course);
        found.Count.ShouldBe(1);
        found[0].Data.ShouldBeOfType<RosterNoteAdded>().Note.ShouldBe("for the course");
    }

    [Fact]
    public async Task an_explicit_tag_wins_over_the_member()
    {
        SkipUnlessSupported();

        var student = new RosterStudentId(Guid.NewGuid());
        var declared = new RosterCourseId(Guid.NewGuid());
        var overridden = new RosterCourseId(Guid.NewGuid());

        var explicitly = new Event<RosterUpdated>(new RosterUpdated(student, declared, "transfer"));
        explicitly.WithTag(overridden);

        await appendAsync(explicitly);

        (await queryAsync(overridden)).Count.ShouldBe(1);
        (await queryAsync(declared)).Count.ShouldBe(0);

        // ...and the member of the other tag type still lands
        (await queryAsync(student)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_member_declared_on_a_base_type_tags_the_derived_event()
    {
        SkipUnlessSupported();

        var course = new RosterCourseId(Guid.NewGuid());

        await appendAsync(new RosterSeatReserved(course, 3));

        var found = await queryAsync(course);
        found.Count.ShouldBe(1);
        found[0].Data.ShouldBeOfType<RosterSeatReserved>().Seats.ShouldBe(3);
    }

    [Fact]
    public async Task a_field_can_carry_the_tag()
    {
        SkipUnlessSupported();

        var student = new RosterStudentId(Guid.NewGuid());

        await appendAsync(new RosterStudentFlagged { Student = student, Reason = "late" });

        (await queryAsync(student)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_dcb_tag_member_type_is_discovered_without_registering_it()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsDcbTagMemberDiscovery,
            "This event store does not discover the tag types of [DcbTag] members (jasperfx#1451).");
        await theFixture.ConfigureAsync(_discoveredMemberConfiguration);

        var wing = new RosterWingId(Guid.NewGuid());
        await appendAsync(new RosterWingAssigned(wing, "101"), new RosterWingAssigned(new RosterWingId(Guid.NewGuid()), "102"));

        var registration = theFixture.Registry.ShouldBeAssignableTo<EventRegistry>()!.FindTagType(typeof(RosterWingId));
        registration.ShouldNotBeNull();
        registration.SimpleType.ShouldBe(typeof(Guid));
        registration.AggregateType.ShouldBeNull();

        var events = await queryAsync(wing);
        events.Select(x => x.Data).ShouldBe([new RosterWingAssigned(wing, "101")]);

        await using var session = OpenSession();
        var boundary = await EventsFor(session).FetchForWritingByTags<RosterWingLoad>(new EventTagQuery().Or(wing), Cancellation);
        boundary.Aggregate.ShouldNotBeNull();
        boundary.Aggregate.Assignments.ShouldBe(1);

        boundary.AppendOne(new RosterWingAssigned(wing, "103"));
        await SaveChangesAsync(session);

        (await queryAsync(wing)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task a_member_of_an_unregistered_tag_type_is_refused()
    {
        SkipUnlessSupported();

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => appendAsync(new RosterSectionMoved(new RosterSectionId(Guid.NewGuid()), "B-12")));

        ex.Message.ShouldContain("not a registered tag type");
        ex.Message.ShouldContain(nameof(RosterSectionId));
    }

    /// <summary>
    /// marten#6226: a store that does not know a tag type drops the tag on write, so a projection grouping by it builds
    /// from the in-memory tag inline and from nothing async. The shared code refuses it when the event is built.
    /// </summary>
    [Fact]
    public async Task an_explicit_tag_of_an_unregistered_tag_type_is_refused()
    {
        SkipUnlessSupported();

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await using var session = OpenSession();
            var announcement = EventsFor(session).BuildEvent(new RosterAnnouncement("room change"));
            announcement.WithTag(new RosterSectionId(Guid.NewGuid()));

            EventsFor(session).StartStream(Guid.NewGuid(), announcement);
            await SaveChangesAsync(session);
        });

        ex.Message.ShouldContain("not a registered tag type");
        ex.Message.ShouldContain(nameof(RosterSectionId));
    }

    [Fact]
    public async Task a_boundary_appends_by_the_declared_tags()
    {
        SkipUnlessSupported();

        var course = new RosterCourseId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);

        await appendAsync(new RosterSeatReserved(course, 2));

        await using (var session = OpenSession())
        {
            var boundary = await EventsFor(session).FetchForWritingByTags<RosterLoad>(query, Cancellation);
            boundary.Aggregate.ShouldNotBeNull().Seats.ShouldBe(2);

            // No WithTag, and nothing to infer from: the declared tags are what the boundary appends by
            boundary.AppendOne(new RosterUpdated(new RosterStudentId(Guid.NewGuid()), course, "joined"));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        var load = await EventsFor(reader).AggregateByTagsAsync<RosterLoad>(query, Cancellation);
        load.ShouldNotBeNull();
        load.Seats.ShouldBe(2);
        load.Updates.ShouldBe(1);
    }

    [Fact]
    public async Task a_declared_tag_is_part_of_the_consistency_boundary()
    {
        SkipUnlessSupported();

        var course = new RosterCourseId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);

        await using var session1 = OpenSession();
        var boundary = await EventsFor(session1).FetchForWritingByTags<RosterLoad>(query, Cancellation);

        // Someone else reserves a seat in the course, tagged only by its [DcbTag] member
        await appendAsync(new RosterSeatReserved(course, 1));

        boundary.AppendOne(new RosterSeatReserved(course, 1));

        var thrown = await Should.ThrowAsync<Exception>(() => SaveChangesAsync(session1));
        (thrown is DcbConcurrencyException
         || thrown is AggregateException aggregate
         && aggregate.Flatten().InnerExceptions.Any(x => x is DcbConcurrencyException))
            .ShouldBeTrue($"Expected a DcbConcurrencyException, but got {thrown.GetType().FullName}: {thrown.Message}");
    }

    [Fact]
    public async Task declared_tags_compose_with_tag_rules()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsTagRules,
            "This event store does not apply tag rules (TagWith / TagEventsBy, jasperfx#1343).");

        var ruleCourse = new RosterCourseId(Guid.NewGuid());
        var term = new RosterTermId(Guid.NewGuid());

        await theFixture.ConfigureAsync(config =>
        {
            baseConfiguration(config);

            // A rule of a tag type the event already declares is left alone...
            config.TagWith<RosterUpdated>(_ => ruleCourse);

            // ...and one of another tag type adds to it
            config.TagEventsBy(data => data is RosterUpdated ? [term] : null);
        });

        var student = new RosterStudentId(Guid.NewGuid());
        var course = new RosterCourseId(Guid.NewGuid());

        await appendAsync(new RosterUpdated(student, course, "composed"));

        (await queryAsync(course)).Count.ShouldBe(1);
        (await queryAsync(ruleCourse)).Count.ShouldBe(0);
        (await queryAsync(term)).Count.ShouldBe(1);
        (await queryAsync(student)).Count.ShouldBe(1);
    }
}
