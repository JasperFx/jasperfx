using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EventTests.Projections;
using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Subscriptions;
using EventTests.Projections.Composite;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace EventTests;

/// <summary>
/// jasperfx#815 — <c>AllShards()</c> is declared only on <c>IEventStore&lt;TOperations, TQuerySession&gt;</c>,
/// so a consumer that ships one assembly against Marten, Polecat and Fisher alike cannot ask what is
/// registered. <c>RegisteredShardNames()</c> is the non-generic way in. These pin both halves: the generic
/// interface answers it from its own registry with no change to any store, and a store that implements only
/// the non-generic interface says so rather than claiming an empty registry.
/// </summary>
public class RegisteredShardNamesTests
{
    private static AsyncShard<FakeOperations, FakeSession> shard(string projectionName, string? tenantId = null)
        => new(new AsyncOptions(), ShardRole.Projection,
            new ShardName(projectionName, ShardName.All, 1, tenantId), null!, new EventFilterable());

    // Implements the GENERIC interface and nothing else — RegisteredShardNames() is deliberately not
    // written here, because the point of the test is that the generic interface already satisfies it.
    private sealed class ShardRegistryEventStore(params AsyncShard<FakeOperations, FakeSession>[] shards)
        : IEventStore<FakeOperations, FakeSession>
    {
        public IReadOnlyList<AsyncShard<FakeOperations, FakeSession>> AllShards() => shards;

        public IEventRegistry Registry => throw new NotImplementedException();
        public Type IdentityTypeForProjectedType(Type aggregateType) => throw new NotImplementedException();
        public string DefaultDatabaseName => throw new NotImplementedException();
        public ErrorHandlingOptions ContinuousErrors => throw new NotImplementedException();
        public ErrorHandlingOptions RebuildErrors => throw new NotImplementedException();
        public TimeProvider TimeProvider => throw new NotImplementedException();
        public AutoCreate AutoCreateSchemaObjects => throw new NotImplementedException();

        public Task RewindSubscriptionProgressAsync(IEventDatabase database, string subscriptionName,
            CancellationToken token, long? sequenceFloor) => throw new NotImplementedException();

        public Task RewindAgentProgressAsync(IEventDatabase database, string shardName, CancellationToken token,
            long sequenceFloor) => throw new NotImplementedException();

        public Task TeardownExistingProjectionStateAsync(IEventDatabase database, string subscriptionName,
            CancellationToken token) => throw new NotImplementedException();

        public Task DeleteProjectionProgressAsync(IEventDatabase database, string subscriptionName,
            CancellationToken token) => throw new NotImplementedException();

        public ValueTask<IProjectionBatch<FakeOperations, FakeSession>> StartProjectionBatchAsync(EventRange range,
            IEventDatabase database, ShardExecutionMode mode, AsyncOptions projectionOptions,
            CancellationToken token) => throw new NotImplementedException();

        public IEventLoader BuildEventLoader(IEventDatabase database, ILogger loggerFactory,
            EventFilterable filtering, AsyncOptions shardOptions) => throw new NotImplementedException();

        public FakeOperations OpenSession(IEventDatabase database) => throw new NotImplementedException();

        public FakeOperations OpenSession(IEventDatabase database, string tenantId)
            => throw new NotImplementedException();

        public ErrorHandlingOptions ErrorHandlingOptions(ShardExecutionMode mode)
            => throw new NotImplementedException();

        public Task<EventStoreUsage?> TryCreateUsage(CancellationToken token) => throw new NotImplementedException();
        public Uri Subject => throw new NotImplementedException();

        public ValueTask<IProjectionDaemon> BuildProjectionDaemonAsync(
            string? tenantIdOrDatabaseIdentifier = null, ILogger? logger = null)
            => throw new NotImplementedException();

        public ValueTask<IProjectionDaemon> BuildProjectionDaemonAsync(DatabaseId id)
            => throw new NotImplementedException();

        public Meter Meter => throw new NotImplementedException();
        public ActivitySource ActivitySource => throw new NotImplementedException();
        public string MetricsPrefix => throw new NotImplementedException();
        public DatabaseCardinality DatabaseCardinality => throw new NotImplementedException();
        public bool HasMultipleTenants => throw new NotImplementedException();
        public EventStoreIdentity Identity => throw new NotImplementedException();
        public IReadOnlyEventStore OpenReadOnlyEventStore() => throw new NotImplementedException();

        public Task CompactStreamAsync(Guid streamId, CancellationToken token = default)
            => throw new NotImplementedException();

        public Task CompactStreamAsync(string streamKey, CancellationToken token = default)
            => throw new NotImplementedException();
    }

    // Implements ONLY the non-generic interface, so RegisteredShardNames() falls to the base default.
    private sealed class BareEventStore : IEventStore
    {
        public Task<EventStoreUsage?> TryCreateUsage(CancellationToken token) => throw new NotImplementedException();
        public Uri Subject => throw new NotImplementedException();

        public ValueTask<IProjectionDaemon> BuildProjectionDaemonAsync(
            string? tenantIdOrDatabaseIdentifier = null, ILogger? logger = null)
            => throw new NotImplementedException();

