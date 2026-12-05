using System.Data.Common;
using System.Net.Sockets;
using System.Text.Json;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using Shouldly;

namespace EventTests.Daemon;

// wolverine#4986: a supervisor (Wolverine's node agent, CritterWatch) restarts a paused shard only when the
// failure is expected to clear on its own. ShardFailureCategory.Other cannot say that -- a pool timeout and a
// missing column both come out as Other -- so ShardFailure.IsTransient classifies it from the exception graph.
public class TransientFailuresTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);

    // Stands in for a driver exception: Npgsql, Microsoft.Data.SqlClient and Microsoft.Data.Sqlite all derive
    // from DbException and report IsTransient from the server's error code
    private sealed class DriverException(bool transient, string message = "driver failure") : DbException(message)
    {
        public override bool IsTransient => transient;
    }

    private static Event<AEvent> anEvent(long sequence = 42) => new(new AEvent())
    {
        Id = Guid.NewGuid(),
        Sequence = sequence,
        StreamId = Guid.NewGuid(),
        EventTypeName = "a_event"
    };

    [Fact]
    public void a_driver_exception_that_reports_itself_transient_is_transient()
    {
        TransientFailures.IsTransient(new DriverException(true)).ShouldBeTrue();
    }

    [Fact]
    public void a_driver_exception_that_does_not_is_not()
    {
        // A missing column, a constraint violation, a syntax error: needs an operator, not a restart
        TransientFailures.IsTransient(new DriverException(false)).ShouldBeFalse();
    }

    [Fact]
    public void timeouts_and_network_failures_are_transient()
    {
        TransientFailures.IsTransient(new TimeoutException()).ShouldBeTrue();
        TransientFailures.IsTransient(new SocketException()).ShouldBeTrue();
        TransientFailures.IsTransient(new IOException("Unable to read data from the transport connection")).ShouldBeTrue();
        TransientFailures.IsTransient(new EndOfStreamException()).ShouldBeTrue();
    }

    [Fact]
    public void file_system_failures_are_not()
    {
        TransientFailures.IsTransient(new FileNotFoundException()).ShouldBeFalse();
        TransientFailures.IsTransient(new DirectoryNotFoundException()).ShouldBeFalse();
    }

    [Fact]
    public void an_ordinary_exception_is_not()
    {
        TransientFailures.IsTransient(new InvalidOperationException()).ShouldBeFalse();
        TransientFailures.IsTransient(new DivideByZeroException()).ShouldBeFalse();
    }

    [Fact]
    public void finds_a_transient_fault_wrapped_in_a_store_exception()
    {
        // The usual shape: a store or daemon exception around the driver's
        var wrapped = new InvalidOperationException("projection batch failed",
            new InvalidOperationException("command failed", new DriverException(true)));

        TransientFailures.IsTransient(wrapped).ShouldBeTrue();
    }

    [Fact]
    public void finds_a_transient_fault_inside_an_aggregate()
    {
        var aggregate = new AggregateException(new DivideByZeroException(), new TimeoutException());

        TransientFailures.IsTransient(aggregate).ShouldBeTrue();
        TransientFailures.IsTransient(new AggregateException(new DivideByZeroException())).ShouldBeFalse();
    }

    [Fact]
    public void the_shard_failure_carries_the_classification()
    {
        // The production case: the pool ran dry during a large rebuild, which pauses the shard as Other
        var poolExhausted = ShardFailure.For(
            new InvalidOperationException("The connection pool has been exhausted", new TimeoutException()), Now);

        poolExhausted.Category.ShouldBe(ShardFailureCategory.Other);
        poolExhausted.IsTransient.ShouldBeTrue();

        var missingColumn = ShardFailure.For(new DriverException(false, "42703: column \"x\" does not exist"), Now);

        missingColumn.Category.ShouldBe(ShardFailureCategory.Other);
        missingColumn.IsTransient.ShouldBeFalse();
    }

    [Fact]
    public void the_classification_is_independent_of_the_category()
    {
        // A timeout in the projection's own lookup is still a single failing event, and still worth a retry
        var failure = ShardFailure.For(new ApplyEventException(anEvent(), new TimeoutException()), Now);

        failure.Category.ShouldBe(ShardFailureCategory.ApplyEvent);
        failure.IsTransient.ShouldBeTrue();

        ShardFailure.For(new ApplyEventException(anEvent(), new DivideByZeroException()), Now)
            .IsTransient.ShouldBeFalse();
    }

    private sealed class WeakDriverException() : Exception("a driver that does not implement IsTransient");

    [Fact]
    public void a_store_classifier_can_mark_its_driver_exception_transient()
    {
        TransientFailures.IsTransient(new WeakDriverException()).ShouldBeFalse();

        TransientFailures.AddClassifier(e => e is WeakDriverException ? true : null);

        TransientFailures.IsTransient(new WeakDriverException()).ShouldBeTrue();
        TransientFailures.IsTransient(new InvalidOperationException("wrapped", new WeakDriverException())).ShouldBeTrue();
    }

    private sealed class DeadlineException() : TimeoutException("a timeout this store knows will never clear");

    [Fact]
    public void a_store_classifier_overrides_the_built_in_rules_for_what_it_recognizes()
    {
        TransientFailures.IsTransient(new DeadlineException()).ShouldBeTrue();

        TransientFailures.AddClassifier(e => e is DeadlineException ? false : null);

        TransientFailures.IsTransient(new DeadlineException()).ShouldBeFalse();

        // ...and leaves everything else alone
        TransientFailures.IsTransient(new TimeoutException()).ShouldBeTrue();
    }

    [Fact]
    public void a_failure_serialized_before_the_flag_existed_reads_back_as_not_transient()
    {
        // Conservative on purpose: nothing restarts an old failure automatically
        // A transient failure, written the way it was before the property existed
        var node = System.Text.Json.Nodes.JsonNode.Parse(
            JsonSerializer.Serialize(ShardFailure.For(new TimeoutException(), Now)))!.AsObject();
        node.Remove(nameof(ShardFailure.IsTransient)).ShouldBeTrue();

        var failure = JsonSerializer.Deserialize<ShardFailure>(node.ToJsonString())!;

        failure.IsTransient.ShouldBeFalse();
    }

    [Fact]
    public void the_flag_survives_a_round_trip()
    {
        var failure = ShardFailure.For(new TimeoutException(), Now);

        var copy = JsonSerializer.Deserialize<ShardFailure>(JsonSerializer.Serialize(failure))!;

        copy.IsTransient.ShouldBeTrue();
    }
}

