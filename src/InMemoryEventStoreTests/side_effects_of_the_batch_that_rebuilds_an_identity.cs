using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace InMemoryEventStoreTests;

public record BellRung(int Number);

public record BellTaken;

public record BellCracked;

/// <summary>The side effect: one for every ring, with the rings the document had by then.</summary>
public record BellHeard(int Number, int? Rings);

public class Bell
{
    public Guid Id { get; set; }
    public int Rings { get; set; }

    internal static void Tell(IEventSlice<Bell> slice)
    {
        foreach (var e in slice.Events().OfType<IEvent<BellRung>>())
        {
            slice.AppendEvent(e.StreamId, new BellHeard(e.Data.Number, slice.Snapshot?.Rings));
        }
    }
}

public partial class BellProjection : SingleStreamProjection<Bell, Guid>
{
    public BellProjection() => DeleteEvent<BellTaken>();

    public void Apply(BellRung _, Bell bell) => bell.Rings++;
    public void Apply(BellCracked _, Bell bell) => throw new InvalidOperationException("cracked");

    public override ValueTask RaiseSideEffects(IInMemoryDocumentSession operations, IEventSlice<Bell> slice)
    {
        Bell.Tell(slice);
        return ValueTask.CompletedTask;
    }
}

public partial class BellTowerProjection : MultiStreamProjection<Bell, Guid>
{
    public BellTowerProjection()
    {
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Identity<IEvent<BellRung>>(x => x.StreamId);
        Identity<IEvent<BellTaken>>(x => x.StreamId);
        Identity<IEvent<BellCracked>>(x => x.StreamId);
        DeleteEvent<BellTaken>();
    }

    public void Apply(BellRung _, Bell bell) => bell.Rings++;
    public void Apply(BellCracked _, Bell bell) => throw new InvalidOperationException("cracked");

