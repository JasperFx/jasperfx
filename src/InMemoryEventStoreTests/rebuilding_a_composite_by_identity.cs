using System.Text.Json;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using Shouldly;

namespace InMemoryEventStoreTests;

#region a composite of three stages

public record CbOrderPlaced(string Customer, int Total);

public record CbOrderChanged(int Total);

public record CbOrderCancelled;

public record CbCustomerRenamed(string Customer, string Name);

public class CbOrder
{
    public Guid Id { get; set; }
    public string Customer { get; set; } = "";
    public int Total { get; set; }
}

/// <summary>Stage 1: a document for each stream, deleted by an event.</summary>
public partial class CbOrderProjection : SingleStreamProjection<CbOrder, Guid>
{
    public CbOrderProjection()
    {
        Name = "CbOrder";
        Options.CacheLimitPerTenant = 100;
        Options.RebuildByIdentityPageSize = 2;
    }

    public void Apply(CbOrderPlaced e, CbOrder order)
    {
        order.Customer = e.Customer;
        order.Total = e.Total;
    }

    public void Apply(CbOrderChanged e, CbOrder order) => order.Total = e.Total;

    public bool ShouldDelete(CbOrderCancelled _) => true;
}

public class CbCustomer
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public SortedDictionary<Guid, int> Orders { get; set; } = new();
}

/// <summary>Stage 2: many orders to one customer, together with an event of its own.</summary>
public partial class CbCustomerProjection : MultiStreamProjection<CbCustomer, string>
{
    public CbCustomerProjection()
    {
        Name = "CbCustomer";
        Options.CacheLimitPerTenant = 100;
        Options.RebuildByIdentityPageSize = 2;
        Options.UpstreamStateIsEnough = true;
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Identity<Updated<CbOrder>>(x => x.Entity.Customer);
        Identity<CbCustomerRenamed>(x => x.Customer);
    }

    public void Apply(Updated<CbOrder> e, CbCustomer customer) => customer.Orders[e.Entity.Id] = e.Entity.Total;

    public void Apply(CbCustomerRenamed e, CbCustomer customer) => customer.Name = e.Name;
}

public class CbOrderFate
{
    public Guid Id { get; set; }
    public string State { get; set; } = "";
}

/// <summary>Stage 2 as well: it only has what stage 1 hands it, deletions included.</summary>
public partial class CbOrderFateProjection : MultiStreamProjection<CbOrderFate, Guid>
{
    public CbOrderFateProjection()
    {
        Name = "CbOrderFate";
        Options.RebuildByIdentityPageSize = 2;
        Options.UpstreamStateIsEnough = true;
        Identity<Updated<CbOrder>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<CbOrder, Guid>>(x => x.Identity);
    }

    public void Apply(Updated<CbOrder> e, CbOrderFate fate) => fate.State = $"open {e.Entity.Total}";

    public void Apply(ProjectionDeleted<CbOrder, Guid> _, CbOrderFate fate) => fate.State = "gone";
}

public class CbBoard
{
    public string Id { get; set; } = "";
    public SortedDictionary<string, string> Customers { get; set; } = new();
}

/// <summary>Stage 3: every customer on one board.</summary>
public partial class CbBoardProjection : MultiStreamProjection<CbBoard, string>
{
    public CbBoardProjection()
    {
        Name = "CbBoard";
        Options.UpstreamStateIsEnough = true;
        Identity<Updated<CbCustomer>>(_ => "all");
    }

    public void Apply(Updated<CbCustomer> e, CbBoard board)
        => board.Customers[e.Entity.Id] = $"{e.Entity.Name}: {e.Entity.Orders.Values.Sum()}";
}

/// <summary>Reads a document while it enriches, whatever it says about that.</summary>
public partial class CbReadingProjection : SingleStreamProjection<CbReader, Guid>
{
    public CbReadingProjection() => Name = "CbReader";

    public string? Reads { get; set; }

