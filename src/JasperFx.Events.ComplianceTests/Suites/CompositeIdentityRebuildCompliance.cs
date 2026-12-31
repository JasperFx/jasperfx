using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region the members

public record RepairedInvoicePaid(Guid Order, int Amount);

/// <summary>Stage 2: one invoice for one order of stage 1, together with payments that only it knows of.</summary>
public partial class RepairedInvoiceProjection : ComplianceBalanceProjectionBase
{
    public const string ProjectionName = "RepairedInvoice";

    public RepairedInvoiceProjection()
    {
        Name = ProjectionName;
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Options.UpstreamStateIsEnough = true;
        Options.HasOneUpstreamDocument = true;

        Identity<Updated<ComplianceWatchtower>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<ComplianceWatchtower, Guid>>(x => x.Identity);
        Identity<RepairedInvoicePaid>(x => x.Order);
    }

    public void Apply(Updated<ComplianceWatchtower> e, ComplianceBalance invoice)
    {
        TallyPoison.ThrowIfPoisoned(e.Entity.Id);
        invoice.Amount = e.Entity.OrderTotal;
    }

    public void Apply(ProjectionDeleted<ComplianceWatchtower, Guid> _, ComplianceBalance invoice) => invoice.Amount = -1;

    public void Apply(RepairedInvoicePaid e, ComplianceBalance invoice) => invoice.Payments += e.Amount;
}

public partial class ComplianceBalance
{
    public int Payments { get; set; }
}

/// <summary>Stage 3: what is left to pay of one invoice.</summary>
public partial class RepairedReceiptProjection : ComplianceMemberLoyaltyProjectionBase
{
    public const string ProjectionName = "RepairedReceipt";

    public RepairedReceiptProjection()
    {
        Name = ProjectionName;
        Options.UpstreamStateIsEnough = true;
        Options.HasOneUpstreamDocument = true;
        Identity<Updated<ComplianceBalance>>(x => x.Entity.Id);
    }

    public void Apply(Updated<ComplianceBalance> e, ComplianceMemberLoyalty receipt)
        => receipt.Points = (int)e.Entity.Amount - e.Entity.Payments;
}

#endregion

