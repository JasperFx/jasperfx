using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region DCB tag lifecycle types

public record LifecycleHappened(string Name);

public record LifecycleNoted(string Name);

public record LifecycleTagId(Guid Value);

public record LifecycleOtherId(Guid Value);

public record LifecycleEmail(string Value);

public record LifecycleNumber(int Value);

public record LifecycleAccount(long Value);

/// <summary>Registered only through the explicit, AOT safe overload.</summary>
public record LifecycleEnrolleeId(Guid Value);

/// <summary>Registered only through the explicit, AOT safe overload, over a string.</summary>
public record LifecycleCohortId(string Value);

/// <summary>
/// The boundary every fact here decides through: a count of the events its query matched, so a fact can see what a
/// boundary read before an operation changed what it would read.
/// </summary>
[BoundaryAggregate]
public class LifecycleBoundary
{
    public int Count { get; set; }

    public void Apply(LifecycleHappened _) => Count++;

    public void Apply(LifecycleNoted _) => Count++;
}

/// <summary>A stream aggregate, so a tagged stream can be compacted.</summary>
public partial class LifecycleLedger
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(LifecycleHappened _) => Count++;

    public void Apply(LifecycleNoted _) => Count++;
}

#endregion

/// <summary>
/// What happens to DCB tags when the events carrying them stop being what a boundary reads, short of an append:
/// tombstoning, archiving and un-archiving, retroactive assignment and compaction (jasperfx#1472). And the tag
/// registration a store has to honour before any of it.
/// </summary>
/// <remarks>
/// <para>
/// The two rules every fact here comes back to. A boundary that read events an operation then took away or added
/// loses its save with a <see cref="DcbConcurrencyException" />, whatever the operation was; and a tag value whose
/// last carrier is tombstoned is gone, from tag reads and from listings, because a tag can be personal data.
/// </para>
/// <para>
/// Ported from Marten's <c>Bug_6035_tombstone_erases_dcb_tag_values</c>, which says it carries the same facts as
/// Polecat's <c>tombstone_tag_erasure_tests</c> (polecat#890), from Marten's
/// <c>Bug_6078_operations_move_dcb_tag_versions</c>, <c>deleting_tagged_events</c> and
/// <c>explicit_tag_type_registration</c>. Those classes assert on the store's version rows. The facts here assert
/// what those rows exist for, which is the conflict a later save gets and what a read returns. The rows a store keeps,
/// and whether an operation moves or deletes them, stay with the stores; so do Marten's facts that delete those rows
/// to imitate a store older than the version table, and the cleaner and tenant-data deletes, which are not on the
/// shared contract.
/// </para>
/// <para>
/// The registration rules themselves (the first registration wins, a conflicting inner type and an empty suffix are
/// refused) are <see cref="EventRegistry" />'s own, and JasperFx's <c>EventRegistryTagTypeTests</c> pin them; Marten's
/// copies over <c>new StoreOptions().EventGraph</c> run the same code. The store's half is the one fact here: tags,
/// queries and the boundary work from an explicit registration.
/// </para>
/// <para>
/// The tenant half of these rules is in
/// <see cref="DcbConjoinedTenancyCompliance{TFixture,TOperations,TQuerySession}" />.
/// </para>
/// </remarks>
public abstract class DcbTagLifecycleCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_dcb_lifecycle";

        config.AddEventType<LifecycleHappened>();
        config.AddEventType<LifecycleNoted>();

        config.RegisterTagType<LifecycleTagId>("lifecycle_course");
        config.RegisterTagType<LifecycleOtherId>("lifecycle_student");
        config.RegisterTagType<LifecycleEmail>("lifecycle_email");
        config.RegisterTagType<LifecycleNumber>("lifecycle_number");
        config.RegisterTagType<LifecycleAccount>("lifecycle_account");

        config.LiveAggregation<LifecycleLedger>();
    };

    private static readonly Action<ComplianceStoreConfig> _stringConfiguration = config =>
    {
        config.SchemaName = "compliance_dcb_lifecycle_string";
        config.StreamIdentity = StreamIdentity.AsString;

        config.AddEventType<LifecycleHappened>();
        config.RegisterTagType<LifecycleTagId>("lifecycle_course");
        config.RegisterTagType<LifecycleEmail>("lifecycle_email");
    };

    private static readonly Action<ComplianceStoreConfig> _explicitConfiguration = config =>
    {
        config.SchemaName = "compliance_dcb_lifecycle_explicit";

        config.AddEventType<LifecycleHappened>();
        config.AddEventType<LifecycleNoted>();

        config.RegisterTagType<LifecycleEnrolleeId, Guid>(x => x.Value, "lifecycle_enrollee");
        config.RegisterTagType<LifecycleCohortId, string>(x => x.Value, "lifecycle_cohort");
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private void skipUnlessTombstones() => Assert.SkipUnless(theFixture.SupportsTombstoneStream,
        "This store does not implement IEventStoreOperations.TombstoneStream.");

    private void skipUnlessArchives() => Assert.SkipUnless(theFixture.SupportsStreamArchiving,
        "This store does not implement IEventStoreOperations.ArchiveStream.");

    private void skipUnlessUnarchives()
    {
        skipUnlessArchives();
        Assert.SkipUnless(theFixture.SupportsUnarchiveStream,
            "This store does not implement IEventStoreOperations.UnArchiveStream.");
    }

    private IEvent tagged(TOperations session, object data, params object[] tags)
    {
        var e = EventsFor(session).BuildEvent(data);
        e.WithTag(tags);
        return e;
    }

    private IEvent happened(TOperations session, params object[] tags)
        => tagged(session, new LifecycleHappened("one"), tags);

    private async Task<Guid> appendAsync(params object[] tags)
    {
        var streamId = Guid.NewGuid();
        await using var session = OpenSession();
        EventsFor(session).Append(streamId, happened(session, tags));
        await SaveChangesAsync(session);
        return streamId;
    }

    private async Task<Guid> appendUntaggedAsync()
    {
        var streamId = Guid.NewGuid();
        await using var session = OpenSession();
        EventsFor(session).Append(streamId, new LifecycleHappened("plain"));
        await SaveChangesAsync(session);
        return streamId;
    }

    private async Task tombstoneAsync(Guid streamId)
    {
        await using var session = OpenSession();
        EventsFor(session).TombstoneStream(streamId);
        await SaveChangesAsync(session);
    }

    private async Task archiveAsync(Guid streamId)
    {
        await using var session = OpenSession();
        EventsFor(session).ArchiveStream(streamId);
        await SaveChangesAsync(session);
    }

    private async Task unArchiveAsync(Guid streamId)
    {
        await using var session = OpenSession();
        EventsFor(session).UnArchiveStream(streamId);
        await SaveChangesAsync(session);
    }

    private async Task assignAsync(Guid streamId, object tag)
    {
        await using var session = OpenSession();
        EventsFor(session).AssignTagWhere(e => e.StreamId == streamId, tag);
        await SaveChangesAsync(session);
    }

    private async Task<int> countAsync(EventTagQuery query)
    {
        await using var session = OpenSession();
        return (await EventsFor(session).QueryByTagsAsync(query, Cancellation)).Count;
    }

    // By the tag's runtime type: the generic Or<TTag> would close over object for a tag held as one
    private static EventTagQuery queryFor(object tag)
        => EventTagQuery.FromConditions([new EventTagQueryCondition(null, tag.GetType(), tag)]);

    private Task<int> countAsync(object tag) => countAsync(queryFor(tag));

    private async Task<bool> existsAsync(object tag)
    {
        await using var session = OpenSession();
        return await EventsFor(session).EventsExistAsync(queryFor(tag), Cancellation);
    }

    private Task<IEventBoundary<LifecycleBoundary>> fetchAsync(TOperations session, EventTagQuery query)
        => EventsFor(session).FetchForWritingByTags<LifecycleBoundary>(query, Cancellation);

    private Task shouldConflictAsync(TOperations session)
        => ShouldFailWithAsync<DcbConcurrencyException>(() => SaveChangesAsync(session));

    #region Tombstones

    // Marten Bug_6035_tombstone_erases_dcb_tag_values.the_stale_capture_cannot_match_the_row_created_after_the_tombstone,
    // Polecat tombstone_tag_erasure_tests.the_stale_capture_in_the_issue_cannot_match_the_row_created_after_the_tombstone
    // (polecat#890): a boundary read before a tombstone still loses after another boundary has written the tag again.
    [Fact]
    public async Task a_stale_read_cannot_match_the_tag_written_again_after_a_tombstone()
    {
        skipUnlessTombstones();

        var course = new LifecycleTagId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);
        var stream = await appendAsync(course);

        // Boundary C reads the tag
        await using var c = OpenSession();
        var boundaryC = await fetchAsync(c, query);
        boundaryC.Aggregate!.Count.ShouldBe(1);

        await tombstoneAsync(stream);

        // Boundary E reads nothing, and writes the tag again
        await using (var e = OpenSession())
        {
            var boundaryE = await fetchAsync(e, query);
            boundaryE.Aggregate.ShouldBeNull();
            boundaryE.AppendOne(happened(e, course));
            await SaveChangesAsync(e);
        }

        boundaryC.AppendOne(happened(c, course));
        await shouldConflictAsync(c);
    }

    // Marten Bug_6035 the_row_goes_with_the_last_stream_carrying_the_tag, only_the_tags_nothing_else_carries_go and
    // the_same_value_under_another_tag_type_is_another_row (and Polecat's same-named facts), read through the tag reads
    // rather than the version rows: a value goes when its last carrier does, and only then.
    [Fact]
    public async Task a_tag_value_goes_from_tag_reads_with_the_last_stream_carrying_it()
    {
        skipUnlessTombstones();

        var shared = new LifecycleTagId(Guid.NewGuid());
        var own = new LifecycleOtherId(Guid.NewGuid());
        var first = await appendAsync(shared, own);
        var second = await appendAsync(shared);

        await tombstoneAsync(first);

        (await countAsync(own)).ShouldBe(0);
        (await existsAsync(own)).ShouldBeFalse();
        (await countAsync(shared)).ShouldBe(1);

        await tombstoneAsync(second);

        (await countAsync(shared)).ShouldBe(0);
        (await existsAsync(shared)).ShouldBeFalse();
    }

    // Marten Bug_6035 the_same_value_under_another_tag_type_is_another_row: the tag is keyed by its type, so the same
    // inner value under another tag type survives.
    [Fact]
    public async Task the_same_value_under_another_tag_type_survives_a_tombstone()
    {
        skipUnlessTombstones();

        var value = Guid.NewGuid();
        var doomed = await appendAsync(new LifecycleTagId(value));
        await appendAsync(new LifecycleOtherId(value));

        await tombstoneAsync(doomed);

        (await countAsync(new LifecycleTagId(value))).ShouldBe(0);
        (await countAsync(new LifecycleOtherId(value))).ShouldBe(1);
    }

    // Marten Bug_6035 a_boundary_over_a_tag_another_stream_still_carries_loses_and_the_retry_saves
    [Fact]
    public async Task a_boundary_over_a_tag_another_stream_still_carries_loses_and_the_retry_saves()
    {
        skipUnlessTombstones();

        var course = new LifecycleTagId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);
        var doomed = await appendAsync(course);
        await appendAsync(course);

        await using (var session = OpenSession())
        {
            var boundary = await fetchAsync(session, query);
            boundary.Aggregate!.Count.ShouldBe(2);

            await tombstoneAsync(doomed);

            boundary.AppendOne(happened(session, course));
            await shouldConflictAsync(session);
        }

        await using var retry = OpenSession();
        var again = await fetchAsync(retry, query);
        again.Aggregate!.Count.ShouldBe(1);
        again.AppendOne(happened(retry, course));
        await SaveChangesAsync(retry);
    }

    // Marten Bug_6035 a_boundary_that_captured_0_over_events_loses_when_they_are_tombstoned, without the deleted
    // version rows: the boundary read the only carrier, which is then tombstoned. The failed save writes nothing, and
    // the retry starts from an empty boundary.
    [Fact]
    public async Task a_boundary_that_read_a_tombstoned_streams_events_loses_and_the_retry_starts_empty()
    {
        skipUnlessTombstones();

        var course = new LifecycleTagId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);
        var doomed = await appendAsync(course);

        await using (var session = OpenSession())
        {
            var boundary = await fetchAsync(session, query);
            boundary.Aggregate!.Count.ShouldBe(1);

            await tombstoneAsync(doomed);

            boundary.AppendOne(happened(session, course));
            await shouldConflictAsync(session);
        }

        // The failed save rolled back, so the value is not back by way of that save either
        (await countAsync(course)).ShouldBe(0);

        await using var retry = OpenSession();
        var again = await fetchAsync(retry, query);
        again.Aggregate.ShouldBeNull();
        again.AppendOne(happened(retry, course));
        await SaveChangesAsync(retry);
    }

    // Marten Bug_6035 the_same_goes_for_a_boundary_fetched_in_a_batch
    [Fact]
    public async Task a_boundary_fetched_in_a_batch_loses_to_a_tombstone_too()
    {
        skipUnlessTombstones();
        Assert.SkipUnless(theFixture.SupportsBatchedQueries, "This event store has no batched queries.");

        var course = new LifecycleTagId(Guid.NewGuid());
        var doomed = await appendAsync(course);

        await using var session = OpenSession();
        var batch = CreateBatch(session);
        var fetched = batch.FetchForWritingByTags<LifecycleBoundary>(new EventTagQuery().Or(course));
        await batch.Execute(Cancellation);
        var boundary = await fetched;
        boundary.Aggregate!.Count.ShouldBe(1);

        await tombstoneAsync(doomed);

        boundary.AppendOne(happened(session, course));
        await shouldConflictAsync(session);
    }

    // Marten Bug_6035 a_boundary_with_no_row_is_left_alone_while_its_events_are_all_there, without the deleted rows:
    // tombstoning a stream the boundary never read is not a conflict.
    [Fact]
    public async Task tombstoning_a_stream_the_boundary_did_not_read_leaves_it_alone()
    {
        skipUnlessTombstones();

        var course = new LifecycleTagId(Guid.NewGuid());
        var other = await appendAsync(new LifecycleTagId(Guid.NewGuid()));
        await appendAsync(course);

        await using var session = OpenSession();
        var boundary = await fetchAsync(session, new EventTagQuery().Or(course));

        await tombstoneAsync(other);

        boundary.AppendOne(happened(session, course));
        await SaveChangesAsync(session);
    }

    // Marten Bug_6035 a_boundary_over_a_new_tag_and_an_old_one_saves
    [Fact]
    public async Task a_boundary_over_a_new_tag_and_an_old_one_saves()
    {
        var known = new LifecycleTagId(Guid.NewGuid());
        var fresh = new LifecycleTagId(Guid.NewGuid());
        await appendAsync(known);

        await using var session = OpenSession();
        var boundary = await fetchAsync(session, new EventTagQuery().Or(known).Or(fresh));
        boundary.Aggregate!.Count.ShouldBe(1);

        boundary.AppendOne(happened(session, fresh));
        await SaveChangesAsync(session);
    }

    // Marten Bug_6035 a_boundary_over_a_new_tag_and_a_tombstoned_one_loses
    [Fact]
    public async Task a_boundary_over_a_new_tag_and_a_tombstoned_one_loses()
    {
        skipUnlessTombstones();

        var known = new LifecycleTagId(Guid.NewGuid());
        var fresh = new LifecycleTagId(Guid.NewGuid());
        var doomed = await appendAsync(known);

        await using var session = OpenSession();
        var boundary = await fetchAsync(session, new EventTagQuery().Or(known).Or(fresh));

        await tombstoneAsync(doomed);

        boundary.AppendOne(happened(session, fresh));
        await shouldConflictAsync(session);
    }

    // Marten Bug_6035 two_boundaries_in_one_session_either_side_of_a_tombstone_lose: the older read is the one the
    // caller may have decided from, so it is the one enforced.
    [Fact]
    public async Task two_boundaries_in_one_session_either_side_of_a_tombstone_lose()
    {
        skipUnlessTombstones();

        var course = new LifecycleTagId(Guid.NewGuid());
        var query = new EventTagQuery().Or(course);
        var doomed = await appendAsync(course);

        await using var session = OpenSession();
        var older = await fetchAsync(session, query);
        older.Aggregate!.Count.ShouldBe(1);

        await tombstoneAsync(doomed);

        var newer = await fetchAsync(session, query);
        newer.Aggregate.ShouldBeNull();

        newer.AppendOne(happened(session, course));
        await shouldConflictAsync(session);
    }

    // Polecat tombstone_tag_erasure_tests.a_tag_assigned_after_the_fact_still_conflicts, Marten Bug_6035
    // a_tag_assigned_after_the_fact_has_no_row_and_still_conflicts (without the deleted rows)
    [Fact]
    public async Task a_tag_assigned_after_the_fact_still_conflicts_with_a_tombstone()
    {
        skipUnlessTombstones();

        var course = new LifecycleTagId(Guid.NewGuid());
        var doomed = await appendAsync(new LifecycleTagId(Guid.NewGuid()));
        await assignAsync(doomed, course);

        await using var session = OpenSession();
        var boundary = await fetchAsync(session, new EventTagQuery().Or(course));
        boundary.Aggregate!.Count.ShouldBe(1);

        await tombstoneAsync(doomed);

        boundary.AppendOne(happened(session, course));
        await shouldConflictAsync(session);
    }

    // Marten Bug_6035 an_archived_stream_still_carries_the_tag: an archived stream's events are still stored, so
    // tombstoning another carrier does not erase the tag, and un-archiving brings it straight back.
    [Fact]
    public async Task an_archived_stream_still_carries_the_tag_through_a_tombstone()
    {
        skipUnlessTombstones();
        skipUnlessUnarchives();

        var course = new LifecycleTagId(Guid.NewGuid());
        var archived = await appendAsync(course);
        var doomed = await appendAsync(course);

        await archiveAsync(archived);
        await tombstoneAsync(doomed);

        // A tag read leaves archived events out
        (await countAsync(course)).ShouldBe(0);

        await unArchiveAsync(archived);
        (await countAsync(course)).ShouldBe(1);
    }

    // Marten Bug_6035 an_append_in_the_same_save_keeps_the_tag
    [Fact]
    public async Task an_append_in_the_same_save_keeps_the_tag()
    {
        skipUnlessTombstones();

        var course = new LifecycleTagId(Guid.NewGuid());
        var doomed = await appendAsync(course);

        await using (var session = OpenSession())
        {
            EventsFor(session).TombstoneStream(doomed);
            EventsFor(session).Append(Guid.NewGuid(), happened(session, course));
            await SaveChangesAsync(session);
        }

        (await countAsync(course)).ShouldBe(1);
    }

    // Polecat tombstone_tag_erasure_tests.an_append_to_the_tombstoned_stream_in_the_same_save_does_not_keep_the_tag
    [Fact]
    public async Task an_append_to_the_tombstoned_stream_in_the_same_save_does_not_keep_the_tag()
    {
        skipUnlessTombstones();

        var course = new LifecycleTagId(Guid.NewGuid());
        var doomed = await appendAsync(course);

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(doomed, happened(session, course));
            EventsFor(session).TombstoneStream(doomed);
            await SaveChangesAsync(session);
        }

        (await countAsync(course)).ShouldBe(0);
    }

    // Marten Bug_6035 two_tombstones_in_one_save_erase_the_tag_they_share
    [Fact]
    public async Task two_tombstones_in_one_save_erase_the_tag_they_share()
    {
        skipUnlessTombstones();

        var course = new LifecycleTagId(Guid.NewGuid());
        var first = await appendAsync(course);
        var second = await appendAsync(course);

        await using (var session = OpenSession())
        {
            EventsFor(session).TombstoneStream(first);
            EventsFor(session).TombstoneStream(second);
            await SaveChangesAsync(session);
        }

        (await countAsync(course)).ShouldBe(0);
    }

    // Marten Bug_6035 every_kind_of_tag_value_reaches_its_row: a Guid, a string, an int and a long tag all go.
    [Fact]
    public async Task every_kind_of_tag_value_is_erased()
    {
        skipUnlessTombstones();

        var email = new LifecycleEmail("ann@example.com-" + Guid.NewGuid().ToString("N"));
        var number = new LifecycleNumber(Random.Shared.Next(1, int.MaxValue));
        var account = new LifecycleAccount(9_000_000_000 + Random.Shared.Next());
        var course = new LifecycleTagId(Guid.NewGuid());
        var doomed = await appendAsync(email, number, account, course);

        foreach (var tag in new object[] { email, number, account, course })
        {
            (await countAsync(tag)).ShouldBe(1);
        }

        await tombstoneAsync(doomed);

        foreach (var tag in new object[] { email, number, account, course })
        {
            (await countAsync(tag)).ShouldBe(0);
        }
    }

    // Marten Bug_6035 a_string_stream_is_erased_the_same_way
    [Fact]
    public async Task a_string_keyed_stream_is_erased_the_same_way()
    {
        skipUnlessTombstones();
        await theFixture.ConfigureAsync(_stringConfiguration);
        await theFixture.CleanEventDataAsync();

        // Two tag types, as some storage holds one value per tag type on an event
        var email = new LifecycleEmail("ann@example.com-" + Guid.NewGuid().ToString("N"));
        var shared = new LifecycleTagId(Guid.NewGuid());
        var doomed = "doomed-" + Guid.NewGuid().ToString("N");
        var other = "other-" + Guid.NewGuid().ToString("N");

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(doomed, happened(session, email, shared));
            EventsFor(session).Append(other, happened(session, shared));
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).TombstoneStream(doomed);
            await SaveChangesAsync(session);
        }

        (await countAsync(email)).ShouldBe(0);
        (await countAsync(shared)).ShouldBe(1);
    }

    // The erasure the tombstone rule exists for (marten#6035: a tag can be personal data), read through the listing a
    // console or an operator sees, IEventDatabase.FetchTagValuesAsync (jasperfx#1317).
    [Fact]
    public async Task a_tombstoned_value_is_no_longer_listed()
    {
        skipUnlessTombstones();
        Assert.SkipUnless(theFixture.SupportsTagValueListing,
            "This event store does not implement IEventDatabase.FetchTagValuesAsync (jasperfx#1317).");

        var erased = new LifecycleEmail("erase-me-" + Guid.NewGuid().ToString("N"));
        var kept = new LifecycleEmail("keep-me-" + Guid.NewGuid().ToString("N"));
        var doomed = await appendAsync(erased);
        await appendAsync(kept);

        var database = (await EventStore.AllDatabases()).First();
        var before = await database.FetchTagValuesAsync(new TagValueQuery("lifecycle_email"), Cancellation);
        before.Values.Select(x => x.Value).ShouldContain(erased.Value);

        await tombstoneAsync(doomed);

        var after = await database.FetchTagValuesAsync(new TagValueQuery("lifecycle_email"), Cancellation);
        after.Values.Select(x => x.Value).ShouldNotContain(erased.Value);
        after.Values.Select(x => x.Value).ShouldContain(kept.Value);
    }

    #endregion

    #region Archiving, un-archiving and assigning

    // Marten Bug_6078_operations_move_dcb_tag_versions.a_boundary_that_read_an_archived_stream_conflicts. The
    // event-type row (AndEventsOfType) is the same rule through a narrower condition.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_boundary_that_read_a_stream_conflicts_when_it_is_archived(bool byEventType)
    {
        skipUnlessArchives();

        var tag = new LifecycleTagId(Guid.NewGuid());
        var streamId = await appendAsync(tag);

        await using var decision = OpenSession();
        var boundary = await fetchAsync(decision, queryFor(tag, byEventType));
        boundary.Aggregate!.Count.ShouldBe(1);

        // The boundary's events are no longer what a tag read sees
        await archiveAsync(streamId);

        boundary.AppendOne(happened(decision, tag));
        await shouldConflictAsync(decision);
    }

    // Marten Bug_6078 a_boundary_that_read_while_the_stream_was_archived_conflicts_with_the_un_archive
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_boundary_that_read_while_the_stream_was_archived_conflicts_with_the_un_archive(
        bool byEventType)
    {
        skipUnlessUnarchives();

        var tag = new LifecycleTagId(Guid.NewGuid());
        var streamId = await appendAsync(tag);
        await archiveAsync(streamId);

        await using var decision = OpenSession();
        var boundary = await fetchAsync(decision, queryFor(tag, byEventType));
        boundary.Aggregate.ShouldBeNull();

        // The un-archive brings back events the boundary decided without
        await unArchiveAsync(streamId);

        boundary.AppendOne(happened(decision, tag));
        await shouldConflictAsync(decision);
    }

    // Marten Bug_6078 archiving_moves_every_tag_type_on_the_stream
    [Fact]
    public async Task archiving_reaches_a_boundary_over_any_tag_type_on_the_stream()
    {
        skipUnlessArchives();

        var tag = new LifecycleTagId(Guid.NewGuid());
        var other = new LifecycleEmail("other-" + Guid.NewGuid().ToString("N"));
        var streamId = await appendAsync(tag, other);

        await using var decision = OpenSession();
        var boundary = await fetchAsync(decision, new EventTagQuery().Or(other));
        boundary.Aggregate!.Count.ShouldBe(1);

        await archiveAsync(streamId);

        boundary.AppendOne(happened(decision, other));
        await shouldConflictAsync(decision);
    }

    // Marten Bug_6078 archiving_leaves_a_boundary_over_another_tag_value_alone
    [Fact]
    public async Task archiving_leaves_a_boundary_over_another_tag_value_alone()
    {
        skipUnlessArchives();

        var archived = new LifecycleTagId(Guid.NewGuid());
        var untouched = new LifecycleTagId(Guid.NewGuid());
        var streamId = await appendAsync(archived);
        await appendAsync(untouched);

        await using var decision = OpenSession();
        var boundary = await fetchAsync(decision, new EventTagQuery().Or(untouched));

        await archiveAsync(streamId);

        boundary.AppendOne(happened(decision, untouched));
        await SaveChangesAsync(decision);
    }

    // Marten Bug_6078 archiving_an_untagged_stream_still_works
    [Fact]
    public async Task archiving_and_un_archiving_an_untagged_stream_still_works()
    {
        skipUnlessUnarchives();

        var streamId = await appendUntaggedAsync();

        await archiveAsync(streamId);
        await unArchiveAsync(streamId);

        await using var query = OpenSession();
        (await EventsFor(query).FetchStreamStateAsync(streamId, Cancellation))!.IsArchived.ShouldBeFalse();
    }

    // Marten Bug_6078 a_boundary_conflicts_with_a_tag_assigned_to_events_it_did_not_read
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_boundary_conflicts_with_a_tag_assigned_to_events_it_did_not_read(bool byEventType)
    {
        var tag = new LifecycleTagId(Guid.NewGuid());
        await appendAsync(tag);
        var untagged = await appendUntaggedAsync();

        await using var decision = OpenSession();
        var boundary = await fetchAsync(decision, queryFor(tag, byEventType));
        boundary.Aggregate!.Count.ShouldBe(1);

        await assignAsync(untagged, tag);

        boundary.AppendOne(happened(decision, tag));
        await shouldConflictAsync(decision);
    }

    // Marten Bug_6078 a_boundary_over_a_tag_nothing_carried_conflicts_with_its_first_assignment
    [Fact]
    public async Task a_boundary_over_a_tag_nothing_carried_conflicts_with_its_first_assignment()
    {
        var tag = new LifecycleTagId(Guid.NewGuid());
        var untagged = await appendUntaggedAsync();

        await using var decision = OpenSession();
        var boundary = await fetchAsync(decision, new EventTagQuery().Or(tag));
        boundary.Aggregate.ShouldBeNull();

        await assignAsync(untagged, tag);

        boundary.AppendOne(happened(decision, tag));
        await shouldConflictAsync(decision);
    }

    // Marten Bug_6078 an_assignment_that_matches_nothing_writes_no_row, read as a boundary: an assignment that tags
    // nothing is not news to a boundary over the tag.
    [Fact]
    public async Task an_assignment_that_matches_nothing_leaves_a_boundary_alone()
    {
        var tag = new LifecycleTagId(Guid.NewGuid());

        await using var decision = OpenSession();
        var boundary = await fetchAsync(decision, new EventTagQuery().Or(tag));

        await assignAsync(Guid.NewGuid(), tag);

        boundary.AppendOne(happened(decision, tag));
        await SaveChangesAsync(decision);

        (await countAsync(tag)).ShouldBe(1);
    }

    private static EventTagQuery queryFor(LifecycleTagId tag, bool byEventType)
    {
        var query = new EventTagQuery().Or(tag);
        return byEventType ? query.AndEventsOfType<LifecycleHappened>() : query;
    }

    #endregion

    #region Compaction

    // Marten deleting_tagged_events.compacting_a_tagged_stream_deletes_the_tag_rows_of_the_folded_events and
    // compacting_deletes_the_rows_of_every_registered_tag_table: compacting a tagged stream must not fail (marten
    // shipped 23503 here), the folded events leave the tag reads, and the compacted event and the neighbour stay.
    [Fact]
    public async Task compacting_a_tagged_stream_leaves_its_survivor_and_its_neighbour_in_the_tag_reads()
    {
        Assert.SkipUnless(theFixture.SupportsStreamCompacting,
            "This store does not implement IEventStoreOperations.CompactStreamAsync.");

        var streamId = Guid.NewGuid();
        var neighbourId = Guid.NewGuid();
        var tag = new LifecycleTagId(Guid.NewGuid());
        var email = new LifecycleEmail("ledger-" + Guid.NewGuid().ToString("N"));

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<LifecycleLedger>(streamId,
                tagged(session, new LifecycleHappened("main"), tag, email),
                tagged(session, new LifecycleNoted("10"), tag, email),
                tagged(session, new LifecycleNoted("5"), tag, email));

            // The same tag value on another stream, which compaction does not touch
            EventsFor(session).StartStream<LifecycleLedger>(neighbourId,
                tagged(session, new LifecycleHappened("neighbour"), tag));

            await SaveChangesAsync(session);
        }

        (await countAsync(tag)).ShouldBe(4);

        await using (var session = OpenSession())
        {
            await EventsFor(session).CompactStreamAsync<LifecycleLedger>(streamId);
            await SaveChangesAsync(session);
        }

        await using (var query = OpenSession())
        {
            var compacted = (await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation)).Single()
                .Data.ShouldBeOfType<Compacted<LifecycleLedger>>();
            compacted.Snapshot.Count.ShouldBe(3);

            (await EventsFor(query).FetchStreamAsync(neighbourId, token: Cancellation)).Count.ShouldBe(1);
        }

        // The two folded events took their tags with them; the compacted event and the neighbour keep theirs
        (await countAsync(tag)).ShouldBe(2);
        (await countAsync(email)).ShouldBe(1);
    }

    #endregion

    #region Registration

    // Marten explicit_tag_type_registration.tags_queries_and_the_boundary_work_from_an_explicit_registration
    [Fact]
    public async Task tags_queries_and_the_boundary_work_from_an_explicit_registration()
    {
        Assert.SkipUnless(theFixture.SupportsExplicitTagTypeRegistration,
            "This store's registrar does not implement RegisterTagType<TTag, TInner> (jasperfx#1472).");
        await theFixture.ConfigureAsync(_explicitConfiguration);
        await theFixture.CleanEventDataAsync();

        var enrollee = new LifecycleEnrolleeId(Guid.NewGuid());
        var cohort = new LifecycleCohortId("cohort-" + Guid.NewGuid().ToString("N"));

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(Guid.NewGuid(), tagged(session, new LifecycleHappened("Alice"), enrollee, cohort));
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            (await EventsFor(session).QueryByTagsAsync(new EventTagQuery().Or(enrollee), Cancellation)).Count.ShouldBe(1);
            (await EventsFor(session).QueryByTagsAsync(new EventTagQuery().Or(cohort), Cancellation)).Count.ShouldBe(1);

            var boundary = await fetchAsync(session, new EventTagQuery().Or(enrollee));
            boundary.Aggregate!.Count.ShouldBe(1);

            boundary.AppendOne(tagged(session, new LifecycleNoted("week 1"), enrollee));
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            var state = await EventsFor(session).AggregateByTagsAsync<LifecycleBoundary>(
                new EventTagQuery().Or(enrollee), Cancellation);
            state!.Count.ShouldBe(2);
        }
    }

    #endregion
}