    public override ValueTask RaiseSideEffects(IInMemoryDocumentSession operations, IEventSlice<Bell> slice)
    {
        Bell.Tell(slice);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// jasperfx#1584: every event has its side effects once in a running shard, whether or not somebody rebuilds its document
/// at the time.
/// </summary>
public class side_effects_of_the_batch_that_rebuilds_an_identity : IAsyncDisposable
{
    private readonly InMemoryDocumentStore theStore = new();
    private readonly ISubscriptionAgent theAgent = Substitute.For<ISubscriptionAgent>();
    private readonly Guid theBell = Guid.NewGuid();
    private ISubscriptionExecution theExecution = null!;
    private IIdentityRebuilder theRebuilder = null!;
    private IEventLoader theLoader = null!;
    private AsyncShard<IInMemoryDocumentSession, IInMemoryQuerySession> theShard = null!;
    private long theCommitted;

    public async ValueTask DisposeAsync() => await theExecution.DisposeAsync();

    private async Task startAsync(bool multiStream)
    {
        foreach (var type in (Type[])[typeof(BellRung), typeof(BellTaken), typeof(BellCracked), typeof(BellHeard)])
        {
            theStore.Events.AddEventType(type);
        }

        theStore.Projections.Errors.ApplyErrors = ProjectionErrorAction.Skip;
        if (multiStream) theStore.Projections.Add(new BellTowerProjection(), ProjectionLifecycle.Async);
        else theStore.Projections.Add(new BellProjection(), ProjectionLifecycle.Async);

        theShard = theStore.AllShards().Single();
        var database = (await theStore.AllDatabases()).Single();
        theExecution = theShard.Factory.BuildExecution(theStore, database, NullLogger.Instance, theShard.Name);
        theExecution.TryGetIdentityRebuilder(out var rebuilder).ShouldBeTrue();
        theRebuilder = rebuilder!;
        theLoader = theStore.BuildEventLoader(database, NullLogger.Instance, theShard.Filters, theShard.Options);
        theAgent.Name.Returns(theShard.Name);
        theAgent.Metrics.Returns(Substitute.For<ISubscriptionMetrics>());

        await appendAsync(theBell, new BellRung(1));
        await processAsync();
        (await heardAsync()).ShouldBe([(1, 1)]);
    }

    private async Task appendAsync(Guid stream, params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(stream, events);
        await session.SaveChangesAsync();
    }

    private async Task processAsync()
    {
        var page = await theLoader.LoadAsync(new EventRequest
        {
            Floor = theCommitted,
            HighWater = theStore.HighestEventSequence(),
            BatchSize = 100,
            Name = theShard.Name,
            ErrorOptions = new ErrorHandlingOptions(),
            Metrics = theAgent.Metrics
        }, CancellationToken.None);
        await theExecution.ProcessRangeAsync(new EventRange(theAgent, page.Floor, page.Ceiling) { Events = page });
        theCommitted = page.Ceiling;
    }

    private async Task<Task> submitAsync()
    {
        var ticket = new IdentityRebuildTicket(theShard.Name.Name,
            new IdentityRebuildRequest(StorageConstants.DefaultTenantId, theBell));
        var ready = new TaskCompletionSource();
        theRebuilder.Submit(ticket, theCommitted, () =>
        {
            ready.TrySetResult();
            return Task.CompletedTask;
        });
        await Task.WhenAny(ready.Task, ticket.Task).WaitAsync(TimeSpan.FromSeconds(10));
        return ticket.Task;
    }

    private async Task<(int Number, int? Rings)[]> heardAsync()
    {
        await using var query = theStore.QuerySession();
        return (await query.Events.FetchStreamAsync(theBell)).Select(x => x.Data).OfType<BellHeard>()
            .Select(x => (x.Number, x.Rings)).ToArray();
    }

    private async Task<int?> ringsAsync()
    {
        await using var query = theStore.QuerySession();
        return (await query.LoadAsync<Bell>(theBell))?.Rings;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task run_for_the_events_that_arrive_with_the_rebuild(bool multiStream, bool rebuilds)
    {
        await startAsync(multiStream);

        var done = rebuilds ? await submitAsync() : Task.CompletedTask;
        await appendAsync(theBell, new BellRung(2));
        await processAsync();
        await done.WaitAsync(TimeSpan.FromSeconds(10));
        await appendAsync(theBell, new BellRung(3));
        await processAsync();

        (await ringsAsync()).ShouldBe(3);
        (await heardAsync()).ShouldBe([(1, 1), (2, 2), (3, 3)]);
    }

    // The first build raises them too, and goes with its batch when an event of another identity fails
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task are_not_written_twice_when_the_batch_is_built_again(bool multiStream, bool rebuilds)
    {
        await startAsync(multiStream);

        var done = rebuilds ? await submitAsync() : Task.CompletedTask;
        await appendAsync(theBell, new BellRung(2));
        await appendAsync(Guid.NewGuid(), new BellCracked());
        await processAsync();
        await done.WaitAsync(TimeSpan.FromSeconds(10));
        await theAgent.Received(1).RecordDeadLetterEventAsync(Arg.Any<DeadLetterEvent>());

        (await ringsAsync()).ShouldBe(2);
        (await heardAsync()).ShouldBe([(1, 1), (2, 2)]);
    }

    // A deletion that arrives with the rebuild, before and after the ring
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task are_the_same_as_without_a_rebuild_when_the_document_goes(bool multiStream, bool comesBack)
    {
        var seen = new List<(int Number, int? Rings)[]>();
        await startAsync(multiStream);

        object[] events = comesBack ? [new BellTaken(), new BellRung(2)] : [new BellRung(2), new BellTaken()];
        await appendAsync(theBell, events);
        await processAsync();
        var rings = await ringsAsync();
        seen.Add(await heardAsync());

        // Once more with a rebuild, from one ring again
        await appendAsync(theBell, new BellTaken(), new BellRung(1));
        await processAsync();
        var before = (await heardAsync()).Length;
        var done = await submitAsync();
        await appendAsync(theBell, events);
        await processAsync();
        await done.WaitAsync(TimeSpan.FromSeconds(10));

        (await ringsAsync()).ShouldBe(rings);
        (await heardAsync())[before..].ShouldBe(seen[0][1..]);
    }

    [Fact]
    public async Task stay_quiet_while_the_shard_suppresses_them()
    {
        await startAsync(false);
        theAgent.SideEffectsSuppressed.Returns(true);

        var done = await submitAsync();
        await appendAsync(theBell, new BellRung(2));
        await processAsync();
        await done.WaitAsync(TimeSpan.FromSeconds(10));

        (await ringsAsync()).ShouldBe(2);
        (await heardAsync()).ShouldBe([(1, 1)]);
    }
}
