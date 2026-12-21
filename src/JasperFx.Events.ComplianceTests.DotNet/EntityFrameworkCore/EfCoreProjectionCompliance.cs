using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests.DotNet;

/// <summary>
/// The xUnit collection every EF Core compliance suite runs in, because <see cref="ComplianceEfDbContext" />'s
/// counters are static.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EfCoreComplianceCollection
{
    public const string Name = "JasperFx.Events.ComplianceTests.DotNet.EfCore";
}

/// <summary>
/// EF Core projections, written once for every store (jasperfx#1475, from marten#6366 workstream 3c). Marten and
/// Polecat kept the same projections, entities and tests under the same names; Fisher covers the same behaviour with
/// its own vocabulary. The source tests are named on each fact. Enrol both
/// <see cref="InlineEfCoreProjectionCompliance{TFixture}" /> and <see cref="AsyncEfCoreProjectionCompliance{TFixture}" />.
/// </summary>
/// <remarks>
/// Left in the stores: the retried-commit facts (Marten Bug_5603, Polecat Bug_870 / Bug_846, Fisher
/// a_retried_write_still_writes_efs_rows), because each store injects the failure its own way; connection counting
/// (Bug_5228 / Bug_5601 / Bug_846), which reads each database's own catalog; schema placement
/// (<c>EfCoreSchemaTests</c>), where Marten and Polecat deliberately differ; and conjoined tenancy, whose
/// <c>ITenanted</c> refusal is a different exception type in each store.
/// </remarks>
[Collection(EfCoreComplianceCollection.Name)]
public abstract class EfCoreProjectionCompliance<TFixture> : IAsyncLifetime
    where TFixture : EfCoreProjectionComplianceFixture, new()
{
    protected readonly TFixture theFixture = new();

    protected abstract ProjectionLifecycle Lifecycle { get; }

    public virtual ValueTask InitializeAsync() => theFixture.InitializeAsync();

    public virtual ValueTask DisposeAsync() => theFixture.DisposeAsync();

    protected async Task BuildAsync(EfComplianceProjection projection)
    {
        if (Lifecycle == ProjectionLifecycle.Inline && projection != EfComplianceProjection.EventProjection)
        {
            Assert.SkipUnless(theFixture.SupportsInlineEfCoreProjections,
                "This store does not run EF single or multi stream projections inline");
        }

        await theFixture.BuildStoreAsync(projection, Lifecycle);
    }

    protected async Task<ComplianceEfOrder?> LoadOrderAsync(Guid id)
    {
        await using var db = theFixture.CreateDbContext();
        return await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, theFixture.Cancellation);
    }

    #region Single stream

    // M EfCoreSingleStreamProjectionTestsBase.single_stream_projection_writes_aggregate_on_create
    // P ef_core_single_stream_projection_tests_base.single_stream_projection_writes_aggregate_on_create
    // F ef_core_projections.an_ef_backed_projection_is_written_by_the_daemon
    [Fact]
    public async Task a_single_stream_projection_writes_the_aggregate_through_ef_core()
    {
        await BuildAsync(EfComplianceProjection.SingleStream);

        var orderId = Guid.NewGuid();
        await theFixture.StartStreamAsync(orderId, new ComplianceOrderPlaced(orderId, "Carol", 200.00m, 5));
        await theFixture.WaitForProjectionsAsync();

        var order = await LoadOrderAsync(orderId);
        order.ShouldNotBeNull();
        order.CustomerName.ShouldBe("Carol");
        order.TotalAmount.ShouldBe(200.00m);
        order.ItemCount.ShouldBe(5);
        order.IsShipped.ShouldBeFalse();
    }

    // M single_stream_projection_evolves_aggregate_with_subsequent_events (one append)
    // P single_stream_projection_handles_multiple_events_in_one_append
    [Fact]
    public async Task several_events_in_one_append_evolve_the_aggregate()
    {
        await BuildAsync(EfComplianceProjection.SingleStream);

        var orderId = Guid.NewGuid();
        await theFixture.StartStreamAsync(orderId,
            new ComplianceOrderPlaced(orderId, "Dave", 75.00m, 2), new ComplianceOrderShipped(orderId));
        await theFixture.WaitForProjectionsAsync();

        var order = await LoadOrderAsync(orderId);
        order.ShouldNotBeNull();
        order.CustomerName.ShouldBe("Dave");
        order.IsShipped.ShouldBeTrue();
    }

    // M single_stream_projection_handles_multiple_appends
    // P single_stream_projection_evolves_aggregate_with_subsequent_events (a second session)
    [Fact]
    public async Task a_later_append_evolves_the_stored_aggregate()
    {
        await BuildAsync(EfComplianceProjection.SingleStream);

        var orderId = Guid.NewGuid();
        await theFixture.StartStreamAsync(orderId, new ComplianceOrderPlaced(orderId, "Eve", 120.00m, 3));
        await theFixture.WaitForProjectionsAsync();

        await theFixture.AppendAsync(orderId, new ComplianceOrderShipped(orderId));
        await theFixture.WaitForProjectionsAsync();

        var order = await LoadOrderAsync(orderId);
        order.ShouldNotBeNull();
        order.CustomerName.ShouldBe("Eve");
        order.TotalAmount.ShouldBe(120.00m);
        order.IsShipped.ShouldBeTrue();
    }

    // M single_stream_projection_writes_ef_core_side_effects
    // P single_stream_projection_writes_ef_core_side_effects
    [Fact]
    public async Task a_side_effect_written_through_the_dbcontext_lands_with_the_aggregate()
    {
        await BuildAsync(EfComplianceProjection.SingleStream);

        var orderId = Guid.NewGuid();
        await theFixture.StartStreamAsync(orderId, new ComplianceOrderPlaced(orderId, "Frank", 300.00m, 10));
        await theFixture.WaitForProjectionsAsync();

        await using var db = theFixture.CreateDbContext();
        var summary = await db.OrderSummaries.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == orderId, theFixture.Cancellation);
        summary.ShouldNotBeNull();
        summary.CustomerName.ShouldBe("Frank");
        summary.Status.ShouldBe("Placed");
        summary.TotalAmount.ShouldBe(300.00m);
    }

    // M Bug_5457_efcore_dbcontext_never_disposed.every_dbcontext_the_daemon_creates_is_disposed (Async)
    // P Bug_650...every_dbcontext_the_projection_storage_builds_is_disposed (Inline)
    // F ef_core_context_lifetime.an_async_batch_disposes_the_context_it_created
    [Fact]
    public async Task every_dbcontext_the_projection_creates_is_disposed()
    {
        await BuildAsync(EfComplianceProjection.SingleStream);
        ComplianceEfDbContext.ResetCounters();

        for (var i = 0; i < 5; i++)
        {
            var orderId = Guid.NewGuid();
            await theFixture.StartStreamAsync(orderId, new ComplianceOrderPlaced(orderId, $"Customer {i}", 10m, 1));
            await theFixture.WaitForProjectionsAsync();
        }

        // Give a daemon's last batch the moment it needs to let go of its context after the progression commit.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (ComplianceEfDbContext.Disposed < ComplianceEfDbContext.Created && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, theFixture.Cancellation);
        }

        ComplianceEfDbContext.Created.ShouldBeGreaterThanOrEqualTo(1);
        ComplianceEfDbContext.Disposed.ShouldBe(ComplianceEfDbContext.Created);
    }

    #endregion

    #region Multi stream

    // M EfCoreMultiStreamProjectionTestsBase.multi_stream_projection_aggregates_across_streams
    // P ef_core_multi_stream_projection_tests_base.multi_stream_projection_aggregates_across_streams
    [Fact]
    public async Task a_multi_stream_projection_aggregates_across_streams()
    {
        await BuildAsync(EfComplianceProjection.MultiStream);

        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await theFixture.StartStreamAsync(first, new ComplianceCustomerOrderPlaced(first, "Eve", 100m));
        await theFixture.StartStreamAsync(second, new ComplianceCustomerOrderPlaced(second, "Eve", 50m));
        await theFixture.WaitForProjectionsAsync();

        await using var db = theFixture.CreateDbContext();
        var history = await db.CustomerHistories.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == "Eve", theFixture.Cancellation);
        history.ShouldNotBeNull();
        history.TotalOrders.ShouldBe(2);
        history.TotalSpent.ShouldBe(150m);
    }

    // M creates_separate_aggregates_per_identity, P creates_separate_aggregates_per_identity
    [Fact]
    public async Task a_multi_stream_projection_keeps_one_aggregate_per_identity()
    {
        await BuildAsync(EfComplianceProjection.MultiStream);

        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await theFixture.StartStreamAsync(first, new ComplianceCustomerOrderPlaced(first, "Alice", 80m));
        await theFixture.StartStreamAsync(second, new ComplianceCustomerOrderPlaced(second, "Bob", 120m));
        await theFixture.WaitForProjectionsAsync();

        await using var db = theFixture.CreateDbContext();
        var histories = await db.CustomerHistories.AsNoTracking().OrderBy(x => x.Id).ToListAsync(theFixture.Cancellation);

        histories.Select(x => x.Id).ShouldBe(["Alice", "Bob"]);
        histories.Select(x => x.TotalSpent).ShouldBe([80m, 120m]);
        histories.ShouldAllBe(x => x.TotalOrders == 1);
    }

    // M multi_stream_projection_handles_subsequent_appends, P handles_subsequent_appends
    [Fact]
    public async Task a_multi_stream_projection_folds_a_later_append_into_the_stored_aggregate()
    {
        await BuildAsync(EfComplianceProjection.MultiStream);

        var first = Guid.NewGuid();
        await theFixture.StartStreamAsync(first, new ComplianceCustomerOrderPlaced(first, "Charlie", 60m));
        await theFixture.WaitForProjectionsAsync();

        var second = Guid.NewGuid();
        await theFixture.StartStreamAsync(second, new ComplianceCustomerOrderPlaced(second, "Charlie", 40m));
        await theFixture.WaitForProjectionsAsync();

        await using var db = theFixture.CreateDbContext();
        var history = await db.CustomerHistories.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == "Charlie", theFixture.Cancellation);
        history.ShouldNotBeNull();
        history.TotalOrders.ShouldBe(2);
        history.TotalSpent.ShouldBe(100m);
    }

    #endregion

    #region Event projection

    // M EfCoreEventProjectionTests.can_project_event_to_ef_core_and_marten
    // P ef_core_event_projection_tests.can_project_event_to_ef_core_and_polecat
    // F ef_core_event_projections.an_event_projection_writes_to_ef_and_fisher_in_one_transaction
    [Fact]
    public async Task an_event_projection_writes_its_ef_row_and_a_store_document_together()
    {
        await BuildAsync(EfComplianceProjection.EventProjection);

        var orderId = Guid.NewGuid();
        await theFixture.StartStreamAsync(orderId, new ComplianceOrderPlaced(orderId, "Alice", 42.00m, 1));
        await theFixture.WaitForProjectionsAsync();

        await using var db = theFixture.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == orderId, theFixture.Cancellation);
        detail.ShouldNotBeNull();
        detail.CustomerName.ShouldBe("Alice");
        detail.Status.ShouldBe("Placed");

        var log = await theFixture.LoadOrderLogAsync(orderId);
        log.ShouldNotBeNull();
        log.CustomerName.ShouldBe("Alice");
    }

    // M EfCoreEventProjectionTests.can_project_multiple_events, P can_project_multiple_events
    [Fact]
    public async Task an_event_projection_applies_each_event_to_the_row()
    {
        await BuildAsync(EfComplianceProjection.EventProjection);

        var orderId = Guid.NewGuid();
        await theFixture.StartStreamAsync(orderId, new ComplianceOrderPlaced(orderId, "Bob", 10.00m, 1));
        await theFixture.WaitForProjectionsAsync();
        await theFixture.AppendAsync(orderId, new ComplianceOrderShipped(orderId));
        await theFixture.WaitForProjectionsAsync();

        await using var db = theFixture.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == orderId, theFixture.Cancellation);
        detail.ShouldNotBeNull();
        detail.IsShipped.ShouldBeTrue();
        detail.Status.ShouldBe("Shipped");
    }

    #endregion
}

