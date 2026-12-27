using System;
using System.Threading;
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
/// What the FetchLatest facts read off a tab, whichever identity keys it.
/// </summary>
public interface IComplianceTab
{
    string Customer { get; }
    decimal Total { get; }
    bool Closed { get; }
}

/// <summary>
/// Registered as an inline snapshot, an async snapshot or as nothing at all, one per leaf of the
/// suite, so the same aggregate is read back every way it can be stored.
/// </summary>
public partial class ComplianceTab : IComplianceTab
{
    public Guid Id { get; set; }
    public string Customer { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public bool Closed { get; set; }

    public static ComplianceTab Create(TabOpened e) => new() { Customer = e.Customer };

    public void Apply(DrinkOrdered e) => Total += e.Price;

    public void Apply(TabClosed _) => Closed = true;
}

/// <summary>
/// <see cref="ComplianceTab"/> on a string-keyed store: the same folding, keyed by the stream's key.
/// </summary>
public partial class StringComplianceTab : IComplianceTab
{
    public string Id { get; set; } = string.Empty;
    public string Customer { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public bool Closed { get; set; }

    public static StringComplianceTab Create(TabOpened e) => new() { Customer = e.Customer };

    public void Apply(DrinkOrdered e) => Total += e.Price;

    public void Apply(TabClosed _) => Closed = true;
}

public record SessionCounterStarted;

public record SessionCounterBumped;

/// <summary>An event whose <c>Apply</c> hands back a new instance with the same count: the aggregate is replaced.</summary>
public record SessionCounterReplaced;

/// <summary>
/// The counter the repeated-read facts of <see cref="FetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}" />
/// count with (jasperfx#1525), as a mutable class. Mutable is the shape a store double counts most easily: a fold onto
/// the instance the session already holds changes that instance for every later read.
/// </summary>
public partial class MutableSessionCounter
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public static MutableSessionCounter Create(SessionCounterStarted _) => new();

    public void Apply(SessionCounterBumped _) => Count++;

    public MutableSessionCounter Apply(SessionCounterReplaced _) => new() { Id = Id, Count = Count };
}

/// <summary><see cref="MutableSessionCounter" /> on a string-keyed store.</summary>
public partial class StringMutableSessionCounter
{
    public string Id { get; set; } = string.Empty;
    public int Count { get; set; }

    public static StringMutableSessionCounter Create(SessionCounterStarted _) => new();

    public void Apply(SessionCounterBumped _) => Count++;

    public StringMutableSessionCounter Apply(SessionCounterReplaced _) => new() { Id = Id, Count = Count };
}

/// <summary>The counter as an immutable record, every <c>Apply</c> returning a new instance.</summary>
public partial record ImmutableSessionCounter(Guid Id, int Count)
{
    public static ImmutableSessionCounter Create(IEvent<SessionCounterStarted> e) => new(e.StreamId, 0);

    public ImmutableSessionCounter Apply(SessionCounterBumped _) => this with { Count = Count + 1 };

    public ImmutableSessionCounter Apply(SessionCounterReplaced _) => this with { };
}

/// <summary><see cref="ImmutableSessionCounter" /> on a string-keyed store.</summary>
public partial record StringImmutableSessionCounter(string Id, int Count)
{
    public static StringImmutableSessionCounter Create(IEvent<SessionCounterStarted> e) => new(e.StreamKey!, 0);

    public StringImmutableSessionCounter Apply(SessionCounterBumped _) => this with { Count = Count + 1 };

    public StringImmutableSessionCounter Apply(SessionCounterReplaced _) => this with { };
}

/// <summary>Which counter a repeated-read fact of jasperfx#1525 counts with.</summary>
public enum ComplianceAggregateShape
{
    /// <summary><see cref="MutableSessionCounter" />, or its string-keyed twin.</summary>
    Mutable,

    /// <summary><see cref="ImmutableSessionCounter" />, or its string-keyed twin.</summary>
    Immutable
}

/// <summary>The session a repeated-read fact of jasperfx#1525 reads in.</summary>
public enum ComplianceSessionKind
{
    /// <summary>The fixture's <c>OpenSession()</c>.</summary>
    Lightweight,

