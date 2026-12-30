using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region the members

public record RebuiltOrderPlaced(string Customer, int Total);

public record RebuiltOrderChanged(int Total);

public record RebuiltOrderCancelled;

public record RebuiltCustomerNamed(string Customer, string Name);

public record RebuiltOrderPaid(Guid Order, int Amount);

public partial class ComplianceWatchtower
{
    public string OrderedBy { get; set; } = string.Empty;
    public int OrderTotal { get; set; }
}

/// <summary>Stage 1: an order for each stream, which an event can delete.</summary>
public partial class RebuiltOrderProjection : ComplianceWatchtowerProjectionBase
{
    public const string ProjectionName = "RebuiltOrder";

    public RebuiltOrderProjection()
    {
        Name = ProjectionName;
        Options.RebuildByIdentityPageSize = 2;
    }

    public void Apply(RebuiltOrderPlaced e, ComplianceWatchtower order)
    {
        order.OrderedBy = e.Customer;
        order.OrderTotal = e.Total;
    }

    public void Apply(RebuiltOrderChanged e, ComplianceWatchtower order) => order.OrderTotal = e.Total;

    public bool ShouldDelete(RebuiltOrderCancelled _) => true;
}

/// <summary>
/// Stage 2: the orders of a customer, from the documents of stage 1, and the customer's name, from an event of its own.
/// </summary>
public partial class RebuiltCustomerProjection : ComplianceMultiStreamProjectionBase
{
    public const string ProjectionName = "RebuiltCustomer";

    public RebuiltCustomerProjection(bool upstreamStateIsEnough = true)
    {
        Name = ProjectionName;
        Options.RebuildByIdentityPageSize = 2;
        Options.UpstreamStateIsEnough = upstreamStateIsEnough;
        Options.UseSliceIndex(SliceIndexRetention.Full);

        Identity<Updated<ComplianceWatchtower>>(x => x.Entity.OrderedBy);
        Identity<RebuiltCustomerNamed>(x => x.Customer);
    }

    public void Apply(Updated<ComplianceWatchtower> e, ComplianceDepartment customer)
    {
        customer.Names.RemoveAll(x => x.StartsWith(e.Entity.Id.ToString(), StringComparison.Ordinal));
        customer.Names.Add($"{e.Entity.Id}: {e.Entity.OrderTotal}");
        customer.Names.Sort(StringComparer.Ordinal);
    }

    public void Apply(RebuiltCustomerNamed e, ComplianceDepartment customer)
    {
        customer.Names.RemoveAll(x => x.StartsWith("name", StringComparison.Ordinal));
        customer.Names.Add($"name: {e.Name}");
        customer.Names.Sort(StringComparer.Ordinal);
    }
}

/// <summary>Stage 2 as well: what each order comes to, and -1 once it is deleted. It only has documents of stage 1.</summary>
public partial class RebuiltInvoiceProjection : ComplianceBalanceProjectionBase
{
    public const string ProjectionName = "RebuiltInvoice";

    public RebuiltInvoiceProjection()
    {
        Name = ProjectionName;
        Options.RebuildByIdentityPageSize = 2;
        Options.UpstreamStateIsEnough = true;

        Identity<Updated<ComplianceWatchtower>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<ComplianceWatchtower, Guid>>(x => x.Identity);
    }

    public void Apply(Updated<ComplianceWatchtower> e, ComplianceBalance invoice)
    {
        TallyPoison.ThrowIfPoisoned(e.Entity.Id);
        invoice.Amount = e.Entity.OrderTotal;
    }

    public void Apply(ProjectionDeleted<ComplianceWatchtower, Guid> _, ComplianceBalance invoice)
        => invoice.Amount = -1;
}

/// <summary>
/// Stage 2, with events of its own: what was paid for an order. It goes with the order, whatever was paid before.
/// </summary>
public partial class RebuiltPaymentsProjection : ComplianceBalanceProjectionBase
{
    public const string ProjectionName = "RebuiltPayments";

    public RebuiltPaymentsProjection()
    {
        Name = ProjectionName;
        Options.UpstreamStateIsEnough = true;
        Options.UseSliceIndex(SliceIndexRetention.Full);

        Identity<RebuiltOrderPaid>(x => x.Order);
        Identity<ProjectionDeleted<ComplianceWatchtower, Guid>>(x => x.Identity);
        DeleteEvent<ProjectionDeleted<ComplianceWatchtower, Guid>>();
    }

