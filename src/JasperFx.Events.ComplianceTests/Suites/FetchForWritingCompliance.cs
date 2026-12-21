using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Fetch-for-writing events and aggregate

public record AccountOpened(string Owner);

public record MoneyDeposited(decimal Amount);

public record MoneyWithdrawn(decimal Amount);

/// <summary>
/// What the fetch-for-writing facts read off an account, whichever identity keys it.
/// </summary>
public interface IComplianceAccount
{
    string Owner { get; }
    decimal Balance { get; }
}

/// <summary>
/// A deliberately plain self-aggregating type. The point of this suite is the write handle and its
/// concurrency semantics, not the aggregation conventions, which
/// <see cref="SelfAggregatingEvolveCompliance{TFixture,TOperations,TQuerySession}"/> already covers.
/// </summary>
public partial class ComplianceAccount : IComplianceAccount
{
    public Guid Id { get; set; }
    public string Owner { get; set; } = string.Empty;
    public decimal Balance { get; set; }

    public static ComplianceAccount Create(AccountOpened e) => new() { Owner = e.Owner };

    public void Apply(MoneyDeposited e) => Balance += e.Amount;

    public void Apply(MoneyWithdrawn e) => Balance -= e.Amount;
}

/// <summary>
/// <see cref="ComplianceAccount"/> on a string-keyed store: the same folding, keyed by the stream's key.
/// </summary>
public partial class StringComplianceAccount : IComplianceAccount
{
    public string Id { get; set; } = string.Empty;
    public string Owner { get; set; } = string.Empty;
    public decimal Balance { get; set; }

    public static StringComplianceAccount Create(AccountOpened e) => new() { Owner = e.Owner };

    public void Apply(MoneyDeposited e) => Balance += e.Amount;

    public void Apply(MoneyWithdrawn e) => Balance -= e.Amount;
}

#endregion

