using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region sample_compliance_dcb_tag_type_definitions

// Strong-typed tag identifiers
public record StudentId(Guid Value);

public record CourseId(Guid Value);

#endregion

#region sample_compliance_dcb_domain_events

public record StudentEnrolled(string StudentName, string CourseName);

public record AssignmentSubmitted(string AssignmentName, int Score);

public record StudentDropped(string Reason);

#endregion

/// <summary>
/// Event carrying tag-typed properties, so the store can infer its tags without WithTag()
/// </summary>
public record StudentGraded(StudentId StudentId, CourseId CourseId, int Grade);

/// <summary>
/// Event with NO tag-typed properties -- tag inference must fail loudly
/// </summary>
public record SystemNotification(string Message);

/// <summary>
/// A plain document, loaded in the same batch as a tag read (marten#6412): Marten's <c>Bug6310Note</c>.
/// </summary>
public class ComplianceBatchedNote
{
    public Guid Id { get; set; }
    public string Text { get; set; } = "";
}

#region sample_compliance_dcb_aggregate

public partial class StudentCourseEnrollment
{
    public Guid Id { get; set; }
    public string StudentName { get; set; } = "";
    public string CourseName { get; set; } = "";
    public List<string> Assignments { get; set; } = new();
    public bool IsDropped { get; set; }

    public void Apply(StudentEnrolled e)
    {
        StudentName = e.StudentName;
        CourseName = e.CourseName;
    }

    public void Apply(AssignmentSubmitted e)
    {
        Assignments.Add(e.AssignmentName);
    }

    public void Apply(StudentDropped e)
    {
        IsDropped = true;
    }
}

#endregion

#region sample_compliance_dcb_boundary_aggregate

/// <summary>
/// A pure DCB boundary aggregate: conventional Apply methods, but no Id property and no
/// [AggregateIdentity], because it is defined by a tag query spanning streams rather than by
/// being keyed to one stream. <see cref="BoundaryAggregateAttribute"/> is what opts it into
/// source-generated evolver emission; without it the generator cannot infer a TId and emits
/// nothing.
/// </summary>
/// <remarks>
/// Deliberately not registered in the suite's configuration -- neither snapshotted nor declared
/// as a live aggregation. A store discovers a DCB aggregate lazily on first use, so the whole
/// resolution path this type covers is the one that runs inside
/// <c>AggregateByTagsAsync</c>/<c>FetchForWritingByTags</c>. See jasperfx#718.
/// </remarks>
[BoundaryAggregate]
public class CourseLoad
{
    public int Enrollments { get; set; }
    public int Assignments { get; set; }

    public void Apply(StudentEnrolled e)
    {
        Enrollments++;
    }

    public void Apply(AssignmentSubmitted e)
    {
        Assignments++;
    }

    public void Apply(StudentDropped e)
    {
        Enrollments--;
    }
}

#endregion

/// <summary>
/// jasperfx#1454: <see cref="CourseLoad" /> without <see cref="BoundaryAggregateAttribute" />. The
/// <c>AggregateByTagsAsync</c> / <c>FetchForWritingByTags</c> calls in this suite are what make it a boundary aggregate:
/// the source generator emits its <c>string</c>-keyed evolver and registers it with
/// <see cref="GeneratedBoundaryAggregateAttribute" />, which a store reads through
/// <see cref="BoundaryAggregates.IsBoundaryAggregate" />.
/// </summary>
public class InferredCourseLoad
{
    public int Enrollments { get; set; }
    public int Assignments { get; set; }

    public void Apply(StudentEnrolled e)
    {
        Enrollments++;
    }

    public void Apply(AssignmentSubmitted e)
    {
        Assignments++;
    }
}

#region Tag type discovery from a projection identity (jasperfx#1349)

/// <summary>
/// A strong-typed identifier that is never registered as a tag type: it becomes one only because a projection is
/// keyed by it.
/// </summary>
public readonly record struct HelpdeskTicketId(Guid Value);

public record TicketRaised(string Title);

public record TicketTriaged(string Priority);

/// <summary>
/// Snapshotted inline, so its projection is keyed by <see cref="HelpdeskTicketId" />.
/// </summary>
public partial class HelpdeskTicket
{
    public HelpdeskTicketId Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Priority { get; set; }

    public static HelpdeskTicket Create(IEvent<TicketRaised> e) =>
        new() { Id = new HelpdeskTicketId(e.StreamId), Title = e.Data.Title };

    public void Apply(TicketTriaged e) => Priority = e.Priority;
}

#endregion

