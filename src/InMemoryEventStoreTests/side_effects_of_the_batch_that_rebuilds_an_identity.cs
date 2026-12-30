using System.Collections.Concurrent;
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

public class Bell
{
    public Guid Id { get; set; }
    public int Rings { get; set; }
}

public partial class BellProjection : SingleStreamProjection<Bell, Guid>
{
    public ConcurrentQueue<int> Told { get; } = new();

    public void Apply(BellRung _, Bell bell) => bell.Rings++;

    public override ValueTask RaiseSideEffects(IInMemoryDocumentSession operations, IEventSlice<Bell> slice)
    {
        foreach (var e in slice.Events().Select(x => x.Data).OfType<BellRung>()) Told.Enqueue(e.Number);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Every event has its side effects once in a running shard, whether or not somebody rebuilds its document at the time.
/// </summary>
public class side_effects_of_the_batch_that_rebuilds_an_identity
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task run_for_the_events_that_arrive_with_the_rebuild(bool rebuilds)
    {
        var store = new InMemoryDocumentStore();
        var projection = new BellProjection();
        store.Events.AddEventType(typeof(BellRung));
        store.Projections.Add(projection, ProjectionLifecycle.Async);
        var shard = store.AllShards().Single();
        var database = (await store.AllDatabases()).Single();
        await using var execution = shard.Factory.BuildExecution(store, database, NullLogger.Instance, shard.Name);
        execution.TryGetIdentityRebuilder(out var rebuilder).ShouldBeTrue();
        var loader = store.BuildEventLoader(database, NullLogger.Instance, shard.Filters, shard.Options);
        var agent = Substitute.For<ISubscriptionAgent>();
        agent.Name.Returns(shard.Name);
        agent.Metrics.Returns(Substitute.For<ISubscriptionMetrics>());
        var committed = 0L;
        var bell = Guid.NewGuid();

        await ringAsync(1);
        await processAsync();
        projection.Told.ShouldBe([1]);

        Task done = Task.CompletedTask;
        if (rebuilds)
        {
            var ticket = new IdentityRebuildTicket(shard.Name.Name,
                new IdentityRebuildRequest(StorageConstants.DefaultTenantId, bell));
            var ready = new TaskCompletionSource();
            rebuilder!.Submit(ticket, committed, () =>
            {
                ready.TrySetResult();
                return Task.CompletedTask;
            });
            await Task.WhenAny(ready.Task, ticket.Task).WaitAsync(TimeSpan.FromSeconds(10));
            done = ticket.Task;
        }

        await ringAsync(2);
        await processAsync();
        await done.WaitAsync(TimeSpan.FromSeconds(10));
        await ringAsync(3);
        await processAsync();

        await using (var query = store.QuerySession())
        {
            (await query.LoadAsync<Bell>(bell))!.Rings.ShouldBe(3);
        }

        projection.Told.ShouldBe([1, 2, 3]);

        async Task ringAsync(int number)
        {
            await using var session = store.LightweightSession();
            session.Events.Append(bell, new BellRung(number));
            await session.SaveChangesAsync();
        }

        async Task processAsync()
        {
            var page = await loader.LoadAsync(new EventRequest
            {
                Floor = committed,
                HighWater = store.HighestEventSequence(),
                BatchSize = 100,
                Name = shard.Name,
                ErrorOptions = new ErrorHandlingOptions(),
                Metrics = agent.Metrics
            }, CancellationToken.None);
            await execution.ProcessRangeAsync(new EventRange(agent, page.Floor, page.Ceiling) { Events = page });
            committed = page.Ceiling;
        }
    }
}