    public void Apply(RebuiltOrderPaid e, ComplianceBalance balance) => balance.Amount += e.Amount;
}

/// <summary>Stage 3: how many lines each customer of stage 2 has.</summary>
public partial class RebuiltLoyaltyProjection : ComplianceMemberLoyaltyProjectionBase
{
    public const string ProjectionName = "RebuiltLoyalty";

    public RebuiltLoyaltyProjection()
    {
        Name = ProjectionName;
        Options.UpstreamStateIsEnough = true;
        Identity<Updated<ComplianceDepartment>>(x => IdOf(x.Entity.Id));
    }

    public void Apply(Updated<ComplianceDepartment> e, ComplianceMemberLoyalty loyalty)
        => loyalty.Points = e.Entity.Names.Count;

    public static Guid IdOf(string customer) => new(MD5.HashData(Encoding.UTF8.GetBytes(customer)));
}

/// <summary>Says that it reads no other member, and then does when it is told to.</summary>
public partial class RebuiltUntruthfulProjection : ComplianceMemberLoyaltyProjectionBase
{
    public const string ProjectionName = "RebuiltUntruthful";

    public static volatile bool Reads;

    public RebuiltUntruthfulProjection()
    {
        Name = ProjectionName;
        Options.ReadsNoOtherMember();
        IdentityFromStream<RebuiltOrderPlaced>();
    }

    public override async Task EnrichEventsAsync(SliceGroup<ComplianceMemberLoyalty, Guid> group,
        ComplianceQuerySession querySession, CancellationToken cancellation)
    {
        // Called for a page without any of its events too
        if (!Reads || group.Slices.Count == 0) return;

        await querySession.LoadAsync<ComplianceDepartment>("anybody", cancellation).ConfigureAwait(false);
    }

    public void Apply(RebuiltOrderPlaced e, ComplianceMemberLoyalty loyalty) => loyalty.Points++;
}

#endregion