    /// <summary>
    /// The fixture's <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.OpenIdentitySession" />, gated by
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsIdentitySessions" />.
    /// </summary>
    Identity
}

#endregion

/// <summary>
/// <c>FetchLatest</c> and <c>ProjectLatest</c> — the "give me the current aggregate, and do not
/// make me care how it is stored" entry points — for one aggregate lifecycle and one stream identity.
/// </summary>
/// <typeparam name="TTab">
/// <see cref="ComplianceTab"/> on a Guid-keyed store, <see cref="StringComplianceTab"/> on a string-keyed one.
/// The store's <see cref="StreamIdentity"/> follows the type of the tab's <c>Id</c>.
/// </typeparam>
/// <remarks>
/// <para>
/// The behaviour worth pinning is that the answer does not depend on the projection lifecycle. A
/// caller that switches an aggregate from Live to Inline to Async should see identical state; only the
/// persistence timing changes. So every fact here runs once per lifecycle and stream identity
/// (jasperfx#1466), through six leaf suites a store enrolls separately:
/// <see cref="FetchLatestCompliance{TFixture,TOperations,TQuerySession}"/> (an inline snapshot, the suite's
/// original shape), <see cref="LiveFetchLatestCompliance{TFixture,TOperations,TQuerySession}"/> (registered
/// nowhere) and <see cref="AsyncFetchLatestCompliance{TFixture,TOperations,TQuerySession}"/> (a snapshot the
/// daemon writes, which may be behind), each with a <c>StringKeyed</c> twin on a
/// <see cref="StreamIdentity.AsString"/> store. The facts that only an async aggregate has live on
/// <see cref="AsyncFetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}"/>, and the
/// <c>FetchLatest</c> facts are theories over <see cref="FetchStyle"/>, so each also runs batched.
/// </para>
/// <para>
/// The other half is that <c>ProjectLatest</c> must fold events appended in the current, still
/// uncommitted session on top of whatever is persisted. That is the property that makes it safe
/// inside a command handler, and it is easy to lose when a store optimises the snapshot read.
/// </para>
/// </remarks>
public abstract partial class FetchLatestComplianceBase<TFixture, TOperations, TQuerySession, TTab>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
    where TTab : class, IComplianceTab
{
    private static readonly StreamIdentity _identity =
        typeof(TTab).GetProperty("Id")?.PropertyType == typeof(string)
            ? StreamIdentity.AsString
            : StreamIdentity.AsGuid;

    private static readonly Action<ComplianceStoreConfig> _inlineConfiguration = configure(ProjectionLifecycle.Inline);
    private static readonly Action<ComplianceStoreConfig> _liveConfiguration = configure(ProjectionLifecycle.Live);
    private static readonly Action<ComplianceStoreConfig> _asyncConfiguration = configure(ProjectionLifecycle.Async);

    private static Action<ComplianceStoreConfig> configure(ProjectionLifecycle lifecycle) => config =>
    {
        var suffix = (lifecycle switch
        {
            ProjectionLifecycle.Live => "_live",
            ProjectionLifecycle.Async => "_async",
            _ => ""
        }) + (_identity == StreamIdentity.AsString ? "_string" : "");

        config.SchemaName = "compliance_fetch_latest" + suffix;

        if (_identity == StreamIdentity.AsString)
        {
            config.StreamIdentity = StreamIdentity.AsString;
        }

        switch (lifecycle)
        {
            case ProjectionLifecycle.Inline:
                config.Snapshot<TTab>(SnapshotLifecycle.Inline);
                break;
            case ProjectionLifecycle.Async:
                config.Snapshot<TTab>(SnapshotLifecycle.Async);
                break;
            default:
                config.AddEventType<TabOpened>();
                config.AddEventType<DrinkOrdered>();
                config.AddEventType<TabClosed>();
                break;
        }

        // jasperfx#1525: the repeated-read counters, registered the same way as the tab
        if (_identity == StreamIdentity.AsString)
        {
            registerCounter<StringMutableSessionCounter>(config, lifecycle);
            registerCounter<StringImmutableSessionCounter>(config, lifecycle);
        }
        else
        {
            registerCounter<MutableSessionCounter>(config, lifecycle);
            registerCounter<ImmutableSessionCounter>(config, lifecycle);
        }

        if (lifecycle == ProjectionLifecycle.Live)
        {
            config.AddEventType<SessionCounterStarted>();
            config.AddEventType<SessionCounterBumped>();
            config.AddEventType<SessionCounterReplaced>();
        }

        // jasperfx#1524: the ProjectLatestForCommit trace, registered the same way as the tab, and the event metadata it
        // copies, so the facts can tell what the call stamped from what the commit did
        if (_identity == StreamIdentity.AsString)
        {
            registerCounter<StringComplianceCommitTrace>(config, lifecycle);
        }
        else
        {
            registerCounter<ComplianceCommitTrace>(config, lifecycle);
        }

        if (lifecycle == ProjectionLifecycle.Live)
        {
            config.AddEventType<CommitTraceOpened>();
            config.AddEventType<CommitTraceScanned>();
        }

        config.EnableCorrelationTracking = true;
        config.EnableUserNameTracking = true;
    };

    private static void registerCounter<TCounter>(ComplianceStoreConfig config, ProjectionLifecycle lifecycle)
        where TCounter : notnull
    {
        switch (lifecycle)
        {
            case ProjectionLifecycle.Inline:
                config.Snapshot<TCounter>(SnapshotLifecycle.Inline);
                break;
            case ProjectionLifecycle.Async:
                config.Snapshot<TCounter>(SnapshotLifecycle.Async);
                break;
        }
    }

    /// <summary>How this leaf registers <typeparamref name="TTab"/>.</summary>
    protected abstract ProjectionLifecycle Lifecycle { get; }

    /// <summary>The store's stream identity, from the type of <typeparamref name="TTab"/>'s <c>Id</c>.</summary>
    protected StreamIdentity Identity => _identity;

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

    /// <summary>A new stream identity of the store's kind.</summary>
    protected object newStreamId() => ComplianceStreams.NewKey(Identity, "tab");

    protected async Task<object> aTabAsync(params object[] extra)
    {
        var streamId = newStreamId();

        await using var session = OpenSession();
        var events = new object[] { new TabOpened("Ada") };
        if (extra.Length > 0)
        {
            events = [.. events, .. extra];
        }

        ComplianceStreams.StartStream<TTab>(EventsFor(session), streamId, events);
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
        var tab = await FetchLatestAsync<TTab>(session, streamId, style);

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
        var tab = await FetchLatestAsync<TTab>(session, newStreamId(), style);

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

        var stream = await ComplianceStreams.FetchForWriting<TTab>(EventsFor(session), streamId, Cancellation);
        stream.Aggregate.ShouldNotBeNull();
        stream.Aggregate.Total.ShouldBe(4);

        stream.AppendOne(new DrinkOrdered(6));
        await SaveChangesAsync(session);

        var tab = await FetchLatestAsync<TTab>(session, streamId, style);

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

        var streamId = newStreamId();

        await using var session = OpenSession();

        var stream = await ComplianceStreams.FetchForWriting<TTab>(EventsFor(session), streamId, Cancellation);
        stream.Aggregate.ShouldBeNull();

        stream.AppendMany(new TabOpened("Ada"), new DrinkOrdered(4), new DrinkOrdered(6));
        await SaveChangesAsync(session);

        var tab = await FetchLatestAsync<TTab>(session, streamId, style);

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
        var fetched = await ComplianceStreams.FetchLatest<TTab>(EventsFor(session), streamId, Cancellation);
        var folded = await ComplianceStreams.AggregateStream<TTab>(EventsFor(session), streamId, Cancellation);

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
            ComplianceStreams.Append(EventsFor(writer), streamId, new DrinkOrdered(6), new TabClosed());
            await SaveChangesAsync(writer);
        }

        await using var session = OpenSession();
        var tab = await FetchLatestAsync<TTab>(session, streamId, style);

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
        var missing = newStreamId();
        var second = await aTabAsync(new DrinkOrdered(6), new TabClosed());

        await using var session = OpenSession();
        var batch = CreateBatch(session);
        var firstTab = ComplianceStreams.FetchLatest<TTab>(batch, first);
        var missingTab = ComplianceStreams.FetchLatest<TTab>(batch, missing);
        var secondTab = ComplianceStreams.FetchLatest<TTab>(batch, second);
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
        var fetched = await ComplianceStreams.FetchLatest<TTab>(EventsFor(session), streamId, Cancellation);
        var projected = await ComplianceStreams.ProjectLatest<TTab>(EventsFor(session), streamId, Cancellation);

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

        var streamId = newStreamId();

        await using var session = OpenSession();
        ComplianceStreams.StartStream<TTab>(EventsFor(session), streamId,
            new object[] { new TabOpened("Ada"), new DrinkOrdered(4), new DrinkOrdered(6) });

        var tab = await ComplianceStreams.ProjectLatest<TTab>(EventsFor(session), streamId, Cancellation);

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
        ComplianceStreams.Append(EventsFor(session), streamId, new DrinkOrdered(6), new TabClosed());

        var tab = await ComplianceStreams.ProjectLatest<TTab>(EventsFor(session), streamId, Cancellation);

        tab.ShouldNotBeNull();
        tab.Customer.ShouldBe("Ada");
        tab.Total.ShouldBe(10);
        tab.Closed.ShouldBeTrue();

        // Still pending: the merge is a read-side fold, not an early commit.
        await using var other = OpenSession();
        var persisted = await ComplianceStreams.FetchStreamState(EventsFor(other), streamId, Cancellation);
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

        var fromProjectLatest = await ComplianceStreams.ProjectLatest<TTab>(EventsFor(session), streamId, Cancellation);
        var fromFetchLatest = await ComplianceStreams.FetchLatest<TTab>(EventsFor(session), streamId, Cancellation);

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
        var tab = await ComplianceStreams.ProjectLatest<TTab>(EventsFor(session), newStreamId(), Cancellation);

        tab.ShouldBeNull();
    }

