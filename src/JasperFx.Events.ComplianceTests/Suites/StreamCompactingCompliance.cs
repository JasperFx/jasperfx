using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using JasperFx.Events.Protected;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Stream compacting events and aggregate

public record MeterInstalled(string Location);

public record MeterRead(int Reading);

public record MeterServiced;

/// <summary>
/// Folds into a running total, so a compacted stream and an uncompacted one are distinguishable
/// only by what is stored, never by what the aggregate says.
/// </summary>
public partial class ComplianceMeter
{
    public Guid Id { get; set; }
    public string Location { get; set; } = string.Empty;
    public int Total { get; set; }
    public int ReadCount { get; set; }
    public int ServiceCount { get; set; }

    public static ComplianceMeter Create(MeterInstalled e) => new() { Location = e.Location };

    public void Apply(MeterRead e)
    {
        Total += e.Reading;
        ReadCount++;
    }

    public void Apply(MeterServiced _) => ServiceCount++;
}

/// <summary>
/// The same aggregate keyed by a string, for the string-identified half. A separate type rather
/// than a reused one because stream identity is a store-level setting and the identity type of the
/// aggregate document has to agree with it — registering a Guid-keyed document in an
/// <c>AsString</c> store is a configuration error on both products, not a runtime surprise.
/// </summary>
public partial class ComplianceStringMeter
{
    public string Id { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public int Total { get; set; }
    public int ReadCount { get; set; }
    public int ServiceCount { get; set; }

    public static ComplianceStringMeter Create(MeterInstalled e) => new() { Location = e.Location };

    public void Apply(MeterRead e)
    {
        Total += e.Reading;
        ReadCount++;
    }

    public void Apply(MeterServiced _) => ServiceCount++;
}

/// <summary>jasperfx#1472: retires a <see cref="ComplianceClosableMeter"/>, which deletes it.</summary>
public record MeterRetired;

/// <summary>
/// jasperfx#1472: a meter that deletes itself when retired, so a stream ending in <see cref="MeterRetired"/>
/// folds to nothing. Marten's and Polecat's <c>stream_compacting_safety</c> aggregate.
/// </summary>
public partial class ComplianceClosableMeter
{
    public Guid Id { get; set; }
    public int Total { get; set; }

    public static ComplianceClosableMeter Create(MeterInstalled e) => new();

    public void Apply(MeterRead e) => Total += e.Reading;

    public bool ShouldDelete(MeterRetired _) => true;
}

/// <summary>
/// <see cref="ComplianceClosableMeter" /> on a string-keyed store (jasperfx#1562): the same fold, keyed by the stream's
/// key.
/// </summary>
public partial class ComplianceStringClosableMeter
{
    public string Id { get; set; } = string.Empty;
    public int Total { get; set; }

    public static ComplianceStringClosableMeter Create(MeterInstalled e) => new();

    public void Apply(MeterRead e) => Total += e.Reading;

    public bool ShouldDelete(MeterRetired _) => true;
}

/// <summary>
/// The same fold again, under a type this suite deliberately never registers as a snapshot — the
/// aggregate for the jasperfx#800 inference fact. Identical members to <see cref="ComplianceMeter"/>
/// so a failure is about the registration and nothing else.
/// </summary>
public partial class ComplianceUnregisteredMeter
{
    public Guid Id { get; set; }
    public string Location { get; set; } = string.Empty;
    public int Total { get; set; }
    public int ReadCount { get; set; }
    public int ServiceCount { get; set; }

    public static ComplianceUnregisteredMeter Create(MeterInstalled e) => new() { Location = e.Location };

    public void Apply(MeterRead e)
    {
        Total += e.Reading;
        ReadCount++;
    }

    public void Apply(MeterServiced _) => ServiceCount++;
}

/// <summary>jasperfx#1528: counted towards a tally that many streams feed, so a multi-stream projection reads it.</summary>
public record ShardCounted(string Tally, int Amount);

/// <summary>jasperfx#1528: the aggregate compacted in the async shard facts.</summary>
public partial class ComplianceShardCounter
{
    public Guid Id { get; set; }
    public int Total { get; set; }

    public static ComplianceShardCounter Create(ShardCounted e) => new() { Total = e.Amount };

    public void Apply(ShardCounted e) => Total += e.Amount;
}

/// <summary>
/// jasperfx#1528: another aggregate of the same streams. Its async projection is not exempt from the compaction guard
/// the way <see cref="ComplianceShardCounter" />'s own is, because it never reads the <c>Compacted&lt;T&gt;</c> snapshot.
/// </summary>
public partial class ComplianceShardCounterView
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public static ComplianceShardCounterView Create(ShardCounted e) => new() { Count = 1 };

    public void Apply(ShardCounted e) => Count++;
}

/// <summary>
/// jasperfx#1528: an async multi-stream projection of <see cref="ShardCounted" />, onto the multi-stream suite's
/// <see cref="ComplianceDepartment" /> document, keyed by <see cref="ShardCounted.Tally" />. Named explicitly, because
/// the compaction refusal names the shards that are behind.
/// </summary>
public partial class ComplianceShardTallyProjection: ComplianceMultiStreamProjectionBase
{
    public const string ProjectionName = "ComplianceShardTally";