/// <summary>The EF Core projection facts with every projection registered inline.</summary>
public abstract class InlineEfCoreProjectionCompliance<TFixture> : EfCoreProjectionCompliance<TFixture>
    where TFixture : EfCoreProjectionComplianceFixture, new()
{
    protected sealed override ProjectionLifecycle Lifecycle => ProjectionLifecycle.Inline;

    // M Bug_6345_efcore_storage_loads_aggregates_one_query_per_id
    // P Bug_6345_ef_aggregates_load_one_query_per_chunk
    // F ef_core_batched_loads
    // All three: start N streams, then append to all N in one save; the aggregates load in one SELECT per 1,000 ids.
    [Theory]
    [InlineData(20, 1)]
    [InlineData(1001, 2)]
    public async Task one_save_loads_its_aggregates_in_one_query_per_thousand_ids(int streams, int expectedSelects)
    {
        await BuildAsync(EfComplianceProjection.SingleStream);

        var ids = Enumerable.Range(0, streams).Select(_ => Guid.NewGuid()).ToArray();
        await theFixture.AppendInOneSaveAsync(
            ids.Select(id => (id, (object)new ComplianceOrderPlaced(id, "Batched", 1m, 1))).ToArray(), startStreams: true);

        ComplianceEfDbContext.ResetCounters();

        await theFixture.AppendInOneSaveAsync(
            ids.Select(id => (id, (object)new ComplianceOrderShipped(id))).ToArray(), startStreams: false);

        ComplianceEfDbContext.OrderSelects.ShouldBe(expectedSelects);

        await using var db = theFixture.CreateDbContext();
        (await db.Orders.CountAsync(x => x.IsShipped, theFixture.Cancellation)).ShouldBe(streams);
    }
}

