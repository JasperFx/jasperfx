using System;
using System.Threading.Tasks;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// An int tag that is not a stream identity: a cabin's events are spread over many streams. A struct, because it is
/// also <see cref="CabinCard" />'s document identity, and Marten and Polecat only take a struct as a strong-typed
/// identifier (marten#6227).
/// </summary>
public record struct CabinNumber(int Value);

public record CabinBooked(int Nights);

public record CabinCleaned;

public record CabinRetired;

/// <summary>Keyed by the int the tag wraps; folds itself through the store's <c>SingleTagProjection&lt;TDoc, TTag, TId&gt;</c>.</summary>
public class CabinTally
{
    public int Id { get; set; }
    public int Nights { get; set; }
    public int Cleanings { get; set; }

    public static CabinTally Create(CabinBooked e) => new() { Nights = e.Nights };

    public void Apply(CabinBooked e) => Nights += e.Nights;

    public void Apply(CabinCleaned e) => Cleanings++;

    public bool ShouldDelete(CabinRetired e) => true;
}

/// <summary>Keyed by the tag itself; folds itself through the store's <c>SingleTagProjection&lt;TDoc, TTag&gt;</c>.</summary>
public class CabinCard
{
    public CabinNumber Id { get; set; }
    public int Nights { get; set; }

    public static CabinCard Create(CabinBooked e) => new() { Nights = e.Nights };

    public void Apply(CabinBooked e) => Nights += e.Nights;
}

#region sample_compliance_aggregate_by_tag_document

/// <summary>The attribute form, keyed by its own identity member: no projection class at all.</summary>
[AggregateByTag(typeof(CabinNumber))]
public class CabinHousekeeping
{
    public int Id { get; set; }
    public int Cleanings { get; set; }

    public static CabinHousekeeping Create(CabinBooked e) => new();

    public void Apply(CabinCleaned e) => Cleanings++;
}

#endregion

/// <summary>
/// The attribute form with no identity member, keyed by the tag. Only for a store whose documents can do without
/// one (<c>SupportsIdentityLessTagDocuments</c>).
/// </summary>
[AggregateByTag(typeof(CabinNumber))]
public class CabinLog
{
    public int Cleanings { get; set; }

    public static CabinLog Create(CabinBooked e) => new();

    public void Apply(CabinCleaned e) => Cleanings++;
}

