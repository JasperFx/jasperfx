using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Xunit;

namespace JasperFx.Events.ComplianceTests.DotNet;

/// <summary>Which EF Core projection a store under test registers.</summary>
public enum EfComplianceProjection
{
    /// <summary>
    /// An EF-backed single stream projection over <see cref="ComplianceEfOrder" /> keyed on the Guid stream id, applying
    /// <see cref="ComplianceEfProjections.ApplyOrder" />.
    /// </summary>
    SingleStream,

    /// <summary>
    /// An EF-backed multi stream projection over <see cref="ComplianceEfCustomerHistory" />, grouping
    /// <see cref="ComplianceCustomerOrderPlaced" /> by <see cref="ComplianceEfProjections.CustomerIdentity" /> and
    /// applying <see cref="ComplianceEfProjections.ApplyCustomer" />.
    /// </summary>
    MultiStream,

    /// <summary>
    /// An EF event projection running <see cref="ComplianceEfProjections.ProjectDetailAsync" /> and storing
    /// <see cref="ComplianceEfProjections.OrderLogFor" />'s document through the store's own operations.
    /// </summary>
    EventProjection
}

/// <summary>
/// The store side of the EF Core projection suites (jasperfx#1475): build a store with one EF projection, append, wait,
/// and hand back a <see cref="ComplianceEfDbContext" /> to read what the projection wrote.
/// </summary>
/// <remarks>
/// A new fixture is created for every fact, and <see cref="BuildStoreAsync" /> is called once per fact. Each
/// projection's EF tables must exist and be empty, and the store's event and document storage must be empty, when it
/// returns. Cache whatever is expensive.
/// </remarks>
public abstract class EfCoreProjectionComplianceFixture : IAsyncLifetime
{
    public CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public virtual ValueTask InitializeAsync() => default;

    /// <summary>Stop anything <see cref="BuildStoreAsync" /> started, such as a daemon.</summary>
    public virtual ValueTask DisposeAsync() => default;

    /// <summary>
    /// Build a store with Guid stream identities and the one projection registered with the lifecycle, its EF tables
    /// provisioned and empty, and no events or documents. For <see cref="ProjectionLifecycle.Async" /> start the
    /// daemon too, or have <see cref="WaitForProjectionsAsync" /> do it.
    /// </summary>
    public abstract Task BuildStoreAsync(EfComplianceProjection projection, ProjectionLifecycle lifecycle);

    public abstract Task StartStreamAsync(Guid streamId, params object[] events);

    public abstract Task AppendAsync(Guid streamId, params object[] events);

    /// <summary>
    /// Append to every stream in ONE unit of work, starting them when <paramref name="startStreams" /> is true. The
    /// batched-load facts measure what a single save costs.
    /// </summary>
    public abstract Task AppendInOneSaveAsync(IReadOnlyList<(Guid StreamId, object Event)> appends, bool startStreams);

    /// <summary>Return once an async projection has caught up. Nothing to do for an inline one.</summary>
    public abstract Task WaitForProjectionsAsync();

    /// <summary>A context on the store's database and schema, for reading back what a projection wrote.</summary>
    public abstract ComplianceEfDbContext CreateDbContext();

    /// <summary>Aggregate <see cref="ComplianceEfOrder" /> live from the stream, for a store built with <see cref="ProjectionLifecycle.Live" />.</summary>
    public abstract Task<ComplianceEfOrder?> AggregateStreamAsync(Guid streamId);

    /// <summary>Load the document the event projection stored.</summary>
    public abstract Task<ComplianceEfOrderLog?> LoadOrderLogAsync(Guid id);

    /// <summary>
    /// Can this store run its EF single stream and multi stream projections inline? Fisher enables EF storage per
    /// document type rather than through EF projection base classes, but still runs both lifecycles. Default true.
    /// </summary>
    public virtual bool SupportsInlineEfCoreProjections => true;

    /// <summary>Can this store aggregate an EF-backed single stream projection live? Default true.</summary>
    public virtual bool SupportsLiveEfCoreAggregation => true;
}
