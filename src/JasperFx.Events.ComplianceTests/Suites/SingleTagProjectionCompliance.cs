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

    // jasperfx#1527: the projection Async, so a shard and its committed position are in the picture
    private static readonly Action<ComplianceStoreConfig> _async = config =>
    {
        config.SchemaName = "compliance_single_tag_projections_async";
        addEvents(config);
        config.AddSingleTagProjection<CabinTally, CabinNumber, int>(ProjectionLifecycle.Async);
    };

    /// <summary>jasperfx#1527: the name of the composite in the composite facts.</summary>
    public const string CompositeName = "ComplianceCabins";

    private static readonly Action<ComplianceStoreConfig> _compositeOfTheAttributeForm = config =>
    {
        config.SchemaName = "compliance_single_tag_composite_attribute";
        addEvents(config);
        config.AddCompositeProjection(CompositeName, composite => composite.Snapshot<CabinHousekeeping>(1));
    };

    private static readonly Action<ComplianceStoreConfig> _compositeOfTheProjectionClass = config =>
    {
        config.SchemaName = "compliance_single_tag_composite_class";
        addEvents(config);
        config.AddCompositeProjection(CompositeName,
            composite => composite.AddSingleTagProjection<CabinTally, CabinNumber, int>(1));
    };

    private static readonly Action<ComplianceStoreConfig> _compositeOfBoth = config =>
    {
        config.SchemaName = "compliance_single_tag_composite_both";
        addEvents(config);

        #region sample_compliance_single_tag_members_of_a_composite

        // A composite loads the events once for every member, so it reads the stored tags back for these two
        config.AddCompositeProjection(CompositeName, composite =>
        {
            composite.AddSingleTagProjection<CabinTally, CabinNumber, int>(1);
            composite.Snapshot<CabinHousekeeping>(1);
        });

        #endregion
    };

    private static readonly TimeSpan _daemonTimeout = TimeSpan.FromSeconds(60);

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

    private void SkipUnlessCompositeMembersSupported()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsSingleTagProjectionsInComposites,
            "This event store's composites do not take single-tag members (jasperfx#1527).");
    }

    private void SkipUnlessAsyncRebuildSupported()
    {
        SkipUnlessRebuildSupported();
        Assert.SkipUnless(theFixture.SupportsSingleTagRebuildOfAsyncProjections,
            "This event store does not rebuild one tag value of an async projection (jasperfx#1527).");
    }

    private async Task reconfigureAsync(Action<ComplianceStoreConfig> configuration)
    {
        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
    }

    // Started, caught up and stopped, as an application that ran its daemon a while and then shut it down
    private async Task catchUpAsync()
    {
        var daemon = await StartDaemonAsync();
        await WaitForTheDaemonToCatchUpAsync(daemon, _daemonTimeout);
        await StopDaemonAsync();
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

    #region Single-tag members of a composite (jasperfx#1527)

    /// <summary>
    /// Marten's, Polecat's and Fisher's <c>an_aggregate_by_tag_document_in_a_composite</c>. The composite never asks
    /// for the stored tags itself, so a store that does not read them back for a tag-grouped member slices events with
    /// no tags and builds nothing.
    /// </summary>
    [Fact]
    public async Task an_aggregate_by_tag_document_is_a_member_of_a_composite()
    {
        SkipUnlessCompositeMembersSupported();
        await reconfigureAsync(_compositeOfTheAttributeForm);
        await seedAsync();

        await catchUpAsync();

        (await loadAsync<CabinHousekeeping>(101)).ShouldNotBeNull().Cleanings.ShouldBe(2);
        (await loadAsync<CabinHousekeeping>(102)).ShouldNotBeNull().Cleanings.ShouldBe(1);
    }

    /// <summary>
    /// Polecat's and Fisher's <c>an_identity_from_tag_member_of_a_composite</c>: a single-tag projection keyed by the
    /// value the tag wraps, which groups by <c>IdentityFromTag</c>, as the composite's only member.
    /// </summary>
    [Fact]
    public async Task a_single_tag_projection_is_a_member_of_a_composite()
    {
        SkipUnlessCompositeMembersSupported();
        await reconfigureAsync(_compositeOfTheProjectionClass);
        await seedAsync();

        await catchUpAsync();

        var first = (await loadAsync<CabinTally>(101)).ShouldNotBeNull();
        first.Nights.ShouldBe(3);
        first.Cleanings.ShouldBe(2);

        var second = (await loadAsync<CabinTally>(102)).ShouldNotBeNull();
        second.Nights.ShouldBe(2);
        second.Cleanings.ShouldBe(1);
    }

    /// <summary>
    /// Marten's, Polecat's and Fisher's <c>a_single_tag_projection_and_an_aggregate_by_tag_document_in_one_composite</c>.
    /// </summary>
    [Fact]
    public async Task a_single_tag_projection_and_an_aggregate_by_tag_document_share_a_composite()
    {
        SkipUnlessCompositeMembersSupported();
        await reconfigureAsync(_compositeOfBoth);
        await seedAsync();

        await catchUpAsync();

        var tally = (await loadAsync<CabinTally>(101)).ShouldNotBeNull();
        tally.Nights.ShouldBe(3);
        tally.Cleanings.ShouldBe(2);

        (await loadAsync<CabinHousekeeping>(101)).ShouldNotBeNull().Cleanings.ShouldBe(2);
        (await loadAsync<CabinHousekeeping>(102)).ShouldNotBeNull().Cleanings.ShouldBe(1);
    }

    #endregion

    #region Identity-less documents where every document needs an identity (jasperfx#1527)

    /// <summary>
    /// Marten's, Polecat's and Fisher's <c>an_aggregate_by_tag_document_without_an_identity_member_is_refused</c>: a store
    /// whose documents need an identity member refuses the identity-less form when the store is built, rather than
    /// building a projection that can never store what it folds. All three say "no identity member".
    /// </summary>
    [Fact]
    public async Task an_aggregate_by_tag_document_with_no_identity_member_is_refused_where_documents_need_one()
    {
        SkipUnlessSupported();
        Assert.SkipWhen(theFixture.SupportsIdentityLessTagDocuments,
            "This event store keys an identity-less [AggregateByTag] document by its tag.");

        // The store build, or at the latest the first write, refuses it
        var refused = await Should.ThrowAsync<Exception>(async () =>
        {
            await reconfigureAsync(_identityLess);
            await seedAsync();
        });

        refused.ToString().ShouldContain("identity member");
    }

    #endregion

    #region Rebuilding one tag value of an async projection (jasperfx#1527)

    /// <summary>
    /// Marten's, Polecat's and Fisher's
    /// <c>rebuilding_an_async_projection_with_no_daemon_folds_up_to_the_committed_position</c>: with the daemon stopped,
    /// the rebuild folds only up to the shard's committed position, so the daemon applies the event appended after it
    /// exactly once when it next runs.
    /// </summary>
    [Fact]
    public async Task rebuilding_one_tag_value_of_an_async_projection_with_no_daemon_folds_up_to_the_committed_position()
    {
        SkipUnlessAsyncRebuildSupported();
        await reconfigureAsync(_async);
        await seedAsync();
        await catchUpAsync();
        await theFixture.AgeStoppedShardsAsync(Cancellation);

        // After the shard's committed position: the daemon applies this when it next runs
        await appendAsync(new CabinBooked(10), 101);
        await corruptAsync(new CabinTally { Id = 101, Nights = 99, Cleanings = 99 });

        await EventStore.RebuildSingleTagAsync(typeof(CabinTally), new CabinNumber(101), null, Cancellation);

        var rebuilt = (await loadAsync<CabinTally>(101)).ShouldNotBeNull();
        rebuilt.Nights.ShouldBe(3);
        rebuilt.Cleanings.ShouldBe(2);

        // And the daemon picks up from there without applying anything twice
        await catchUpAsync();

        var caughtUp = (await loadAsync<CabinTally>(101)).ShouldNotBeNull();
        caughtUp.Nights.ShouldBe(13);
        caughtUp.Cleanings.ShouldBe(2);
    }

    /// <summary>
    /// Marten's, Polecat's and Fisher's <c>rebuilding_an_async_projection_goes_through_the_running_daemon</c>: the shard
    /// runs in this process, so the rebuild is not refused as live elsewhere, and the document comes back right.
    /// </summary>
    [Fact]
    public async Task rebuilding_one_tag_value_of_an_async_projection_goes_through_the_running_daemon()
    {
        SkipUnlessAsyncRebuildSupported();
        await reconfigureAsync(_async);
        await seedAsync();

        // Not catchUpAsync, which stops the daemon: the rebuild has to find the shard running here
        var daemon = await StartDaemonAsync();
        await WaitForTheDaemonToCatchUpAsync(daemon, _daemonTimeout);

        await corruptAsync(new CabinTally { Id = 101, Nights = 99, Cleanings = 99 });
        await corruptAsync(new CabinTally { Id = 102, Nights = 99, Cleanings = 99 });

        await EventStore.RebuildSingleTagAsync(typeof(CabinTally), new CabinNumber(101), null, Cancellation);

        var rebuilt = (await loadAsync<CabinTally>(101)).ShouldNotBeNull();
        rebuilt.Nights.ShouldBe(3);
        rebuilt.Cleanings.ShouldBe(2);

        // Only that tag value's document
        (await loadAsync<CabinTally>(102)).ShouldNotBeNull().Nights.ShouldBe(99);

        await StopDaemonAsync();
    }

    #endregion
}
