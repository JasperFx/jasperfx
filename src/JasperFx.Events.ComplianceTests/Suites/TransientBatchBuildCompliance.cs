using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Transient batch build fixtures

public record TransientBatchTallied;

/// <summary>
/// Fails its stream's event the way <see cref="TransientBatchFaults" /> says, then applies it, so a fact can make a
/// projection batch fail to build a set number of times.
/// </summary>
public partial class TransientBatchTally
{
    public Guid Id { get; set; }
    public int Applied { get; set; }

    public void Apply(IEvent<TransientBatchTallied> e)
    {
        TransientBatchFaults.Visit(e.StreamId);
        Applied++;
    }
}

/// <summary>
/// The fault switch for <see cref="TransientBatchBuildCompliance{TFixture,TOperations,TQuerySession}" />: how many
/// times a stream's event throws, what it throws, and how many times it was visited. Static and keyed by stream,
/// because the daemon builds the aggregate itself and every store runs suites in parallel.
/// </summary>
public static class TransientBatchFaults
{
    private static readonly ConcurrentDictionary<Guid, Fault> _faults = new();

    public static void Fail(Guid stream, int times, Func<Exception> exception)
        => _faults[stream] = new Fault(times, exception);

    public static int Attempts(Guid stream) => _faults.TryGetValue(stream, out var fault) ? fault.Attempts : 0;

    public static void Forget(Guid stream) => _faults.TryRemove(stream, out _);

    public static void Visit(Guid stream)
    {
        if (!_faults.TryGetValue(stream, out var fault)) return;

        var attempt = Interlocked.Increment(ref fault.Attempts);
        if (attempt <= fault.Times) throw fault.Exception();
    }

    private sealed class Fault(int times, Func<Exception> exception)
    {
        public readonly int Times = times;
        public readonly Func<Exception> Exception = exception;
        public int Attempts;
    }
}

#endregion

