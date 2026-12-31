using System.Collections.Concurrent;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using Shouldly;

namespace InMemoryEventStoreTests;

#region stage 2 with events of its own

public record EoPaid(Guid Order, int Amount);

public record EoNoted(Guid Order, int Number);

public class EoInvoice
{
    public Guid Id { get; set; }
    public int Total { get; set; }
    public int Paid { get; set; }
    public long Version { get; set; }
}

/// <summary>Goes with its order, whatever was paid before.</summary>
public partial class EoInvoiceProjection : MultiStreamProjection<EoInvoice, Guid>
{
    public EoInvoiceProjection()
    {
        Name = "EoInvoice";
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Options.UpstreamStateIsEnough = true;
        Identity<Updated<CbOrder>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<CbOrder, Guid>>(x => x.Identity);
        Identity<EoPaid>(x => x.Order);
        DeleteEvent<ProjectionDeleted<CbOrder, Guid>>();
    }

    public void Apply(Updated<CbOrder> e, EoInvoice invoice) => invoice.Total = e.Entity.Total;

    public void Apply(EoPaid e, EoInvoice invoice) => invoice.Paid += e.Amount;
}

public class EoReminder
{
    public Guid Id { get; set; }
    public List<string> Told { get; set; } = [];
}

/// <summary>Stage 3: is told by its own events and by the invoice.</summary>
public partial class EoReminderProjection : MultiStreamProjection<EoReminder, Guid>
{
    public EoReminderProjection()
    {
        Name = "EoReminder";
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Options.UpstreamStateIsEnough = true;
        Identity<ProjectionDeleted<EoInvoice, Guid>>(x => x.Identity);
        Identity<EoPaid>(x => x.Order);
        Identity<EoNoted>(x => x.Order);
    }

    public void Apply(ProjectionDeleted<EoInvoice, Guid> _, EoReminder reminder) => reminder.Told.Add("deleted");
    public void Apply(EoPaid e, EoReminder reminder) => reminder.Told.Add($"paid {e.Amount}");
    public void Apply(EoNoted e, EoReminder reminder) => reminder.Told.Add($"noted {e.Number}");
}

public class EoDiary
{
    public string Id { get; set; } = "";
    public List<string> Told { get; set; } = [];
    public long Version { get; set; }
}

/// <summary>Writes down what all orders and payments tell it, in order, and what enrichment saw.</summary>
public partial class EoDiaryProjection : MultiStreamProjection<EoDiary, string>
{
    public EoDiaryProjection()
    {
        Name = "EoDiary";
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Options.UpstreamStateIsEnough = true;
        Options.ReadsNoOtherMember();

        // Not in the order in which things happen
        Identity<ProjectionDeleted<CbOrder, Guid>>(_ => "all");
        Identity<Updated<CbOrder>>(_ => "all");
        Identity<EoPaid>(_ => "all");
    }

    /// <summary>What each call of <see cref="EnrichEventsAsync" /> was given.</summary>
    public ConcurrentQueue<string[]> Enriched { get; } = new();

    // As a projection does that gives each payment the state of the order at that point
    public override Task EnrichEventsAsync(SliceGroup<EoDiary, string> group, IInMemoryQuerySession querySession,
        CancellationToken cancellation)
    {
        foreach (var slice in group.Slices) Enriched.Enqueue(slice.Events().Select(x => describe(x.Data)).ToArray());
        return Task.CompletedTask;
    }

    private static string describe(object data) => data switch
    {
        Updated<CbOrder> x => $"order {x.Entity.Total}",
        ProjectionDeleted<CbOrder, Guid> => "deleted",
        EoPaid x => $"paid {x.Amount}",
        _ => data.GetType().Name
    };

    public void Apply(Updated<CbOrder> e, EoDiary diary) => diary.Told.Add(describe(e));
    public void Apply(ProjectionDeleted<CbOrder, Guid> e, EoDiary diary) => diary.Told.Add(describe(e));
    public void Apply(EoPaid e, EoDiary diary) => diary.Told.Add(describe(e));
}

public class EoLabel
{
    public string Id { get; set; } = "";
    public List<string> Told { get; set; } = [];
}

/// <summary>An order goes to its customer, and its deletion to a document of the order.</summary>
public partial class EoLabelProjection : MultiStreamProjection<EoLabel, string>
{
    public EoLabelProjection()
    {
        Name = "EoLabel";
        Options.UpstreamStateIsEnough = true;
        Identity<Updated<CbOrder>>(x => x.Entity.Customer);
        Identity<ProjectionDeleted<CbOrder, Guid>>(x => x.Identity.ToString());
    }

