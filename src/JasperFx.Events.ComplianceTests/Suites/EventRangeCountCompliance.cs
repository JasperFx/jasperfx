using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Event range count events

public record SignalFired(string Hill);

public record SignalWatched(string Warden);

#endregion

/// <summary>
/// <see cref="IEventDatabase.CountEventsInRangesAsync" /> (jasperfx#1312): for each sequence range, how many
/// non-archived events the database holds with <c>After &lt; seq_id &lt;= UpTo</c>. Monitoring counts pending
/// work and events processed with it, so backlog, rate and ETA describe events rather than sequence distance.
/// </summary>
/// <remarks>
/// <para>
/// Every range is bounded by sequences read back from the store, and every expected count is the number of
/// this test's own events between those bounds. Nothing assumes the store hands out consecutive sequences, so
/// a store with gaps between appends passes as well.
/// </para>
/// <para>
/// What this does not cover: per-tenant partitioned events, which no compliance configuration can switch on
/// yet. A store with that mode should cover it in its own tests, where each tenant draws its own sequence.
/// </para>
/// </remarks>
[RequiresCapability("SupportsEventRangeCounts")]
public abstract class EventRangeCountCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const string TenantA = "acme";
    private const string TenantB = "globex";
    private const string TenantC = "initech";

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_event_range_count";
        config.AddEventType<SignalFired>();
        config.AddEventType<SignalWatched>();
    };

    private static readonly Action<ComplianceStoreConfig> _conjoinedConfiguration = config =>
    {
        config.SchemaName = "compliance_event_range_count_conjoined";
        config.ConjoinedEventTenancy = true;
        config.AddEventType<SignalFired>();
        config.AddEventType<SignalWatched>();
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private async Task<IEventDatabase> DatabaseAsync()
    {
        Assert.SkipUnless(theFixture.SupportsEventRangeCounts,
            "This event store does not implement IEventDatabase.CountEventsInRangesAsync (jasperfx#1312).");
        return (await EventStore.AllDatabases()).First();
    }

    private Task<IReadOnlyList<EventRangeCount>> CountAsync(IEventDatabase database,
        params (string? TenantId, long After, long UpTo)[] ranges)
        => database.CountEventsInRangesAsync(ranges, Cancellation);

    private async Task<long> CountOneAsync(IEventDatabase database, string? tenantId, long after, long upTo)
        => (await CountAsync(database, (tenantId, after, upTo))).ShouldHaveSingleItem().Count;

    /// <summary>
    /// Start a stream in its own session and read its events back from the store, so the sequences are the
    /// stored ones.
    /// </summary>
    private async Task<IReadOnlyList<IEvent>> StartAsync(Guid streamId, string? tenantId, params object[] events)
    {
        await using (var session = await OpenAsync(tenantId))
        {
            EventsFor(session).StartStream(streamId, events);
            await SaveChangesAsync(session);
        }

        await using var query = await OpenAsync(tenantId);
        return await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);
    }

    private async Task<TOperations> OpenAsync(string? tenantId)
    {
        if (tenantId == null) return OpenSession();

        var store = (IEventStore<TOperations, TQuerySession>)EventStore;
        return store.OpenSession((await EventStore.AllDatabases()).First(), tenantId);
    }

    private async Task ArchiveAsync(Guid streamId)
    {
        await using var session = OpenSession();
        EventsFor(session).ArchiveStream(streamId);
        await SaveChangesAsync(session);
    }

    /// <summary>Five events on one stream, read back in sequence order.</summary>
    private async Task<IReadOnlyList<IEvent>> FiveEventsAsync()
    {
        var events = await StartAsync(Guid.NewGuid(), null,
            new SignalFired("Amon Din"),
            new SignalWatched("Hirgon"),
            new SignalWatched("Beregond"),
            new SignalWatched("Ingold"),
            new SignalWatched("Damrod"));

        events.Count.ShouldBe(5);
        events.Select(x => x.Sequence).ShouldBeInOrder(SortDirection.Ascending);
        events.Select(x => x.Sequence).Distinct().Count().ShouldBe(5);

        return events;
    }

    [Fact]
    public async Task asking_about_no_ranges_returns_no_answers()
    {
        var database = await DatabaseAsync();
        await FiveEventsAsync();

        (await CountAsync(database)).ShouldBeEmpty();
    }

    [Fact]
    public async Task an_empty_store_counts_zero()
    {
        var database = await DatabaseAsync();

        var count = (await CountAsync(database, (null, 0, 1000))).ShouldHaveSingleItem();

        count.Count.ShouldBe(0);
        count.TenantId.ShouldBeNull();
        count.After.ShouldBe(0);
        count.UpTo.ShouldBe(1000);
    }

    [Fact]
    public async Task a_shard_that_has_processed_nothing_counts_every_event()
    {
        var database = await DatabaseAsync();
        var events = await FiveEventsAsync();

        (await CountOneAsync(database, null, 0, events[4].Sequence)).ShouldBe(5);
    }

    [Fact]
    public async Task the_lower_bound_is_exclusive_and_the_upper_bound_inclusive()
    {
        var database = await DatabaseAsync();
        var events = await FiveEventsAsync();

        // (e0, e3] holds e1, e2 and e3: the event AT After has been processed, the one AT UpTo has not
        (await CountOneAsync(database, null, events[0].Sequence, events[3].Sequence)).ShouldBe(3);

        // (e0 - 1, e0] holds e0 alone
        (await CountOneAsync(database, null, events[0].Sequence - 1, events[0].Sequence)).ShouldBe(1);

        // (e3, e4] holds e4 alone
        (await CountOneAsync(database, null, events[3].Sequence, events[4].Sequence)).ShouldBe(1);
    }

    [Fact]
    public async Task a_zero_width_range_counts_zero()
    {
        var database = await DatabaseAsync();
        var events = await FiveEventsAsync();

        // A shard at the head: nothing is pending, even though an event sits AT the position
        (await CountOneAsync(database, null, events[4].Sequence, events[4].Sequence)).ShouldBe(0);
        (await CountOneAsync(database, null, events[2].Sequence, events[2].Sequence)).ShouldBe(0);
    }

    [Fact]
    public async Task an_inverted_range_counts_zero()
    {
        var database = await DatabaseAsync();
        var events = await FiveEventsAsync();

        var count = (await CountAsync(database, (null, events[3].Sequence, events[0].Sequence)))
            .ShouldHaveSingleItem();

        count.Count.ShouldBe(0);

        // Echoed as asked, not normalized
        count.After.ShouldBe(events[3].Sequence);
        count.UpTo.ShouldBe(events[0].Sequence);
    }

    [Fact]
    public async Task the_part_of_a_range_above_the_high_water_mark_counts_nothing()
    {
        var database = await DatabaseAsync();
        var events = await FiveEventsAsync();
        var head = events[4].Sequence;

        (await CountOneAsync(database, null, events[2].Sequence, head + 1000)).ShouldBe(2);
        (await CountOneAsync(database, null, head, head + 1000)).ShouldBe(0);
        (await CountOneAsync(database, null, head + 500, head + 1000)).ShouldBe(0);
    }

    [Fact]
    public async Task events_on_every_stream_count()
    {
        // A shard's pending work is every event in the database past its position, whichever stream it is on
        var database = await DatabaseAsync();
        var first = await StartAsync(Guid.NewGuid(), null, new SignalFired("Eilenach"), new SignalWatched("Hirluin"));
        var second = await StartAsync(Guid.NewGuid(), null, new SignalFired("Nardol"));
        var third = await StartAsync(Guid.NewGuid(), null, new SignalFired("Erelas"), new SignalWatched("Forlong"));

        (await CountOneAsync(database, null, 0, third[^1].Sequence)).ShouldBe(5);
        (await CountOneAsync(database, null, first[0].Sequence, second[0].Sequence)).ShouldBe(2);
    }

    [Fact]
    public async Task answers_come_back_one_per_range_in_the_order_asked_duplicates_included()
    {
        var database = await DatabaseAsync();
        var events = await FiveEventsAsync();
        var head = events[4].Sequence;

        (string? TenantId, long After, long UpTo)[] ranges =
        [
            (null, events[2].Sequence, head),
            (null, 0, head),
            (null, head, head),
            (null, events[2].Sequence, head),
            (null, events[3].Sequence, events[1].Sequence),
            (null, 0, events[0].Sequence)
        ];

        var counts = await CountAsync(database, ranges);

        counts.Select(x => (x.TenantId, x.After, x.UpTo)).ShouldBe(ranges);
        counts.Select(x => x.Count).ShouldBe([2L, 5L, 0L, 2L, 0L, 1L]);
    }

    [Fact]
    public async Task archived_events_do_not_count()
    {
        // The daemon skips archived events, so they are never work
        var database = await DatabaseAsync();
        Assert.SkipUnless(theFixture.SupportsStreamArchiving, "This event store does not archive streams.");

        // Interleaved: live, archived x2, live, archived, live
        var live1 = await StartAsync(Guid.NewGuid(), null, new SignalFired("Min-Rimmon"));
        var archivedId1 = Guid.NewGuid();
        await StartAsync(archivedId1, null, new SignalFired("Calenhad"), new SignalWatched("Angbor"));
        await StartAsync(Guid.NewGuid(), null, new SignalFired("Halifirien"));
        var archivedId2 = Guid.NewGuid();
        await StartAsync(archivedId2, null, new SignalFired("Amon Din"));
        var live3 = await StartAsync(Guid.NewGuid(), null, new SignalFired("Eilenach"));

        await ArchiveAsync(archivedId1);
        await ArchiveAsync(archivedId2);

        var head = live3[^1].Sequence;

        // Six events lie in (0, head], three of them archived
        (await CountOneAsync(database, null, 0, head)).ShouldBe(3);
        (await CountOneAsync(database, null, live1[0].Sequence, head)).ShouldBe(2);
    }

    [Fact]
    public async Task a_range_whose_only_events_are_archived_counts_zero()
    {
        var database = await DatabaseAsync();
        Assert.SkipUnless(theFixture.SupportsStreamArchiving, "This event store does not archive streams.");

        var live = await StartAsync(Guid.NewGuid(), null, new SignalFired("Nardol"));
        var archivedId = Guid.NewGuid();
        var archived = await StartAsync(archivedId, null, new SignalFired("Erelas"), new SignalWatched("Duinhir"));

        await ArchiveAsync(archivedId);

        (await CountOneAsync(database, null, live[0].Sequence, archived[^1].Sequence)).ShouldBe(0);
        (await CountOneAsync(database, null, live[0].Sequence, archived[^1].Sequence + 1000)).ShouldBe(0);
    }

    [Fact]
    public async Task a_tenant_range_counts_only_that_tenants_events()
    {
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy,
            "This event store does not support conjoined event tenancy.");
        await theFixture.ConfigureAsync(_conjoinedConfiguration);
        await theFixture.CleanEventDataAsync();
        var database = await DatabaseAsync();

        // Interleaved: acme x2, globex, acme, globex x2
        var acme1 = await StartAsync(Guid.NewGuid(), TenantA, new SignalFired("Amon Din"), new SignalWatched("Hirgon"));
        await StartAsync(Guid.NewGuid(), TenantB, new SignalFired("Eilenach"));
        var acme2 = await StartAsync(Guid.NewGuid(), TenantA, new SignalFired("Nardol"));
        var globex2 = await StartAsync(Guid.NewGuid(), TenantB, new SignalFired("Erelas"), new SignalWatched("Forlong"));

        var head = globex2[^1].Sequence;

        var counts = await CountAsync(database,
            (TenantA, 0, head),
            (TenantB, 0, head),
            (TenantC, 0, head),
            (null, 0, head),
            (TenantA, acme1[^1].Sequence, head),
            (TenantB, acme1[0].Sequence, acme2[0].Sequence),
            (TenantA, acme2[0].Sequence, head + 1000));

        counts.Select(x => x.TenantId).ShouldBe([TenantA, TenantB, TenantC, null, TenantA, TenantB, TenantA]);
        counts.Select(x => x.Count).ShouldBe([
            3L, // acme's own events
            3L, // globex's own events
            0L, // a tenant with no events
            6L, // no tenant: every tenant's events count
            1L, // past acme's first stream, only acme's third event; globex's in between do not count
            // globex's first event lies between acme's. jasperfx#1468: unless every tenant draws its own sequence,
            // where acme's positions say nothing about globex's, and the range is globex's own events 2 and 3
            EventStore.DistributesAgentsPerTenant ? 2L : 1L,
            0L  // acme is caught up, though globex has events past acme's last
        ]);
    }
}