/// <summary>
/// jasperfx#1256 and jasperfx#1482: a projection batch whose build fails transiently (an exhausted connection pool on
/// Marten, a busy database on Fisher) is built again through the store's daemon batch pipeline
/// (<see cref="IEventStore{TOperations,TQuerySession}.ResiliencePipeline" />) under every error policy. Only once that
/// pipeline gives up does the shard pause, with <see cref="ShardFailure.IsTransient" /> true, and the stream is neither
/// parked nor dead-lettered, because the failure was not the event's fault.
/// </summary>
/// <remarks>
/// <para>
/// Ported from Marten's <c>DaemonTests.Resiliency.transient_batch_build_failures</c> and Fisher's
/// <c>Fisher.Tests.Projections.transient_batch_build_failures</c>, which assert the same three things: built again,
/// paused as transient once the pipeline gives up, and a failure that is not transient never handed to the pipeline.
/// Marten's facts about its own pipeline API (<c>ConfigureDaemonPolly</c>, an event projection failing from projection
/// code) stay in Marten.
/// </para>
/// <para>
/// Two things are each store's own, so the fixture names them:
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.CreateTransientBatchBuildException" />, the
/// exception the store's driver throws for a fault that clears on its own, and
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.DaemonBatchRetryAttempts" />, how many times the
/// store's default pipeline builds a batch again.
/// </para>
/// </remarks>
[RequiresCapability("SupportsTransientBatchRetry")]
public abstract class TransientBatchBuildCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_transient_batches";
        config.AddEventType<TransientBatchTallied>();
        config.Snapshot<TransientBatchTally>(SnapshotLifecycle.Async);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private readonly System.Collections.Generic.List<Guid> _streams = new();

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        foreach (var stream in _streams) TransientBatchFaults.Forget(stream);
    }

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsTransientBatchRetry,
            "This event store does not build a projection batch again after a transient failure (jasperfx#1256)");
    }

    private ShardName theShard => EventStore.RegisteredShardNames().Single();

    private async Task<Guid[]> streamsAsync(int count)
    {
        var streams = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        _streams.AddRange(streams);

        await using var session = OpenSession();
        foreach (var stream in streams)
        {
            EventsFor(session).StartStream<TransientBatchTally>(stream, new TransientBatchTallied());
        }

        await SaveChangesAsync(session);
        return streams;
    }

    private async Task<int> appliedAsync(Guid stream)
    {
        await using var session = OpenSession();
        return (await LoadDocumentAsync<TransientBatchTally>(session, stream)).ShouldNotBeNull().Applied;
    }

    private async Task<int> parkedAsync()
    {
        if (!theFixture.SupportsParkedIdentities) return 0;

        var count = 0;
        foreach (var database in await EventStore.AllDatabases())
        {
            count += (await database.FetchParkedIdentitiesAsync(new ParkedIdentityQuery(), Cancellation)).Count;
        }

        return count;
    }

    private async Task<int> deadLettersAsync()
    {
        var count = 0;
        foreach (var database in await EventStore.AllDatabases())
        {
            count += (await database.QueryDeadLetterEventsAsync(theShard, null, 0, 100, Cancellation)).Count;
        }

        return count;
    }

    private static bool isPaused(ShardState state) => state.Action == ShardAction.Paused;

    private static string rootTypeOf(Exception exception)
    {
        while (exception.InnerException != null) exception = exception.InnerException;
        return exception.GetType().FullNameInCode();
    }

    public static TheoryData<ProjectionErrorAction> Policies => new()
    {
        ProjectionErrorAction.Park, ProjectionErrorAction.Pause, ProjectionErrorAction.Skip
    };

    /// <summary>
    /// A batch that fails twice with the store's transient exception is built a third time and commits, under every
    /// error policy. The other streams in the batch are applied once, nothing pauses, and nothing is parked or
    /// dead-lettered.
    /// </summary>
    [Theory]
    [MemberData(nameof(Policies))]
    public async Task a_transient_failure_while_building_a_batch_is_built_again(ProjectionErrorAction policy)
    {
        SkipUnlessSupported();
        Store.ContinuousErrors.ApplyErrors = policy;

        var streams = await streamsAsync(3);
        TransientBatchFaults.Fail(streams[0], 2, theFixture.CreateTransientBatchBuildException);

        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        // Failed twice, and the third build committed
        TransientBatchFaults.Attempts(streams[0]).ShouldBe(3);
        foreach (var stream in streams) (await appliedAsync(stream)).ShouldBe(1);

        daemon.Tracker.CurrentStates().Where(isPaused).ShouldBeEmpty();
        (await parkedAsync()).ShouldBe(0);
        (await deadLettersAsync()).ShouldBe(0);
    }

    /// <summary>
    /// A transient failure that lasts longer than the store's default pipeline retries pauses the shard as transient,
    /// after the first build and every retry, naming the driver's exception. It is not the event's fault, so the
    /// stream is neither parked nor dead-lettered whatever the error policy says.
    /// </summary>
    [Theory]
    [MemberData(nameof(Policies))]
    public async Task a_transient_failure_that_outlasts_the_pipeline_pauses_the_shard_as_transient(
        ProjectionErrorAction policy)
    {
        SkipUnlessSupported();
        Store.ContinuousErrors.ApplyErrors = policy;

        var streams = await streamsAsync(2);
        TransientBatchFaults.Fail(streams[0], int.MaxValue, theFixture.CreateTransientBatchBuildException);

        var daemon = await StartDaemonAsync();
        var state = await daemon.Tracker.WaitForShardCondition(isPaused, "a paused shard", _timeout);

        var failure = state.Failure.ShouldNotBeNull();
        failure.IsTransient.ShouldBeTrue();
        failure.RootExceptionType.ShouldBe(rootTypeOf(theFixture.CreateTransientBatchBuildException()));

        // The first build, and every retry the store's default pipeline allows
        TransientBatchFaults.Attempts(streams[0]).ShouldBe(1 + theFixture.DaemonBatchRetryAttempts);

        (await parkedAsync()).ShouldBe(0);
        (await deadLettersAsync()).ShouldBe(0);
    }

    /// <summary>
    /// A failure in the projection's own code is not transient, so it is never handed to the pipeline: the stream is
    /// parked on the first build. From Marten's copy; gated on parking as well.
    /// </summary>
    [Fact]
    public async Task a_failure_that_is_not_transient_is_not_built_again()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsParkedIdentities,
            "This event store does not implement the parked-identity seams (marten#6003)");
        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Park;

        var streams = await streamsAsync(1);
        TransientBatchFaults.Fail(streams[0], int.MaxValue,
            () => new InvalidOperationException("a bug in the projection"));

        await StartDaemonAsync();

        var deadline = DateTimeOffset.UtcNow.Add(_timeout);
        while (DateTimeOffset.UtcNow < deadline && await parkedAsync() == 0)
        {
            await Task.Delay(100, Cancellation);
        }

        // Parked on the first build, never handed to the pipeline
        (await parkedAsync()).ShouldBe(1);
        TransientBatchFaults.Attempts(streams[0]).ShouldBe(1);
    }
}