/// <summary>
/// Dynamic Consistency Boundary behavior: tagging events, querying and aggregating across streams
/// by tag, and the FetchForWritingByTags optimistic consistency check -- direct and batched.
/// </summary>
public abstract partial class DcbTagQueryAndConsistencyCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    #region sample_compliance_dcb_registering_tag_types

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_dcb";

        config.AddEventType<StudentEnrolled>();
        config.AddEventType<AssignmentSubmitted>();
        config.AddEventType<StudentDropped>();
        config.AddEventType<StudentGraded>();

        // Each tag type gets its own table, and is associated with the aggregate it bounds
        config.RegisterTagType<StudentId>("student", typeof(StudentCourseEnrollment));
        config.RegisterTagType<CourseId>("course", typeof(StudentCourseEnrollment));

        config.LiveAggregation<StudentCourseEnrollment>();
    };

    #endregion

    /// <summary>
    /// Same as the standard configuration except CourseId is registered with no aggregate
    /// association, so events tagged only with a course have nowhere to route.
    /// </summary>
    private static readonly Action<ComplianceStoreConfig> _unroutedCourseTagConfiguration = config =>
    {
        config.SchemaName = "compliance_dcb";

        config.AddEventType<StudentEnrolled>();
        config.AddEventType<StudentGraded>();

        config.RegisterTagType<StudentId>("student", typeof(StudentCourseEnrollment));
        config.RegisterTagType<CourseId>("course");

        config.LiveAggregation<StudentCourseEnrollment>();
    };

    /// <summary>
    /// jasperfx#1349: a projection keyed by a strong-typed identifier, and no RegisterTagType for it. Its own schema,
    /// because a discovered tag type is a tag table on a store with a schema.
    /// </summary>
    private static readonly Action<ComplianceStoreConfig> _discoveredTagTypeConfiguration = config =>
    {
        config.SchemaName = "compliance_dcb_discovered";

        config.AutoDiscoverTagTypes();

        config.AddEventType<TicketRaised>();
        config.AddEventType<TicketTriaged>();

        config.RegisterValueType<HelpdeskTicketId>();
        config.Snapshot<HelpdeskTicket>(SnapshotLifecycle.Inline);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    [Fact]
    public async Task can_query_events_by_single_tag()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();

        #region sample_compliance_dcb_tagging_events

        var enrolled = EventsFor(session).BuildEvent(new StudentEnrolled("Alice", "Math"));
        enrolled.WithTag(studentId, courseId);
        EventsFor(session).Append(streamId, enrolled);
        await SaveChangesAsync(session);

        #endregion

        #region sample_compliance_dcb_query_by_single_tag

        var query = new EventTagQuery().Or<StudentId>(studentId);
        var events = await EventsFor(session).QueryByTagsAsync(query, Cancellation);

        #endregion

        events.Count.ShouldBe(1);
        events[0].Data.ShouldBeOfType<StudentEnrolled>().StudentName.ShouldBe("Alice");
    }

    [Fact]
    public async Task can_query_events_by_multiple_tags_with_or()
    {
        var student1 = new StudentId(Guid.NewGuid());
        var student2 = new StudentId(Guid.NewGuid());
        var course = new CourseId(Guid.NewGuid());

        await using var session = OpenSession();

        var e1 = EventsFor(session).BuildEvent(new StudentEnrolled("Alice", "Math"));
        e1.WithTag(student1, course);
        EventsFor(session).Append(Guid.NewGuid(), e1);

        var e2 = EventsFor(session).BuildEvent(new StudentEnrolled("Bob", "Math"));
        e2.WithTag(student2, course);
        EventsFor(session).Append(Guid.NewGuid(), e2);

        await SaveChangesAsync(session);

        #region sample_compliance_dcb_query_multiple_tags_or

        var query = new EventTagQuery()
            .Or<StudentId>(student1)
            .Or<StudentId>(student2);

        var events = await EventsFor(session).QueryByTagsAsync(query, Cancellation);

        #endregion

        events.Count.ShouldBe(2);
    }

    [Fact]
    public async Task can_query_events_across_distinct_tag_types_with_or()
    {
        // The core DCB boundary case: events on different streams carry DIFFERENT single tags and the
        // query OR-combines distinct tag types. Each matching event carries only one of the queried
        // tag types -- a regression guard against an INNER JOIN that would require every event to
        // carry all queried tag types, collapsing this query to zero rows.
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var session = OpenSession();

        var enrolled = EventsFor(session).BuildEvent(new StudentEnrolled("Alice", "Math"));
        enrolled.WithTag(studentId);
        EventsFor(session).Append(Guid.NewGuid(), enrolled);

        var submitted = EventsFor(session).BuildEvent(new AssignmentSubmitted("HW1", 95));
        submitted.WithTag(courseId);
        EventsFor(session).Append(Guid.NewGuid(), submitted);

        await SaveChangesAsync(session);

        var query = new EventTagQuery()
            .Or<StudentId>(studentId)
            .Or<CourseId>(courseId);

        var events = await EventsFor(session).QueryByTagsAsync(query, Cancellation);
        events.Count.ShouldBe(2);
        events.ShouldContain(e => e.Data is StudentEnrolled);
        events.ShouldContain(e => e.Data is AssignmentSubmitted);
    }

    [Fact]
    public async Task can_query_events_by_tag_with_event_type_filter()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();

        var enrolled = EventsFor(session).BuildEvent(new StudentEnrolled("Alice", "Math"));
        enrolled.WithTag(studentId, courseId);

        var submitted = EventsFor(session).BuildEvent(new AssignmentSubmitted("HW1", 95));
        submitted.WithTag(studentId, courseId);

        EventsFor(session).Append(streamId, enrolled, submitted);
        await SaveChangesAsync(session);

        #region sample_compliance_dcb_query_by_event_type

        var query = new EventTagQuery()
            .Or<AssignmentSubmitted, StudentId>(studentId);

        var events = await EventsFor(session).QueryByTagsAsync(query, Cancellation);

        #endregion

        events.Count.ShouldBe(1);
        events[0].Data.ShouldBeOfType<AssignmentSubmitted>().AssignmentName.ShouldBe("HW1");
    }

    [Fact]
    public async Task query_returns_empty_when_no_matching_tags()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var otherStudentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var session = OpenSession();
        await AppendTaggedEventAsync(session, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId,
            courseId);

        var query = new EventTagQuery().Or<StudentId>(otherStudentId);
        var events = await EventsFor(session).QueryByTagsAsync(query, Cancellation);
        events.Count.ShouldBe(0);
    }

    [Fact]
    public async Task can_aggregate_events_by_tags()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();

        var enrolled = EventsFor(session).BuildEvent(new StudentEnrolled("Alice", "Math"));
        enrolled.WithTag(studentId, courseId);

        var submitted = EventsFor(session).BuildEvent(new AssignmentSubmitted("HW1", 95));
        submitted.WithTag(studentId, courseId);

        EventsFor(session).Append(streamId, enrolled, submitted);
        await SaveChangesAsync(session);

        #region sample_compliance_dcb_aggregate_by_tags

        var query = new EventTagQuery()
            .Or<StudentId>(studentId)
            .Or<CourseId>(courseId);

        var aggregate = await EventsFor(session).AggregateByTagsAsync<StudentCourseEnrollment>(query, Cancellation);

        #endregion

        aggregate.ShouldNotBeNull();
        aggregate.StudentName.ShouldBe("Alice");
        aggregate.CourseName.ShouldBe("Math");
        aggregate.Assignments.ShouldContain("HW1");
    }

    [Fact]
    public async Task aggregate_by_tags_returns_null_when_no_events()
    {
        var studentId = new StudentId(Guid.NewGuid());

        await using var session = OpenSession();

        var query = new EventTagQuery().Or<StudentId>(studentId);
        var aggregate = await EventsFor(session).AggregateByTagsAsync<StudentCourseEnrollment>(query, Cancellation);
        aggregate.ShouldBeNull();
    }

    #region sample_compliance_dcb_identity_less_boundary_aggregate

    [Fact]
    public async Task can_aggregate_by_tags_into_identity_less_boundary_aggregate()
    {
        // CourseLoad has no Id and no [AggregateIdentity] -- a store that resolves a boundary
        // aggregate through single-stream identity resolution fails here rather than treating
        // [BoundaryAggregate] as an opt-out. The fold has to happen over events that actually
        // matched: an empty boundary never reaches the aggregator at all, so it passes on a
        // store that cannot fold the type. See jasperfx#718.
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();

        var enrolled = EventsFor(session).BuildEvent(new StudentEnrolled("Alice", "Math"));
        enrolled.WithTag(studentId, courseId);

        var submitted = EventsFor(session).BuildEvent(new AssignmentSubmitted("HW1", 95));
        submitted.WithTag(studentId, courseId);

        EventsFor(session).Append(streamId, enrolled, submitted);
        await SaveChangesAsync(session);

        var query = new EventTagQuery().Or<StudentId>(studentId);
        var aggregate = await EventsFor(session).AggregateByTagsAsync<CourseLoad>(query, Cancellation);

        aggregate.ShouldNotBeNull();
        aggregate.Enrollments.ShouldBe(1);
        aggregate.Assignments.ShouldBe(1);
    }

    [Fact]
    public async Task can_fetch_for_writing_by_tags_with_identity_less_boundary_aggregate()
    {
        // Same identity-less type through the write surface, again with matching events present so
        // the aggregator is genuinely resolved before anything is appended.
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var session1 = OpenSession();
        await AppendTaggedEventAsync(session1, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId,
            courseId);

        await using var session2 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundary = await EventsFor(session2).FetchForWritingByTags<CourseLoad>(query, Cancellation);

        boundary.Aggregate.ShouldNotBeNull();
        boundary.Aggregate!.Enrollments.ShouldBe(1);
        boundary.LastSeenSequence.ShouldBeGreaterThan(0);

        var submitted = EventsFor(session2).BuildEvent(new AssignmentSubmitted("HW1", 95));
        submitted.WithTag(studentId, courseId);
        boundary.AppendOne(submitted);

        await SaveChangesAsync(session2);

        await using var session3 = OpenSession();
        var after = await EventsFor(session3).AggregateByTagsAsync<CourseLoad>(query, Cancellation);
        after.ShouldNotBeNull();
        after.Enrollments.ShouldBe(1);
        after.Assignments.ShouldBe(1);
    }

    [Fact]
    public async Task can_fetch_for_writing_by_tags_with_a_boundary_aggregate_inferred_from_its_use()
    {
        Assert.SkipUnless(theFixture.SupportsInferredBoundaryAggregates,
            "This event store decides a boundary aggregate's identity from [BoundaryAggregate] alone (jasperfx#1454).");

        // InferredCourseLoad carries no [BoundaryAggregate]: these calls are what make it a boundary aggregate
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var session1 = OpenSession();
        await AppendTaggedEventAsync(session1, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId,
            courseId);

        await using var session2 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundary = await EventsFor(session2).FetchForWritingByTags<InferredCourseLoad>(query, Cancellation);

        boundary.Aggregate.ShouldNotBeNull();
        boundary.Aggregate!.Enrollments.ShouldBe(1);

        var submitted = EventsFor(session2).BuildEvent(new AssignmentSubmitted("HW1", 95));
        submitted.WithTag(studentId, courseId);
        boundary.AppendOne(submitted);

        await SaveChangesAsync(session2);

        await using var session3 = OpenSession();
        var after = await EventsFor(session3).AggregateByTagsAsync<InferredCourseLoad>(query, Cancellation);
        after.ShouldNotBeNull();
        after.Enrollments.ShouldBe(1);
        after.Assignments.ShouldBe(1);
    }

    #endregion

    [Fact]
    public async Task can_fetch_for_writing_by_tags_happy_path()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var session1 = OpenSession();
        await AppendTaggedEventAsync(session1, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId,
            courseId);

        #region sample_compliance_dcb_fetch_for_writing_by_tags

        await using var session2 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundary = await EventsFor(session2).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);

        // Current state -- Aggregate may be null when no events matched yet
        var aggregate = boundary.Aggregate;
        var lastSequence = boundary.LastSeenSequence;

        var assignment = EventsFor(session2).BuildEvent(new AssignmentSubmitted("HW1", 95));
        assignment.WithTag(studentId, courseId);
        boundary.AppendOne(assignment);

        // Throws DcbConcurrencyException if another session appended matching events since the read
        await SaveChangesAsync(session2);

        #endregion

        boundary.Aggregate.ShouldNotBeNull();
        boundary.Aggregate!.StudentName.ShouldBe("Alice");
        boundary.Events.Count.ShouldBe(1);
        lastSequence.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task fetch_for_writing_appends_to_existing_tag_derived_stream_without_collision()
    {
        // Seed the student's stream using the tag value as the stream id, so the boundary's
        // tag-derived routing targets a PRE-EXISTING stream on save. A boundary that unconditionally
        // starts a new stream here throws an existing-stream-collision error.
        var studentId = new StudentId(Guid.NewGuid());

        await using var session1 = OpenSession();
        await AppendTaggedEventAsync(session1, studentId.Value, new StudentEnrolled("Alice", "Math"), studentId);

        await using var session2 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundary = await EventsFor(session2).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);

        var submitted = EventsFor(session2).BuildEvent(new AssignmentSubmitted("HW1", 95));
        submitted.WithTag(studentId);
        boundary.AppendOne(submitted);

        await Should.NotThrowAsync(async () => await SaveChangesAsync(session2));

        await using var session3 = OpenSession();
        var events = await EventsFor(session3)
            .QueryByTagsAsync(new EventTagQuery().Or<StudentId>(studentId), Cancellation);
        events.ShouldContain(e => e.Data is AssignmentSubmitted);
    }

    [Fact]
    public async Task fetch_for_writing_by_tags_detects_concurrency_violation()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        await using var seed = OpenSession();
        await AppendTaggedEventAsync(seed, streamId, new StudentEnrolled("Alice", "Math"), studentId, courseId);

        await using var session1 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundary = await EventsFor(session1).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);

        // Another session appends a matching event BEFORE session 1 saves
        await using var session2 = OpenSession();
        await AppendTaggedEventAsync(session2, streamId, new AssignmentSubmitted("HW-conflict", 50), studentId,
            courseId);

        var assignment = EventsFor(session1).BuildEvent(new AssignmentSubmitted("HW1", 95));
        assignment.WithTag(studentId, courseId);
        boundary.AppendOne(assignment);

        await ShouldFailWithAsync<DcbConcurrencyException>(async () => await SaveChangesAsync(session1));
    }

    [Fact]
    public async Task fetch_for_writing_by_tags_no_violation_when_unrelated_events_appended()
    {
        var student1 = new StudentId(Guid.NewGuid());
        var student2 = new StudentId(Guid.NewGuid());
        var course = new CourseId(Guid.NewGuid());

        await using var seed = OpenSession();
        await AppendTaggedEventAsync(seed, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), student1, course);

        await using var session1 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(student1);
        var boundary = await EventsFor(session1).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);

        // A different student's event must NOT conflict
        await using var session2 = OpenSession();
        await AppendTaggedEventAsync(session2, Guid.NewGuid(), new StudentEnrolled("Bob", "Math"), student2, course);

        var assignment = EventsFor(session1).BuildEvent(new AssignmentSubmitted("HW1", 95));
        assignment.WithTag(student1, course);
        boundary.AppendOne(assignment);

        await Should.NotThrowAsync(async () => await SaveChangesAsync(session1));
    }

    [Fact]
    public async Task events_across_multiple_streams_can_be_queried_by_tag()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var course1 = new CourseId(Guid.NewGuid());
        var course2 = new CourseId(Guid.NewGuid());

        await using var session = OpenSession();

        var enrolled1 = EventsFor(session).BuildEvent(new StudentEnrolled("Alice", "Math"));
        enrolled1.WithTag(studentId, course1);
        EventsFor(session).Append(Guid.NewGuid(), enrolled1);

        var enrolled2 = EventsFor(session).BuildEvent(new StudentEnrolled("Alice", "Science"));
        enrolled2.WithTag(studentId, course2);
        EventsFor(session).Append(Guid.NewGuid(), enrolled2);

        await SaveChangesAsync(session);

        var query = new EventTagQuery().Or<StudentId>(studentId);
        var events = await EventsFor(session).QueryByTagsAsync(query, Cancellation);

        events.Count.ShouldBe(2);
    }

    [Fact]
    public async Task query_events_ordered_by_sequence()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();

        var enrolled = EventsFor(session).BuildEvent(new StudentEnrolled("Alice", "Math"));
        enrolled.WithTag(studentId, courseId);

        var hw1 = EventsFor(session).BuildEvent(new AssignmentSubmitted("HW1", 90));
        hw1.WithTag(studentId, courseId);

        var hw2 = EventsFor(session).BuildEvent(new AssignmentSubmitted("HW2", 85));
        hw2.WithTag(studentId, courseId);

        EventsFor(session).Append(streamId, enrolled, hw1, hw2);
        await SaveChangesAsync(session);

        var query = new EventTagQuery().Or<StudentId>(studentId);
        var events = await EventsFor(session).QueryByTagsAsync(query, Cancellation);

        events.Count.ShouldBe(3);
        events[0].Sequence.ShouldBeLessThan(events[1].Sequence);
        events[1].Sequence.ShouldBeLessThan(events[2].Sequence);
    }

    [Fact]
    public async Task fetch_for_writing_with_empty_result_still_enforces_consistency()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var session1 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundary = await EventsFor(session1).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);

        boundary.Aggregate.ShouldBeNull();
        boundary.Events.Count.ShouldBe(0);
        boundary.LastSeenSequence.ShouldBe(0);

        await using var session2 = OpenSession();
        await AppendTaggedEventAsync(session2, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId,
            courseId);

        var e = EventsFor(session1).BuildEvent(new StudentEnrolled("Alice", "Math"));
        e.WithTag(studentId, courseId);
        boundary.AppendOne(e);

        await ShouldFailWithAsync<DcbConcurrencyException>(async () => await SaveChangesAsync(session1));
    }

    [Fact]
    public async Task can_fetch_for_writing_by_tags_via_batch_query()
    {
        SkipUnlessBatchedQueries();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var seed = OpenSession();
        await AppendTaggedEventAsync(seed, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId, courseId);

        await using var session2 = OpenSession();
        var batch = CreateBatch(session2);
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundaryTask = batch.FetchForWritingByTags<StudentCourseEnrollment>(query);
        await batch.Execute(Cancellation);

        var boundary = await boundaryTask;
        boundary.Aggregate.ShouldNotBeNull();
        boundary.Aggregate!.StudentName.ShouldBe("Alice");
        boundary.Events.Count.ShouldBe(1);
        boundary.LastSeenSequence.ShouldBeGreaterThan(0);

        var assignment = EventsFor(session2).BuildEvent(new AssignmentSubmitted("HW1", 95));
        assignment.WithTag(studentId, courseId);
        boundary.AppendOne(assignment);
        await SaveChangesAsync(session2);
    }

    [Fact]
    public async Task batch_query_fetch_for_writing_by_tags_detects_concurrency_violation()
    {
        SkipUnlessBatchedQueries();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        await using var seed = OpenSession();
        await AppendTaggedEventAsync(seed, streamId, new StudentEnrolled("Alice", "Math"), studentId, courseId);

        await using var session1 = OpenSession();
        var batch = CreateBatch(session1);
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundaryTask = batch.FetchForWritingByTags<StudentCourseEnrollment>(query);
        await batch.Execute(Cancellation);
        var boundary = await boundaryTask;

        await using var session2 = OpenSession();
        await AppendTaggedEventAsync(session2, streamId, new AssignmentSubmitted("HW-conflict", 50), studentId,
            courseId);

        var assignment = EventsFor(session1).BuildEvent(new AssignmentSubmitted("HW1", 95));
        assignment.WithTag(studentId, courseId);
        boundary.AppendOne(assignment);

        await ShouldFailWithAsync<DcbConcurrencyException>(async () => await SaveChangesAsync(session1));
    }

    #region sample_compliance_dcb_events_exist_async

    [Fact]
    public async Task events_exist_returns_true_when_matching_events_found()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var session = OpenSession();
        await AppendTaggedEventAsync(session, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId,
            courseId);

        // Existence check -- no event loading
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var exists = await EventsFor(session).EventsExistAsync(query, Cancellation);
        exists.ShouldBeTrue();
    }

    #endregion

    [Fact]
    public async Task events_exist_returns_false_when_no_matching_events()
    {
        var studentId = new StudentId(Guid.NewGuid());

        await using var session = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var exists = await EventsFor(session).EventsExistAsync(query, Cancellation);
        exists.ShouldBeFalse();
    }

    [Fact]
    public async Task events_exist_with_event_type_filter()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var session = OpenSession();
        await AppendTaggedEventAsync(session, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId,
            courseId);

        var query1 = new EventTagQuery().Or<StudentEnrolled, StudentId>(studentId);
        (await EventsFor(session).EventsExistAsync(query1, Cancellation)).ShouldBeTrue();

        // No AssignmentSubmitted was appended
        var query2 = new EventTagQuery().Or<AssignmentSubmitted, StudentId>(studentId);
        (await EventsFor(session).EventsExistAsync(query2, Cancellation)).ShouldBeFalse();
    }

    [Fact]
    public async Task events_exist_via_batch_query_positive()
    {
        SkipUnlessBatchedQueries();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var seed = OpenSession();
        await AppendTaggedEventAsync(seed, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId, courseId);

        await using var session2 = OpenSession();
        var batch = CreateBatch(session2);
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var existsTask = batch.EventsExist(query);
        await batch.Execute(Cancellation);

        (await existsTask).ShouldBeTrue();
    }

    [Fact]
    public async Task events_exist_via_batch_query_negative()
    {
        SkipUnlessBatchedQueries();

        var studentId = new StudentId(Guid.NewGuid());

        await using var session = OpenSession();
        var batch = CreateBatch(session);
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var existsTask = batch.EventsExist(query);
        await batch.Execute(Cancellation);

        (await existsTask).ShouldBeFalse();
    }

    #region Batched tag reads (jasperfx#1472)

    // Ported from Marten's dcb_tag_queries_in_a_batch (Polecat has a same-named class with the same facts). The
    // tenant fact is in DcbConjoinedTenancyCompliance. Marten's first fact also loads a document in the same batch:
    // that is a_query_session_batch_loads_a_document_beside_its_tag_reads, behind IComplianceBatch.Load (marten#6412).

    private void SkipUnlessBatchedTagQueries()
    {
        SkipUnlessBatchedQueries();
        Assert.SkipUnless(theFixture.SupportsBatchedTagQueries,
            "This store's compliance batch does not implement the batched tag reads (jasperfx#1472).");
    }

    private async Task AppendOnTwoStreamsAsync(StudentId studentId, CourseId courseId, string studentName,
        string assignment)
    {
        await using var session = OpenSession();
        var enrolled = EventsFor(session).BuildEvent(new StudentEnrolled(studentName, "Math"));
        enrolled.WithTag(studentId, courseId);
        EventsFor(session).Append(Guid.NewGuid(), enrolled);

        var submitted = EventsFor(session).BuildEvent(new AssignmentSubmitted(assignment, 90));
        submitted.WithTag(studentId, courseId);
        EventsFor(session).Append(Guid.NewGuid(), submitted);

        await SaveChangesAsync(session);
    }

    // Marten dcb_tag_queries_in_a_batch.query_and_aggregate_by_tags_in_a_query_session_batch
    [Fact]
    public async Task query_and_aggregate_by_tags_in_a_query_session_batch()
    {
        SkipUnlessBatchedTagQueries();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        await AppendOnTwoStreamsAsync(studentId, courseId, "Alice", "HW1");

        await using var query = OpenSession();
        var batch = CreateBatch(query);
        var queried = batch.QueryByTags(new EventTagQuery().Or<StudentId>(studentId));
        var aggregated = batch.AggregateByTags<StudentCourseEnrollment>(
            new EventTagQuery().Or<StudentId>(studentId).Or<CourseId>(courseId));
        var missing = batch.AggregateByTags<StudentCourseEnrollment>(
            new EventTagQuery().Or<StudentId>(new StudentId(Guid.NewGuid())));
        await batch.Execute(Cancellation);

        var events = await queried;
        events.Count.ShouldBe(2);
        events[0].Data.ShouldBeOfType<StudentEnrolled>().StudentName.ShouldBe("Alice");
        events[1].Data.ShouldBeOfType<AssignmentSubmitted>().AssignmentName.ShouldBe("HW1");
        events[0].StreamId.ShouldNotBe(events[1].StreamId);

        // The same events, in the same order, as the session's own read
        var direct = await EventsFor(query).QueryByTagsAsync(new EventTagQuery().Or<StudentId>(studentId),
            Cancellation);
        events.Select(x => x.Sequence).ShouldBe(direct.Select(x => x.Sequence));

        var enrollment = await aggregated;
        enrollment.ShouldNotBeNull();
        enrollment.StudentName.ShouldBe("Alice");
        enrollment.Assignments.ShouldBe(["HW1"]);

        (await missing).ShouldBeNull();
    }

    // Marten dcb_tag_queries_in_a_batch.query_and_aggregate_by_tags_in_a_query_session_batch, whole (marten#6412): a
    // batch opened from a query session loads a document and answers the tag reads in the same round trip.
    [Fact]
    public async Task a_query_session_batch_loads_a_document_beside_its_tag_reads()
    {
        SkipUnlessBatchedTagQueries();
        Assert.SkipUnless(theFixture.SupportsBatchedDocumentLoads,
            "This store's compliance batch does not implement the batched document load (marten#6412).");

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        await AppendOnTwoStreamsAsync(studentId, courseId, "Alice", "HW1");

        var note = new ComplianceBatchedNote { Id = Guid.NewGuid(), Text = "batched with the tag reads" };
        await using (var session = OpenSession())
        {
            StoreDocument(session, note);
            await SaveChangesAsync(session);
        }

        var query = theFixture.OpenQuerySession();
        try
        {
            var batch = CreateBatch(query);
            var loaded = batch.Load<ComplianceBatchedNote>(note.Id);
            var unknown = batch.Load<ComplianceBatchedNote>(Guid.NewGuid());
            var queried = batch.QueryByTags(new EventTagQuery().Or<StudentId>(studentId));
            var aggregated = batch.AggregateByTags<StudentCourseEnrollment>(
                new EventTagQuery().Or<StudentId>(studentId).Or<CourseId>(courseId));
            var missing = batch.AggregateByTags<StudentCourseEnrollment>(
                new EventTagQuery().Or<StudentId>(new StudentId(Guid.NewGuid())));
            await batch.Execute(Cancellation);

            (await loaded).ShouldNotBeNull().Text.ShouldBe(note.Text);
            (await unknown).ShouldBeNull();

            var events = await queried;
            events.Count.ShouldBe(2);
            events[0].Data.ShouldBeOfType<StudentEnrolled>().StudentName.ShouldBe("Alice");
            events[1].Data.ShouldBeOfType<AssignmentSubmitted>().AssignmentName.ShouldBe("HW1");

            var enrollment = await aggregated;
            enrollment.ShouldNotBeNull();
            enrollment.StudentName.ShouldBe("Alice");
            enrollment.Assignments.ShouldBe(["HW1"]);

            (await missing).ShouldBeNull();
        }
        finally
        {
            await DisposeQuerySessionAsync(query);
        }
    }

    // Marten dcb_tag_queries_in_a_batch.a_batched_aggregate_by_tags_adds_no_boundary_check_to_the_save: a batched
    // AggregateByTags is a read, not a boundary.
    [Fact]
    public async Task a_batched_aggregate_by_tags_adds_no_boundary_check_to_the_save()
    {
        SkipUnlessBatchedTagQueries();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        await AppendOnTwoStreamsAsync(studentId, courseId, "Alice", "HW1");

        var tagQuery = new EventTagQuery().Or<StudentId>(studentId);

        await using var session = OpenSession();
        var batch = CreateBatch(session);
        var enrollment = batch.AggregateByTags<StudentCourseEnrollment>(tagQuery);
        await batch.Execute(Cancellation);
        (await enrollment)!.Assignments.ShouldBe(["HW1"]);

        // Another session appends under the same tag after the read
        await AppendOnTwoStreamsAsync(studentId, courseId, "Alice", "HW2");

        // A FetchForWritingByTags read would fail this save with DcbConcurrencyException
        var submitted = EventsFor(session).BuildEvent(new AssignmentSubmitted("HW3", 80));
        submitted.WithTag(studentId, courseId);
        EventsFor(session).Append(Guid.NewGuid(), submitted);
        await SaveChangesAsync(session);

        await using var query = OpenSession();
        (await EventsFor(query).AggregateByTagsAsync<StudentCourseEnrollment>(tagQuery, Cancellation))!.Assignments
            .ShouldBe(["HW1", "HW2", "HW3"]);
    }

    // Marten dcb_tag_queries_in_a_batch.a_batched_tag_query_needs_a_condition
    [Fact]
    public async Task a_batched_tag_query_needs_a_condition()
    {
        SkipUnlessBatchedTagQueries();

        await using var query = OpenSession();
        var batch = CreateBatch(query);
        Should.Throw<ArgumentException>(() => batch.QueryByTags(new EventTagQuery()));
        Should.Throw<ArgumentException>(() => batch.AggregateByTags<StudentCourseEnrollment>(new EventTagQuery()));
    }

    #endregion

    [Fact]
    public async Task fetch_for_writing_by_tags_throws_on_empty_query()
    {
        await using var session = OpenSession();

        var query = new EventTagQuery();
        await Should.ThrowAsync<ArgumentException>(async () =>
        {
            await EventsFor(session).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);
        });
    }

    [Fact]
    public async Task append_event_with_inferred_tags_from_properties()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var seed = OpenSession();
        await AppendTaggedEventAsync(seed, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId, courseId);

        await using var session2 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundary = await EventsFor(session2).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);

        // Raw event carrying StudentId and CourseId properties -- tags are inferred
        boundary.AppendOne(new StudentGraded(studentId, courseId, 95));

        await SaveChangesAsync(session2);

        await using var session3 = OpenSession();
        var events = await EventsFor(session3)
            .QueryByTagsAsync(new EventTagQuery().Or<StudentId>(studentId), Cancellation);
        events.Count.ShouldBe(2);
        events[1].Data.ShouldBeOfType<StudentGraded>().Grade.ShouldBe(95);
    }

    [Fact]
    public async Task append_event_with_no_tags_and_no_inferable_properties_throws()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var seed = OpenSession();
        await AppendTaggedEventAsync(seed, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId, courseId);

        await using var session2 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundary = await EventsFor(session2).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);

        Should.Throw<InvalidOperationException>(() => boundary.AppendOne(new SystemNotification("test")));
    }

    [Fact]
    public async Task append_already_wrapped_event_with_explicit_tags_works()
    {
        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var seed = OpenSession();
        await AppendTaggedEventAsync(seed, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId, courseId);

        await using var session2 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundary = await EventsFor(session2).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);

        var graded = EventsFor(session2).BuildEvent(new StudentGraded(studentId, courseId, 88));
        graded.WithTag(studentId, courseId);
        boundary.AppendOne(graded);

        await Should.NotThrowAsync(async () => await SaveChangesAsync(session2));
    }

    [Fact]
    public async Task append_event_with_tag_having_no_aggregate_type_creates_new_stream()
    {
        await theFixture.ConfigureAsync(_unroutedCourseTagConfiguration);
        await theFixture.CleanEventDataAsync();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var seed = OpenSession();
        await AppendTaggedEventAsync(seed, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId, courseId);

        await using var session2 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundary = await EventsFor(session2).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);

        // CourseId has no AggregateType -- the unrouted tag creates a new stream per event
        var graded = EventsFor(session2).BuildEvent(new StudentGraded(studentId, courseId, 90));
        graded.WithTag(courseId);
        boundary.AppendOne(graded);

        await Should.NotThrowAsync(async () => await SaveChangesAsync(session2));
    }

    // ---------------------------------------------------------------- where the boundary moved (jasperfx#1316)

    private void SkipUnlessBatchedQueries()
        => Assert.SkipUnless(theFixture.SupportsBatchedQueries, "This event store has no batched queries.");

    private void SkipUnlessConflictDetails()
        => Assert.SkipUnless(theFixture.SupportsDcbConflictDetails,
            "This event store does not say where a DCB boundary moved (DcbConcurrencyException.ConflictingSequence, jasperfx#1316).");

    /// <summary>
    /// The violation a save fails with, thrown directly or inside an <see cref="AggregateException" />.
    /// </summary>
    private static async Task<DcbConcurrencyException> ViolationFromAsync(Func<Task> save)
    {
        var exception = await Should.ThrowAsync<Exception>(save);

        if (exception is DcbConcurrencyException violation) return violation;

        if (exception is AggregateException aggregate &&
            aggregate.Flatten().InnerExceptions.OfType<DcbConcurrencyException>().FirstOrDefault() is { } inner)
        {
            return inner;
        }

        throw new ShouldAssertException(
            $"Expected DcbConcurrencyException, directly or aggregated, but got {exception.GetType().FullName}: {exception.Message}");
    }

    private async Task<IEvent> TheEventAtAsync(EventTagQuery query, Func<IEvent, bool> which)
    {
        await using var session = OpenSession();
        var events = await EventsFor(session).QueryByTagsAsync(query, Cancellation);
        return events.Single(which);
    }

    [Fact]
    public async Task a_concurrency_violation_names_the_conflicting_sequence_and_event_type()
    {
        SkipUnlessConflictDetails();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        await using var seed = OpenSession();
        await AppendTaggedEventAsync(seed, streamId, new StudentEnrolled("Alice", "Math"), studentId, courseId);

        await using var session1 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundary = await EventsFor(session1).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);

        await using var session2 = OpenSession();
        await AppendTaggedEventAsync(session2, streamId, new AssignmentSubmitted("HW-conflict", 50), studentId,
            courseId);

        var assignment = EventsFor(session1).BuildEvent(new AssignmentSubmitted("HW1", 95));
        assignment.WithTag(studentId, courseId);
        boundary.AppendOne(assignment);

        var violation = await ViolationFromAsync(() => SaveChangesAsync(session1));
        var conflicting = await TheEventAtAsync(query, e => e.Data is AssignmentSubmitted { AssignmentName: "HW-conflict" });

        violation.LastSeenSequence.ShouldBe(boundary.LastSeenSequence);
        violation.ConflictingSequence.ShouldBe(conflicting.Sequence);
        violation.ConflictingSequence!.Value.ShouldBeGreaterThan(violation.LastSeenSequence);
        violation.ConflictingEventType.ShouldBe(conflicting.EventTypeName);

        // The message is all a dead letter keeps, so it has to carry the same facts
        violation.Message.ShouldContain($"sequence {conflicting.Sequence}");
        violation.Message.ShouldContain(conflicting.EventTypeName);
        violation.Message.ShouldContain($"after sequence {boundary.LastSeenSequence}");
    }

    [Fact]
    public async Task a_concurrency_violation_names_only_the_tags_that_moved()
    {
        SkipUnlessConflictDetails();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var seed = OpenSession();
        await AppendTaggedEventAsync(seed, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId, courseId);

        // The boundary is the OR of a student and a course
        await using var session1 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId).Or<CourseId>(courseId);
        var boundary = await EventsFor(session1).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);

        // ...and only the course moves: another student enrols in it
        await using var session2 = OpenSession();
        await AppendTaggedEventAsync(session2, Guid.NewGuid(), new StudentEnrolled("Bob", "Math"),
            new StudentId(Guid.NewGuid()), courseId);

        var assignment = EventsFor(session1).BuildEvent(new AssignmentSubmitted("HW1", 95));
        assignment.WithTag(studentId, courseId);
        boundary.AppendOne(assignment);

        var violation = await ViolationFromAsync(() => SaveChangesAsync(session1));

        // The course moved and the student did not: the tag the conflicting event carries outside the query
        // (Bob's student id) is not part of the boundary, so it is not named either
        violation.ConflictingTags.ShouldBe([new EventTag(typeof(CourseId), courseId)]);
        violation.Message.ShouldContain(courseId.Value.ToString());
        violation.Message.ShouldNotContain(studentId.Value.ToString());
    }

    [Fact]
    public async Task a_concurrency_violation_reports_the_first_conflicting_event_and_every_tag_that_moved()
    {
        SkipUnlessConflictDetails();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using var seed = OpenSession();
        await AppendTaggedEventAsync(seed, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId, courseId);

        await using var session1 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId).Or<CourseId>(courseId);
        var boundary = await EventsFor(session1).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);

        // Two conflicting saves: first the course moves, then the student
        await using (var first = OpenSession())
        {
            await AppendTaggedEventAsync(first, Guid.NewGuid(), new StudentEnrolled("Bob", "Math"),
                new StudentId(Guid.NewGuid()), courseId);
        }

        await using (var second = OpenSession())
        {
            await AppendTaggedEventAsync(second, Guid.NewGuid(), new AssignmentSubmitted("HW-late", 70), studentId);
        }

        var assignment = EventsFor(session1).BuildEvent(new AssignmentSubmitted("HW1", 95));
        assignment.WithTag(studentId, courseId);
        boundary.AppendOne(assignment);

        var violation = await ViolationFromAsync(() => SaveChangesAsync(session1));
        var firstConflict = await TheEventAtAsync(query, e => e.Data is StudentEnrolled { StudentName: "Bob" });

        violation.ConflictingSequence.ShouldBe(firstConflict.Sequence);
        violation.ConflictingEventType.ShouldBe(firstConflict.EventTypeName);
        violation.ConflictingTags.ShouldBe(
            [new EventTag(typeof(CourseId), courseId), new EventTag(typeof(StudentId), studentId)],
            ignoreOrder: true);
    }

    [Fact]
    public async Task a_batched_boundary_violation_names_the_conflicting_sequence()
    {
        SkipUnlessBatchedQueries();

        SkipUnlessConflictDetails();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        await using var seed = OpenSession();
        await AppendTaggedEventAsync(seed, streamId, new StudentEnrolled("Alice", "Math"), studentId, courseId);

        await using var session1 = OpenSession();
        var batch = CreateBatch(session1);
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundaryTask = batch.FetchForWritingByTags<StudentCourseEnrollment>(query);
        await batch.Execute(Cancellation);
        var boundary = await boundaryTask;

        await using var session2 = OpenSession();
        await AppendTaggedEventAsync(session2, streamId, new AssignmentSubmitted("HW-conflict", 50), studentId,
            courseId);

        var assignment = EventsFor(session1).BuildEvent(new AssignmentSubmitted("HW1", 95));
        assignment.WithTag(studentId, courseId);
        boundary.AppendOne(assignment);

        var violation = await ViolationFromAsync(() => SaveChangesAsync(session1));
        var conflicting = await TheEventAtAsync(query, e => e.Data is AssignmentSubmitted { AssignmentName: "HW-conflict" });

        violation.ConflictingSequence.ShouldBe(conflicting.Sequence);
        violation.ConflictingTags.ShouldBe([new EventTag(typeof(StudentId), studentId)]);
    }

    [Fact]
    public async Task a_violation_of_an_empty_boundary_names_the_event_that_appeared()
    {
        SkipUnlessConflictDetails();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        // Nothing matches when the boundary is read
        await using var session1 = OpenSession();
        var query = new EventTagQuery().Or<StudentId>(studentId);
        var boundary = await EventsFor(session1).FetchForWritingByTags<StudentCourseEnrollment>(query, Cancellation);

        await using var session2 = OpenSession();
        await AppendTaggedEventAsync(session2, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId, courseId);

        var assignment = EventsFor(session1).BuildEvent(new AssignmentSubmitted("HW1", 95));
        assignment.WithTag(studentId, courseId);
        boundary.AppendOne(assignment);

        var violation = await ViolationFromAsync(() => SaveChangesAsync(session1));
        var conflicting = await TheEventAtAsync(query, e => e.Data is StudentEnrolled);

        violation.ConflictingSequence.ShouldBe(conflicting.Sequence);
        violation.ConflictingEventType.ShouldBe(conflicting.EventTypeName);
        violation.ConflictingTags.ShouldBe([new EventTag(typeof(StudentId), studentId)]);
    }

    // ---- jasperfx#1349: a projection's strong-typed identity is a tag type without RegisterTagType ----

    private void SkipUnlessTagTypeDiscovery()
        => Assert.SkipUnless(theFixture.SupportsTagTypeDiscovery,
            "This event store does not register projection identities as tag types (EventRegistry.DiscoverTagTypesFrom, jasperfx#1349).");

    [Fact]
    public async Task a_projection_identity_can_be_queried_as_a_tag_without_registering_it()
    {
        SkipUnlessTagTypeDiscovery();
        await theFixture.ConfigureAsync(_discoveredTagTypeConfiguration);

        var streamId = Guid.NewGuid();
        var ticket = new HelpdeskTicketId(streamId);
        var other = new HelpdeskTicketId(Guid.NewGuid());

        await using (var session = OpenSession())
        {
            var raised = EventsFor(session).BuildEvent(new TicketRaised("Printer on fire"));
            raised.WithTag(ticket);
            var triaged = EventsFor(session).BuildEvent(new TicketTriaged("High"));
            triaged.WithTag(ticket);
            EventsFor(session).Append(streamId, raised, triaged);

            var unrelated = EventsFor(session).BuildEvent(new TicketRaised("Coffee machine"));
            unrelated.WithTag(other);
            EventsFor(session).Append(other.Value, unrelated);

            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        var query = new EventTagQuery().Or(ticket);

        var events = await EventsFor(reader).QueryByTagsAsync(query, Cancellation);
        events.Select(x => x.Data.GetType()).ShouldBe([typeof(TicketRaised), typeof(TicketTriaged)]);

        (await EventsFor(reader).EventsExistAsync(query, Cancellation)).ShouldBeTrue();

        var aggregate = await EventsFor(reader).AggregateByTagsAsync<HelpdeskTicket>(query, Cancellation);
        aggregate.ShouldNotBeNull();
        aggregate.Title.ShouldBe("Printer on fire");
        aggregate.Priority.ShouldBe("High");
    }

    [Fact]
    public async Task a_discovered_tag_type_bounds_the_projected_aggregate()
    {
        SkipUnlessTagTypeDiscovery();
        await theFixture.ConfigureAsync(_discoveredTagTypeConfiguration);

        // A store may discover when it starts or, like the in-memory store, as late as before a session builds its
        // first event; by the time a session is open it has happened either way
        await using (OpenSession())
        {
        }

        var registry = theFixture.Registry.ShouldBeAssignableTo<EventRegistry>();
        var registration = registry!.FindTagType(typeof(HelpdeskTicketId));

        registration.ShouldNotBeNull("The identity of the HelpdeskTicket projection was not registered as a tag type");
        registration.AggregateType.ShouldBe(typeof(HelpdeskTicket));
        registration.SimpleType.ShouldBe(typeof(Guid));
    }

    // ---- jasperfx#1350: the read-only tag queries through a plain query session ----

    private void SkipUnlessTagQueriesThroughQuerySession()
        => Assert.SkipUnless(theFixture.SupportsTagQueriesThroughQuerySession,
            "This event store does not answer the DCB tag queries through a query session's IQueryEventStore (jasperfx#1350).");

    private static async ValueTask DisposeQuerySessionAsync(TQuerySession session)
    {
        switch (session)
        {
            case IAsyncDisposable asyncDisposable:
                await asyncDisposable.DisposeAsync();
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }

    [Fact]
    public async Task tag_queries_answer_through_a_plain_query_session()
    {
        SkipUnlessTagQueriesThroughQuerySession();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        var stranger = new StudentId(Guid.NewGuid());

        await using (var session = OpenSession())
        {
            await AppendTaggedEventAsync(session, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId, courseId);
        }

        await using (var session = OpenSession())
        {
            await AppendTaggedEventAsync(session, Guid.NewGuid(), new AssignmentSubmitted("HW1", 95), studentId, courseId);
        }

        var querySession = theFixture.OpenQuerySession();
        try
        {
            // Through the shared read-only contract, which is the point: a store-agnostic caller holds only this
            IQueryEventStore events = theFixture.QueryEventsFor(querySession);
            var query = new EventTagQuery().Or(studentId);

            (await events.EventsExistAsync(query, Cancellation)).ShouldBeTrue();
            (await events.EventsExistAsync(new EventTagQuery().Or(stranger), Cancellation)).ShouldBeFalse();

            var found = await events.QueryByTagsAsync(query, Cancellation);
            found.Select(x => x.Data.GetType()).ShouldBe([typeof(StudentEnrolled), typeof(AssignmentSubmitted)]);
            found[0].Sequence.ShouldBeLessThan(found[1].Sequence);

            // includeTags false is the same read on every store, whether or not it reads tags back
            var overload = await events.QueryByTagsAsync(query, false, Cancellation);
            overload.Select(x => x.Sequence).ShouldBe(found.Select(x => x.Sequence));

            var aggregate = await events.AggregateByTagsAsync<StudentCourseEnrollment>(query, Cancellation);
            aggregate.ShouldNotBeNull();
            aggregate.StudentName.ShouldBe("Alice");
            aggregate.Assignments.ShouldBe(["HW1"]);

            (await events.AggregateByTagsAsync<StudentCourseEnrollment>(new EventTagQuery().Or(stranger), Cancellation))
                .ShouldBeNull();
        }
        finally
        {
            await DisposeQuerySessionAsync(querySession);
        }
    }

    [Fact]
    public async Task a_query_session_reads_tags_back_when_asked()
    {
        SkipUnlessTagQueriesThroughQuerySession();
        Assert.SkipUnless(theFixture.SupportsReadingEventTags,
            "This event store does not read back event tags (jasperfx#1318).");

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());

        await using (var session = OpenSession())
        {
            await AppendTaggedEventAsync(session, Guid.NewGuid(), new StudentEnrolled("Alice", "Math"), studentId, courseId);
        }

        var querySession = theFixture.OpenQuerySession();
        try
        {
            var events = await theFixture.QueryEventsFor(querySession)
                .QueryByTagsAsync(new EventTagQuery().Or(studentId), true, Cancellation);

            events.Count.ShouldBe(1);
            events[0].Tags.ShouldNotBeNull();
            events[0].Tags!.ShouldBe(
                [new EventTag(typeof(StudentId), studentId), new EventTag(typeof(CourseId), courseId)], ignoreOrder: true);
        }
        finally
        {
            await DisposeQuerySessionAsync(querySession);
        }
    }
}