    public ComplianceShardTallyProjection()
    {
        Name = ProjectionName;
        Identity<ShardCounted>(x => x.Tally);
    }

    public void Apply(ShardCounted e, ComplianceDepartment doc)
    {
        doc.HeadCount += e.Amount;
        doc.AuditCount++;
    }
}

#endregion

/// <summary>
/// <c>CompactStreamAsync&lt;T&gt;</c> — replacing a stream's earlier events with a single
/// <c>Compacted&lt;T&gt;</c> snapshot event, without changing what the stream aggregates to.
/// </summary>
/// <remarks>
/// <para>
/// The whole point of compacting is that it is supposed to be invisible from the read side: the
/// events go away, the answer does not change. So every test here pairs a storage assertion (how
/// many events survive, and what the survivor is) with a behavioural one (what the stream still
/// aggregates to). A store that drops the folded state, or folds it and then loses the events it
/// should have kept, fails the second half while passing the first.
/// </para>
/// <para>
/// The declaration was lifted onto <see cref="IEventStoreOperations"/> in jasperfx#635 as
/// default-implemented members that throw, so this suite reaches it through the shared operations
/// surface and needs no seam addition at all. A store without compacting would surface as a
/// <see cref="NotSupportedException"/> from the DIM rather than a compile error, which is the point
/// of that shape — see marten#5153.
/// </para>
/// <para>
/// <strong>Version preservation is the assertion most likely to catch drift.</strong> Compacting is
/// destructive to rows but must NOT rewind the stream: the stream version after compacting a
/// nine-event stream is still nine, and the surviving <c>Compacted&lt;T&gt;</c> event carries that
/// version rather than version one. Only one product's own tests pinned this before the suite
/// existed; the other asserted merely that appending afterwards still worked, which passes
/// vacuously if the version rewound and then climbed again.
/// </para>
/// <para>
/// <strong>An aggregation projection registered for T is not a precondition</strong> (jasperfx#800).
/// The typed overload names T outright, and that is the declaration of intent; requiring a
/// registration on top of it would mean a compaction policy could only ever target an aggregate the
/// application already snapshots — a constraint invisible until runtime, and a portability gap
/// between the stores rather than a safety property.
/// </para>
/// <para>
/// Out of scope on purpose: the <c>Timestamp</c> cut-off on the request. Deriving a cut-off that
/// discriminates requires two commits with server-side timestamps far enough apart to order
/// reliably on a CI host that is not the database host, and the version cut-off already covers the
/// partial-compaction path deterministically.
/// </para>
/// </remarks>
public abstract class StreamCompactingCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_compacting";
        config.Snapshot<ComplianceMeter>(SnapshotLifecycle.Inline);
    };

    /// <summary>
    /// Stream identity is a store-level setting, so the string-keyed half needs its own store.
    /// </summary>
    private static readonly Action<ComplianceStoreConfig> _stringConfiguration = config =>
    {
        config.SchemaName = "compliance_compacting_string";
        config.StreamIdentity = StreamIdentity.AsString;
        config.Snapshot<ComplianceStringMeter>(SnapshotLifecycle.Inline);
    };

    /// <summary>
    /// The async half needs its own store: the projection has to be <see cref="SnapshotLifecycle.Async"/>
    /// so a shard, and therefore the shard's event filter, is in the picture at all — jasperfx#796.
    /// </summary>
    private static readonly Action<ComplianceStoreConfig> _asyncConfiguration = config =>
    {
        config.SchemaName = "compliance_compacting_async";
        config.Snapshot<ComplianceMeter>(SnapshotLifecycle.Async);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    /// <summary>
    /// Nine events: one install, six reads totalling 210, two services. Deliberately more than a
    /// handful so a version cut-off can land in the middle with events on both sides.
    /// </summary>
    private static object[] theNineEvents() =>
    [
        new MeterInstalled("Substation A"),
        new MeterRead(10),
        new MeterRead(20),
        new MeterServiced(),
        new MeterRead(30),
        new MeterRead(40),
        new MeterServiced(),
        new MeterRead(50),
        new MeterRead(60)
    ];

    private async Task<Guid> aMeterAsync()
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream<ComplianceMeter>(streamId, theNineEvents());
        await SaveChangesAsync(session);

        return streamId;
    }

    [Fact]
    public async Task compacting_at_the_latest_leaves_a_single_compacted_event()
    {
        var streamId = await aMeterAsync();

        await using (var session = OpenSession())
        {
            await EventsFor(session).CompactStreamAsync<ComplianceMeter>(streamId);
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        var events = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);

        events.Count.ShouldBe(1);
        events.Single().Data.ShouldBeOfType<Compacted<ComplianceMeter>>();
    }

    [Fact]
    public async Task the_compacted_event_carries_the_folded_snapshot()
    {
        var streamId = await aMeterAsync();

        await using (var session = OpenSession())
        {
            await EventsFor(session).CompactStreamAsync<ComplianceMeter>(streamId);
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        var events = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);

        var compacted = events.Single().Data.ShouldBeOfType<Compacted<ComplianceMeter>>();

        compacted.Snapshot.ShouldNotBeNull();
        compacted.Snapshot.Location.ShouldBe("Substation A");
        compacted.Snapshot.Total.ShouldBe(210);
        compacted.Snapshot.ReadCount.ShouldBe(6);
        compacted.Snapshot.ServiceCount.ShouldBe(2);
    }

    /// <summary>
    /// Compacting is destructive to rows but must not rewind the stream.
    /// </summary>
    [Fact]
    public async Task compacting_preserves_the_stream_version()
    {
        var streamId = await aMeterAsync();

        await using (var session = OpenSession())
        {
            await EventsFor(session).CompactStreamAsync<ComplianceMeter>(streamId);
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();

        var state = await EventsFor(query).FetchStreamStateAsync(streamId, Cancellation);
        state.ShouldNotBeNull();
        state.Version.ShouldBe(9);

        // ... and the survivor is stamped with that version, not with version 1.
        var events = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);
        events.Single().Version.ShouldBe(9);
    }

    [Fact]
    public async Task aggregating_a_compacted_stream_reproduces_the_pre_compaction_state()
    {
        var streamId = await aMeterAsync();

        await using (var session = OpenSession())
        {
            await EventsFor(session).CompactStreamAsync<ComplianceMeter>(streamId);
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        var meter = await EventsFor(query).AggregateStreamAsync<ComplianceMeter>(streamId, token: Cancellation);

        meter.ShouldNotBeNull();
        meter.Location.ShouldBe("Substation A");
        meter.Total.ShouldBe(210);
        meter.ReadCount.ShouldBe(6);
        meter.ServiceCount.ShouldBe(2);
    }

    [Fact]
    public async Task compacting_at_a_version_keeps_the_events_after_it()
    {
        var streamId = await aMeterAsync();

        await using (var session = OpenSession())
        {
            await EventsFor(session)
                .CompactStreamAsync<ComplianceMeter>(streamId, x => x.Version = 5);
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        var events = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);

        // The five compacted events collapse into one, and versions 6-9 survive untouched.
        events.Count.ShouldBe(5);

        var compacted = events[0].Data.ShouldBeOfType<Compacted<ComplianceMeter>>();
        events[0].Version.ShouldBe(5);

        // Only the first five events are folded into the snapshot: one install, three reads
        // totalling 60, one service.
        compacted.Snapshot.Total.ShouldBe(60);
        compacted.Snapshot.ReadCount.ShouldBe(3);
        compacted.Snapshot.ServiceCount.ShouldBe(1);

        events.Skip(1).Select(x => x.Version).ShouldBe(new long[] { 6, 7, 8, 9 });
    }

    [Fact]
    public async Task compacting_at_a_version_still_aggregates_to_the_whole_stream()
    {
        var streamId = await aMeterAsync();

        await using (var session = OpenSession())
        {
            await EventsFor(session)
                .CompactStreamAsync<ComplianceMeter>(streamId, x => x.Version = 5);
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        var meter = await EventsFor(query).AggregateStreamAsync<ComplianceMeter>(streamId, token: Cancellation);

        meter.ShouldNotBeNull();
        meter.Total.ShouldBe(210);
        meter.ReadCount.ShouldBe(6);
        meter.ServiceCount.ShouldBe(2);
    }

    [Fact]
    public async Task appending_after_compacting_continues_the_stream()
    {
        var streamId = await aMeterAsync();

        await using (var session = OpenSession())
        {
            await EventsFor(session).CompactStreamAsync<ComplianceMeter>(streamId);
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(streamId, new MeterRead(90));
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();

        var events = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);
        events.Count.ShouldBe(2);
        events.Last().Version.ShouldBe(10);

        var meter = await EventsFor(query).AggregateStreamAsync<ComplianceMeter>(streamId, token: Cancellation);
        meter.ShouldNotBeNull();
        meter.Total.ShouldBe(300);
        meter.ReadCount.ShouldBe(7);
    }

    [Fact]
    public async Task compacting_twice_is_idempotent()
    {
        var streamId = await aMeterAsync();

        for (var i = 0; i < 2; i++)
        {
            await using var session = OpenSession();
            await EventsFor(session).CompactStreamAsync<ComplianceMeter>(streamId);
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();

        var events = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);
        events.Count.ShouldBe(1);

        // The second pass must not re-fold the snapshot into a snapshot-of-a-snapshot, and must not
        // double-count what the first pass already folded.
        var compacted = events.Single().Data.ShouldBeOfType<Compacted<ComplianceMeter>>();
        compacted.Snapshot.Total.ShouldBe(210);
        compacted.Snapshot.ReadCount.ShouldBe(6);

        var meter = await EventsFor(query).AggregateStreamAsync<ComplianceMeter>(streamId, token: Cancellation);
        meter.ShouldNotBeNull();
        meter.Total.ShouldBe(210);
    }

    [Fact]
    public async Task compacting_a_stream_that_does_not_exist_is_a_no_op()
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        await EventsFor(session).CompactStreamAsync<ComplianceMeter>(streamId);
        await SaveChangesAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        events.Count.ShouldBe(0);
    }

    [Fact]
    public async Task the_archiver_sees_the_events_that_are_about_to_be_replaced()
    {
        var streamId = await aMeterAsync();
        var archiver = new RecordingArchiver();

        await using (var session = OpenSession())
        {
            await EventsFor(session).CompactStreamAsync<ComplianceMeter>(streamId, x =>
            {
                x.Version = 5;
                x.Archiver = archiver;
            });
            await SaveChangesAsync(session);
        }

        // Called once, before the destructive step, with exactly the events being replaced.
        archiver.Calls.ShouldBe(1);
        archiver.Events.Count.ShouldBe(5);
        archiver.Events.Select(x => x.Version).ShouldBe(new long[] { 1, 2, 3, 4, 5 });
    }

    [Fact]
    public async Task a_string_identified_stream_compacts_the_same_way()
    {
        await theFixture.ConfigureAsync(_stringConfiguration);

        var streamKey = $"meter/{Guid.NewGuid():N}";

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceStringMeter>(streamKey, theNineEvents());
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            await EventsFor(session).CompactStreamAsync<ComplianceStringMeter>(streamKey);
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();

        var events = await EventsFor(query).FetchStreamAsync(streamKey, token: Cancellation);
        events.Count.ShouldBe(1);
        events.Single().Version.ShouldBe(9);

        var compacted = events.Single().Data.ShouldBeOfType<Compacted<ComplianceStringMeter>>();
        compacted.Snapshot.Total.ShouldBe(210);

        var meter = await EventsFor(query)
            .AggregateStreamAsync<ComplianceStringMeter>(streamKey, token: Cancellation);
        meter.ShouldNotBeNull();
        meter.Total.ShouldBe(210);
    }

    /// <summary>
    /// An async shard whose projection declares an event list must still see <c>Compacted&lt;T&gt;</c>,
    /// or it folds a stream that has been compacted from nothing — jasperfx#796.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the edge that three implementations got wrong independently, and the reason it needs a
    /// fact rather than a per-store test: every store composes its async loader's allow list from the
    /// projection's <c>IncludedEventTypes</c>, and <c>Compacted&lt;T&gt;</c> was not in it. Marten
    /// patched around the gap locally; Polecat (polecat#557) and Fisher (fisher#203) did not.
    /// </para>
    /// <para>
    /// The marker is not an extra event beside the history — <c>CompactStreamAsync</c> <em>deletes</em>
    /// the events it folds, so the marker is the only thing left of them. A shard that filters it out
    /// catches up over a compacted stream from a null snapshot, folds only what was appended after the
    /// compaction, and persists that. Nothing throws and nothing is logged, which is why the assertion
    /// here is on the projected totals rather than on an exception.
    /// </para>
    /// <para>
    /// The trailing <c>MeterRead(90)</c> matters: without it the filtered shard sees an empty slice and
    /// writes no document at all, which a "document is missing" assertion would catch for the wrong
    /// reason. With it, the broken shard produces a <em>plausible</em> document built from the one event
    /// it was handed, and only the totals tell the two apart.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task an_async_shard_folds_a_compacted_stream_from_the_marker()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");

        await theFixture.ConfigureAsync(_asyncConfiguration);

        var streamId = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceMeter>(streamId, theNineEvents());
            await SaveChangesAsync(session);
        }

        // Compact BEFORE the daemon ever runs, so the shard's only route to the first nine events is
        // the marker itself.
        await using (var session = OpenSession())
        {
            await EventsFor(session).CompactStreamAsync<ComplianceMeter>(streamId);
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(streamId, new MeterRead(90));
            await SaveChangesAsync(session);
        }

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(TimeSpan.FromSeconds(60));

        await using var query = OpenSession();
        var meter = await LoadDocumentAsync<ComplianceMeter>(query, streamId);

        meter.ShouldNotBeNull();

        // Location comes only from MeterInstalled, which the compaction deleted -- it survives solely
        // in the marker's snapshot.
        meter.Location.ShouldBe("Substation A");
        meter.Total.ShouldBe(300);
        meter.ReadCount.ShouldBe(7);
        meter.ServiceCount.ShouldBe(2);
    }

    /// <summary>
    /// <c>CompactStreamAsync&lt;T&gt;</c> folds <typeparamref name="T"/> from its own
    /// <c>Create</c>/<c>Apply</c> conventions, with no aggregation projection registered for it.
    /// See jasperfx#800.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The stores disagreed here and the suite pinned neither, so the same policy declaration worked
    /// on one store and was refused on another — a <em>portability</em> gap, not a performance one,
    /// and invisible until runtime. This fact settles it in favour of inference.
    /// </para>
    /// <para>
    /// Requiring the registration is defensible as explicitness, but its real consequence is a
    /// constraint nobody would infer from the API: a compaction policy could only ever target an
    /// aggregate the application already snapshots. The typed overload names <typeparamref name="T"/>
    /// outright, which is the same declaration of intent a registration would be, and every store
    /// already owns machinery that builds an aggregator for a type on demand.
    /// </para>
    /// <para>
    /// Deliberately the whole round trip rather than "the call did not throw": the fold has to be
    /// real. A store could satisfy a call-succeeds assertion by writing an empty snapshot and
    /// destroying the stream's history doing it, which is the worst outcome available here.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task compacting_infers_the_fold_for_an_unregistered_aggregate()
    {
        var streamId = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceUnregisteredMeter>(streamId, theNineEvents());
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            await EventsFor(session).CompactStreamAsync<ComplianceUnregisteredMeter>(streamId);
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        var events = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);

        events.Count.ShouldBe(1);
        var compacted = events.Single().Data.ShouldBeOfType<Compacted<ComplianceUnregisteredMeter>>();

        // A real fold, not a placeholder: Location comes only from MeterInstalled and the total is
        // the sum of all six reads.
        compacted.Snapshot.ShouldNotBeNull();
        compacted.Snapshot.Location.ShouldBe("Substation A");
        compacted.Snapshot.Total.ShouldBe(210);
        compacted.Snapshot.ReadCount.ShouldBe(6);
        compacted.Snapshot.ServiceCount.ShouldBe(2);

        // And compacting an unregistered aggregate is held to the same version contract as a
        // registered one — destructive to rows, never rewinding the stream.
        var state = await EventsFor(query).FetchStreamStateAsync(streamId, Cancellation);
        state.ShouldNotBeNull();
        state.Version.ShouldBe(9);
        events.Single().Version.ShouldBe(9);

        // The read side is unchanged by any of it, which is the whole point of compacting.
        var meter = await EventsFor(query)
            .AggregateStreamAsync<ComplianceUnregisteredMeter>(streamId, token: Cancellation);

        meter.ShouldNotBeNull();
        meter.Location.ShouldBe("Substation A");
        meter.Total.ShouldBe(210);
        meter.ReadCount.ShouldBe(6);
        meter.ServiceCount.ShouldBe(2);
    }

    /// <summary>
    /// Nested so it can close <see cref="IEventsArchiver{TOperations}"/> over the suite's own
    /// <typeparamref name="TOperations"/> — the request carries the non-generic marker and each
    /// product downcasts to the closed generic at execution time.
    /// </summary>
    #region Compaction safety and rebuilds over a compacted stream (jasperfx#1472)

    private static readonly Action<ComplianceStoreConfig> _closableConfiguration = config =>
    {
        config.SchemaName = "compliance_compacting_closable";
        config.AddEventType<MeterInstalled>();
        config.AddEventType<MeterRead>();
        config.AddEventType<MeterRetired>();
    };

    // jasperfx#1562: stream identity is a store-level setting, so the string-keyed fold-to-nothing fact needs its own store
    private static readonly Action<ComplianceStoreConfig> _stringClosableConfiguration = config =>
    {
        config.SchemaName = "compliance_compacting_closable_string";
        config.StreamIdentity = StreamIdentity.AsString;
        config.AddEventType<MeterInstalled>();
        config.AddEventType<MeterRead>();
        config.AddEventType<MeterRetired>();
    };

    private static readonly Action<ComplianceStoreConfig> _asyncRebuildConfiguration = config =>
    {
        config.SchemaName = "compliance_compacting_async_rebuild";
        config.Snapshot<ComplianceMeter>(SnapshotLifecycle.Async);
    };

    // Opened, two reads, closed: folds to nothing, because the aggregate deletes itself on MeterRetired.
    private static object[] theRetiredStream() =>
        [new MeterInstalled("Substation B"), new MeterRead(1), new MeterRead(2), new MeterRetired()];

    private async Task<Guid> aRetiredMeterAsync()
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream<ComplianceClosableMeter>(streamId, theRetiredStream());
        await SaveChangesAsync(session);

        return streamId;
    }

    /// <summary>
    /// Marten's <c>stream_compacting_safety.a_guid_stream_folding_to_null_keeps_every_event</c>; Polecat's
    /// <c>stream_compacting_safety_tests</c> of the same name: compacting a stream whose aggregate folds to
    /// nothing would leave no snapshot to stand in for the history, so nothing is compacted.
    /// </summary>
    [Fact]
    public async Task a_stream_folding_to_nothing_keeps_every_event()
    {
        await theFixture.ConfigureAsync(_closableConfiguration);
        var streamId = await aRetiredMeterAsync();

        await using var session = OpenSession();
        await EventsFor(session).CompactStreamAsync<ComplianceClosableMeter>(streamId);
        await SaveChangesAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        events.Select(x => x.Data.GetType()).ShouldBe(new[]
        {
            typeof(MeterInstalled), typeof(MeterRead), typeof(MeterRead), typeof(MeterRetired)
        });

        var state = await EventsFor(session).FetchStreamStateAsync(streamId, Cancellation);
        state.ShouldNotBeNull().CompactedVersion.ShouldBe(0);
    }

    /// <summary>
    /// Marten's <c>stream_compacting_safety.a_string_stream_folding_to_null_keeps_every_event</c> (jasperfx#1562): the
    /// string-keyed half of <see cref="a_stream_folding_to_nothing_keeps_every_event" />.
    /// </summary>
    [Fact]
    public async Task a_string_keyed_stream_folding_to_nothing_keeps_every_event()
    {
        await theFixture.ConfigureAsync(_stringClosableConfiguration);
        var streamKey = $"meter/{Guid.NewGuid():N}";

        await using var session = OpenSession();
        EventsFor(session).StartStream<ComplianceStringClosableMeter>(streamKey, theRetiredStream());
        await SaveChangesAsync(session);

        await EventsFor(session).CompactStreamAsync<ComplianceStringClosableMeter>(streamKey);
        await SaveChangesAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamKey, token: Cancellation);
        events.Select(x => x.Data.GetType()).ShouldBe(new[]
        {
            typeof(MeterInstalled), typeof(MeterRead), typeof(MeterRead), typeof(MeterRetired)
        });

        var state = await EventsFor(session).FetchStreamStateAsync(streamKey, Cancellation);
        state.ShouldNotBeNull().CompactedVersion.ShouldBe(0);
    }

    /// <summary>
    /// Marten's and Polecat's <c>a_cutoff_folding_to_null_keeps_the_stream_that_carried_on_past_it</c>: a cutoff at
    /// which the aggregate was deleted compacts nothing, even though the stream carried on afterwards.
    /// </summary>
    [Fact]
    public async Task a_cutoff_folding_to_nothing_keeps_the_stream_that_carried_on_past_it()
    {
        await theFixture.ConfigureAsync(_closableConfiguration);
        var streamId = await aRetiredMeterAsync();

        await using var session = OpenSession();
        EventsFor(session).Append(streamId, new MeterInstalled("Substation C"), new MeterRead(5));
        await SaveChangesAsync(session);

        // Retired at version 4, so this cutoff folds to nothing even though the stream is live today
        await EventsFor(session).CompactStreamAsync<ComplianceClosableMeter>(streamId, x => x.Version = 4);
        await SaveChangesAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        events.Count.ShouldBe(6);
        events.ShouldAllBe(x => !x.Data.GetType().IsGenericType);

        var aggregate = await EventsFor(session).AggregateStreamAsync<ComplianceClosableMeter>(streamId,
            token: Cancellation);
        aggregate.ShouldNotBeNull().Total.ShouldBe(5);
    }

    /// <summary>
    /// Marten's and Polecat's <c>the_archiver_is_not_told_about_a_compaction_that_will_not_happen</c>.
    /// </summary>
    [Fact]
    public async Task the_archiver_is_not_told_about_a_compaction_that_will_not_happen()
    {
        await theFixture.ConfigureAsync(_closableConfiguration);
        var streamId = await aRetiredMeterAsync();
        var archiver = new RecordingArchiver();

        await using var session = OpenSession();
        await EventsFor(session).CompactStreamAsync<ComplianceClosableMeter>(streamId, x => x.Archiver = archiver);
        await SaveChangesAsync(session);

        archiver.Calls.ShouldBe(0);
    }

    /// <summary>
    /// Marten's and Polecat's <c>an_archiver_this_store_cannot_call_refuses_the_compaction</c>: an archiver closed
    /// over a type the store cannot hand it is an error, never a skipped step, because the events are about to go.
    /// </summary>
    [Fact]
    public async Task an_archiver_this_store_cannot_call_refuses_the_compaction()
    {
        var streamId = await aMeterAsync();

        await using var session = OpenSession();
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await EventsFor(session).CompactStreamAsync<ComplianceMeter>(streamId,
                x => x.Archiver = new UnusableArchiver());
            await SaveChangesAsync(session);
        });
        ex.Message.ShouldContain(nameof(UnusableArchiver));

        await using var query = OpenSession();
        (await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation)).Count.ShouldBe(9);
    }

    private async Task<Guid> aCompactedMeterAsync()
    {
        var streamId = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceMeter>(streamId, theNineEvents());
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            await EventsFor(session).CompactStreamAsync<ComplianceMeter>(streamId);
            await SaveChangesAsync(session);
        }

        return streamId;
    }

    private static void shouldBeTheNineEventMeter(ComplianceMeter? meter)
    {
        meter.ShouldNotBeNull();
        meter.Location.ShouldBe("Substation A");
        meter.Total.ShouldBe(210);
        meter.ReadCount.ShouldBe(6);
        meter.ServiceCount.ShouldBe(2);
    }

    /// <summary>
    /// Marten's <c>Bug_6036_rebuild_over_a_compacted_stream.rebuild_an_inline_snapshot_over_a_stream_that_ends_compacted</c>:
    /// a rebuild over a stream whose last event is the compaction marker reproduces the snapshot.
    /// </summary>
    [Fact]
    public async Task rebuilding_an_inline_snapshot_over_a_stream_that_ends_compacted_reproduces_it()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");

        var streamId = await aCompactedMeterAsync();

        var daemon = await StartDaemonAsync();
        await daemon.RebuildProjectionAsync<ComplianceMeter>(Cancellation);

        await using var query = OpenSession();
        shouldBeTheNineEventMeter(await LoadDocumentAsync<ComplianceMeter>(query, streamId));
    }

    /// <summary>
    /// Marten's <c>Bug_6036_rebuild_over_a_compacted_stream.an_async_snapshot_catches_up_over_a_stream_that_ends_compacted</c>
    /// and <c>rebuild_an_async_snapshot_over_a_stream_that_ends_compacted</c>.
    /// </summary>
    [Fact]
    public async Task an_async_snapshot_catches_up_and_rebuilds_over_a_stream_that_ends_compacted()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");

        await theFixture.ConfigureAsync(_asyncRebuildConfiguration);
        var streamId = await aCompactedMeterAsync();

        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(TimeSpan.FromSeconds(60));

        await using (var query = OpenSession())
        {
            shouldBeTheNineEventMeter(await LoadDocumentAsync<ComplianceMeter>(query, streamId));
        }

        await daemon.RebuildProjectionAsync<ComplianceMeter>(Cancellation);

        await using (var query = OpenSession())
        {
            shouldBeTheNineEventMeter(await LoadDocumentAsync<ComplianceMeter>(query, streamId));
        }
    }

    // Closed over something no store can hand it.
    private sealed class UnusableArchiver: IEventsArchiver<string>
    {
        public Task MaybeArchiveAsync<T>(string operations, StreamCompactingRequest<T> request,
            IReadOnlyList<IEvent> events, CancellationToken cancellation) where T : class
            => Task.CompletedTask;
    }

    #endregion

    #region Compaction and async shards that are behind (jasperfx#1528)

    // One subscription for the whole suite: the configuration delegate is what the fixture keys a store rebuild on
    private static readonly ComplianceSubscription _shardSubscription = new();

    private static readonly TimeSpan _shardTimeout = TimeSpan.FromSeconds(60);

    private static void addShardCounted(ComplianceStoreConfig config) => config.AddEventType<ShardCounted>();

    private static readonly Action<ComplianceStoreConfig> _projectionAndSubscriptionConfiguration = config =>
    {
        config.SchemaName = "compliance_compacting_shards";
        addShardCounted(config);
        config.AddProjection(new ComplianceShardTallyProjection(), ProjectionLifecycle.Async);
        config.Subscribe(_shardSubscription);
    };

    private static readonly Action<ComplianceStoreConfig> _subscriptionOnlyConfiguration = config =>
    {
        config.SchemaName = "compliance_compacting_shards_subscription";
        addShardCounted(config);
        config.Subscribe(_shardSubscription);
    };

    private static readonly Action<ComplianceStoreConfig> _ownSnapshotConfiguration = config =>
    {
        config.SchemaName = "compliance_compacting_shards_own";
        addShardCounted(config);
        config.Snapshot<ComplianceShardCounter>(SnapshotLifecycle.Async);
    };

    private static readonly Action<ComplianceStoreConfig> _anotherSnapshotConfiguration = config =>
    {
        config.SchemaName = "compliance_compacting_shards_other";
        addShardCounted(config);
        config.Snapshot<ComplianceShardCounter>(SnapshotLifecycle.Async);
        config.Snapshot<ComplianceShardCounterView>(SnapshotLifecycle.Async);
    };

    private async Task useShardConfigurationAsync(Action<ComplianceStoreConfig> configuration)
    {
        Assert.SkipUnless(theFixture.SupportsStreamCompacting,
            "This event store does not implement CompactStreamAsync");
        Assert.SkipUnless(theFixture.SupportsCompactionGuardForAsyncShards,
            "This event store does not refuse to compact events an async shard has not processed (jasperfx#1528)");

        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
        _shardSubscription.Clear();
    }

    // A store that creates document storage lazily would otherwise meet the subscription's note inside a daemon batch
    private async Task ensureSubscriptionNoteStorageAsync()
    {
        await using var session = OpenSession();
        StoreDocument(session, new ComplianceSubscriptionNote { Id = Guid.NewGuid(), Sequence = -1 });
        await SaveChangesAsync(session);
    }

    private async Task<(Guid Stream, string Tally)> threeCountedEventsAsync()
    {
        var stream = Guid.NewGuid();
        var tally = "tally-" + Guid.NewGuid().ToString("N");

        await using var session = OpenSession();
        EventsFor(session).StartStream<ComplianceShardCounter>(stream,
            new ShardCounted(tally, 1), new ShardCounted(tally, 2), new ShardCounted(tally, 3));
        await SaveChangesAsync(session);

        return (stream, tally);
    }

    private async Task compactShardCounterAsync(Guid stream)
    {
        await using var session = OpenSession();
        await EventsFor(session).CompactStreamAsync<ComplianceShardCounter>(stream);
        await SaveChangesAsync(session);
    }

    private async Task<int> countedEventsInAsync(Guid stream)
    {
        await using var query = OpenSession();
        var events = await EventsFor(query).FetchStreamAsync(stream, token: Cancellation);
        return events.Count(x => x.Data is ShardCounted);
    }

    private static int countedEventsTheSubscriptionReceived(Guid stream)
        => _shardSubscription.Received.Count(x => x.StreamId == stream && x.Data is ShardCounted);

    // Started, caught up (subscriptions included) and stopped
    private async Task catchUpShardsAsync()
    {
        var daemon = await StartDaemonAsync();
        await WaitForTheDaemonToCatchUpAsync(daemon, _shardTimeout);
        await StopDaemonAsync();
    }

    /// <summary>
    /// Marten's <c>stream_compacting_and_async_shards</c>, Polecat's <c>stream_compacting_and_async_shards_tests</c> and
    /// Fisher's <c>compaction_and_async_shards</c>, all marten#6050: compacting deletes the events below the
    /// <c>Compacted&lt;T&gt;</c>, so an async multi-stream projection or a subscription that had not reached them would
    /// never see them. The compaction is refused, naming both shards, and nothing is compacted; once they catch up they
    /// have seen every event.
    /// </summary>
    [Fact]
    public async Task compaction_is_refused_while_an_async_projection_and_a_subscription_have_not_processed_the_events()
    {
        await useShardConfigurationAsync(_projectionAndSubscriptionConfiguration);
        await ensureSubscriptionNoteStorageAsync();
        var (stream, tally) = await threeCountedEventsAsync();

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => compactShardCounterAsync(stream));
        refused.Message.ShouldContain(ComplianceShardTallyProjection.ProjectionName);
        refused.Message.ShouldContain(ComplianceSubscription.SubscriptionName);
        refused.Message.ShouldContain("Nothing was compacted");

        (await countedEventsInAsync(stream)).ShouldBe(3);

        await catchUpShardsAsync();

        await using var query = OpenSession();
        var document = (await LoadDocumentAsync<ComplianceDepartment>(query, tally)).ShouldNotBeNull();
        document.AuditCount.ShouldBe(3);
        document.HeadCount.ShouldBe(6);
        countedEventsTheSubscriptionReceived(stream).ShouldBe(3);
    }

    /// <summary>The same three facts' second: a subscription alone is enough to refuse the compaction.</summary>
    [Fact]
    public async Task compaction_is_refused_while_only_a_subscription_is_behind()
    {
        await useShardConfigurationAsync(_subscriptionOnlyConfiguration);
        await ensureSubscriptionNoteStorageAsync();
        var (stream, _) = await threeCountedEventsAsync();

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => compactShardCounterAsync(stream));
        refused.Message.ShouldContain(ComplianceSubscription.SubscriptionName);

        (await countedEventsInAsync(stream)).ShouldBe(3);
    }

    /// <summary>
    /// Once every shard has processed the events, the compaction goes ahead, and the shards go on with the events
    /// appended after it without counting anything twice.
    /// </summary>
    [Fact]
    public async Task compaction_proceeds_once_every_shard_has_processed_the_events()
    {
        await useShardConfigurationAsync(_projectionAndSubscriptionConfiguration);
        await ensureSubscriptionNoteStorageAsync();
        var (stream, tally) = await threeCountedEventsAsync();
        await catchUpShardsAsync();

        await compactShardCounterAsync(stream);
        (await countedEventsInAsync(stream)).ShouldBe(0);

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(stream, new ShardCounted(tally, 4), new ShardCounted(tally, 5));
            await SaveChangesAsync(session);
        }

        await catchUpShardsAsync();

        await using var query = OpenSession();
        var document = (await LoadDocumentAsync<ComplianceDepartment>(query, tally)).ShouldNotBeNull();
        document.AuditCount.ShouldBe(5);
        document.HeadCount.ShouldBe(15);
        countedEventsTheSubscriptionReceived(stream).ShouldBe(5);

        (await EventsFor(query).AggregateStreamAsync<ComplianceShardCounter>(stream, token: Cancellation))
            .ShouldNotBeNull().Total.ShouldBe(15);
    }

    /// <summary>
    /// A single-stream projection of the compacted aggregate itself fast-forwards over the <c>Compacted&lt;T&gt;</c>, so its
    /// shard being behind does not block the compaction, and it still arrives at the same document.
    /// </summary>
    [Fact]
    public async Task the_compacted_aggregates_own_async_projection_being_behind_does_not_block_compaction()
    {
        await useShardConfigurationAsync(_ownSnapshotConfiguration);
        var (stream, _) = await threeCountedEventsAsync();

        await compactShardCounterAsync(stream);
        (await countedEventsInAsync(stream)).ShouldBe(0);

        await catchUpShardsAsync();

        await using var query = OpenSession();
        (await LoadDocumentAsync<ComplianceShardCounter>(query, stream)).ShouldNotBeNull().Total.ShouldBe(6);
    }

    /// <summary>
    /// Another aggregate's async projection of the same stream reads the deleted events, not the snapshot, so it still
    /// blocks the compaction. Only it is named: the compacted aggregate's own shard is exempt.
    /// </summary>
    [Fact]
    public async Task another_aggregates_async_projection_of_the_stream_still_blocks_compaction()
    {
        await useShardConfigurationAsync(_anotherSnapshotConfiguration);
        var (stream, _) = await threeCountedEventsAsync();

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => compactShardCounterAsync(stream));
        refused.Message.ShouldContain(nameof(ComplianceShardCounterView));
        refused.Message.ShouldNotContain(nameof(ComplianceShardCounter) + ":");

        (await countedEventsInAsync(stream)).ShouldBe(3);
    }

    #endregion

    private sealed class RecordingArchiver: IEventsArchiver<TOperations>
    {
        public int Calls { get; private set; }

        public IReadOnlyList<IEvent> Events { get; private set; } = Array.Empty<IEvent>();

        public Task MaybeArchiveAsync<T>(TOperations operations, StreamCompactingRequest<T> request,
            IReadOnlyList<IEvent> events, CancellationToken cancellation) where T : class
        {
            Calls++;
            Events = events;

            return Task.CompletedTask;
        }
    }
}
