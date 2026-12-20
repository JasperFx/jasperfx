using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

public readonly record struct StayDay(DateOnly Value);

public record StayBooked(string Guest, [property: DcbTag] StayDay Day);

public record StayCancelled(string Guest, [property: DcbTag] StayDay Day);

[BoundaryAggregate]
public class StayDayLoad
{
    public int Bookings { get; set; }

    public void Apply(StayBooked e) => Bookings++;

    public void Apply(StayCancelled e) => Bookings--;
}

/// <summary>
/// jasperfx#1458: one document per day, keyed by the raw <see cref="DateOnly" /> that <see cref="StayDay" /> wraps,
/// folded by the store's own <c>SingleTagProjection&lt;StayDayTally, StayDay, DateOnly&gt;</c>.
/// </summary>
public class StayDayTally
{
    public DateOnly Id { get; set; }
    public int Bookings { get; set; }

    public static StayDayTally Create(StayBooked e) => new() { Bookings = 1 };

    public void Apply(StayBooked e) => Bookings++;

    public void Apply(StayCancelled e) => Bookings--;
}

/// <summary>
/// jasperfx#1453: a <see cref="DateOnly" /> DCB tag value, wrapped as <see cref="StayDay" />. The value is stored in
/// the store's native date type, and wherever it has to be text (the DCB concurrency check's version keys, HStore
/// values, the tag value listing) that text is <see cref="TagValueCodec.Format" />'s <c>yyyy-MM-dd</c>, whatever the
/// culture of the process that wrote or reads it.
/// </summary>
/// <remarks>
/// The cultures are the hard ones: <c>de-DE</c> writes dates and numbers differently, <c>ar-SA</c> and <c>th-TH</c>
/// use another calendar, so a plain <c>ToString("yyyy-MM-dd")</c> gives another year.
/// <para>
/// The fact that reads the tags back asserts them only where <c>SupportsReadingEventTags</c> is true, through the
/// <c>includeTags</c> overload of <c>QueryByTagsAsync</c> (jasperfx#1457). The projection fact also needs
/// <c>SupportsSingleTagProjections</c> and <see cref="DateOnly" /> document identities (jasperfx#1458).
/// </para>
/// </remarks>
[RequiresCapability("SupportsDateOnlyTags")]
public abstract class DcbDateOnlyTagCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_dcb_dateonly";

        config.AddEventType<StayBooked>();
        config.AddEventType<StayCancelled>();

        config.RegisterTagType<StayDay>("stay_day");
    };

    // jasperfx#1458: a document per day keyed by the raw DateOnly, in a schema of its own so the other facts never
    // need a store that can project it
    private static readonly Action<ComplianceStoreConfig> _projectionConfiguration = config =>
    {
        config.SchemaName = "compliance_dcb_dateonly_projection";

        config.AddEventType<StayBooked>();
        config.AddEventType<StayCancelled>();

        config.RegisterTagType<StayDay>("stay_day");
        config.AddSingleTagProjection<StayDayTally, StayDay, DateOnly>(ProjectionLifecycle.Inline);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private void SkipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsDateOnlyTags,
            "This event store does not store DateOnly tag values yet (jasperfx#1453).");

    // A day nothing else in the suite uses, so facts sharing the store never see each other's events
    private static StayDay aDay()
        => new(new DateOnly(2100, 1, 1).AddDays(Random.Shared.Next(0, 2_000_000)));

    private static async Task<T> underCulture<T>(string cultureName, Func<Task<T>> action)
    {
        var (culture, uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(cultureName);
        try
        {
            return await action();
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    private async Task<bool> bookAsync(StayDay day, string guest)
    {
        await using var session = OpenSession();
        EventsFor(session).StartStream(Guid.NewGuid(), new StayBooked(guest, day));
        await SaveChangesAsync(session);
        return true;
    }

    [Fact]
    public async Task a_date_tag_written_under_one_culture_is_found_under_another()
    {
        SkipUnlessSupported();
        var day = aDay();

        await underCulture("de-DE", () => bookAsync(day, "Alice"));

        // jasperfx#1457: only the includeTags overload promises to read the tags back, and only a store that reads
        // them back is asked to
        var readsTags = theFixture.SupportsReadingEventTags;
        var events = await underCulture("ar-SA", async () =>
        {
            await using var session = OpenSession();
            return await EventsFor(session).QueryByTagsAsync(new EventTagQuery().Or(day), readsTags, Cancellation);
        });

        var booked = events.ShouldHaveSingleItem();
        booked.Data.ShouldBe(new StayBooked("Alice", day));

        if (readsTags)
        {
            booked.Tags.ShouldNotBeNull().ShouldContain(new EventTag(typeof(StayDay), day));
        }
    }

    [Fact]
    public async Task a_date_tag_is_read_back_as_the_tag_type()
    {
        SkipUnlessSupported();
        var day = aDay();

        await bookAsync(day, "Bob");

        var aggregate = await underCulture("th-TH", async () =>
        {
            await using var session = OpenSession();
            return await EventsFor(session).AggregateByTagsAsync<StayDayLoad>(new EventTagQuery().Or(day), Cancellation);
        });

        aggregate.ShouldNotBeNull();
        aggregate.Bookings.ShouldBe(1);
    }

    [Fact]
    public async Task the_dcb_check_sees_a_conflict_written_under_another_culture()
    {
        SkipUnlessSupported();
        var day = aDay();
        await bookAsync(day, "Carol");

        var query = new EventTagQuery().Or(day);

        await using var reader = OpenSession();
        var boundary = await underCulture("ar-SA",
            () => EventsFor(reader).FetchForWritingByTags<StayDayLoad>(query, Cancellation));

        // Another process, with another culture, books the same day before the first one saves
        await underCulture("de-DE", () => bookAsync(day, "Dave"));

        boundary.AppendOne(new StayBooked("Erin", day));

        await underCulture("ar-SA", async () =>
        {
            await ShouldFailWithAsync<DcbConcurrencyException>(() => SaveChangesAsync(reader));
            return true;
        });
    }

    [Fact]
    public async Task an_unrelated_day_is_not_a_conflict()
    {
        SkipUnlessSupported();
        var day = aDay();
        var otherDay = new StayDay(day.Value.AddDays(1));
        await bookAsync(day, "Frank");

        await using var writer = OpenSession();
        var boundary = await EventsFor(writer).FetchForWritingByTags<StayDayLoad>(new EventTagQuery().Or(day), Cancellation);

        await bookAsync(otherDay, "Grace");

        boundary.AppendOne(new StayCancelled("Frank", day));
        await SaveChangesAsync(writer);
    }

    [Fact]
    public async Task a_projection_keyed_by_the_raw_day_folds_each_days_events()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsSingleTagProjections,
            "This event store has no single-tag projections (jasperfx#1420).");

        await theFixture.ConfigureAsync(_projectionConfiguration);

        var day = aDay();
        var nextDay = new StayDay(day.Value.AddDays(1));

        await underCulture("de-DE", () => bookAsync(day, "Ivan"));
        await bookAsync(day, "Judy");
        await bookAsync(nextDay, "Mallory");

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new StayCancelled("Ivan", day));
            await SaveChangesAsync(session);
        }

        var tally = await underCulture("ar-SA", async () =>
        {
            await using var query = OpenSession();
            return await LoadDocumentAsync<StayDayTally>(query, day.Value);
        });

        tally.ShouldNotBeNull().Id.ShouldBe(day.Value);
        tally.Bookings.ShouldBe(1);

        await using var reader = OpenSession();
        (await LoadDocumentAsync<StayDayTally>(reader, nextDay.Value)).ShouldNotBeNull().Bookings.ShouldBe(1);
    }

    [Fact]
    public async Task the_tag_value_listing_shows_the_canonical_text_in_date_order()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsTagValueListing,
            "This event store does not implement IEventDatabase.FetchTagValuesAsync (jasperfx#1317).");

        // Far from the random days the other facts use, and in a month of their own
        var days = new[] { new DateOnly(1999, 3, 10), new DateOnly(1999, 3, 2), new DateOnly(1999, 3, 21) }
            .Select(x => new StayDay(x)).ToArray();

        foreach (var day in days)
        {
            await underCulture("th-TH", () => bookAsync(day, "Heidi"));
        }

        var database = (await EventStore.AllDatabases()).First();
        var page = await underCulture("ar-SA", async () =>
            await database.FetchTagValuesAsync(new TagValueQuery("StayDay") { Prefix = "1999-03" }, Cancellation));

        page.Values.Select(x => x.Value).ShouldBe(["1999-03-02", "1999-03-10", "1999-03-21"]);

        var next = await database.FetchTagValuesAsync(
            new TagValueQuery("StayDay") { Prefix = "1999-03", After = "1999-03-02" }, Cancellation);
        next.Values.Select(x => x.Value).ShouldBe(["1999-03-10", "1999-03-21"]);
    }
}
