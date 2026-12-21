using System;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region FetchLatest events and aggregate

public record TabOpened(string Customer);

public record DrinkOrdered(decimal Price);

public record TabClosed;

/// <summary>
/// Registered as an inline snapshot, an async snapshot or as nothing at all, one per leaf of the
/// suite, so the same aggregate is read back every way it can be stored.
/// </summary>
public partial class ComplianceTab
{
    public Guid Id { get; set; }
    public string Customer { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public bool Closed { get; set; }

    public static ComplianceTab Create(TabOpened e) => new() { Customer = e.Customer };

    public void Apply(DrinkOrdered e) => Total += e.Price;

    public void Apply(TabClosed _) => Closed = true;
}

#endregion

/// <summary>
/// <c>FetchLatest</c> and <c>ProjectLatest</c> — the "give me the current aggregate, and do not
/// make me care how it is stored" entry points — for one aggregate lifecycle.
/// </summary>
/// <remarks>
/// <para>
/// The behaviour worth pinning is that the answer does not depend on the projection lifecycle. A
/// caller that switches an aggregate from Live to Inline to Async should see identical state; only the
/// persistence timing changes. So every fact here runs once per lifecycle (jasperfx#1466), through three
/// leaf suites a store enrolls separately:
/// <see cref="FetchLatestCompliance{TFixture,TOperations,TQuerySession}"/> (an inline snapshot, the suite's
/// original shape), <see cref="LiveFetchLatestCompliance{TFixture,TOperations,TQuerySession}"/> (registered
/// nowhere) and <see cref="AsyncFetchLatestCompliance{TFixture,TOperations,TQuerySession}"/> (a snapshot the
/// daemon writes, which may be behind). The facts that only an async aggregate has live on its leaf, and
/// the <c>FetchLatest</c> facts are theories over <see cref="FetchStyle"/>, so each also runs batched.
/// </para>
/// <para>
/// The other half is that <c>ProjectLatest</c> must fold events appended in the current, still
/// uncommitted session on top of whatever is persisted. That is the property that makes it safe
/// inside a command handler, and it is easy to lose when a store optimises the snapshot read.
/// </para>
/// </remarks>
public abstract class FetchLatestComplianceBase<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _inlineConfiguration = config =>
    {
        config.SchemaName = "compliance_fetch_latest";
        config.Snapshot<ComplianceTab>(SnapshotLifecycle.Inline);
    };

    private static readonly Action<ComplianceStoreConfig> _liveConfiguration = config =>
    {
        config.SchemaName = "compliance_fetch_latest_live";
        config.AddEventType<TabOpened>();
        config.AddEventType<DrinkOrdered>();
        config.AddEventType<TabClosed>();
    };

    private static readonly Action<ComplianceStoreConfig> _asyncConfiguration = config =>
    {
        config.SchemaName = "compliance_fetch_latest_async";
        config.Snapshot<ComplianceTab>(SnapshotLifecycle.Async);
    };

    /// <summary>How this leaf registers <see cref="ComplianceTab"/>.</summary>
    protected abstract ProjectionLifecycle Lifecycle { get; }

    protected override Action<ComplianceStoreConfig> Configuration => Lifecycle switch
    {
        ProjectionLifecycle.Inline => _inlineConfiguration,
        ProjectionLifecycle.Live => _liveConfiguration,
        ProjectionLifecycle.Async => _asyncConfiguration,
        _ => throw new ArgumentOutOfRangeException(nameof(Lifecycle), Lifecycle, null)
    };

    /// <summary>False where the store cannot hold this leaf's lifecycle at all.</summary>
    protected virtual bool LifecycleSupported => true;

    /// <summary>The reason <see cref="LifecycleSupported"/> is false.</summary>
    protected virtual string LifecycleSkipReason => string.Empty;

    public override async ValueTask InitializeAsync()
    {
        // See FetchForWritingComplianceBase: never build a store with a lifecycle it cannot hold.
        if (LifecycleSupported)
        {
            await base.InitializeAsync().ConfigureAwait(false);
        }
        else
        {
            await theFixture.InitializeAsync().ConfigureAwait(false);
        }
    }

    protected void SkipUnlessSupported() => Assert.SkipUnless(LifecycleSupported, LifecycleSkipReason);

    protected new void SkipUnlessSupported(FetchStyle style)
    {
        SkipUnlessSupported();
        base.SkipUnlessSupported(style);
    }

