using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Tags;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Tote events and tags, shared by the tag read and tag value listing suites

public record ToteScanned(string Where);

public record ToteDelivered(string To);

public record ToteNoted(string Note);

/// <summary>A Guid-valued tag, so the canonical string form of a Guid is exercised.</summary>
public record DepotId(Guid Value);

/// <summary>A string-valued tag, so values can be chosen to sort the same on every engine.</summary>
public record RouteCode(string Value);

#endregion

/// <summary>
/// jasperfx#1318: <see cref="EventQuery.IncludeTags" /> and
/// <see cref="IEventStoreOperations.QueryByTagsAsync(EventTagQuery, bool, System.Threading.CancellationToken)" />.
/// Asked for, every returned event carries <em>all</em> of its tags — not only the one a tag filter selected it by
/// — and an event with none carries an empty list, never null.
/// </summary>
/// <remarks>
/// <para>
/// Each tag is compared as the <see cref="EventTag" /> it was appended as: the registered tag type and the
/// strong-typed value. Tag order on an event is not part of the contract.
/// </para>
/// <para>
/// What this does not cover: per-tenant partitioned events, where each tenant draws its own sequence and a
/// hydration by sequence alone would read another tenant's tags. No compliance configuration can switch that mode
/// on, so a store with it should cover it in its own tests.
/// </para>
/// </remarks>
[RequiresCapability("SupportsReadingEventTags")]
public abstract class EventTagReadCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const string TenantA = "acme";
    private const string TenantB = "globex";

    private static void configureCommon(ComplianceStoreConfig config)
    {
        config.AddEventType<ToteScanned>();
        config.AddEventType<ToteDelivered>();
        config.AddEventType<ToteNoted>();

        // No aggregate association: the tags are read dimensions here, not boundaries
        config.RegisterTagType<DepotId>("depot");
        config.RegisterTagType<RouteCode>("route");
    }

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_event_tag_reads";
        configureCommon(config);
    };

    private static readonly Action<ComplianceStoreConfig> _conjoinedConfiguration = config =>
    {
        config.SchemaName = "compliance_event_tag_reads_conjoined";
        config.ConjoinedEventTenancy = true;
        configureCommon(config);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private void SkipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsReadingEventTags,
            "This event store does not read back event tags (EventQuery.IncludeTags, jasperfx#1318).");

    private Task<PagedEvents> QueryAsync(EventQuery query)
        => theFixture.EventStore.OpenReadOnlyEventStore().QueryEventsAsync(query, Cancellation);

    private async Task<TOperations> OpenAsync(string? tenantId)
    {
        if (tenantId == null) return OpenSession();

        var store = (IEventStore<TOperations, TQuerySession>)EventStore;
        return store.OpenSession((await EventStore.AllDatabases()).First(), tenantId);
    }

    /// <summary>Append one event, tagged with whatever is given (or nothing), in its own save.</summary>
    private async Task AppendAsync(string? tenantId, object data, params object[] tags)
    {
        await using var session = await OpenAsync(tenantId);
        var events = EventsFor(session);
        var wrapped = events.BuildEvent(data);
        if (tags.Length > 0) wrapped.WithTag(tags);
        events.Append(Guid.NewGuid(), wrapped);
        await SaveChangesAsync(session);
    }

    private static void ShouldCarryExactly(IEvent @event, params object[] tags)
    {
        @event.Tags.ShouldNotBeNull($"{@event.EventTypeName} at {@event.Sequence} was read with its tags, so Tags is never null");
        @event.Tags.ShouldBe(tags.Select(t => new EventTag(t.GetType(), t)).ToList(), ignoreOrder: true);
    }

    private static IEvent Single<T>(PagedEvents result, Func<T, bool> which)
        => result.Events.Single(x => x.Data is T data && which(data));

    [Fact]
    public async Task an_event_query_including_tags_carries_every_tag_of_each_event()
    {
        SkipUnlessSupported();
        var depot = new DepotId(Guid.NewGuid());
        var route = new RouteCode("north01");

        await AppendAsync(null, new ToteScanned("Leeds"), depot, route);
        await AppendAsync(null, new ToteDelivered("York"), route);

        var result = await QueryAsync(new EventQuery { IncludeTags = true, PageSize = 100 });

        result.Events.Count.ShouldBe(2);
        ShouldCarryExactly(Single<ToteScanned>(result, _ => true), depot, route);
        ShouldCarryExactly(Single<ToteDelivered>(result, _ => true), route);
    }

    [Fact]
    public async Task an_untagged_event_read_with_its_tags_carries_an_empty_list()
    {
        SkipUnlessSupported();
        await AppendAsync(null, new ToteNoted("fragile"));

        var result = await QueryAsync(new EventQuery { IncludeTags = true, PageSize = 100 });

        // Empty, not null: "read, and there are none" is a different answer from "not read"
        ShouldCarryExactly(result.Events.ShouldHaveSingleItem());
    }

    [Fact]
    public async Task including_tags_returns_the_same_events_and_total()
    {
        SkipUnlessSupported();
        await AppendAsync(null, new ToteScanned("Leeds"), new DepotId(Guid.NewGuid()));
        await AppendAsync(null, new ToteNoted("fragile"));
        await AppendAsync(null, new ToteDelivered("York"), new RouteCode("north01"));

        var without = await QueryAsync(new EventQuery { PageSize = 2 });
        var with = await QueryAsync(new EventQuery { PageSize = 2, IncludeTags = true });

        with.TotalCount.ShouldBe(without.TotalCount);
        with.Events.Select(x => x.Sequence).ShouldBe(without.Events.Select(x => x.Sequence).ToList());
    }

    [Fact]
    public async Task a_later_page_carries_its_own_events_tags()
    {
        SkipUnlessSupported();
        var first = new RouteCode("north01");
        var second = new RouteCode("north02");
        var third = new RouteCode("north03");

        await AppendAsync(null, new ToteScanned("Leeds"), first);
        await AppendAsync(null, new ToteScanned("York"), second);
        await AppendAsync(null, new ToteScanned("Hull"), third);

        var result = await QueryAsync(new EventQuery { PageSize = 2, PageNumber = 2, IncludeTags = true });

        ShouldCarryExactly(result.Events.ShouldHaveSingleItem(), third);
    }

    [Fact]
    public async Task a_tag_condition_query_including_tags_carries_the_tags_it_did_not_select_on()
    {
        SkipUnlessSupported();
        var depot = new DepotId(Guid.NewGuid());
        var route = new RouteCode("north01");

        await AppendAsync(null, new ToteScanned("Leeds"), depot, route);
        await AppendAsync(null, new ToteScanned("Hull"), new RouteCode("south01"));

        var result = await QueryAsync(new EventQuery
        {
            TagConditions = EventTagQuerySpec.From(new EventTagQuery().Or(route)),
            IncludeTags = true,
            PageSize = 100
        });

        // Selected by its route, and still carrying its depot
        ShouldCarryExactly(result.Events.ShouldHaveSingleItem(), depot, route);
    }

    [Fact]
    public async Task a_tag_values_query_including_tags_carries_every_tag()
    {
        SkipUnlessSupported();
        var depot = new DepotId(Guid.NewGuid());
        var route = new RouteCode("north01");

        await AppendAsync(null, new ToteScanned("Leeds"), depot, route);
        await AppendAsync(null, new ToteScanned("Hull"), new DepotId(Guid.NewGuid()));

        var result = await QueryAsync(new EventQuery
        {
            TagValues = new Dictionary<string, string> { ["depot"] = depot.Value.ToString() },
            IncludeTags = true,
            PageSize = 100
        });

        ShouldCarryExactly(result.Events.ShouldHaveSingleItem(), depot, route);
    }

    [Fact]
    public async Task an_event_matching_several_conditions_carries_each_tag_once()
    {
        SkipUnlessSupported();
        var depot = new DepotId(Guid.NewGuid());
        var route = new RouteCode("north01");

        await AppendAsync(null, new ToteScanned("Leeds"), depot, route);

        var result = await QueryAsync(new EventQuery
        {
            TagConditions = EventTagQuerySpec.From(new EventTagQuery().Or(route).Or(depot)),
            IncludeTags = true,
            PageSize = 100
        });

        ShouldCarryExactly(result.Events.ShouldHaveSingleItem(), depot, route);
    }

    [Fact]
    public async Task query_by_tags_including_tags_carries_every_tag()
    {
        SkipUnlessSupported();
        var depot = new DepotId(Guid.NewGuid());
        var route = new RouteCode("north01");

        await AppendAsync(null, new ToteScanned("Leeds"), depot, route);
        await AppendAsync(null, new ToteDelivered("York"), depot);
        await AppendAsync(null, new ToteScanned("Hull"), new DepotId(Guid.NewGuid()));

        await using var session = OpenSession();
        var events = await EventsFor(session).QueryByTagsAsync(new EventTagQuery().Or(depot), true, Cancellation);

        events.Count.ShouldBe(2);
        events.Select(x => x.Sequence).ShouldBeInOrder(SortDirection.Ascending);
        ShouldCarryExactly(events.Single(x => x.Data is ToteScanned), depot, route);
        ShouldCarryExactly(events.Single(x => x.Data is ToteDelivered), depot);
    }

    [Fact]
    public async Task query_by_tags_without_including_tags_answers_as_the_original_overload()
    {
        SkipUnlessSupported();
        var depot = new DepotId(Guid.NewGuid());

        await AppendAsync(null, new ToteScanned("Leeds"), depot, new RouteCode("north01"));
        await AppendAsync(null, new ToteDelivered("York"), depot);

        await using var session = OpenSession();
        var query = new EventTagQuery().Or(depot);
        var original = await EventsFor(session).QueryByTagsAsync(query, Cancellation);
        var overload = await EventsFor(session).QueryByTagsAsync(query, false, Cancellation);

        overload.Select(x => x.Sequence).ShouldBe(original.Select(x => x.Sequence).ToList());
    }

    [Fact]
    public async Task a_tenant_query_reads_its_own_events_tags()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy,
            "This event store does not support conjoined event tenancy.");
        await theFixture.ConfigureAsync(_conjoinedConfiguration);
        await theFixture.CleanEventDataAsync();

        var route = new RouteCode("north01");
        var depotA = new DepotId(Guid.NewGuid());
        var depotB = new DepotId(Guid.NewGuid());

        // The same route in two tenants, each with its own depot
        await AppendAsync(TenantA, new ToteScanned("Leeds"), route, depotA);
        await AppendAsync(TenantB, new ToteScanned("Lisbon"), route, depotB);

        var result = await QueryAsync(new EventQuery { TenantId = TenantA, IncludeTags = true, PageSize = 100 });

        ShouldCarryExactly(result.Events.ShouldHaveSingleItem(), route, depotA);
    }
}