/// <summary>
/// The write handle contract — <c>FetchForWriting</c>, <c>FetchForExclusiveWriting</c>,
/// <c>WriteToAggregate</c>, <c>AppendOptimistic</c>/<c>AppendExclusive</c> and version-checked
/// <c>Append</c> — plus the concurrency failures all of them share, for one aggregate lifecycle and one
/// stream identity.
/// </summary>
/// <typeparam name="TAccount">
/// <see cref="ComplianceAccount"/> on a Guid-keyed store, <see cref="StringComplianceAccount"/> on a
/// string-keyed one. The store's <see cref="StreamIdentity"/> follows the type of the account's <c>Id</c>.
/// </typeparam>
/// <remarks>
/// <para>
/// <b>The matrix (jasperfx#1466).</b> Every fact here runs once per cell, through six leaf suites a store
/// enrolls separately:
/// <list type="table">
/// <listheader><term>Lifecycle</term><description>Guid-keyed / string-keyed</description></listheader>
/// <item><term>Inline</term><description>
/// <see cref="FetchForWritingCompliance{TFixture,TOperations,TQuerySession}"/> (the suite's original shape) /
/// <see cref="StringKeyedFetchForWritingCompliance{TFixture,TOperations,TQuerySession}"/></description></item>
/// <item><term>Live</term><description>
/// <see cref="LiveFetchForWritingCompliance{TFixture,TOperations,TQuerySession}"/> /
/// <see cref="StringKeyedLiveFetchForWritingCompliance{TFixture,TOperations,TQuerySession}"/></description></item>
/// <item><term>Async</term><description>
/// <see cref="AsyncFetchForWritingCompliance{TFixture,TOperations,TQuerySession}"/> /
/// <see cref="StringKeyedAsyncFetchForWritingCompliance{TFixture,TOperations,TQuerySession}"/></description></item>
/// </list>
/// The write handle has to behave the same in every cell: each lifecycle is a different fetch plan in every
/// store, the async one reads a snapshot that may be behind the stream, and a string key is a different
/// column and a different set of overloads all the way down. Stream identity is a store-level setting, so it
/// is a fixture like the lifecycle, not theory data. The facts that only an async aggregate has live on
/// <see cref="AsyncFetchForWritingComplianceBase{TFixture,TOperations,TQuerySession,TAccount}"/>. The fetch
/// facts are theories over <see cref="FetchStyle"/>, so each also runs as a batched query.
/// </para>
/// <para>
/// Every entry point here is declared on <see cref="IEventStoreOperations"/>, with a <c>Guid</c> and a
/// <c>string</c> overload side by side, and <see cref="ComplianceStreams"/> calls the one the key needs. The
/// failure type is shared too: <see cref="EventStreamUnexpectedMaxEventIdException"/> derives from JasperFx's
/// <see cref="ConcurrencyException"/> and both products throw it. So the suite needs no fixture member of its
/// own, and no exception abstraction.
/// </para>
/// <para>
/// The concurrency assertions deliberately wrap the whole fetch-append-save sequence and assert the
/// shared <see cref="ConcurrencyException"/> base rather than the exact derived type or the exact
/// call that throws. A store is free to detect the conflict eagerly at fetch time or late at commit
/// time — that is an implementation choice, not a behavioral contract, and pinning it would encode
/// one product's timing as the standard.
/// </para>
/// <para>
/// Not here: a second <c>FetchForExclusiveWriting</c> of a locked stream. The stores disagree on what it
/// should do, and that is a design difference rather than a gap: Marten and Polecat refuse it at once with a
/// <c>StreamLockedException</c>, while Fisher's second writer waits its turn on SQLite's single write lock
/// and fails only past the busy timeout.
/// </para>
/// </remarks>
public abstract class FetchForWritingComplianceBase<TFixture, TOperations, TQuerySession, TAccount>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
    where TAccount : class, IComplianceAccount
{
    private static readonly StreamIdentity _identity =
        typeof(TAccount).GetProperty("Id")?.PropertyType == typeof(string)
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

        config.SchemaName = "compliance_fetch_writing" + suffix;

        if (_identity == StreamIdentity.AsString)
        {
            config.StreamIdentity = StreamIdentity.AsString;
        }

        switch (lifecycle)
        {
            case ProjectionLifecycle.Inline:
                config.Snapshot<TAccount>(SnapshotLifecycle.Inline);
                break;
            case ProjectionLifecycle.Async:
                config.Snapshot<TAccount>(SnapshotLifecycle.Async);
                break;
            default:
                config.AddEventType<AccountOpened>();
                config.AddEventType<MoneyDeposited>();
                config.AddEventType<MoneyWithdrawn>();
                break;
        }
    };

    /// <summary>How this leaf registers <typeparamref name="TAccount"/>.</summary>
    protected abstract ProjectionLifecycle Lifecycle { get; }

    /// <summary>The store's stream identity, from the type of <typeparamref name="TAccount"/>'s <c>Id</c>.</summary>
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
        // A store that cannot hold the lifecycle must not be asked to build a store with it: the facts skip,
        // and they skip from their own bodies, where xUnit can see it.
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
    protected object newStreamId() => ComplianceStreams.NewKey(Identity, "account");

    protected async Task<object> anOpenAccountAsync(params object[] events)
    {
        var streamId = newStreamId();

        await using var session = OpenSession();
        var all = new List<object> { new AccountOpened("Hilda") };
        all.AddRange(events);
        ComplianceStreams.StartStream<TAccount>(EventsFor(session), streamId, all);
        await SaveChangesAsync(session);

        return streamId;
    }

    protected Task<StreamState?> streamStateAsync(TOperations session, object streamId)
        => ComplianceStreams.FetchStreamState(EventsFor(session), streamId, Cancellation);

    /// <summary>
    /// The account as committed. An inline snapshot is read back as the persisted document, which is the
    /// point of one; a live or async aggregate as a fold of the stream, since no fact here waits for a daemon
    /// unless it says so.
    /// </summary>
    protected async Task<TAccount?> committedAccountAsync(TOperations session, object streamId)
        => Lifecycle == ProjectionLifecycle.Inline
            ? await LoadDocumentAsync<TAccount>(session, streamId)
            : await ComplianceStreams.AggregateStream<TAccount>(EventsFor(session), streamId, Cancellation);

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_for_writing_a_stream_that_does_not_exist_yet(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = newStreamId();

        await using var session = OpenSession();
        var stream = await FetchForWritingAsync<TAccount>(session, streamId, style);

        stream.Aggregate.ShouldBeNull();
        ComplianceStreams.IdentityOf(stream, Identity).ShouldBe(streamId);

        // Zero, not null. Both products report a not-yet-existing stream as version 0, and the
        // XML docs on IEventStream<T> used to claim null -- this suite is what caught that.
        stream.StartingVersion.ShouldBe(0);
        stream.CurrentVersion.ShouldBe(0);

        stream.AppendOne(new AccountOpened("Hilda"));
        await SaveChangesAsync(session);

        var account = await committedAccountAsync(session, streamId);
        account.ShouldNotBeNull();
        account.Owner.ShouldBe("Hilda");
    }

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_for_writing_an_existing_stream_returns_current_state_and_version(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100), new MoneyDeposited(50));

        await using var session = OpenSession();
        var stream = await FetchForWritingAsync<TAccount>(session, streamId, style);

        stream.Aggregate.ShouldNotBeNull();
        stream.Aggregate.Balance.ShouldBe(150);
        stream.StartingVersion.ShouldBe(3);
        stream.CurrentVersion.ShouldBe(3);
    }

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task appending_to_the_handle_advances_current_version_but_not_starting_version(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));

        await using var session = OpenSession();
        var stream = await FetchForWritingAsync<TAccount>(session, streamId, style);

        stream.AppendOne(new MoneyDeposited(25));
        stream.AppendMany(new MoneyWithdrawn(5), new MoneyWithdrawn(10));

        stream.StartingVersion.ShouldBe(2);
        stream.CurrentVersion.ShouldBe(5);
        stream.Events.Count.ShouldBe(3);

        await SaveChangesAsync(session);

        var state = await streamStateAsync(session, streamId);
        state.ShouldNotBeNull();
        state.Version.ShouldBe(5);
    }

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_for_writing_with_a_matching_expected_version_commits(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));

        await using var session = OpenSession();
        var stream = await FetchForWritingAsync<TAccount>(session, streamId, style, 2);

        stream.Aggregate.ShouldNotBeNull();
        stream.Aggregate.Balance.ShouldBe(100);

        stream.AppendOne(new MoneyDeposited(1));
        await SaveChangesAsync(session);

        var account = await committedAccountAsync(session, streamId);
        account.ShouldNotBeNull();
        account.Balance.ShouldBe(101);
    }

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_for_writing_with_a_stale_expected_version_fails(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100), new MoneyDeposited(50));

        await ShouldFailWithAsync<ConcurrencyException>(async () =>
        {
            await using var session = OpenSession();

            // The stream is at version 3, so 2 is a stale read. Whether the store rejects this at
            // fetch time or at commit time is deliberately not pinned.
            var stream = await FetchForWritingAsync<TAccount>(session, streamId, style, 2);
            stream.AppendOne(new MoneyDeposited(1));
            await SaveChangesAsync(session);
        });
    }

    [Fact]
    public async Task appending_with_a_stale_expected_version_fails()
    {
        SkipUnlessSupported();

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));

        await ShouldFailWithAsync<ConcurrencyException>(async () =>
        {
            await using var session = OpenSession();
            ComplianceStreams.Append(EventsFor(session), streamId, 99L, new MoneyDeposited(1));
            await SaveChangesAsync(session);
        });
    }

    /// <summary>
    /// A stream the session already started through a write handle cannot be started again: the second
    /// start collides, and the first one's events stand.
    /// </summary>
    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task starting_a_stream_a_write_handle_already_created_collides(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = newStreamId();

        await using var session = OpenSession();
        var stream = await FetchForWritingAsync<TAccount>(session, streamId, style);
        stream.AppendOne(new AccountOpened("Hilda"));
        stream.AppendMany(new MoneyDeposited(100), new MoneyWithdrawn(30));
        await SaveChangesAsync(session);

        await ShouldFailWithAsync(ComplianceExceptionKind.ExistingStreamIdCollision, async () =>
        {
            await using var second = OpenSession();
            ComplianceStreams.StartStream<TAccount>(EventsFor(second), streamId,
                new object[] { new AccountOpened("Gunnar") });
            await SaveChangesAsync(second);
        });

        await using var reader = OpenSession();
        var account = await committedAccountAsync(reader, streamId);
        account.ShouldNotBeNull();
        account.Owner.ShouldBe("Hilda");
        account.Balance.ShouldBe(70);
    }

    /// <summary>
    /// Fetching a stream that does not exist yet twice in one session hands out two handles over the same
    /// pending stream, not two new streams: both handles' events and a plain append land on it once.
    /// </summary>
    [Fact]
    public async Task fetching_a_new_stream_for_writing_twice_in_one_session_writes_one_stream()
    {
        SkipUnlessSupported();

        var streamId = newStreamId();

        await using (var session = OpenSession())
        {
            var first = await ComplianceStreams.FetchForWriting<TAccount>(EventsFor(session), streamId, Cancellation);
            var second = await ComplianceStreams.FetchForWriting<TAccount>(EventsFor(session), streamId, Cancellation);
            second.CurrentVersion.ShouldBe(0);

            first.AppendOne(new AccountOpened("Hilda"));
            ComplianceStreams.Append(EventsFor(session), streamId, new MoneyDeposited(10));
            second.AppendOne(new MoneyDeposited(5));

            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        var state = await streamStateAsync(reader, streamId);
        state.ShouldNotBeNull();
        state.Version.ShouldBe(3);

        var account = await committedAccountAsync(reader, streamId);
        account.ShouldNotBeNull();
        account.Owner.ShouldBe("Hilda");
        account.Balance.ShouldBe(15);
    }

    [Fact]
    public async Task fetch_many_for_writing_returns_one_handle_per_id_in_order()
    {
        SkipUnlessSupported();

        var rich = await anOpenAccountAsync(new MoneyDeposited(100), new MoneyDeposited(50));
        var missing = newStreamId();
        var poor = await anOpenAccountAsync(new MoneyWithdrawn(5));

        await using var session = OpenSession();
        var streams = await ComplianceStreams.FetchManyForWriting<TAccount>(EventsFor(session),
            new[] { rich, missing, poor }, Identity, Cancellation);

        // In the order asked for, so a caller can zip the result against its ids (jasperfx#930).
        streams.Select(x => ComplianceStreams.IdentityOf(x, Identity)).ShouldBe(new[] { rich, missing, poor });

        streams[0].Aggregate.ShouldNotBeNull();
        streams[0].Aggregate!.Balance.ShouldBe(150);
        streams[0].StartingVersion.ShouldBe(3);

        // A stream that does not exist yet is a handle at version 0, exactly as FetchForWriting has it.
        streams[1].Aggregate.ShouldBeNull();
        streams[1].StartingVersion.ShouldBe(0);

        streams[2].Aggregate.ShouldNotBeNull();
        streams[2].Aggregate!.Balance.ShouldBe(-5);
        streams[2].StartingVersion.ShouldBe(2);
    }

    [Fact]
    public async Task fetch_many_for_writing_commits_appends_to_every_handle()
    {
        SkipUnlessSupported();

        var first = await anOpenAccountAsync(new MoneyDeposited(10));
        var brandNew = newStreamId();

        await using (var session = OpenSession())
        {
            var streams = await ComplianceStreams.FetchManyForWriting<TAccount>(EventsFor(session),
                new[] { first, brandNew }, Identity, Cancellation);

            streams[0].AppendOne(new MoneyDeposited(1));
            streams[1].AppendOne(new AccountOpened("Gunnar"));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        (await committedAccountAsync(reader, first))!.Balance.ShouldBe(11);
        (await committedAccountAsync(reader, brandNew))!.Owner.ShouldBe("Gunnar");
    }

    /// <remarks>
    /// The point of fetching many for writing rather than reading many: every handle keeps its own
    /// starting version, so a concurrent write to any one of the streams still fails the commit.
    /// </remarks>
    [Fact]
    public async Task fetch_many_for_writing_guards_each_stream_on_its_own_version()
    {
        SkipUnlessSupported();

        var untouched = await anOpenAccountAsync(new MoneyDeposited(100));
        var contended = await anOpenAccountAsync(new MoneyDeposited(100));

        await using var session = OpenSession();
        var streams = await ComplianceStreams.FetchManyForWriting<TAccount>(EventsFor(session),
            new[] { untouched, contended }, Identity, Cancellation);

        await using (var rival = OpenSession())
        {
            var stream = await ComplianceStreams.FetchForWriting<TAccount>(EventsFor(rival), contended, Cancellation);
            stream.AppendOne(new MoneyDeposited(10));
            await SaveChangesAsync(rival);
        }

        streams[0].AppendOne(new MoneyDeposited(1));
        streams[1].AppendOne(new MoneyDeposited(20));
        await ShouldFailWithAsync<ConcurrencyException>(() => SaveChangesAsync(session));

        await using var reader = OpenSession();
        (await committedAccountAsync(reader, contended))!.Balance.ShouldBe(110);
    }

    [Fact]
    public async Task fetch_many_for_writing_rejects_a_repeated_id()
    {
        SkipUnlessSupported();

        var streamId = await anOpenAccountAsync();

        await using var session = OpenSession();
        await Should.ThrowAsync<ArgumentException>(() => ComplianceStreams.FetchManyForWriting<TAccount>(
            EventsFor(session), new[] { streamId, streamId }, Identity, Cancellation));
    }

    [Fact]
    public async Task fetch_many_for_writing_with_no_ids_returns_no_handles()
    {
        SkipUnlessSupported();

        await using var session = OpenSession();
        var streams = await ComplianceStreams.FetchManyForWriting<TAccount>(EventsFor(session),
            Array.Empty<object>(), Identity, Cancellation);

        streams.ShouldBeEmpty();
    }

    /// <remarks>
    /// Also the "matching version at fetch, stale by the time of the save" case: the loser's expected
    /// version was right when it fetched.
    /// </remarks>
    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task two_writers_racing_on_the_same_starting_version_lose_the_second_write(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));

        await using var first = OpenSession();
        await using var second = OpenSession();

        var firstStream = await FetchForWritingAsync<TAccount>(first, streamId, style, 2);
        var secondStream = await FetchForWritingAsync<TAccount>(second, streamId, style, 2);

        firstStream.AppendOne(new MoneyDeposited(10));
        await SaveChangesAsync(first);

        secondStream.AppendOne(new MoneyDeposited(20));
        await ShouldFailWithAsync<ConcurrencyException>(() => SaveChangesAsync(second));

        // The winner's write stands, the loser's does not.
        await using var reader = OpenSession();
        var account = await committedAccountAsync(reader, streamId);
        account.ShouldNotBeNull();
        account.Balance.ShouldBe(110);
    }

    /// <summary>
    /// The same race without an expected version: the write handle still remembers the version it read,
    /// and a write committed behind its back fails its save.
    /// </summary>
    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task a_write_committed_behind_a_handle_fails_its_save(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));

        await using var session = OpenSession();
        var stream = await FetchForWritingAsync<TAccount>(session, streamId, style);
        stream.AppendOne(new MoneyWithdrawn(40));

        await using (var other = OpenSession())
        {
            ComplianceStreams.Append(EventsFor(other), streamId, new MoneyDeposited(1));
            await SaveChangesAsync(other);
        }

        await ShouldFailWithAsync<ConcurrencyException>(() => SaveChangesAsync(session));

        await using var reader = OpenSession();
        (await committedAccountAsync(reader, streamId))!.Balance.ShouldBe(101);
    }

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_for_exclusive_writing_returns_the_same_state_and_commits(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));

        await using var session = OpenSession();
        var stream = await FetchForExclusiveWritingAsync<TAccount>(session, streamId, style);

        stream.Aggregate.ShouldNotBeNull();
        stream.Aggregate.Balance.ShouldBe(100);
        stream.StartingVersion.ShouldBe(2);

        stream.AppendOne(new MoneyDeposited(5));
        await SaveChangesAsync(session);

        var account = await committedAccountAsync(session, streamId);
        account.ShouldNotBeNull();
        account.Balance.ShouldBe(105);
    }

    [Fact]
    public async Task write_to_aggregate_with_the_action_overload()
    {
        SkipUnlessSupported();

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));

        await using var session = OpenSession();
        await ComplianceStreams.WriteToAggregate<TAccount>(EventsFor(session), streamId,
            stream =>
            {
                stream.Aggregate.ShouldNotBeNull();
                stream.Aggregate.Balance.ShouldBe(100);
                stream.AppendOne(new MoneyWithdrawn(40));
            }, Cancellation);

        await using var reader = OpenSession();
        var account = await committedAccountAsync(reader, streamId);
        account.ShouldNotBeNull();
        account.Balance.ShouldBe(60);
    }

    [Fact]
    public async Task write_to_aggregate_with_the_async_overload()
    {
        SkipUnlessSupported();

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));

        await using var session = OpenSession();
        await ComplianceStreams.WriteToAggregate<TAccount>(EventsFor(session), streamId,
            async stream =>
            {
                await Task.Yield();
                stream.AppendOne(new MoneyDeposited(11));
            }, Cancellation);

        await using var reader = OpenSession();
        var account = await committedAccountAsync(reader, streamId);
        account.ShouldNotBeNull();
        account.Balance.ShouldBe(111);
    }

    [Fact]
    public async Task write_to_aggregate_with_a_stale_expected_version_fails()
    {
        SkipUnlessSupported();

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));

        await ShouldFailWithAsync<ConcurrencyException>(async () =>
        {
            await using var session = OpenSession();
            await ComplianceStreams.WriteToAggregate<TAccount>(EventsFor(session), streamId, 99,
                stream => stream.AppendOne(new MoneyDeposited(1)), Cancellation);
        });
    }

    // jasperfx#1047: nothing pinned what this argument means, so Marten and Polecat could read it as the
    // version after the append and Fisher as the version before, and every suite passed.
    [Fact]
    public async Task an_appends_expected_version_is_the_version_after_the_append()
    {
        SkipUnlessSupported();

        var streamId = await anOpenAccountAsync();

        await using var session = OpenSession();
        ComplianceStreams.Append(EventsFor(session), streamId, 3L, new MoneyDeposited(1), new MoneyDeposited(2));
        await SaveChangesAsync(session);

        var state = await streamStateAsync(session, streamId);
        state.ShouldNotBeNull();
        state.Version.ShouldBe(3);
    }

    [Fact]
    public async Task an_append_is_refused_when_the_stream_is_already_at_the_expected_version()
    {
        SkipUnlessSupported();

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));

        await using var session = OpenSession();
        ComplianceStreams.Append(EventsFor(session), streamId, 2L, new MoneyDeposited(1));

        await ShouldFailWithAsync<ConcurrencyException>(() => SaveChangesAsync(session));
    }

    [Fact]
    public async Task an_append_refuses_an_expected_version_below_its_own_event_count()
    {
        SkipUnlessSupported();

        var streamId = await anOpenAccountAsync();

        await using var session = OpenSession();

        Should.Throw<ArgumentOutOfRangeException>(() =>
            ComplianceStreams.Append(EventsFor(session), streamId, 1L, new MoneyDeposited(1), new MoneyDeposited(2)));
    }

    [Fact]
    public async Task append_optimistic_against_an_existing_stream()
    {
        SkipUnlessSupported();

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));

        await using var session = OpenSession();
        await ComplianceStreams.AppendOptimistic(EventsFor(session), streamId, Cancellation, new MoneyDeposited(7));
        await SaveChangesAsync(session);

        var state = await streamStateAsync(session, streamId);
        state.ShouldNotBeNull();
        state.Version.ShouldBe(3);
    }

    [Fact]
    public async Task append_exclusive_against_an_existing_stream()
    {
        SkipUnlessSupported();

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));

        await using var session = OpenSession();
        await ComplianceStreams.AppendExclusive(EventsFor(session), streamId, Cancellation, new MoneyDeposited(3));
        await SaveChangesAsync(session);

        var state = await streamStateAsync(session, streamId);
        state.ShouldNotBeNull();
        state.Version.ShouldBe(3);
    }
}

