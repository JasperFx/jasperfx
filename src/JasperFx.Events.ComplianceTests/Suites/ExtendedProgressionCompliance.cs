using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Extended progression fixtures

public record ProgressionTicked;

/// <summary>The shard whose progression row the telemetry facts decorate.</summary>
public partial class ProgressionTelemetry
{
    public Guid Id { get; set; }
    public int Ticks { get; set; }

    public void Apply(ProgressionTicked e) => Ticks++;
}

/// <summary>A second shard, so a batch write has two rows to land on.</summary>
public partial class ProgressionOtherTelemetry
{
    public Guid Id { get; set; }
    public int Ticks { get; set; }

    public void Apply(ProgressionTicked e) => Ticks++;
}

public record ProgressionWeighed(bool Poison);

/// <summary>
/// Throws on a poisoned event while <see cref="PoisonFails" /> is on, so a shard can fail before its first commit
/// (marten#6127, polecat#1112, fisher#660).
/// </summary>
/// <remarks>
/// Static because the daemon builds the aggregate itself. The facts that use it are in one class, and xUnit runs the
/// facts of one class one at a time.
/// </remarks>
public partial class ProgressionWeighIn
{
    public static volatile bool PoisonFails = true;

    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(ProgressionWeighed e)
    {
        if (e.Poison && PoisonFails) throw new InvalidOperationException("Can't weigh this one");
        Count++;
    }
}

public record RestartableIncrement(int Index);

/// <summary>
/// Adds to <see cref="ComplianceWatchtower" /> for
/// <see cref="ExtendedProgressionCompliance{TFixture,TOperations,TQuerySession}" />'s rebuild-mode fact.
/// </summary>
public partial class ComplianceWatchtower
{
    public int Increments { get; set; }
}

/// <summary>
/// Throws while folding the event whose index is <see cref="FailOnIndex" />, for as long as <see cref="Failing" />
/// is on, and counts every successful application per event index, so a replay over documents that are already
/// built shows up (jasperfx#1015).
/// </summary>
/// <remarks>
/// Small pages, so several of them commit before the failing one. One event per stream: a stream folded twice
/// has <see cref="ComplianceWatchtower.Increments" /> of 2.
/// </remarks>
public partial class RestartableWatchtowerProjection: ComplianceWatchtowerProjectionBase
{
    public const string ProjectionName = "RestartableWatchtower";

    public static volatile bool Failing;
    public static int FailOnIndex = 60;
    public static readonly ConcurrentDictionary<int, int> Applications = new();

    public RestartableWatchtowerProjection()
    {
        Name = ProjectionName;
        Options.BatchSize = 10;
    }

    public static ComplianceWatchtower Create(IEvent<RestartableIncrement> e)
    {
        if (Failing && e.Data.Index == FailOnIndex)
        {
            throw new DivideByZeroException($"Boom on event {e.Data.Index}");
        }

        Applications.AddOrUpdate(e.Data.Index, 1, (_, count) => count + 1);
        return new ComplianceWatchtower { Id = e.StreamId, Increments = 1 };
    }

    public void Apply(RestartableIncrement e, ComplianceWatchtower tower)
    {
        if (Failing && e.Index == FailOnIndex)
        {
            throw new DivideByZeroException($"Boom on event {e.Index}");
        }

        Applications.AddOrUpdate(e.Index, 1, (_, count) => count + 1);
        tower.Increments++;
    }
}

#endregion

