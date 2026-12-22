using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1471: the implicit tenant filter wrapping an OR predicate. Ported from Marten's
// LinqTests.Bugs.Bug_854_multiple_or_expressions_softdelete_tenancy_filters_appended_incorrectly, where the tenant
// filter was appended to `a OR b` without parentheses, so `a OR (b AND tenant)` let another tenant's rows through.
// Marten's fact stores one tenant only, which cannot see that; these store the same rows for a second tenant.
public abstract partial class DocumentConjoinedTenancyCompliance<TFixture>
{
    private static ComplianceWidget[] orPredicateWidgets() =>
    [
        new() { Id = Guid.NewGuid(), Name = "a", Color = "Red", Weight = 1 },
        new() { Id = Guid.NewGuid(), Name = "b", Color = "Orange", Weight = 2 },
        new() { Id = Guid.NewGuid(), Name = "c", Color = "Blue", Weight = 3 },
        new() { Id = Guid.NewGuid(), Name = "d", Color = "Red", Weight = 4 }
    ];

    // Marten Bug_854.query_where_with_multiple_or_expressions_against_single_tenant
    [Fact]
    public async Task the_tenant_filter_wraps_an_or_predicate()
    {
        SkipUnlessConjoinedDocumentsAreSupported();
        var mine = orPredicateWidgets();
        await PersistForAsync(TenantA, mine);
        await PersistForAsync(TenantB, orPredicateWidgets());

        // jasperfx#1495: compare as an unordered set. SQL Server sorts uniqueidentifier differently
        // from .NET Guid.CompareTo, so ordering by Id made this fact fail at random on that store.
        var expected = mine.Where(x => x.Color == "Red" || x.Color == "Orange").Select(x => x.Id)
            .ToArray();

        await using var query = QuerySession(TenantA);
        var actual = await query.Query<ComplianceWidget>()
            .Where(x => x.Color == "Red" || x.Color == "Orange")
            .Select(x => x.Id).ToListAsync(Cancellation);

        actual.ShouldBe(expected, ignoreOrder: true);
    }

    // Marten Bug_854, the same predicate through Count
    [Fact]
    public async Task the_tenant_filter_wraps_an_or_predicate_in_a_count()
    {
        SkipUnlessConjoinedDocumentsAreSupported();
        await PersistForAsync(TenantA, orPredicateWidgets());
        await PersistForAsync(TenantB, orPredicateWidgets());

        await using var query = QuerySession(TenantA);
        (await query.Query<ComplianceWidget>().CountAsync(x => x.Color == "Red" || x.Weight == 3, Cancellation))
            .ShouldBe(3);
    }
}
