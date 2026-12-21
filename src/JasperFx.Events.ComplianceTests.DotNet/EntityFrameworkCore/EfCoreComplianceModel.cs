using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace JasperFx.Events.ComplianceTests.DotNet;

#region Events

public record ComplianceOrderPlaced(Guid OrderId, string CustomerName, decimal Amount, int Items);

public record ComplianceOrderShipped(Guid OrderId);

public record ComplianceOrderCancelled(Guid OrderId);

public record ComplianceCustomerOrderPlaced(Guid OrderId, string CustomerName, decimal Amount);

#endregion

#region EF Core entities

/// <summary>The aggregate an EF-backed single stream projection writes. Marten's and Polecat's <c>Order</c>.</summary>
public class ComplianceEfOrder
{
    public Guid Id { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public decimal TotalAmount { get; set; }
    public int ItemCount { get; set; }
    public bool IsShipped { get; set; }
    public bool IsCancelled { get; set; }
}

/// <summary>The side effect the single stream projection writes through the same DbContext.</summary>
public class ComplianceEfOrderSummary
{
    public Guid Id { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public decimal TotalAmount { get; set; }
    public int ItemCount { get; set; }
    public string Status { get; set; } = "Pending";
}

/// <summary>The aggregate an EF-backed multi stream projection writes, keyed on the customer's name.</summary>
public class ComplianceEfCustomerHistory
{
    public string Id { get; set; } = string.Empty;
    public int TotalOrders { get; set; }
    public decimal TotalSpent { get; set; }
}

/// <summary>The row an EF event projection writes. Polecat's <c>OrderDetail</c>.</summary>
public class ComplianceEfOrderDetail
{
    public Guid Id { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public decimal TotalAmount { get; set; }
    public bool IsShipped { get; set; }
    public string Status { get; set; } = "Unknown";
}

/// <summary>
/// The store DOCUMENT the EF event projection writes beside its EF row, through the store's own operations, so a fact
/// can see both land in one unit of work. Marten wrote an <c>Order</c> document, Polecat an <c>OrderLog</c>, Fisher an
/// <c>AuditNote</c>.
/// </summary>
public class ComplianceEfOrderLog
{
    public Guid Id { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
}

#endregion

/// <summary>
/// The DbContext every EF Core compliance projection writes through. A store builds it with the
/// <c>DbContextOptions&lt;ComplianceEfDbContext&gt;</c> constructor and its own provider.
/// </summary>
/// <remarks>
/// It counts its own construction, disposal and SELECTs against the orders table, so the disposal and batched-load
/// facts need nothing from the store: every store constructs it, and EF runs <see cref="OnConfiguring" /> whichever
/// way it was constructed. The counters are static, which is why every EF Core suite runs in one xUnit collection.
/// </remarks>
public class ComplianceEfDbContext : DbContext
{
    public const string OrdersTable = "ef_compliance_orders";

    private static int _created;
    private static int _disposed;
    private static int _orderSelects;

    private int _disposedOnce;

    public ComplianceEfDbContext(DbContextOptions<ComplianceEfDbContext> options) : base(options)
    {
        Interlocked.Increment(ref _created);
    }

    public DbSet<ComplianceEfOrder> Orders => Set<ComplianceEfOrder>();
    public DbSet<ComplianceEfOrderSummary> OrderSummaries => Set<ComplianceEfOrderSummary>();
    public DbSet<ComplianceEfCustomerHistory> CustomerHistories => Set<ComplianceEfCustomerHistory>();
    public DbSet<ComplianceEfOrderDetail> OrderDetails => Set<ComplianceEfOrderDetail>();

    public static int Created => Volatile.Read(ref _created);
    public static int Disposed => Volatile.Read(ref _disposed);

    /// <summary>SELECT commands that read <see cref="OrdersTable" /> since the last <see cref="ResetCounters" />.</summary>
    public static int OrderSelects => Volatile.Read(ref _orderSelects);

    public static void ResetCounters()
    {
        Interlocked.Exchange(ref _created, 0);
        Interlocked.Exchange(ref _disposed, 0);
        Interlocked.Exchange(ref _orderSelects, 0);
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.AddInterceptors(SelectCounter.Instance);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ComplianceEfOrder>(x =>
        {
            x.ToTable(OrdersTable);
            x.HasKey(o => o.Id);
            x.Property(o => o.CustomerName).HasMaxLength(200);
            x.Property(o => o.TotalAmount).HasPrecision(18, 2);
        });

        modelBuilder.Entity<ComplianceEfOrderSummary>(x =>
        {
            x.ToTable("ef_compliance_order_summaries");
            x.HasKey(o => o.Id);
            x.Property(o => o.CustomerName).HasMaxLength(200);
            x.Property(o => o.Status).HasMaxLength(50);
            x.Property(o => o.TotalAmount).HasPrecision(18, 2);
        });

        modelBuilder.Entity<ComplianceEfCustomerHistory>(x =>
        {
            x.ToTable("ef_compliance_customer_histories");
            x.HasKey(o => o.Id);
            x.Property(o => o.Id).HasMaxLength(200);
            x.Property(o => o.TotalSpent).HasPrecision(18, 2);
        });

        modelBuilder.Entity<ComplianceEfOrderDetail>(x =>
        {
            x.ToTable("ef_compliance_order_details");
            x.HasKey(o => o.Id);
            x.Property(o => o.CustomerName).HasMaxLength(200);
            x.Property(o => o.Status).HasMaxLength(50);
            x.Property(o => o.TotalAmount).HasPrecision(18, 2);
        });
    }

