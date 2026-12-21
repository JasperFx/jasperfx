using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Snapshot lifecycle events and aggregate

public record ParcelShipped(string Destination);

public record ParcelScanned(string Location);

public record ParcelDelivered;

/// <summary>
/// One aggregate, folded the same way whichever lifecycle persists it.
/// </summary>
public partial class ParcelSnapshot
{
    public Guid Id { get; set; }
    public string Destination { get; set; } = string.Empty;
    public List<string> Scans { get; set; } = new();
    public bool Delivered { get; set; }

    public static ParcelSnapshot Create(ParcelShipped e) => new() { Destination = e.Destination };

    public void Apply(ParcelScanned e) => Scans.Add(e.Location);

    public void Apply(ParcelDelivered e) => Delivered = true;
}

/// <summary>jasperfx#1472: an event no snapshot here handles.</summary>
public record ParcelLabelPrinted(string Printer);

/// <summary>jasperfx#1472: withdraws a parcel, which deletes a <see cref="WithdrawableParcel"/> once it has been scanned enough.</summary>
public record ParcelWithdrawn;

/// <summary>
/// jasperfx#1472: a second aggregate over the same parcel streams, so one save feeds two inline snapshots.
/// </summary>
public partial class ParcelRoute
{
    public Guid Id { get; set; }
    public List<string> Stops { get; set; } = new();

    public static ParcelRoute Create(ParcelShipped e) => new() { Stops = { e.Destination } };

    public void Apply(ParcelScanned e) => Stops.Add(e.Location);
}

/// <summary>jasperfx#1472: an aggregate with a conventional <c>Version</c> member the store stamps.</summary>
public partial class VersionedParcel
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public int Scans { get; set; }

    public static VersionedParcel Create(ParcelShipped e) => new();

    public void Apply(ParcelScanned e) => Scans++;
}

/// <summary>
/// jasperfx#1472: an aggregate whose <c>ShouldDelete</c> depends on its own state, like Marten's
/// <c>SometimesDeletes</c> projection.
/// </summary>
public partial class WithdrawableParcel
{
    public Guid Id { get; set; }
    public int Scans { get; set; }

    public static WithdrawableParcel Create(ParcelShipped e) => new();

    public void Apply(ParcelScanned e) => Scans++;

    public bool ShouldDelete(ParcelWithdrawn e) => Scans >= 3;
}

#endregion

