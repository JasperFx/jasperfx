using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Archiving events

public record LedgerOpened(string Name);

public record LedgerEntryPosted(decimal Amount);

public record LedgerClosed;

/// <summary>
/// Exists so the suite has a snapshot for the store to own. Capturing an <see cref="Archived"/>
/// event only archives the stream when a single-stream projection <em>owns</em> it — the shared
/// <c>JasperFxSingleStreamProjectionBase</c> checks for a snapshot before it archives — so a
/// configuration with no aggregate registered cannot reach the behaviour at all.
/// </summary>
public partial class ComplianceLedger
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public decimal Balance { get; set; }

    public static ComplianceLedger Create(LedgerOpened e) => new() { Name = e.Name };

    public void Apply(LedgerEntryPosted e) => Balance += e.Amount;
}

/// <summary>
/// The string-keyed twin of <see cref="ComplianceLedger"/>, for the same reason every other suite
/// here carries one: stream identity is a store-level setting.
/// </summary>
public partial class ComplianceLedgerByKey
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal Balance { get; set; }

    public static ComplianceLedgerByKey Create(LedgerOpened e) => new() { Name = e.Name };

    public void Apply(LedgerEntryPosted e) => Balance += e.Amount;
}

/// <summary>
/// The archiving page's own recommended shape: deletion goes through <c>ShouldDelete</c>, and the
/// <see cref="Archived"/> marker rides along in the same save. Carries a <c>ShouldDelete</c> arm so
/// the source generator emits the <c>DetermineAction</c> dispatcher rather than a plain evolver —
/// the path jasperfx#886 was decided per event on.
/// </summary>
public partial class ComplianceClosableLedger
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public decimal Balance { get; set; }

    public static ComplianceClosableLedger Create(LedgerOpened e) => new() { Name = e.Name };

    public void Apply(LedgerEntryPosted e) => Balance += e.Amount;

    public bool ShouldDelete(LedgerClosed e) => true;
}

/// <summary>
/// What the stage-2 recorder writes for each <c>ProjectionDeleted&lt;ComplianceClosableLedger, Guid&gt;</c>
/// it receives, keyed by the deleted ledger's id so a fact can load it back per ledger.
/// </summary>
public class ComplianceLedgerDeletionRecord
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = string.Empty;
}

/// <summary>
/// Stage 2 of the jasperfx#917 composite: records every <c>ProjectionDeleted</c> the
/// <see cref="ComplianceClosableLedger"/> snapshot in stage 1 hands downstream.
/// </summary>
/// <remarks>
/// An explicit <c>ApplyAsync</c> override rather than a conventional <c>Create</c> method, so nothing
/// depends on the source generator dispatching a closed-generic event type. It declares no
/// <c>IncludeType</c> on purpose: the events it wants are synthesized by the upstream stage and never
/// stored, so an allow list would name a type no store has registered. The explicit type argument on
/// <c>Store&lt;T&gt;</c> is load-bearing — the generator's scan of <c>ApplyAsync</c> bodies for published
/// types is syntactic (see <see cref="AuditRecordProjection"/>).
/// </remarks>
public partial class ComplianceLedgerDeletionRecorder: ComplianceEventProjection
{
    public override ValueTask ApplyAsync(ComplianceOperations operations, IEvent e, CancellationToken cancellation)
    {
        if (e.Data is ProjectionDeleted<ComplianceClosableLedger, Guid> deleted)
        {
            operations.Store<ComplianceLedgerDeletionRecord>(new ComplianceLedgerDeletionRecord
            {
                Id = deleted.Identity,
                TenantId = deleted.TenantId
            });
        }

        return new ValueTask();
    }
}

#endregion

