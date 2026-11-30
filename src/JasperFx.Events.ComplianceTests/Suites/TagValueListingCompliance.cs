using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Tags;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// jasperfx#1317: <see cref="IEventDatabase.FetchTagValuesAsync" />, one tag type's values listed by value with
/// keyset paging, each with how many non-archived events carry it and the first and last of their sequences.
/// </summary>
/// <remarks>
/// <para>
/// Values are ordered in the store's native order, which differs between engines for Guids and between numbers
/// and text. So every ordering fact here uses <see cref="RouteCode" /> values of lowercase letters and digits of
/// one length, which every engine and collation sorts alike, and the Guid-valued <see cref="DepotId" /> is only
/// ever checked for membership and form.
/// </para>
/// <para>
/// Every sequence is read back from the store; nothing assumes consecutive sequences. What this does not cover:
/// per-tenant partitioned events, which no compliance configuration can switch on yet.
/// </para>
/// </remarks>
[RequiresCapability("SupportsTagValueListing")]
public abstract class TagValueListingCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const string TenantA = "acme";
    private const string TenantB = "globex";
    private const string TenantC = "initech";

    private static void configureCommon(ComplianceStoreConfig config)
    {
        config.AddEventType<ToteScanned>();
        config.AddEventType<ToteDelivered>();
        config.AddEventType<ToteNoted>();

        // The suffixes are deliberately not the CLR names, so both spellings of a tag name are exercised
        config.RegisterTagType<DepotId>("depot");
        config.RegisterTagType<RouteCode>("route");
    }

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_tag_values";
        configureCommon(config);
    };

    private static readonly Action<ComplianceStoreConfig> _conjoinedConfiguration = config =>
    {
        config.SchemaName = "compliance_tag_values_conjoined";
        config.ConjoinedEventTenancy = true;
        configureCommon(config);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private async Task<IEventDatabase> DatabaseAsync()
    {
        Assert.SkipUnless(theFixture.SupportsTagValueListing,
            "This event store does not implement IEventDatabase.FetchTagValuesAsync (jasperfx#1317).");
        return (await EventStore.AllDatabases()).First();
    }

    private async Task<TagValuePage> ListAsync(TagValueQuery query)
        => await (await DatabaseAsync()).FetchTagValuesAsync(query, Cancellation);

    private async Task<TOperations> OpenAsync(string? tenantId)
    {
        if (tenantId == null) return OpenSession();

        var store = (IEventStore<TOperations, TQuerySession>)EventStore;
        return store.OpenSession((await EventStore.AllDatabases()).First(), tenantId);
    }

    /// <summary>
    /// Append one event to <paramref name="streamId" /> in its own save, tagged with <paramref name="tags" />, and
    /// return it as stored, so its sequence is the store's.
    /// </summary>
    private async Task<IEvent> AppendAsync(string? tenantId, Guid streamId, object data, params object[] tags)
    {
        await using (var session = await OpenAsync(tenantId))
        {
            var events = EventsFor(session);
            var wrapped = events.BuildEvent(data);
            if (tags.Length > 0) wrapped.WithTag(tags);
            events.Append(streamId, wrapped);
            await SaveChangesAsync(session);
        }

        await using var query = await OpenAsync(tenantId);
        var stream = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);
        return stream[^1];
    }

    private Task<IEvent> AppendAsync(object data, params object[] tags)
        => AppendAsync(null, Guid.NewGuid(), data, tags);

    private async Task SeedRoutesAsync(params string[] routes)
    {
        foreach (var route in routes)
        {
            await AppendAsync(new ToteScanned(route), new RouteCode(route));
        }
    }

    private static IReadOnlyList<string> ValuesOf(TagValuePage page) => page.Values.Select(x => x.Value).ToList();

    private static void ShouldBeEmpty(TagValuePage page)
    {
        page.Values.ShouldBeEmpty();
        page.NextAfter.ShouldBeNull();
    }

    [Fact]
    public async Task a_tag_no_event_carries_lists_no_values()
    {
        await DatabaseAsync();
        await AppendAsync(new ToteNoted("fragile"));

        ShouldBeEmpty(await ListAsync(new TagValueQuery("RouteCode")));
    }

    [Fact]
    public async Task each_value_is_listed_once_with_its_event_count_and_sequence_span()
    {
        await DatabaseAsync();

        var first = await AppendAsync(new ToteScanned("Leeds"), new RouteCode("north01"));
        var other = await AppendAsync(new ToteScanned("Hull"), new RouteCode("south01"));
        await AppendAsync(new ToteNoted("not tagged"));
        await AppendAsync(new ToteScanned("York"), new RouteCode("north01"));
        var last = await AppendAsync(new ToteDelivered("Ripon"), new RouteCode("north01"));

        var page = await ListAsync(new TagValueQuery("RouteCode"));

        page.Values.ShouldBe([
            new TagValueSummary("north01", 3, first.Sequence, last.Sequence),
            new TagValueSummary("south01", 1, other.Sequence, other.Sequence)
        ]);
        page.NextAfter.ShouldBeNull();
    }

    [Fact]
    public async Task values_are_listed_in_order_whatever_order_they_were_appended_in()
    {
        await DatabaseAsync();
        await SeedRoutesAsync("route03", "route01", "route04", "route02");

        var page = await ListAsync(new TagValueQuery("RouteCode"));

        ValuesOf(page).ShouldBe(["route01", "route02", "route03", "route04"]);
    }

    [Theory]
    [InlineData("RouteCode")]
    [InlineData("routecode")]
    [InlineData("route")]
    [InlineData("ROUTE")]
    public async Task the_tag_is_named_by_its_clr_name_or_its_suffix_in_any_case(string tagName)
    {
        await DatabaseAsync();
        await SeedRoutesAsync("route01");

        ValuesOf(await ListAsync(new TagValueQuery(tagName))).ShouldBe(["route01"]);
    }

    [Fact]
    public async Task an_unknown_tag_name_is_refused_not_answered_empty()
    {
        var database = await DatabaseAsync();

        await Should.ThrowAsync<ArgumentException>(() =>
            database.FetchTagValuesAsync(new TagValueQuery("NoSuchTag"), Cancellation));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task a_page_size_below_one_is_refused(int pageSize)
    {
        var database = await DatabaseAsync();

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            database.FetchTagValuesAsync(new TagValueQuery("RouteCode") { PageSize = pageSize }, Cancellation));
    }

    [Fact]
    public async Task only_the_named_tag_types_values_are_listed()
    {
        await DatabaseAsync();
        var depot = new DepotId(Guid.NewGuid());
        await AppendAsync(new ToteScanned("Leeds"), depot, new RouteCode("north01"));
        await AppendAsync(new ToteScanned("Hull"), new DepotId(Guid.NewGuid()));

        ValuesOf(await ListAsync(new TagValueQuery("RouteCode"))).ShouldBe(["north01"]);
        (await ListAsync(new TagValueQuery("DepotId"))).Values.Count.ShouldBe(2);
    }

    [Fact]
    public async Task an_event_carrying_two_tag_types_counts_for_each()
    {
        await DatabaseAsync();
        var depot = new DepotId(Guid.NewGuid());
        var scanned = await AppendAsync(new ToteScanned("Leeds"), depot, new RouteCode("north01"));

        var route = (await ListAsync(new TagValueQuery("route"))).Values.ShouldHaveSingleItem();
        var depots = (await ListAsync(new TagValueQuery("depot"))).Values.ShouldHaveSingleItem();

        route.ShouldBe(new TagValueSummary("north01", 1, scanned.Sequence, scanned.Sequence));
        depots.ShouldBe(new TagValueSummary(depot.Value.ToString("d"), 1, scanned.Sequence, scanned.Sequence));
    }

    [Fact]
    public async Task a_guid_value_is_listed_in_its_canonical_form()
    {
        await DatabaseAsync();
        var depot = new DepotId(Guid.NewGuid());
        await AppendAsync(new ToteScanned("Leeds"), depot);

        // TagValueStringifier's form: lowercase, hyphenated, the form EventQuery.TagValues takes back
        (await ListAsync(new TagValueQuery("DepotId"))).Values.ShouldHaveSingleItem().Value
            .ShouldBe(depot.Value.ToString("d"));
    }

    [Fact]
    public async Task paging_walks_every_value_once_and_ends_on_the_last_page()
    {
        await DatabaseAsync();
        await SeedRoutesAsync("route05", "route02", "route07", "route01", "route06", "route03", "route04");

        var first = await ListAsync(new TagValueQuery("RouteCode") { PageSize = 3 });
        ValuesOf(first).ShouldBe(["route01", "route02", "route03"]);
        first.NextAfter.ShouldBe("route03");

        var second = await ListAsync(new TagValueQuery("RouteCode") { PageSize = 3, After = first.NextAfter });
        ValuesOf(second).ShouldBe(["route04", "route05", "route06"]);
        second.NextAfter.ShouldBe("route06");

        var third = await ListAsync(new TagValueQuery("RouteCode") { PageSize = 3, After = second.NextAfter });
        ValuesOf(third).ShouldBe(["route07"]);
        third.NextAfter.ShouldBeNull();
    }

    [Fact]
    public async Task a_full_last_page_is_not_followed_by_an_empty_one()
    {
        await DatabaseAsync();
        await SeedRoutesAsync("route01", "route02", "route03");

        var page = await ListAsync(new TagValueQuery("RouteCode") { PageSize = 3 });

        ValuesOf(page).ShouldBe(["route01", "route02", "route03"]);
        page.NextAfter.ShouldBeNull();
    }

    [Fact]
    public async Task after_is_exclusive_and_need_not_be_a_listed_value()
    {
        await DatabaseAsync();
        await SeedRoutesAsync("route01", "route03", "route05");

        ValuesOf(await ListAsync(new TagValueQuery("RouteCode") { After = "route03" }))
            .ShouldBe(["route05"]);

        // A value no event carries is still a position: a page can start after a value deleted since
        ValuesOf(await ListAsync(new TagValueQuery("RouteCode") { After = "route02" }))
            .ShouldBe(["route03", "route05"]);

        ShouldBeEmpty(await ListAsync(new TagValueQuery("RouteCode") { After = "route05" }));
    }

    [Fact]
    public async Task a_prefix_narrows_the_values_and_pages_with_after()
    {
        await DatabaseAsync();
        await SeedRoutesAsync("north01", "south01", "north02", "north03", "east0001");

        ValuesOf(await ListAsync(new TagValueQuery("RouteCode") { Prefix = "north" }))
            .ShouldBe(["north01", "north02", "north03"]);

        var first = await ListAsync(new TagValueQuery("RouteCode") { Prefix = "north", PageSize = 2 });
        ValuesOf(first).ShouldBe(["north01", "north02"]);
        first.NextAfter.ShouldBe("north02");

        var second = await ListAsync(
            new TagValueQuery("RouteCode") { Prefix = "north", PageSize = 2, After = first.NextAfter });
        ValuesOf(second).ShouldBe(["north03"]);
        second.NextAfter.ShouldBeNull();
    }

    [Fact]
    public async Task a_prefix_is_matched_case_insensitively()
    {
        await DatabaseAsync();
        var depot = new DepotId(Guid.NewGuid());
        await AppendAsync(new ToteScanned("Leeds"), depot);
        await SeedRoutesAsync("north01", "south01");

        ValuesOf(await ListAsync(new TagValueQuery("RouteCode") { Prefix = "NORTH" })).ShouldBe(["north01"]);

        // An operator's pasted Guid, in the casing another tool rendered it in
        var pasted = depot.Value.ToString("d")[..8].ToUpperInvariant();
        ValuesOf(await ListAsync(new TagValueQuery("DepotId") { Prefix = pasted }))
            .ShouldBe([depot.Value.ToString("d")]);
    }

    [Fact]
    public async Task archived_events_do_not_count()
    {
        await DatabaseAsync();
        Assert.SkipUnless(theFixture.SupportsStreamArchiving, "This event store does not archive streams.");

        var live = await AppendAsync(new ToteScanned("Leeds"), new RouteCode("north01"));
        var archivedStream = Guid.NewGuid();
        await AppendAsync(null, archivedStream, new ToteScanned("York"), new RouteCode("north01"));
        await AppendAsync(null, archivedStream, new ToteScanned("Hull"), new RouteCode("south01"));

        await using (var session = OpenSession())
        {
            EventsFor(session).ArchiveStream(archivedStream);
            await SaveChangesAsync(session);
        }

        // north01 keeps only its live event, and south01, carried only by archived events, is not listed at all
        (await ListAsync(new TagValueQuery("RouteCode"))).Values
            .ShouldBe([new TagValueSummary("north01", 1, live.Sequence, live.Sequence)]);
    }

    [Fact]
    public async Task a_tenant_lists_only_its_own_values_and_counts()
    {
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy,
            "This event store does not support conjoined event tenancy.");
        await theFixture.ConfigureAsync(_conjoinedConfiguration);
        await theFixture.CleanEventDataAsync();
        await DatabaseAsync();

        var a1 = await AppendAsync(TenantA, Guid.NewGuid(), new ToteScanned("Leeds"), new RouteCode("north01"));
        var b1 = await AppendAsync(TenantB, Guid.NewGuid(), new ToteScanned("Lisbon"), new RouteCode("north01"));
        var a2 = await AppendAsync(TenantA, Guid.NewGuid(), new ToteScanned("York"), new RouteCode("north01"));
        var b2 = await AppendAsync(TenantB, Guid.NewGuid(), new ToteScanned("Porto"), new RouteCode("south01"));

        (await ListAsync(new TagValueQuery("RouteCode") { TenantId = TenantA })).Values
            .ShouldBe([new TagValueSummary("north01", 2, a1.Sequence, a2.Sequence)]);

        (await ListAsync(new TagValueQuery("RouteCode") { TenantId = TenantB })).Values
            .ShouldBe([
                new TagValueSummary("north01", 1, b1.Sequence, b1.Sequence),
                new TagValueSummary("south01", 1, b2.Sequence, b2.Sequence)
            ]);

        ShouldBeEmpty(await ListAsync(new TagValueQuery("RouteCode") { TenantId = TenantC }));

        // No tenant: every tenant's events, counted together under one row per value
        (await ListAsync(new TagValueQuery("RouteCode"))).Values
            .ShouldBe([
                new TagValueSummary("north01", 3, a1.Sequence, a2.Sequence),
                new TagValueSummary("south01", 1, b2.Sequence, b2.Sequence)
            ]);
    }
}