/// <summary>
/// Extended progression tracking (jasperfx#537): the telemetry and failure a shard's progression row carries,
/// written through <see cref="IEventDatabase" />'s <c>WriteExtendedProgressionAsync</c> and read back through
/// <see cref="IEventDatabase.AllProjectionProgress(CancellationToken)" />, and what the daemon does with it
/// (jasperfx#1470).
/// </summary>
/// <remarks>
/// <para>
/// Every fact here was kept by Marten, Polecat and Fisher in copies of their own:
/// </para>
/// <list type="bullet">
/// <item>the node a shard runs on reaching its row through the daemon's tracker — Marten's and Polecat's
/// <c>Bug_5001_running_on_node_persisted</c>;</item>
/// <item>the batched telemetry write — Marten's and Polecat's <c>extended_progression_batch_write</c>. Their
/// lock-convoy and tuple-rewrite facts read storage internals and stay in the stores;</item>
/// <item>a shard that fails before its first commit — Marten's <c>Bug_6127_failure_before_the_first_commit</c>,
/// Polecat's <c>Bug_1112_failure_before_the_first_commit</c> and Fisher's <c>failure_before_the_first_commit</c>.
/// Their from-present subscription facts stay in the stores, because a subscription's start position cannot be
/// set through the shared registration;</item>
/// <item>a failed rebuild-mode run resumed from its committed progress — <c>rebuild_mode_start_resumes_after_a_failure</c>
/// in all three (jasperfx#1015).</item>
/// </list>
/// <para>
/// Gated by <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsExtendedProgression" />.
/// None of the facts waits on the ten-second shard heartbeat: telemetry is published or written directly.
/// </para>
/// </remarks>
[RequiresCapability("SupportsExtendedProgression")]
public abstract class ExtendedProgressionCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_progression";
        config.EnableExtendedProgressionTracking = true;

        config.AddEventType<ProgressionTicked>();
        config.AddEventType<ProgressionWeighed>();

        config.Snapshot<ProgressionTelemetry>(SnapshotLifecycle.Async);
        config.Snapshot<ProgressionOtherTelemetry>(SnapshotLifecycle.Async);
        config.Snapshot<ProgressionWeighIn>(SnapshotLifecycle.Async);
    };

    private static readonly Action<ComplianceStoreConfig> _rebuildConfiguration = config =>
    {
        config.SchemaName = "compliance_progression_rebuild";
        config.EnableExtendedProgressionTracking = true;

        config.AddEventType<RestartableIncrement>();
        config.AddProjection(new RestartableWatchtowerProjection(), ProjectionLifecycle.Async);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    private static readonly ShardName Telemetry = new(nameof(ProgressionTelemetry));
    private static readonly ShardName OtherTelemetry = new(nameof(ProgressionOtherTelemetry));
    private static readonly ShardName WeighIn = new(nameof(ProgressionWeighIn));

    public override async ValueTask InitializeAsync()
    {
        ProgressionWeighIn.PoisonFails = true;
        RestartableWatchtowerProjection.Applications.Clear();
        RestartableWatchtowerProjection.Failing = false;
        RestartableWatchtowerProjection.FailOnIndex = 60;

        await base.InitializeAsync();
    }

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsExtendedProgression,
            "This event store does not support extended progression tracking through the compliance seam");
    }

    private void SkipUnlessTheDaemonIsSupported()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");
    }

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).Single();

    private async Task<ShardState?> progressionAsync(string shard)
        => (await (await theDatabaseAsync()).AllProjectionProgress(Cancellation)).SingleOrDefault(x => x.ShardName == shard);

    private async Task<ShardState> waitForAsync(string shard, Func<ShardState, bool> condition, string description)
    {
        var deadline = DateTimeOffset.UtcNow.Add(_timeout);
        while (true)
        {
            var state = await progressionAsync(shard);
            if (state != null && condition(state)) return state;

            DateTimeOffset.UtcNow.ShouldBeLessThan(deadline, $"Timed out waiting until {description}");
            await Task.Delay(100, Cancellation);
        }
    }

    private Task commitFromZeroAsync(ShardName shard, long ceiling)
        => theFixture.CommitProjectionProgressAsync(shard, 0, ceiling, Cancellation);

    private static ShardState telemetry(ShardName shard, string status, string? reason = null, int? node = null)
        => new(shard.Identity, 10)
        {
            Action = ShardAction.Updated,
            AgentStatus = status,
            PauseReason = reason,
            LastHeartbeat = DateTimeOffset.UtcNow,
            RunningOnNode = node
        };

    private static ShardState paused(ShardName shard, long sequence, ShardFailureCategory category)
    {
        var failure = new ShardFailure
        {
            Category = category,
            ExceptionType = "JasperFx.Events.Daemon.ParkedLimitReachedException",
            RootExceptionType = "JasperFx.Events.Daemon.ParkedLimitReachedException",
            Message = "Paused instead of parking",
            Detail = "JasperFx.Events.Daemon.ParkedLimitReachedException: Paused instead of parking",
            OccurredAt = DateTimeOffset.UtcNow,
            Event = new EventFailureDetails { Sequence = 2, EventTypeName = "progression_weighed" }
        };

        return new ShardState(shard.Identity, sequence)
        {
            Action = ShardAction.Paused,
            AgentStatus = "Paused",
            PauseReason = failure.Detail,
            Failure = failure,
            LastHeartbeat = DateTimeOffset.UtcNow
        };
    }

    #region the node a shard runs on (Bug_5001_running_on_node_persisted)

    // A status transition that carries agent telemetry is written at once, never throttled, and by the time it is
    // published the shard's row exists because the shard has caught up, so the write updates that row. That lands
    // one telemetry write without waiting on the heartbeat timer.
    private static ShardState telemetryTransition() => new(Telemetry.Identity, 10)
    {
        Action = ShardAction.Started,
        AgentStatus = "Running",
        LastHeartbeat = DateTimeOffset.UtcNow
    };

    private async Task<IProjectionDaemon> startACaughtUpDaemonAsync()
    {
        var daemon = await StartDaemonAsync();

        await using (var session = OpenSession())
        {
            for (var i = 0; i < 10; i++)
            {
                EventsFor(session).Append(Guid.NewGuid(), new ProgressionTicked());
            }

            await SaveChangesAsync(session);
        }

        await WaitForNonStaleProjectionDataAsync(_timeout);
        (await progressionAsync(Telemetry.Identity)).ShouldNotBeNull();

        return daemon;
    }

    /// <summary>
    /// marten#5001. A distribution layer (Wolverine's) stamps the node it assigned the shard to on the daemon's
    /// tracker, and every state published after that has to reach the row's running node, through the daemon's
    /// extended progression writer.
    /// </summary>
    [Fact]
    public async Task running_on_node_is_persisted_when_the_tracker_carries_an_assigned_node()
    {
        SkipUnlessTheDaemonIsSupported();

        var daemon = await startACaughtUpDaemonAsync();

        daemon.Tracker.AssignedNodeNumber = 7;
        await daemon.Tracker.PublishAsync(telemetryTransition());

        var state = await waitForAsync(Telemetry.Identity, x => x.RunningOnNode != null,
            "the running node reaches the progression row");

        state.RunningOnNode.ShouldBe(7);
        state.AgentStatus.ShouldBe("Running");
        state.LastHeartbeat.ShouldNotBeNull();
    }

    /// <summary>
    /// With no distribution layer, as on a single node, nothing assigns a node: the rest of the telemetry is
    /// written and the running node stays null.
    /// </summary>
    [Fact]
    public async Task running_on_node_stays_null_when_no_distribution_layer_assigns_a_node()
    {
        SkipUnlessTheDaemonIsSupported();

        var daemon = await startACaughtUpDaemonAsync();

        await daemon.Tracker.PublishAsync(telemetryTransition());

        var state = await waitForAsync(Telemetry.Identity, x => x.AgentStatus == "Running",
            "the agent status reaches the progression row");

        state.RunningOnNode.ShouldBeNull();
    }

    #endregion

    #region the batched telemetry write (extended_progression_batch_write)

    // Committed progression rows, and nothing else writing to them: no daemon runs in these facts, so the only
    // writer is the call under test (marten#5022)
    private async Task<IEventDatabase> seedProgressionRowsAsync()
    {
        await commitFromZeroAsync(Telemetry, 10);
        await commitFromZeroAsync(OtherTelemetry, 10);

        return await theDatabaseAsync();
    }

    /// <summary>jasperfx#553: one batch decorates every row it names.</summary>
    [Fact]
    public async Task updates_every_existing_row_in_one_batch()
    {
        SkipUnlessSupported();
        var database = await seedProgressionRowsAsync();

        await database.WriteExtendedProgressionAsync([
            telemetry(Telemetry, "Running", node: 3),
            telemetry(OtherTelemetry, "Paused", "boom", node: 7)
        ], Cancellation);

        var first = (await progressionAsync(Telemetry.Identity)).ShouldNotBeNull();
        first.AgentStatus.ShouldBe("Running");
        first.LastHeartbeat.ShouldNotBeNull();
        first.PauseReason.ShouldBeNull();
        first.RunningOnNode.ShouldBe(3);

        var second = (await progressionAsync(OtherTelemetry.Identity)).ShouldNotBeNull();
        second.AgentStatus.ShouldBe("Paused");
        second.PauseReason.ShouldBe("boom");
        second.RunningOnNode.ShouldBe(7);
    }

    /// <summary>
    /// Telemetry only decorates rows: a shard that has never committed gets no row, and a committed position never
    /// moves.
    /// </summary>
    [Fact]
    public async Task never_inserts_a_row_and_never_touches_committed_progress()
    {
        SkipUnlessSupported();
        var database = await seedProgressionRowsAsync();

        var rowsBefore = (await database.AllProjectionProgress(Cancellation)).Count;

        await database.WriteExtendedProgressionAsync([
            telemetry(Telemetry, "Running"),
            telemetry(new ShardName("NoSuchProjection", "All", 98123456), "Running")
        ], Cancellation);

        var updated = (await progressionAsync(Telemetry.Identity)).ShouldNotBeNull();
        updated.AgentStatus.ShouldBe("Running");
        updated.Sequence.ShouldBe(10);

        (await database.AllProjectionProgress(Cancellation)).Count.ShouldBe(rowsBefore);
        (await database.AllProjectionProgress(Cancellation))
            .ShouldNotContain(x => x.ShardName.StartsWith("NoSuchProjection"));
    }

    [Fact]
    public async Task an_empty_batch_is_a_no_op_and_a_single_state_batch_lands()
    {
        SkipUnlessSupported();
        var database = await seedProgressionRowsAsync();

        await database.WriteExtendedProgressionAsync(Array.Empty<ShardState>(), Cancellation);

        await database.WriteExtendedProgressionAsync([telemetry(Telemetry, "Stopped")], Cancellation);

        (await progressionAsync(Telemetry.Identity)).ShouldNotBeNull().AgentStatus.ShouldBe("Stopped");
    }

    #endregion

    #region a failure before the first commit (marten#6127)

    /// <summary>
    /// A shard that fails before its first commit has no row, so its failure used to be written nowhere. It gets a
    /// row at the position it started from.
    /// </summary>
    [Fact]
    public async Task a_failure_with_no_row_creates_the_row_at_the_start_position()
    {
        SkipUnlessSupported();
        var database = await theDatabaseAsync();

        await database.WriteExtendedProgressionAsync(paused(WeighIn, 0, ShardFailureCategory.ParkedLimitReached),
            Cancellation);

        var state = (await progressionAsync(WeighIn.Identity)).ShouldNotBeNull();
        state.Sequence.ShouldBe(0);
        state.AgentStatus.ShouldBe("Paused");
        state.Failure.ShouldNotBeNull().Category.ShouldBe(ShardFailureCategory.ParkedLimitReached);
        state.Failure.Event.ShouldNotBeNull().Sequence.ShouldBe(2);
        state.Failure.Event.EventTypeName.ShouldBe("progression_weighed");
    }

    [Fact]
    public async Task a_failure_with_no_row_uses_the_floor_the_shard_started_from()
    {
        SkipUnlessSupported();
        var database = await theDatabaseAsync();

        await database.WriteExtendedProgressionAsync(paused(WeighIn, 7, ShardFailureCategory.ApplyEvent), Cancellation);

        var state = (await progressionAsync(WeighIn.Identity)).ShouldNotBeNull();
        state.Sequence.ShouldBe(7);
        state.Failure.ShouldNotBeNull().Category.ShouldBe(ShardFailureCategory.ApplyEvent);
    }

    /// <summary>Only a failure creates a row. Any other state with no row to decorate writes nothing.</summary>
    [Fact]
    public async Task a_state_without_a_failure_still_creates_no_row()
    {
        SkipUnlessSupported();
        var database = await theDatabaseAsync();

        await database.WriteExtendedProgressionAsync(
            new ShardState(WeighIn.Identity, 0) { Action = ShardAction.Paused, AgentStatus = "Paused", PauseReason = "asked" },
            Cancellation);

        (await progressionAsync(WeighIn.Identity)).ShouldBeNull();
    }

    [Fact]
    public async Task a_failure_never_moves_a_committed_position()
    {
        SkipUnlessSupported();
        var database = await theDatabaseAsync();
        await commitFromZeroAsync(WeighIn, 25);

        await database.WriteExtendedProgressionAsync(paused(WeighIn, 3, ShardFailureCategory.ApplyEvent), Cancellation);

        var state = (await progressionAsync(WeighIn.Identity)).ShouldNotBeNull();
        state.Sequence.ShouldBe(25);
        state.Failure.ShouldNotBeNull().Category.ShouldBe(ShardFailureCategory.ApplyEvent);
    }

    [Fact]
    public async Task writing_the_same_failure_again_changes_nothing()
    {
        SkipUnlessSupported();
        var database = await theDatabaseAsync();
        var state = paused(WeighIn, 0, ShardFailureCategory.ParkedLimitReached);

        await database.WriteExtendedProgressionAsync(state, Cancellation);
        await database.WriteExtendedProgressionAsync(state, Cancellation);

        (await database.AllProjectionProgress(Cancellation)).Count(x => x.ShardName == WeighIn.Identity).ShouldBe(1);
        (await progressionAsync(WeighIn.Identity)).ShouldNotBeNull().Failure.ShouldNotBeNull().Category
            .ShouldBe(ShardFailureCategory.ParkedLimitReached);
    }

    /// <summary>
    /// The shard's first commit has to succeed over the row the failure created at 0, and clear the failure.
    /// </summary>
    [Fact]
    public async Task the_first_commit_replaces_the_failure_row_at_zero()
    {
        SkipUnlessSupported();
        var database = await theDatabaseAsync();
        await database.WriteExtendedProgressionAsync(paused(WeighIn, 0, ShardFailureCategory.ApplyEvent), Cancellation);

        await commitFromZeroAsync(WeighIn, 12);

        var state = (await progressionAsync(WeighIn.Identity)).ShouldNotBeNull();
        state.Sequence.ShouldBe(12);
        state.Failure.ShouldBeNull();
    }

    /// <summary>
    /// Letting a first commit through over a failure row at 0 must not let it through over a row another daemon has
    /// committed: that is still two daemons on one shard.
    /// </summary>
    [Fact]
    public async Task a_first_commit_still_fails_on_a_row_another_daemon_committed()
    {
        SkipUnlessSupported();
        var database = await theDatabaseAsync();
        await commitFromZeroAsync(WeighIn, 12);

        await Should.ThrowAsync<Exception>(() => commitFromZeroAsync(WeighIn, 20));

        (await database.ProjectionProgressFor(WeighIn, Cancellation)).ShouldBe(12);
    }

    /// <summary>
    /// The real path end to end: two failing identities in the shard's first batch pass a parking cap of one, so the
    /// shard pauses before anything has committed. The pause is recorded at 0, and once the projection is fixed the
    /// shard starts from the beginning again, as it would have with no row.
    /// </summary>
    [Fact]
    public async Task a_shard_paused_at_the_parking_cap_on_its_first_batch_records_it_and_starts_from_zero_again()
    {
        SkipUnlessTheDaemonIsSupported();
        Assert.SkipUnless(theFixture.SupportsParkedIdentities,
            "This event store does not park a failing identity (marten#6003)");

        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Park;
        Store.ContinuousErrors.MaxParkedIdentitiesPerShard = 1;

        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ProgressionWeighIn>(first, new ProgressionWeighed(true));
            EventsFor(session).StartStream<ProgressionWeighIn>(second, new ProgressionWeighed(true));
            await SaveChangesAsync(session);
        }

        await StartDaemonAsync();

        var state = await waitForAsync(WeighIn.Identity, x => x.Failure != null, $"the failure of {WeighIn.Identity} is written");
        state.Sequence.ShouldBe(0);
        state.Failure!.Category.ShouldBe(ShardFailureCategory.ParkedLimitReached);

        await StopDaemonAsync();

        ProgressionWeighIn.PoisonFails = false;

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await StopDaemonAsync();

        await using var query = OpenSession();
        (await LoadDocumentAsync<ProgressionWeighIn>(query, first)).ShouldNotBeNull().Count.ShouldBe(1);
        (await LoadDocumentAsync<ProgressionWeighIn>(query, second)).ShouldNotBeNull().Count.ShouldBe(1);

        var progress = (await progressionAsync(WeighIn.Identity)).ShouldNotBeNull();
        progress.Sequence.ShouldBe(await (await theDatabaseAsync()).FetchHighestEventSequenceNumber(Cancellation));
        progress.Failure.ShouldBeNull();
    }

    #endregion

    #region a failed rebuild-mode run resumes (rebuild_mode_start_resumes_after_a_failure)

    private const int NumberOfEvents = 100;
    private static readonly ShardName Restartable = new(RestartableWatchtowerProjection.ProjectionName);

    private async Task<List<Guid>> appendIncrementsAsync(int from, int count)
    {
        var streams = new List<Guid>();
        await using var session = OpenSession();
        for (var index = from; index < from + count; index++)
        {
            var id = Guid.NewGuid();
            streams.Add(id);
            EventsFor(session).StartStream<ComplianceWatchtower>(id, new RestartableIncrement(index));
        }

        await SaveChangesAsync(session);
        return streams;
    }

    private async Task<long> highestSequenceAsync()
        => await (await theDatabaseAsync()).FetchHighestEventSequenceNumber(Cancellation);

    private async Task waitUntilAsync(Func<Task<bool>> condition, string description)
    {
        var deadline = DateTimeOffset.UtcNow.Add(_timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(100, Cancellation);
        }

        throw new TimeoutException($"Timed out waiting until {description}");
    }

    private async Task<long> restartableProgressAsync()
        => (await progressionAsync(Restartable.Identity))?.Sequence ?? 0;

    /// <summary>
    /// jasperfx#1015 (wolverine#4569). A shard started in rebuild mode that fails part of the way through can be
    /// stopped and started again, and the second run finishes from the progress the first run committed, instead of
    /// replaying from the beginning over the documents the first run already built.
    /// </summary>
    [Fact]
    public async Task a_failed_rebuild_mode_run_can_be_restarted_and_finished_from_its_committed_progress()
    {
        SkipUnlessTheDaemonIsSupported();
        await theFixture.ConfigureAsync(_rebuildConfiguration);
        await theFixture.CleanEventDataAsync();

        // A daemon whose continuous agent for the shard is stopped before there is anything to project, so the only
        // run over the events below is the rebuild-mode one. The stores' own copies build a daemon and never start
        // it, which the fixture seam does not offer.
        var daemon = await StartDaemonAsync();
        await daemon.StopAgentAsync(Restartable);

        // Given a hundred streams of one event each
        var streams = await appendIncrementsAsync(1, NumberOfEvents);

        // When a rebuild-mode run fails on event 60
        RestartableWatchtowerProjection.Failing = true;
        var paused = new ShardActionWaiter(daemon.Tracker, Restartable.Identity, ShardAction.Paused);

        var first = await daemon.StartAgentInRebuildModeAsync(Restartable, Cancellation);
        first.Mode.ShouldBe(ShardExecutionMode.Rebuild);

        await paused.WaitAsync(_timeout, Cancellation);

        // Then the committed progress and the failure are recorded. The progression writer flushes a moment after
        // the pause.
        await waitUntilAsync(async () => (await progressionAsync(Restartable.Identity))?.Failure != null,
            "extended progression tracking records the failure");
        var afterFailure = (await progressionAsync(Restartable.Identity)).ShouldNotBeNull();
        afterFailure.Sequence.ShouldBeGreaterThan(0);
        afterFailure.Sequence.ShouldBeLessThan(await highestSequenceAsync());

        RestartableWatchtowerProjection.Applications.Keys.Where(i => i < 60).ShouldNotBeEmpty();

        // When the shard is stopped, the fault cleared, and the rebuild-mode run started again
        await daemon.StopAgentAsync(Restartable);
        RestartableWatchtowerProjection.Failing = false;

        var second = await daemon.StartAgentInRebuildModeAsync(Restartable, Cancellation);
        second.Mode.ShouldBe(ShardExecutionMode.Rebuild);

        var highest = await highestSequenceAsync();
        await waitUntilAsync(async () => await restartableProgressAsync() >= highest,
            $"the shard reaches the high water mark {highest}");

        // Then every event is folded into its document exactly once. A replay from the floor over the documents the
        // first run built would leave every committed stream at 2.
        await using (var query = OpenSession())
        {
            foreach (var stream in streams)
            {
                (await LoadDocumentAsync<ComplianceWatchtower>(query, stream)).ShouldNotBeNull().Increments.ShouldBe(1);
            }
        }

        // And the failure is cleared
        (await progressionAsync(Restartable.Identity)).ShouldNotBeNull().Failure.ShouldBeNull();

        // And no event at or below the first run's committed mark was folded again by the second run. The failing
        // page's events before the failure were applied in memory and rolled back, so they are applied again by
        // design. One assertion over the whole set, not one per event.
        var foldedAgain = new List<string>();
        await using (var query = OpenSession())
        {
            for (var index = 1; index <= NumberOfEvents; index++)
            {
                var sequence = (await EventsFor(query).FetchStreamAsync(streams[index - 1], token: Cancellation))
                    .Single().Sequence;
                if (sequence <= afterFailure.Sequence && RestartableWatchtowerProjection.Applications[index] != 1)
                {
                    foldedAgain.Add($"event {index} at sequence {sequence}");
                }
            }
        }

        foldedAgain.ShouldBeEmpty();

        // And the restarted run keeps following the store past where the rebuild started
        await appendIncrementsAsync(NumberOfEvents + 1, 5);
        var newHighest = await highestSequenceAsync();
        await waitUntilAsync(async () => await restartableProgressAsync() >= newHighest,
            $"the shard follows the store to {newHighest}");

        daemon.StatusFor(Restartable.Identity).ShouldBe(AgentStatus.Running);
    }

    #endregion

    #region the failure on a progression row, read back (jasperfx#1493)

    // From Marten's Bug_5048_shard_failure_progression_columns and Polecat's shard_failure_progression_columns_tests,
    // which seed a committed row and write states straight through the extended progression writer, so the call under
    // test is the only writer. The stores read their own failure columns; these read the same facts back through
    // AllProjectionProgress, which is what a supervisor polling a node that is down sees (marten#5048, jasperfx#565).

    private static ShardState pausedWith(ShardName shard, ShardFailureCategory category, long eventSequence,
        string eventTypeName, string? tenantId = null)
    {
        var failure = new ShardFailure
        {
            Category = category,
            ExceptionType = "JasperFx.Events.EventDeserializationFailureException",
            RootExceptionType = "System.DivideByZeroException",
            Message = "Boom!",
            Detail = "JasperFx.Events.EventDeserializationFailureException: Boom!\n   at Somewhere",
            OccurredAt = DateTimeOffset.UtcNow,
            Event = new EventFailureDetails { Sequence = eventSequence, EventTypeName = eventTypeName, TenantId = tenantId }
        };

        return new ShardState(shard.Identity, 10)
        {
            Action = ShardAction.Paused,
            AgentStatus = "Paused",
            PauseReason = failure.Detail,
            Failure = failure,
            LastHeartbeat = DateTimeOffset.UtcNow
        };
    }

    private static ShardState withoutFailure(ShardName shard, ShardAction action, string status)
        => new(shard.Identity, 10) { Action = action, AgentStatus = status, LastHeartbeat = DateTimeOffset.UtcNow };

    /// <summary>
    /// A poller gets the same classified failure a live <see cref="ShardState" /> observer does: the category, the
    /// failing event's sequence, type and tenant, and the reason, which is exactly what the pause reason carries.
    /// </summary>
    [Fact]
    public async Task the_failure_on_a_paused_shard_is_read_back_whole()
    {
        SkipUnlessSupported();
        var database = await seedProgressionRowsAsync();

        await database.WriteExtendedProgressionAsync(
            pausedWith(Telemetry, ShardFailureCategory.UnknownEventType, 1623, "trip_started", "tenant-b"), Cancellation);

        var state = (await progressionAsync(Telemetry.Identity)).ShouldNotBeNull();
        var failure = state.Failure.ShouldNotBeNull();
        failure.Category.ShouldBe(ShardFailureCategory.UnknownEventType);

        var failedEvent = failure.Event.ShouldNotBeNull();
        failedEvent.Sequence.ShouldBe(1623);
        failedEvent.EventTypeName.ShouldBe("trip_started");
        failedEvent.TenantId.ShouldBe("tenant-b");

        failure.Detail.ShouldBe(state.PauseReason);
        state.Sequence.ShouldBe(10);
    }

    /// <summary>
    /// A restart supersedes whatever paused the shard last. Without this, every supervisor reading the row alerts
    /// forever on a failure the operator already fixed.
    /// </summary>
    [Fact]
    public async Task a_recovered_shard_stops_reporting_the_reason_it_paused()
    {
        SkipUnlessSupported();
        var database = await seedProgressionRowsAsync();

        await database.WriteExtendedProgressionAsync(
            pausedWith(Telemetry, ShardFailureCategory.ApplyEvent, 99, "progression_ticked"), Cancellation);
        (await progressionAsync(Telemetry.Identity)).ShouldNotBeNull().Failure.ShouldNotBeNull();

        await database.WriteExtendedProgressionAsync(withoutFailure(Telemetry, ShardAction.Started, "Running"),
            Cancellation);

        (await progressionAsync(Telemetry.Identity)).ShouldNotBeNull().Failure.ShouldBeNull();
    }

    /// <summary>
    /// The load-bearing case: an agent publishes a plain Stopped state right behind the Paused one, and a heartbeat can
    /// arrive with no failure at all. Only a start clears the reason; an unconditional write would erase it moments
    /// after recording it.
    /// </summary>
    [Fact]
    public async Task a_failureless_state_other_than_a_start_leaves_the_reason_alone()
    {
        SkipUnlessSupported();
        var database = await seedProgressionRowsAsync();

        await database.WriteExtendedProgressionAsync(
            pausedWith(Telemetry, ShardFailureCategory.EventSerialization, 4815, "progression_ticked"), Cancellation);

        await database.WriteExtendedProgressionAsync(withoutFailure(Telemetry, ShardAction.Stopped, "Stopped"),
            Cancellation);
        await database.WriteExtendedProgressionAsync(withoutFailure(Telemetry, ShardAction.Updated, "Running"),
            Cancellation);

        var failure = (await progressionAsync(Telemetry.Identity)).ShouldNotBeNull().Failure.ShouldNotBeNull();
        failure.Category.ShouldBe(ShardFailureCategory.EventSerialization);
        failure.Event.ShouldNotBeNull().Sequence.ShouldBe(4815);
    }

    [Fact]
    public async Task a_healthy_shard_reports_no_failure()
    {
        SkipUnlessSupported();
        var database = await seedProgressionRowsAsync();

        await database.WriteExtendedProgressionAsync(withoutFailure(Telemetry, ShardAction.Started, "Running"),
            Cancellation);

        (await progressionAsync(Telemetry.Identity)).ShouldNotBeNull().Failure.ShouldBeNull();
    }

    /// <summary>
    /// From Polecat's <c>shard_failure_progression_columns_tests.the_parked_count_is_read_back_and_kept_when_a_state_does_not_say</c>
    /// and Fisher's <c>extended_progression_tracking.all_projection_progress_carries_the_status_and_the_failure</c>
    /// (marten#6003): how many identities a shard holds parked is read back for a poller, a state that says nothing
    /// about parking leaves the count alone, and a count of zero clears it.
    /// </summary>
    [Fact]
    public async Task the_parked_count_is_read_back_and_kept_when_a_state_does_not_say()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsParkedIdentities,
            "This event store does not implement the parked-identity seams (marten#6003)");
        var database = await seedProgressionRowsAsync();

        var parked = withoutFailure(Telemetry, ShardAction.Updated, "Running");
        parked.ParkedCount = 3;
        await database.WriteExtendedProgressionAsync(parked, Cancellation);
        (await progressionAsync(Telemetry.Identity)).ShouldNotBeNull().ParkedCount.ShouldBe(3);

        await database.WriteExtendedProgressionAsync(withoutFailure(Telemetry, ShardAction.Stopped, "Stopped"),
            Cancellation);
        (await progressionAsync(Telemetry.Identity)).ShouldNotBeNull().ParkedCount.ShouldBe(3);

        var unparked = withoutFailure(Telemetry, ShardAction.Updated, "Running");
        unparked.ParkedCount = 0;
        await database.WriteExtendedProgressionAsync(unparked, Cancellation);
        (await progressionAsync(Telemetry.Identity)).ShouldNotBeNull().ParkedCount.ShouldBe(0);
    }

    #endregion

    #region a from-present subscription that fails before its first commit (jasperfx#1493)

    // From Marten's Bug_6127_failure_before_the_first_commit, Polecat's Bug_1112_failure_before_the_first_commit and
    // Fisher's failure_before_the_first_commit (marten#6127): the from-present facts the stores kept because the
    // shared registration could not start a subscription from the present. ComplianceSubscription.StartsFromPresent
    // and Fails are that seam.

    private void SkipUnlessFromPresentIsSupported()
    {
        SkipUnlessTheDaemonIsSupported();
        Assert.SkipUnless(theFixture.SupportsSubscriptionStartFromPresent,
            "This event store's registrar cannot start a subscription from the present (jasperfx#1493)");
    }

    // A fresh subscription, and so a fresh configuration delegate and store, per fact: the subscription records what
    // it was handed, and a delegate shared across facts would share it too.
    private async Task<(ComplianceSubscription subscription, string shard)> failingFromPresentSubscriptionAsync()
    {
        var subscription = new ComplianceSubscription { StartsFromPresent = true, Fails = true };

        await theFixture.ConfigureAsync(config =>
        {
            config.SchemaName = "compliance_progression_present";
            config.EnableExtendedProgressionTracking = true;

            config.AddEventType<ProgressionTicked>();
            config.Subscribe(subscription);
        });
        await theFixture.CleanEventDataAsync();

        // A subscription that fails pauses its shard, and its failure is recorded
        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Pause;

        return (subscription, EventStore.RegisteredShardNames().Single().Identity);
    }

    private async Task appendTicksAsync(int count)
    {
        await using var session = OpenSession();
        EventsFor(session).Append(Guid.NewGuid(),
            Enumerable.Range(0, count).Select(_ => (object)new ProgressionTicked()).ToArray());
        await SaveChangesAsync(session);
    }

    /// <summary>
    /// The failure row a from-present subscription gets before its first commit sits at the present it started from,
    /// and it must not become where the subscription starts next time: restarted, the subscription starts from the
    /// present again, so it is handed only what was appended after the restart.
    /// </summary>
    [Fact]
    public async Task a_from_present_subscription_that_fails_before_its_first_commit_starts_from_present_after_a_restart()
    {
        SkipUnlessFromPresentIsSupported();
        var (subscription, shard) = await failingFromPresentSubscriptionAsync();

        var present = await highestSequenceAsync();

        await StartDaemonAsync();
        await appendTicksAsync(2);

        var failed = await waitForAsync(shard, x => x.Failure != null, "the subscription's failure is written");
        failed.Sequence.ShouldBe(present);

        await StopDaemonAsync();

        subscription.Fails = false;

        await StartDaemonAsync();
        await appendTicksAsync(1);

        var last = await highestSequenceAsync();
        await waitForAsync(shard, x => x.Sequence >= last, "the subscription commits the event appended after the restart");
        await StopDaemonAsync();

        // Only the event appended after the restart: it started from the present, not from the failure row
        subscription.Received.Select(x => x.Sequence).ToArray().ShouldBe(new[] { last });
        (await progressionAsync(shard)).ShouldNotBeNull().Sequence.ShouldBe(last);
    }

    /// <summary>
    /// A from-present subscription started over events already in the store records its failure at the present it
    /// started from, not at the beginning of the store.
    /// </summary>
    [Fact]
    public async Task a_from_present_subscription_keeps_its_present_mark_when_it_fails_before_its_first_commit()
    {
        SkipUnlessFromPresentIsSupported();
        var (_, shard) = await failingFromPresentSubscriptionAsync();

        await appendTicksAsync(3);
        var present = await highestSequenceAsync();

        await StartDaemonAsync();
        await appendTicksAsync(1);

        var failed = await waitForAsync(shard, x => x.Failure != null, "the subscription's failure is written");
        failed.Sequence.ShouldBe(present);
    }

    #endregion
}

/// <summary>
/// Completes when the tracker publishes <paramref name="action" /> for one shard.
/// </summary>
internal sealed class ShardActionWaiter: IObserver<ShardState>, IDisposable
{
    private readonly TaskCompletionSource<ShardState> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly string _shard;
    private readonly ShardAction _action;
    private readonly IDisposable _subscription;

    public ShardActionWaiter(ShardStateTracker tracker, string shard, ShardAction action)
    {
        _shard = shard;
        _action = action;
        _subscription = tracker.Subscribe(this);
    }

    public async Task<ShardState> WaitAsync(TimeSpan timeout, CancellationToken token)
    {
        try
        {
            return await _completion.Task.WaitAsync(timeout, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"{_shard} was not {_action} within {timeout}");
        }
        finally
        {
            Dispose();
        }
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error) => _completion.TrySetException(error);

    public void OnNext(ShardState value)
    {
        if (value.ShardName == _shard && value.Action == _action)
        {
            _completion.TrySetResult(value);
        }
    }

    public void Dispose() => _subscription.Dispose();
}
