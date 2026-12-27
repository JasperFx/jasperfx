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

public record ShelfStocked(int Items);

public record ShelfCleared;

public class Shelf
{
    public Guid Id { get; set; }
    public int Items { get; set; }
}

/// <summary>
/// jasperfx#1536: an explicit <c>Evolve</c> with <c>DeleteEvent&lt;T&gt;()</c>.
/// </summary>
public class ExplicitShelfProjection: SingleStreamProjection<Shelf, Guid>
{
    public ExplicitShelfProjection()
    {
        // No IncludeType<ShelfStocked>(): an explicit Evolve handles every event, and the DeleteEvent<T>() below
        // must not narrow the async loader to ShelfCleared alone (jasperfx#1536)
        DeleteEvent<ShelfCleared>();
    }

    public override Shelf? Evolve(Shelf? snapshot, Guid id, IEvent e)
    {
        if (e.Data is ShelfStocked stocked)
        {
            snapshot ??= new Shelf { Id = id };
            snapshot.Items += stocked.Items;
        }

        return snapshot;
    }
}

/// <summary>
/// jasperfx#1536: the same shelf through conventional methods and the generated dispatcher.
/// </summary>
public partial class ConventionalShelfProjection: SingleStreamProjection<Shelf, Guid>
{
    public ConventionalShelfProjection()
    {
        DeleteEvent<ShelfCleared>();
    }

    public void Apply(ShelfStocked e, Shelf shelf) => shelf.Items += e.Items;
}

/// <summary>
/// jasperfx#1536, the async half: the daemon deleted any slice holding a <c>DeleteEvent&lt;T&gt;()</c> event before
/// the projection saw it, so an async projection deleted the document when the delete and a later event that
/// created it again landed in one page, and kept it when they landed in two. Driven page by page against the
/// in-memory store, the way <see cref="identity_rebuild_ordering" /> drives one shard, so where a page ends is
/// under the test's control. Both projection forms, through a live page and through a per-identity rebuild.
/// </summary>
public class async_delete_event_folds_in_order
{
    public static TheoryData<string> Forms => new() { "Explicit", "Conventional" };

    private sealed class Harness : IAsyncDisposable
    {
        public readonly InMemoryDocumentStore Store = new();
        public readonly ISubscriptionExecution Execution;
        public readonly IIdentityRebuilder Rebuilder;
        private readonly AsyncShard<IInMemoryDocumentSession, IInMemoryQuerySession> _shard;
        private readonly ISubscriptionAgent _agent = Substitute.For<ISubscriptionAgent>();
        private readonly IEventLoader _loader;
        public long Committed;

        public Harness(string form)
        {
            Store.Events.AddEventType(typeof(ShelfStocked));
            Store.Events.AddEventType(typeof(ShelfCleared));
            Store.Projections.Add(
                form == "Explicit" ? new ExplicitShelfProjection() : new ConventionalShelfProjection(),
                ProjectionLifecycle.Async);

            _shard = Store.AllShards().Single();
            _shard.Options.BatchSize = 100;

            var database = Store.AllDatabases().Result.Single();
            Execution = _shard.Factory.BuildExecution(Store, database, NullLogger.Instance, _shard.Name);
            Execution.TryGetIdentityRebuilder(out var rebuilder).ShouldBeTrue();
            Rebuilder = rebuilder!;

            _loader = Store.BuildEventLoader(database, NullLogger.Instance, _shard.Filters, _shard.Options);

            _agent.Name.Returns(_shard.Name);
            _agent.Metrics.Returns(Substitute.For<ISubscriptionMetrics>());
        }

        public async Task AppendAsync(Guid stream, params object[] events)
        {
            await using var session = Store.LightweightSession();
            session.Events.Append(stream, events);
            await session.SaveChangesAsync();
        }

        // Everything appended so far, in one page
        public async Task ProcessAsync()
        {
            var page = await _loader.LoadAsync(new EventRequest
            {
                Floor = Committed,
                HighWater = Store.HighestEventSequence(),
                BatchSize = _shard.Options.BatchSize,
                Name = _shard.Name,
                ErrorOptions = new ErrorHandlingOptions(),
                Metrics = _agent.Metrics
            }, CancellationToken.None);

            await Execution.ProcessRangeAsync(new EventRange(_agent, page.Floor, page.Ceiling) { Events = page });
            Committed = page.Ceiling;
        }

