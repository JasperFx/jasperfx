using System.Collections.Concurrent;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace InMemoryEventStoreTests;

#region a chain of documents

public record RcPaid(Guid Order, int Amount);

public record RcPoisoned(Guid Order);

public class RcInvoice
{
    public Guid Id { get; set; }
    public int Total { get; set; }
    public int Paid { get; set; }
    public bool Cancelled { get; set; }
}

/// <summary>Stage 2: an invoice for each order, together with events of its own.</summary>
public partial class RcInvoiceProjection : MultiStreamProjection<RcInvoice, Guid>
{
    // May say so: every invoice is made from one order, and from no other
    public RcInvoiceProjection()
    {
        Name = "RcInvoice";
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Options.UpstreamStateIsEnough = true;
        Options.HasOneUpstreamDocument = true;

        Identity<Updated<CbOrder>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<CbOrder, Guid>>(x => x.Identity);
        Identity<RcPaid>(x => x.Order);
        Identity<RcPoisoned>(x => x.Order);
    }

    public ConcurrentDictionary<Guid, int> Broken { get; } = new();
    public ConcurrentQueue<(Guid Id, int EventCount, int? Paid)> SideEffects { get; } = new();

    public void Apply(Updated<CbOrder> e, RcInvoice invoice) => invoice.Total = e.Entity.Total;

    public void Apply(ProjectionDeleted<CbOrder, Guid> _, RcInvoice invoice) => invoice.Cancelled = true;

    public void Apply(RcPaid e, RcInvoice invoice) => invoice.Paid += e.Amount;

    public void Apply(RcPoisoned e, RcInvoice _)
    {
        if (Broken.ContainsKey(e.Order)) throw new InvalidOperationException("poison");
    }

    public override ValueTask RaiseSideEffects(IInMemoryDocumentSession operations, IEventSlice<RcInvoice> slice)
    {
        SideEffects.Enqueue((((EventSlice<RcInvoice, Guid>)slice).Id, slice.Events().Count, slice.Snapshot?.Paid));
        return ValueTask.CompletedTask;
    }
}

public class RcReceipt
{
    public Guid Id { get; set; }
    public int Due { get; set; }
}

/// <summary>Stage 3: only what the invoice hands it.</summary>
public partial class RcReceiptProjection : MultiStreamProjection<RcReceipt, Guid>
{
    public RcReceiptProjection()
    {
        Name = "RcReceipt";
        Options.UpstreamStateIsEnough = true;
        Options.HasOneUpstreamDocument = true;
        Identity<Updated<RcInvoice>>(x => x.Entity.Id);
    }

    public void Apply(Updated<RcInvoice> e, RcReceipt receipt)
        => receipt.Due = e.Entity.Cancelled ? 0 : e.Entity.Total - e.Entity.Paid;
}

/// <summary>Goes with its order, whatever was paid before.</summary>
public partial class RcAccountProjection : MultiStreamProjection<EoInvoice, Guid>
{
    public RcAccountProjection()
    {
        Name = "RcAccount";
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Options.UpstreamStateIsEnough = true;
        Options.HasOneUpstreamDocument = true;
        Identity<Updated<CbOrder>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<CbOrder, Guid>>(x => x.Identity);
        Identity<RcPaid>(x => x.Order);
        DeleteEvent<ProjectionDeleted<CbOrder, Guid>>();
    }

    public void Apply(Updated<CbOrder> e, EoInvoice account) => account.Total = e.Entity.Total;

    public void Apply(RcPaid e, EoInvoice account) => account.Paid += e.Amount;
}

public class RcStatement
{
    public Guid Id { get; set; }
    public int Total { get; set; }
    public int Payments { get; set; }
}

/// <summary>Stage 3: starts over when the account goes.</summary>
public partial class RcStatementProjection : MultiStreamProjection<RcStatement, Guid>
{
    public RcStatementProjection()
    {
        Name = "RcStatement";
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Options.UpstreamStateIsEnough = true;
        Options.HasOneUpstreamDocument = true;
        Identity<Updated<EoInvoice>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<EoInvoice, Guid>>(x => x.Identity);
        Identity<RcPaid>(x => x.Order);
    }

    public ConcurrentQueue<string[]> SideEffects { get; } = new();

    public void Apply(Updated<EoInvoice> e, RcStatement statement) => statement.Total = e.Entity.Total;
    public void Apply(RcPaid _, RcStatement statement) => statement.Payments++;

