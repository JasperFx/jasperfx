using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

public record RywCounted(bool Fail);

/// <summary>A document no asynchronous projection writes.</summary>
public class RywNote
{
    public Guid Id { get; set; }
}

/// <summary>
/// The asynchronous projection the read-your-writes facts wait on. Throws on an event that asks it to, so a fact
/// can pause the shard.
/// </summary>
public partial class RywTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(RywCounted e)
    {
        if (e.Fail) throw new InvalidOperationException("RywCounted asked to fail");
        Count++;
    }
}

/// <summary>
/// Read-your-writes (marten#6004): a session's <see cref="IStorageOperations.LastAppendedPosition" /> says where a
/// commit's events are, and <c>IEventStore.WaitForProjectionsAsync</c> waits for the named projections to process
/// that position and nothing past it (jasperfx#1470).
/// </summary>
/// <remarks>
/// <para>
/// Ported from Marten's <c>read_your_writes</c>, Polecat's <c>read_your_writes_tests</c> and Fisher's
/// <c>read_your_writes</c>. The wait itself is shared code in JasperFx (<see cref="ProjectionPositionWait" />), so
/// what this pins is what each store feeds it: the position its sessions report, its progression rows, the pause
/// recorded on them, and its database's tracker.
/// </para>
/// <para>
/// The stores' copies wait from a second store over the same schema, "another node", where this suite waits from
/// the one store the fixture builds. The paused fact therefore sees the pause through the running daemon as well
/// as the row. The per-tenant facts (Polecat's) and the append-mode theory (Marten's) stay in the stores.
/// </para>
/// <para>
/// Gated by <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsReadYourWrites" />.
/// </para>
/// </remarks>
[RequiresCapability("SupportsReadYourWrites")]
public abstract class ReadYourWritesCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_read_your_writes";
        config.EnableExtendedProgressionTracking = true;

        config.AddEventType<RywCounted>();
        config.Snapshot<RywTally>(SnapshotLifecycle.Async);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    private static readonly ShardName TheShard = new(nameof(RywTally));

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsReadYourWrites,
            "This event store does not support read-your-writes through the compliance seam");
    }

    private void SkipUnlessTheDaemonIsSupported()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");
    }

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).Single();

    private async Task<(Guid Stream, EventStorePosition Position)> appendAsync(int count, bool fail = false)
    {
        var stream = Guid.NewGuid();
        await using var session = OpenSession();
        EventsFor(session).StartStream<RywTally>(stream,
            Enumerable.Range(0, count).Select(i => (object)new RywCounted(fail && i == count - 1)).ToArray());
        await SaveChangesAsync(session);

        return (stream, session.LastAppendedPosition.ShouldNotBeNull());
    }

    private async Task<long> highestSequenceAsync()
        => await (await theDatabaseAsync()).FetchHighestEventSequenceNumber(Cancellation);

    private Task markProgressAsync(long sequence)
        => theFixture.CommitProjectionProgressAsync(TheShard, 0, sequence, Cancellation);

    [Fact]
    public async Task the_session_records_the_highest_sequence_a_commit_appended()
    {
        SkipUnlessSupported();

        await using var session = OpenSession();
        session.LastAppendedPosition.ShouldBeNull();

        // Documents only: nothing appended, so no position
        StoreDocument(session, new RywNote { Id = Guid.NewGuid() });
        await SaveChangesAsync(session);
        session.LastAppendedPosition.ShouldBeNull();

        EventsFor(session).StartStream<RywTally>(Guid.NewGuid(), new RywCounted(false), new RywCounted(false));
        EventsFor(session).StartStream<RywTally>(Guid.NewGuid(), new RywCounted(false));
        await SaveChangesAsync(session);

        var first = session.LastAppendedPosition.ShouldNotBeNull();
        first.Sequence.ShouldBe(await highestSequenceAsync());
        first.DatabaseIdentifier.ShouldBe((await theDatabaseAsync()).Identifier);
        first.TenantId.ShouldBe(StorageConstants.DefaultTenantId);

        EventsFor(session).StartStream<RywTally>(Guid.NewGuid(), new RywCounted(false));
        await SaveChangesAsync(session);

        var second = session.LastAppendedPosition.ShouldNotBeNull();
        second.Sequence.ShouldBe(await highestSequenceAsync());
        second.Sequence.ShouldBeGreaterThan(first.Sequence);

        // Another commit with no events keeps the last position
        StoreDocument(session, new RywNote { Id = Guid.NewGuid() });
        await SaveChangesAsync(session);
        session.LastAppendedPosition.ShouldBe(second);
    }

    [Fact]
    public async Task reached_once_the_projection_passes_the_position()
    {
        SkipUnlessTheDaemonIsSupported();
        var (stream, position) = await appendAsync(3);

        await StartDaemonAsync();

        var result = await EventStore.WaitForProjectionsAsync(position, [typeof(RywTally)], Generous, Cancellation);

        result.Reached.ShouldBeTrue(result.ToString());
        result.Shards.Single().Sequence!.Value.ShouldBeGreaterThanOrEqualTo(position.Sequence);

        await using var query = OpenSession();
        (await LoadDocumentAsync<RywTally>(query, stream)).ShouldNotBeNull().Count.ShouldBe(3);
    }

    [Fact]
    public async Task wait_by_the_document_type_or_by_name()
    {
        SkipUnlessTheDaemonIsSupported();
        await StartDaemonAsync();

        var (_, position) = await appendAsync(1);

        (await EventStore.WaitForProjectionsAsync(position, [typeof(RywTally)], Generous, Cancellation))
            .Reached.ShouldBeTrue();

        (await EventStore.WaitForProjectionsAsync(position, [nameof(RywTally)], Generous, Cancellation))
            .Reached.ShouldBeTrue();
    }

    /// <summary>
    /// Another writer commits after the caller, and the projection has only got as far as the caller: the caller's
    /// wait is over, where a store-wide wait for non-stale data would still be waiting.
    /// </summary>
    [Fact]
    public async Task a_busy_store_does_not_hold_the_caller()
    {
        SkipUnlessSupported();
        var (_, position) = await appendAsync(2);

        await appendAsync(50);
        await markProgressAsync(position.Sequence);

        (await highestSequenceAsync()).ShouldBeGreaterThan(position.Sequence);

        var result = await EventStore.WaitForProjectionsAsync(position, [typeof(RywTally)], TimeSpan.FromSeconds(5),
            Cancellation);

        result.Reached.ShouldBeTrue(result.ToString());
        result.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));

        // The store-wide wait would still be waiting for the other writer's events
        await Should.ThrowAsync<TimeoutException>(() =>
            WaitForNonStaleProjectionDataAsync(TimeSpan.FromMilliseconds(500)));
    }

    /// <summary>
    /// A sequence number taken and never used below the caller's events, as a rolled back append leaves behind,
    /// holds the wait only until the daemon's gap detection steps over it.
    /// </summary>
    [Fact]
    public async Task a_sequence_gap_below_the_callers_events_holds_the_wait_until_gap_detection_clears_it()
    {
        SkipUnlessTheDaemonIsSupported();

        await appendAsync(2);

        var (rolledBack, _) = await appendAsync(1);
        await theFixture.DeleteStreamEventRowsAsync(rolledBack, Cancellation);

        var (_, position) = await appendAsync(2);

        await StartDaemonAsync();

        var result = await EventStore.WaitForProjectionsAsync(position, [typeof(RywTally)], Generous, Cancellation);

        result.Reached.ShouldBeTrue(result.ToString());
    }

    [Fact]
    public async Task a_timeout_is_a_result_with_how_far_each_shard_got()
    {
        SkipUnlessSupported();
        var (_, position) = await appendAsync(5);

        // No daemon is running, so nothing has a row yet
        var nothing = await EventStore.WaitForProjectionsAsync(position, [typeof(RywTally)],
            TimeSpan.FromMilliseconds(300), Cancellation);

        nothing.TimedOut.ShouldBeTrue();
        nothing.Reached.ShouldBeFalse();
        nothing.Shards.Single().Sequence.ShouldBeNull();

        await markProgressAsync(position.Sequence - 2);

        var behind = await EventStore.WaitForProjectionsAsync(position, [typeof(RywTally)],
            TimeSpan.FromMilliseconds(300), Cancellation);

        behind.TimedOut.ShouldBeTrue();
        behind.Shards.Single().Sequence.ShouldBe(position.Sequence - 2);
        behind.Shards.Single().Shard.Identity.ShouldBe(TheShard.Identity);
    }

    /// <summary>A paused projection will not reach the position, so the wait says so at once.</summary>
    [Fact]
    public async Task a_paused_projection_returns_at_once()
    {
        SkipUnlessTheDaemonIsSupported();

        var store = (IEventStore<TOperations, TQuerySession>)EventStore;
        store.ContinuousErrors.SkipApplyErrors = false;

        // The projection has to have a progression row for the pause to be recorded on
        var (_, good) = await appendAsync(2);

        await StartDaemonAsync();

        (await EventStore.WaitForProjectionsAsync(good, [typeof(RywTally)], Generous, Cancellation))
            .Reached.ShouldBeTrue();

        var (_, position) = await appendAsync(1, fail: true);

        var result = await EventStore.WaitForProjectionsAsync(position, [typeof(RywTally)], Generous, Cancellation);

        result.Status.ShouldBe(ProjectionWaitStatus.Paused, result.ToString());
        result.Shards.Single().Paused.ShouldBeTrue();
        result.Elapsed.ShouldBeLessThan(Generous);
    }

    /// <summary>
    /// What a rebuilding agent publishes to its database's tracker (jasperfx#681). A store that does not persist the
    /// mode only lets the node running the rebuild see it.
    /// </summary>
    [Fact]
    public async Task a_projection_this_node_is_rebuilding_returns_at_once()
    {
        SkipUnlessSupported();
        var (_, position) = await appendAsync(3);
        await markProgressAsync(1);

        var database = await theDatabaseAsync();
        ((IObserver<ShardState>)database.Tracker).OnNext(
            new ShardState(TheShard.Identity, 1) { Mode = ShardMode.rebuilding });

        var result = await EventStore.WaitForProjectionsAsync(position, [typeof(RywTally)], Generous, Cancellation);

        result.Status.ShouldBe(ProjectionWaitStatus.Rebuilding, result.ToString());
        result.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task a_type_no_asynchronous_projection_writes_is_refused()
    {
        SkipUnlessSupported();
        var (_, position) = await appendAsync(1);

        await Should.ThrowAsync<ArgumentException>(() =>
            EventStore.WaitForProjectionsAsync(position, [typeof(RywNote)], Generous, Cancellation));
    }
}
