using System.Data.Common;
using EventTests.Projections;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

// jasperfx#1501: two copies of a shard starting from no progression row race on the row's first insert. The loser
// fails on the row's key with the driver's unique-violation exception (Marten: SQLSTATE 23505 on mt_event_progression),
// which the daemon used to classify as Other and pause on, so recovery written for ProgressionOutOfOrder never matched
// it. A store recognizes its own progression table's duplicate key through ProgressionConflicts.AddClassifier.
public class ProgressionConflictTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private const string ProgressionTable = "fake_event_progression";

    static ProgressionConflictTests()
    {
        // What a store registers: a unique violation on its own progression table, and nothing else
        ProgressionConflicts.AddClassifier(recognizeFakeProgressionTable);
    }

    // Answers only for this test's fake driver exception, so it leaves every other test's exceptions alone
    private static bool? recognizeFakeProgressionTable(Exception exception)
        => exception is FakeUniqueViolation violation ? violation.TableName == ProgressionTable : null;

    // Stands in for a driver's unique violation, such as Npgsql's PostgresException with SQLSTATE 23505
    private sealed class FakeUniqueViolation(string tableName)
        : DbException($"23505: duplicate key value violates unique constraint \"pkey_{tableName}_name\"")
    {
        public string TableName { get; } = tableName;
        public override string SqlState => "23505";
        public override bool IsTransient => false;
    }

    // Stands in for the store's own wrapper around a failed command, such as MartenCommandException
    private sealed class FakeStoreCommandException(Exception inner)
        : Exception("Marten Command Failure", inner);

    [Fact]
    public void a_duplicate_key_on_the_progression_table_is_a_progression_conflict()
    {
        var failure = ShardFailure.For(new FakeStoreCommandException(new FakeUniqueViolation(ProgressionTable)), Now);

        failure.Category.ShouldBe(ShardFailureCategory.ProgressionOutOfOrder);
        failure.Event.ShouldBeNull();
        failure.RootExceptionType.ShouldContain(nameof(FakeUniqueViolation));

        // Restarting it races the other owner again
        failure.IsTransient.ShouldBeFalse();
    }

    [Fact]
    public void a_duplicate_key_inside_an_aggregate_is_found()
    {
        var aggregate = new AggregateException(new TimeoutException("timeout"),
            new FakeStoreCommandException(new FakeUniqueViolation(ProgressionTable)));

        ProgressionConflicts.IsProgressionConflict(aggregate).ShouldBeTrue();
        ShardFailure.For(aggregate, Now).Category.ShouldBe(ShardFailureCategory.ProgressionOutOfOrder);
    }

    [Fact]
    public void a_duplicate_key_on_a_projected_documents_table_is_not()
    {
        // A unique index on a projected document is the projection's fault, not a second runner
        var exception = new FakeStoreCommandException(new FakeUniqueViolation("mt_doc_trip"));

        ProgressionConflicts.IsProgressionConflict(exception).ShouldBeFalse();
        ShardFailure.For(exception, Now).Category.ShouldBe(ShardFailureCategory.Other);
    }

    [Fact]
    public void the_shared_out_of_order_exception_is_still_a_conflict_with_no_classifier()
    {
        ProgressionConflicts.IsProgressionConflict(new ProgressionProgressOutOfOrderException("Trip", 0, 5))
            .ShouldBeTrue();
        ProgressionConflicts.IsProgressionConflict(new InvalidOperationException("boom")).ShouldBeFalse();
    }

    [Fact]
    public void adding_the_same_classifier_twice_adds_it_once()
    {
        ProgressionConflicts.AddClassifier(recognizeFakeProgressionTable);
        ProgressionConflicts.AddClassifier(recognizeFakeProgressionTable);

        ProgressionConflicts.IsProgressionConflict(new FakeUniqueViolation(ProgressionTable)).ShouldBeTrue();
    }

    [Fact]
    public async Task an_agent_stops_rather_than_pauses_on_a_wrapped_progression_conflict()
    {
        await using var copy = new ShardCopy(new FakeProgressionTable());

        await copy.Agent.ReportCriticalFailureAsync(
            new FakeStoreCommandException(new FakeUniqueViolation(ProgressionTable)));

        copy.Agent.Status.ShouldBe(AgentStatus.Stopped);
        copy.Agent.Failure!.Category.ShouldBe(ShardFailureCategory.ProgressionOutOfOrder);
    }

    [Fact]
    public async Task two_copies_of_a_shard_racing_their_first_write_stop_the_loser_on_a_progression_conflict()
    {
        var table = new FakeProgressionTable();
        await using var first = new ShardCopy(table);
        await using var second = new ShardCopy(table);

        // Both copies start from no progression row and reach their first commit together
        await first.EnqueueFirstPageAsync();
        await second.EnqueueFirstPageAsync();

        await table.BothArrived.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        var loser = await waitForTheLoserAsync(first, second);
        var winner = ReferenceEquals(loser, first) ? second : first;

        loser.Agent.Status.ShouldBe(AgentStatus.Stopped);
        var failure = loser.Agent.Failure.ShouldNotBeNull();
        failure.Category.ShouldBe(ShardFailureCategory.ProgressionOutOfOrder);
        failure.IsTransient.ShouldBeFalse();

        winner.Agent.Failure.ShouldBeNull();
        winner.Agent.Status.ShouldBe(AgentStatus.Running);
        table.Rows[ShardCopy.Shard.Identity].ShouldBe(ShardCopy.Ceiling);
    }

    private static async Task<ShardCopy> waitForTheLoserAsync(ShardCopy first, ShardCopy second)
    {
        var deadline = DateTimeOffset.UtcNow.Add(TestTimeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (first.Agent.Failure != null) return first;
            if (second.Agent.Failure != null) return second;
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("Neither copy of the shard reported a failure");
    }

    // The progression table as Marten writes it at floor 0: a plain insert, keyed by the shard's identity
    private sealed class FakeProgressionTable
    {
        private readonly object _locker = new();
        private readonly TaskCompletionSource _bothArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public Dictionary<string, long> Rows { get; } = new();

        public Task BothArrived => _bothArrived.Task;

        public async Task InsertFirstRowAsync(string identity, long ceiling, CancellationToken token)
        {
            // Neither copy inserts until both are about to, which is the race from an empty progression
            if (Interlocked.Increment(ref _arrived) == 2) _bothArrived.TrySetResult();
            await _bothArrived.Task.WaitAsync(token);

            lock (_locker)
            {
                if (!Rows.TryAdd(identity, ceiling))
                {
                    throw new FakeStoreCommandException(new FakeUniqueViolation(ProgressionTable));
                }
            }
        }
    }

    private sealed class ShardCopy : IAsyncDisposable
    {
        public static readonly ShardName Shard = ShardName.Compose("Trip");
        public const long Ceiling = 5;

        private readonly ShardStateTracker _tracker = new(NullLogger.Instance);
        private readonly ISubscriptionExecution _execution;

        public ShardCopy(FakeProgressionTable table)
        {
            var store = Substitute.For<IEventStore<FakeOperations, FakeSession>>();
            store.ErrorHandlingOptions(Arg.Any<ShardExecutionMode>()).Returns(new ErrorHandlingOptions());
            store.StartProjectionBatchAsync(Arg.Any<EventRange>(), Arg.Any<IEventDatabase>(),
                    Arg.Any<ShardExecutionMode>(), Arg.Any<AsyncOptions>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var range = call.Arg<EventRange>();
                    var batch = Substitute.For<IProjectionBatch<FakeOperations, FakeSession>>();
                    batch.ExecuteAsync(Arg.Any<CancellationToken>())
                        .Returns(x => table.InsertFirstRowAsync(range.ShardName.Identity, range.SequenceCeiling,
                            x.Arg<CancellationToken>()));
                    return new ValueTask<IProjectionBatch<FakeOperations, FakeSession>>(batch);
                });

            _execution = new ProjectionExecution<FakeOperations, FakeSession>(Shard, new AsyncOptions(), store,
                Substitute.For<IEventDatabase>(), Substitute.For<IJasperFxProjection<FakeOperations>>(),
                NullLogger.Instance);

            Agent = new SubscriptionAgent(Shard, new AsyncOptions(), TimeProvider.System,
                Substitute.For<IEventLoader>(), _execution, _tracker, Substitute.For<ISubscriptionMetrics>(),
                NullLogger.Instance);
        }

        public SubscriptionAgent Agent { get; }

        public ValueTask EnqueueFirstPageAsync()
        {
            var page = new EventPage(0);
            page.CalculateCeiling(100, Ceiling);
            return _execution.EnqueueAsync(page, Agent);
        }

        public async ValueTask DisposeAsync()
        {
            await Agent.DisposeAsync();
            ((IDisposable)_tracker).Dispose();
        }
    }
}
