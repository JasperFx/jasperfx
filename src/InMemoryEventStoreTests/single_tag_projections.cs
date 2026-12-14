using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Shouldly;

namespace InMemoryEventStoreTests;

public record SuiteNumber(int Value);

public record SuiteBooked(int Nights);

public record SuiteCleaned;

public record SuiteClosed;

/// <summary>Keyed by the int inside the tag.</summary>
public class SuiteLedger
{
    public int Id { get; set; }
    public int Nights { get; set; }
    public int Cleanings { get; set; }
}

public partial class SuiteLedgerProjection : SingleTagProjection<SuiteLedger, SuiteNumber, int>
{
    public SuiteLedger Create(SuiteBooked e) => new() { Nights = e.Nights };

    public void Apply(SuiteBooked e, SuiteLedger ledger) => ledger.Nights += e.Nights;

    public void Apply(SuiteCleaned e, SuiteLedger ledger) => ledger.Cleanings++;

    public bool ShouldDelete(SuiteClosed e) => true;
}

/// <summary>Keyed by the tag itself.</summary>
public class SuiteCard
{
    public SuiteNumber Id { get; set; } = null!;
    public int Nights { get; set; }
}

public partial class SuiteCardProjection : SingleTagProjection<SuiteCard, SuiteNumber>
{
    public SuiteCard Create(SuiteBooked e) => new() { Nights = e.Nights };

    public void Apply(SuiteBooked e, SuiteCard card) => card.Nights += e.Nights;
}

/// <summary>The attribute form: no projection class, and no identity member either, so keyed by the tag.</summary>
[AggregateByTag(typeof(SuiteNumber))]
public class SuiteHousekeeping
{
    public int Cleanings { get; set; }

    public static SuiteHousekeeping Create(SuiteBooked e) => new();

    public void Apply(SuiteCleaned e) => Cleanings++;
}

/// <summary>The attribute form keyed by its own identity member, the int the tag wraps.</summary>
[AggregateByTag(typeof(SuiteNumber))]
public class SuiteOccupancy
{
    public int Id { get; set; }
    public int Nights { get; set; }

    public static SuiteOccupancy Create(SuiteBooked e) => new() { Nights = e.Nights };

    public void Apply(SuiteBooked e) => Nights += e.Nights;
}

/// <summary>An identity that is neither the tag nor what it wraps.</summary>
[AggregateByTag(typeof(SuiteNumber))]
public class MiskeyedSuite
{
    public string Id { get; set; } = "";

    public static MiskeyedSuite Create(SuiteBooked e) => new();
}

/// <summary>
/// jasperfx#1420: a document per value of a DCB tag type that is not a stream identity, its events spread over many
/// streams: <c>SingleTagProjection</c> in both identity forms, the <c>[AggregateByTag]</c> document registered with
/// <c>Snapshot&lt;T&gt;()</c>, and rebuilding one tag value's document.
/// </summary>
public class single_tag_projections
{
    private readonly InMemoryDocumentStore theStore = new();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public single_tag_projections()
    {
        theStore.Events.RegisterTagType<SuiteNumber, int>(x => x.Value, "suite");
        theStore.Events.AddEventType(typeof(SuiteBooked));
        theStore.Events.AddEventType(typeof(SuiteCleaned));
        theStore.Events.AddEventType(typeof(SuiteClosed));
    }

    // Each event in a stream of its own: the grouping is by tag, never by stream
    private async Task appendAsync(object body, params int[] suites)
    {
        await using var session = theStore.LightweightSession();
        var tagged = session.Events.BuildEvent(body);
        foreach (var suite in suites) tagged.WithTag(new SuiteNumber(suite));

        session.Events.StartStream(Guid.NewGuid(), tagged);
        await session.SaveChangesAsync(Cancellation);
    }

    private async Task seedAsync()
    {
        await appendAsync(new SuiteBooked(3), 101);
        await appendAsync(new SuiteCleaned(), 101);
        await appendAsync(new SuiteBooked(2), 102);

        // One event, two suites
        await appendAsync(new SuiteCleaned(), 101, 102);
    }