    protected async Task<Guid> aTabAsync(params object[] extra)
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        var events = new object[] { new TabOpened("Ada") };
        if (extra.Length > 0)
        {
            events = [.. events, .. extra];
        }

        EventsFor(session).StartStream<ComplianceTab>(streamId, events);
        await SaveChangesAsync(session);

        return streamId;
    }

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_latest_returns_the_current_aggregate(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await aTabAsync(new DrinkOrdered(4), new DrinkOrdered(6));

        await using var session = OpenSession();
        var tab = await FetchLatestAsync<ComplianceTab>(session, streamId, style);

        tab.ShouldNotBeNull();
        tab.Customer.ShouldBe("Ada");
        tab.Total.ShouldBe(10);
    }

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_latest_for_an_unknown_stream_is_null(FetchStyle style)
    {
        SkipUnlessSupported(style);

        await using var session = OpenSession();
        var tab = await FetchLatestAsync<ComplianceTab>(session, Guid.NewGuid(), style);

        tab.ShouldBeNull();
    }

    /// <summary>
    /// The documented command-handler shape: <c>FetchForWriting</c>, append to the handle, save,
    /// then <c>FetchLatest</c> on the <em>same</em> session. Both products special-case this
    /// sequence, and the risk it carries is a stale read — the aggregate loaded for writing is
    /// still in the session, and returning that pre-append instance would be silently wrong.
    /// </summary>
    /// <remarks>
    /// What this deliberately does NOT assert is visibility of <em>unsaved</em> events. Neither
    /// product promises that, and neither delivers it: Marten's own test for this path saves before
    /// reading back. Two earlier drafts of this test asserted the stronger claim — first through a
    /// bare <c>Append</c>, then through the write handle — and both were wrong about the contract
    /// rather than finding a bug. Recorded here so the next reader does not re-litigate it.
    /// </remarks>
    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_latest_after_fetch_for_writing_and_save_is_not_stale(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await aTabAsync(new DrinkOrdered(4));

        await using var session = OpenSession();

        var stream = await EventsFor(session).FetchForWriting<ComplianceTab>(streamId, Cancellation);
        stream.Aggregate.ShouldNotBeNull();
        stream.Aggregate.Total.ShouldBe(4);

        stream.AppendOne(new DrinkOrdered(6));
        await SaveChangesAsync(session);

        var tab = await FetchLatestAsync<ComplianceTab>(session, streamId, style);

        tab.ShouldNotBeNull();
        tab.Total.ShouldBe(10);
    }

    /// <summary>
    /// The same command-handler shape on a stream the write handle created: the session saw no
    /// aggregate at all when it fetched, and must not answer from that.
    /// </summary>
    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_latest_after_fetch_for_writing_a_new_stream_and_save_is_not_stale(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = Guid.NewGuid();

        await using var session = OpenSession();

        var stream = await EventsFor(session).FetchForWriting<ComplianceTab>(streamId, Cancellation);
        stream.Aggregate.ShouldBeNull();

        stream.AppendMany(new TabOpened("Ada"), new DrinkOrdered(4), new DrinkOrdered(6));
        await SaveChangesAsync(session);

        var tab = await FetchLatestAsync<ComplianceTab>(session, streamId, style);

        tab.ShouldNotBeNull();
        tab.Customer.ShouldBe("Ada");
        tab.Total.ShouldBe(10);
    }

    [Fact]
    public async Task fetch_latest_agrees_with_a_live_fold_of_the_same_stream()
    {
        SkipUnlessSupported();

        var streamId = await aTabAsync(new DrinkOrdered(4), new DrinkOrdered(6));

        await using var session = OpenSession();
        var fetched = await EventsFor(session).FetchLatest<ComplianceTab>(streamId, Cancellation);
        var folded = await EventsFor(session).AggregateStreamAsync<ComplianceTab>(streamId, token: Cancellation);

        fetched.ShouldNotBeNull();
        folded.ShouldNotBeNull();
        folded.Total.ShouldBe(fetched.Total);
        folded.Customer.ShouldBe(fetched.Customer);
    }

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_latest_reflects_a_later_append(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await aTabAsync(new DrinkOrdered(4));

        await using (var writer = OpenSession())
        {
            EventsFor(writer).Append(streamId, new DrinkOrdered(6), new TabClosed());
            await SaveChangesAsync(writer);
        }

        await using var session = OpenSession();
        var tab = await FetchLatestAsync<ComplianceTab>(session, streamId, style);

        tab.ShouldNotBeNull();
        tab.Total.ShouldBe(10);
        tab.Closed.ShouldBeTrue();
    }

    /// <summary>
    /// Several fetches in one batch each get their own stream's answer, including one for a stream that
    /// does not exist: a handler that reads one result set too many or too few shifts every answer after it.
    /// </summary>
    [Fact]
    public async Task one_batch_answers_fetch_latest_for_several_streams()
    {
        SkipUnlessSupported(FetchStyle.Batched);

        var first = await aTabAsync(new DrinkOrdered(4));
        var missing = Guid.NewGuid();
        var second = await aTabAsync(new DrinkOrdered(6), new TabClosed());

        await using var session = OpenSession();
        var batch = CreateBatch(session);
        var firstTab = batch.FetchLatest<ComplianceTab>(first);
        var missingTab = batch.FetchLatest<ComplianceTab>(missing);
        var secondTab = batch.FetchLatest<ComplianceTab>(second);
        await batch.Execute(Cancellation);

        (await firstTab)!.Total.ShouldBe(4);
        (await missingTab).ShouldBeNull();
        (await secondTab)!.Closed.ShouldBeTrue();
        (await secondTab)!.Total.ShouldBe(6);
    }

    [Fact]
    public async Task project_latest_agrees_with_fetch_latest()
    {
        SkipUnlessSupported();

        var streamId = await aTabAsync(new DrinkOrdered(4), new DrinkOrdered(6));

        await using var session = OpenSession();
        var fetched = await EventsFor(session).FetchLatest<ComplianceTab>(streamId, Cancellation);
        var projected = await EventsFor(session).ProjectLatest<ComplianceTab>(streamId, Cancellation);

        fetched.ShouldNotBeNull();
        projected.ShouldNotBeNull();
        projected.Total.ShouldBe(fetched.Total);
        projected.Closed.ShouldBe(fetched.Closed);
    }

    /// <summary>
    /// The one thing that separates <c>ProjectLatest</c> from <c>FetchLatest</c>: events appended to
    /// the session but not yet committed are folded in.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Note the deliberate contrast with
    /// <see cref="fetch_latest_after_fetch_for_writing_and_save_is_not_stale"/>, whose remarks record
    /// that <c>FetchLatest</c> does <em>not</em> promise uncommitted visibility. <c>ProjectLatest</c>
    /// does, in both products, and that promise is what makes it usable inside a decider that wants
    /// to see the effect of what it has already decided. Without a fact here, the two entry points
    /// are indistinguishable from a compliance suite's point of view —
    /// <see cref="project_latest_agrees_with_fetch_latest"/> is satisfied by a store that simply
    /// aliases one to the other.
    /// </para>
    /// <para>
    /// Nothing is saved: the assertion runs against a session holding pending events, and the store
    /// must not have persisted anything to answer it.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task project_latest_includes_events_pending_in_the_session()
    {
        SkipUnlessSupported();

        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream<ComplianceTab>(streamId,
            new TabOpened("Ada"), new DrinkOrdered(4), new DrinkOrdered(6));

        var tab = await EventsFor(session).ProjectLatest<ComplianceTab>(streamId, Cancellation);

        tab.ShouldNotBeNull();
        tab.Customer.ShouldBe("Ada");
        tab.Total.ShouldBe(10);
    }

    /// <remarks>
    /// On the live leaf this is the fold of pending events on top of a live fold rather than on top of a
    /// persisted document. Both products get one of the two paths right more easily than the other,
    /// which is why the suite used to carry a separate live-store copy of this fact.
    /// </remarks>
    [Fact]
    public async Task project_latest_merges_committed_and_pending_events()
    {
        SkipUnlessSupported();

        var streamId = await aTabAsync(new DrinkOrdered(4));

        await using var session = OpenSession();
        EventsFor(session).Append(streamId, new DrinkOrdered(6), new TabClosed());

        var tab = await EventsFor(session).ProjectLatest<ComplianceTab>(streamId, Cancellation);

        tab.ShouldNotBeNull();
        tab.Customer.ShouldBe("Ada");
        tab.Total.ShouldBe(10);
        tab.Closed.ShouldBeTrue();

        // Still pending: the merge is a read-side fold, not an early commit.
        await using var other = OpenSession();
        var persisted = await EventsFor(other).FetchStreamStateAsync(streamId, Cancellation);
        persisted.ShouldNotBeNull();
        persisted.Version.ShouldBe(2);
    }

    /// <summary>
    /// <c>no_pending_events_behaves_like_fetch_latest</c> — the same fact both products carry
    /// verbatim. The merge must not cost correctness when there is nothing to merge.
    /// </summary>
    [Fact]
    public async Task project_latest_with_no_pending_events_behaves_like_fetch_latest()
    {
        SkipUnlessSupported();

        var streamId = await aTabAsync(new DrinkOrdered(4), new DrinkOrdered(6));

        await using var session = OpenSession();

        var fromProjectLatest = await EventsFor(session).ProjectLatest<ComplianceTab>(streamId, Cancellation);
        var fromFetchLatest = await EventsFor(session).FetchLatest<ComplianceTab>(streamId, Cancellation);

        fromProjectLatest.ShouldNotBeNull();
        fromFetchLatest.ShouldNotBeNull();
        fromProjectLatest.Customer.ShouldBe(fromFetchLatest.Customer);
        fromProjectLatest.Total.ShouldBe(fromFetchLatest.Total);
        fromProjectLatest.Closed.ShouldBe(fromFetchLatest.Closed);
    }

    [Fact]
    public async Task project_latest_for_an_unknown_stream_with_nothing_pending_is_null()
    {
        SkipUnlessSupported();

        await using var session = OpenSession();
        var tab = await EventsFor(session).ProjectLatest<ComplianceTab>(Guid.NewGuid(), Cancellation);

        tab.ShouldBeNull();
    }
}