    public override async Task EnrichEventsAsync(SliceGroup<CbReader, Guid> group, IInMemoryQuerySession querySession,
        CancellationToken cancellation)
    {
        if (Reads != null && group.Slices.Any(x => x.Events().Any(e => e.Data is CbOrderPlaced)))
        {
            await querySession.LoadAsync<CbCustomer>(Reads, cancellation);
        }
    }

    public void Apply(CbOrderPlaced e, CbReader reader) => reader.Total = e.Total;
}

public class CbReader
{
    public Guid Id { get; set; }
    public int Total { get; set; }
}

#endregion

public class CbShippingLabel
{
    public Guid Id { get; set; }
    public string Customer { get; set; } = "";
}

#region sample_upstream_state_is_enough

/// <summary>May set it: when an order goes away, its label goes away too.</summary>
public partial class CbShippingLabelProjection : MultiStreamProjection<CbShippingLabel, Guid>
{
    public CbShippingLabelProjection()
    {
        Name = "CbShippingLabel";
        Options.UpstreamStateIsEnough = true;

        Identity<Updated<CbOrder>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<CbOrder, Guid>>(x => x.Identity);
        DeleteEvent<ProjectionDeleted<CbOrder, Guid>>();
    }

    public void Apply(Updated<CbOrder> e, CbShippingLabel label) => label.Customer = e.Entity.Customer;
}

#endregion

public class CbSpending
{
    public string Id { get; set; } = "";
    public SortedDictionary<Guid, int> Orders { get; set; } = new();
}

#region sample_upstream_state_is_not_enough

/// <summary>
/// Must not set it: the customer keeps the total of an order that was deleted. Rebuilt by identity, that order is only
/// known as deleted, and its total was never there.
/// </summary>
public partial class CbSpendingProjection : MultiStreamProjection<CbSpending, string>
{
    public CbSpendingProjection()
    {
        Name = "CbSpending";
        Identity<Updated<CbOrder>>(x => x.Entity.Customer);
    }

    public void Apply(Updated<CbOrder> e, CbSpending spending) => spending.Orders[e.Entity.Id] = e.Entity.Total;
}

#endregion

public class CbOrderLog
{
    public Guid Id { get; set; }
    public List<string> Told { get; set; } = [];
}

/// <summary>Writes down everything it is told, in order.</summary>
public partial class CbOrderLogProjection : MultiStreamProjection<CbOrderLog, Guid>
{
    public CbOrderLogProjection()
    {
        Name = "CbOrderLog";
        Options.UpstreamStateIsEnough = true;
        Identity<Updated<CbOrder>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<CbOrder, Guid>>(x => x.Identity);
    }

    public void Apply(Updated<CbOrder> e, CbOrderLog log) => log.Told.Add($"updated {e.Entity.Total}");

    public void Apply(ProjectionDeleted<CbOrder, Guid> _, CbOrderLog log) => log.Told.Add("deleted");
}

