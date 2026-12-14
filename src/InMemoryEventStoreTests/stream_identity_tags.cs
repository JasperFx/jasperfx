using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.InMemory;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Shouldly;

namespace InMemoryEventStoreTests;

public record TabId(Guid Value);

public record DinerId(Guid Value);

public record TableNumber(int Value);

public record TabCode(string Value);

public record TabOpened(TabId Tab, TableNumber Table, decimal Limit);

public record TabCharged(TabId Tab, decimal Amount);

public record TabSettled(TabId Tab);

public record DinerSeated(DinerId Diner, TabId Tab);

/// <summary>The decision model a DCB handler folds over one tab's tag.</summary>
[BoundaryAggregate]
public class TabSpending
{
    public decimal Charged { get; set; }
    public decimal Limit { get; set; }

    public void Apply(TabOpened e) => Limit = e.Limit;

    public void Apply(TabCharged e) => Charged += e.Amount;
}

/// <summary>
/// A plain single-stream snapshot, keyed by the tab's stream: with the tag declared a stream identity, every event a
/// boundary appends for the tab is in that stream, which is the point of jasperfx#1419.
/// </summary>
public class Tab
{
    public Guid Id { get; set; }
    public decimal Total { get; set; }
    public bool Settled { get; set; }

    public static Tab Create(TabOpened e) => new();

    public void Apply(TabCharged e) => Total += e.Amount;

    public void Apply(TabSettled e) => Settled = true;
}

/// <summary>
/// jasperfx#1419 against a real append: a tag type declared a stream identity puts the events a DCB boundary appends
/// into the stream its value keys, so a document over them can be a single-stream projection, while the tag still
/// drives the boundary's consistency check.
/// </summary>
public class stream_identity_tags
{
    private readonly InMemoryDocumentStore theStore = new();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private void configure(bool asStreamIdentity = true)
    {
        var tab = theStore.Events.RegisterTagType<TabId, Guid>(x => x.Value, "tab");
        if (asStreamIdentity) tab.AsStreamIdentity();

        theStore.Events.RegisterTagType<TableNumber, int>(x => x.Value, "table");
        theStore.Events.RegisterTagType<DinerId, Guid>(x => x.Value, "diner");

        theStore.Events.AddEventType(typeof(TabOpened));
        theStore.Events.AddEventType(typeof(TabCharged));
        theStore.Events.AddEventType(typeof(TabSettled));
        theStore.Events.AddEventType(typeof(DinerSeated));
    }

    private async Task decideAsync(Guid tab, params object[] events)
    {
        await using var session = theStore.LightweightSession();
        var boundary = await session.Events.FetchForWritingByTags<TabSpending>(EventTagQuery.For(new TabId(tab)),
            Cancellation);

        boundary.AppendMany(events);
        await session.SaveChangesAsync(Cancellation);
    }

    [Fact]
    public async Task a_boundary_appends_the_tabs_events_to_the_tabs_stream()
    {
        configure();
        var tab = Guid.NewGuid();

        await decideAsync(tab, new TabOpened(new TabId(tab), new TableNumber(4), 100m));
        await decideAsync(tab, new TabCharged(new TabId(tab), 30m), new TabCharged(new TabId(tab), 12m));

        await using var query = theStore.LightweightSession();
        var events = await query.Events.FetchStreamAsync(tab, token: Cancellation);

        events.Select(x => x.Data.GetType()).ShouldBe([typeof(TabOpened), typeof(TabCharged), typeof(TabCharged)]);
        events.Select(x => x.Version).ShouldBe([1L, 2L, 3L]);

        // The tag is still written, so the boundary and tag queries find them
        (await query.Events.QueryByTagsAsync(EventTagQuery.For(new TabId(tab)), Cancellation)).Count.ShouldBe(3);
    }