/// <summary>
/// Rebuilding a composite projection by identity (jasperfx#1573): one stage after the other, each member with a plan and
/// a queue of its own, and everything finished in one transaction.
/// </summary>
/// <remarks>
/// A store enrolls by overriding <c>SupportsRebuildByIdentityOfComposites</c> on its fixture. Its composite builder has to
/// implement <see cref="IComplianceCompositeBuilder.Options" />. The members need the store's rebuild from streams and
/// from a slice index.
/// </remarks>
[RequiresCapability("SupportsRebuildByIdentityOfComposites")]
public abstract class CompositeRebuildByIdentityCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const string CompositeName = "RebuiltComposite";

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private readonly List<Guid> _poisoned = new();

    private static Action<ComplianceStoreConfig> configure(string schema, Action<IComplianceCompositeBuilder> members,
        bool conjoined = false) => config =>
    {
        config.SchemaName = schema;
        config.AddEventType<RebuiltOrderPlaced>();
        config.AddEventType<RebuiltOrderChanged>();
        config.AddEventType<RebuiltOrderCancelled>();
        config.AddEventType<RebuiltCustomerNamed>();
        config.AddEventType<RebuiltOrderPaid>();
        if (conjoined) config.ConjoinedEventTenancy = true;

        config.AddCompositeProjection(CompositeName, composite =>
        {
            composite.Options.RebuildStrategy = RebuildStrategy.ByIdentity;
            members(composite);
        });
    };

    private static void threeStages(IComplianceCompositeBuilder composite)
    {
        composite.Add(new RebuiltOrderProjection(), 1);
        composite.Add(new RebuiltCustomerProjection(), 2);
        composite.Add(new RebuiltInvoiceProjection(), 2);
        composite.Add(new RebuiltLoyaltyProjection(), 3);
    }

    private static readonly Action<ComplianceStoreConfig> _configuration =
        configure("compliance_composite_by_identity", threeStages);

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsRebuildByIdentityOfComposites,
            "This event store does not rebuild composite projections by identity");
        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Pause;
        Store.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
    }

    private async Task reconfigureAsync(Action<ComplianceStoreConfig> configuration)
    {
        Assert.SkipUnless(theFixture.SupportsRebuildByIdentityOfComposites,
            "This event store does not rebuild composite projections by identity");
        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
        SkipUnlessSupported();
    }

    public override async ValueTask DisposeAsync()
    {
        RebuiltUntruthfulProjection.Reads = false;
        foreach (var identity in _poisoned) TallyPoison.Off(identity);
        await base.DisposeAsync();
    }

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).First();

    private async Task<TOperations> openAsync(string? tenantId)
        => tenantId == null ? OpenSession() : Store.OpenSession(await theDatabaseAsync(), tenantId);

    private async Task appendAsync(Guid stream, string? tenantId, params object[] events)
    {
        await using var session = await openAsync(tenantId);
        EventsFor(session).Append(stream, events);
        await SaveChangesAsync(session);
    }

    private async Task<T?> loadAsync<T>(object id, string? tenantId = null) where T : class
    {
        await using var session = await openAsync(tenantId);
        return await LoadDocumentAsync<T>(session, id);
    }

    private async Task<Guid[]> someOrdersAsync(string? tenantId = null, int count = 5)
    {
        var orders = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        for (var i = 0; i < orders.Length; i++)
        {
            await appendAsync(orders[i], tenantId, new RebuiltOrderPlaced($"customer{i % 2}", 10 + i));
        }

        await appendAsync(Guid.NewGuid(), tenantId, new RebuiltCustomerNamed("customer1", "One"));
        await appendAsync(orders[0], tenantId, new RebuiltOrderChanged(100), new RebuiltOrderChanged(101));

        // Never had an order
        await appendAsync(Guid.NewGuid(), tenantId, new RebuiltCustomerNamed("customer9", "Nine"));
        return orders;
    }

    private async Task<string> documentsAsync(IEnumerable<Guid> orders, string? tenantId = null)
    {
        var text = new StringBuilder();
        foreach (var order in orders)
        {
            var document = await loadAsync<ComplianceWatchtower>(order, tenantId);
            text.AppendLine($"order {order}: {document?.OrderedBy} {document?.OrderTotal}");
            text.AppendLine($"invoice {order}: {(await loadAsync<ComplianceBalance>(order, tenantId))?.Amount}");
        }

        foreach (var customer in new[] { "customer0", "customer1", "customer9" })
        {
            var document = await loadAsync<ComplianceDepartment>(customer, tenantId);
            text.AppendLine($"{customer}: {string.Join(", ", document?.Names ?? [])}");
            var loyalty = await loadAsync<ComplianceMemberLoyalty>(RebuiltLoyaltyProjection.IdOf(customer), tenantId);
            text.AppendLine($"loyalty {customer}: {loyalty?.Points}");
        }

        return text.ToString();
    }

    private async Task<IProjectionDaemon> aCaughtUpDaemonAsync()
    {
        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        return daemon;
    }

    private static ShardName shardFor(string name) => ShardName.Compose(name);

    private async Task<RebuildByIdentityStatus?> statusAsync(string member)
        => await (await theDatabaseAsync()).ReadRebuildByIdentityStatusAsync(shardFor(member), Cancellation);

    private async Task<long> progressAsync(string name)
        => await (await theDatabaseAsync()).ProjectionProgressFor(shardFor(name), Cancellation);

    private static readonly string[] _members =
    [
        RebuiltOrderProjection.ProjectionName, RebuiltCustomerProjection.ProjectionName,
        RebuiltInvoiceProjection.ProjectionName, RebuiltLoyaltyProjection.ProjectionName
    ];

    private async Task everyMemberIsAtAsync(long sequence)
    {
        foreach (var member in _members)
        {
            (await statusAsync(member)).ShouldNotBeNull($"{member} was rebuilt by sequence").State
                .ShouldBe(RebuildByIdentityState.Completed, member);
            (await progressAsync(member)).ShouldBe(sequence, member);
        }

        (await progressAsync(CompositeName)).ShouldBe(sequence);
    }

    [Fact]
    public void the_store_says_that_it_can()
    {
        SkipUnlessSupported();
        EventStore.SupportsRebuildByIdentityOfComposites.ShouldBeTrue();
    }

    [Fact]
    public async Task every_stage_is_what_the_running_composite_made()
    {
        SkipUnlessSupported();

        var daemon = await StartDaemonAsync();
        var orders = await someOrdersAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        var before = await documentsAsync(orders);
        var ceiling = await progressAsync(CompositeName);

        await daemon.RebuildProjectionAsync(CompositeName, _timeout, Cancellation);

        await everyMemberIsAtAsync(ceiling);
        (await documentsAsync(orders)).ShouldBe(before);

        // The composite carries on, and the next rebuild goes the same way
        await daemon.StartAgentAsync(shardFor(CompositeName), Cancellation);
        await appendAsync(orders[1], null, new RebuiltOrderChanged(500));
        await WaitForNonStaleProjectionDataAsync(_timeout);
        (await loadAsync<ComplianceBalance>(orders[1])).ShouldNotBeNull().Amount.ShouldBe(500);
        before = await documentsAsync(orders);

        await daemon.RebuildProjectionAsync(CompositeName, _timeout, Cancellation);
        await everyMemberIsAtAsync(ceiling + 1);
        (await documentsAsync(orders)).ShouldBe(before);
    }

    [Fact]
    public async Task a_deleted_document_reaches_the_later_stage_as_deleted()
    {
        SkipUnlessSupported();

        var daemon = await StartDaemonAsync();
        var gone = Guid.NewGuid();
        var back = Guid.NewGuid();
        await appendAsync(gone, null, new RebuiltOrderPlaced("customer0", 1));
        await appendAsync(back, null, new RebuiltOrderPlaced("customer0", 2));
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await appendAsync(gone, null, new RebuiltOrderCancelled());
        await appendAsync(back, null, new RebuiltOrderCancelled());
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await appendAsync(back, null, new RebuiltOrderPlaced("customer1", 3));
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await rightAsync();

        await daemon.RebuildProjectionAsync(CompositeName, _timeout, Cancellation);

        (await statusAsync(RebuiltInvoiceProjection.ProjectionName)).ShouldNotBeNull();
        await rightAsync();

        async Task rightAsync()
        {
            (await loadAsync<ComplianceWatchtower>(gone)).ShouldBeNull();
            (await loadAsync<ComplianceBalance>(gone)).ShouldNotBeNull().Amount.ShouldBe(-1);
            (await loadAsync<ComplianceBalance>(back)).ShouldNotBeNull().Amount.ShouldBe(3);
        }
    }

    // Every event in a page of its own, so the running composite was told of the deletion between the payments
    [Fact]
    public async Task a_deletion_takes_the_events_before_it_and_leaves_those_after_it()
    {
        await reconfigureAsync(configure("compliance_composite_by_identity_deletion", composite =>
        {
            composite.Add(new RebuiltOrderProjection(), 1);
            composite.Add(new RebuiltPaymentsProjection(), 2);
        }));

        var daemon = await StartDaemonAsync();
        var gone = Guid.NewGuid();
        var paidLater = Guid.NewGuid();
        var back = Guid.NewGuid();
        foreach (var order in new[] { gone, paidLater, back })
        {
            await oneAsync(order, new RebuiltOrderPlaced("customer0", 100));
            await oneAsync(Guid.NewGuid(), new RebuiltOrderPaid(order, 10));
            await oneAsync(order, new RebuiltOrderCancelled());
        }

        await oneAsync(Guid.NewGuid(), new RebuiltOrderPaid(paidLater, 5));

        // An order that exists was deleted all the same
        await oneAsync(back, new RebuiltOrderPlaced("customer0", 200));
        await oneAsync(Guid.NewGuid(), new RebuiltOrderPaid(back, 7));
        await rightAsync();

        await daemon.RebuildProjectionAsync(CompositeName, _timeout, Cancellation);

        (await statusAsync(RebuiltPaymentsProjection.ProjectionName)).ShouldNotBeNull();
        await rightAsync();

        async Task oneAsync(Guid stream, object @event)
        {
            await appendAsync(stream, null, @event);
            await WaitForNonStaleProjectionDataAsync(_timeout);
        }

        async Task rightAsync()
        {
            (await loadAsync<ComplianceBalance>(gone)).ShouldBeNull();
            (await loadAsync<ComplianceBalance>(paidLater)).ShouldNotBeNull().Amount.ShouldBe(5);
            (await loadAsync<ComplianceWatchtower>(back)).ShouldNotBeNull().OrderTotal.ShouldBe(200);
            (await loadAsync<ComplianceBalance>(back)).ShouldNotBeNull().Amount.ShouldBe(7);
        }
    }

    [Fact]
    public async Task a_rebuild_that_stopped_in_a_later_stage_is_resumed()
    {
        SkipUnlessSupported();

        var daemon = await StartDaemonAsync();
        var orders = await someOrdersAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        var before = await documentsAsync(orders);
        var ceiling = await progressAsync(CompositeName);

        _poisoned.Add(orders[0]);
        TallyPoison.On(orders[0]);
        await Should.ThrowAsync<Exception>(() =>
            daemon.RebuildProjectionAsync(CompositeName, _timeout, Cancellation));

        // Nothing moves until all of it is done, not even the member that is
        (await progressAsync(CompositeName)).ShouldBe(0);
        (await progressAsync(RebuiltOrderProjection.ProjectionName)).ShouldBe(0);
        (await Should.ThrowAsync<ShardStartException>(() =>
                daemon.StartAgentAsync(shardFor(CompositeName), Cancellation)))
            .Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);

        TallyPoison.Off(orders[0]);
        await daemon.ResumeRebuildAsync(CompositeName, null, Cancellation);

        await everyMemberIsAtAsync(ceiling);
        (await documentsAsync(orders)).ShouldBe(before);
    }

    [Fact]
    public async Task a_member_that_does_not_promise_it_sends_the_composite_by_sequence()
    {
        await reconfigureAsync(configure("compliance_composite_by_identity_undeclared", composite =>
        {
            composite.Add(new RebuiltOrderProjection(), 1);
            composite.Add(new RebuiltCustomerProjection(false), 2);
        }));

        var orders = await someOrdersAsync();
        var daemon = await aCaughtUpDaemonAsync();
        await daemon.RebuildProjectionAsync(CompositeName, _timeout, Cancellation);

        (await statusAsync(RebuiltOrderProjection.ProjectionName)).ShouldBeNull();
        (await loadAsync<ComplianceDepartment>("customer0")).ShouldNotBeNull().Names.Count
            .ShouldBe((orders.Length + 1) / 2);
    }

    [Fact]
    public async Task a_dry_run_finds_a_read_that_was_not_declared_before_anything_is_removed()
    {
        await reconfigureAsync(configure("compliance_composite_by_identity_untruthful", composite =>
        {
            composite.Add(new RebuiltOrderProjection(), 1);
            composite.Add(new RebuiltUntruthfulProjection(), 1);
            composite.Add(new RebuiltCustomerProjection(), 2);
        }));

        var orders = await someOrdersAsync();
        var daemon = await aCaughtUpDaemonAsync();
        var ceiling = await progressAsync(CompositeName);

        RebuiltUntruthfulProjection.Reads = true;
        await daemon.RebuildProjectionAsync(CompositeName, _timeout, Cancellation);

        // By sequence, where a running composite reads whatever is there
        (await statusAsync(RebuiltOrderProjection.ProjectionName)).ShouldBeNull();
        (await progressAsync(CompositeName)).ShouldBe(ceiling);
        (await loadAsync<ComplianceWatchtower>(orders[0])).ShouldNotBeNull().OrderTotal.ShouldBe(101);
    }

    // The newest event is none of that member's, so the dry run doesn't come to the read
    [Fact]
    public async Task a_read_that_was_not_declared_stops_the_rebuild()
    {
        await reconfigureAsync(configure("compliance_composite_by_identity_untruthful_later", composite =>
        {
            composite.Options.BatchSize = 1;
            composite.Add(new RebuiltOrderProjection(), 1);
            composite.Add(new RebuiltUntruthfulProjection(), 1);
            composite.Add(new RebuiltCustomerProjection(), 2);
        }));

        await someOrdersAsync();
        var daemon = await aCaughtUpDaemonAsync();

        RebuiltUntruthfulProjection.Reads = true;
        var failure = await Should.ThrowAsync<Exception>(() =>
            daemon.RebuildProjectionAsync(CompositeName, _timeout, Cancellation));

        failure.ToString().ShouldContain(RebuiltUntruthfulProjection.ProjectionName);
        failure.ToString().ShouldContain(nameof(ComplianceDepartment));
        (await progressAsync(CompositeName)).ShouldBe(0);
    }

    [Fact]
    public async Task one_identity_in_two_tenants_is_two_identities_in_every_stage()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy, "This event store has no conjoined event tenancy");
        await reconfigureAsync(configure("compliance_composite_by_identity_conjoined", threeStages, true));

        // Their customers have the same names
        var blue = await someOrdersAsync("blue");
        var red = await someOrdersAsync("red", 2);
        var daemon = await aCaughtUpDaemonAsync();
        var before = await documentsAsync(blue, "blue") + await documentsAsync(red, "red");
        var ceiling = await progressAsync(CompositeName);

        await daemon.RebuildProjectionAsync(CompositeName, _timeout, Cancellation);

        await everyMemberIsAtAsync(ceiling);
        (await documentsAsync(blue, "blue") + await documentsAsync(red, "red")).ShouldBe(before);
        (await statusAsync(RebuiltLoyaltyProjection.ProjectionName)).ShouldNotBeNull().Plans.ShouldBe(2);
    }
}
