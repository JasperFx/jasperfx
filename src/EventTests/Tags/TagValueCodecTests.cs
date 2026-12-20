using System.Globalization;
using System.Text.Json;
using JasperFx;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Shouldly;

namespace EventTests.Tags;

public readonly record struct BookingDay(DateOnly Value);

public record DayBooked(int Room);

/// <summary>
/// jasperfx#1453: DateOnly as a DCB tag value. One invariant codec for tag text, and one list of supported tag value
/// types, so the stores' keys never depend on the culture or the calendar.
/// </summary>
public class TagValueCodecTests
{
    private static readonly DateOnly TheDay = new(2026, 12, 17);

    // de-DE writes dates and negative numbers differently; ar-SA and th-TH use another calendar, under which a plain
    // ToString("yyyy-MM-dd") gives 1448-07-08 and 2569-12-17; fa-IR writes a non-ASCII minus sign
    public static TheoryData<string> Cultures() => new() { "de-DE", "ar-SA", "th-TH", "fa-IR", "sv-SE" };

    private static T under<T>(string cultureName, Func<T> action)
    {
        var (culture, uiCulture) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(cultureName);
        try
        {
            return action();
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    [Fact]
    public void the_supported_value_types()
    {
        TagValueCodec.SupportedValueTypes.ShouldBe([
            typeof(string), typeof(Guid), typeof(int), typeof(long), typeof(short), typeof(DateOnly)
        ]);
    }

    [Theory]
    [InlineData(typeof(DateTime))]
    [InlineData(typeof(DateTimeOffset))]
    [InlineData(typeof(TimeOnly))]
    [InlineData(typeof(decimal))]
    [InlineData(typeof(BookingDay))]
    public void other_types_are_not_supported(Type type)
    {
        TagValueCodec.IsSupportedValueType(type).ShouldBeFalse();
    }

    [Fact]
    public void a_nullable_supported_type_is_supported()
    {
        TagValueCodec.IsSupportedValueType(typeof(DateOnly?)).ShouldBeTrue();
    }

    [Fact]
    public void a_date_is_yyyy_mm_dd()
    {
        TagValueCodec.Format(TheDay).ShouldBe("2026-12-17");
        TagValueStringifier.Stringify(TheDay).ShouldBe("2026-12-17");
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void a_date_does_not_change_with_the_culture_or_its_calendar(string culture)
    {
        under(culture, () => TagValueCodec.Format(TheDay)).ShouldBe("2026-12-17");
        under(culture, () => TagValueStringifier.Stringify(TheDay)).ShouldBe("2026-12-17");
        under(culture, () => TagValueCodec.Parse("2026-12-17", typeof(DateOnly))).ShouldBe(TheDay);
    }

    [Theory]
    [MemberData(nameof(Cultures))]
    public void a_negative_number_does_not_change_with_the_culture(string culture)
    {
        under(culture, () => TagValueCodec.Format(-42)).ShouldBe("-42");
        under(culture, () => TagValueCodec.Format(-42L)).ShouldBe("-42");
        under(culture, () => TagValueCodec.Format((short)-42)).ShouldBe("-42");
        under(culture, () => TagValueCodec.Parse("-42", typeof(int))).ShouldBe(-42);
    }

    [Fact]
    public void written_under_one_culture_and_read_under_another()
    {
        // The DCB conflict check's shape: one node formats the key, another reads or formats the same value
        var written = under("de-DE", () => TagValueCodec.Format(TheDay));
        var read = under("ar-SA", () => TagValueCodec.Parse(written, typeof(DateOnly)));

        read.ShouldBe(TheDay);
        under("ar-SA", () => TagValueCodec.Format(read)).ShouldBe(written);
    }

    public static TheoryData<object> RoundTrips() => new()
    {
        "Student-1",
        Guid.Parse("0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9"),
        -42,
        long.MinValue,
        short.MaxValue,
        new DateOnly(1, 1, 1),
        new DateOnly(9999, 12, 31),
        new DateOnly(2024, 2, 29)
    };

    [Theory]
    [MemberData(nameof(RoundTrips))]
    public void every_supported_value_round_trips(object value)
    {
        TagValueCodec.Parse(TagValueCodec.Format(value), value.GetType()).ShouldBe(value);
        TagValueCodec.TryParse(TagValueCodec.Format(value), value.GetType(), out var parsed).ShouldBeTrue();
        parsed.ShouldBe(value);
    }

    [Theory]
    [InlineData("12/17/2026")]
    [InlineData("2026-12-17T00:00:00")]
    [InlineData("17.12.2026")]
    [InlineData("2026-13-01")]
    public void only_the_canonical_date_text_parses(string text)
    {
        TagValueCodec.TryParse(text, typeof(DateOnly), out _).ShouldBeFalse();
        Should.Throw<FormatException>(() => TagValueCodec.Parse(text, typeof(DateOnly)));
    }

    [Fact]
    public void parsing_an_unsupported_type_is_refused()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => TagValueCodec.Parse("1.5", typeof(decimal)));
        TagValueCodec.TryParse("1.5", typeof(decimal), out _).ShouldBeFalse();
    }

    [Fact]
    public void iso_dates_sort_chronologically_as_text()
    {
        var days = new[] { new DateOnly(2027, 1, 2), new DateOnly(2026, 12, 17), new DateOnly(999, 5, 1) };

        days.Select(x => TagValueCodec.Format(x)).OrderBy(x => x, StringComparer.Ordinal)
            .ShouldBe(days.OrderBy(x => x).Select(x => TagValueCodec.Format(x)));
    }

    [Fact]
    public void a_date_wrapper_is_a_tag_and_since_3_32_an_identity()
    {
        TagValueCodec.TryResolveWrapper(typeof(BookingDay), out var info).ShouldBeTrue();
        info.SimpleType.ShouldBe(typeof(DateOnly));

        // jasperfx#1453 phase 2: DateOnly is an identity type too, so the wrapper is one as well
        StrongTypedIdResolver.TryResolve(typeof(BookingDay), out _, StrongTypedIdStyle.AnyType).ShouldBeTrue();
        StrongTypedIdResolver.IsSupportedIdType(typeof(BookingDay)).ShouldBeTrue();
    }

    [Fact]
    public void a_date_tag_reads_back_from_a_record_under_any_culture()
    {
        ITagTypeRegistration[] registered = [TagTypeRegistration.FromUnwrapper<BookingDay, DateOnly>(x => x.Value, "booking_day")];

        var record = new EventRecord(Guid.NewGuid(), 1, 1, Guid.NewGuid().ToString(), "day_booked",
            JsonSerializer.SerializeToElement(new DayBooked(101)), null, DateTimeOffset.UtcNow, null,
            new Dictionary<string, string> { ["booking_day"] = "2026-12-17" });

        var @event = under("th-TH",
            () => new Event<DayBooked>(new DayBooked(101)).WithRecordMetadata(record, StreamIdentity.AsGuid, registered));

        @event.Tags.ShouldBe([new EventTag(typeof(BookingDay), new BookingDay(TheDay))]);
    }

    [Fact]
    public void a_date_tag_keys_a_string_stream_by_its_canonical_text()
    {
        var registration = TagTypeRegistration.FromUnwrapper<BookingDay, DateOnly>(x => x.Value, "booking_day");

        under("ar-SA", () => TagValueStringifier.Stringify(registration.ExtractValue(new BookingDay(TheDay))))
            .ShouldBe("2026-12-17");
    }

    [Fact]
    public void a_conflict_on_a_date_tag_describes_it_under_any_calendar()
    {
        // A record's ToString() formats the DateOnly with the current culture, which throws under ar-SA for a date
        // outside the Umm al-Qura calendar's range
        var tag = new EventTag(typeof(BookingDay), new BookingDay(new DateOnly(6442, 3, 1)));

        under("ar-SA", () => DcbConcurrencyException.DescribeTag(tag)).ShouldBe("BookingDay=6442-03-01");
    }
}
