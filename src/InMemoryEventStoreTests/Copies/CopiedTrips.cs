using System.Collections.Concurrent;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Documents;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Switchovers;
using JasperFx.Events.Projections.Definitions;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace InMemoryEventStoreTests.Copies;

public record TripMoved(int Miles);

public record TripPoisoned;

/// <summary>An event that the projection raises for every <see cref="TripMoved" />.</summary>
public record TripNoted(long Sequence);

public record TripReported(string By, Guid Trip, long Sequence);

public abstract class CopiedDocument
{
    public Guid Id { get; set; }

    /// <summary>The sequence of every event that was applied, in the order it was.</summary>
    public List<long> Sequences { get; set; } = new();

    /// <summary>The live tables get this from <see cref="CopiedTrips.SpoilTheLiveDocumentsAsync{T}" />. A copy never has it.</summary>
    public bool IsOld { get; set; }
}

public class CopiedTrip : CopiedDocument;

public class CopiedTotal : CopiedDocument;

/// <summary>Publishes a message and raises an event for every trip that moved, so each can be counted.</summary>
public partial class CopiedTripProjection : SingleStreamProjection<CopiedTrip, Guid>
{
    // By the store, because the tests run side by side
    public ConcurrentDictionary<Guid, bool> Poisoned { get; } = new();

    public CopiedTripProjection() => Name = "Trips";

    public void Apply(IEvent<TripMoved> e, CopiedTrip trip) => trip.Sequences.Add(e.Sequence);

    public void Apply(IEvent<TripNoted> e, CopiedTrip trip) => trip.Sequences.Add(e.Sequence);

    public void Apply(IEvent<TripPoisoned> e, CopiedTrip trip)
    {
        if (Poisoned.ContainsKey(e.StreamId)) throw new InvalidOperationException("poisoned");
        trip.Sequences.Add(e.Sequence);
    }

    public override ValueTask RaiseSideEffects(IInMemoryDocumentSession operations, IEventSlice<CopiedTrip> slice)
    {
        foreach (var e in slice.Events().Where(x => x.Data is TripMoved))
        {
            slice.PublishMessage(new TripReported(Name, e.StreamId, e.Sequence));
            slice.AppendEvent(new TripNoted(e.Sequence));
        }

        return ValueTask.CompletedTask;
    }
}

public partial class CopiedTotalProjection : SingleStreamProjection<CopiedTotal, Guid>
{
    public CopiedTotalProjection() => Name = "Totals";

    public void Apply(IEvent<TripMoved> e, CopiedTotal total) => total.Sequences.Add(e.Sequence);