/// <summary>
/// jasperfx#1420: a document per value of a DCB tag type that is not a stream identity. The store's own
/// <c>SingleTagProjection</c> in both identity forms (the tag, and the value it wraps), an <c>[AggregateByTag]</c>
/// document registered with <c>Snapshot&lt;T&gt;()</c> with and without an identity member, and
/// <see cref="IEventStore.RebuildSingleTagAsync" />.
/// </summary>
/// <remarks>
/// <para>
/// The projection classes are each store's own, so the suite registers them bare through
/// <see cref="ComplianceStoreConfig.AddSingleTagProjection{TDoc,TTag,TId}" /> and the documents fold themselves; no
/// global alias is needed. Every event goes into a stream of its own, so only the tag can bring a document's events
/// together.
/// </para>
/// <para>
/// Gated by <c>SupportsSingleTagProjections</c>; the identity-less facts also by
/// <c>SupportsIdentityLessTagDocuments</c>, and the rebuild facts by <c>SupportsSingleTagRebuild</c>.
/// </para>
/// </remarks>
[RequiresCapability("SupportsSingleTagProjections")]
public abstract class SingleTagProjectionCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static void addEvents(ComplianceStoreConfig config)
    {
        config.AddEventType<CabinBooked>();
        config.AddEventType<CabinCleaned>();
        config.AddEventType<CabinRetired>();
        config.RegisterTagType<CabinNumber>("cabin");
    }

    private static readonly Action<ComplianceStoreConfig> _inline = config =>
    {
        config.SchemaName = "compliance_single_tag_projections";
        addEvents(config);

        #region sample_compliance_single_tag_projection_registration

        // Keyed by the int inside the tag, and by the tag itself
        config.AddSingleTagProjection<CabinTally, CabinNumber, int>(ProjectionLifecycle.Inline);
        config.AddSingleTagProjection<CabinCard, CabinNumber, CabinNumber>(ProjectionLifecycle.Inline);

        // [AggregateByTag]: no projection class
        config.Snapshot<CabinHousekeeping>(SnapshotLifecycle.Inline);

        #endregion
    };

    private static readonly Action<ComplianceStoreConfig> _identityLess = config =>
    {
        config.SchemaName = "compliance_single_tag_projections_identity_less";
        addEvents(config);
        config.Snapshot<CabinLog>(SnapshotLifecycle.Inline);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _inline;

    private void SkipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsSingleTagProjections,
            "This event store has no single-tag projections (jasperfx#1420).");

    private void SkipUnlessRebuildSupported()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsSingleTagRebuild,
            "This event store does not implement IEventStore.RebuildSingleTagAsync (jasperfx#1420).");
    }

    // Each event in a stream of its own: the grouping is by tag, never by stream
    private async Task appendAsync(object body, params int[] cabins)
    {
        // jasperfx#1467: Marten's HStore tag storage keeps one value per tag type on an event
        Assert.SkipUnless(cabins.Length < 2 || theFixture.SupportsSeveralValuesOfOneTagType,
            "This event store's tag storage keeps one value per tag type on an event");

        await using var session = OpenSession();
        var wrapped = EventsFor(session).BuildEvent(body);
        foreach (var cabin in cabins) wrapped.WithTag(new CabinNumber(cabin));

        EventsFor(session).StartStream(Guid.NewGuid(), wrapped);
        await SaveChangesAsync(session);
    }

    private async Task seedAsync()
    {
        await appendAsync(new CabinBooked(3), 101);
        await appendAsync(new CabinCleaned(), 101);
        await appendAsync(new CabinBooked(2), 102);

        // One event, two cabins
        await appendAsync(new CabinCleaned(), 101, 102);
    }

    private async Task<T?> loadAsync<T>(object id) where T : class
    {
        await using var session = OpenSession();
        return await LoadDocumentAsync<T>(session, id);
    }

    private async Task corruptAsync<T>(T document) where T : notnull
    {
        await using var session = OpenSession();
        StoreDocument(session, document);
        await SaveChangesAsync(session);
    }

    #region The projection class

    [Fact]
    public async Task events_from_many_streams_fold_into_the_document_their_tag_names()
    {
        SkipUnlessSupported();
        await seedAsync();

        var first = (await loadAsync<CabinTally>(101)).ShouldNotBeNull();
        first.Nights.ShouldBe(3);
        first.Cleanings.ShouldBe(2);
        first.Id.ShouldBe(101);

        var second = (await loadAsync<CabinTally>(102)).ShouldNotBeNull();
        second.Nights.ShouldBe(2);
        second.Cleanings.ShouldBe(1);
    }

    [Fact]
    public async Task a_document_keyed_by_the_tag_itself()
    {
        SkipUnlessSupported();
        await seedAsync();
        await appendAsync(new CabinBooked(4), 101);

        var card = (await loadAsync<CabinCard>(new CabinNumber(101))).ShouldNotBeNull();
        card.Nights.ShouldBe(7);
        card.Id.ShouldBe(new CabinNumber(101));
    }

    [Fact]
    public async Task an_untagged_event_reaches_no_document()
    {
        SkipUnlessSupported();
        await appendAsync(new CabinBooked(3));

        (await loadAsync<CabinTally>(0)).ShouldBeNull();
    }

    [Fact]
    public async Task should_delete_removes_only_that_tag_values_document()
    {
        SkipUnlessSupported();
        await seedAsync();
        await appendAsync(new CabinRetired(), 101);

        (await loadAsync<CabinTally>(101)).ShouldBeNull();
        (await loadAsync<CabinTally>(102)).ShouldNotBeNull();
    }

    #endregion

    #region The attribute form

    [Fact]
    public async Task an_aggregate_by_tag_document_is_keyed_by_its_identity_member()
    {
        SkipUnlessSupported();
        await seedAsync();

        var housekeeping = (await loadAsync<CabinHousekeeping>(101)).ShouldNotBeNull();
        housekeeping.Cleanings.ShouldBe(2);
        housekeeping.Id.ShouldBe(101);

        (await loadAsync<CabinHousekeeping>(102)).ShouldNotBeNull().Cleanings.ShouldBe(1);
    }

    [Fact]
    public async Task an_aggregate_by_tag_document_with_no_identity_member_is_keyed_by_the_tag()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsIdentityLessTagDocuments,
            "This event store needs an identity member on every document.");

        await theFixture.ConfigureAsync(_identityLess);
        await theFixture.CleanEventDataAsync();
        await seedAsync();

        (await loadAsync<CabinLog>(new CabinNumber(101))).ShouldNotBeNull().Cleanings.ShouldBe(2);
        (await loadAsync<CabinLog>(new CabinNumber(102))).ShouldNotBeNull().Cleanings.ShouldBe(1);
    }

    #endregion

    #region Rebuilding one tag value's document

    [Fact]
    public void the_store_says_whether_it_rebuilds_one_tag_value()
    {
        EventStore.SupportsSingleTagRebuild.ShouldBe(theFixture.SupportsSingleTagRebuild);
    }

    [Fact]
    public async Task rebuilding_one_tag_value_folds_only_its_document_again()
    {
        SkipUnlessRebuildSupported();
        await seedAsync();
        await corruptAsync(new CabinTally { Id = 101, Nights = 99, Cleanings = 99 });
        await corruptAsync(new CabinTally { Id = 102, Nights = 99, Cleanings = 99 });

        await EventStore.RebuildSingleTagAsync(typeof(CabinTally), new CabinNumber(101), null, Cancellation);

        var rebuilt = (await loadAsync<CabinTally>(101)).ShouldNotBeNull();
        rebuilt.Nights.ShouldBe(3);
        rebuilt.Cleanings.ShouldBe(2);

        (await loadAsync<CabinTally>(102)).ShouldNotBeNull().Nights.ShouldBe(99);
    }

    [Fact]
    public async Task the_tag_value_can_be_given_as_the_value_it_wraps()
    {
        SkipUnlessRebuildSupported();
        await seedAsync();
        await corruptAsync(new CabinCard { Id = new CabinNumber(102), Nights = 99 });

        await EventStore.RebuildSingleTagAsync(typeof(CabinCard), 102, null, Cancellation);

        (await loadAsync<CabinCard>(new CabinNumber(102))).ShouldNotBeNull().Nights.ShouldBe(2);
    }

    [Fact]
    public async Task an_aggregate_by_tag_document_can_be_rebuilt()
    {
        SkipUnlessRebuildSupported();
        await seedAsync();
        await corruptAsync(new CabinHousekeeping { Id = 101, Cleanings = 99 });

        await EventStore.RebuildSingleTagAsync(typeof(CabinHousekeeping), new CabinNumber(101), null, Cancellation);

        (await loadAsync<CabinHousekeeping>(101)).ShouldNotBeNull().Cleanings.ShouldBe(2);
    }

    [Fact]
    public async Task a_tag_value_with_no_events_leaves_no_document()
    {
        SkipUnlessRebuildSupported();
        await seedAsync();
        await corruptAsync(new CabinTally { Id = 303, Nights = 1 });

        await EventStore.RebuildSingleTagAsync(typeof(CabinTally), new CabinNumber(303), null, Cancellation);

        (await loadAsync<CabinTally>(303)).ShouldBeNull();
    }

    [Fact]
    public async Task a_tag_value_that_folds_to_a_delete_leaves_no_document()
    {
        SkipUnlessRebuildSupported();
        await seedAsync();
        await appendAsync(new CabinRetired(), 101);
        await corruptAsync(new CabinTally { Id = 101, Nights = 99 });

        await EventStore.RebuildSingleTagAsync(typeof(CabinTally), new CabinNumber(101), null, Cancellation);

        (await loadAsync<CabinTally>(101)).ShouldBeNull();
    }

    [Fact]
    public async Task a_document_no_single_tag_projection_produces_is_refused()
    {
        SkipUnlessRebuildSupported();

        await Should.ThrowAsync<ArgumentException>(() =>
            EventStore.RebuildSingleTagAsync(typeof(CabinBooked), new CabinNumber(1), null, Cancellation));
    }

    [Fact]
    public async Task a_value_of_the_wrong_type_is_refused_before_anything_is_written()
    {
        SkipUnlessRebuildSupported();
        await seedAsync();
        await corruptAsync(new CabinTally { Id = 101, Nights = 99 });

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            EventStore.RebuildSingleTagAsync(typeof(CabinTally), Guid.NewGuid(), null, Cancellation));

        (await loadAsync<CabinTally>(101)).ShouldNotBeNull().Nights.ShouldBe(99);
    }

    #endregion
}