        public ValueTask<IProjectionDaemon> BuildProjectionDaemonAsync(DatabaseId id)
            => throw new NotImplementedException();

        public Meter Meter => throw new NotImplementedException();
        public ActivitySource ActivitySource => throw new NotImplementedException();
        public string MetricsPrefix => throw new NotImplementedException();
        public DatabaseCardinality DatabaseCardinality => throw new NotImplementedException();
        public bool HasMultipleTenants => throw new NotImplementedException();
        public EventStoreIdentity Identity => throw new NotImplementedException();
        public IReadOnlyEventStore OpenReadOnlyEventStore() => throw new NotImplementedException();

        public Task CompactStreamAsync(Guid streamId, CancellationToken token = default)
            => throw new NotImplementedException();

        public Task CompactStreamAsync(string streamKey, CancellationToken token = default)
            => throw new NotImplementedException();
    }

    // jasperfx#1575: the same shape for ProjectionDefinitions(). A store built on the generic interface answers
    // from its async shards with no change of its own, and one that implements only the non-generic interface
    // says so instead of answering an empty list.
    [Fact]
    public void the_generic_interface_answers_projection_definitions_from_its_async_shards()
    {
        var projection = Projections.Definitions.DefinitionFixtures.Validated(
            new Projections.Definitions.DefOrderSummaryProjection());

        IEventStore store = new ShardRegistryEventStore(
            ((JasperFx.Events.Subscriptions.ISubscriptionSource<FakeOperations, FakeSession>)projection).Shards().ToArray());

        var definition = store.ProjectionDefinitions().Single();

        definition.Name.ShouldBe("order-summary");
        definition.Version.ShouldBe(3u);
        definition.ShouldBe(JasperFx.Events.Projections.Definitions.ProjectionDefinition.For(projection));
    }

    [Fact]
    public void a_store_on_the_non_generic_interface_alone_refuses_projection_definitions()
    {
        IEventStore store = new BareEventStore();

        Should.Throw<NotSupportedException>(() => store.ProjectionDefinitions())
            .Message.ShouldContain(nameof(BareEventStore));
    }

    // marten#6006: accepting a definition needs a store that tracks them
    [Fact]
    public void a_store_that_does_not_track_definitions_refuses_to_accept_one()
    {
        IEventStore bare = new BareEventStore();
        IEventStore generic = new ShardRegistryEventStore();

        Should.Throw<NotSupportedException>(() => bare.AcceptProjectionDefinitionAsync("orders", null, CancellationToken.None))
            .Message.ShouldContain("does not track projection definitions");
        Should.Throw<NotSupportedException>(() => generic.AcceptProjectionDefinitionAsync("orders", null, CancellationToken.None))
            .Message.ShouldContain(nameof(ShardRegistryEventStore));
    }

    // marten#6006: the two steps the daemon gives a store do nothing until a store implements them
    [Fact]
    public async Task the_steps_around_a_shard_start_and_a_rebuild_default_to_nothing()
    {
        IEventStore<FakeOperations, FakeSession> store = new ShardRegistryEventStore();
        var database = NSubstitute.Substitute.For<IEventDatabase>();

        await store.BeforeShardStartAsync(database, new ShardName("orders"), ShardExecutionMode.Continuous,
            CancellationToken.None);
        await store.AfterProjectionRebuiltAsync(database, "orders", null, CancellationToken.None);

        NSubstitute.SubstituteExtensions.ReceivedCalls(database).ShouldBeEmpty();
    }

    [Fact]
    public void the_generic_interface_answers_from_its_own_registry()
    {
        // Held as the NON-generic interface on purpose: that is the only handle a store-agnostic
        // consumer like Wolverine.CritterWatch has, and the whole point of the issue.
        IEventStore theStore = new ShardRegistryEventStore(
            shard("WidgetTally"), shard("VoyageLog"), shard("WidgetTally", "tenant-a"));

        theStore.RegisteredShardNames().Select(x => x.Identity)
            .ShouldBe(["WidgetTally:All", "VoyageLog:All", "WidgetTally:All:tenant-a"]);
    }

    [Fact]
    public void a_tenant_qualified_shard_keeps_its_tenant_through_the_non_generic_read()
    {
        // FetchProjectionLagAsync correlates on the shard NAME, so a tenant-qualified registration has
        // to survive the trip through the non-generic surface or the correlation silently loses a cell.
        IEventStore theStore = new ShardRegistryEventStore(
            shard("WidgetTally"), shard("VoyageLog"), shard("WidgetTally", "tenant-a"));

        theStore.RegisteredShardNames().ShouldContain(x => x.TenantId == "tenant-a");
    }

    [Fact]
    public void an_empty_registry_answers_empty_rather_than_throwing()
    {
        IEventStore theStore = new ShardRegistryEventStore();

        theStore.RegisteredShardNames().ShouldBeEmpty();
    }

    [Fact]
    public void the_non_generic_default_refuses_rather_than_claiming_an_empty_registry()
    {
        // Returning [] here would be indistinguishable from "nothing is registered", which is exactly
        // the answer that latches a readiness probe green during a version bump.
        IEventStore theStore = new BareEventStore();

        Should.Throw<NotSupportedException>(() => theStore.RegisteredShardNames());
    }