    public override ValueTask RaiseSideEffects(IInMemoryDocumentSession operations, IEventSlice<CopiedTotal> slice)
    {
        // A member of a composite is given the events of the other members too
        foreach (var e in slice.Events().Where(x => x.Data is TripMoved))
        {
            slice.PublishMessage(new TripReported(Name, e.StreamId, e.Sequence));
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>Counts a message when the batch that published it has committed.</summary>
public class CountingOutbox : IMessageOutbox
{
    public ConcurrentQueue<object> Sent { get; } = new();

    public ValueTask<IMessageBatch> CreateBatch(IDocumentSessionOperations session)
        => ValueTask.FromResult<IMessageBatch>(new Batch(this));

    private class Batch(CountingOutbox parent) : IMessageBatch
    {
        private readonly ConcurrentQueue<object> _messages = new();

        public ValueTask PublishAsync<T>(T message, string tenantId)
        {
            _messages.Enqueue(message!);
            return ValueTask.CompletedTask;
        }

        public Task BeforeCommitAsync(CancellationToken token) => Task.CompletedTask;

        public Task AfterCommitAsync(CancellationToken token)
        {
            while (_messages.TryDequeue(out var message)) parent.Sent.Enqueue(message);
            return Task.CompletedTask;
        }
    }
}

/// <summary>
/// One store with a projection that publishes and raises for every event, and as many daemons on it as a test wants.
/// </summary>
public abstract class CopiedTrips : IAsyncLifetime
{
    protected static readonly TimeSpan Timeout = 30.Seconds();

    protected readonly InMemoryDocumentStore theStore = new() { SupportsProjectionSwitchovers = true };
    protected readonly CountingOutbox theOutbox = new();
    protected readonly CopiedTripProjection theProjection = new();
    protected readonly List<Guid> theTrips = [];
    private readonly List<IProjectionDaemon> _nodes = [];

    /// <summary>What has a copy in this class: the projection, or a composite it is in.</summary>
    protected virtual string TheName => "Trips";

    protected virtual uint TheVersion => 1;

    /// <summary>Which events have side effects, by their sequence. All of them, except behind a prior version.</summary>
    protected Func<long, bool> theOwed = _ => true;

    protected CopiedTrips()
    {
        theStore.MessageOutbox = theOutbox;
        theStore.Events.AddEventType(typeof(TripMoved));
        theStore.Events.AddEventType(typeof(TripNoted));
        theStore.Events.AddEventType(typeof(TripPoisoned));

        var projections = theStore.Projections;
        projections.FastPollingTime = 20.Milliseconds();
        projections.SlowPollingTime = 20.Milliseconds();
        projections.SwitchoverPolling.Idle = 100.Milliseconds();
        projections.SwitchoverPolling.Active = 50.Milliseconds();
        projections.SwitchoverPolling.Switching = 20.Milliseconds();
        projections.SwitchoverPolling.Report = 1.Seconds();
        projections.SwitchoverPolling.FirstRetry = 50.Milliseconds();
        projections.SwitchoverPolling.LongestRetry = 200.Milliseconds();

        Configure(projections);
    }

    protected virtual void Configure(InMemoryProjectionGraph projections)
        => projections.Add(theProjection, ProjectionLifecycle.Async);

    public virtual ValueTask InitializeAsync()
    {
        for (var i = 0; i < 5; i++) theTrips.Add(Guid.NewGuid());
        return ValueTask.CompletedTask;
    }

    public virtual async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes.ToArray()) await StopNodeAsync(node);
    }

    protected IReadOnlyList<IProjectionDaemon> Nodes => _nodes.ToArray();

    protected ProjectionSwitchovers TheCopies => theStore.ProjectionSwitchovers();

    protected IEventDatabase TheDatabase => theStore.Database;

    protected IProjectionCopyStorage TheStorage => theStore.ProjectionCopyStorageFor(theStore.Database);

    protected async Task<IProjectionDaemon> StartNodeAsync(ProjectionStart start = ProjectionStart.All)
    {
        var node = await theStore.BuildProjectionDaemonAsync(logger: NullLogger.Instance);
        _nodes.Add(node);
        if (start == ProjectionStart.All) await node.StartAllAsync();
        return node;
    }

    protected enum ProjectionStart { All, Nothing }

    /// <summary>
    /// A running node and trips that moved. The node is first, because a composite that starts with a history replays it
    /// without side effects (marten#4729). And the first event of every trip is processed before the next one is
    /// appended: a side effect raised to a stream that the same batch starts has a fixed version there, so an append at
    /// the same time makes the batch fail.
    /// </summary>
    protected async Task<IProjectionDaemon> StartNodeAndMoveAsync(int times)
    {
        var node = await StartNodeAsync();
        await MoveAsync();
        await WaitForTheLiveSideAsync();
        await MoveAsync(times - 1);
        await WaitForTheLiveSideAsync();
        return node;
    }

    protected async Task StopNodeAsync(IProjectionDaemon node)
    {
        _nodes.Remove(node);
        await node.StopAllAsync();
        node.Dispose();
    }

    /// <summary>As when the process is gone: nothing is drained, reported or given back.</summary>
    protected void Crash(IProjectionDaemon node)
    {
        _nodes.Remove(node);
        node.Dispose();
    }

    protected async Task MoveAsync(int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            foreach (var trip in theTrips)
            {
                await using var session = theStore.LightweightSession();
                session.Events.Append(trip, new TripMoved(i + 1));
                await session.SaveChangesAsync();
            }
        }
    }