    #region Reading again in the session that fetched for writing (jasperfx#1525)

    /// <summary>
    /// The counter type and its reads, picked by shape and by this leaf's stream identity, so one fact body runs over
    /// all four counter types.
    /// </summary>
    private abstract class CounterReads
    {
        public abstract void StartStream(IEventStoreOperations events, object key, params object[] data);

        public abstract Task<IEventStream<object>> FetchForWritingAsync(IEventStoreOperations events, object key,
            CancellationToken token);

        public abstract Task<int?> FetchLatestAsync(IEventStoreOperations events, object key, CancellationToken token);

        public abstract Task<int?> ProjectLatestAsync(IEventStoreOperations events, object key, CancellationToken token);

        public abstract Task<int?> AggregateStreamAsync(IEventStoreOperations events, object key,
            CancellationToken token);

        public abstract int CountOf(object aggregate);
    }

    private sealed class CounterReads<TCounter> : CounterReads where TCounter : class
    {
        private readonly Func<TCounter, int> _count;

        public CounterReads(Func<TCounter, int> count) => _count = count;

        public override void StartStream(IEventStoreOperations events, object key, params object[] data)
            => ComplianceStreams.StartStream<TCounter>(events, key, data);

        public override async Task<IEventStream<object>> FetchForWritingAsync(IEventStoreOperations events, object key,
            CancellationToken token)
            => await ComplianceStreams.FetchForWriting<TCounter>(events, key, token).ConfigureAwait(false);