/// <summary>
/// Rebuilding one document of a composite's member while the composite runs (jasperfx#1573). The next batch of the
/// composite writes it again, with every document of a later stage that is made from it.
/// </summary>
/// <remarks>
/// A store enrolls by overriding <c>SupportsIdentityRebuildInComposites</c> on its fixture. What happens to events of the
/// very batch is pinned by the in-memory store's own tests, because no real daemon lets a test choose its batches.
/// </remarks>
[RequiresCapability("SupportsIdentityRebuildInComposites")]
public abstract class CompositeIdentityRebuildCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const string CompositeName = "RepairedComposite";
    private const string OrderName = RebuiltOrderProjection.ProjectionName;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private Guid? _poisoned;

    private static Action<ComplianceStoreConfig> configure(string schema, Action<IComplianceCompositeBuilder> members,
        bool conjoined = false) => config =>
    {
        config.SchemaName = schema;
        config.AddEventType<RebuiltOrderPlaced>();
        config.AddEventType<RebuiltOrderChanged>();
        config.AddEventType<RebuiltOrderCancelled>();
        config.AddEventType<RebuiltCustomerNamed>();
        config.AddEventType<RepairedInvoicePaid>();
        if (conjoined) config.ConjoinedEventTenancy = true;

        config.AddCompositeProjection(CompositeName, members);
    };

    private static void theChain(IComplianceCompositeBuilder composite)
    {
        composite.Add(new RebuiltOrderProjection(), 1);
        composite.Add(new RepairedInvoiceProjection(), 2);
        composite.Add(new RepairedReceiptProjection(), 3);
    }

    private static readonly Action<ComplianceStoreConfig> _configuration =
        configure("compliance_composite_repair", theChain);

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsIdentityRebuildInComposites,
            "This event store does not rebuild one document of a composite's member");
        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Pause;
    }

    private async Task reconfigureAsync(Action<ComplianceStoreConfig> configuration)
    {
        Assert.SkipUnless(theFixture.SupportsIdentityRebuildInComposites,
            "This event store does not rebuild one document of a composite's member");
        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
        SkipUnlessSupported();
    }

    public override async ValueTask DisposeAsync()
    {
        if (_poisoned is { } order) TallyPoison.Off(order);
        await base.DisposeAsync();
    }

    private async Task<TOperations> openAsync(string? tenantId)
        => tenantId == null
            ? OpenSession()
            : Store.OpenSession((await EventStore.AllDatabases()).First(), tenantId);

    private async Task appendAsync(Guid stream, string? tenantId, params object[] events)
    {
        await using var session = await openAsync(tenantId);
        EventsFor(session).Append(stream, events);
        await SaveChangesAsync(session);
    }

    private async Task<Guid> anOrderAsync(int total, int paid, string? tenantId = null, Guid? id = null)
    {
        var order = id ?? Guid.NewGuid();
        await appendAsync(order, tenantId, new RebuiltOrderPlaced("somebody", total));
        await appendAsync(Guid.NewGuid(), tenantId, new RepairedInvoicePaid(order, paid));
        return order;
    }

    private async Task corruptAsync(Guid order, string? tenantId = null)
    {
        await using var session = await openAsync(tenantId);
        StoreDocument(session, new ComplianceWatchtower { Id = order, OrderedBy = "nobody", OrderTotal = 999 });
        StoreDocument(session, new ComplianceBalance { Id = order, Amount = 999, Payments = 999 });
        StoreDocument(session, new ComplianceMemberLoyalty { Id = order, Points = 999 });
        await SaveChangesAsync(session);
    }

    private async Task<(int? Total, int? Billed, int? Paid, int? Due)> chainOfAsync(Guid order, string? tenantId = null)
    {
        await using var session = await openAsync(tenantId);
        var invoice = await LoadDocumentAsync<ComplianceBalance>(session, order);
        return ((await LoadDocumentAsync<ComplianceWatchtower>(session, order))?.OrderTotal, (int?)invoice?.Amount,
            invoice?.Payments, (await LoadDocumentAsync<ComplianceMemberLoyalty>(session, order))?.Points);
    }

    private async Task<IProjectionDaemon> aCaughtUpDaemonAsync()
    {
        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        return daemon;
    }

    private async Task<IdentityRebuildResult> rebuildAsync(IProjectionDaemon daemon, string member, Guid identity,
        string? tenantId = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        timeout.CancelAfter(_timeout);
        return await daemon.RebuildIdentityAsync(member, tenantId, identity, timeout.Token);
    }

    private async Task<string> refusalAsync(IProjectionDaemon daemon, string member, Guid identity)
    {
        var refusal = await Should.ThrowAsync<IdentityRebuildRefusedException>(() =>
            rebuildAsync(daemon, member, identity));
        refusal.Reason.ShouldBe(IdentityRebuildRefusal.NotPossibleInComposite, refusal.Message);
        return refusal.Message;
    }

    [Fact]
    public async Task a_document_and_everything_made_from_it_are_restored_and_no_other_changes()
    {
        SkipUnlessSupported();
        var order = await anOrderAsync(100, 10);
        var other = await anOrderAsync(200, 20);
        var daemon = await aCaughtUpDaemonAsync();
        (await chainOfAsync(order)).ShouldBe((100, 100, 10, 90));

        await corruptAsync(order);
        await corruptAsync(other);
        var result = await rebuildAsync(daemon, OrderName, order);

        result.Action.ShouldBe(ActionType.Store);
        (await chainOfAsync(order)).ShouldBe((100, 100, 10, 90));
        (await chainOfAsync(other)).ShouldBe((999, 999, 999, 999));
    }

    [Fact]
    public async Task the_composite_carries_on_from_the_rebuilt_documents()
    {
        SkipUnlessSupported();
        var order = await anOrderAsync(100, 10);
        var daemon = await aCaughtUpDaemonAsync();
        await corruptAsync(order);
        await rebuildAsync(daemon, OrderName, order);

        await appendAsync(order, null, new RebuiltOrderChanged(150));
        await appendAsync(Guid.NewGuid(), null, new RepairedInvoicePaid(order, 5));
        await WaitForNonStaleProjectionDataAsync(_timeout);

        (await chainOfAsync(order)).ShouldBe((150, 150, 15, 135));
    }

    [Fact]
    public async Task no_event_is_lost_or_applied_twice_while_events_arrive()
    {
        SkipUnlessSupported();
        var order = await anOrderAsync(100, 1);
        var other = await anOrderAsync(200, 1);
        var daemon = await aCaughtUpDaemonAsync();

        using var appending = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var paid = 1;
        var appender = Task.Run(async () =>
        {
            while (!appending.IsCancellationRequested)
            {
                await appendAsync(Guid.NewGuid(), null, new RepairedInvoicePaid(order, 1),
                    new RepairedInvoicePaid(other, 1));
                paid++;
                await appendAsync(order, null, new RebuiltOrderChanged(100 + paid));
            }
        }, Cancellation);

        for (var i = 0; i < 6; i++)
        {
            await corruptAsync(order);
            await rebuildAsync(daemon, OrderName, order);
        }

        await appending.CancelAsync();
        await appender;
        await WaitForNonStaleProjectionDataAsync(_timeout);

        (await chainOfAsync(order)).ShouldBe((100 + paid, 100 + paid, paid, 100));
        (await chainOfAsync(other)).ShouldBe((200, 200, paid, 200 - paid));
    }

    [Fact]
    public async Task a_deleted_document_is_deleted_again_and_the_later_stages_are_told()
    {
        SkipUnlessSupported();
        var order = await anOrderAsync(100, 10);
        var daemon = await aCaughtUpDaemonAsync();
        await appendAsync(order, null, new RebuiltOrderCancelled());
        await WaitForNonStaleProjectionDataAsync(_timeout);
        var before = await chainOfAsync(order);
        before.Total.ShouldBeNull();

        await corruptAsync(order);
        await rebuildAsync(daemon, OrderName, order);

        // It starts with the deletion, so nothing is left of what the order said before
        (await chainOfAsync(order)).ShouldBe((null, -1, 10, -11));
    }

    [Fact]
    public async Task a_failure_in_a_later_stage_changes_nothing_and_does_not_stop_the_composite()
    {
        SkipUnlessSupported();
        var order = await anOrderAsync(100, 10);
        var other = await anOrderAsync(200, 20);
        var daemon = await aCaughtUpDaemonAsync();
        await corruptAsync(order);
        _poisoned = order;
        TallyPoison.On(order);

        await Should.ThrowAsync<Exception>(() => rebuildAsync(daemon, OrderName, order));

        (await chainOfAsync(order)).ShouldBe((999, 999, 999, 999));
        await appendAsync(Guid.NewGuid(), null, new RepairedInvoicePaid(other, 5));
        await WaitForNonStaleProjectionDataAsync(_timeout);
        (await chainOfAsync(other)).ShouldBe((200, 200, 25, 175));
    }

    [Fact]
    public async Task a_document_that_is_made_from_others_is_refused()
    {
        SkipUnlessSupported();
        var order = await anOrderAsync(100, 10);
        var daemon = await aCaughtUpDaemonAsync();

        (await refusalAsync(daemon, RepairedInvoiceProjection.ProjectionName, order))
            .ShouldContain("Rebuild the document of the earlier stage instead");
    }

    [Fact]
    public async Task a_later_stage_that_takes_many_documents_is_refused_and_named()
    {
        await reconfigureAsync(configure("compliance_composite_repair_many", composite =>
        {
            composite.Add(new RebuiltOrderProjection(), 1);
            composite.Add(new RebuiltCustomerProjection(), 2);
        }));
        var order = await anOrderAsync(100, 10);
        var daemon = await aCaughtUpDaemonAsync();

        var message = await refusalAsync(daemon, OrderName, order);

        message.ShouldContain(RebuiltCustomerProjection.ProjectionName);
        message.ShouldContain(nameof(AsyncOptions.HasOneUpstreamDocument));
    }

    [Fact]
    public async Task only_the_tenant_that_was_named_is_rebuilt()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy, "This event store has no conjoined event tenancy");
        await reconfigureAsync(configure("compliance_composite_repair_conjoined", theChain, true));

        // One identity in two tenants is two documents, in every stage
        var order = await anOrderAsync(100, 10, "blue");
        await anOrderAsync(200, 20, "red", order);
        var daemon = await aCaughtUpDaemonAsync();
        await corruptAsync(order, "blue");
        await corruptAsync(order, "red");

        await rebuildAsync(daemon, OrderName, order, "blue");

        (await chainOfAsync(order, "blue")).ShouldBe((100, 100, 10, 90));
        (await chainOfAsync(order, "red")).ShouldBe((999, 999, 999, 999));
    }
}