/// <summary>
/// <c>FetchLatest</c> over an <b>inline</b> snapshot: the suite's original shape, under its original name,
/// so a store's existing enrollment keeps meaning what it meant. See
/// <see cref="FetchLatestComplianceBase{TFixture,TOperations,TQuerySession}"/>.
/// </summary>
public abstract class FetchLatestCompliance<TFixture, TOperations, TQuerySession>
    : FetchLatestComplianceBase<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    protected override ProjectionLifecycle Lifecycle => ProjectionLifecycle.Inline;
}

/// <summary>
/// <c>FetchLatest</c> over a <b>live</b> aggregate, registered nowhere, so every answer is a fold of the
/// stream. Replaces the two "with no snapshot registered" facts the inline suite used to rebuild its store
/// for. See <see cref="FetchLatestComplianceBase{TFixture,TOperations,TQuerySession}"/>.
/// </summary>
public abstract class LiveFetchLatestCompliance<TFixture, TOperations, TQuerySession>
    : FetchLatestComplianceBase<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    protected override ProjectionLifecycle Lifecycle => ProjectionLifecycle.Live;
}

/// <summary>
/// <c>FetchLatest</c> over an <b>async</b> snapshot. Runs every fact of
/// <see cref="FetchLatestComplianceBase{TFixture,TOperations,TQuerySession}"/> with no daemon running, so the
/// snapshot does not exist, plus the facts below with the daemon caught up and then left behind.
/// </summary>
/// <remarks>
/// <para>
/// <c>FetchLatest</c> on an async aggregate is the persisted snapshot plus the events the daemon has not
/// applied yet. That is two reads where an inline aggregate needs one, which is why the batched form has
/// facts of its own here: the handler reads more than one result set out of the batch's shared reader, and
/// every item after it depends on it stopping in the right place.
/// </para>
/// </remarks>
[RequiresCapability("SupportsAsyncDaemon")]
public abstract class AsyncFetchLatestCompliance<TFixture, TOperations, TQuerySession>
    : FetchLatestComplianceBase<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    protected override ProjectionLifecycle Lifecycle => ProjectionLifecycle.Async;

    protected override bool LifecycleSupported => theFixture.SupportsAsyncDaemon;

    protected override string LifecycleSkipReason => "This event store cannot run the async daemon here.";

    /// <summary>Run the daemon until the snapshot has caught up with every committed event, then stop it.</summary>
    private async Task catchUpAsync()
    {
        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await StopDaemonAsync();
    }

    private async Task<ComplianceTab?> snapshotAsync(Guid streamId)
    {
        await using var session = OpenSession();
        return await LoadDocumentAsync<ComplianceTab>(session, streamId);
    }

    /// <summary>A tab whose snapshot the daemon wrote at version 2 and whose stream has since moved to 4.</summary>
    private async Task<Guid> aTabTheDaemonIsBehindOnAsync()
    {
        var streamId = await aTabAsync(new DrinkOrdered(4));
        await catchUpAsync();

        await using (var writer = OpenSession())
        {
            EventsFor(writer).Append(streamId, new DrinkOrdered(6), new TabClosed());
            await SaveChangesAsync(writer);
        }

        var snapshot = await snapshotAsync(streamId);
        snapshot.ShouldNotBeNull();
        snapshot.Total.ShouldBe(4);
        snapshot.Closed.ShouldBeFalse();

        return streamId;
    }

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_latest_an_async_aggregate_the_daemon_has_caught_up(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await aTabAsync(new DrinkOrdered(4), new DrinkOrdered(6));
        await catchUpAsync();
        (await snapshotAsync(streamId))!.Total.ShouldBe(10);

        await using var session = OpenSession();
        var tab = await FetchLatestAsync<ComplianceTab>(session, streamId, style);

        tab.ShouldNotBeNull();
        tab.Customer.ShouldBe("Ada");
        tab.Total.ShouldBe(10);
    }

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_latest_an_async_aggregate_the_daemon_has_not_caught_up(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await aTabTheDaemonIsBehindOnAsync();

        await using var session = OpenSession();
        var tab = await FetchLatestAsync<ComplianceTab>(session, streamId, style);

        tab.ShouldNotBeNull();
        tab.Customer.ShouldBe("Ada");
        tab.Total.ShouldBe(10);
        tab.Closed.ShouldBeTrue();
    }

    /// <summary>
    /// The shape Marten's own suite pins: the async fetch first in its batch, other reads after it. Each of
    /// them still gets its own answer.
    /// </summary>
    [Fact]
    public async Task a_batched_fetch_latest_on_an_async_aggregate_first_in_its_batch()
    {
        SkipUnlessSupported(FetchStyle.Batched);

        var behind = await aTabTheDaemonIsBehindOnAsync();
        var other = await aTabAsync(new DrinkOrdered(1));

        await using var session = OpenSession();
        var batch = CreateBatch(session);
        var behindTab = batch.FetchLatest<ComplianceTab>(behind);
        var otherTab = batch.FetchLatest<ComplianceTab>(other);
        var missingTab = batch.FetchLatest<ComplianceTab>(Guid.NewGuid());
        await batch.Execute(Cancellation);

        (await behindTab)!.Total.ShouldBe(10);
        (await behindTab)!.Closed.ShouldBeTrue();
        (await otherTab)!.Total.ShouldBe(1);
        (await missingTab).ShouldBeNull();
    }

    /// <summary>
    /// The same batch the other way round: other reads before the async fetch. Nothing in the contract
    /// says the async fetch has to come first, so where it sits must not change any answer.
    /// </summary>
    [Fact]
    public async Task a_batched_fetch_latest_on_an_async_aggregate_after_other_items_in_its_batch()
    {
        SkipUnlessSupported(FetchStyle.Batched);

        var behind = await aTabTheDaemonIsBehindOnAsync();
        var other = await aTabAsync(new DrinkOrdered(1));

        await using var session = OpenSession();
        var batch = CreateBatch(session);
        var missingTab = batch.FetchLatest<ComplianceTab>(Guid.NewGuid());
        var otherTab = batch.FetchLatest<ComplianceTab>(other);
        var behindTab = batch.FetchLatest<ComplianceTab>(behind);
        await batch.Execute(Cancellation);

        (await missingTab).ShouldBeNull();
        (await otherTab)!.Total.ShouldBe(1);
        (await behindTab)!.Total.ShouldBe(10);
        (await behindTab)!.Closed.ShouldBeTrue();
    }

    /// <summary>
    /// <c>ProjectLatest</c> folds pending events on top of a snapshot that is itself behind: three layers,
    /// the snapshot, the committed tail the daemon has not applied, and the session's own events.
    /// </summary>
    [Fact]
    public async Task project_latest_on_an_async_aggregate_the_daemon_has_not_caught_up()
    {
        SkipUnlessSupported();

        var streamId = await aTabAsync(new DrinkOrdered(4));
        await catchUpAsync();

        await using (var writer = OpenSession())
        {
            EventsFor(writer).Append(streamId, new DrinkOrdered(6));
            await SaveChangesAsync(writer);
        }

        await using var session = OpenSession();
        EventsFor(session).Append(streamId, new DrinkOrdered(5), new TabClosed());

        var tab = await EventsFor(session).ProjectLatest<ComplianceTab>(streamId, Cancellation);

        tab.ShouldNotBeNull();
        tab.Total.ShouldBe(15);
        tab.Closed.ShouldBeTrue();
    }
}