    public void Apply(ProjectionDeleted<EoInvoice, Guid> _, RcStatement statement)
    {
        statement.Total = 0;
        statement.Payments = 0;
    }

    public override ValueTask RaiseSideEffects(IInMemoryDocumentSession operations, IEventSlice<RcStatement> slice)
    {
        SideEffects.Enqueue(slice.Events().Select(x => x.EventType.Name).ToArray());
        return ValueTask.CompletedTask;
    }
}

/// <summary>A label for each order total, so an order that changes moves to another one.</summary>
public partial class RcByTotalProjection : MultiStreamProjection<RcByTotal, int>
{
    public RcByTotalProjection()
    {
        Name = "RcByTotal";
        Options.UpstreamStateIsEnough = true;
        Options.HasOneUpstreamDocument = true;
        Identity<Updated<CbOrder>>(x => x.Entity.Total);
    }

    public void Apply(Updated<CbOrder> e, RcByTotal label) => label.Order = e.Entity.Id;
}

public class RcByTotal
{
    public int Id { get; set; }
    public Guid Order { get; set; }
}

#endregion

/// <summary>
/// jasperfx#1573: one document of a member is rebuilt inside the next batch of the running composite, together with the
/// documents of later stages that are made from it. The batches are driven one at a time here, so what is in the same
/// batch as the request is known.
/// </summary>
public class rebuilding_one_document_of_a_composite : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly InMemoryDocumentStore theStore = new();
    private readonly RcInvoiceProjection theInvoices = new();
    private readonly ISubscriptionAgent theAgent = Substitute.For<ISubscriptionAgent>();
    private readonly Guid theOrder = Guid.NewGuid();
    private readonly Guid theOther = Guid.NewGuid();
    private InMemoryEventDatabase theDatabase = null!;
    private InMemoryComposite theComposite = null!;
    private AsyncShard<IInMemoryDocumentSession, IInMemoryQuerySession> theShard = null!;
    private ISubscriptionExecution theExecution = null!;
    private IIdentityRebuilder theRebuilder = null!;
    private IEventLoader theLoader = null!;
    private long theCommitted;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        foreach (var type in new[]
                 {
                     typeof(CbOrderPlaced), typeof(CbOrderChanged), typeof(CbOrderCancelled), typeof(CbCustomerRenamed),
                     typeof(RcPaid), typeof(RcPoisoned)
                 })
        {
            theStore.Events.AddEventType(type);
        }

        theDatabase = (InMemoryEventDatabase)(await theStore.AllDatabases()).Single();
    }

    public async ValueTask DisposeAsync()
    {
        if (theExecution != null!) await theExecution.DisposeAsync();
    }

    private InMemoryComposite theChain() => new InMemoryComposite("Shop")
        .With(new CbOrderProjection())
        .With(theInvoices, 2)
        .With(new RcReceiptProjection(), 3);

    // Two orders that a daemon ran over, so the slice index has its start, and then an execution of our own
    private async Task useAsync(InMemoryComposite composite)
    {
        theComposite = composite;
        theStore.Projections.Add(composite, ProjectionLifecycle.Async);

        await appendAsync(theOrder, new CbOrderPlaced("customer1", 100));
        await appendAsync(theOther, new CbOrderPlaced("customer1", 200));
        await appendAsync(Guid.NewGuid(), new RcPaid(theOrder, 10), new RcPaid(theOther, 20));

        var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
        await daemon.StopAllAsync();
        daemon.Dispose();
        theCommitted = theStore.HighestEventSequence();
        theInvoices.SideEffects.Clear();

        theShard = theStore.AllShards().Single();
        theShard.Options.BatchSize = 100;
        theAgent.Name.Returns(theShard.Name);
        theAgent.Metrics.Returns(Substitute.For<ISubscriptionMetrics>());
        theExecution = theShard.Factory.BuildExecution(theStore, theDatabase, NullLogger.Instance, theShard.Name);
        theExecution.TryGetIdentityRebuilder(out var rebuilder).ShouldBeTrue();
        theRebuilder = rebuilder!;
        theLoader = theStore.BuildEventLoader(theDatabase, NullLogger.Instance, theShard.Filters, theShard.Options);
    }

    private async Task appendAsync(Guid stream, params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(stream, events);
        await session.SaveChangesAsync(Cancellation);
    }

    // Everything there is as one batch, or an empty one
    private async Task processAsync()
    {
        var page = await theLoader.LoadAsync(new EventRequest
        {
            Floor = theCommitted,
            HighWater = theStore.HighestEventSequence(),
            BatchSize = theShard.Options.BatchSize,
            Name = theShard.Name,
            ErrorOptions = new ErrorHandlingOptions(),
            Metrics = theAgent.Metrics
        }, Cancellation);

        await theExecution.ProcessRangeAsync(new EventRange(theAgent, page.Floor, page.Ceiling) { Events = page });
        (await theDatabase.ProjectionProgressFor(theShard.Name, Cancellation)).ShouldBe(page.Ceiling);
        theCommitted = page.Ceiling;
    }

    private async Task<IdentityRebuildTicket> submitAsync(Guid id, string member = "CbOrder")
    {
        var ticket = new IdentityRebuildTicket(member,
            new IdentityRebuildRequest(StorageConstants.DefaultTenantId, id) { Member = member });

        var ready = new TaskCompletionSource();
        theRebuilder.Submit(ticket, theCommitted, () =>
        {
            ready.TrySetResult();
            return Task.CompletedTask;
        });

        await Task.WhenAny(ready.Task, ticket.Task).WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        return ticket;
    }

    private static Task<IdentityRebuildResult> resultOf(IdentityRebuildTicket ticket)
        => ticket.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);

    private async Task corruptAsync(Guid id)
    {
        await using var session = theStore.LightweightSession();
        session.Store(new CbOrder { Id = id, Customer = "wrong", Total = -1 });
        session.Store(new RcInvoice { Id = id, Total = -1, Paid = -1 });
        session.Store(new RcReceipt { Id = id, Due = -1 });
        await session.SaveChangesAsync(Cancellation);
    }

    private async Task theChainOfAsync(Guid id, int? total, int paid, int? due, bool cancelled = false)
    {
        await using var query = theStore.QuerySession();
        var order = await query.LoadAsync<CbOrder>(id, Cancellation);
        var receipt = await query.LoadAsync<RcReceipt>(id, Cancellation);
        var invoice = (await query.LoadAsync<RcInvoice>(id, Cancellation)).ShouldNotBeNull();

        (order?.Total, invoice.Paid, receipt?.Due, invoice.Cancelled).ShouldBe((total, paid, due, cancelled));
        if (!cancelled) invoice.Total.ShouldBe(total!.Value);
    }

    private string? whyNot(string member) => theComposite.WhyNotOneDocument(member, theStore,
        ShardName.Compose("Shop"), out _);

    [Fact]
    public async Task the_document_and_everything_made_from_it_are_right_again_and_nothing_else_changes()
    {
        await useAsync(theChain());
        await corruptAsync(theOrder);
        await corruptAsync(theOther);

        var ticket = await submitAsync(theOrder);
        theRebuilder.HasUnboundRequests.ShouldBeTrue();
        await processAsync();

        var result = await resultOf(ticket);
        result.Action.ShouldBe(ActionType.Store);
        result.BoundCeiling.ShouldBe(theCommitted);
        theRebuilder.HasUnboundRequests.ShouldBeFalse();

        await theChainOfAsync(theOrder, 100, 10, 90);
        await theChainOfAsync(theOther, -1, -1, -1);
        theInvoices.SideEffects.ShouldBeEmpty();
    }

    [Fact]
    public async Task events_that_arrive_in_the_same_batch_are_applied_once_and_later_ones_go_on_top()
    {
        await useAsync(theChain());
        await corruptAsync(theOrder);

        var ticket = await submitAsync(theOrder);
        await appendAsync(theOrder, new CbOrderChanged(150));
        await appendAsync(Guid.NewGuid(), new RcPaid(theOrder, 5), new RcPaid(theOther, 7));
        await processAsync();
        await resultOf(ticket);

        await theChainOfAsync(theOrder, 150, 15, 135);
        await theChainOfAsync(theOther, 200, 27, 173);

        // From the cache, which has the rebuilt documents
        await appendAsync(theOrder, new CbOrderChanged(160));
        await appendAsync(Guid.NewGuid(), new RcPaid(theOrder, 5));
        await processAsync();
        await theChainOfAsync(theOrder, 160, 20, 140);
    }

    // The invoice of the rebuilt order: the update of the order and one payment are new, one payment is history
    [Fact]
    public async Task side_effects_run_for_what_arrived_in_this_batch_and_only_for_that()
    {
        await useAsync(theChain());

        var ticket = await submitAsync(theOrder);
        await appendAsync(theOrder, new CbOrderChanged(150));
        await appendAsync(Guid.NewGuid(), new RcPaid(theOrder, 5));
        await processAsync();
        await resultOf(ticket);

        theInvoices.SideEffects.ShouldHaveSingleItem().ShouldBe((theOrder, 2, 15));
    }

    [Fact]
    public async Task a_deletion_reaches_the_later_stages()
    {
        await useAsync(theChain());
        await appendAsync(theOrder, new CbOrderCancelled());
        await processAsync();
        await theChainOfAsync(theOrder, null, 10, 0, true);

        // As if the deletion had been missed
        await corruptAsync(theOrder);
        var ticket = await submitAsync(theOrder);
        await processAsync();

        (await resultOf(ticket)).Action.ShouldBe(ActionType.Delete);
        await theChainOfAsync(theOrder, null, 10, 0, true);
    }

    // The deletion comes after the payment from before it, and before the one that is in this batch
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, 5)]
    public async Task a_deletion_takes_what_was_there_before_it(bool paidAfterwards, int? paid)
    {
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(new RcAccountProjection(), 2));
        await appendAsync(theOrder, new CbOrderCancelled());
        await processAsync();
        (await paidAsync()).ShouldBeNull();

        await using (var session = theStore.LightweightSession())
        {
            session.Store(new EoInvoice { Id = theOrder, Total = -1, Paid = -1 });
            await session.SaveChangesAsync(Cancellation);
        }

        var ticket = await submitAsync(theOrder);
        if (paidAfterwards) await appendAsync(Guid.NewGuid(), new RcPaid(theOrder, 5));
        await processAsync();
        await resultOf(ticket);

        (await paidAsync()).ShouldBe(paid);

        async Task<int?> paidAsync()
        {
            await using var query = theStore.QuerySession();
            return (await query.LoadAsync<EoInvoice>(theOrder, Cancellation))?.Paid;
        }
    }

    // Without a payment in between only the order itself brings the account back
    [Fact]
    public async Task a_document_that_came_back_only_because_of_an_earlier_one()
    {
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(new RcAccountProjection(), 2)
            .With(new RcStatementProjection(), 3));
        await appendAsync(theOrder, new CbOrderCancelled());
        await processAsync();
        await appendAsync(theOrder, new CbOrderPlaced("customer1", 300));
        await processAsync();
        (await stateAsync()).ShouldBe((300, 0, 300, 0));

        await using (var session = theStore.LightweightSession())
        {
            session.Store(new EoInvoice { Id = theOrder, Total = -1, Paid = -1 });
            session.Store(new RcStatement { Id = theOrder, Total = -1, Payments = -1 });
            await session.SaveChangesAsync(Cancellation);
        }

        var ticket = await submitAsync(theOrder);
        await processAsync();
        await resultOf(ticket);

        (await stateAsync()).ShouldBe((300, 0, 300, 0));
    }

    // Placed, paid, cancelled, paid, placed again, each in a batch of its own
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_deletion_before_the_document_came_back_is_passed_on_through_every_stage(bool paidInTheBatch)
    {
        var statements = new RcStatementProjection();
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(new RcAccountProjection(), 2)
            .With(statements, 3));
        await appendAsync(theOrder, new CbOrderCancelled());
        await processAsync();
        await appendAsync(Guid.NewGuid(), new RcPaid(theOrder, 20));
        await processAsync();
        await appendAsync(theOrder, new CbOrderPlaced("customer1", 300));
        await processAsync();
        (await stateAsync()).ShouldBe((300, 20, 300, 1));

        await using (var session = theStore.LightweightSession())
        {
            session.Store(new EoInvoice { Id = theOrder, Total = -1, Paid = -1 });
            session.Store(new RcStatement { Id = theOrder, Total = -1, Payments = -1 });
            await session.SaveChangesAsync(Cancellation);
        }

        statements.SideEffects.Clear();
        var ticket = await submitAsync(theOrder);
        if (paidInTheBatch) await appendAsync(Guid.NewGuid(), new RcPaid(theOrder, 5));
        await processAsync();
        await resultOf(ticket);

        (await stateAsync()).ShouldBe(paidInTheBatch ? (300, 25, 300, 2) : (300, 20, 300, 1));

        // The old deletion is no news
        if (paidInTheBatch)
        {
            statements.SideEffects.ShouldHaveSingleItem().Order()
                .ShouldBe([nameof(RcPaid), typeof(Updated<EoInvoice>).Name]);
        }
        else
        {
            statements.SideEffects.ShouldBeEmpty();
        }
    }

    // All of it in the batch that rebuilds the order. It comes out as a rebuild of the whole composite has it.
    [Fact]
    public async Task a_document_that_goes_and_comes_back_in_the_batch_itself()
    {
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(new RcAccountProjection(), 2)
            .With(new RcStatementProjection(), 3));

        var ticket = await submitAsync(theOrder);
        await appendAsync(theOrder, new CbOrderCancelled());
        await appendAsync(Guid.NewGuid(), new RcPaid(theOrder, 20));
        await appendAsync(theOrder, new CbOrderPlaced("customer1", 300));
        await processAsync();
        await resultOf(ticket);

        (await stateAsync()).ShouldBe((300, 20, 300, 1));
    }

    private async Task<(int, int, int, int)?> stateAsync()
    {
        await using var query = theStore.QuerySession();
        var account = await query.LoadAsync<EoInvoice>(theOrder, Cancellation);
        var statement = await query.LoadAsync<RcStatement>(theOrder, Cancellation);
        return account == null || statement == null
            ? null
            : (account.Total, account.Paid, statement.Total, statement.Payments);
    }

    [Fact]
    public async Task requests_are_carried_one_batch_at_a_time()
    {
        await useAsync(theChain());
        await corruptAsync(theOrder);
        await corruptAsync(theOther);

        var first = await submitAsync(theOrder);
        var second = await submitAsync(theOther);

        await processAsync();
        await resultOf(first);
        second.Task.IsCompleted.ShouldBeFalse();
        theRebuilder.HasUnboundRequests.ShouldBeTrue();

        await processAsync();
        await resultOf(second);
        await theChainOfAsync(theOrder, 100, 10, 90);
        await theChainOfAsync(theOther, 200, 20, 180);
    }

    // The order is folded and written into the batch by the time the invoice fails
    [Fact]
    public async Task a_failure_in_a_later_stage_leaves_everything_as_it_was_and_the_shard_goes_on()
    {
        await useAsync(theChain());
        await appendAsync(Guid.NewGuid(), new RcPoisoned(theOrder));
        await processAsync();
        await corruptAsync(theOrder);
        theInvoices.Broken[theOrder] = 1;

        var ticket = await submitAsync(theOrder);
        await appendAsync(Guid.NewGuid(), new RcPaid(theOther, 7));
        await processAsync();

        var failure = await Should.ThrowAsync<Exception>(() => resultOf(ticket));
        failure.ToString().ShouldContain("poison");
        await theChainOfAsync(theOrder, -1, -1, -1);
        await theChainOfAsync(theOther, 200, 27, 173);
        await theAgent.DidNotReceiveWithAnyArgs().ReportCriticalFailureAsync(default!, default);

        // The next request isn't held up by it
        theInvoices.Broken.Clear();
        ticket = await submitAsync(theOrder);
        await processAsync();
        await resultOf(ticket);
        await theChainOfAsync(theOrder, 100, 10, 90);
    }

    [Fact]
    public async Task the_callers_own_write_is_in_the_same_batch_and_fails_with_it()
    {
        await useAsync(theChain());
        await corruptAsync(theOrder);

        var ticket = new IdentityRebuildTicket("CbOrder",
            new IdentityRebuildRequest(StorageConstants.DefaultTenantId, theOrder)
            {
                Member = "CbOrder", InSameBatch = _ => throw new InvalidOperationException("no thanks")
            });
        var ready = new TaskCompletionSource();
        theRebuilder.Submit(ticket, theCommitted, () =>
        {
            ready.TrySetResult();
            return Task.CompletedTask;
        });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        await processAsync();

        (await Should.ThrowAsync<InvalidOperationException>(() => resultOf(ticket))).Message.ShouldBe("no thanks");
        await theChainOfAsync(theOrder, -1, -1, -1);
    }

    // The label with the old total may belong to another order, and only the grouping the other way round could tell
    [Fact]
    public async Task an_identity_that_the_document_no_longer_goes_to_stops_it()
    {
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(new RcByTotalProjection(), 2));
        await using (var session = theStore.LightweightSession())
        {
            session.Store(new CbOrder { Id = theOrder, Customer = "customer1", Total = 200 });
            await session.SaveChangesAsync(Cancellation);
        }

        var ticket = await submitAsync(theOrder);
        await processAsync();

        var failure = await Should.ThrowAsync<InvalidOperationException>(() => resultOf(ticket));
        failure.Message.ShouldContain("'200' of projection 'RcByTotal'");
        await using var query = theStore.QuerySession();
        (await query.LoadAsync<RcByTotal>(200, Cancellation)).ShouldNotBeNull().Order.ShouldBe(theOther);
    }

    // Both orders come to 200 in one batch, so the promise of one order for each label is wrong
    [Fact]
    public async Task a_second_document_for_the_same_identity_in_the_batch_stops_it()
    {
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(new RcByTotalProjection(), 2));
        await using (var session = theStore.LightweightSession())
        {
            session.Delete<CbOrder>(theOrder);
            await session.SaveChangesAsync(Cancellation);
        }

        var ticket = await submitAsync(theOrder);
        await appendAsync(theOrder, new CbOrderChanged(300));
        await appendAsync(theOther, new CbOrderChanged(300));
        await processAsync();

        var failure = await Should.ThrowAsync<InvalidOperationException>(() => resultOf(ticket));
        failure.Message.ShouldContain(nameof(AsyncOptions.HasOneUpstreamDocument));
    }

    [Fact]
    public async Task a_later_stage_that_takes_many_documents_is_refused_and_named()
    {
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(new CbCustomerProjection(), 2));

        var refusal = theRebuilder.Refuse(new IdentityRebuildTicket("CbOrder",
            new IdentityRebuildRequest(StorageConstants.DefaultTenantId, theOrder) { Member = "CbOrder" }));

        refusal.ShouldNotBeNull().Reason.ShouldBe(IdentityRebuildRefusal.NotPossibleInComposite);
        refusal.Message.ShouldContain("'CbCustomer' takes documents of 'CbOrder'");
        refusal.Message.ShouldContain(nameof(AsyncOptions.HasOneUpstreamDocument));
    }

    [Fact]
    public async Task a_document_that_is_made_from_others_is_refused()
    {
        await useAsync(theChain());

        whyNot("CbOrder").ShouldBeNull();
        whyNot("RcInvoice").ShouldNotBeNull().ShouldContain("Rebuild the document of the earlier stage instead");
        whyNot("nobody").ShouldNotBeNull();
    }

    [Fact]
    public async Task a_member_that_may_have_read_the_document_is_refused()
    {
        var reading = new CbReadingProjection();
        await useAsync(theChain().With(reading));

        whyNot("CbOrder").ShouldNotBeNull().ShouldContain("'CbReader' could read documents of");

        reading.Options.ReadsDocumentsOf<RcInvoice>();
        whyNot("CbOrder").ShouldNotBeNull().ShouldContain("'CbReader' reads RcInvoice");
    }

    [Fact]
    public async Task a_member_that_reads_no_other_is_no_obstacle()
    {
        var reading = new CbReadingProjection();
        reading.Options.ReadsNoOtherMember();
        await useAsync(theChain().With(reading));

        whyNot("CbOrder").ShouldBeNull();

        // Its own documents reach nobody
        whyNot("CbReader").ShouldBeNull();
    }

    [Fact]
    public async Task without_the_promise_about_finished_documents_it_is_refused()
    {
        await useAsync(theChain());
        theInvoices.Options.UpstreamStateIsEnough = false;

        whyNot("CbOrder").ShouldNotBeNull().ShouldContain(nameof(AsyncOptions.UpstreamStateIsEnough));
    }

    [Fact]
    public async Task stages_that_were_registered_out_of_order_are_refused()
    {
        await useAsync(new InMemoryComposite("Shop").With(new CbOrderProjection()).With(new RcReceiptProjection(), 3)
            .With(theInvoices, 2));

        whyNot("CbOrder").ShouldNotBeNull().ShouldContain("in the order they were registered in (1, 3, 2)");
    }

    [Fact]
    public async Task an_index_that_does_not_reach_back_is_refused()
    {
        await useAsync(theChain());
        await theDatabase.SetEventRangeMarkAsync(SliceIndexMarks.KeyFor("RcInvoice", theInvoices.Version), null, 2,
            Cancellation);

        var ticket = await submitAsync(theOrder);

        var refusal = await Should.ThrowAsync<IdentityRebuildRefusedException>(() => resultOf(ticket));
        refusal.Reason.ShouldBe(IdentityRebuildRefusal.SliceIndexIncomplete);
        refusal.Message.ShouldContain("A rebuild of the composite writes all of it");
        theRebuilder.HasUnboundRequests.ShouldBeFalse();
    }
}