/// <summary>
/// The facts only an <b>async</b> snapshot has: the daemon caught up, and the daemon left behind. Runs every
/// fact of <see cref="FetchForWritingComplianceBase{TFixture,TOperations,TQuerySession,TAccount}"/> with no
/// daemon running too, so the snapshot does not exist. Enrolled through
/// <see cref="AsyncFetchForWritingCompliance{TFixture,TOperations,TQuerySession}"/> and
/// <see cref="StringKeyedAsyncFetchForWritingCompliance{TFixture,TOperations,TQuerySession}"/>.
/// </summary>
/// <remarks>
/// The handle's answer must not depend on how far the daemon got. Only the persisted snapshot is allowed
/// to lag: the aggregate on the handle is the snapshot plus every event the daemon has not applied yet,
/// and its starting version is the stream's, not the snapshot's.
/// </remarks>
public abstract class AsyncFetchForWritingComplianceBase<TFixture, TOperations, TQuerySession, TAccount>
    : FetchForWritingComplianceBase<TFixture, TOperations, TQuerySession, TAccount>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
    where TAccount : class, IComplianceAccount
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

    private async Task<TAccount?> snapshotAsync(object streamId)
    {
        await using var session = OpenSession();
        return await LoadDocumentAsync<TAccount>(session, streamId);
    }

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_for_writing_an_async_aggregate_the_daemon_has_caught_up(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100), new MoneyDeposited(50));
        await catchUpAsync();
        (await snapshotAsync(streamId))!.Balance.ShouldBe(150);

        // With no expected version first, then with the stream's own: the same answer either way.
        await using (var unversionedSession = OpenSession())
        {
            var unversioned = await FetchForWritingAsync<TAccount>(unversionedSession, streamId, style);
            unversioned.Aggregate.ShouldNotBeNull();
            unversioned.Aggregate.Balance.ShouldBe(150);
            unversioned.StartingVersion.ShouldBe(3);
        }

        await using (var session = OpenSession())
        {
            var stream = await FetchForWritingAsync<TAccount>(session, streamId, style, 3);

            stream.Aggregate.ShouldNotBeNull();
            stream.Aggregate.Balance.ShouldBe(150);
            stream.StartingVersion.ShouldBe(3);
            stream.CurrentVersion.ShouldBe(3);

            stream.AppendOne(new MoneyWithdrawn(20));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        (await streamStateAsync(reader, streamId))!.Version.ShouldBe(4);
        (await committedAccountAsync(reader, streamId))!.Balance.ShouldBe(130);
    }

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_for_writing_an_async_aggregate_the_daemon_has_not_caught_up(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));
        await catchUpAsync();

        // Behind the daemon's back: the snapshot stays at version 2 while the stream moves to 4.
        await using (var writer = OpenSession())
        {
            ComplianceStreams.Append(EventsFor(writer), streamId, new MoneyDeposited(50), new MoneyWithdrawn(30));
            await SaveChangesAsync(writer);
        }

        (await snapshotAsync(streamId))!.Balance.ShouldBe(100);

        await using (var session = OpenSession())
        {
            var stream = await FetchForWritingAsync<TAccount>(session, streamId, style);

            stream.Aggregate.ShouldNotBeNull();
            stream.Aggregate.Balance.ShouldBe(120);
            stream.StartingVersion.ShouldBe(4);
            stream.CurrentVersion.ShouldBe(4);

            stream.AppendOne(new MoneyDeposited(1));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        (await streamStateAsync(reader, streamId))!.Version.ShouldBe(5);
        (await committedAccountAsync(reader, streamId))!.Balance.ShouldBe(121);
    }

    /// <summary>
    /// An expected version is checked against the stream, never against a snapshot that is behind it: the
    /// stream's real version passes, and the snapshot's version is stale.
    /// </summary>
    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task an_expected_version_on_an_async_aggregate_is_the_streams_not_the_snapshots(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));
        await catchUpAsync();

        await using (var writer = OpenSession())
        {
            ComplianceStreams.Append(EventsFor(writer), streamId, new MoneyDeposited(50));
            await SaveChangesAsync(writer);
        }

        await using (var session = OpenSession())
        {
            var stream = await FetchForWritingAsync<TAccount>(session, streamId, style, 3);
            stream.Aggregate!.Balance.ShouldBe(150);
            stream.AppendOne(new MoneyDeposited(1));
            await SaveChangesAsync(session);
        }

        await ShouldFailWithAsync<ConcurrencyException>(async () =>
        {
            await using var session = OpenSession();

            // 2 is where the snapshot stopped; the stream is at 4 now.
            var stream = await FetchForWritingAsync<TAccount>(session, streamId, style, 2);
            stream.AppendOne(new MoneyDeposited(1));
            await SaveChangesAsync(session);
        });
    }

    [Theory]
    [InlineData(FetchStyle.Direct)]
    [InlineData(FetchStyle.Batched)]
    public async Task fetch_for_exclusive_writing_an_async_aggregate_the_daemon_has_not_caught_up(FetchStyle style)
    {
        SkipUnlessSupported(style);

        var streamId = await anOpenAccountAsync(new MoneyDeposited(100));
        await catchUpAsync();

        await using (var writer = OpenSession())
        {
            ComplianceStreams.Append(EventsFor(writer), streamId, new MoneyWithdrawn(10));
            await SaveChangesAsync(writer);
        }

        await using (var session = OpenSession())
        {
            var stream = await FetchForExclusiveWritingAsync<TAccount>(session, streamId, style);

            stream.Aggregate.ShouldNotBeNull();
            stream.Aggregate.Balance.ShouldBe(90);
            stream.StartingVersion.ShouldBe(3);

            stream.AppendOne(new MoneyDeposited(5));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        (await committedAccountAsync(reader, streamId))!.Balance.ShouldBe(95);
    }
}