/// <summary>
/// Equivalence across <see cref="SnapshotLifecycle"/> — the same aggregate registered
/// <c>Inline</c> or <c>Async</c>, or folded live, must produce the same state. Only *when* the state
/// becomes visible is allowed to differ.
/// </summary>
/// <remarks>
/// <para>
/// The individual lifecycles are already exercised elsewhere: <c>SelfAggregatingEvolveCompliance</c>
/// and <c>FetchForWritingCompliance</c> use inline snapshots, <c>AsyncDaemonCompliance</c> drives an
/// async one, <c>LiveAggregationCompliance</c> folds without registration. What none of them assert
/// is that the three agree, which is the property users actually rely on when they move a projection
/// from inline to async to keep writes cheap.
/// </para>
/// <para>
/// The timing half is asserted as deliberately as the equivalence half. An inline snapshot is
/// readable the moment its transaction commits; an async one is not readable until the daemon has
/// caught up. That difference is the entire reason to choose between them, so a store that quietly
/// persisted an async projection inline would be wrong in a way no equivalence assertion catches.
/// </para>
/// </remarks>
public abstract class SnapshotLifecycleCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_snapshot_lifecycle";

        config.AddEventType<ParcelShipped>();
        config.AddEventType<ParcelScanned>();
        config.AddEventType<ParcelDelivered>();

        config.Snapshot<ParcelSnapshot>(SnapshotLifecycle.Inline);
    };

    /// <summary>
    /// The same aggregate, same schema, registered async instead.
    /// </summary>
    private static readonly Action<ComplianceStoreConfig> _asyncConfiguration = config =>
    {
        config.SchemaName = "compliance_snapshot_lifecycle";

        config.AddEventType<ParcelShipped>();
        config.AddEventType<ParcelScanned>();
        config.AddEventType<ParcelDelivered>();

        config.Snapshot<ParcelSnapshot>(SnapshotLifecycle.Async);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private static readonly object[] _story =
    [
        new ParcelShipped("Rivendell"),
        new ParcelScanned("Bree"),
        new ParcelScanned("Weathertop"),
        new ParcelDelivered()
    ];

    private async Task<Guid> aParcelAsync(params object[] events)
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream<ParcelSnapshot>(streamId, events.Length == 0 ? _story : events);
        await SaveChangesAsync(session);

        return streamId;
    }

    private static void shouldMatchTheStory(ParcelSnapshot? snapshot, Guid streamId)
    {
        snapshot.ShouldNotBeNull();
        snapshot.Id.ShouldBe(streamId);
        snapshot.Destination.ShouldBe("Rivendell");
        snapshot.Scans.ToArray().ShouldBe(new[] { "Bree", "Weathertop" });
        snapshot.Delivered.ShouldBeTrue();
    }

    [Fact]
    public async Task an_inline_snapshot_matches_the_live_fold()
    {
        var streamId = await aParcelAsync();

        await using var query = OpenSession();

        var persisted = await LoadDocumentAsync<ParcelSnapshot>(query, streamId);
        shouldMatchTheStory(persisted, streamId);

        // Same events, folded on demand rather than read back.
        var live = await EventsFor(query).AggregateStreamAsync<ParcelSnapshot>(streamId, token: Cancellation);
        shouldMatchTheStory(live, streamId);

        persisted!.Scans.ToArray().ShouldBe(live!.Scans.ToArray());
        persisted.Delivered.ShouldBe(live.Delivered);
        persisted.Destination.ShouldBe(live.Destination);
    }

    [Fact]
    public async Task an_inline_snapshot_is_readable_as_soon_as_it_commits()
    {
        var streamId = await aParcelAsync();

        // No daemon, no waiting -- that is what inline means.
        await using var query = OpenSession();
        (await LoadDocumentAsync<ParcelSnapshot>(query, streamId)).ShouldNotBeNull();
    }

    [Fact]
    public async Task an_async_snapshot_matches_the_live_fold_once_the_daemon_catches_up()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");

        await theFixture.ConfigureAsync(_asyncConfiguration);

        var streamId = await aParcelAsync();

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        await using var query = OpenSession();

        var persisted = await LoadDocumentAsync<ParcelSnapshot>(query, streamId);
        shouldMatchTheStory(persisted, streamId);

        var live = await EventsFor(query).AggregateStreamAsync<ParcelSnapshot>(streamId, token: Cancellation);
        shouldMatchTheStory(live, streamId);
    }

    [Fact]
    public async Task an_async_snapshot_is_not_written_by_the_committing_transaction()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");

        await theFixture.ConfigureAsync(_asyncConfiguration);

        var streamId = await aParcelAsync();

        // The whole point of choosing async over inline: the write path does not pay for the
        // projection. No daemon has been started, so nothing should have been persisted yet.
        await using var query = OpenSession();
        (await LoadDocumentAsync<ParcelSnapshot>(query, streamId)).ShouldBeNull();
    }

    [Fact]
    public async Task both_lifecycles_reach_the_same_state_from_the_same_events()
    {
        // Inline first, on the suite's standard configuration.
        var inlineStream = await aParcelAsync();

        ParcelSnapshot inline;
        await using (var query = OpenSession())
        {
            inline = (await LoadDocumentAsync<ParcelSnapshot>(query, inlineStream))!;
        }

        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");

        // Then the identical story through the async lifecycle.
        await theFixture.ConfigureAsync(_asyncConfiguration);

        var asyncStream = await aParcelAsync();

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        await using var asyncQuery = OpenSession();
        var async = (await LoadDocumentAsync<ParcelSnapshot>(asyncQuery, asyncStream))!;

        // Everything except the identity, which is the stream's.
        async.Destination.ShouldBe(inline.Destination);
        async.Scans.ToArray().ShouldBe(inline.Scans.ToArray());
        async.Delivered.ShouldBe(inline.Delivered);
    }

    [Fact]
    public async Task a_snapshot_keeps_up_with_events_appended_after_it_was_created()
    {
        var streamId = await aParcelAsync(new ParcelShipped("Rivendell"), new ParcelScanned("Bree"));

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(streamId, new ParcelScanned("Weathertop"), new ParcelDelivered());
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        shouldMatchTheStory(await LoadDocumentAsync<ParcelSnapshot>(query, streamId), streamId);
    }

    #region Inline snapshot behaviour beyond equivalence (jasperfx#1472)

    private static readonly Action<ComplianceStoreConfig> _extendedConfiguration = config =>
    {
        config.SchemaName = "compliance_snapshot_lifecycle_ext";

        config.AddEventType<ParcelShipped>();
        config.AddEventType<ParcelScanned>();
        config.AddEventType<ParcelDelivered>();
        config.AddEventType<ParcelLabelPrinted>();
        config.AddEventType<ParcelWithdrawn>();

        config.Snapshot<ParcelSnapshot>(SnapshotLifecycle.Inline);
        config.Snapshot<ParcelRoute>(SnapshotLifecycle.Inline);
        config.Snapshot<VersionedParcel>(SnapshotLifecycle.Inline);
        config.Snapshot<WithdrawableParcel>(SnapshotLifecycle.Inline);
    };

    private static readonly Action<ComplianceStoreConfig> _extendedAsyncConfiguration = config =>
    {
        config.SchemaName = "compliance_snapshot_lifecycle_ext_async";

        config.AddEventType<ParcelShipped>();
        config.AddEventType<ParcelScanned>();

        config.Snapshot<VersionedParcel>(SnapshotLifecycle.Async);
    };

    private async Task<Guid> startAsync(params object[] events)
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream(streamId, events);
        await SaveChangesAsync(session);

        return streamId;
    }

    private async Task appendAsync(Guid streamId, params object[] events)
    {
        await using var session = OpenSession();
        EventsFor(session).Append(streamId, events);
        await SaveChangesAsync(session);
    }

    /// <summary>
    /// Marten's <c>inline_aggregation_by_stream_with_multiples.run_multiple_aggregates_sync</c> and
    /// <c>run_multiple_aggregates_async</c>: one save feeds every inline snapshot registered over the stream.
    /// </summary>
    [Fact]
    public async Task one_save_feeds_every_inline_snapshot_over_the_stream()
    {
        await theFixture.ConfigureAsync(_extendedConfiguration);

        var streamId = await startAsync(_story);

        await using var query = OpenSession();
        shouldMatchTheStory(await LoadDocumentAsync<ParcelSnapshot>(query, streamId), streamId);

        var route = await LoadDocumentAsync<ParcelRoute>(query, streamId);
        route.ShouldNotBeNull();
        route.Stops.ToArray().ShouldBe(new[] { "Rivendell", "Bree", "Weathertop" });
    }

    /// <summary>
    /// Marten's <c>Bug_1723_inline_projections_get_cut_off.big_streams</c>: an inline snapshot of a stream started
    /// with hundreds of events in one save folds every one of them.
    /// </summary>
    [Fact]
    public async Task an_inline_snapshot_folds_every_event_of_a_long_stream()
    {
        await theFixture.ConfigureAsync(_extendedConfiguration);

        var first = new List<object> { new ParcelShipped("Rivendell") };
        for (var i = 0; i < 20; i++)
        {
            first.Add(new ParcelScanned("A"));
            first.Add(new ParcelScanned("B"));
            first.Add(new ParcelScanned("C"));
        }

        var second = new List<object> { new ParcelShipped("Mordor") };
        for (var i = 0; i < 100; i++)
        {
            second.Add(new ParcelScanned("D"));
            second.Add(new ParcelLabelPrinted("Laser"));
            second.Add(new ParcelScanned("E"));
        }

        Guid firstId = Guid.NewGuid(), secondId = Guid.NewGuid();
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(firstId, first);
            EventsFor(session).StartStream(secondId, second);
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        (await LoadDocumentAsync<VersionedParcel>(query, firstId))!.Scans.ShouldBe(60);
        (await LoadDocumentAsync<VersionedParcel>(query, secondId))!.Scans.ShouldBe(200);
        (await LoadDocumentAsync<ParcelRoute>(query, secondId))!.Stops.Count.ShouldBe(201);
    }

    /// <summary>
    /// Marten's <c>using_event_filtering_within_inline_aggregations.single_stream_projection_running_inline_only_applies_to_matching_events</c>
    /// ("don't cross the streams"): a stream holding no event an aggregate handles gets no snapshot of it.
    /// </summary>
    [Fact]
    public async Task a_stream_with_no_event_an_aggregate_handles_gets_no_snapshot_of_it()
    {
        await theFixture.ConfigureAsync(_extendedConfiguration);

        var unrelated = await startAsync(new ParcelLabelPrinted("Laser"), new ParcelLabelPrinted("Inkjet"));

        await using var query = OpenSession();
        (await LoadDocumentAsync<ParcelSnapshot>(query, unrelated)).ShouldBeNull();
        (await LoadDocumentAsync<ParcelRoute>(query, unrelated)).ShouldBeNull();
    }

    /// <summary>
    /// Marten's <c>using_event_filtering_within_inline_aggregations.completely_ignore_event_that_does_not_apply_with_conventional_apply</c>:
    /// an event the aggregate does not handle is skipped wherever it sits in the stream, even before the
    /// creating event.
    /// </summary>
    [Fact]
    public async Task an_unhandled_event_anywhere_in_the_stream_is_ignored()
    {
        await theFixture.ConfigureAsync(_extendedConfiguration);

        var last = await startAsync(new ParcelShipped("Rivendell"), new ParcelScanned("Bree"),
            new ParcelLabelPrinted("Laser"));
        var first = await startAsync(new ParcelLabelPrinted("Laser"), new ParcelShipped("Rivendell"),
            new ParcelScanned("Bree"));

        await using var query = OpenSession();
        (await LoadDocumentAsync<ParcelSnapshot>(query, last))!.Scans.ShouldBe(new List<string> { "Bree" });
        (await LoadDocumentAsync<ParcelSnapshot>(query, first))!.Scans.ShouldBe(new List<string> { "Bree" });
    }

    /// <summary>
    /// Marten's <c>setting_version_number_on_aggregate.set_on_live_aggregation</c> and
    /// <c>set_on_inline_single_stream_aggregation</c>: the conventional <c>Version</c> member is the stream version.
    /// </summary>
    [Fact]
    public async Task the_version_member_is_stamped_live_and_inline()
    {
        await theFixture.ConfigureAsync(_extendedConfiguration);

        var streamId = await startAsync(new ParcelShipped("Rivendell"), new ParcelScanned("Bree"),
            new ParcelScanned("Weathertop"));

        await using var query = OpenSession();
        (await LoadDocumentAsync<VersionedParcel>(query, streamId))!.Version.ShouldBe(3);

        var live = await EventsFor(query).AggregateStreamAsync<VersionedParcel>(streamId, token: Cancellation);
        live.ShouldNotBeNull();
        live.Version.ShouldBe(3);
        live.Scans.ShouldBe(2);
    }

    /// <summary>Marten's <c>setting_version_number_on_aggregate.set_on_async_single_stream_aggregation</c>.</summary>
    [Fact]
    public async Task the_version_member_is_stamped_by_the_async_daemon()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");

        await theFixture.ConfigureAsync(_extendedAsyncConfiguration);

        var streamId = await startAsync(new ParcelShipped("Rivendell"), new ParcelScanned("Bree"),
            new ParcelScanned("Weathertop"));

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        await using var query = OpenSession();
        (await LoadDocumentAsync<VersionedParcel>(query, streamId))!.Version.ShouldBe(3);
    }

    /// <summary>
    /// Marten's <c>Bug_6230_quick_append_inline_snapshot_version.inline_snapshot_version_after_a_plain_append</c>:
    /// a plain append to an existing stream, with no expected version and no <c>FetchForWriting</c>, moves the inline
    /// snapshot's <c>Version</c> member with the stream. The append mode is the axis Marten's test varied; the
    /// compliance append-mode fixtures supply it.
    /// </summary>
    [Fact]
    public async Task a_plain_append_moves_the_inline_snapshot_version_with_the_stream()
    {
        await theFixture.ConfigureAsync(_extendedConfiguration);

        var streamId = await startAsync(new ParcelShipped("Rivendell"));

        await using (var query = OpenSession())
        {
            (await LoadDocumentAsync<VersionedParcel>(query, streamId))!.Version.ShouldBe(1);
        }

        await appendAsync(streamId, new ParcelScanned("Bree"));

        await using (var query = OpenSession())
        {
            var doc = await LoadDocumentAsync<VersionedParcel>(query, streamId);
            var state = await EventsFor(query).FetchStreamStateAsync(streamId, Cancellation);

            state!.Version.ShouldBe(2);
            doc!.Scans.ShouldBe(1);
            doc.Version.ShouldBe(2);
            (await EventsFor(query).FetchLatest<VersionedParcel>(streamId, Cancellation))!.Version.ShouldBe(2);
        }

        await appendAsync(streamId, new ParcelScanned("Weathertop"), new ParcelScanned("Moria"));

        await using (var query = OpenSession())
        {
            var doc = await LoadDocumentAsync<VersionedParcel>(query, streamId);
            doc!.Scans.ShouldBe(3);
            doc.Version.ShouldBe(4);
        }
    }

    /// <summary>
    /// Marten's <c>when_doing_inline_per_stream_aggregations_with_Guid_stream_identity.maybe_delete_negative</c>:
    /// a <c>ShouldDelete</c> that answers false keeps the snapshot.
    /// </summary>
    [Fact]
    public async Task a_should_delete_that_answers_false_keeps_the_inline_snapshot()
    {
        await theFixture.ConfigureAsync(_extendedConfiguration);

        var streamId = await startAsync(new ParcelShipped("Rivendell"), new ParcelScanned("Bree"),
            new ParcelWithdrawn());

        await using var query = OpenSession();
        (await LoadDocumentAsync<WithdrawableParcel>(query, streamId)).ShouldNotBeNull();
    }

    /// <summary>
    /// Marten's <c>when_doing_inline_per_stream_aggregations_with_Guid_stream_identity.maybe_delete_positive</c>:
    /// a <c>ShouldDelete</c> that answers true from the aggregate's state removes the snapshot, in the same save
    /// that created it and on a later append.
    /// </summary>
    [Fact]
    public async Task a_should_delete_that_answers_true_removes_the_inline_snapshot()
    {
        await theFixture.ConfigureAsync(_extendedConfiguration);

        var sameSave = await startAsync(new ParcelShipped("Rivendell"), new ParcelScanned("A"),
            new ParcelScanned("B"), new ParcelScanned("C"), new ParcelWithdrawn());

        var laterSave = await startAsync(new ParcelShipped("Rivendell"), new ParcelScanned("A"),
            new ParcelScanned("B"), new ParcelScanned("C"));

        await using (var query = OpenSession())
        {
            (await LoadDocumentAsync<WithdrawableParcel>(query, sameSave)).ShouldBeNull();
            (await LoadDocumentAsync<WithdrawableParcel>(query, laterSave)).ShouldNotBeNull();
        }

        await appendAsync(laterSave, new ParcelWithdrawn());

        await using (var query = OpenSession())
        {
            (await LoadDocumentAsync<WithdrawableParcel>(query, laterSave)).ShouldBeNull();
        }
    }

    #endregion
}
