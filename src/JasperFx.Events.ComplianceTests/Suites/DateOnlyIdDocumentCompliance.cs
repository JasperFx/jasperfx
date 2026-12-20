using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>A one-per-day read model keyed by the day itself (jasperfx#1453).</summary>
public class ComplianceDailyTotal
{
    public DateOnly Id { get; set; }
    public decimal Amount { get; set; }
    public int Orders { get; set; }
}

/// <summary>A strong-typed identifier around a day.</summary>
public readonly record struct ComplianceLedgerDay(DateOnly Value);

/// <summary>A one-per-day document keyed by a strong-typed day.</summary>
public class ComplianceDayLedger
{
    public ComplianceLedgerDay Id { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>
/// jasperfx#1453 phase 2: <see cref="DateOnly" /> document identities, raw and wrapped by a strong-typed identifier.
/// A DateOnly id is always assigned -- no store generates one -- and its text, wherever an id has to be text, is
/// <see cref="DocumentIdentity.FormatId" />'s <c>yyyy-MM-dd</c>, whatever the culture.
/// </summary>
/// <remarks>
/// The cultures are the hard ones: <c>de-DE</c> writes dates differently, and <c>ar-SA</c> and <c>th-TH</c> use another
/// calendar, so a plain <c>ToString("yyyy-MM-dd")</c> gives another year.
/// </remarks>
[RequiresCapability("SupportsDateOnlyIds")]
public abstract class DateOnlyIdDocumentCompliance<TFixture> : DocumentStorageComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static readonly Action<DocumentComplianceConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_dateonly_ids";
        config.AddDocumentType<ComplianceDailyTotal>();
        config.RegisterValueType<ComplianceLedgerDay>();
        config.AddDocumentType<ComplianceDayLedger>();
    };

    protected override Action<DocumentComplianceConfig> Configuration => _configuration;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync().ConfigureAwait(false);
        await theFixture.CleanDocumentDataAsync().ConfigureAwait(false);
    }

    private void SkipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsDateOnlyIds,
            "This store does not store DateOnly document identities yet (jasperfx#1453).");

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

    private async Task<T?> loadAsync<T>(object id) where T : notnull
    {
        await using var query = QuerySession();
        return await query.LoadAsync<T>(id, Cancellation);
    }

    [Fact]
    public async Task a_document_keyed_by_a_day_round_trips()
    {
        SkipUnlessSupported();
        var day = new DateOnly(2026, 12, 17);

        await PersistAsync(new ComplianceDailyTotal { Id = day, Amount = 120.5m, Orders = 3 });

        var loaded = (await loadAsync<ComplianceDailyTotal>(day)).ShouldNotBeNull();
        loaded.Id.ShouldBe(day);
        loaded.Amount.ShouldBe(120.5m);
        loaded.Orders.ShouldBe(3);
    }

    [Fact]
    public async Task storing_the_same_day_again_updates_the_one_document()
    {
        SkipUnlessSupported();
        var day = new DateOnly(2026, 12, 18);

        await PersistAsync(new ComplianceDailyTotal { Id = day, Amount = 10m, Orders = 1 });
        await PersistAsync(new ComplianceDailyTotal { Id = day, Amount = 25m, Orders = 2 });

        (await loadAsync<ComplianceDailyTotal>(day)).ShouldNotBeNull().Orders.ShouldBe(2);

        await using var query = QuerySession();
        (await query.Query<ComplianceDailyTotal>().Where(x => x.Id == day).ToListAsync(Cancellation)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task written_under_one_culture_and_read_under_another()
    {
        SkipUnlessSupported();
        var day = new DateOnly(2026, 3, 1);

        await underCulture("de-DE", async () =>
        {
            await PersistAsync(new ComplianceDailyTotal { Id = day, Orders = 7 });
            return true;
        });

        var loaded = await underCulture("ar-SA", () => loadAsync<ComplianceDailyTotal>(day));
        loaded.ShouldNotBeNull().Orders.ShouldBe(7);

        (await underCulture("th-TH", () => loadAsync<ComplianceDailyTotal>(day))).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_week_of_days_is_queried_by_range_in_date_order()
    {
        SkipUnlessSupported();
        var monday = new DateOnly(2025, 6, 2);

        // Out of order on purpose, with a day either side of the week
        await PersistAsync(
            new ComplianceDailyTotal { Id = monday.AddDays(3), Orders = 4 },
            new ComplianceDailyTotal { Id = monday.AddDays(-1), Orders = 0 },
            new ComplianceDailyTotal { Id = monday, Orders = 1 },
            new ComplianceDailyTotal { Id = monday.AddDays(7), Orders = 8 },
            new ComplianceDailyTotal { Id = monday.AddDays(6), Orders = 7 });

        var nextMonday = monday.AddDays(7);

        await using var query = QuerySession();
        var week = await query.Query<ComplianceDailyTotal>()
            .Where(x => x.Id >= monday && x.Id < nextMonday)
            .OrderBy(x => x.Id)
            .ToListAsync(Cancellation);

        week.Select(x => x.Orders).ShouldBe([1, 4, 7]);
    }

    [Fact]
    public async Task a_document_keyed_by_a_day_is_deleted()
    {
        SkipUnlessSupported();
        var day = new DateOnly(2026, 12, 19);
        var total = new ComplianceDailyTotal { Id = day, Orders = 1 };
        await PersistAsync(total);

        await using (var session = LightweightSession())
        {
            session.Delete(total);
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadAsync<ComplianceDailyTotal>(day)).ShouldBeNull();
    }

    [Fact]
    public async Task a_document_keyed_by_a_strong_typed_day_round_trips()
    {
        SkipUnlessSupported();
        var day = new ComplianceLedgerDay(new DateOnly(2026, 12, 20));

        await underCulture("th-TH", async () =>
        {
            await PersistAsync(new ComplianceDayLedger { Id = day, Note = "closed" });
            return true;
        });

        var loaded = await underCulture("ar-SA", () => loadAsync<ComplianceDayLedger>(day));
        loaded.ShouldNotBeNull().Id.ShouldBe(day);
        loaded.Note.ShouldBe("closed");
    }

    [Fact]
    public async Task the_diagnostics_key_a_day_by_its_canonical_text()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsDocumentDiagnostics,
            "This store does not implement IDocumentStoreDiagnostics.");

        var day = new DateOnly(2026, 11, 5);
        await PersistAsync(new ComplianceDailyTotal { Id = day, Orders = 2 });

        var stored = await underCulture("ar-SA", () => theFixture.DocumentDiagnostics.LoadDocumentAsync(
            typeof(ComplianceDailyTotal).FullNameInCode(), "2026-11-05", null, Cancellation));

        stored.ShouldNotBeNull().Id.ShouldBe(DocumentIdentity.FormatId(day));
        stored.Id.ShouldBe("2026-11-05");
    }
}