/// <summary>
/// jasperfx#1573: a composite rebuilt by identity, one stage after the other. Every fact compares with what the running
/// composite made of the same events, or with a rebuild by sequence.
/// </summary>
public class rebuilding_a_composite_by_identity : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly InMemoryDocumentStore theStore = new();
    private InMemoryEventDatabase theDatabase = null!;
    private IProjectionDaemon theDaemon = null!;
    private InMemoryComposite theComposite = null!;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        foreach (var type in new[]
                     { typeof(CbOrderPlaced), typeof(CbOrderChanged), typeof(CbOrderCancelled), typeof(CbCustomerRenamed) })
        {
            theStore.Events.AddEventType(type);
        }

        theDatabase = (InMemoryEventDatabase)(await theStore.AllDatabases()).Single();
    }

    public async ValueTask DisposeAsync()
    {
        if (theDaemon != null!)
        {
            await theDaemon.StopAllAsync();
            theDaemon.Dispose();
        }
    }

    private static InMemoryComposite threeStages() => new InMemoryComposite("Shop")
        .With(new CbOrderProjection())
        .With(new CbCustomerProjection(), 2)
        .With(new CbOrderFateProjection(), 2)
        .With(new CbBoardProjection(), 3);

    private async Task useAsync(InMemoryComposite composite)
    {
        theComposite = composite;
        composite.Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        theStore.Projections.Add(composite, ProjectionLifecycle.Async);
        theDaemon = await theStore.BuildProjectionDaemonAsync();
    }

    private RebuildStrategyDecision theDecision
        => RebuildStrategyDecision.For(theComposite.Options, theComposite, theStore);

    private async Task appendAsync(Guid stream, params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(stream, events);
        await session.SaveChangesAsync(Cancellation);
    }

    private async Task<string> documentsAsync()
    {
        await using var query = theStore.QuerySession();
        return JsonSerializer.Serialize(new
        {
            Orders = query.Query<CbOrder>().ToList().OrderBy(x => x.Id),
            Customers = query.Query<CbCustomer>().ToList().OrderBy(x => x.Id, StringComparer.Ordinal),
            Fates = query.Query<CbOrderFate>().ToList().OrderBy(x => x.Id),
            Boards = query.Query<CbBoard>().ToList()
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    private readonly Guid[] theOrders = Enumerable.Range(0, 7).Select(_ => Guid.NewGuid()).ToArray();

    private async Task someHistoryAsync()
    {
        for (var i = 0; i < theOrders.Length; i++)
        {
            await appendAsync(theOrders[i], new CbOrderPlaced($"customer{i % 3}", 10 + i));
        }

        await appendAsync(Guid.NewGuid(), new CbCustomerRenamed("customer1", "One"));
        await appendAsync(theOrders[0], new CbOrderChanged(100));

        // Never had an order
        await appendAsync(Guid.NewGuid(), new CbCustomerRenamed("customer9", "Nine"));
        await appendAsync(theOrders[6], new CbOrderChanged(60), new CbOrderChanged(61));
    }

    private async Task runAsync()
    {
        await theDaemon.StartAllAsync();
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
    }

    private Task rebuildAsync() => theDaemon.RebuildProjectionAsync("Shop", Timeout, Cancellation);

    [Fact]
    public async Task a_rebuild_makes_what_the_running_composite_made()
    {
        await useAsync(threeStages());
        theDecision.Effective.ShouldBe(RebuildStrategy.ByIdentity, theDecision.Reason);

        // One event at a time, so no page hides a state the later stages were told of
        await runAsync();
        await someHistoryAsync();
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
        var running = await documentsAsync();

        // Nothing of this may be left over
        await using (var session = theStore.LightweightSession())
        {
            session.Store(new CbCustomer { Id = "customer0", Name = "wrong" });
            session.Store(new CbBoard { Id = "wrong" });
            await session.SaveChangesAsync(Cancellation);
        }

        await rebuildAsync();

        (await documentsAsync()).ShouldBe(running);
    }

    // A later stage that is told of deletions gets them too. One that takes only Updated<T>, such as the customers above,
    // would keep an order that is gone, which is what UpstreamStateIsEnough rules out.
    [Fact]
    public async Task a_later_stage_is_told_of_documents_that_were_deleted()
    {
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(new CbOrderFateProjection(), 2));
        await runAsync();
        await someHistoryAsync();

        // An order that comes and goes within one page is never handed over at all by a running composite
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
        await appendAsync(theOrders[4], new CbOrderCancelled());
        await appendAsync(theOrders[5], new CbOrderCancelled());
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
        await appendAsync(theOrders[5], new CbOrderPlaced("customer2", 77));
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
        var running = await documentsAsync();
        running.ShouldContain("\"gone\"");

        await rebuildAsync();

        (await documentsAsync()).ShouldBe(running);
    }

    // The two halves of the promise: each document once and finished, and one that is gone only as deleted
    [Fact]
    public async Task a_later_stage_is_told_of_every_document_once()
    {
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(new CbOrderLogProjection(), 2));
        theDecision.Effective.ShouldBe(RebuildStrategy.ByIdentity, theDecision.Reason);
        await runAsync();
        foreach (var order in theOrders.Take(2))
        {
            await appendAsync(order, new CbOrderPlaced("customer1", 10));
            await appendAsync(order, new CbOrderChanged(20));
        }

        await appendAsync(theOrders[1], new CbOrderCancelled());
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);

        await rebuildAsync();

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<CbOrderLog>(theOrders[0], Cancellation)).ShouldNotBeNull().Told.ShouldBe(["updated 20"]);
        (await query.LoadAsync<CbOrderLog>(theOrders[1], Cancellation)).ShouldNotBeNull().Told.ShouldBe(["deleted"]);
    }

    [Fact]
    public async Task a_document_that_goes_with_its_upstream_document_is_right()
    {
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection())
            .With(new CbShippingLabelProjection(), 2));
        theDecision.Effective.ShouldBe(RebuildStrategy.ByIdentity, theDecision.Reason);
        await runAsync();
        await appendAsync(theOrders[0], new CbOrderPlaced("customer1", 10));
        await appendAsync(theOrders[1], new CbOrderPlaced("customer1", 20));
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
        await appendAsync(theOrders[1], new CbOrderCancelled());
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
        await labelsAreRightAsync();

        await rebuildAsync();
        await labelsAreRightAsync();

        async Task labelsAreRightAsync()
        {
            await using var query = theStore.QuerySession();
            query.Query<CbShippingLabel>().ToList().ShouldHaveSingleItem().Id.ShouldBe(theOrders[0]);
        }
    }

    // What the declaration is about. Left off, the rebuild goes by sequence and says why. Set against the advice, the
    // total of the deleted order is gone, and nothing can notice.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_document_that_outlives_its_upstream_document_must_not_say_so(bool saysItAnyway)
    {
        // One event to a page, so that by sequence the order is handed over before it is deleted, as it was live
        var spending = new CbSpendingProjection();
        spending.Options.UpstreamStateIsEnough = saysItAnyway;
        var composite = new InMemoryComposite("Shop").With(new CbOrderProjection()).With(spending, 2);
        composite.Options.BatchSize = 1;
        await useAsync(composite);

        theDecision.Effective.ShouldBe(saysItAnyway ? RebuildStrategy.ByIdentity : RebuildStrategy.BySequence);
        if (!saysItAnyway)
        {
            theDecision.Reason.ShouldContain("CbSpending");
            theDecision.Reason.ShouldContain(nameof(AsyncOptions.UpstreamStateIsEnough));
        }

        await runAsync();
        await appendAsync(theOrders[0], new CbOrderPlaced("customer1", 10));
        await appendAsync(theOrders[1], new CbOrderPlaced("customer1", 20));
        await appendAsync(theOrders[1], new CbOrderCancelled());
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
        (await totalAsync()).ShouldBe(30);

        await rebuildAsync();
        (await totalAsync()).ShouldBe(saysItAnyway ? 10 : 30);

        async Task<int> totalAsync()
        {
            await using var query = theStore.QuerySession();
            return (await query.LoadAsync<CbSpending>("customer1", Cancellation)).ShouldNotBeNull().Orders.Values.Sum();
        }
    }

    [Fact]
    public async Task it_really_went_by_identity_and_every_member_is_at_the_ceiling()
    {
        await useAsync(threeStages());
        await runAsync();
        await someHistoryAsync();
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);

        await rebuildAsync();

        var composite = theStore.AllShards().Single().Name;
        var ceiling = await theDatabase.ProjectionProgressFor(composite, Cancellation);
        ceiling.ShouldBe(theStore.HighestEventSequence());

        foreach (var (shard, member) in theComposite.ConstituentMembers(composite))
        {
            var status = await theDatabase.ReadRebuildByIdentityStatusAsync(shard, Cancellation);
            status.ShouldNotBeNull(member.Name).State.ShouldBe(RebuildByIdentityState.Completed);
            (await theDatabase.ProjectionProgressFor(shard, Cancellation)).ShouldBe(ceiling, member.Name);
        }
    }

    [Fact]
    public async Task the_composite_carries_on_after_it()
    {
        await useAsync(threeStages());
        await runAsync();
        await someHistoryAsync();
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
        await rebuildAsync();

        await runAsync();
        await appendAsync(theOrders[1], new CbOrderChanged(500));
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<CbCustomer>("customer1", Cancellation)).ShouldNotBeNull()
            .Orders[theOrders[1]].ShouldBe(500);
        (await query.LoadAsync<CbOrderFate>(theOrders[1], Cancellation)).ShouldNotBeNull().State.ShouldBe("open 500");
        (await query.LoadAsync<CbBoard>("all", Cancellation)).ShouldNotBeNull().Customers["customer1"]
            .ShouldBe($"One: {500 + 14}");
    }

    [Fact]
    public async Task without_the_declaration_it_goes_by_sequence()
    {
        var customers = new CbCustomerProjection();
        customers.Options.UpstreamStateIsEnough = false;
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(customers, 2));

        theDecision.Effective.ShouldBe(RebuildStrategy.BySequence);
        theDecision.Reason.ShouldContain("CbCustomer");
        theDecision.Reason.ShouldContain(nameof(AsyncOptions.UpstreamStateIsEnough));
    }

    [Fact]
    public async Task a_member_that_could_read_and_does_not_say_goes_by_sequence()
    {
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(new CbReadingProjection()));

        theDecision.Effective.ShouldBe(RebuildStrategy.BySequence);
        theDecision.Reason.ShouldContain("CbReader");
        theDecision.Reason.ShouldContain(nameof(AsyncOptions.ReadsNoOtherMember));
    }

    [Fact]
    public async Task a_member_that_reads_a_later_stage_goes_by_sequence()
    {
        var reader = new CbReadingProjection();
        reader.Options.ReadsDocumentsOf<CbCustomer>();
        reader.Options.UpstreamStateIsEnough = true;
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(reader)
            .With(new CbCustomerProjection(), 2));

        theDecision.Effective.ShouldBe(RebuildStrategy.BySequence);
        theDecision.Reason.ShouldContain("CbReader");
        theDecision.Reason.ShouldContain("CbCustomer");
    }

    // The declaration is wrong, and nobody can see that before the code runs. So it runs over the newest events first.
    [Fact]
    public async Task a_dry_run_finds_a_read_against_the_declaration_before_anything_is_removed()
    {
        var reader = new CbReadingProjection();
        reader.Options.ReadsNoOtherMember();
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(reader)
            .With(new CbCustomerProjection(), 2));
        await runAsync();
        await someHistoryAsync();
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
        var before = await documentsAsync();

        reader.Reads = "customer0";
        await rebuildAsync();

        foreach (var name in theComposite.ConstituentMembers(theStore.AllShards().Single().Name).Select(x => x.Name))
        {
            (await theDatabase.ReadRebuildByIdentityStatusAsync(name, Cancellation)).ShouldBeNull(name.Identity);
        }

        (await documentsAsync()).ShouldBe(before);
    }

    // The newest page of events doesn't come to that read. What must not happen is a finished rebuild with documents
    // that were made without what they read.
    [Fact]
    public async Task a_read_against_the_declaration_stops_the_rebuild()
    {
        var reader = new CbReadingProjection();
        reader.Options.ReadsNoOtherMember();
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(reader)
            .With(new CbCustomerProjection(), 2));
        theComposite.Options.BatchSize = 1;
        theDecision.Effective.ShouldBe(RebuildStrategy.ByIdentity, theDecision.Reason);
        await runAsync();
        await someHistoryAsync();
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);

        reader.Reads = "customer0";
        var failure = await Should.ThrowAsync<Exception>(rebuildAsync);

        failure.ToString().ShouldContain("CbReader");
        failure.ToString().ShouldContain("ReadsDocumentsOf<CbCustomer>()");
        (await theDatabase.ProjectionProgressFor(theStore.AllShards().Single().Name, Cancellation)).ShouldBe(0);
    }

    [Fact]
    public async Task with_plain_defaults_nothing_changes()
    {
        await useAsync(threeStages());
        theComposite.Options.RebuildStrategy = null;

        theDecision.Effective.ShouldBe(RebuildStrategy.BySequence);
    }
}