    [Fact]
    public void a_non_generic_store_answers_the_overload_without_members_and_refuses_with_them()
    {
        IEventStore theStore = new BareEventStore();

        Should.Throw<NotSupportedException>(() => theStore.RegisteredShardNames(includeCompositeMembers: false));
        Should.Throw<NotSupportedException>(() => theStore.RegisteredShardNames(includeCompositeMembers: true))
            .Message.ShouldContain("2.95.1");
    }

    [Fact]
    public void a_store_built_before_2_95_refuses_the_all_tenants_stream_read_naming_itself()
    {
        // jasperfx#1079: the default must refuse, never fall back to the default-tenant read it replaces.
        IEventStore theStore = new BareEventStore();

        var ex = Should.Throw<NotSupportedException>(() => theStore.QueryStreamStatesForAllTenants());
        ex.Message.ShouldContain(nameof(BareEventStore));
        ex.Message.ShouldContain("2.95");
    }

    private static CompositeProjection<FakeOperations, FakeSession> telehealthComposite()
    {
        var composite = new CompositeProjection<FakeOperations, FakeSession>("TelehealthComposite");
        composite.StageFor(1).Add(new FakeReplayMember("Appointment", canParticipate: true));
        composite.StageFor(1).Add(new FakeReplayMember("Board", canParticipate: true));
        composite.StageFor(2).Add(new FakeReplayMember("ProviderShift", canParticipate: true));
        return composite;
    }

    [Fact]
    public void the_plain_registry_lists_a_composite_as_one_startable_shard()
    {
        // Wolverine builds an event-subscription agent per name here (GH-5002). 2.95.0 listed the members too,
        // and every member agent was refused by the daemon as an unknown shard ('Trip:V2:All'): a member runs
        // inside its composite and cannot be started alone.
        var compositeShards = ((ISubscriptionSource<FakeOperations, FakeSession>)telehealthComposite()).Shards();
        IEventStore theStore = new ShardRegistryEventStore([shard("VoyageLog"), ..compositeShards]);

        theStore.RegisteredShardNames().Select(x => x.Identity)
            .ShouldBe(["VoyageLog:All", "TelehealthComposite:All"]);
        theStore.RegisteredShardNames(includeCompositeMembers: false).Select(x => x.Identity)
            .ShouldBe(["VoyageLog:All", "TelehealthComposite:All"]);
    }

    [Fact]
    public void asked_for_members_a_composite_lists_its_constituents_after_itself()
    {
        // jasperfx#1080 (CritterWatch#1466): each constituent writes its own progression row, so a registry
        // that names only the composite leaves those rows belonging to nothing registered.
        var compositeShards = ((ISubscriptionSource<FakeOperations, FakeSession>)telehealthComposite()).Shards();
        IEventStore theStore = new ShardRegistryEventStore([shard("VoyageLog"), ..compositeShards]);

        theStore.RegisteredShardNames(includeCompositeMembers: true).Select(x => x.Identity)
            .ShouldBe(["VoyageLog:All", "TelehealthComposite:All", "Appointment:All", "Board:All", "ProviderShift:All"]);
    }

    [Fact]
    public void a_constituent_names_its_composite_and_stage()
    {
        var compositeShards = ((ISubscriptionSource<FakeOperations, FakeSession>)telehealthComposite()).Shards();
        IEventStore theStore = new ShardRegistryEventStore([..compositeShards]);

        var names = theStore.RegisteredShardNames(includeCompositeMembers: true);
        var shift = names.Single(x => x.Name == "ProviderShift");
        shift.CompositeParentName.ShouldBe("TelehealthComposite");
        shift.StageNumber.ShouldBe(2u);

        names.Single(x => x.Name == "TelehealthComposite").CompositeParentName.ShouldBeNull();
    }

    [Fact]
    public void constituent_names_carry_the_composite_tenant_binding()
    {
        // The same rule ProjectionStage.BuildExecution applies (jasperfx#419): a composite bound to a tenant
        // runs every member under that tenant, so that is the row each member writes.
        var names = telehealthComposite()
            .ConstituentShardNames(ShardName.Compose("TelehealthComposite", tenantId: "tenant-a"));

        names.Select(x => x.Identity)
            .ShouldBe(["Appointment:All:tenant-a", "Board:All:tenant-a", "ProviderShift:All:tenant-a"]);
    }

    [Fact]
    public void a_nested_composite_contributes_its_own_members()
    {
        var inner = new CompositeProjection<FakeOperations, FakeSession>("Inner");
        inner.StageFor(1).Add(new FakeReplayMember("Leaf", canParticipate: true));

        var outer = new CompositeProjection<FakeOperations, FakeSession>("Outer");
        outer.StageFor(1).Add(inner);

        outer.ConstituentShardNames().Select(x => x.Identity).ShouldBe(["Inner:All", "Leaf:All"]);
        outer.ConstituentShardNames().Single(x => x.Name == "Leaf").CompositeParentName.ShouldBe("Inner");
    }
}
