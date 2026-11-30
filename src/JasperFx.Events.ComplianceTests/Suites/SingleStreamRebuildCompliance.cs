using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// jasperfx#1322: <see cref="IEventStore.RebuildSingleStreamAsync(Type, object, string?, System.Threading.CancellationToken)" />
/// and its projection-name overload, the non-generic entry to a store's own <c>RebuildSingleStreamAsync&lt;T&gt;</c>.
/// </summary>
/// <remarks>
/// <para>
/// It reuses <see cref="IdentityRebuildCounterProjection" />, whose document counts the events it applied and
/// records their sequences, so a rebuilt document that lost or doubled an event shows it. Each fact corrupts the
/// stored document first, so a call that did nothing cannot pass.
/// </para>
/// <para>
/// The three paths of marten#6071 are covered as far as one process can: an inline projection and an async one
/// with no daemon running are aggregated and stored here, and an async one whose shard this process's daemon runs
/// goes through the daemon. Refusal of a shard live on another node is the store's own
/// <c>IdentityRebuildGuard</c> test.
/// </para>
/// </remarks>
[RequiresCapability("SupportsSingleStreamRebuild")]
public abstract class SingleStreamRebuildCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const string TenantA = "acme";
    private const string TenantB = "globex";

    private static void configureCore(ComplianceStoreConfig config, ProjectionLifecycle lifecycle)
    {
        config.AddEventType<CounterTicked>();
        config.AddEventType<CounterPoisoned>();
        config.AddEventType<CounterClosed>();
        config.AddEventType<CounterNoted>();
        config.AddProjection(new IdentityRebuildCounterProjection(), lifecycle);
    }

    private static readonly Action<ComplianceStoreConfig> _inline = config =>
    {
        config.SchemaName = "compliance_single_stream_rebuild";
        configureCore(config, ProjectionLifecycle.Inline);

        // A multi-stream projection, to be refused
        config.AddEventType<EmployeeHired>();
        config.AddEventType<EmployeeDeparted>();
        config.AddEventType<DepartmentsAudited>();
        config.AddEventType<TeamOnboarded>();
        config.AddProjection(new ComplianceDepartmentProjection(), ProjectionLifecycle.Inline);
    };

    private static readonly Action<ComplianceStoreConfig> _async = config =>
    {
        config.SchemaName = "compliance_single_stream_rebuild_async";
        configureCore(config, ProjectionLifecycle.Async);
    };

    private static readonly Action<ComplianceStoreConfig> _conjoined = config =>
    {
        config.SchemaName = "compliance_single_stream_rebuild_conjoined";
        config.ConjoinedEventTenancy = true;
        configureCore(config, ProjectionLifecycle.Inline);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _inline;

    private void SkipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsSingleStreamRebuild,
            "This event store does not implement IEventStore.RebuildSingleStreamAsync (jasperfx#1322).");

    private async Task reconfigureAsync(Action<ComplianceStoreConfig> configuration)
    {
        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
    }

    private async Task<TOperations> OpenAsync(string? tenantId)
    {
        if (tenantId == null) return OpenSession();

        var store = (IEventStore<TOperations, TQuerySession>)EventStore;
        return store.OpenSession((await EventStore.AllDatabases()).First(), tenantId);
    }

    private static object[] ticks(int count)
        => Enumerable.Range(0, count).Select(_ => (object)new CounterTicked()).ToArray();

    private async Task<Guid> aCounterAsync(string? tenantId, params object[] events)
        => await aCounterAsync(Guid.NewGuid(), tenantId, events);

    private async Task<Guid> aCounterAsync(Guid id, string? tenantId, params object[] events)
    {
        await using var session = await OpenAsync(tenantId);
        EventsFor(session).StartStream<ComplianceWatchtower>(id, events);
        await SaveChangesAsync(session);
        return id;
    }

    private async Task<ComplianceWatchtower?> loadAsync(Guid id, string? tenantId = null)
    {
        await using var session = await OpenAsync(tenantId);
        return await LoadDocumentAsync<ComplianceWatchtower>(session, id);
    }

    private async Task corruptAsync(Guid id, string? tenantId = null)
    {
        await using var session = await OpenAsync(tenantId);
        StoreDocument(session, new ComplianceWatchtower { Id = id, Ticks = 999, TickSequences = [-1] });
        await SaveChangesAsync(session);
    }

    private async Task<IReadOnlyList<long>> tickSequencesAsync(Guid id, string? tenantId = null)
    {
        await using var session = await OpenAsync(tenantId);
        var events = await EventsFor(session).FetchStreamAsync(id, token: Cancellation);
        return events.Where(x => x.Data is CounterTicked).Select(x => x.Sequence).ToList();
    }

    private async Task theDocumentMatchesItsStreamAsync(Guid id, string? tenantId = null)
    {
        var expected = await tickSequencesAsync(id, tenantId);
        var document = (await loadAsync(id, tenantId)).ShouldNotBeNull($"stream {id} has no document");

        document.Ticks.ShouldBe(expected.Count);
        document.TickSequences.ShouldBe(expected);
    }

    [Fact]
    public void the_store_says_it_can_rebuild_a_single_stream()
    {
        SkipUnlessSupported();
        EventStore.SupportsSingleStreamRebuild.ShouldBeTrue();
    }

    [Fact]
    public async Task an_inline_projection_document_is_rebuilt_from_its_stream()
    {
        SkipUnlessSupported();
        var id = await aCounterAsync(null, ticks(3));
        await corruptAsync(id);

        await EventStore.RebuildSingleStreamAsync(typeof(ComplianceWatchtower), id, null, Cancellation);

        await theDocumentMatchesItsStreamAsync(id);
    }

    [Fact]
    public async Task the_projection_name_overload_rebuilds_the_same_document()
    {
        SkipUnlessSupported();
        var id = await aCounterAsync(null, ticks(2));
        await corruptAsync(id);

        await EventStore.RebuildSingleStreamAsync(IdentityRebuildCounterProjection.ProjectionName, id, null,
            Cancellation);

        await theDocumentMatchesItsStreamAsync(id);
    }

    [Fact]
    public async Task only_the_named_stream_is_rebuilt()
    {
        SkipUnlessSupported();
        var rebuilt = await aCounterAsync(null, ticks(2));
        var other = await aCounterAsync(null, ticks(1));
        await corruptAsync(rebuilt);
        await corruptAsync(other);

        await EventStore.RebuildSingleStreamAsync(typeof(ComplianceWatchtower), rebuilt, null, Cancellation);

        await theDocumentMatchesItsStreamAsync(rebuilt);
        (await loadAsync(other)).ShouldNotBeNull().Ticks.ShouldBe(999);
    }

    [Fact]
    public async Task a_stream_that_folds_to_a_delete_leaves_no_document()
    {
        SkipUnlessSupported();
        var id = await aCounterAsync(null, [..ticks(2), new CounterClosed()]);
        await corruptAsync(id);

        await EventStore.RebuildSingleStreamAsync(typeof(ComplianceWatchtower), id, null, Cancellation);

        (await loadAsync(id)).ShouldBeNull();
    }

    [Fact]
    public async Task a_document_type_no_projection_produces_is_refused()
    {
        SkipUnlessSupported();

        await Should.ThrowAsync<ArgumentException>(() =>
            EventStore.RebuildSingleStreamAsync(typeof(SingleStreamRebuildCompliance<TFixture, TOperations, TQuerySession>),
                Guid.NewGuid(), null, Cancellation));
    }

    [Fact]
    public async Task an_unknown_projection_name_is_refused()
    {
        SkipUnlessSupported();

        await Should.ThrowAsync<ArgumentException>(() =>
            EventStore.RebuildSingleStreamAsync("NoSuchProjection", Guid.NewGuid(), null, Cancellation));
    }

    [Fact]
    public async Task a_multi_stream_projection_is_refused()
    {
        SkipUnlessSupported();

        await Should.ThrowAsync<InvalidOperationException>(() =>
            EventStore.RebuildSingleStreamAsync(typeof(ComplianceDepartment), "Engineering", null, Cancellation));
    }

    [Fact]
    public async Task an_identity_of_the_wrong_type_is_refused()
    {
        SkipUnlessSupported();

        // The compliance configuration keys streams by Guid
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            EventStore.RebuildSingleStreamAsync(typeof(ComplianceWatchtower), 42, null, Cancellation));
    }

    [Fact]
    public async Task an_async_projection_with_no_daemon_running_is_rebuilt_here()
    {
        SkipUnlessSupported();
        await reconfigureAsync(_async);

        var id = await aCounterAsync(null, ticks(3));
        await corruptAsync(id);

        await EventStore.RebuildSingleStreamAsync(typeof(ComplianceWatchtower), id, null, Cancellation);

        await theDocumentMatchesItsStreamAsync(id);
    }

    [Fact]
    public async Task an_async_projection_whose_shard_runs_here_is_rebuilt_through_the_daemon()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon, "This event store cannot run the async daemon here.");
        await reconfigureAsync(_async);

        var id = await aCounterAsync(null, ticks(2));

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(TimeSpan.FromSeconds(60));
        await corruptAsync(id);

        await EventStore.RebuildSingleStreamAsync(typeof(ComplianceWatchtower), id, null, Cancellation);

        await theDocumentMatchesItsStreamAsync(id);
    }

    [Fact]
    public async Task a_tenant_rebuild_touches_only_that_tenants_document()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy,
            "This event store does not support conjoined event tenancy.");
        await reconfigureAsync(_conjoined);

        var id = Guid.NewGuid();
        await aCounterAsync(id, TenantA, ticks(2));
        await aCounterAsync(id, TenantB, ticks(1));
        await corruptAsync(id, TenantA);
        await corruptAsync(id, TenantB);

        await EventStore.RebuildSingleStreamAsync(typeof(ComplianceWatchtower), id, TenantA, Cancellation);

        await theDocumentMatchesItsStreamAsync(id, TenantA);
        (await loadAsync(id, TenantB)).ShouldNotBeNull().Ticks.ShouldBe(999);
    }
}
