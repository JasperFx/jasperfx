using System;
using System.Globalization;
using System.Threading.Tasks;
using JasperFx.Events.Tags;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>An int DCB tag, for the culture facts of jasperfx#1562.</summary>
public record CultureIntTag(int Value);

/// <summary>A long DCB tag, for the culture facts of jasperfx#1562.</summary>
public record CultureLongTag(long Value);

/// <summary>A short DCB tag, for the culture facts of jasperfx#1562.</summary>
public record CultureShortTag(short Value);

/// <summary>The event the culture facts of jasperfx#1562 tag.</summary>
public record CultureTagged(string Name);

// jasperfx#1562: negative numeric tag values under a culture whose minus sign is not ASCII (Marten's Bug_6342). Kept in
// its own file so the workstreams adding facts in parallel do not edit one member list.
public abstract partial class DcbTagQueryAndConsistencyCompliance<TFixture, TOperations, TQuerySession>
{
    private static readonly CultureIntTag theNegativeIntTag = new(-42);
    private static readonly CultureLongTag theNegativeLongTag = new(-42_000_000_000L);
    private static readonly CultureShortTag theNegativeShortTag = new(-42);

    // Its own schema, so the suite's main store does not grow three tag types every store must create
    private static readonly Action<ComplianceStoreConfig> _cultureConfiguration = config =>
    {
        config.SchemaName = "compliance_dcb_culture";

        config.AddEventType<CultureTagged>();

        config.RegisterTagType<CultureIntTag>("culture_int");
        config.RegisterTagType<CultureLongTag>("culture_long");
        config.RegisterTagType<CultureShortTag>("culture_short");
    };

    /// <summary>
    /// A culture nothing ships with, so the facts do not depend on which cultures the machine has. It writes a negative
    /// number the way <c>fa-IR</c> or <c>sv-SE</c> do under ICU: with a sign a database cannot cast, and that the
    /// invariant form never contains.
    /// </summary>
    private static CultureInfo hostileCulture()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "~";
        return culture;
    }

    private static async Task underCultureAsync(CultureInfo culture, Func<Task> action)
    {
        var (current, currentUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = culture;

        try
        {
            await action();
        }
        finally
        {
            CultureInfo.CurrentCulture = current;
            CultureInfo.CurrentUICulture = currentUi;
        }
    }

    private async Task useTheCultureStoreAsync()
    {
        // The check on the arrangement: without it, the facts could pass because the culture had no effect
        (-42).ToString(hostileCulture()).ShouldBe("~42");

        await theFixture.ConfigureAsync(_cultureConfiguration);
        await theFixture.CleanEventDataAsync();
    }

    private async Task appendNegativeTagsUnderAsync(CultureInfo culture)
    {
        await underCultureAsync(culture, async () =>
        {
            await using var session = OpenSession();
            var e = EventsFor(session).BuildEvent(new CultureTagged("e1"));
            e.WithTag(theNegativeIntTag, theNegativeLongTag, theNegativeShortTag);
            EventsFor(session).Append(Guid.NewGuid(), e);
            await SaveChangesAsync(session);
        });
    }

    private async Task everyNegativeTagFindsTheEventUnderAsync(CultureInfo culture)
    {
        await underCultureAsync(culture, async () =>
        {
            await using var session = OpenSession();
            var events = EventsFor(session);

            (await events.QueryByTagsAsync(new EventTagQuery().Or(theNegativeIntTag), Cancellation)).Count.ShouldBe(1);
            (await events.QueryByTagsAsync(new EventTagQuery().Or(theNegativeLongTag), Cancellation)).Count.ShouldBe(1);
            (await events.QueryByTagsAsync(new EventTagQuery().Or(theNegativeShortTag), Cancellation)).Count.ShouldBe(1);

            (await events.EventsExistAsync(new EventTagQuery().Or(theNegativeIntTag), Cancellation)).ShouldBeTrue();
            (await events.EventsExistAsync(new EventTagQuery().Or(theNegativeLongTag), Cancellation)).ShouldBeTrue();
            (await events.EventsExistAsync(new EventTagQuery().Or(theNegativeShortTag), Cancellation)).ShouldBeTrue();
        });
    }

    /// <summary>
    /// Marten's <c>Bug_6342_tag_values_do_not_change_with_the_culture.tags_written_under_another_culture_are_found_under_the_invariant_culture</c>:
    /// negative int, long and short tags appended under a culture whose minus sign is <c>~</c> are found under the
    /// invariant culture. A store that formats a tag value with the current culture anywhere it becomes text (a cast in
    /// SQL, an HStore value, a version key) loses it here. Runs under every tag storage and append mode axis a store
    /// enrolls the suite over.
    /// </summary>
    [Fact]
    public async Task negative_numeric_tags_written_under_another_culture_are_found_under_the_invariant_culture()
    {
        await useTheCultureStoreAsync();

        await appendNegativeTagsUnderAsync(hostileCulture());

        await everyNegativeTagFindsTheEventUnderAsync(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Marten's <c>Bug_6342_tag_values_do_not_change_with_the_culture.tags_written_under_the_invariant_culture_are_found_under_another_culture</c>:
    /// the reverse of <see cref="negative_numeric_tags_written_under_another_culture_are_found_under_the_invariant_culture" />.
    /// </summary>
    [Fact]
    public async Task negative_numeric_tags_written_under_the_invariant_culture_are_found_under_another_culture()
    {
        await useTheCultureStoreAsync();

        await appendNegativeTagsUnderAsync(CultureInfo.InvariantCulture);

        await everyNegativeTagFindsTheEventUnderAsync(hostileCulture());
    }
}