        public override async Task<int?> FetchLatestAsync(IEventStoreOperations events, object key,
            CancellationToken token)
            => countOrNull(await ComplianceStreams.FetchLatest<TCounter>(events, key, token).ConfigureAwait(false));

        public override async Task<int?> ProjectLatestAsync(IEventStoreOperations events, object key,
            CancellationToken token)
            => countOrNull(await ComplianceStreams.ProjectLatest<TCounter>(events, key, token).ConfigureAwait(false));

        public override async Task<int?> AggregateStreamAsync(IEventStoreOperations events, object key,
            CancellationToken token)
            => countOrNull(await ComplianceStreams.AggregateStream<TCounter>(events, key, token).ConfigureAwait(false));

        public override int CountOf(object aggregate) => _count((TCounter)aggregate);

        private int? countOrNull(TCounter? counter) => counter == null ? null : _count(counter);
    }

    private CounterReads readsFor(ComplianceAggregateShape shape) => (shape, Identity) switch
    {
        (ComplianceAggregateShape.Mutable, StreamIdentity.AsString) =>
            new CounterReads<StringMutableSessionCounter>(x => x.Count),
        (ComplianceAggregateShape.Mutable, _) => new CounterReads<MutableSessionCounter>(x => x.Count),
        (_, StreamIdentity.AsString) => new CounterReads<StringImmutableSessionCounter>(x => x.Count),
        _ => new CounterReads<ImmutableSessionCounter>(x => x.Count)
    };