    public void Apply(Updated<CbOrder> e, EoLabel label) => label.Told.Add($"order {e.Entity.Total}");
    public void Apply(ProjectionDeleted<CbOrder, Guid> _, EoLabel label) => label.Told.Add("deleted");
}

#endregion

/// <summary>
/// jasperfx#1573: in a rebuild by identity a document of an earlier stage stands where it was made, and a deletion where
/// it happened, among the stored events of an identity. The running composite gets every event in a page of its own here,
/// so it was told of them in that order.
/// </summary>
public class earlier_documents_among_an_identitys_own_events : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly InMemoryDocumentStore theStore = new();
    private readonly EoDiaryProjection theDiaries = new();
    private readonly Guid theOrder = Guid.NewGuid();
    private readonly Guid theOther = Guid.NewGuid();
    private InMemoryEventDatabase theDatabase = null!;
    private IProjectionDaemon theDaemon = null!;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        foreach (var type in new[]
                 { typeof(CbOrderPlaced), typeof(CbOrderChanged), typeof(CbOrderCancelled), typeof(EoPaid), typeof(EoNoted) })
        {
            theStore.Events.AddEventType(type);
        }

        var composite = new InMemoryComposite("Shop").With(new CbOrderProjection()).With(new EoInvoiceProjection(), 2)
            .With(theDiaries, 2).With(new EoLabelProjection(), 2).With(new EoReminderProjection(), 3);
        composite.Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        theStore.Projections.Add(composite, ProjectionLifecycle.Async);
        var decision = RebuildStrategyDecision.For(composite.Options, composite, theStore);
        decision.Effective.ShouldBe(RebuildStrategy.ByIdentity, decision.Reason);

        theDatabase = (InMemoryEventDatabase)(await theStore.AllDatabases()).Single();
        theDaemon = await theStore.BuildProjectionDaemonAsync();
        await theDaemon.StartAllAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theDaemon.StopAllAsync();
        theDaemon.Dispose();
    }

    private async Task tellAsync(Guid stream, object @event)
    {
        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(stream, @event);
            await session.SaveChangesAsync(Cancellation);
        }

        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
    }

    private Task placeAsync(Guid order, int total, string customer = "customer1")
        => tellAsync(order, new CbOrderPlaced(customer, total));

    private Task cancelAsync(Guid order) => tellAsync(order, new CbOrderCancelled());
    private Task noteAsync(Guid order, int number) => tellAsync(Guid.NewGuid(), new EoNoted(order, number));
    private Task payAsync(Guid order, int amount) => tellAsync(Guid.NewGuid(), new EoPaid(order, amount));

    private Task rebuildAsync() => theDaemon.RebuildProjectionAsync("Shop", Timeout, Cancellation);

    private async Task<(int Total, int Paid, long Version)?> invoiceAsync(Guid order)
    {
        await using var query = theStore.QuerySession();
        return await query.LoadAsync<EoInvoice>(order, Cancellation) is { } invoice
            ? (invoice.Total, invoice.Paid, invoice.Version)
            : null;
    }

    private async Task<(string[] Told, long Version)> diaryAsync()
    {
        await using var query = theStore.QuerySession();
        var diary = (await query.LoadAsync<EoDiary>("all", Cancellation)).ShouldNotBeNull();
        return (diary.Told.ToArray(), diary.Version);
    }

    private async Task<string[]> remindersAsync(Guid order)
    {
        await using var query = theStore.QuerySession();
        return (await query.LoadAsync<EoReminder>(order, Cancellation)).ShouldNotBeNull().Told.ToArray();
    }

    [Fact]
    public async Task a_deletion_takes_what_was_there_before_it()
    {
        await placeAsync(theOrder, 100);
        await payAsync(theOrder, 10);
        await payAsync(theOrder, 5);
        await cancelAsync(theOrder);
        (await invoiceAsync(theOrder)).ShouldBeNull();

        await rebuildAsync();

        (await invoiceAsync(theOrder)).ShouldBeNull();
    }

    [Fact]
    public async Task what_comes_after_a_deletion_is_kept()
    {
        await placeAsync(theOrder, 100);
        await payAsync(theOrder, 10);
        await cancelAsync(theOrder);
        await payAsync(theOrder, 5);
        var running = (await invoiceAsync(theOrder)).ShouldNotBeNull();
        (running.Total, running.Paid).ShouldBe((0, 5));

        await rebuildAsync();

        (await invoiceAsync(theOrder)).ShouldBe(running);
    }

    [Fact]
    public async Task a_deletion_before_any_event_of_its_own()
    {
        await placeAsync(theOrder, 100);
        await cancelAsync(theOrder);
        await payAsync(theOrder, 5);
        var running = (await invoiceAsync(theOrder)).ShouldNotBeNull();
        (running.Total, running.Paid).ShouldBe((0, 5));

        await rebuildAsync();

        (await invoiceAsync(theOrder)).ShouldBe(running);
    }

    [Fact]
    public async Task two_documents_deleted_at_different_points()
    {
        await payAsync(theOrder, 1);
        await placeAsync(theOrder, 100);
        await payAsync(theOrder, 2);
        await placeAsync(theOther, 200);
        await payAsync(theOther, 3);
        await cancelAsync(theOrder);
        await payAsync(theOther, 4);
        await cancelAsync(theOther);
        await payAsync(theOther, 5);
        var running = await diaryAsync();
        running.Told.ShouldBe([
            "paid 1", "order 100", "paid 2", "order 200", "paid 3", "deleted", "paid 4", "deleted", "paid 5"
        ]);

        await rebuildAsync();

        // Of a deleted order only that it is gone, and when
        var rebuilt = await diaryAsync();
        rebuilt.Told.ShouldBe(["paid 1", "paid 2", "paid 3", "deleted", "paid 4", "deleted", "paid 5"]);
        rebuilt.Version.ShouldBe(running.Version);
    }

    [Fact]
    public async Task updates_and_deletions_are_in_order_too_when_there_are_no_events_between_them()
    {
        await placeAsync(theOrder, 100);
        await placeAsync(theOther, 200);
        await cancelAsync(theOther);
        (await diaryAsync()).Told.ShouldBe(["order 100", "order 200", "deleted"]);

        await rebuildAsync();

        (await diaryAsync()).Told.ShouldBe(["order 100", "deleted"]);
    }

    [Fact]
    public async Task enrichment_gets_the_events_in_that_order()
    {
        await payAsync(theOrder, 1);
        await placeAsync(theOrder, 100);
        await payAsync(theOrder, 2);
        await placeAsync(theOther, 200);
        await cancelAsync(theOther);
        await payAsync(theOrder, 3);
        theDiaries.Enriched.Clear();

        await rebuildAsync();

        theDiaries.Enriched.ShouldContain(x =>
            x.SequenceEqual(new[] { "paid 1", "order 100", "paid 2", "deleted", "paid 3" }));
        theDiaries.Enriched.Last().ShouldBe(["paid 1", "order 100", "paid 2", "deleted", "paid 3"]);
    }

    // A document of an earlier stage has no sequence, so the version is that of the last event of its own
    [Fact]
    public async Task the_version_is_that_of_the_last_stored_event_when_an_earlier_document_comes_last()
    {
        await payAsync(theOrder, 1);
        var paid = (await diaryAsync()).Version;
        paid.ShouldBeGreaterThan(0);
        await placeAsync(theOrder, 100);

        await rebuildAsync();

        var rebuilt = await diaryAsync();
        rebuilt.Told.ShouldBe(["paid 1", "order 100"]);
        rebuilt.Version.ShouldBe(paid);
    }

    // The invoice goes with its order, in front of the payment that comes after
    [Fact]
    public async Task the_stage_after_that_is_told_at_the_same_point()
    {
        await placeAsync(theOrder, 100);
        await payAsync(theOrder, 1);
        await payAsync(theOrder, 2);
        await cancelAsync(theOrder);
        (await remindersAsync(theOrder)).ShouldBe(["paid 1", "paid 2", "deleted"]);

        await rebuildAsync();

        (await remindersAsync(theOrder)).ShouldBe(["paid 1", "paid 2", "deleted"]);
    }

    // The invoice of the first order went with it, so only what was paid since then counts
    [Fact]
    public async Task a_document_that_is_deleted_and_created_again()
    {
        await placeAsync(theOrder, 100);
        await payAsync(theOrder, 10);
        await cancelAsync(theOrder);
        await payAsync(theOrder, 5);
        await placeAsync(theOrder, 300);
        var running = (await invoiceAsync(theOrder)).ShouldNotBeNull();
        (running.Total, running.Paid).ShouldBe((300, 5));

        await rebuildAsync();

        var rebuilt = (await invoiceAsync(theOrder)).ShouldNotBeNull();
        (rebuilt.Total, rebuilt.Paid).ShouldBe((300, 5));
        (await diaryAsync()).Told.ShouldBe(["paid 10", "deleted", "paid 5", "order 300"]);
    }

    [Fact]
    public async Task a_document_that_is_deleted_twice_and_exists()
    {
        await placeAsync(theOrder, 100);
        await payAsync(theOrder, 10);
        await cancelAsync(theOrder);
        await payAsync(theOrder, 20);
        await placeAsync(theOrder, 200);
        await payAsync(theOrder, 40);
        await cancelAsync(theOrder);
        await payAsync(theOrder, 5);
        await placeAsync(theOrder, 300);
        await payAsync(theOrder, 1);
        var running = await invoiceAsync(theOrder);
        (running!.Value.Total, running.Value.Paid).ShouldBe((300, 6));

        await rebuildAsync();

        (await invoiceAsync(theOrder)).ShouldBe(running);

        // Of the last deletion only
        (await diaryAsync()).Told.ShouldBe(["paid 10", "paid 20", "paid 40", "deleted", "paid 5", "order 300", "paid 1"]);
    }

    [Fact]
    public async Task a_document_that_comes_back_and_is_deleted_again()
    {
        await placeAsync(theOrder, 100);
        await payAsync(theOrder, 10);
        await cancelAsync(theOrder);
        await placeAsync(theOrder, 200);
        await payAsync(theOrder, 20);
        await cancelAsync(theOrder);
        await payAsync(theOrder, 5);
        var running = await invoiceAsync(theOrder);
        (running!.Value.Total, running.Value.Paid).ShouldBe((0, 5));

        await rebuildAsync();

        (await invoiceAsync(theOrder)).ShouldBe(running);
        (await diaryAsync()).Told.ShouldBe(["paid 10", "paid 20", "deleted", "paid 5"]);
    }

    // Order, invoice, reminder: the invoice goes with the order and is there again with the next payment
    [Fact]
    public async Task a_stage_in_between_passes_the_deletion_on()
    {
        await placeAsync(theOrder, 100);
        await payAsync(theOrder, 10);
        await cancelAsync(theOrder);
        await placeAsync(theOrder, 200);
        await payAsync(theOrder, 5);
        (await remindersAsync(theOrder)).ShouldBe(["paid 10", "deleted", "paid 5"]);

        await rebuildAsync();

        (await remindersAsync(theOrder)).ShouldBe(["paid 10", "deleted", "paid 5"]);
    }

    // The invoice has no events of its own, and what the order was before its deletion is gone
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_stage_in_between_that_only_has_earlier_documents_passes_it_on_too(bool createdAgain)
    {
        await placeAsync(theOrder, 100);
        await noteAsync(theOrder, 1);
        await cancelAsync(theOrder);
        await noteAsync(theOrder, 2);
        if (createdAgain) await placeAsync(theOrder, 200);
        await noteAsync(theOrder, 3);
        (await remindersAsync(theOrder)).ShouldBe(["noted 1", "deleted", "noted 2", "noted 3"]);

        await rebuildAsync();

        (await remindersAsync(theOrder)).ShouldBe(["noted 1", "deleted", "noted 2", "noted 3"]);
        (await invoiceAsync(theOrder))?.Total.ShouldBe(200);
        (await invoiceAsync(theOrder) != null).ShouldBe(createdAgain);
    }

    [Fact]
    public async Task the_deletion_goes_where_the_grouping_sends_it()
    {
        await placeAsync(theOrder, 100);
        await cancelAsync(theOrder);
        await placeAsync(theOrder, 200, "customer2");

        await rebuildAsync();

        (await labelAsync(theOrder.ToString())).ShouldBe(["deleted"]);
        (await labelAsync("customer2")).ShouldBe(["order 200"]);

        async Task<string[]> labelAsync(string id)
        {
            await using var query = theStore.QuerySession();
            return (await query.LoadAsync<EoLabel>(id, Cancellation)).ShouldNotBeNull().Told.ToArray();
        }
    }

    [Fact]
    public async Task a_store_that_can_not_keep_the_deletion_stops_instead_of_writing_a_wrong_document()
    {
        await placeAsync(theOrder, 100);
        await payAsync(theOrder, 10);
        await cancelAsync(theOrder);
        await placeAsync(theOrder, 300);
        await payAsync(theOrder, 5);

        theStore.KeepsDeletedBefore = false;
        var failure = await Should.ThrowAsync<Exception>(rebuildAsync);
        failure.ToString().ShouldContain("was deleted at sequence 3 and exists again since sequence 4");
        failure.ToString().ShouldContain(theOrder.ToString());
        failure.ToString().ShouldContain("RebuildStrategy.BySequence");
        theStore.ProgressionFor("Shop:All").ShouldBe(0);

        theStore.KeepsDeletedBefore = true;
        await rebuildAsync();
        (await invoiceAsync(theOrder))!.Value.Paid.ShouldBe(5);
    }
}