// jasperfx#1339: a large multi-tenant rebuild parked shards for good on two failures TransientFailures did not count:
// PostgreSQL's 57014 query_canceled ("canceling statement due to user request"), and the ObjectDisposedException a
// command gets from a socket the driver broke underneath it. Both clear on a restart, unless the shard was being stopped.
public class TransientFailures_cancelled_statements_and_broken_sockets
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    // Npgsql's PostgresException reports 57014 with IsTransient false, which is the case this covers
    private sealed class QueryCanceledException() : DbException("57014: canceling statement due to user request")
    {
        public override string SqlState => "57014";
        public override bool IsTransient => false;
    }

    private sealed class MissingColumnException() : DbException("42703: column \"x\" does not exist")
    {
        public override string SqlState => "42703";
        public override bool IsTransient => false;
    }

    // What Npgsql's NpgsqlReadBuffer.set_Timeout throws once the connection's socket is gone: the real exception,
    // from a real disposed socket, so the object name is whatever the runtime puts there
    private static ObjectDisposedException disposedSocket()
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        socket.Dispose();

        return Should.Throw<ObjectDisposedException>(() => socket.ReceiveTimeout = 1000);
    }

    [Fact]
    public void a_cancelled_statement_is_transient()
    {
        TransientFailures.IsTransient(new QueryCanceledException()).ShouldBeTrue();
    }

    [Fact]
    public void a_cancelled_statement_wrapped_in_a_store_exception_is_transient()
    {
        // "Marten Command Failure: update public.mt_event_progression ... 57014: canceling statement due to user request"
        var wrapped = new InvalidOperationException("Marten Command Failure", new QueryCanceledException());

        TransientFailures.IsTransient(wrapped).ShouldBeTrue();
        ShardFailure.For(wrapped, Now).IsTransient.ShouldBeTrue();
    }

    [Fact]
    public void other_permanent_sql_states_are_still_not_transient()
    {
        TransientFailures.IsTransient(new MissingColumnException()).ShouldBeFalse();
    }

    [Fact]
    public void a_disposed_socket_is_transient()
    {
        var disposed = disposedSocket();

        TransientFailures.IsTransient(disposed).ShouldBeTrue();
        TransientFailures.IsTransient(new InvalidOperationException("batch failed", disposed)).ShouldBeTrue();
        ShardFailure.For(disposed, Now).IsTransient.ShouldBeTrue();
    }

    [Fact]
    public void network_streams_count_as_sockets()
    {
        TransientFailures.IsTransient(new ObjectDisposedException(typeof(NetworkStream).FullName)).ShouldBeTrue();
        TransientFailures.IsTransient(new ObjectDisposedException(typeof(System.Net.Security.SslStream).FullName))
            .ShouldBeTrue();
    }

    [Fact]
    public void any_other_disposed_object_is_not_transient()
    {
        // A session or a connection used after it was disposed is a stop or a bug, and a restart would not fix a bug
        TransientFailures.IsTransient(new ObjectDisposedException("SomeSession")).ShouldBeFalse();
        TransientFailures.IsTransient(new ObjectDisposedException(null)).ShouldBeFalse();
    }

    [Fact]
    public void neither_is_transient_when_the_shard_was_being_stopped()
    {
        // The shard's own stop cancelled the statement or closed the connection: restarting it would undo the stop
        TransientFailures.IsTransient(new QueryCanceledException(), shardWasStopping: true).ShouldBeFalse();
        TransientFailures.IsTransient(disposedSocket(), shardWasStopping: true).ShouldBeFalse();
        TransientFailures.IsTransient(new OperationCanceledException(), shardWasStopping: true).ShouldBeFalse();

        ShardFailure.For(new QueryCanceledException(), Now, shardWasStopping: true).IsTransient.ShouldBeFalse();
        ShardFailure.For(new QueryCanceledException(), Now, shardWasStopping: false).IsTransient.ShouldBeTrue();
    }

    [Fact]
    public void a_stop_does_not_change_a_failure_that_is_not_its_doing()
    {
        // A timeout is not a side effect of a stop, so it is still worth a restart
        TransientFailures.IsTransient(new TimeoutException(), shardWasStopping: true).ShouldBeTrue();
        TransientFailures.IsTransient(new MissingColumnException(), shardWasStopping: true).ShouldBeFalse();
    }
}