    public override void Dispose()
    {
        countDisposal();
        base.Dispose();
    }

    public override ValueTask DisposeAsync()
    {
        countDisposal();
        return base.DisposeAsync();
    }

    private void countDisposal()
    {
        // EF may route DisposeAsync through Dispose; one context counts once.
        if (Interlocked.Exchange(ref _disposedOnce, 1) == 0) Interlocked.Increment(ref _disposed);
    }

    private sealed class SelectCounter : DbCommandInterceptor
    {
        public static readonly SelectCounter Instance = new();

        private static void count(DbCommand command)
        {
            var text = command.CommandText;
            if (text.Contains("SELECT", StringComparison.OrdinalIgnoreCase)
                && text.Contains(OrdersTable, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _orderSelects);
            }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            count(command);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            count(command);
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }
    }
}

/// <summary>
/// What the EF Core compliance projections do, written once. Each store's projection class is a one-line override of
/// its own EF base class that calls in here, because the base classes, their method signatures and their session
/// types are each store's own.
/// </summary>
public static class ComplianceEfProjections
{
    /// <summary>
    /// The single stream projection's <c>ApplyEvent</c>, Marten's and Polecat's <c>OrderAggregate</c>: a placed order
    /// creates the aggregate and writes an <see cref="ComplianceEfOrderSummary" /> side effect through the same
    /// DbContext; shipped and cancelled set flags.
    /// </summary>
    public static ComplianceEfOrder? ApplyOrder(ComplianceEfOrder? snapshot, IEvent @event, ComplianceEfDbContext dbContext)
    {
        switch (@event.Data)
        {
            case ComplianceOrderPlaced placed:
                dbContext.OrderSummaries.Add(new ComplianceEfOrderSummary
                {
                    Id = placed.OrderId,
                    CustomerName = placed.CustomerName,
                    TotalAmount = placed.Amount,
                    ItemCount = placed.Items,
                    Status = "Placed"
                });

                return new ComplianceEfOrder
                {
                    Id = placed.OrderId,
                    CustomerName = placed.CustomerName,
                    TotalAmount = placed.Amount,
                    ItemCount = placed.Items
                };

            case ComplianceOrderShipped:
                if (snapshot != null) snapshot.IsShipped = true;
                return snapshot;

            case ComplianceOrderCancelled:
                if (snapshot != null) snapshot.IsCancelled = true;
                return snapshot;
        }

        return snapshot;
    }

    /// <summary>The multi stream projection's identity: one history per customer name.</summary>
    public static string CustomerIdentity(ComplianceCustomerOrderPlaced placed) => placed.CustomerName;

    /// <summary>The multi stream projection's <c>ApplyEvent</c>, Marten's and Polecat's <c>CustomerOrderHistoryProjection</c>.</summary>
    public static ComplianceEfCustomerHistory? ApplyCustomer(ComplianceEfCustomerHistory? snapshot, string identity,
        IEvent @event)
    {
        if (@event.Data is ComplianceCustomerOrderPlaced placed)
        {
            snapshot ??= new ComplianceEfCustomerHistory { Id = identity };
            snapshot.TotalOrders++;
            snapshot.TotalSpent += placed.Amount;
        }

        return snapshot;
    }

    /// <summary>
    /// The EF half of the event projection, Polecat's <c>OrderDetailProjection</c>. The store's projection also stores
    /// <see cref="OrderLogFor" />'s document through its own operations.
    /// </summary>
    public static async Task ProjectDetailAsync(IEvent @event, ComplianceEfDbContext dbContext, CancellationToken token)
    {
        switch (@event.Data)
        {
            case ComplianceOrderPlaced placed:
                dbContext.OrderDetails.Add(new ComplianceEfOrderDetail
                {
                    Id = placed.OrderId,
                    CustomerName = placed.CustomerName,
                    TotalAmount = placed.Amount,
                    Status = "Placed"
                });
                break;

            case ComplianceOrderShipped shipped:
                var detail = await dbContext.OrderDetails.FindAsync([shipped.OrderId], token);
                if (detail != null)
                {
                    detail.IsShipped = true;
                    detail.Status = "Shipped";
                }

                break;
        }
    }

    /// <summary>The document the event projection stores beside its EF row, or null for an event that writes none.</summary>
    public static ComplianceEfOrderLog? OrderLogFor(IEvent @event)
        => @event.Data is ComplianceOrderPlaced placed
            ? new ComplianceEfOrderLog { Id = placed.OrderId, CustomerName = placed.CustomerName, Status = "Placed" }
            : null;

    /// <summary>The event types every EF compliance projection handles, for a base that filters by type.</summary>
    public static IReadOnlyList<Type> OrderEventTypes { get; } =
        [typeof(ComplianceOrderPlaced), typeof(ComplianceOrderShipped), typeof(ComplianceOrderCancelled)];
}