/// <summary>
/// The write handle over an <b>inline</b> snapshot on a Guid-keyed store: the suite's original shape, under
/// its original name, so a store's existing enrollment keeps meaning what it meant. See
/// <see cref="FetchForWritingComplianceBase{TFixture,TOperations,TQuerySession,TAccount}"/>.
/// </summary>
public abstract class FetchForWritingCompliance<TFixture, TOperations, TQuerySession>
    : FetchForWritingComplianceBase<TFixture, TOperations, TQuerySession, ComplianceAccount>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    protected override ProjectionLifecycle Lifecycle => ProjectionLifecycle.Inline;
}

/// <summary>
/// The write handle over a <b>live</b> aggregate on a Guid-keyed store, registered nowhere and folded from
/// the stream on every fetch. See <see cref="FetchForWritingComplianceBase{TFixture,TOperations,TQuerySession,TAccount}"/>.
/// </summary>
public abstract class LiveFetchForWritingCompliance<TFixture, TOperations, TQuerySession>
    : FetchForWritingComplianceBase<TFixture, TOperations, TQuerySession, ComplianceAccount>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    protected override ProjectionLifecycle Lifecycle => ProjectionLifecycle.Live;
}

/// <summary>
/// The write handle over an <b>async</b> snapshot on a Guid-keyed store. See
/// <see cref="AsyncFetchForWritingComplianceBase{TFixture,TOperations,TQuerySession,TAccount}"/>.
/// </summary>
[RequiresCapability("SupportsAsyncDaemon")]
public abstract class AsyncFetchForWritingCompliance<TFixture, TOperations, TQuerySession>
    : AsyncFetchForWritingComplianceBase<TFixture, TOperations, TQuerySession, ComplianceAccount>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations;