    private async Task<T?> loadAsync<T>(object id) where T : notnull
    {
        await using var query = theStore.QuerySession();
        return await query.LoadAsync<T>(id, Cancellation);
    }

    // ---- the projection class ----

    [Fact]
    public async Task events_from_many_streams_fold_into_the_document_their_tag_names()
    {
        theStore.Projections.Add(new SuiteLedgerProjection(), ProjectionLifecycle.Inline);

        await seedAsync();

        var first = (await loadAsync<SuiteLedger>(101)).ShouldNotBeNull();
        first.Nights.ShouldBe(3);
        first.Cleanings.ShouldBe(2);
        first.Id.ShouldBe(101);

        var second = (await loadAsync<SuiteLedger>(102)).ShouldNotBeNull();
        second.Nights.ShouldBe(2);
        second.Cleanings.ShouldBe(1);
    }

    [Fact]
    public async Task a_document_keyed_by_the_tag_itself()
    {
        theStore.Projections.Add(new SuiteCardProjection(), ProjectionLifecycle.Inline);

        await seedAsync();
        await appendAsync(new SuiteBooked(4), 101);

        var card = (await loadAsync<SuiteCard>(new SuiteNumber(101))).ShouldNotBeNull();
        card.Nights.ShouldBe(7);
        card.Id.ShouldBe(new SuiteNumber(101));
    }

    [Fact]
    public async Task an_untagged_event_reaches_no_document()
    {
        theStore.Projections.Add(new SuiteLedgerProjection(), ProjectionLifecycle.Inline);

        await appendAsync(new SuiteBooked(3));

        (await loadAsync<SuiteLedger>(0)).ShouldBeNull();
    }

    [Fact]
    public async Task should_delete_removes_the_tag_values_document()
    {
        theStore.Projections.Add(new SuiteLedgerProjection(), ProjectionLifecycle.Inline);

        await seedAsync();
        await appendAsync(new SuiteClosed(), 101);

        (await loadAsync<SuiteLedger>(101)).ShouldBeNull();
        (await loadAsync<SuiteLedger>(102)).ShouldNotBeNull();
    }

    [Fact]
    public void the_projection_describes_itself()
    {
        ISingleTagProjection projection = new SuiteLedgerProjection();

        projection.Name.ShouldBe(nameof(SuiteLedger));
        projection.TagType.ShouldBe(typeof(SuiteNumber));
        projection.DocumentType.ShouldBe(typeof(SuiteLedger));
        projection.IdentityType.ShouldBe(typeof(int));

        // One identity's events can be read back by tag, so the daemon can rebuild, park and replay one document
        ((SuiteLedgerProjection)projection).IdentityAccess.Class.ShouldBe(IdentityAccessClass.Tag);
        ((ProjectionBase)projection).IncludeEventTags.ShouldBeTrue();
    }

    [Fact]
    public void to_identity_takes_the_tag_or_the_value_it_wraps()
    {
        ISingleTagProjection byValue = new SuiteLedgerProjection();
        byValue.ToIdentity(new SuiteNumber(7)).ShouldBe(7);
        byValue.ToIdentity(7).ShouldBe(7);

        ISingleTagProjection byTag = new SuiteCardProjection();
        byTag.ToIdentity(new SuiteNumber(7)).ShouldBe(new SuiteNumber(7));
        byTag.ToIdentity(7).ShouldBe(new SuiteNumber(7));

        Should.Throw<ArgumentOutOfRangeException>(() => byValue.ToIdentity("seven"));
        Should.Throw<ArgumentOutOfRangeException>(() => byTag.ToIdentity(Guid.NewGuid()));
    }

    [Fact]
    public void an_identity_that_is_neither_the_tag_nor_its_value_is_refused()
    {
        Should.Throw<InvalidProjectionException>(() => new SingleTagProjection<SuiteLedger, SuiteNumber, Guid>())
            .Message.ShouldContain(nameof(SuiteNumber));
    }

