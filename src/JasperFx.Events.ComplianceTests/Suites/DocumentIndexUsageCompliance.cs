using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Core.Reflection;
using JasperFx.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// jasperfx#1319: <see cref="IDocumentStoreDiagnostics.DescribeIndexUsageAsync" />, every index on a document
/// type's table with what it costs and earns, over a stated statistics window.
/// </summary>
/// <remarks>
/// <para>
/// The suite pins the report's shape — which indexes are listed, how they are flagged and ordered, and that every
/// number is absent or plausible — and not the numbers themselves. Usage counters are the engine's, they are
/// updated asynchronously by PostgreSQL, cleared by a SQL Server restart and not kept at all by SQLite, so a fact
/// that waited for a scan to be counted would be a timing test.
/// </para>
/// <para>
/// A declared index is found by its member name appearing in the index's name or definition, case-insensitively,
/// because each store names and renders indexes its own way. The members chosen, <c>Color</c> and <c>Weight</c>,
/// appear nowhere else in a widget table's names.
/// </para>
/// <para>
/// Gated by <see cref="DocumentStorageComplianceFixture.SupportsDocumentIndexUsage" />. A store enrolling replays
/// <see cref="DocumentComplianceConfig.Indexes" /> on its mappings.
/// </para>
/// </remarks>
[RequiresCapability("SupportsDocumentIndexUsage")]
public abstract class DocumentIndexUsageCompliance<TFixture> : DocumentStorageComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static readonly string WidgetType = typeof(ComplianceWidget).FullNameInCode();
    private static readonly string VehicleType = typeof(ComplianceVehicle).FullNameInCode();
    private static readonly string TruckType = typeof(ComplianceTruck).FullNameInCode();

    private static void ConfigureCommon(DocumentComplianceConfig config)
    {
        config.SchemaName = "compliance_doc_index_usage";
        config.AddDocumentType<ComplianceWidget>();
        config.AddIndex<ComplianceWidget>(nameof(ComplianceWidget.Color));
        config.AddIndex<ComplianceWidget>(nameof(ComplianceWidget.Weight), isUnique: true);
    }

    private static readonly Action<DocumentComplianceConfig> _widgetsOnly = ConfigureCommon;

    // A separate delegate rather than a conditional inside one: ConfigureAsync keys on delegate identity, and a
    // store without hierarchies may fail to build with the declaration
    private static readonly Action<DocumentComplianceConfig> _withVehicles = config =>
    {
        ConfigureCommon(config);
        config.AddDocumentType<ComplianceVehicle>();
        config.AddSubClass<ComplianceVehicle, ComplianceTruck>();
    };

    protected override Action<DocumentComplianceConfig> Configuration
        => theFixture.SupportsDocumentHierarchies ? _withVehicles : _widgetsOnly;

    public override async ValueTask InitializeAsync()
    {
        await theFixture.InitializeAsync().ConfigureAwait(false);

        if (!theFixture.SupportsDocumentDiagnostics || !theFixture.SupportsDocumentIndexUsage)
        {
            return;
        }

        await theFixture.ConfigureAsync(Configuration).ConfigureAwait(false);
        await theFixture.CleanDocumentDataAsync().ConfigureAwait(false);
    }

    private IDocumentStoreDiagnostics Diagnostics
    {
        get
        {
            Assert.SkipUnless(theFixture.SupportsDocumentDiagnostics && theFixture.SupportsDocumentIndexUsage,
                "This store does not implement IDocumentStoreDiagnostics.DescribeIndexUsageAsync (jasperfx#1319).");
            return theFixture.DocumentDiagnostics;
        }
    }

    private async Task PersistWidgetsAsync(int count)
        => await PersistAsync(Enumerable.Range(1, count)
            .Select(i => new ComplianceWidget { Id = Guid.NewGuid(), Name = $"w{i}", Color = "red", Weight = i })
            .ToArray());

    /// <summary>The report for widgets, after a write, so every store has created the table.</summary>
    private async Task<DocumentIndexUsage> WidgetReportAsync()
    {
        var diagnostics = Diagnostics;
        await PersistWidgetsAsync(2);

        var report = await diagnostics.DescribeIndexUsageAsync(WidgetType, Cancellation);
        return report.ShouldNotBeNull("A store that implements index usage reports on a type it stores.");
    }

    private static IndexUsage DeclaredOn(DocumentIndexUsage report, string member)
        => report.Indexes
            .Where(x => !x.IsPrimaryKey)
            .Where(x => x.Name.Contains(member, StringComparison.OrdinalIgnoreCase)
                        || x.Definition.Contains(member, StringComparison.OrdinalIgnoreCase))
            .ShouldHaveSingleItem($"one index declared on {member}");

    [Fact]
    public async Task an_unknown_type_is_null()
    {
        (await Diagnostics.DescribeIndexUsageAsync("No.Such.Document", Cancellation)).ShouldBeNull();
    }

    [Fact]
    public async Task the_report_names_the_type_as_asked_and_the_engine()
    {
        var report = await WidgetReportAsync();

        report.DocumentTypeName.ShouldBe(WidgetType);
        report.Engine.ShouldNotBeNullOrWhiteSpace();
        report.Indexes.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task the_primary_key_is_reported_once_and_is_unique()
    {
        var report = await WidgetReportAsync();

        var primaryKey = report.Indexes.Where(x => x.IsPrimaryKey).ShouldHaveSingleItem();
        primaryKey.IsUnique.ShouldBeTrue();
        primaryKey.Name.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task a_declared_index_is_reported()
    {
        var report = await WidgetReportAsync();

        var color = DeclaredOn(report, nameof(ComplianceWidget.Color));
        color.IsUnique.ShouldBeFalse();
        color.IsPrimaryKey.ShouldBeFalse();
        color.Definition.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task a_declared_unique_index_is_reported_unique()
    {
        var report = await WidgetReportAsync();

        var weight = DeclaredOn(report, nameof(ComplianceWidget.Weight));
        weight.IsUnique.ShouldBeTrue();
        weight.IsPrimaryKey.ShouldBeFalse();
    }

    [Fact]
    public async Task indexes_are_listed_once_each_in_name_order()
    {
        var report = await WidgetReportAsync();

        var names = report.Indexes.Select(x => x.Name).ToList();
        names.Distinct().Count().ShouldBe(names.Count);
        names.ShouldBe(names.OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public async Task every_number_is_absent_or_plausible()
    {
        var report = await WidgetReportAsync();

        // A database clock may run a little ahead of the test's
        var latest = DateTimeOffset.UtcNow.AddHours(1);

        if (report.WindowStart is { } windowStart) windowStart.ShouldBeLessThan(latest);

        foreach (var index in report.Indexes)
        {
            if (index.SizeBytes is { } size) size.ShouldBeGreaterThanOrEqualTo(0, index.Name);
            if (index.Scans is { } scans) scans.ShouldBeGreaterThanOrEqualTo(0, index.Name);
            if (index.WritesSinceWindowStart is { } writes) writes.ShouldBeGreaterThanOrEqualTo(0, index.Name);
            if (index.LastUsed is { } lastUsed) lastUsed.ShouldBeLessThan(latest, index.Name);
        }
    }

    [Fact]
    public async Task reading_index_usage_writes_nothing()
    {
        var diagnostics = Diagnostics;
        await PersistWidgetsAsync(3);

        await diagnostics.DescribeIndexUsageAsync(WidgetType, Cancellation);
        await diagnostics.DescribeIndexUsageAsync(WidgetType, Cancellation);

        (await diagnostics.QueryDocumentsAsync(WidgetType, new DocumentQueryOptions(1, 10), Cancellation))
            .TotalCount.ShouldBe(3);
    }

    [Fact]
    public async Task a_type_with_no_rows_is_still_reported()
    {
        // Whether the table exists yet is the store's business: either its indexes are listed, or the note says why
        // there are none. Never null, which would read as "cannot report"
        var report = await Diagnostics.DescribeIndexUsageAsync(WidgetType, Cancellation);

        report.ShouldNotBeNull();
        if (report.Indexes.Count == 0) report.Note.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task a_sub_class_reports_its_roots_table()
    {
        var diagnostics = Diagnostics;
        Assert.SkipUnless(theFixture.SupportsDocumentHierarchies, "This store does not map document hierarchies.");

        await PersistAsync(new ComplianceTruck { Id = Guid.NewGuid(), Make = "Volvo", Axles = 3 });

        var root = (await diagnostics.DescribeIndexUsageAsync(VehicleType, Cancellation)).ShouldNotBeNull();
        var truck = (await diagnostics.DescribeIndexUsageAsync(TruckType, Cancellation)).ShouldNotBeNull();

        truck.DocumentTypeName.ShouldBe(TruckType);
        truck.Indexes.Select(x => x.Name).ShouldBe(root.Indexes.Select(x => x.Name).ToList());
    }
}