    /// <summary>The session a fact reads in. Skips the fact when the store has no identity session.</summary>
    private TOperations openSession(ComplianceSessionKind kind)
    {
        if (kind == ComplianceSessionKind.Lightweight)
        {
            return OpenSession();
        }

        Assert.SkipUnless(theFixture.SupportsIdentitySessions, "This event store has no identity-map session.");
        return theFixture.OpenIdentitySession();
    }

    /// <summary>A counter committed as started and bumped once, so its count is 1.</summary>
    private async Task<(CounterReads Reads, object StreamId)> aCounterCountedOnceAsync(ComplianceAggregateShape shape,
        ComplianceSessionKind kind)
    {
        SkipUnlessSupported();
        if (kind == ComplianceSessionKind.Identity)
        {
            Assert.SkipUnless(theFixture.SupportsIdentitySessions, "This event store has no identity-map session.");
        }

        var reads = readsFor(shape);
        var streamId = ComplianceStreams.NewKey(Identity, "counter");

        await using var session = OpenSession();
        reads.StartStream(EventsFor(session), streamId, new SessionCounterStarted(), new SessionCounterBumped());
        await SaveChangesAsync(session);

        return (reads, streamId);
    }

    /// <summary>
    /// marten#6104: <c>ProjectLatest</c> after <c>FetchForWriting</c> and an append in the same session applied the
    /// appended event twice, once onto the aggregate the write handle had left in the session and once more on top.
    /// </summary>
    [Theory]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Identity)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Identity)]
    public async Task project_latest_applies_the_appended_event_once(ComplianceAggregateShape shape,
        ComplianceSessionKind kind)
    {
        var (reads, streamId) = await aCounterCountedOnceAsync(shape, kind);

        await using var session = openSession(kind);
        var stream = await reads.FetchForWritingAsync(EventsFor(session), streamId, Cancellation);
        reads.CountOf(stream.Aggregate!).ShouldBe(1);
        stream.AppendOne(new SessionCounterBumped());

        (await reads.ProjectLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(2);

        // The fold is the read's own: the write handle still holds what was committed.
        reads.CountOf(stream.Aggregate!).ShouldBe(1);
    }

    [Theory]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Identity)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Identity)]
    public async Task project_latest_answers_the_same_when_called_twice(ComplianceAggregateShape shape,
        ComplianceSessionKind kind)
    {
        var (reads, streamId) = await aCounterCountedOnceAsync(shape, kind);

        await using var session = openSession(kind);
        var stream = await reads.FetchForWritingAsync(EventsFor(session), streamId, Cancellation);
        stream.AppendOne(new SessionCounterBumped());

        (await reads.ProjectLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(2);
        (await reads.ProjectLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(2);
    }

    /// <remarks>
    /// What <c>FetchLatest</c> answers before the commit is deliberately not pinned, as
    /// <see cref="fetch_latest_after_fetch_for_writing_and_save_is_not_stale" /> records. What is pinned is that the
    /// two reads do not feed each other: <c>ProjectLatest</c> applies the pending event once after a
    /// <c>FetchLatest</c>, and <c>FetchLatest</c> answers the same after a <c>ProjectLatest</c> as before it.
    /// </remarks>
    [Theory]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Identity)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Identity)]
    public async Task project_latest_after_fetch_latest_applies_the_appended_event_once(
        ComplianceAggregateShape shape, ComplianceSessionKind kind)
    {
        var (reads, streamId) = await aCounterCountedOnceAsync(shape, kind);

        await using var session = openSession(kind);
        var stream = await reads.FetchForWritingAsync(EventsFor(session), streamId, Cancellation);
        stream.AppendOne(new SessionCounterBumped());

        var before = await reads.FetchLatestAsync(EventsFor(session), streamId, Cancellation);

        (await reads.ProjectLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(2);
        (await reads.FetchLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(before);
    }

    [Theory]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Identity)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Identity)]
    public async Task committing_after_project_latest_leaves_the_aggregate_counted_once(
        ComplianceAggregateShape shape, ComplianceSessionKind kind)
    {
        var (reads, streamId) = await aCounterCountedOnceAsync(shape, kind);

        await using (var session = openSession(kind))
        {
            var stream = await reads.FetchForWritingAsync(EventsFor(session), streamId, Cancellation);
            stream.AppendOne(new SessionCounterBumped());

            await reads.ProjectLatestAsync(EventsFor(session), streamId, Cancellation);
            await SaveChangesAsync(session);

            (await reads.FetchLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(2);
        }

        // A fresh session: on an inline leaf this is the stored snapshot, which a commit that folded the pending event
        // onto ProjectLatest's answer would have stored as 3.
        await using var reader = OpenSession();
        (await reads.FetchLatestAsync(EventsFor(reader), streamId, Cancellation)).ShouldBe(2);
        (await reads.AggregateStreamAsync(EventsFor(reader), streamId, Cancellation)).ShouldBe(2);
    }

    /// <summary>
    /// polecat#1094 and marten#6106: <c>FetchLatest</c> after <c>FetchForWriting</c> and a commit in the same session
    /// answered the aggregate as the fetch loaded it, without the committed event. <c>ProjectLatest</c> has to agree.
    /// </summary>
    [Theory]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Identity)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Identity)]
    public async Task reads_after_the_commit_include_the_committed_event(ComplianceAggregateShape shape,
        ComplianceSessionKind kind)
    {
        var (reads, streamId) = await aCounterCountedOnceAsync(shape, kind);

        await using var session = openSession(kind);
        var stream = await reads.FetchForWritingAsync(EventsFor(session), streamId, Cancellation);
        stream.AppendOne(new SessionCounterBumped());
        await SaveChangesAsync(session);

        (await reads.FetchLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(2);
        (await reads.FetchLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(2);
        (await reads.ProjectLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(2);
    }

    [Theory]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Identity)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Identity)]
    public async Task fetch_latest_answers_the_same_twice_when_an_event_replaces_the_aggregate(
        ComplianceAggregateShape shape, ComplianceSessionKind kind)
    {
        var (reads, streamId) = await aCounterCountedOnceAsync(shape, kind);

        await using var session = openSession(kind);
        var stream = await reads.FetchForWritingAsync(EventsFor(session), streamId, Cancellation);
        stream.AppendMany(new SessionCounterBumped(), new SessionCounterReplaced());
        await SaveChangesAsync(session);

        (await reads.FetchLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(2);
        (await reads.FetchLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(2);
    }

    [Theory]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Lightweight)]
    [InlineData(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Identity)]
    [InlineData(ComplianceAggregateShape.Immutable, ComplianceSessionKind.Identity)]
    public async Task project_latest_applies_an_event_appended_after_the_commit(ComplianceAggregateShape shape,
        ComplianceSessionKind kind)
    {
        var (reads, streamId) = await aCounterCountedOnceAsync(shape, kind);

        await using var session = openSession(kind);
        var stream = await reads.FetchForWritingAsync(EventsFor(session), streamId, Cancellation);
        stream.AppendOne(new SessionCounterBumped());
        await SaveChangesAsync(session);

        ComplianceStreams.Append(EventsFor(session), streamId, new SessionCounterBumped());

        (await reads.ProjectLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(3);
    }

    /// <summary>
    /// polecat#1135: in an identity session that already tracks an inline aggregate's document, <c>ProjectLatest</c>
    /// must not fold the pending events onto the tracked instance, or the inline projection's load at commit hands that
    /// instance back and folds them a second time.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task project_latest_in_an_identity_session_does_not_fold_onto_the_tracked_document(bool loadFirst)
    {
        Assert.SkipUnless(Lifecycle == ProjectionLifecycle.Inline, "Only an inline aggregate has a document to track.");
        var (reads, streamId) =
            await aCounterCountedOnceAsync(ComplianceAggregateShape.Mutable, ComplianceSessionKind.Identity);

        await using (var session = openSession(ComplianceSessionKind.Identity))
        {
            object? tracked = null;
            if (loadFirst)
            {
                tracked = Identity == StreamIdentity.AsString
                    ? await LoadDocumentAsync<StringMutableSessionCounter>(session, streamId)
                    : await LoadDocumentAsync<MutableSessionCounter>(session, streamId);
                reads.CountOf(tracked.ShouldNotBeNull()).ShouldBe(1);
            }

            var stream = await reads.FetchForWritingAsync(EventsFor(session), streamId, Cancellation);
            stream.AppendOne(new SessionCounterBumped());

            (await reads.ProjectLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(2);

            if (tracked != null)
            {
                reads.CountOf(tracked).ShouldBe(1, "ProjectLatest folded the pending event onto the tracked document");
            }

            // And a second read in the same session does not find its own earlier fold
            (await reads.ProjectLatestAsync(EventsFor(session), streamId, Cancellation)).ShouldBe(2);

            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        (await reads.FetchLatestAsync(EventsFor(reader), streamId, Cancellation)).ShouldBe(2);
        (await reads.AggregateStreamAsync(EventsFor(reader), streamId, Cancellation)).ShouldBe(2);
    }

    #endregion
}

/// <summary>
/// The facts only an <b>async</b> snapshot has. Runs every fact of
/// <see cref="FetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}"/> with no daemon running,
/// so the snapshot does not exist, plus the facts below with the daemon caught up and then left behind.
/// Enrolled through <see cref="AsyncFetchLatestCompliance{TFixture,TOperations,TQuerySession}"/> and
/// <see cref="StringKeyedAsyncFetchLatestCompliance{TFixture,TOperations,TQuerySession}"/>.
/// </summary>
/// <remarks>
/// <para>
/// <c>FetchLatest</c> on an async aggregate is the persisted snapshot plus the events the daemon has not
/// applied yet. That is two reads where an inline aggregate needs one, which is why the batched form has
/// facts of its own here: the handler reads more than one result set out of the batch's shared reader, and
/// every item after it depends on it stopping in the right place.
/// </para>
/// </remarks>
public abstract partial class AsyncFetchLatestComplianceBase<TFixture, TOperations, TQuerySession, TTab>
    : FetchLatestComplianceBase<TFixture, TOperations, TQuerySession, TTab>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
    where TTab : class, IComplianceTab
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

    private async Task<TTab?> snapshotAsync(object streamId)
    {
        await using var session = OpenSession();
        return await LoadDocumentAsync<TTab>(session, streamId);
    }

    /// <summary>A tab whose snapshot the daemon wrote at version 2 and whose stream has since moved to 4.</summary>
    private async Task<object> aTabTheDaemonIsBehindOnAsync()
    {
        var streamId = await aTabAsync(new DrinkOrdered(4));
        await catchUpAsync();

        await using (var writer = OpenSession())
        {
            ComplianceStreams.Append(EventsFor(writer), streamId, new DrinkOrdered(6), new TabClosed());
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
        var tab = await FetchLatestAsync<TTab>(session, streamId, style);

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
        var tab = await FetchLatestAsync<TTab>(session, streamId, style);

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
        var behindTab = ComplianceStreams.FetchLatest<TTab>(batch, behind);
        var otherTab = ComplianceStreams.FetchLatest<TTab>(batch, other);
        var missingTab = ComplianceStreams.FetchLatest<TTab>(batch, newStreamId());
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
        var missingTab = ComplianceStreams.FetchLatest<TTab>(batch, newStreamId());
        var otherTab = ComplianceStreams.FetchLatest<TTab>(batch, other);
        var behindTab = ComplianceStreams.FetchLatest<TTab>(batch, behind);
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
            ComplianceStreams.Append(EventsFor(writer), streamId, new DrinkOrdered(6));
            await SaveChangesAsync(writer);
        }

        await using var session = OpenSession();
        ComplianceStreams.Append(EventsFor(session), streamId, new DrinkOrdered(5), new TabClosed());

        var tab = await ComplianceStreams.ProjectLatest<TTab>(EventsFor(session), streamId, Cancellation);

        tab.ShouldNotBeNull();
        tab.Total.ShouldBe(15);
        tab.Closed.ShouldBeTrue();
    }

    /// <summary>
    /// marten#6145: <c>ProjectLatest</c> on an async aggregate must leave the snapshot to the daemon (jasperfx#1525). A
    /// store that wrote its fold as the snapshot would have the daemon apply the same events to it again.
    /// </summary>
    [Fact]
    public async Task project_latest_on_an_async_aggregate_leaves_the_snapshot_to_the_daemon()
    {
        SkipUnlessSupported();

        var streamId = await aTabAsync(new DrinkOrdered(4), new DrinkOrdered(6));
        await catchUpAsync();

        await using (var session = OpenSession())
        {
            var stream = await ComplianceStreams.FetchForWriting<TTab>(EventsFor(session), streamId, Cancellation);
            stream.AppendOne(new DrinkOrdered(5));

            var projected = await ComplianceStreams.ProjectLatest<TTab>(EventsFor(session), streamId, Cancellation);
            projected.ShouldNotBeNull();
            projected.Total.ShouldBe(15);

            await SaveChangesAsync(session);
        }

        await catchUpAsync();

        (await snapshotAsync(streamId)).ShouldNotBeNull().Total.ShouldBe(15);

        await using var reader = OpenSession();
        (await ComplianceStreams.AggregateStream<TTab>(EventsFor(reader), streamId, Cancellation))
            .ShouldNotBeNull().Total.ShouldBe(15);
    }
}

/// <summary>
/// <c>FetchLatest</c> over an <b>inline</b> snapshot on a Guid-keyed store: the suite's original shape, under
/// its original name, so a store's existing enrollment keeps meaning what it meant. See
/// <see cref="FetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}"/>.
/// </summary>
public abstract class FetchLatestCompliance<TFixture, TOperations, TQuerySession>
    : FetchLatestComplianceBase<TFixture, TOperations, TQuerySession, ComplianceTab>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    protected override ProjectionLifecycle Lifecycle => ProjectionLifecycle.Inline;
}