/// <summary>
/// <c>ArchiveStream</c> and the consequences of archiving — what a store still reports about an
/// archived stream, and what it stops reporting — and <c>UnArchiveStream</c>, which has to undo every
/// one of those consequences.
/// </summary>
/// <remarks>
/// <para>
/// Archiving is a good compliance candidate precisely because the call itself is trivial and the
/// <em>consequences</em> are where two implementations drift: whether stream state still answers,
/// whether the events stay out of the default reads, whether the archived flag is visible to a caller
/// who opts in, and whether appending to an archived stream is allowed.
/// </para>
/// <para>
/// The unarchive facts call <see cref="IEventStoreOperations.UnArchiveStream(Guid)"/> through the
/// shared contract and are gated on <c>SupportsUnarchiveStream</c>, because the member carries a
/// throwing default (JasperFx/marten#5476).
/// </para>
/// <para>
/// Physical partition movement (Marten's archived event partition and Polecat's equivalent) is
/// explicitly out of scope — that is storage layout, and it stays in each product's own tests. The
/// <em>behaviour</em> of a partitioned store is not (marten#6412): a store that declares
/// <c>SupportsArchivedStreamPartitioning</c> runs the partitioned fact at the end of this suite, and
/// enrolls the suite again over its <c>ArchivedStreamPartitioningAxis</c> fixture so every fact here runs
/// against a partitioned store.
/// </para>
/// </remarks>
public abstract class StreamArchivingCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_archiving";
        config.AddEventType<LedgerOpened>();
        config.AddEventType<LedgerEntryPosted>();
        config.AddEventType<LedgerClosed>();
    };

    /// <summary>
    /// Same schema, plus an inline snapshot, so a single-stream projection owns the stream and can
    /// react to an <see cref="Archived"/> event.
    /// </summary>
    private static readonly Action<ComplianceStoreConfig> _inlineSnapshotConfiguration = config =>
    {
        config.SchemaName = "compliance_archiving_snapshot";
        config.AddEventType<LedgerClosed>();
        config.Snapshot<ComplianceLedger>(SnapshotLifecycle.Inline);
    };

    private static readonly Action<ComplianceStoreConfig> _asyncSnapshotConfiguration = config =>
    {
        config.SchemaName = "compliance_archiving_snapshot_async";
        config.AddEventType<LedgerClosed>();
        config.Snapshot<ComplianceLedger>(SnapshotLifecycle.Async);
    };

    /// <summary>
    /// An inline snapshot whose aggregate deletes itself through <c>ShouldDelete</c>, for the
    /// jasperfx#886 batch: a domain "closed" event and the <see cref="Archived"/> marker in one save.
    /// </summary>
    private static readonly Action<ComplianceStoreConfig> _deletingSnapshotConfiguration = config =>
    {
        config.SchemaName = "compliance_archiving_snapshot_delete";
        config.AddEventType<LedgerClosed>();
        config.Snapshot<ComplianceClosableLedger>(SnapshotLifecycle.Inline);
    };

    /// <summary>
    /// One recording listener for the suite, because the configuration delegate is what the fixture
    /// keys a store rebuild on — a fresh instance per fact would need a fresh delegate. The facts that
    /// read it clear it before acting.
    /// </summary>
    private static readonly RecordingCommitListener _listener = new();

    /// <summary>
    /// The deleting-snapshot store with a commit listener installed, so a fact can assert what the
    /// commit <em>reported</em> rather than only what it stored (jasperfx#893).
    /// </summary>
    private static readonly Action<ComplianceStoreConfig> _deletingSnapshotWithListenerConfiguration = config =>
    {
        config.SchemaName = "compliance_archiving_snapshot_delete_listener";
        config.AddEventType<LedgerClosed>();
        config.Snapshot<ComplianceClosableLedger>(SnapshotLifecycle.Inline);
        config.AddCommitListener(_listener);
    };

    /// <summary>
    /// The deleting snapshot as stage 1 of an async composite, with a stage-2 member recording every
    /// <c>ProjectionDeleted</c> stage 1 hands downstream (jasperfx#917).
    /// </summary>
    private static readonly Action<ComplianceStoreConfig> _deletingSnapshotCompositeConfiguration = config =>
    {
        config.SchemaName = "compliance_archiving_snapshot_delete_composite";
        config.AddEventType<LedgerOpened>();
        config.AddEventType<LedgerClosed>();
        config.AddCompositeProjection(DeletingCompositeName, composite =>
        {
            composite.Snapshot<ComplianceClosableLedger>(1);
            composite.Add(new ComplianceLedgerDeletionRecorder(), 2);
        });
    };

    public const string DeletingCompositeName = "ComplianceClosableLedgerComposite";

    private static readonly Action<ComplianceStoreConfig> _stringSnapshotConfiguration = config =>
    {
        config.SchemaName = "compliance_archiving_snapshot_string";
        config.StreamIdentity = StreamIdentity.AsString;
        config.AddEventType<LedgerClosed>();
        config.Snapshot<ComplianceLedgerByKey>(SnapshotLifecycle.Inline);
    };

    /// <summary>
    /// String stream identity with no projection, for the unarchive facts — the archive and unarchive
    /// calls each have a string overload of their own, which the Guid facts never reach.
    /// </summary>
    private static readonly Action<ComplianceStoreConfig> _stringConfiguration = config =>
    {
        config.SchemaName = "compliance_archiving_string";
        config.StreamIdentity = StreamIdentity.AsString;
        config.AddEventType<LedgerOpened>();
        config.AddEventType<LedgerEntryPosted>();
    };

    private static readonly Action<ComplianceStoreConfig> _conjoinedConfiguration = config =>
    {
        config.SchemaName = "compliance_archiving_conjoined";
        config.ConjoinedEventTenancy = true;
        config.AddEventType<LedgerOpened>();
        config.AddEventType<LedgerEntryPosted>();
    };

    private const string TenantA = "archiving_a";
    private const string TenantB = "archiving_b";

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    // marten#6412: the suite's own store again, over archived stream partitioning
    private static readonly Action<ComplianceStoreConfig> _partitionedConfiguration = config =>
    {
        _configuration(config);
        config.SchemaName = "compliance_archiving_archpart";
        config.UseArchivedStreamPartitioning = true;
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private async Task<Guid> aLedgerAsync(string name = "Petty Cash")
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream(streamId,
            new LedgerOpened(name),
            new LedgerEntryPosted(25),
            new LedgerEntryPosted(75));
        await SaveChangesAsync(session);

        return streamId;
    }

    private async Task archiveAsync(Guid streamId)
    {
        await using var session = OpenSession();
        EventsFor(session).ArchiveStream(streamId);
        await SaveChangesAsync(session);
    }

    private IReadOnlyEventStore Reader => theFixture.EventStore.OpenReadOnlyEventStore();

    [Fact]
    public async Task archiving_marks_the_stream_archived_in_its_state()
    {
        var streamId = await aLedgerAsync();

        await using (var reader = OpenSession())
        {
            var before = await EventsFor(reader).FetchStreamStateAsync(streamId, Cancellation);
            before.ShouldNotBeNull();
            before.IsArchived.ShouldBeFalse();
        }

        await archiveAsync(streamId);

        await using var session = OpenSession();
        var state = await EventsFor(session).FetchStreamStateAsync(streamId, Cancellation);

        state.ShouldNotBeNull();
        state.IsArchived.ShouldBeTrue();

        // Archiving is not truncation: the version the stream reached is still reported.
        state.Version.ShouldBe(3);
    }

    [Fact]
    public async Task archiving_is_idempotent()
    {
        var streamId = await aLedgerAsync();

        await archiveAsync(streamId);
        await archiveAsync(streamId);

        await using var session = OpenSession();
        var state = await EventsFor(session).FetchStreamStateAsync(streamId, Cancellation);

        state.ShouldNotBeNull();
        state.IsArchived.ShouldBeTrue();
        state.Version.ShouldBe(3);
    }

    [Fact]
    public async Task archiving_one_stream_leaves_its_neighbours_alone()
    {
        var archived = await aLedgerAsync();
        var untouched = await aLedgerAsync();

        await archiveAsync(archived);

        await using var session = OpenSession();

        var archivedState = await EventsFor(session).FetchStreamStateAsync(archived, Cancellation);
        archivedState.ShouldNotBeNull();
        archivedState.IsArchived.ShouldBeTrue();

        var untouchedState = await EventsFor(session).FetchStreamStateAsync(untouched, Cancellation);
        untouchedState.ShouldNotBeNull();
        untouchedState.IsArchived.ShouldBeFalse();

        var events = await EventsFor(session).FetchStreamAsync(untouched, token: Cancellation);
        events.Count.ShouldBe(3);
    }

    /// <summary>
    /// Read through the opt-in, since the default reads leave these events out.
    /// </summary>
    [Fact]
    public async Task events_of_an_archived_stream_report_themselves_as_archived()
    {
        var streamId = await aLedgerAsync();
        await archiveAsync(streamId);

        var events = await Reader.QueryRawEvents()
            .Where(x => x.IsArchived && x.StreamId == streamId)
            .ToListAsync(Cancellation);

        events.Count.ShouldBe(3);
        events.ShouldAllBe(x => x.IsArchived);
    }

    /// <summary>
    /// Archived events are left out of an event read unless the caller opts in, on every store. This
    /// and the facts after it are that rule, one read at a time.
    /// </summary>
    [Fact]
    public async Task a_stream_read_leaves_out_the_events_of_an_archived_stream()
    {
        var archived = await aLedgerAsync();
        var untouched = await aLedgerAsync();
        await archiveAsync(archived);

        await using var session = OpenSession();

        (await EventsFor(session).FetchStreamAsync(archived, token: Cancellation)).ShouldBeEmpty();
        (await EventsFor(session).FetchStreamAsync(untouched, token: Cancellation)).Count.ShouldBe(3);
    }

    /// <inheritdoc cref="a_stream_read_leaves_out_the_events_of_an_archived_stream" />
    [Fact]
    public async Task a_raw_event_query_leaves_out_the_events_of_an_archived_stream()
    {
        var archived = await aLedgerAsync();
        var untouched = await aLedgerAsync();
        await archiveAsync(archived);

        var events = await Reader.QueryRawEvents()
            .Where(x => x.StreamId == archived || x.StreamId == untouched)
            .ToListAsync(Cancellation);

        events.Count.ShouldBe(3);
        events.ShouldAllBe(x => x.StreamId == untouched);
    }

    /// <inheritdoc cref="a_stream_read_leaves_out_the_events_of_an_archived_stream" />
    [Fact]
    public async Task an_event_query_leaves_the_events_of_an_archived_stream_out_of_the_page_and_the_count()
    {
        var archived = await aLedgerAsync();
        await archiveAsync(archived);

        var page = await Reader.QueryEventsAsync(new EventQuery { StreamId = archived.ToString() }, Cancellation);

        page.Events.ShouldBeEmpty();
        page.TotalCount.ShouldBe(0);
    }

    /// <inheritdoc cref="a_stream_read_leaves_out_the_events_of_an_archived_stream" />
    [Fact]
    public async Task an_event_data_query_leaves_out_the_events_of_an_archived_stream()
    {
        var name = Guid.NewGuid().ToString();
        await archiveAsync(await aLedgerAsync(name));

        (await Reader.QueryEventData<LedgerOpened>().AnyAsync(x => x.Name == name, Cancellation)).ShouldBeFalse();
    }

    /// <inheritdoc cref="a_stream_read_leaves_out_the_events_of_an_archived_stream" />
    [Fact]
    public async Task live_aggregation_folds_an_archived_stream_to_nothing()
    {
        var archived = await aLedgerAsync();
        await archiveAsync(archived);

        await using var session = OpenSession();

        (await EventsFor(session).AggregateStreamAsync<ComplianceLedger>(archived, token: Cancellation)).ShouldBeNull();
    }

    /// <summary>
    /// A predicate naming <see cref="IEvent.IsArchived"/> is the opt-in every store shares, and it has
    /// to replace the implicit filter rather than sit beside it, or it asks for rows the filter has
    /// already removed. Stores have their own spellings of "live and archived together", such as
    /// Marten's <c>MaybeArchived()</c>, which this suite cannot name.
    /// </summary>
    [Fact]
    public async Task a_predicate_naming_is_archived_reads_only_the_archived_events()
    {
        var archived = await aLedgerAsync();
        var untouched = await aLedgerAsync();
        await archiveAsync(archived);

        var events = await Reader.QueryRawEvents()
            .Where(x => x.IsArchived && (x.StreamId == archived || x.StreamId == untouched))
            .ToListAsync(Cancellation);

        events.Count.ShouldBe(3);
        events.ShouldAllBe(x => x.StreamId == archived);
    }

    /// <inheritdoc cref="a_predicate_naming_is_archived_reads_only_the_archived_events" />
    [Fact]
    public async Task a_predicate_naming_not_archived_reads_only_the_live_events()
    {
        var archived = await aLedgerAsync();
        var untouched = await aLedgerAsync();
        await archiveAsync(archived);

        var events = await Reader.QueryRawEvents()
            .Where(x => !x.IsArchived && (x.StreamId == archived || x.StreamId == untouched))
            .ToListAsync(Cancellation);

        events.Count.ShouldBe(3);
        events.ShouldAllBe(x => x.StreamId == untouched);
    }

    [Fact]
    public async Task archiving_a_stream_that_does_not_exist_is_not_an_error()
    {
        var unknown = Guid.NewGuid();

        await archiveAsync(unknown);

        await using var session = OpenSession();
        var state = await EventsFor(session).FetchStreamStateAsync(unknown, Cancellation);

        // Nothing was created by archiving a phantom.
        state.ShouldBeNull();
    }

    [Fact]
    public async Task an_archived_stream_can_still_be_aggregated_to_its_last_known_state()
    {
        var streamId = await aLedgerAsync();
        await archiveAsync(streamId);

        await using var session = OpenSession();
        var state = await EventsFor(session).FetchStreamStateAsync(streamId, Cancellation);

        // The events are out of the default reads, but the recorded version survives archiving --
        // that is what makes archiving reversible bookkeeping rather than deletion.
        state.ShouldNotBeNull();
        state.Version.ShouldBe(3);
        state.IsArchived.ShouldBeTrue();
    }

    /// <summary>
    /// Archiving is not a soft delete you can keep writing through: the append must not land, and
    /// it must be refused with the store's nominated archived-stream exception.
    /// </summary>
    /// <remarks>
    /// This used to assert only that the commit failed, because the three stores each threw an
    /// unrelated type — Marten its generic <c>InvalidStreamOperationException</c>, Polecat its
    /// <c>InvalidStreamException</c>, Fisher its own <c>ArchivedStreamException</c> — and none was
    /// on the shared surface. jasperfx#871 lifted <see cref="ArchivedStreamException"/>, so the
    /// category is now nameable: a store that adopted it names nothing, and a store that owns its
    /// exception hierarchy points <c>ExceptionTypeFor</c> at its own type.
    /// </remarks>
    [Fact]
    public async Task appending_to_an_archived_stream_is_rejected()
    {
        var streamId = await aLedgerAsync();
        await archiveAsync(streamId);

        await ShouldFailWithAsync(ComplianceExceptionKind.ArchivedStream, async () =>
        {
            await using var session = OpenSession();
            EventsFor(session).Append(streamId, new LedgerEntryPosted(10));
            await SaveChangesAsync(session);
        });

        await using var reader = OpenSession();
        var state = await EventsFor(reader).FetchStreamStateAsync(streamId, Cancellation);

        // Rejected, not partially applied.
        state.ShouldNotBeNull();
        state.Version.ShouldBe(3);
        state.IsArchived.ShouldBeTrue();
    }

    // ---------- Archiving through an Archived event ----------

    /// <summary>
    /// A stream archives itself when a single-stream projection that owns it processes an
    /// <see cref="Archived"/> event. That routing lives in JasperFx's own
    /// <c>JasperFxSingleStreamProjectionBase</c>, so it is shared code — but every store wires its
    /// own projection storage under it, and Marten carries four local variants of this test for
    /// exactly that reason.
    /// </summary>
    [Fact]
    public async Task capturing_an_archived_event_through_an_inline_snapshot_archives_the_stream()
    {
        await theFixture.ConfigureAsync(_inlineSnapshotConfiguration);
        await theFixture.CleanEventDataAsync();

        var streamId = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceLedger>(streamId,
                new LedgerOpened("Petty Cash"), new LedgerEntryPosted(25));
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(streamId, new LedgerEntryPosted(75), new Archived("Closed out"));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        var state = await EventsFor(reader).FetchStreamStateAsync(streamId, Cancellation);

        state.ShouldNotBeNull();
        state.IsArchived.ShouldBeTrue();
        state.Version.ShouldBe(4);
    }

    /// <summary>
    /// jasperfx#886 — the shape the archiving documentation itself recommends: a domain event whose
    /// <c>ShouldDelete</c> arm removes the snapshot, followed by the <see cref="Archived"/> marker, in
    /// one save. Both consequences have to land. Archiving on its own used to be the only one that
    /// did, because the runtime decided the projection's action from the last event rather than from
    /// the batch, so the marker's no-op overwrote the delete and the snapshot survived.
    /// </summary>
    [Fact]
    public async Task a_should_delete_event_followed_by_the_archived_marker_deletes_and_archives()
    {
        await theFixture.ConfigureAsync(_deletingSnapshotConfiguration);
        await theFixture.CleanEventDataAsync();

        var streamId = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceClosableLedger>(streamId,
                new LedgerOpened("Petty Cash"), new LedgerEntryPosted(25));
            await SaveChangesAsync(session);
        }

        // The snapshot has to be there first, or the batch proves nothing: "deleted" and "never
        // stored" look identical afterwards.
        await using (var reader = OpenSession())
        {
            (await LoadDocumentAsync<ComplianceClosableLedger>(reader, streamId)).ShouldNotBeNull();
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(streamId, new LedgerClosed(), new Archived("Closed out"));
            await SaveChangesAsync(session);
        }

        await using var final = OpenSession();

        (await LoadDocumentAsync<ComplianceClosableLedger>(final, streamId)).ShouldBeNull();

        var state = await EventsFor(final).FetchStreamStateAsync(streamId, Cancellation);
        state.ShouldNotBeNull();
        state.IsArchived.ShouldBeTrue();
        state.Version.ShouldBe(4);
    }

    /// <summary>
    /// The inverse, and the reason the fix reads the final snapshot rather than latching the delete:
    /// a document created and deleted inside one batch that started with no snapshot never existed,
    /// so nothing is deleted and the save is not an error.
    /// </summary>
    /// <remarks>
    /// <b>This fact does not discriminate, and is kept as documentation rather than as a guard rail.</b>
    /// Measured against a build with the jasperfx#886 fix reverted, it passes either way: inline, the
    /// phantom action queues a delete for a row that is not there, which is a no-op in SQL, so the
    /// observable end state is identical. Its sibling above does discriminate — it fails with "should be
    /// null but was" on the reverted build.
    /// <para>
    /// <b>The discriminating version of this direction is now
    /// <see cref="creating_and_deleting_within_one_batch_reports_no_deletion" /></b> (jasperfx#893),
    /// which asserts what the commit <em>reported</em> instead of what it stored: the phantom deletion
    /// is visible in <see cref="Documents.IDocumentChangeSet.Deleted" /> even though it is a no-op in
    /// SQL. This one stays because the end-state claim is worth stating plainly next to it, not because
    /// it guards anything.
    /// </para>
    /// <para>
    /// The <em>daemon</em> path is
    /// <see cref="creating_and_deleting_within_one_async_batch_hands_no_deletion_downstream" />
    /// (jasperfx#917): there <c>EventRange.MarkSliceAction</c> would record a
    /// <c>ProjectionDeleted&lt;TDoc,TId&gt;</c> that downstream stages of a composite projection
    /// receive for a document that never existed. The unit-level coverage for this direction is
    /// <c>sg_determine_action_reports_nothing_when_created_and_deleted_in_an_initially_empty_batch</c>,
    /// which asserts the <c>ActionType</c> itself against the real source-generated dispatcher.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task creating_and_deleting_within_one_batch_stores_nothing()
    {
        await theFixture.ConfigureAsync(_deletingSnapshotConfiguration);
        await theFixture.CleanEventDataAsync();

        var streamId = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceClosableLedger>(streamId,
                new LedgerOpened("Petty Cash"), new LedgerClosed());
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();

        (await LoadDocumentAsync<ComplianceClosableLedger>(reader, streamId)).ShouldBeNull();

        // The events are persisted either way — only the document write is skipped.
        var events = await EventsFor(reader).FetchStreamAsync(streamId, token: Cancellation);
        events.Count.ShouldBe(2);
    }

    /// <summary>
    /// The discriminating version of the fact above: the commit must not <em>report</em> a deletion for
    /// a document that never existed (jasperfx#893).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Its sibling passes on the broken runtime and says so in its own remarks — inline, the phantom
    /// action queues a delete for a row that is not there, which is a no-op in SQL, so the observable
    /// end state is identical either way. What is <em>not</em> identical is what the commit reported:
    /// the phantom deletion appears in <see cref="Documents.IDocumentChangeSet.Deleted" />, which is
    /// exactly how jasperfx#886's reporter observed it ("Inline: StartStream(Added, Removed) … Actual:
    /// one deletion in the commit's IChangeSet.Deleted").
    /// </para>
    /// <para>
    /// This is the commit-listener route rather than jasperfx#893's original async-composite proposal,
    /// and it is the cheaper of the two by a wide margin: both halves already existed —
    /// <see cref="Documents.IDocumentChangeSet.Deleted" /> already carries
    /// <see cref="Documents.IDocumentDeletion.DocumentType" /> and
    /// <see cref="Documents.IDocumentDeletion.Id" />, and <see cref="RecordingCommitListener" /> is
    /// already in the library. Only the seam was missing, because listeners lived on
    /// <see cref="DocumentComplianceConfig" /> and an event-store fixture could not install one; that
    /// is now <see cref="ComplianceStoreConfig.AddCommitListener" />. The composite version remains the
    /// better end state for the <em>daemon</em> path specifically, and is not what this replaces.
    /// </para>
    /// <para>
    /// <b>The control is the half that makes it an assertion.</b> "No deletion was reported" is
    /// trivially true of a store that reports no deletions at all — including one whose listener is
    /// never invoked, which is the failure mode
    /// <see cref="DocumentCommitListenerCompliance{TFixture}" /> exists for. So the second half appends
    /// the close to a stream whose snapshot already exists and requires exactly one deletion, named by
    /// type and identity.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task creating_and_deleting_within_one_batch_reports_no_deletion()
    {
        await theFixture.ConfigureAsync(_deletingSnapshotWithListenerConfiguration);
        await theFixture.CleanEventDataAsync();

        var phantom = Guid.NewGuid();

        _listener.Clear();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceClosableLedger>(phantom,
                new LedgerOpened("Petty Cash"), new LedgerClosed());
            await SaveChangesAsync(session);
        }

        var phantomDeletions = _listener.Commits
            .SelectMany(x => x.Commit.Deleted)
            .Where(x => x.DocumentType == typeof(ComplianceClosableLedger))
            .ToArray();

        phantomDeletions.ShouldBeEmpty(
            "The commit reported a deletion for a document that was created and deleted inside one batch, so never existed (jasperfx#886).");

        // The control: a delete of a document that DID exist is reported, so the assertion above
        // cannot pass on a store that reports no deletions at all -- or never calls the listener.
        var real = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceClosableLedger>(real, new LedgerOpened("Real"));
            await SaveChangesAsync(session);
        }

        _listener.Clear();

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(real, new LedgerClosed());
            await SaveChangesAsync(session);
        }

        var realDeletion = _listener.Commits
            .SelectMany(x => x.Commit.Deleted)
            .Where(x => x.DocumentType == typeof(ComplianceClosableLedger))
            .ShouldHaveSingleItem();

        realDeletion.Id.ShouldBe(real);
    }

    /// <summary>
    /// The async-daemon half of <see cref="creating_and_deleting_within_one_batch_reports_no_deletion" />:
    /// a later stage of a composite projection must not receive a <c>ProjectionDeleted</c> for a
    /// document that was created and deleted inside one batch, so never existed (jasperfx#917).
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the path jasperfx#886's reporter actually hit: a second-stage projection counting
    /// <c>ProjectionDeleted&lt;Entry, Guid&gt;</c>. Inline, the phantom surfaces in the commit's change
    /// set; under the daemon it surfaces instead as a synthetic event that
    /// <c>EventRange.MarkSliceAction</c> records and <c>ExecutionStage</c> prepends to every later
    /// stage's batch. So stage 1 snapshots <see cref="ComplianceClosableLedger"/> and stage 2 is
    /// <see cref="ComplianceLedgerDeletionRecorder"/>, which writes one row per deletion it is handed.
    /// </para>
    /// <para>
    /// The phantom stream is appended before the daemon starts, so both of its events land in the
    /// daemon's first batch against no prior snapshot — the exact shape that must report nothing.
    /// </para>
    /// <para>
    /// <b>The control is what makes it an assertion</b>, as in the inline sibling: "stage 2 recorded
    /// nothing" is trivially true of a store whose composite never runs stage 2 or never propagates
    /// upstream actions at all. So a second ledger is created and allowed to materialize <em>first</em>,
    /// then closed in a later batch, and stage 2 must record that deletion. Its open and close must not
    /// share a batch — that would be the phantom shape again — which is why the daemon is caught up
    /// between them.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task creating_and_deleting_within_one_async_batch_hands_no_deletion_downstream()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon, which a composite requires");
        Assert.SkipUnless(theFixture.SupportsAddingProjectionsToComposites,
            "This event store's compliance composite builder does not implement Add(ProjectionBase, int)");

        await theFixture.ConfigureAsync(_deletingSnapshotCompositeConfiguration);
        await theFixture.CleanEventDataAsync();

        var phantom = Guid.NewGuid();
        var real = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            var events = EventsFor(session);
            events.StartStream<ComplianceClosableLedger>(phantom,
                new LedgerOpened("Petty Cash"), new LedgerClosed());
            events.StartStream<ComplianceClosableLedger>(real, new LedgerOpened("Real"));
            await SaveChangesAsync(session);
        }

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        await using (var reader = OpenSession())
        {
            // Stage 1 did run: the control ledger exists, so the phantom's absence below is not
            // explained by a composite that never processed the batch.
            (await LoadDocumentAsync<ComplianceClosableLedger>(reader, real)).ShouldNotBeNull();
            (await LoadDocumentAsync<ComplianceClosableLedger>(reader, phantom)).ShouldBeNull();
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(real, new LedgerClosed());
            await SaveChangesAsync(session);
        }

        await WaitForNonStaleProjectionDataAsync(_timeout);

        await using var query = OpenSession();

        (await LoadDocumentAsync<ComplianceLedgerDeletionRecord>(query, phantom)).ShouldBeNull(
            "Stage 2 of the composite received a ProjectionDeleted for a document that was created and deleted inside one batch, so never existed (jasperfx#886).");

        // The control: a delete of a document that DID exist reaches stage 2, so the assertion above
        // cannot pass on a store that never propagates upstream actions to a later stage.
        (await LoadDocumentAsync<ComplianceLedgerDeletionRecord>(query, real)).ShouldNotBeNull();
        (await LoadDocumentAsync<ComplianceClosableLedger>(query, real)).ShouldBeNull();
    }

    [Fact]
    public async Task capturing_an_archived_event_through_an_async_snapshot_archives_the_stream()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");

        await theFixture.ConfigureAsync(_asyncSnapshotConfiguration);
        await theFixture.CleanEventDataAsync();

        var streamId = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceLedger>(streamId,
                new LedgerOpened("Petty Cash"), new LedgerEntryPosted(25));
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(streamId, new Archived("Closed out"));
            await SaveChangesAsync(session);
        }

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        await using var reader = OpenSession();
        var state = await EventsFor(reader).FetchStreamStateAsync(streamId, Cancellation);

        state.ShouldNotBeNull();
        state.IsArchived.ShouldBeTrue();
    }

    [Fact]
    public async Task capturing_an_archived_event_archives_a_string_identified_stream()
    {
        await theFixture.ConfigureAsync(_stringSnapshotConfiguration);
        await theFixture.CleanEventDataAsync();

        var key = $"ledger/{Guid.NewGuid():N}";

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceLedgerByKey>(key,
                new LedgerOpened("Petty Cash"), new LedgerEntryPosted(25));
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(key, new Archived("Closed out"));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        var state = await EventsFor(reader).FetchStreamStateAsync(key, Cancellation);

        state.ShouldNotBeNull();
        state.IsArchived.ShouldBeTrue();
    }

    /// <summary>
    /// The negative half, and the one that keeps the three facts above from being satisfied by a
    /// store that archives every stream it snapshots: without the <see cref="Archived"/> event, the
    /// same projection over the same events leaves the stream live.
    /// </summary>
    [Fact]
    public async Task a_snapshotted_stream_without_an_archived_event_stays_live()
    {
        await theFixture.ConfigureAsync(_inlineSnapshotConfiguration);
        await theFixture.CleanEventDataAsync();

        var streamId = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceLedger>(streamId,
                new LedgerOpened("Petty Cash"), new LedgerEntryPosted(25));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        var state = await EventsFor(reader).FetchStreamStateAsync(streamId, Cancellation);

        state.ShouldNotBeNull();
        state.IsArchived.ShouldBeFalse();
    }

    // ---------- Unarchiving ----------

    // UnArchiveStream is on the shared IEventStoreOperations (JasperFx/marten#5476), so these facts call
    // it through EventsFor(session) like every other operation. It carries a throwing default, so
    // SupportsUnarchiveStream is still the gate: a store implements the member, then flips the flag.

    private void assertUnarchiveSupported() => Assert.SkipUnless(theFixture.SupportsUnarchiveStream,
        "This event store does not implement IEventStoreOperations.UnArchiveStream");

    private async Task unarchiveAsync(Guid streamId)
    {
        await using var session = OpenSession();
        EventsFor(session).UnArchiveStream(streamId);
        await SaveChangesAsync(session);
    }

    private async Task<TOperations> openForTenantAsync(string tenantId)
    {
        var store = (IEventStore<TOperations, TQuerySession>)theFixture.EventStore;
        var database = (await theFixture.EventStore.AllDatabases()).First();
        return store.OpenSession(database, tenantId);
    }

    [Fact]
    public async Task unarchiving_clears_is_archived_on_the_stream_state()
    {
        assertUnarchiveSupported();

        var streamId = await aLedgerAsync();
        await archiveAsync(streamId);
        await unarchiveAsync(streamId);

        await using var session = OpenSession();
        var state = await EventsFor(session).FetchStreamStateAsync(streamId, Cancellation);

        state.ShouldNotBeNull();
        state.IsArchived.ShouldBeFalse();
        state.Version.ShouldBe(3);
    }

    /// <summary>
    /// The flag has to come off the <em>events</em>, not just the stream row. A store that flipped
    /// only the stream would pass the state assertion above and still read back an empty stream.
    /// </summary>
    [Fact]
    public async Task unarchiving_restores_the_events_to_an_ordinary_stream_read()
    {
        assertUnarchiveSupported();

        var streamId = await aLedgerAsync();
        await archiveAsync(streamId);
        await unarchiveAsync(streamId);

        await using var session = OpenSession();
        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);

        events.Count.ShouldBe(3);
        events.ShouldAllBe(x => !x.IsArchived);
    }

    [Fact]
    public async Task unarchiving_makes_the_stream_appendable_again()
    {
        assertUnarchiveSupported();

        var streamId = await aLedgerAsync();
        await archiveAsync(streamId);
        await unarchiveAsync(streamId);

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(streamId, new LedgerEntryPosted(10));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        var state = await EventsFor(reader).FetchStreamStateAsync(streamId, Cancellation);

        state.ShouldNotBeNull();
        state.Version.ShouldBe(4);
        state.IsArchived.ShouldBeFalse();
    }

    [Fact]
    public async Task unarchiving_a_stream_that_was_never_archived_is_not_an_error()
    {
        assertUnarchiveSupported();

        var streamId = await aLedgerAsync();
        await unarchiveAsync(streamId);

        await using var session = OpenSession();
        var state = await EventsFor(session).FetchStreamStateAsync(streamId, Cancellation);

        state.ShouldNotBeNull();
        state.IsArchived.ShouldBeFalse();
        state.Version.ShouldBe(3);
    }

    [Fact]
    public async Task unarchiving_one_stream_leaves_its_neighbours_archived()
    {
        assertUnarchiveSupported();

        var restored = await aLedgerAsync();
        var stillArchived = await aLedgerAsync();

        await archiveAsync(restored);
        await archiveAsync(stillArchived);
        await unarchiveAsync(restored);

        await using var session = OpenSession();

        var restoredState = await EventsFor(session).FetchStreamStateAsync(restored, Cancellation);
        restoredState.ShouldNotBeNull();
        restoredState.IsArchived.ShouldBeFalse();

        var archivedState = await EventsFor(session).FetchStreamStateAsync(stillArchived, Cancellation);
        archivedState.ShouldNotBeNull();
        archivedState.IsArchived.ShouldBeTrue();
    }

    /// <summary>
    /// The default reads other than <c>FetchStreamAsync</c> each carry their own archived filter, so each
    /// has to see the events again: a raw event query reads them back un-archived, and a predicate
    /// naming <see cref="IEvent.IsArchived"/> no longer finds them.
    /// </summary>
    [Fact]
    public async Task unarchiving_restores_the_events_to_a_raw_event_query()
    {
        assertUnarchiveSupported();

        var streamId = await aLedgerAsync();
        await archiveAsync(streamId);
        await unarchiveAsync(streamId);

        var events = await Reader.QueryRawEvents()
            .Where(x => x.StreamId == streamId)
            .ToListAsync(Cancellation);

        events.Count.ShouldBe(3);
        events.ShouldAllBe(x => !x.IsArchived);

        (await Reader.QueryRawEvents()
            .Where(x => x.IsArchived && x.StreamId == streamId)
            .ToListAsync(Cancellation)).ShouldBeEmpty();
    }

    /// <summary>
    /// The inverse of <see cref="live_aggregation_folds_an_archived_stream_to_nothing"/>: the aggregate
    /// comes back with every event folded in, not just the stream row.
    /// </summary>
    [Fact]
    public async Task unarchiving_restores_live_aggregation()
    {
        assertUnarchiveSupported();

        var streamId = await aLedgerAsync();
        await archiveAsync(streamId);
        await unarchiveAsync(streamId);

        await using var session = OpenSession();
        var ledger = await EventsFor(session).AggregateStreamAsync<ComplianceLedger>(streamId, token: Cancellation);

        ledger.ShouldNotBeNull();
        ledger.Name.ShouldBe("Petty Cash");
        ledger.Balance.ShouldBe(100);
    }

    /// <summary>
    /// An append at an expected version goes through the version check, which is a different path
    /// from the plain append in <see cref="unarchiving_makes_the_stream_appendable_again"/> on more than
    /// one store. The version the stream had when it was archived is still the one it builds on, so the
    /// expected version — the version after the append — is that plus one.
    /// </summary>
    [Fact]
    public async Task an_unarchived_stream_accepts_an_append_at_its_expected_version()
    {
        assertUnarchiveSupported();

        var streamId = await aLedgerAsync();
        await archiveAsync(streamId);
        await unarchiveAsync(streamId);

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(streamId, 4L, new LedgerEntryPosted(10));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        var state = await EventsFor(reader).FetchStreamStateAsync(streamId, Cancellation);

        state.ShouldNotBeNull();
        state.Version.ShouldBe(4);
        state.IsArchived.ShouldBeFalse();
    }

    /// <summary>
    /// The aggregate-handler workflow after an unarchive: <c>FetchForWriting</c> hands back the
    /// snapshot at the version the stream had, the append through the handle lands, and the inline
    /// snapshot moves on with it. This is the route a Wolverine handler takes to a re-opened stream.
    /// </summary>
    [Fact]
    public async Task an_unarchived_stream_can_be_fetched_for_writing_and_appended_to()
    {
        assertUnarchiveSupported();

        await theFixture.ConfigureAsync(_inlineSnapshotConfiguration);
        await theFixture.CleanEventDataAsync();

        var streamId = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceLedger>(streamId,
                new LedgerOpened("Petty Cash"), new LedgerEntryPosted(25), new LedgerEntryPosted(75));
            await SaveChangesAsync(session);
        }

        await archiveAsync(streamId);
        await unarchiveAsync(streamId);

        await using (var session = OpenSession())
        {
            var stream = await EventsFor(session).FetchForWriting<ComplianceLedger>(streamId, Cancellation);

            stream.CurrentVersion.ShouldBe(3);
            stream.Aggregate.ShouldNotBeNull();
            stream.Aggregate.Balance.ShouldBe(100);

            stream.AppendOne(new LedgerEntryPosted(10));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();

        var state = await EventsFor(reader).FetchStreamStateAsync(streamId, Cancellation);
        state.ShouldNotBeNull();
        state.Version.ShouldBe(4);
        state.IsArchived.ShouldBeFalse();

        var ledger = await EventsFor(reader).FetchLatest<ComplianceLedger>(streamId, Cancellation);
        ledger.ShouldNotBeNull();
        ledger.Balance.ShouldBe(110);
    }

    /// <summary>
    /// The unarchive twin of <see cref="archiving_a_stream_that_does_not_exist_is_not_an_error"/>.
    /// </summary>
    [Fact]
    public async Task unarchiving_a_stream_that_does_not_exist_is_not_an_error()
    {
        assertUnarchiveSupported();

        var unknown = Guid.NewGuid();

        await unarchiveAsync(unknown);

        await using var session = OpenSession();

        // Nothing was created by unarchiving a phantom.
        (await EventsFor(session).FetchStreamStateAsync(unknown, Cancellation)).ShouldBeNull();
    }

    /// <summary>
    /// Archiving is a state, not a one-way door: a re-opened stream can be archived again, and the
    /// second archive refuses appends exactly as the first did. A store that moves rows on archive
    /// (an archived partition) has to move them back <em>and</em> forward again.
    /// </summary>
    [Fact]
    public async Task an_unarchived_stream_can_be_archived_again()
    {
        assertUnarchiveSupported();

        var streamId = await aLedgerAsync();
        await archiveAsync(streamId);
        await unarchiveAsync(streamId);
        await archiveAsync(streamId);

        await ShouldFailWithAsync(ComplianceExceptionKind.ArchivedStream, async () =>
        {
            await using var session = OpenSession();
            EventsFor(session).Append(streamId, new LedgerEntryPosted(10));
            await SaveChangesAsync(session);
        });

        await using var reader = OpenSession();

        var state = await EventsFor(reader).FetchStreamStateAsync(streamId, Cancellation);
        state.ShouldNotBeNull();
        state.IsArchived.ShouldBeTrue();
        state.Version.ShouldBe(3);

        (await EventsFor(reader).FetchStreamAsync(streamId, token: Cancellation)).ShouldBeEmpty();
    }

    /// <summary>
    /// The string overload, which none of the Guid facts reach.
    /// </summary>
    [Fact]
    public async Task unarchiving_a_string_keyed_stream()
    {
        assertUnarchiveSupported();

        await theFixture.ConfigureAsync(_stringConfiguration);
        await theFixture.CleanEventDataAsync();

        var restored = $"ledger/{Guid.NewGuid():N}";
        var stillArchived = $"ledger/{Guid.NewGuid():N}";

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(restored, new LedgerOpened("Restored"), new LedgerEntryPosted(25));
            EventsFor(session).StartStream(stillArchived, new LedgerOpened("Still archived"));
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).ArchiveStream(restored);
            EventsFor(session).ArchiveStream(stillArchived);
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).UnArchiveStream(restored);
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(restored, new LedgerEntryPosted(10));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();

        var restoredState = await EventsFor(reader).FetchStreamStateAsync(restored, Cancellation);
        restoredState.ShouldNotBeNull();
        restoredState.IsArchived.ShouldBeFalse();
        restoredState.Version.ShouldBe(3);

        var events = await EventsFor(reader).FetchStreamAsync(restored, token: Cancellation);
        events.Count.ShouldBe(3);
        events.ShouldAllBe(x => !x.IsArchived);

        var archivedState = await EventsFor(reader).FetchStreamStateAsync(stillArchived, Cancellation);
        archivedState.ShouldNotBeNull();
        archivedState.IsArchived.ShouldBeTrue();
    }

    /// <summary>
    /// Under conjoined tenancy the same stream id can exist once per tenant, and unarchiving is scoped to
    /// the session's tenant: re-opening one tenant's stream must not re-open another's.
    /// </summary>
    /// <remarks>
    /// The mirror of <c>ConjoinedEventTenancyCompliance</c>'s archiving fact, and the same bug class:
    /// unarchiving is a bulk update over a stream's events plus a flag on the stream, the shape of
    /// operation whose WHERE clause a store forgets to scope. The other tenant's copy is held to all three
    /// consequences of archiving — its flag, its events out of the default read, and the append refused.
    /// </remarks>
    [Fact]
    public async Task unarchiving_under_conjoined_tenancy_reopens_only_the_sessions_tenant()
    {
        assertUnarchiveSupported();
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy,
            "This store does not support conjoined event tenancy.");

        await theFixture.ConfigureAsync(_conjoinedConfiguration);
        await theFixture.CleanEventDataAsync();

        var streamId = Guid.NewGuid();

        foreach (var tenantId in new[] { TenantA, TenantB })
        {
            await using (var session = await openForTenantAsync(tenantId))
            {
                EventsFor(session).StartStream(streamId, new LedgerOpened(tenantId), new LedgerEntryPosted(25));
                await SaveChangesAsync(session);
            }

            await using (var session = await openForTenantAsync(tenantId))
            {
                EventsFor(session).ArchiveStream(streamId);
                await SaveChangesAsync(session);
            }
        }

        await using (var session = await openForTenantAsync(TenantA))
        {
            EventsFor(session).UnArchiveStream(streamId);
            await SaveChangesAsync(session);
        }

        await using (var session = await openForTenantAsync(TenantA))
        {
            EventsFor(session).Append(streamId, new LedgerEntryPosted(10));
            await SaveChangesAsync(session);
        }

        await using (var tenantA = await openForTenantAsync(TenantA))
        {
            var state = await EventsFor(tenantA).FetchStreamStateAsync(streamId, Cancellation);
            state.ShouldNotBeNull();
            state.IsArchived.ShouldBeFalse();
            state.Version.ShouldBe(3);

            var events = await EventsFor(tenantA).FetchStreamAsync(streamId, token: Cancellation);
            events.Count.ShouldBe(3);
            events[0].Data.ShouldBeOfType<LedgerOpened>().Name.ShouldBe(TenantA);
        }

        await using (var tenantB = await openForTenantAsync(TenantB))
        {
            var state = await EventsFor(tenantB).FetchStreamStateAsync(streamId, Cancellation);
            state.ShouldNotBeNull();
            state.IsArchived.ShouldBeTrue();
            state.Version.ShouldBe(2);

            (await EventsFor(tenantB).FetchStreamAsync(streamId, token: Cancellation)).ShouldBeEmpty();
        }

        await ShouldFailWithAsync(ComplianceExceptionKind.ArchivedStream, async () =>
        {
            await using var session = await openForTenantAsync(TenantB);
            EventsFor(session).Append(streamId, new LedgerEntryPosted(10));
            await SaveChangesAsync(session);
        });
    }

    // ---------- Over archived stream partitioning (marten#6412) ----------

    /// <summary>
    /// A partitioned store moves an archived stream's row and its events into the archived partitions, and
    /// un-archiving moves them back. What a caller sees has to be exactly what it sees on an unpartitioned store:
    /// the state still answers with the version reached, the events leave the stream read, the neighbour is left
    /// alone, and after un-archiving the stream is whole and appendable again.
    /// </summary>
    [Fact]
    public async Task over_archived_partitioning_an_archived_stream_keeps_its_state_and_comes_back_whole()
    {
        Assert.SkipUnless(theFixture.SupportsArchivedStreamPartitioning,
            "This store does not keep archived streams in partitions of their own.");
        await theFixture.ConfigureAsync(_partitionedConfiguration);

        var streamId = await aLedgerAsync();
        var neighbour = await aLedgerAsync("Neighbour");

        await archiveAsync(streamId);

        await using (var session = OpenSession())
        {
            var state = await EventsFor(session).FetchStreamStateAsync(streamId, Cancellation);
            state.ShouldNotBeNull();
            state.IsArchived.ShouldBeTrue();
            state.Version.ShouldBe(3);

            (await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation)).ShouldBeEmpty();
            (await EventsFor(session).FetchStreamAsync(neighbour, token: Cancellation)).Count.ShouldBe(3);
        }

        if (!theFixture.SupportsUnarchiveStream) return;

        await unarchiveAsync(streamId);

        await using (var session = OpenSession())
        {
            var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
            events.Count.ShouldBe(3);
            events.ShouldAllBe(x => !x.IsArchived);

            EventsFor(session).Append(streamId, new LedgerEntryPosted(10));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        var after = await EventsFor(reader).FetchStreamStateAsync(streamId, Cancellation);
        after.ShouldNotBeNull();
        after.IsArchived.ShouldBeFalse();
        after.Version.ShouldBe(4);
    }
}