    protected async Task AppendAsync(Guid trip, object e)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(trip, e);
        await session.SaveChangesAsync();
    }

    protected async Task<ProjectionCopyRecord?> RecordAsync()
        => (await TheStorage.FetchAsync(default)).Find(TheName, TheVersion);

    protected async Task<ProjectionSwitchoverStatus> StatusAsync() => (await TheCopies.ReadStatusAsync(TheName)).Single();

    protected static async Task WaitForAsync(Func<Task<bool>> condition, string what, Func<string>? state = null)
    {
        var deadline = DateTimeOffset.UtcNow + Timeout;
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException($"Waited in vain until {what}. {state?.Invoke()}");
            await Task.Delay(20);
        }
    }

    protected async Task WaitForStateAsync(ProjectionCopyState? state)
        => await WaitForAsync(async () => (await RecordAsync())?.State == state, $"the copy is {state?.ToString() ?? "gone"}");

    protected async Task WaitUntilReadyAsync()
    {
        try
        {
            await WaitForAsync(async () => (await StatusAsync()) is { Ready: true, ReadySince: not null, LastComparison: not null },
                "the copy is ready");
        }
        catch (TimeoutException e)
        {
            throw new TimeoutException($"{e.Message}: {string.Join("; ", (await StatusAsync()).NotReady)}");
        }
    }

    /// <summary>Every live shard has processed every event, those it raised too.</summary>
    protected async Task WaitForTheLiveSideAsync()
        => await WaitForAsync(() =>
        {
            var highest = theStore.HighestEventSequence();

            // A batch that commits while the positions are read moves its shard to the last event and raises new ones at
            // the same time, and those are not processed yet
            return Task.FromResult(((IEventStore)theStore).RegisteredShardNames()
                .All(x => theStore.ProgressionFor(x.Identity) == highest) && theStore.HighestEventSequence() == highest);
        }, "the live shards are at the last event", whereTheLiveSideIs);

    private string whereTheLiveSideIs()
        => $"the last event is {theStore.HighestEventSequence()}, " + string.Join(", ",
                ((IEventStore)theStore).RegisteredShardNames()
                .Select(x => $"{x.Identity} at {theStore.ProgressionFor(x.Identity)}")
                .Concat(_nodes.SelectMany(n => n.CurrentAgents()).Select(x => $"{x.Name.Identity} {x.Status}")));

    protected static void ShouldHaveSucceeded(IReadOnlyList<ProjectionSwitchoverResult> results)
        => results.Single().Succeeded.ShouldBeTrue(string.Join("; ", results.Single().Problems));

    protected async Task<ProjectionSwitchoverResult> SwitchAsync() => (await TheCopies.SwitchAsync(TheName)).Single();

    protected async Task StartCopyAsync(Action<SwitchoverOptions>? configure = null)
    {
        var options = new SwitchoverOptions();
        configure?.Invoke(options);
        ShouldHaveSucceeded(await TheCopies.StartAsync(TheName, options));
    }

    /// <summary>Marks every live document, so that it can be told from the one a copy built.</summary>
    protected async Task SpoilTheLiveDocumentsAsync<T>() where T : CopiedDocument
    {
        await using var session = theStore.LightweightSession();
        foreach (var document in session.Query<T>().ToList())
        {
            document.IsOld = true;
            session.Store(document);
        }

        await session.SaveChangesAsync();
    }

    protected async Task<T?> LoadAsync<T>(Guid id) where T : CopiedDocument
    {
        await using var session = theStore.QuerySession();
        return await session.LoadAsync<T>(id);
    }

    protected string DefinitionJson() => ((IEventStore)theStore).ProjectionDefinitions().Single(x => x.Name == TheName).ToJson();

    /// <summary>What a build with another Apply method would have.</summary>
    protected string OtherDefinition()
    {
        var mine = ProjectionDefinition.FromJson(DefinitionJson());
        return new ProjectionDefinition(mine.Name, mine.Version, mine.Scheme, mine.Code, mine.CodeNotes,
            mine.Components.Append(new KeyValuePair<string, string>("test", "other")), mine.Members).ToJson();
    }

    protected long[] SequencesOf(Guid trip, params Type[] types)
        => theStore.EventsForShard(0, long.MaxValue, int.MaxValue, new EventFilterable(), new ShardName("Trips"))
            .Where(x => x.StreamId == trip && types.Contains(x.EventType)).Select(x => x.Sequence).ToArray();

    /// <summary>
    /// The heart of all of this: one message and one raised event for every event, whenever it was appended, and every
    /// event exactly once in its document.
    /// </summary>
    protected async Task AssertEveryEventCountedOnceAsync()
    {
        await WaitForTheLiveSideAsync();

        // The outbox hears of a batch after its commit
        var moves = theTrips.SelectMany(x => SequencesOf(x, typeof(TripMoved))).Where(theOwed).Order().ToArray();
        await WaitForAsync(() => Task.FromResult(Reported("Trips").Length >= moves.Length), "every message was sent");

        Reported("Trips").ShouldBe(moves);
        theStore.EventsForShard(0, long.MaxValue, int.MaxValue, new EventFilterable(), new ShardName("Trips"))
            .Select(x => x.Data).OfType<TripNoted>().Select(x => x.Sequence).Order().ShouldBe(moves);

        foreach (var trip in theTrips)
        {
            var document = await LoadAsync<CopiedTrip>(trip);
            document.ShouldNotBeNull();
            document.Sequences.ShouldBe(SequencesOf(trip, typeof(TripMoved), typeof(TripNoted), typeof(TripPoisoned)),
                false, whereTheLiveSideIs());
        }
    }

    protected long[] Reported(string by)
        => theOutbox.Sent.OfType<TripReported>().Where(x => x.By == by).Select(x => x.Sequence).Order().ToArray();

    protected async Task AssertTheDocumentsAreAsync(bool old)
    {
        foreach (var trip in theTrips) (await LoadAsync<CopiedTrip>(trip))!.IsOld.ShouldBe(old);
    }

    /// <summary>Appends for as long as <paramref name="action" /> runs.</summary>
    protected async Task WhileAppendingAsync(Func<Task> action)
    {
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await MoveAsync();
                await Task.Delay(5);
            }
        });

        try
        {
            await action();
        }
        finally
        {
            await stop.CancelAsync();
            await writer;
        }
    }
}
