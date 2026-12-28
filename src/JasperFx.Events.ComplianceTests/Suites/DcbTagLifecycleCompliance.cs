using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Microsoft.Extensions.Logging;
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

/// <summary>jasperfx#1526: wraps a <see cref="DateTime" />, which no tag table holds, so every registration refuses it.</summary>
public record struct LifecycleMoment(DateTime Value);

/// <summary>jasperfx#1526: wraps a <see cref="DateOnly" />, the newest supported tag value.</summary>
public record struct LifecycleDay(DateOnly Value);

/// <summary>jasperfx#1526: wraps a <see cref="short" />.</summary>
public record struct LifecycleShelf(short Value);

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

    // jasperfx#1526: a store asked to register a tag type it can't store, through its own registration member
    private static readonly Action<ComplianceStoreConfig> _unsupportedTagConfiguration = config =>
    {
        config.SchemaName = "compliance_dcb_lifecycle_unsupported";

        config.AddEventType<LifecycleHappened>();
        config.RegisterTagType<LifecycleMoment>("lifecycle_moment");
    };

    private static readonly Action<ComplianceStoreConfig> _unsupportedExplicitTagConfiguration = config =>
    {
        config.SchemaName = "compliance_dcb_lifecycle_unsupported";

        config.AddEventType<LifecycleHappened>();
        config.RegisterTagType<LifecycleMoment, DateTime>(x => x.Value, "lifecycle_moment");
    };

    // marten#6412: the suite's own store again, over archived stream partitioning, for the facts that only mean
    // something on a partitioned store. Under the ArchivedStreamPartitioningAxis every other fact runs there too.
    private static readonly Action<ComplianceStoreConfig> _partitionedConfiguration = config =>
    {
        _configuration(config);
        config.SchemaName = "compliance_dcb_lifecycle_archpart";
        config.UseArchivedStreamPartitioning = true;
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private async Task usePartitionedStoreAsync()
    {
        Assert.SkipUnless(theFixture.SupportsArchivedStreamPartitioning,
            "This store does not keep archived streams in partitions of their own.");
        skipUnlessArchives();
        await theFixture.ConfigureAsync(_partitionedConfiguration);
    }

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

    #region A tombstone racing another save (jasperfx#1531)

    // Marten Bug_6035_tombstone_erasure_concurrency and Polecat tombstone_tag_erasure_concurrency_tests (polecat#890)
    // hold one save at its commit point and watch the other. They assert on the version row; these assert what the row
    // is for: the tag reads afterwards, and that the tag still decides the next boundary. Neither asserts that the
    // second save waits, which is how a locking store gets there, not the rule.

    private void skipUnlessSavesCanBeHeld()
    {
        skipUnlessTombstones();
        Assert.SkipUnless(theFixture.SupportsHoldingASaveAtCommit,
            "This store cannot hold a save open at its commit point, so no second save can run beside it.");
    }

    // Gives a second save the chance to run, or to block, while the first is held
    private static Task<Task> settleAsync(Task second) => Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(750)));

    // The tag still decides after the race: a boundary over it reads what is left, and loses to the next append under it
    private async Task theTagStillDecidesAsync(LifecycleTagId course, int expected)
    {
        await using var session = OpenSession();
        var boundary = await fetchAsync(session, new EventTagQuery().Or(course));
        boundary.Aggregate!.Count.ShouldBe(expected);

        await appendAsync(course);

        boundary.AppendOne(happened(session, course));
        await shouldConflictAsync(session);
    }

    // Marten Bug_6035_tombstone_erasure_concurrency.a_tombstone_behind_an_append_in_flight_sees_the_append_and_keeps_the_row,
    // Polecat's same-named fact: the append still carries the tag, so the tombstone must not erase it.
    [Fact]
    public async Task a_tombstone_behind_an_append_in_flight_leaves_the_tag_with_the_append()
    {
        skipUnlessSavesCanBeHeld();

        var course = new LifecycleTagId(Guid.NewGuid());
        var doomed = await appendAsync(course);

        var hold = new ComplianceCommitHold();
        await using var appending = OpenSession();
        theFixture.HoldSaveAtCommit(appending, hold);
        EventsFor(appending).Append(Guid.NewGuid(), happened(appending, course));
        var append = SaveChangesAsync(appending);
        await hold.Reached.WaitAsync(hold.Timeout, Cancellation);

        await using var tombstoning = OpenSession();
        EventsFor(tombstoning).TombstoneStream(doomed);
        var tombstone = SaveChangesAsync(tombstoning);
        await settleAsync(tombstone);

        hold.Release();
        await append;
        await tombstone;

        (await countAsync(course)).ShouldBe(1);
        (await existsAsync(course)).ShouldBeTrue();
        await theTagStillDecidesAsync(course, 1);
    }

    // Marten Bug_6035_tombstone_erasure_concurrency.an_append_behind_a_tombstone_creates_the_row_again, Polecat's
    // same-named fact: whatever the tombstone erased, the append that lands behind it carries the tag again.
    [Fact]
    public async Task an_append_behind_a_tombstone_carries_the_tag_again()
    {
        skipUnlessSavesCanBeHeld();

        var course = new LifecycleTagId(Guid.NewGuid());
        var doomed = await appendAsync(course);

        var hold = new ComplianceCommitHold();
        await using var tombstoning = OpenSession();
        theFixture.HoldSaveAtCommit(tombstoning, hold);
        EventsFor(tombstoning).TombstoneStream(doomed);
        var tombstone = SaveChangesAsync(tombstoning);
        await hold.Reached.WaitAsync(hold.Timeout, Cancellation);

        await using var appending = OpenSession();
        EventsFor(appending).Append(Guid.NewGuid(), happened(appending, course));
        var append = SaveChangesAsync(appending);
        await settleAsync(append);

        hold.Release();
        await tombstone;
        await append;

        (await countAsync(course)).ShouldBe(1);
        await theTagStillDecidesAsync(course, 1);
    }

    // Marten Bug_6035_tombstone_erasure_concurrency.a_boundary_behind_a_tombstone_loses, Polecat's same-named fact. The
    // boundary read the event the held tombstone is erasing. A store that makes the boundary's save wait (Marten,
    // Polecat) refuses it once the tombstone commits. A save that finished while the tombstone was still held came
    // first, which is a serial order too, and then its own event is what is left.
    [Fact]
    public async Task a_boundary_behind_a_tombstone_loses()
    {
        skipUnlessSavesCanBeHeld();

        var course = new LifecycleTagId(Guid.NewGuid());
        var doomed = await appendAsync(course);

        await using var bounded = OpenSession();
        var boundary = await fetchAsync(bounded, new EventTagQuery().Or(course));
        boundary.Aggregate!.Count.ShouldBe(1);

        var hold = new ComplianceCommitHold();
        await using var tombstoning = OpenSession();
        theFixture.HoldSaveAtCommit(tombstoning, hold);
        EventsFor(tombstoning).TombstoneStream(doomed);
        var tombstone = SaveChangesAsync(tombstoning);
        await hold.Reached.WaitAsync(hold.Timeout, Cancellation);

        boundary.AppendOne(happened(bounded, course));
        var save = SaveChangesAsync(bounded);
        var savedFirst = await settleAsync(save) == save;

        hold.Release();
        await tombstone;

        if (savedFirst)
        {
            await save;
            (await countAsync(course)).ShouldBe(1);
        }
        else
        {
            await ShouldFailWithAsync<DcbConcurrencyException>(() => save);
            (await countAsync(course)).ShouldBe(0);
        }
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

    #region Over archived stream partitioning (marten#6412)

    // Marten Bug_5675_archiving_a_tagged_stream.tag_queries_exclude_archived_events, its partitioned rows. On a
    // partitioned store each tag table is partitioned too, and archiving a tagged stream once failed outright
    // (marten#5675: the tag rows were left behind and the delete was refused) and then left its events in the tag reads
    // (marten#5677). Archiving moves the events and their tags together, and every tag read leaves them out.
    [Fact]
    public async Task over_archived_partitioning_tag_reads_leave_out_an_archived_streams_events()
    {
        await usePartitionedStoreAsync();

        var tag = new LifecycleTagId(Guid.NewGuid());
        var onlyArchived = new LifecycleTagId(Guid.NewGuid());
        var archived = await appendAsync(tag);
        var kept = await appendAsync(tag);
        var archivedOnly = await appendAsync(onlyArchived);

        await archiveAsync(archived);
        await archiveAsync(archivedOnly);

        await using var session = OpenSession();
        var events = await EventsFor(session).QueryByTagsAsync(new EventTagQuery().Or(tag), Cancellation);
        events.Count.ShouldBe(1);
        events[0].StreamId.ShouldBe(kept);

        (await existsAsync(tag)).ShouldBeTrue();
        (await existsAsync(onlyArchived)).ShouldBeFalse();

        var boundary = await fetchAsync(session, new EventTagQuery().Or(onlyArchived));
        boundary.Events.Count.ShouldBe(0);
        boundary.Aggregate.ShouldBeNull();
    }

    // The way back: un-archiving moves the events and their tags back into the live partition, so the tag reads and
    // a boundary over the tag see them again.
    [Fact]
    public async Task over_archived_partitioning_un_archiving_a_tagged_stream_brings_it_back_to_the_tag_reads()
    {
        await usePartitionedStoreAsync();
        skipUnlessUnarchives();

        var tag = new LifecycleTagId(Guid.NewGuid());
        var other = new LifecycleEmail("partitioned-" + Guid.NewGuid().ToString("N"));
        var streamId = await appendAsync(tag, other);

        await archiveAsync(streamId);
        (await countAsync(tag)).ShouldBe(0);
        (await countAsync(other)).ShouldBe(0);

        await unArchiveAsync(streamId);
        (await countAsync(tag)).ShouldBe(1);
        (await countAsync(other)).ShouldBe(1);

        await using var decision = OpenSession();
        var boundary = await fetchAsync(decision, new EventTagQuery().Or(tag));
        boundary.Aggregate!.Count.ShouldBe(1);
        boundary.AppendOne(happened(decision, tag));
        await SaveChangesAsync(decision);

        (await countAsync(tag)).ShouldBe(2);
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

    // jasperfx#1531, Marten Bug_6035_tombstone_erases_dcb_tag_values.a_tag_only_compacted_events_carried_keeps_its_row
    // and Polecat's same-named fact, read through the tag reads and the boundary. A tombstone finds a stream's tags
    // through its events, and compaction has already deleted the event that carried this one, so whether the store
    // keeps a version entry for the tag stays with the store. What is shared: the tombstone saves, the stream's tags
    // are gone from the reads, and a boundary over the tag starts empty and saves.
    [Fact]
    public async Task tombstoning_a_compacted_stream_leaves_nothing_in_the_tag_reads()
    {
        skipUnlessTombstones();
        Assert.SkipUnless(theFixture.SupportsStreamCompacting,
            "This store does not implement IEventStoreOperations.CompactStreamAsync.");

        var course = new LifecycleTagId(Guid.NewGuid());
        var streamId = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<LifecycleLedger>(streamId, happened(session, course));
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(streamId, new LifecycleNoted("untagged"));
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            await EventsFor(session).CompactStreamAsync<LifecycleLedger>(streamId);
            await SaveChangesAsync(session);
        }

        await tombstoneAsync(streamId);

        (await countAsync(course)).ShouldBe(0);
        (await existsAsync(course)).ShouldBeFalse();

        await using var retry = OpenSession();
        var boundary = await fetchAsync(retry, new EventTagQuery().Or(course));
        boundary.Aggregate.ShouldBeNull();
        boundary.AppendOne(happened(retry, course));
        await SaveChangesAsync(retry);

        (await countAsync(course)).ShouldBe(1);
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

    // ---- jasperfx#1526: a tag type wrapping a value the store can't keep in a tag table is refused where it is
    // registered. Lifted from Marten's Bug_6331, Polecat's Bug_1237 and Fisher's
    // unsupported_tag_value_types_are_refused_at_registration, which carried the same facts. They run on a new registry
    // of the store's own kind, so the configured store is never changed. ----

    private void skipUnlessTagValueTypeValidation()
        => Assert.SkipUnless(theFixture.SupportsTagValueTypeValidation,
            "This store's fixture does not implement CreateUnconfiguredEventRegistry (jasperfx#1526).");

    private const string UnsupportedDateTime = "Unsupported tag value type 'DateTime'";

    private static void shouldBeRefused(EventRegistry registry, Func<ITagTypeRegistration> register)
    {
        var message = Should.Throw<InvalidOperationException>(() => register()).Message;

        message.ShouldContain(UnsupportedDateTime);
        message.ShouldContain(nameof(LifecycleMoment));
        message.ShouldContain("Supported types: " + string.Join(", ", registry.StorableTagValueTypes.Select(x => x.Name)));

        // A refusal leaves nothing behind for a later read or schema build to trip over
        registry.FindTagType(typeof(LifecycleMoment)).ShouldBeNull();
        registry.TagTypes.ShouldNotContain(x => x.TagType == typeof(LifecycleMoment));
    }

    // Marten/Polecat/Fisher register_tag_type_refuses_a_date_time_tag, ..._with_a_table_suffix_..., the explicit
    // unwrapper overload and a_refused_registration_leaves_nothing_registered
    [Fact]
    public void a_date_time_tag_is_refused_by_each_registration_overload_and_leaves_nothing_registered()
    {
        skipUnlessTagValueTypeValidation();
        var registry = theFixture.CreateUnconfiguredEventRegistry();

        // TagValueCodec leaves DateTime out on purpose: its text form is not a stable key
        registry.CanStoreTagValueType(typeof(DateTime)).ShouldBeFalse();

        shouldBeRefused(registry, () => registry.RegisterTagType<LifecycleMoment>());
        shouldBeRefused(registry, () => registry.RegisterTagType<LifecycleMoment>("lifecycle_moment"));
        shouldBeRefused(registry, () => registry.RegisterTagType<LifecycleMoment, DateTime>(x => x.Value, "lifecycle_moment"));
        shouldBeRefused(registry, () => registry.RegisterTagType<LifecycleMoment, DateTime>(x => x.Value));
    }

    // Marten/Polecat/Fisher supported_inner_types_still_register and register_tag_type_accepts_a_date_only_tag
    [Fact]
    public void each_supported_inner_type_registers_date_only_included()
    {
        skipUnlessTagValueTypeValidation();
        var registry = theFixture.CreateUnconfiguredEventRegistry();

        foreach (var type in TagValueCodec.SupportedValueTypes)
        {
            registry.CanStoreTagValueType(type).ShouldBeTrue($"{type.Name} is a supported tag value");
        }

        registry.RegisterTagType<LifecycleTagId>().SimpleType.ShouldBe(typeof(Guid));
        registry.RegisterTagType<LifecycleEmail>("lifecycle_email").SimpleType.ShouldBe(typeof(string));
        registry.RegisterTagType<LifecycleNumber>().SimpleType.ShouldBe(typeof(int));
        registry.RegisterTagType<LifecycleAccount>().SimpleType.ShouldBe(typeof(long));
        registry.RegisterTagType<LifecycleShelf>().SimpleType.ShouldBe(typeof(short));
        registry.RegisterTagType<LifecycleDay>().SimpleType.ShouldBe(typeof(DateOnly));
        registry.RegisterTagType<LifecycleCohortId, string>(x => x.Value, "lifecycle_cohort").SimpleType
            .ShouldBe(typeof(string));

        Should.NotThrow(() => registry.AssertTagTypesAreSupported());
    }

    // Marten/Polecat/Fisher a_registration_made_around_the_store_options_is_refused_when_the_store_is_built. Since
    // 3.39 EventRegistry refuses it itself, so whichever member registers it, the store never finishes building.
    [Fact]
    public async Task a_store_configured_with_a_tag_type_it_cannot_store_is_refused_when_it_is_built()
    {
        skipUnlessTagValueTypeValidation();

        await shouldRefuseToBuildAsync(_unsupportedTagConfiguration);

        if (theFixture.SupportsExplicitTagTypeRegistration)
        {
            await shouldRefuseToBuildAsync(_unsupportedExplicitTagConfiguration);
        }
    }

    private async Task shouldRefuseToBuildAsync(Action<ComplianceStoreConfig> configuration)
    {
        var ex = await Should.ThrowAsync<Exception>(() => theFixture.ConfigureAsync(configuration));

        // A store may wrap the refusal in its own startup exception
        var messages = new List<string>();
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        messages.ShouldContain(x => x.Contains(UnsupportedDateTime) && x.Contains(nameof(LifecycleMoment)));
    }

    // Marten/Polecat/Fisher discovery_passes_over_an_identity_wrapping_an_unsupported_type_and_says_why. Marten refuses
    // such a projection on its own (its document has no usable id), so the stores' copies exercise discovery directly,
    // and so does this one, with a projection that is nothing but an identity.
    [Fact]
    public void discovery_passes_over_an_identity_wrapping_an_unsupported_type_and_says_why()
    {
        skipUnlessTagValueTypeValidation();
        var registry = theFixture.CreateUnconfiguredEventRegistry();
        registry.AutoDiscoverTagTypes = true;
        var projection = new IdentityOnlyProjection(typeof(LifecycleMoment));

        var filtering = new WarningLogger();
        registry.ProjectionsForTagDiscovery([projection], filtering).ShouldBeEmpty();
        filtering.WarningsAbout(nameof(LifecycleMoment)).ShouldHaveSingleItem().ShouldContain(UnsupportedDateTime);

        var discovering = new WarningLogger();
        registry.DiscoverTagTypesFrom([projection], discovering)
            .ShouldNotContain(x => x.TagType == typeof(LifecycleMoment));
        discovering.WarningsAbout(nameof(LifecycleMoment)).ShouldHaveSingleItem().ShouldContain(UnsupportedDateTime);

        // Passed over, not registered and then refused when the store is built
        registry.FindTagType(typeof(LifecycleMoment)).ShouldBeNull();
        Should.NotThrow(() => registry.AssertTagTypesAreSupported());
    }

    // Marten/Polecat/Fisher discovery_keeps_an_identity_it_can_store
    [Fact]
    public void discovery_keeps_an_identity_it_can_store()
    {
        skipUnlessTagValueTypeValidation();
        var registry = theFixture.CreateUnconfiguredEventRegistry();
        registry.AutoDiscoverTagTypes = true;
        var projection = new IdentityOnlyProjection(typeof(LifecycleTagId));
        var logger = new WarningLogger();

        registry.ProjectionsForTagDiscovery([projection], logger).ShouldHaveSingleItem().ShouldBeSameAs(projection);

        registry.DiscoverTagTypesFrom([projection], logger).ShouldContain(x => x.TagType == typeof(LifecycleTagId));
        registry.FindTagType(typeof(LifecycleTagId)).ShouldNotBeNull().SimpleType.ShouldBe(typeof(Guid));

        logger.WarningsAbout(nameof(LifecycleTagId)).ShouldBeEmpty();
    }

    /// <summary>
    /// An aggregate projection reduced to what tag discovery reads: its identity type. Discovery never runs it.
    /// </summary>
    private sealed class IdentityOnlyProjection(Type identityType) : IAggregateProjection
    {
        public Type IdentityType { get; } = identityType;
        public Type AggregateType => typeof(LifecycleBoundary);
        public ProjectionLifecycle Lifecycle => ProjectionLifecycle.Live;
        public Daemon.AggregationScope Scope => Daemon.AggregationScope.SingleStream;
        public uint Version => 1;
        public Type[] AllEventTypes => [];
        public AsyncOptions Options { get; } = new();
        public NaturalKeyDefinition? NaturalKeyDefinition => null;
    }

    private sealed class WarningLogger : ILogger
    {
        private readonly List<string> _warnings = new();

        public IReadOnlyList<string> WarningsAbout(string text)
        {
            lock (_warnings)
            {
                return _warnings.Where(x => x.Contains(text)).ToList();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel < LogLevel.Warning) return;

            lock (_warnings)
            {
                _warnings.Add(formatter(state, exception));
            }
        }
    }

    #endregion
}