        public async Task<IdentityRebuildResult> RebuildAsync(Guid id)
        {
            var ticket = new IdentityRebuildTicket(_shard.Name.Name,
                new IdentityRebuildRequest(StorageConstants.DefaultTenantId, id));

            var ready = new TaskCompletionSource();
            Rebuilder.Submit(ticket, Committed, () =>
            {
                ready.TrySetResult();
                return Task.CompletedTask;
            });

            await Task.WhenAny(ready.Task, ticket.Task).WaitAsync(TimeSpan.FromSeconds(10));

            // A request binds to the next page built, which here has no events
            var empty = new EventPage(Committed);
            empty.CalculateCeiling(_shard.Options.BatchSize, Committed);
            await Execution.ProcessRangeAsync(new EventRange(_agent, empty.Floor, empty.Ceiling) { Events = empty });

            return await ticket.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task<Shelf?> LoadAsync(Guid id)
        {
            await using var session = Store.QuerySession();
            return await session.LoadAsync<Shelf>(id);
        }

        public async ValueTask DisposeAsync() => await Execution.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task a_later_event_in_the_same_page_creates_the_document_again(string form)
    {
        await using var harness = new Harness(form);
        var shelf = Guid.NewGuid();

        await harness.AppendAsync(shelf, new ShelfStocked(5));
        await harness.ProcessAsync();
        (await harness.LoadAsync(shelf))!.Items.ShouldBe(5);

        await harness.AppendAsync(shelf, new ShelfCleared(), new ShelfStocked(9));
        await harness.ProcessAsync();

        var doc = await harness.LoadAsync(shelf);
        doc.ShouldNotBeNull("the shelf should have been stocked again after it was cleared");
        doc.Items.ShouldBe(9);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task one_page_and_two_pages_end_with_the_same_document(string form)
    {
        await using var harness = new Harness(form);
        var onePage = Guid.NewGuid();
        var twoPages = Guid.NewGuid();

        await harness.AppendAsync(onePage, new ShelfStocked(5), new ShelfCleared(), new ShelfStocked(9));
        await harness.ProcessAsync();

        await harness.AppendAsync(twoPages, new ShelfStocked(5), new ShelfCleared());
        await harness.ProcessAsync();
        (await harness.LoadAsync(twoPages)).ShouldBeNull();
        await harness.AppendAsync(twoPages, new ShelfStocked(9));
        await harness.ProcessAsync();

        (await harness.LoadAsync(onePage))!.Items.ShouldBe(9);
        (await harness.LoadAsync(twoPages))!.Items.ShouldBe(9);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task a_delete_event_last_in_the_page_still_deletes(string form)
    {
        await using var harness = new Harness(form);
        var shelf = Guid.NewGuid();

        await harness.AppendAsync(shelf, new ShelfStocked(5));
        await harness.ProcessAsync();

        await harness.AppendAsync(shelf, new ShelfCleared(), new ShelfStocked(9), new ShelfCleared());
        await harness.ProcessAsync();

        (await harness.LoadAsync(shelf)).ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task a_rebuild_of_the_identity_creates_the_document_again_too(string form)
    {
        await using var harness = new Harness(form);
        var shelf = Guid.NewGuid();

        await harness.AppendAsync(shelf, new ShelfStocked(5), new ShelfCleared(), new ShelfStocked(9));
        await harness.ProcessAsync();

        var result = await harness.RebuildAsync(shelf);

        result.Action.ShouldBe(ActionType.Store);
        (await harness.LoadAsync(shelf))!.Items.ShouldBe(9);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task a_rebuild_of_the_identity_still_deletes_when_the_delete_comes_last(string form)
    {
        await using var harness = new Harness(form);
        var shelf = Guid.NewGuid();

        await harness.AppendAsync(shelf, new ShelfStocked(5), new ShelfCleared());
        await harness.ProcessAsync();

        var result = await harness.RebuildAsync(shelf);

        result.Action.ShouldBe(ActionType.Delete);
        (await harness.LoadAsync(shelf)).ShouldBeNull();
    }
}