/// <summary>
/// The write handle over an <b>inline</b> snapshot on a <b>string-keyed</b> store
/// (<see cref="StreamIdentity.AsString"/>). See
/// <see cref="FetchForWritingComplianceBase{TFixture,TOperations,TQuerySession,TAccount}"/>.
/// </summary>
public abstract class StringKeyedFetchForWritingCompliance<TFixture, TOperations, TQuerySession>
    : FetchForWritingComplianceBase<TFixture, TOperations, TQuerySession, StringComplianceAccount>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    protected override ProjectionLifecycle Lifecycle => ProjectionLifecycle.Inline;
}

/// <summary>
/// The write handle over a <b>live</b> aggregate on a <b>string-keyed</b> store. See
/// <see cref="FetchForWritingComplianceBase{TFixture,TOperations,TQuerySession,TAccount}"/>.
/// </summary>
public abstract class StringKeyedLiveFetchForWritingCompliance<TFixture, TOperations, TQuerySession>
    : FetchForWritingComplianceBase<TFixture, TOperations, TQuerySession, StringComplianceAccount>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    protected override ProjectionLifecycle Lifecycle => ProjectionLifecycle.Live;
}

/// <summary>
/// The write handle over an <b>async</b> snapshot on a <b>string-keyed</b> store. See
/// <see cref="AsyncFetchForWritingComplianceBase{TFixture,TOperations,TQuerySession,TAccount}"/>.
/// </summary>
[RequiresCapability("SupportsAsyncDaemon")]
public abstract class StringKeyedAsyncFetchForWritingCompliance<TFixture, TOperations, TQuerySession>
    : AsyncFetchForWritingComplianceBase<TFixture, TOperations, TQuerySession, StringComplianceAccount>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations;