/// <summary>
/// <c>FetchLatest</c> over a <b>live</b> aggregate on a Guid-keyed store, registered nowhere, so every answer
/// is a fold of the stream. Replaces the two "with no snapshot registered" facts the inline suite used to
/// rebuild its store for. See <see cref="FetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}"/>.
/// </summary>
public abstract class LiveFetchLatestCompliance<TFixture, TOperations, TQuerySession>
    : FetchLatestComplianceBase<TFixture, TOperations, TQuerySession, ComplianceTab>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    protected override ProjectionLifecycle Lifecycle => ProjectionLifecycle.Live;
}

/// <summary>
/// <c>FetchLatest</c> over an <b>async</b> snapshot on a Guid-keyed store. See
/// <see cref="AsyncFetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}"/>.
/// </summary>
[RequiresCapability("SupportsAsyncDaemon")]
public abstract class AsyncFetchLatestCompliance<TFixture, TOperations, TQuerySession>
    : AsyncFetchLatestComplianceBase<TFixture, TOperations, TQuerySession, ComplianceTab>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations;

/// <summary>
/// <c>FetchLatest</c> over an <b>inline</b> snapshot on a <b>string-keyed</b> store
/// (<see cref="StreamIdentity.AsString"/>). See
/// <see cref="FetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}"/>.
/// </summary>
public abstract class StringKeyedFetchLatestCompliance<TFixture, TOperations, TQuerySession>
    : FetchLatestComplianceBase<TFixture, TOperations, TQuerySession, StringComplianceTab>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    protected override ProjectionLifecycle Lifecycle => ProjectionLifecycle.Inline;
}

/// <summary>
/// <c>FetchLatest</c> over a <b>live</b> aggregate on a <b>string-keyed</b> store. See
/// <see cref="FetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}"/>.
/// </summary>
public abstract class StringKeyedLiveFetchLatestCompliance<TFixture, TOperations, TQuerySession>
    : FetchLatestComplianceBase<TFixture, TOperations, TQuerySession, StringComplianceTab>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    protected override ProjectionLifecycle Lifecycle => ProjectionLifecycle.Live;
}

/// <summary>
/// <c>FetchLatest</c> over an <b>async</b> snapshot on a <b>string-keyed</b> store. See
/// <see cref="AsyncFetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}"/>.
/// </summary>
[RequiresCapability("SupportsAsyncDaemon")]
public abstract class StringKeyedAsyncFetchLatestCompliance<TFixture, TOperations, TQuerySession>
    : AsyncFetchLatestComplianceBase<TFixture, TOperations, TQuerySession, StringComplianceTab>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations;