    [Fact]
    public async Task an_unregistered_tag_type_is_refused_at_startup()
    {
        var store = new InMemoryDocumentStore();
        store.Events.AutoDiscoverTagTypes = false;
        store.Events.AddEventType(typeof(SuiteBooked));
        store.Projections.Add(new SuiteLedgerProjection(), ProjectionLifecycle.Inline);

        await using var session = store.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), new SuiteBooked(1));

        (await Should.ThrowAsync<InvalidProjectionException>(() => session.SaveChangesAsync(Cancellation)))
            .Message.ShouldContain("IdentityFromTag<SuiteNumber>");
    }

    /// <summary>
    /// Tag type discovery (jasperfx#1349) registers a strong-typed projection identity as a tag, and associates it with
    /// the aggregate so a boundary routes by it. A single-tag projection's documents are not streams, so its tag is
    /// registered without that association, and a boundary does not start appending to a stream named "101".
    /// </summary>
    [Fact]
    public async Task tag_discovery_does_not_tie_a_single_tag_projections_tag_to_a_stream()
    {
        var store = new InMemoryDocumentStore();
        store.Events.AutoDiscoverTagTypes.ShouldBeTrue();
        store.Events.AddEventType(typeof(SuiteBooked));
        store.Projections.Add(new SuiteCardProjection(), ProjectionLifecycle.Inline);

        await using var session = store.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), session.Events.BuildEvent(new SuiteBooked(1)).WithTag(new SuiteNumber(5)));
        await session.SaveChangesAsync(Cancellation);

        var registration = store.Events.FindTagType(typeof(SuiteNumber)).ShouldNotBeNull();
        registration.AggregateType.ShouldBeNull();
        registration.IsStreamIdentity.ShouldBeFalse();

        await using var query = store.QuerySession();
        (await query.LoadAsync<SuiteCard>(new SuiteNumber(5), Cancellation)).ShouldNotBeNull().Nights.ShouldBe(1);
    }

    // ---- the attribute form ----

    [Fact]
    public async Task an_aggregate_by_tag_document_needs_no_projection_class()
    {
        theStore.Projections.Snapshot<SuiteHousekeeping>(SnapshotLifecycle.Inline);

        await seedAsync();

        (await loadAsync<SuiteHousekeeping>(new SuiteNumber(101))).ShouldNotBeNull().Cleanings.ShouldBe(2);
        (await loadAsync<SuiteHousekeeping>(new SuiteNumber(102))).ShouldNotBeNull().Cleanings.ShouldBe(1);

        var projection = theStore.Projections.All.OfType<ISingleTagProjection>().ShouldHaveSingleItem();
        projection.IdentityType.ShouldBe(typeof(SuiteNumber));
    }

    [Fact]
    public async Task an_aggregate_by_tag_document_is_keyed_by_its_identity_member()
    {
        theStore.Projections.Snapshot<SuiteOccupancy>(SnapshotLifecycle.Inline);

        await seedAsync();
        await appendAsync(new SuiteBooked(5), 102);

        var occupancy = (await loadAsync<SuiteOccupancy>(102)).ShouldNotBeNull();
        occupancy.Nights.ShouldBe(7);
        occupancy.Id.ShouldBe(102);
    }

    [Fact]
    public void an_aggregate_by_tag_document_keyed_by_something_else_is_refused()
    {
        var ex = Should.Throw<InvalidProjectionException>(() =>
            theStore.Projections.Snapshot<MiskeyedSuite>(SnapshotLifecycle.Inline));

        ex.Message.ShouldContain(nameof(MiskeyedSuite));
        ex.Message.ShouldContain("but it is string");
    }

    [Fact]
    public async Task an_async_aggregate_by_tag_document_is_built_by_the_daemon()
    {
        theStore.Projections.Snapshot<SuiteOccupancy>(SnapshotLifecycle.Async);
        await seedAsync();

        var daemon = await theStore.BuildProjectionDaemonAsync();
        try
        {
            await daemon.StartAllAsync();
            var database = (await theStore.AllDatabases()).Single();
            await database.WaitForNonStaleProjectionDataAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            await daemon.StopAllAsync();
            daemon.Dispose();
        }

        (await loadAsync<SuiteOccupancy>(101)).ShouldNotBeNull().Nights.ShouldBe(3);
        (await loadAsync<SuiteOccupancy>(102)).ShouldNotBeNull().Nights.ShouldBe(2);
    }

    // ---- rebuilding one tag value's document ----

    private async Task corruptAsync<T>(T document) where T : notnull
    {
        await using var session = theStore.LightweightSession();
        session.Store(document);
        await session.SaveChangesAsync(Cancellation);
    }

    [Fact]
    public async Task rebuilding_one_tag_value_folds_its_document_again()
    {
        theStore.Projections.Add(new SuiteLedgerProjection(), ProjectionLifecycle.Inline);
        await seedAsync();

        await corruptAsync(new SuiteLedger { Id = 101, Nights = 99, Cleanings = 99 });
        await corruptAsync(new SuiteLedger { Id = 102, Nights = 99, Cleanings = 99 });

        await theStore.RebuildSingleTagAsync<SuiteLedger>(new SuiteNumber(101), token: Cancellation);

        var rebuilt = (await loadAsync<SuiteLedger>(101)).ShouldNotBeNull();
        rebuilt.Nights.ShouldBe(3);
        rebuilt.Cleanings.ShouldBe(2);

        // Only that one
        (await loadAsync<SuiteLedger>(102)).ShouldNotBeNull().Nights.ShouldBe(99);
    }

    [Fact]
    public async Task the_tag_value_can_be_given_as_the_value_it_wraps()
    {
        theStore.Projections.Add(new SuiteCardProjection(), ProjectionLifecycle.Inline);
        await seedAsync();
        await corruptAsync(new SuiteCard { Id = new SuiteNumber(102), Nights = 99 });

        await theStore.RebuildSingleTagAsync<SuiteCard>(102, token: Cancellation);

        (await loadAsync<SuiteCard>(new SuiteNumber(102))).ShouldNotBeNull().Nights.ShouldBe(2);
    }

    [Fact]
    public async Task an_aggregate_by_tag_document_can_be_rebuilt()
    {
        theStore.Projections.Snapshot<SuiteOccupancy>(SnapshotLifecycle.Inline);
        await seedAsync();
        await corruptAsync(new SuiteOccupancy { Id = 101, Nights = 99 });

        await theStore.RebuildSingleTagAsync<SuiteOccupancy>(new SuiteNumber(101), token: Cancellation);

        (await loadAsync<SuiteOccupancy>(101)).ShouldNotBeNull().Nights.ShouldBe(3);
    }

    [Fact]
    public async Task a_tag_value_with_no_events_leaves_no_document()
    {
        theStore.Projections.Add(new SuiteLedgerProjection(), ProjectionLifecycle.Inline);
        await seedAsync();
        await corruptAsync(new SuiteLedger { Id = 303, Nights = 1 });

        await theStore.RebuildSingleTagAsync<SuiteLedger>(new SuiteNumber(303), token: Cancellation);

        (await loadAsync<SuiteLedger>(303)).ShouldBeNull();
    }

    [Fact]
    public async Task a_tag_value_that_folds_to_a_delete_leaves_no_document()
    {
        theStore.Projections.Add(new SuiteLedgerProjection(), ProjectionLifecycle.Inline);
        await seedAsync();
        await appendAsync(new SuiteClosed(), 101);
        await corruptAsync(new SuiteLedger { Id = 101, Nights = 99 });

        await theStore.RebuildSingleTagAsync<SuiteLedger>(new SuiteNumber(101), token: Cancellation);

        (await loadAsync<SuiteLedger>(101)).ShouldBeNull();
    }

    [Fact]
    public async Task a_rebuild_reads_only_the_tenants_events()
    {
        theStore.Projections.Add(new SuiteLedgerProjection(), ProjectionLifecycle.Inline);

        await using (var session = theStore.LightweightSession("tenant-a"))
        {
            session.Events.StartStream(Guid.NewGuid(), session.Events.BuildEvent(new SuiteBooked(4)).WithTag(new SuiteNumber(7)));
            await session.SaveChangesAsync(Cancellation);
        }

        await using (var session = theStore.LightweightSession("tenant-b"))
        {
            session.Events.StartStream(Guid.NewGuid(), session.Events.BuildEvent(new SuiteBooked(9)).WithTag(new SuiteNumber(7)));
            await session.SaveChangesAsync(Cancellation);
        }

        await theStore.RebuildSingleTagAsync<SuiteLedger>(7, "tenant-a", Cancellation);

        await using var query = theStore.QuerySession("tenant-a");
        (await query.LoadAsync<SuiteLedger>(7, Cancellation)).ShouldNotBeNull().Nights.ShouldBe(4);
    }

    [Fact]
    public async Task the_store_agnostic_entry_point_rebuilds_by_document_type()
    {
        theStore.Projections.Add(new SuiteLedgerProjection(), ProjectionLifecycle.Inline);
        await seedAsync();
        await corruptAsync(new SuiteLedger { Id = 101, Nights = 99 });

        IEventStore store = theStore;
        store.SupportsSingleTagRebuild.ShouldBeTrue();

        await store.RebuildSingleTagAsync(typeof(SuiteLedger), new SuiteNumber(101), null, Cancellation);

        (await loadAsync<SuiteLedger>(101)).ShouldNotBeNull().Nights.ShouldBe(3);
    }

    [Fact]
    public async Task a_document_no_single_tag_projection_produces_is_refused()
    {
        theStore.Projections.Snapshot<SuiteCount>(SnapshotLifecycle.Inline);

        (await Should.ThrowAsync<ArgumentException>(() =>
                theStore.RebuildSingleTagAsync<SuiteCount>(new SuiteNumber(1), token: Cancellation)))
            .Message.ShouldContain(nameof(SuiteCount));
    }

    [Fact]
    public async Task a_value_of_the_wrong_type_is_refused_before_anything_is_written()
    {
        theStore.Projections.Add(new SuiteLedgerProjection(), ProjectionLifecycle.Inline);
        await seedAsync();
        await corruptAsync(new SuiteLedger { Id = 101, Nights = 99 });

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            theStore.RebuildSingleTagAsync<SuiteLedger>(Guid.NewGuid(), token: Cancellation));

        (await loadAsync<SuiteLedger>(101)).ShouldNotBeNull().Nights.ShouldBe(99);
    }

    /// <summary>
    /// An async projection is folded up to its shard's committed position only, so the daemon does not apply the
    /// events after it a second time when it catches up.
    /// </summary>
    [Fact]
    public async Task an_async_projection_is_rebuilt_up_to_its_shards_position()
    {
        theStore.Projections.Add(new SuiteLedgerProjection(), ProjectionLifecycle.Async);
        await seedAsync();

        var daemon = await theStore.BuildProjectionDaemonAsync();
        var database = (await theStore.AllDatabases()).Single();

        await daemon.StartAllAsync();
        await database.WaitForNonStaleProjectionDataAsync(TimeSpan.FromSeconds(30));
        await daemon.StopAllAsync();

        // Appended while nothing runs the shard
        await appendAsync(new SuiteBooked(10), 101);
        await corruptAsync(new SuiteLedger { Id = 101, Nights = 99 });

        await theStore.RebuildSingleTagAsync<SuiteLedger>(101, token: Cancellation);
        (await loadAsync<SuiteLedger>(101)).ShouldNotBeNull().Nights.ShouldBe(3);

        try
        {
            await daemon.StartAllAsync();
            await database.WaitForNonStaleProjectionDataAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            await daemon.StopAllAsync();
            daemon.Dispose();
        }

        (await loadAsync<SuiteLedger>(101)).ShouldNotBeNull().Nights.ShouldBe(13);
    }
}

/// <summary>A plain stream snapshot, which is not a single-tag projection.</summary>
public class SuiteCount
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(SuiteBooked e) => Count++;
}