    /// <summary>
    /// The same configuration without <c>AsStreamIdentity()</c>: each event gets a stream of its own, which is the
    /// behaviour every store had before, and what the flag exists to change.
    /// </summary>
    [Fact]
    public async Task without_the_declaration_each_event_gets_a_stream_of_its_own()
    {
        configure(asStreamIdentity: false);
        var tab = Guid.NewGuid();

        await decideAsync(tab, new TabOpened(new TabId(tab), new TableNumber(4), 100m), new TabCharged(new TabId(tab), 30m));

        await using var query = theStore.LightweightSession();
        (await query.Events.FetchStreamStateAsync(tab, Cancellation)).ShouldBeNull();

        var tagged = await query.Events.QueryByTagsAsync(EventTagQuery.For(new TabId(tab)), Cancellation);
        tagged.Select(x => x.StreamId).Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task the_document_over_the_tag_can_be_a_plain_single_stream_snapshot()
    {
        configure();
        theStore.Projections.Snapshot<Tab>(SnapshotLifecycle.Inline);
        var tab = Guid.NewGuid();

        await decideAsync(tab, new TabOpened(new TabId(tab), new TableNumber(4), 100m));
        await decideAsync(tab, new TabCharged(new TabId(tab), 30m), new TabSettled(new TabId(tab)));

        await using var query = theStore.QuerySession();
        var document = (await query.LoadAsync<Tab>(tab, Cancellation)).ShouldNotBeNull();
        document.Total.ShouldBe(30m);
        document.Settled.ShouldBeTrue();
    }

    [Fact]
    public async Task a_plain_tag_beside_it_does_not_change_where_the_event_goes()
    {
        configure();
        var tab = Guid.NewGuid();

        // Carries an int table tag and a non-stream-identity diner tag as well
        await using (var session = theStore.LightweightSession())
        {
            var boundary = await session.Events.FetchForWritingByTags<TabSpending>(EventTagQuery.For(new TabId(tab)),
                Cancellation);

            boundary.AppendOne(session.Events.BuildEvent(new TabOpened(new TabId(tab), new TableNumber(4), 100m))
                .WithTag(new TableNumber(4), new DinerId(Guid.NewGuid()), new TabId(tab)));

            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = theStore.LightweightSession();
        (await query.Events.FetchStreamAsync(tab, token: Cancellation)).ShouldHaveSingleItem();
    }

    // ---- concurrency ----

    /// <summary>
    /// What protects a decision over the tag is the boundary's DCB check, exactly as for any boundary: the second of
    /// two decisions made over the same reads is refused, and the stream holds only the first.
    /// </summary>
    [Fact]
    public async Task two_decisions_over_one_tab_conflict_on_the_dcb_check()
    {
        configure();
        var tab = Guid.NewGuid();
        await decideAsync(tab, new TabOpened(new TabId(tab), new TableNumber(4), 100m));

        await using var first = theStore.LightweightSession();
        await using var second = theStore.LightweightSession();

        var a = await first.Events.FetchForWritingByTags<TabSpending>(EventTagQuery.For(new TabId(tab)), Cancellation);
        var b = await second.Events.FetchForWritingByTags<TabSpending>(EventTagQuery.For(new TabId(tab)), Cancellation);

        a.Aggregate!.Limit.ShouldBe(100m);
        b.Aggregate!.Limit.ShouldBe(100m);

        a.AppendOne(new TabCharged(new TabId(tab), 80m));
        b.AppendOne(new TabCharged(new TabId(tab), 70m));

        await first.SaveChangesAsync(Cancellation);
        await Should.ThrowAsync<DcbConcurrencyException>(() => second.SaveChangesAsync(Cancellation));

        await using var query = theStore.LightweightSession();
        var events = await query.Events.FetchStreamAsync(tab, token: Cancellation);
        events.Count.ShouldBe(2);
        ((TabCharged)events[1].Data).Amount.ShouldBe(80m);
    }

    /// <summary>
    /// The boundary's append names no expected version, so a writer holding the same stream through
    /// <c>FetchForWriting</c> keeps its own optimistic check: its save fails against what the boundary appended.
    /// </summary>
    [Fact]
    public async Task a_writer_holding_the_stream_still_has_its_version_checked()
    {
        configure();
        theStore.Projections.Snapshot<Tab>(SnapshotLifecycle.Inline);
        var tab = Guid.NewGuid();
        await decideAsync(tab, new TabOpened(new TabId(tab), new TableNumber(4), 100m));

        await using var holder = theStore.LightweightSession();
        var stream = await holder.Events.FetchForWriting<Tab>(tab, Cancellation);
        stream.CurrentVersion.ShouldBe(1);

        await decideAsync(tab, new TabCharged(new TabId(tab), 30m));

        stream.AppendOne(new TabSettled(new TabId(tab)));
        await Should.ThrowAsync<ConcurrencyException>(() => holder.SaveChangesAsync(Cancellation));
    }

    // ---- what is refused ----

    [Fact]
    public async Task an_event_naming_two_stream_identities_and_no_primary_is_refused_and_nothing_is_written()
    {
        configure();
        theStore.Events.FindTagType(typeof(DinerId))!.AsStreamIdentity();

        var tab = Guid.NewGuid();

        await using (var session = theStore.LightweightSession())
        {
            var boundary = await session.Events.FetchForWritingByTags<TabSpending>(EventTagQuery.For(new TabId(tab)),
                Cancellation);

            Should.Throw<AmbiguousTagStreamException>(() =>
                boundary.AppendOne(new DinerSeated(new DinerId(Guid.NewGuid()), new TabId(tab))));

            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = theStore.LightweightSession();
        (await query.Events.QueryByTagsAsync(EventTagQuery.For(new TabId(tab)), Cancellation)).ShouldBeEmpty();
    }

    [Fact]
    public async Task the_primary_one_names_the_stream()
    {
        configure();
        theStore.Events.FindTagType(typeof(DinerId))!.AsStreamIdentity();
        theStore.Events.FindTagType(typeof(TabId))!.AsStreamIdentity(primary: true);

        var tab = Guid.NewGuid();
        var diner = Guid.NewGuid();

        await decideAsync(tab, new DinerSeated(new DinerId(diner), new TabId(tab)));

        await using var query = theStore.LightweightSession();
        (await query.Events.FetchStreamAsync(tab, token: Cancellation)).ShouldHaveSingleItem();
        (await query.Events.FetchStreamStateAsync(diner, Cancellation)).ShouldBeNull();
    }

    [Fact]
    public void an_int_tag_cannot_be_declared_one()
    {
        configure();

        Should.Throw<InvalidOperationException>(() => theStore.Events.FindTagType(typeof(TableNumber))!.AsStreamIdentity())
            .Message.ShouldContain("SingleTagProjection");
    }

    [Fact]
    public async Task a_string_stream_identity_on_a_guid_store_is_refused_at_startup()
    {
        configure();
        theStore.Events.RegisterTagType<TabCode, string>(x => x.Value, "code").AsStreamIdentity();

        await using var session = theStore.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), new TabSettled(new TabId(Guid.NewGuid())));

        var ex = await Should.ThrowAsync<InvalidProjectionException>(() => session.SaveChangesAsync(Cancellation));
        ex.Message.ShouldContain(nameof(TabCode));
    }

    [Fact]
    public async Task a_string_stream_identity_keys_a_string_stream()
    {
        theStore.Events.StreamIdentity = StreamIdentity.AsString;
        theStore.Events.RegisterTagType<TabCode, string>(x => x.Value, "code").AsStreamIdentity();
        theStore.Events.AddEventType(typeof(TabSettled));

        await using (var session = theStore.LightweightSession())
        {
            var boundary = await session.Events.FetchForWritingByTags<TabSpending>(EventTagQuery.For(new TabCode("T-12")),
                Cancellation);

            boundary.AppendOne(session.Events.BuildEvent(new TabSettled(new TabId(Guid.NewGuid()))).WithTag(new TabCode("T-12")));
            await session.SaveChangesAsync(Cancellation);
        }

        await using var query = theStore.LightweightSession();
        (await query.Events.FetchStreamAsync("T-12", token: Cancellation)).ShouldHaveSingleItem();
    }
}