/// <summary>The EF Core projection facts with every projection registered async, run by the daemon.</summary>
public abstract class AsyncEfCoreProjectionCompliance<TFixture> : EfCoreProjectionCompliance<TFixture>
    where TFixture : EfCoreProjectionComplianceFixture, new()
{
    protected sealed override ProjectionLifecycle Lifecycle => ProjectionLifecycle.Async;
}

/// <summary>Live aggregation of an EF-backed single stream projection.</summary>
[Collection(EfCoreComplianceCollection.Name)]
public abstract class LiveEfCoreAggregationCompliance<TFixture> : IAsyncLifetime
    where TFixture : EfCoreProjectionComplianceFixture, new()
{
    protected readonly TFixture theFixture = new();

    public virtual async ValueTask InitializeAsync()
    {
        await theFixture.InitializeAsync();
        Assert.SkipUnless(theFixture.SupportsLiveEfCoreAggregation, "This store does not aggregate EF projections live");
        await theFixture.BuildStoreAsync(EfComplianceProjection.SingleStream, ProjectionLifecycle.Live);
    }

    public virtual ValueTask DisposeAsync() => theFixture.DisposeAsync();

    // M EfCoreSingleStreamProjectionLiveTests.live_aggregation_builds_aggregate_on_the_fly
    // P ef_core_single_stream_live_tests.live_aggregation_builds_aggregate_on_the_fly
    [Fact]
    public async Task live_aggregation_builds_the_aggregate_on_the_fly()
    {
        var orderId = Guid.NewGuid();
        await theFixture.StartStreamAsync(orderId,
            new ComplianceOrderPlaced(orderId, "Grace", 500.00m, 4), new ComplianceOrderShipped(orderId));

        var order = await theFixture.AggregateStreamAsync(orderId);

        order.ShouldNotBeNull();
        order.CustomerName.ShouldBe("Grace");
        order.TotalAmount.ShouldBe(500.00m);
        order.IsShipped.ShouldBeTrue();
    }

    // M live_aggregation_returns_null_for_unknown_stream, P live_aggregation_returns_null_for_unknown_stream
    [Fact]
    public async Task live_aggregation_of_an_unknown_stream_is_null()
    {
        (await theFixture.AggregateStreamAsync(Guid.NewGuid())).ShouldBeNull();
    }
}
