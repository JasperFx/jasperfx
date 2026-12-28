using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Tags;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// The Dynamic Consistency Boundary under conjoined tenancy (jasperfx#1472): tag reads, the boundary and its conflict
/// check, retroactive assignment and the operations that change what a boundary reads, each scoped to the session's
/// tenant.
/// </summary>
/// <remarks>
/// <para>
/// Before this suite the DCB suites had no tenant facts at all, and the boundary's conflict check is exactly where a
/// tenant leak would hide: two tenants sharing a tag value is the ordinary case (a tag is usually a business key, not a
/// Guid), and a check scoped by tag value alone would make one tenant's append a conflict for the other's decision.
/// </para>
/// <para>
/// Ported from Marten's <c>conjoined_tenancy_dcb_tag_tests</c> (Polecat's same facts are in
/// <c>conjoined_tenancy_dcb_and_natural_key_tests</c>), <c>Bug_6080_assign_tag_where_stays_in_its_tenant</c>, the
/// tenant facts of <c>Bug_6035_tombstone_erases_dcb_tag_values</c> and <c>Bug_6078_operations_move_dcb_tag_versions</c>,
/// and <c>dcb_tag_queries_in_a_batch.batched_tag_queries_are_isolated_by_tenant</c>. Their schema-creation facts and
/// their assertions on which tenant's version rows a write touched stay with the stores.
/// </para>
/// <para>
/// Every fact skips on a store without conjoined event tenancy
/// (<see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsConjoinedEventTenancy" />), and such a
/// store is never asked to build the suite's configuration.
/// </para>
/// </remarks>
public abstract class DcbConjoinedTenancyCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const string TenantA = "acme";
    private const string TenantB = "globex";

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_dcb_conjoined";
        config.ConjoinedEventTenancy = true;

        config.AddEventType<StudentEnrolled>();
        config.AddEventType<AssignmentSubmitted>();
        config.AddEventType<StudentDropped>();
        config.AddEventType<StudentGraded>();
        config.AddEventType<LifecycleHappened>();
        config.AddEventType<OrderPlaced>();

        config.RegisterTagType<StudentId>("student", typeof(StudentCourseEnrollment));
        config.RegisterTagType<CourseId>("course", typeof(StudentCourseEnrollment));
        config.RegisterTagType<LifecycleTagId>("lifecycle_course");
        config.RegisterTagType<RegionId>("region");

        config.LiveAggregation<StudentCourseEnrollment>();
    };

    // jasperfx#1562: the suite's own store again, over archived stream partitioning, for the archived assignment fact.
    // A fixture's TagStorageAxis still applies on top, so over Marten's HStore fixture this is HStore tags with archived
    // partitioning, a combination no fixture had.
    private static readonly Action<ComplianceStoreConfig> _partitionedConfiguration = config =>
    {
        _configuration(config);
        config.SchemaName = "compliance_dcb_conjoined_archpart";
        config.UseArchivedStreamPartitioning = true;
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    public override async ValueTask InitializeAsync()
    {
        // A store without conjoined tenancy must not be asked to build a conjoined store: the facts skip from their
        // own bodies, where xUnit can see it.
        if (theFixture.SupportsConjoinedEventTenancy)
        {
            await base.InitializeAsync().ConfigureAwait(false);
        }
        else
        {
            await theFixture.InitializeAsync().ConfigureAwait(false);
        }
    }

    private void skipUnlessSupported() => Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy,
        "This event store does not support conjoined event tenancy.");

    private async Task<TOperations> openAsync(string tenantId)
    {
        var store = (IEventStore<TOperations, TQuerySession>)theFixture.EventStore;
        var database = (await theFixture.EventStore.AllDatabases()).First();
        return store.OpenSession(database, tenantId);
    }

    private IEvent tagged(TOperations session, object data, params object[] tags)
    {
        var e = EventsFor(session).BuildEvent(data);
        e.WithTag(tags);
        return e;
    }

    private async Task<Guid> appendAsync(string tenantId, object data, params object[] tags)
    {
        var streamId = Guid.NewGuid();
        await appendAsync(tenantId, streamId, data, tags);
        return streamId;
    }

    private async Task appendAsync(string tenantId, Guid streamId, object data, params object[] tags)
    {
        await using var session = await openAsync(tenantId);
        EventsFor(session).Append(streamId, tags.Length == 0 ? data : tagged(session, data, tags));
        await SaveChangesAsync(session);
    }

    private async Task<IEvent[]> queryAsync(string tenantId, EventTagQuery query)
    {
        await using var session = await openAsync(tenantId);
        return (await EventsFor(session).QueryByTagsAsync(query, Cancellation)).ToArray();
    }

    private async Task enrolAsync(string tenantId, StudentId studentId, CourseId courseId, string studentName,
        string? assignment = null)
    {
        await using var session = await openAsync(tenantId);
        var events = new object[] { tagged(session, new StudentEnrolled(studentName, "Math"), studentId, courseId) };
        if (assignment != null)
        {
            events = [..events, tagged(session, new AssignmentSubmitted(assignment, 90), studentId, courseId)];
        }

        EventsFor(session).Append(Guid.NewGuid(), events);
        await SaveChangesAsync(session);
    }

    #region Reads

    // Marten conjoined_tenancy_dcb_tag_tests.tag_queries_are_isolated_by_tenant; Polecat
    // conjoined_tenancy_dcb_and_natural_key_tests.dcb_tag_query_isolated_by_tenant and same_tag_values_in_different_tenants
    [Fact]
    public async Task tag_queries_are_isolated_by_tenant()
    {
        skipUnlessSupported();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        await enrolAsync(TenantA, studentId, courseId, "Alice");
        await enrolAsync(TenantB, studentId, courseId, "Bob");

        var query = new EventTagQuery().Or<StudentId>(studentId);

        var eventsA = await queryAsync(TenantA, query);
        eventsA.Length.ShouldBe(1);
        eventsA[0].Data.ShouldBeOfType<StudentEnrolled>().StudentName.ShouldBe("Alice");

        var eventsB = await queryAsync(TenantB, query);
        eventsB.Length.ShouldBe(1);
        eventsB[0].Data.ShouldBeOfType<StudentEnrolled>().StudentName.ShouldBe("Bob");
    }

    // Marten conjoined_tenancy_dcb_tag_tests.events_exist_is_isolated_by_tenant; Polecat events_exist_isolated_by_tenant
    [Fact]
    public async Task events_exist_is_isolated_by_tenant()
    {
        skipUnlessSupported();

        var studentId = new StudentId(Guid.NewGuid());
        await enrolAsync(TenantA, studentId, new CourseId(Guid.NewGuid()), "Alice");

        var query = new EventTagQuery().Or<StudentId>(studentId);

        await using (var a = await openAsync(TenantA))
        {
            (await EventsFor(a).EventsExistAsync(query, Cancellation)).ShouldBeTrue();
        }

        await using var b = await openAsync(TenantB);
        (await EventsFor(b).EventsExistAsync(query, Cancellation)).ShouldBeFalse();
    }

    // Marten conjoined_tenancy_dcb_tag_tests.aggregate_by_tags_is_isolated_by_tenant; Polecat
    // aggregate_by_tags_isolated_by_tenant
    [Fact]
    public async Task aggregate_by_tags_is_isolated_by_tenant()
    {
        skipUnlessSupported();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        await enrolAsync(TenantA, studentId, courseId, "Alice", "HW-A");
        await enrolAsync(TenantB, studentId, courseId, "Bob", "HW-B");

        var query = new EventTagQuery().Or<StudentId>(studentId).Or<CourseId>(courseId);

        await using (var a = await openAsync(TenantA))
        {
            var aggA = await EventsFor(a).AggregateByTagsAsync<StudentCourseEnrollment>(query, Cancellation);
            aggA.ShouldNotBeNull();
            aggA.StudentName.ShouldBe("Alice");
            aggA.Assignments.ShouldContain("HW-A");
            aggA.Assignments.ShouldNotContain("HW-B");
        }

        await using var b = await openAsync(TenantB);
        var aggB = await EventsFor(b).AggregateByTagsAsync<StudentCourseEnrollment>(query, Cancellation);
        aggB.ShouldNotBeNull();
        aggB.StudentName.ShouldBe("Bob");
        aggB.Assignments.ShouldContain("HW-B");
        aggB.Assignments.ShouldNotContain("HW-A");
    }

    // Marten dcb_tag_queries_in_a_batch.batched_tag_queries_are_isolated_by_tenant; Polecat's same-named fact
    [Fact]
    public async Task batched_tag_queries_are_isolated_by_tenant()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsBatchedTagQueries,
            "This store's compliance batch does not implement the batched tag reads (jasperfx#1472).");

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        await enrolAsync(TenantA, studentId, courseId, "Alice", "HW-A");
        await enrolAsync(TenantB, studentId, courseId, "Bob", "HW-B");

        var tagQuery = new EventTagQuery().Or<StudentId>(studentId);

        await using (var a = await openAsync(TenantA))
        {
            var batchA = CreateBatch(a);
            var eventsA = batchA.QueryByTags(tagQuery);
            await batchA.Execute(Cancellation);
            (await eventsA).Count.ShouldBe(2);
            (await eventsA)[0].Data.ShouldBeOfType<StudentEnrolled>().StudentName.ShouldBe("Alice");
        }

        await using var b = await openAsync(TenantB);
        var batchB = CreateBatch(b);
        var enrollmentB = batchB.AggregateByTags<StudentCourseEnrollment>(tagQuery);
        await batchB.Execute(Cancellation);
        (await enrollmentB)!.StudentName.ShouldBe("Bob");
        (await enrollmentB)!.Assignments.ShouldBe(["HW-B"]);
    }

    #endregion

    #region The boundary

    // Marten conjoined_tenancy_dcb_tag_tests.fetch_for_writing_by_tags_is_isolated_by_tenant; Polecat
    // fetch_for_writing_by_tags_isolated_by_tenant
    [Fact]
    public async Task fetch_for_writing_by_tags_is_isolated_by_tenant()
    {
        skipUnlessSupported();

        var studentId = new StudentId(Guid.NewGuid());
        await enrolAsync(TenantA, studentId, new CourseId(Guid.NewGuid()), "Alice");

        await using var b = await openAsync(TenantB);
        var boundary = await EventsFor(b).FetchForWritingByTags<StudentCourseEnrollment>(
            new EventTagQuery().Or<StudentId>(studentId), Cancellation);

        boundary.Aggregate.ShouldBeNull();
        boundary.Events.Count.ShouldBe(0);
    }

    // Marten conjoined_tenancy_dcb_tag_tests.dcb_concurrency_check_is_isolated_by_tenant; Polecat
    // dcb_concurrency_check_cross_tenant_should_not_conflict
    [Fact]
    public async Task another_tenants_append_under_the_same_tag_is_not_a_conflict()
    {
        skipUnlessSupported();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        await enrolAsync(TenantA, studentId, courseId, "Alice");

        await using var a = await openAsync(TenantA);
        var boundary = await EventsFor(a).FetchForWritingByTags<StudentCourseEnrollment>(
            new EventTagQuery().Or<StudentId>(studentId), Cancellation);

        // Tenant B appends with the same tag: not visible to tenant A's boundary
        await enrolAsync(TenantB, studentId, courseId, "Bob");

        boundary.AppendOne(tagged(a, new AssignmentSubmitted("HW1", 90), studentId, courseId));
        await SaveChangesAsync(a);
    }

    // Marten conjoined_tenancy_dcb_tag_tests.dcb_concurrency_detects_same_tenant_conflict; Polecat
    // dcb_concurrency_check_same_tenant_should_conflict
    [Fact]
    public async Task the_same_tenants_append_under_the_tag_is_a_conflict()
    {
        skipUnlessSupported();

        var studentId = new StudentId(Guid.NewGuid());
        var courseId = new CourseId(Guid.NewGuid());
        var streamA = Guid.NewGuid();
        await appendAsync(TenantA, streamA, new StudentEnrolled("Alice", "Math"), studentId, courseId);

        await using var session1 = await openAsync(TenantA);
        var boundary = await EventsFor(session1).FetchForWritingByTags<StudentCourseEnrollment>(
            new EventTagQuery().Or<StudentId>(studentId), Cancellation);

        await appendAsync(TenantA, streamA, new AssignmentSubmitted("HW-conflict", 50), studentId, courseId);

        boundary.AppendOne(tagged(session1, new AssignmentSubmitted("HW1", 90), studentId, courseId));
        await ShouldFailWithAsync<DcbConcurrencyException>(() => SaveChangesAsync(session1));
    }

    // Marten Bug_6035_tombstone_erases_dcb_tag_values.a_tenant_only_loses_its_own_row, read through the tag reads and
    // the boundary: tombstoning one tenant's stream erases the tag from that tenant only, and only that tenant's
    // boundary loses.
    [Fact]
    public async Task a_tombstone_erases_a_tag_from_its_own_tenant_only()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsTombstoneStream,
            "This store does not implement IEventStoreOperations.TombstoneStream.");

        var course = new LifecycleTagId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);
        var streamId = Guid.NewGuid();

        // The same stream id and tag value in both tenants
        await appendAsync(TenantA, streamId, new LifecycleHappened("a"), course);
        await appendAsync(TenantB, streamId, new LifecycleHappened("b"), course);

        await using var a = await openAsync(TenantA);
        var boundaryA = await EventsFor(a).FetchForWritingByTags<LifecycleBoundary>(query, Cancellation);
        await using var b = await openAsync(TenantB);
        var boundaryB = await EventsFor(b).FetchForWritingByTags<LifecycleBoundary>(query, Cancellation);

        await using (var tombstone = await openAsync(TenantA))
        {
            EventsFor(tombstone).TombstoneStream(streamId);
            await SaveChangesAsync(tombstone);
        }

        (await queryAsync(TenantA, query)).ShouldBeEmpty();
        (await queryAsync(TenantB, query)).Length.ShouldBe(1);

        boundaryB.AppendOne(tagged(b, new LifecycleHappened("b2"), course));
        await SaveChangesAsync(b);

        boundaryA.AppendOne(tagged(a, new LifecycleHappened("a2"), course));
        await ShouldFailWithAsync<DcbConcurrencyException>(() => SaveChangesAsync(a));
    }

    // jasperfx#1531: Polecat tombstone_tag_erasure_tests.another_tenants_stream_is_not_a_carrier_and_keeps_its_own_row
    // and a_tag_is_erased_from_one_tenant_and_kept_by_another_and_by_another_stream, read through the tag reads and the
    // boundary rather than the version rows. A tag goes from a tenant with that tenant's last carrier: another stream
    // of the same tenant keeps it, and another tenant's streams neither keep it nor lose it.
    [Fact]
    public async Task a_tag_goes_from_a_tenant_with_its_own_last_carrier_and_stays_in_another_tenant()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsTombstoneStream,
            "This store does not implement IEventStoreOperations.TombstoneStream.");

        var course = new LifecycleTagId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);

        var red = await appendAsync(TenantA, new LifecycleHappened("red"), course);
        var redAgain = await appendAsync(TenantA, new LifecycleHappened("red again"), course);
        await appendAsync(TenantB, new LifecycleHappened("blue"), course);

        async Task tombstoneAsync(Guid streamId)
        {
            await using var session = await openAsync(TenantA);
            EventsFor(session).TombstoneStream(streamId);
            await SaveChangesAsync(session);
        }

        await using var a = await openAsync(TenantA);
        var boundaryA = await EventsFor(a).FetchForWritingByTags<LifecycleBoundary>(query, Cancellation);
        boundaryA.Aggregate!.Count.ShouldBe(2);
        await using var b = await openAsync(TenantB);
        var boundaryB = await EventsFor(b).FetchForWritingByTags<LifecycleBoundary>(query, Cancellation);
        boundaryB.Aggregate!.Count.ShouldBe(1);

        await tombstoneAsync(red);

        // The other stream of the same tenant still carries the tag, and the other tenant's is untouched
        (await queryAsync(TenantA, query)).Length.ShouldBe(1);
        (await queryAsync(TenantB, query)).Length.ShouldBe(1);

        await tombstoneAsync(redAgain);

        // The other tenant's stream is not a carrier for this tenant
        (await queryAsync(TenantA, query)).ShouldBeEmpty();
        (await queryAsync(TenantB, query)).Length.ShouldBe(1);

        // Only the tenant whose events were tombstoned has news for its boundary
        boundaryB.AppendOne(tagged(b, new LifecycleHappened("blue2"), course));
        await SaveChangesAsync(b);

        boundaryA.AppendOne(tagged(a, new LifecycleHappened("red2"), course));
        await ShouldFailWithAsync<DcbConcurrencyException>(() => SaveChangesAsync(a));
    }

    // Marten Bug_6078_operations_move_dcb_tag_versions.under_conjoined_tenancy_only_the_archived_tenant_moves
    [Fact]
    public async Task archiving_one_tenants_stream_conflicts_with_that_tenants_boundary_only()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsStreamArchiving,
            "This store does not implement IEventStoreOperations.ArchiveStream.");

        var tag = new LifecycleTagId(Guid.NewGuid());
        var query = new EventTagQuery().Or(tag);
        var streamA = await appendAsync(TenantA, new LifecycleHappened("a"), tag);
        await appendAsync(TenantB, new LifecycleHappened("b"), tag);

        await using var a = await openAsync(TenantA);
        var boundaryA = await EventsFor(a).FetchForWritingByTags<LifecycleBoundary>(query, Cancellation);
        await using var b = await openAsync(TenantB);
        var boundaryB = await EventsFor(b).FetchForWritingByTags<LifecycleBoundary>(query, Cancellation);

        await using (var archive = await openAsync(TenantA))
        {
            EventsFor(archive).ArchiveStream(streamA);
            await SaveChangesAsync(archive);
        }

        boundaryB.AppendOne(tagged(b, new LifecycleHappened("b2"), tag));
        await SaveChangesAsync(b);

        boundaryA.AppendOne(tagged(a, new LifecycleHappened("a2"), tag));
        await ShouldFailWithAsync<DcbConcurrencyException>(() => SaveChangesAsync(a));
    }

    #endregion

    #region Retroactive assignment

    // Marten Bug_6080_assign_tag_where_stays_in_its_tenant.assign_tag_where_tags_only_the_session_tenants_events,
    // read through the tag reads (the version-row half stays with Marten)
    [Fact]
    public async Task assign_tag_where_tags_only_the_session_tenants_events()
    {
        skipUnlessSupported();

        await appendAsync(TenantA, new OrderPlaced("Alice", 1m));
        await appendAsync(TenantA, new OrderPlaced("Bob", 2m));
        await appendAsync(TenantB, new OrderPlaced("Carol", 3m));

        var region = new RegionId(Guid.NewGuid());
        var typeName = EventTypeNameFor<OrderPlaced>();

        // The predicate matches every tenant's events. The "or" is there because the tenant filter is added to it.
        await using (var session = await openAsync(TenantA))
        {
            EventsFor(session).AssignTagWhere(x => x.EventTypeName == typeName || x.EventTypeName == "nothing",
                region);
            await SaveChangesAsync(session);
        }

        (await customersTaggedAsync(TenantA, region)).ShouldBe(["Alice", "Bob"]);
        (await customersTaggedAsync(TenantB, region)).ShouldBeEmpty();

        // The other tenant's own assignment tags its event and leaves the first tenant's alone
        await using (var session = await openAsync(TenantB))
        {
            EventsFor(session).AssignTagWhere(x => x.EventTypeName == typeName, region);
            await SaveChangesAsync(session);
        }

        (await customersTaggedAsync(TenantA, region)).ShouldBe(["Alice", "Bob"]);
        (await customersTaggedAsync(TenantB, region)).ShouldBe(["Carol"]);
    }

    // Marten Bug_6080_assign_tag_where_stays_in_its_tenant.assign_tag_where_can_tag_an_archived_event
    [Fact]
    public async Task assign_tag_where_can_tag_an_archived_event()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsStreamArchiving && theFixture.SupportsUnarchiveStream,
            "This store does not implement IEventStoreOperations.ArchiveStream and UnArchiveStream.");

        await assignTagWhereTagsAnArchivedEventAsync();
    }

    /// <summary>
    /// jasperfx#1562: <see cref="assign_tag_where_can_tag_an_archived_event" /> on a store that keeps archived streams in
    /// partitions of their own, so the archived event and its tag live in the archived partition. Configures that store
    /// itself, so it runs under every tag storage axis a store enrolls this suite over: over HStore tags it is the
    /// archived row of Marten's <c>Bug_6080_assign_tag_where_stays_in_its_tenant.assign_tag_where_can_tag_an_archived_event</c>.
    /// </summary>
    [Fact]
    public async Task over_archived_partitioning_assign_tag_where_can_tag_an_archived_event()
    {
        skipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsArchivedStreamPartitioning,
            "This store does not keep archived streams in partitions of their own.");
        Assert.SkipUnless(theFixture.SupportsStreamArchiving && theFixture.SupportsUnarchiveStream,
            "This store does not implement IEventStoreOperations.ArchiveStream and UnArchiveStream.");

        // Cleaned, because the assignment's predicate matches every OrderPlaced the tenant has in the schema
        await theFixture.ConfigureAsync(_partitionedConfiguration);
        await theFixture.CleanEventDataAsync();

        await assignTagWhereTagsAnArchivedEventAsync();
    }

    private async Task assignTagWhereTagsAnArchivedEventAsync()
    {
        var archived = await appendAsync(TenantA, new OrderPlaced("Alice", 1m));
        await appendAsync(TenantA, new OrderPlaced("Bob", 2m));

        await using (var session = await openAsync(TenantA))
        {
            EventsFor(session).ArchiveStream(archived);
            await SaveChangesAsync(session);
        }

        var region = new RegionId(Guid.NewGuid());
        var typeName = EventTypeNameFor<OrderPlaced>();
        await using (var session = await openAsync(TenantA))
        {
            EventsFor(session).AssignTagWhere(x => x.EventTypeName == typeName, region);
            await SaveChangesAsync(session);
        }

        // A tag read leaves out archived events
        (await customersTaggedAsync(TenantA, region)).ShouldBe(["Bob"]);

        // and finds the archived one's tag once the stream is back
        await using (var session = await openAsync(TenantA))
        {
            EventsFor(session).UnArchiveStream(archived);
            await SaveChangesAsync(session);
        }

        (await customersTaggedAsync(TenantA, region)).ShouldBe(["Alice", "Bob"]);
    }

    private async Task<string[]> customersTaggedAsync(string tenantId, RegionId region)
    {
        var events = await queryAsync(tenantId, new EventTagQuery().Or(region));
        return events.Select(x => x.Data).OfType<OrderPlaced>().Select(x => x.OrderNumber).OrderBy(x => x).ToArray();
    }

    #endregion
}
