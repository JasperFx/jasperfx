using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1471: the implicit soft-delete filter wrapping an OR predicate. Ported from Marten's
// LinqTests.Bugs.Bug_854_multiple_or_expressions_softdelete_tenancy_filters_appended_incorrectly
// .query_where_with_multiple_or_expresions_against_soft_Deletes. Marten's fact deletes nothing, so it cannot see a
// filter appended as `a OR (b AND not deleted)`; these delete a row matching the FIRST disjunct, which that
// parenthesization lets through.
public abstract partial class SoftDeleteCompliance<TFixture>
{
    // Marten Bug_854.query_where_with_multiple_or_expresions_against_soft_Deletes
    [Fact]
    public async Task the_soft_delete_filter_wraps_an_or_predicate()
    {
        SkipUnlessSupported();
        var first = Archivable("Jim Bob");
        var second = Archivable("Joe Bill");
        var deleted = Archivable("Jim Bob");
        await PersistAsync(first, second, deleted);
        await DeleteAsync(deleted);

        await using var query = QuerySession();
        var actual = await query.Query<ComplianceArchivable>()
            .Where(x => x.Title == "Jim Bob" || x.Title == "Joe Bill")
            .ToListAsync(Cancellation);

        Ids(actual).ShouldBe(Ids([first, second]));
    }

    // Marten Bug_854, the same predicate through Count and Any
    [Fact]
    public async Task the_soft_delete_filter_wraps_an_or_predicate_in_a_count()
    {
        SkipUnlessSupported();
        var live = Archivable("Live");
        var deleted = Archivable("Deleted");
        await PersistAsync(live, deleted);
        await DeleteAsync(deleted);

        await using var query = QuerySession();
        (await query.Query<ComplianceArchivable>().CountAsync(x => x.Title == "Deleted" || x.Title == "Live",
            Cancellation)).ShouldBe(1);
        (await query.Query<ComplianceArchivable>().AnyAsync(x => x.Title == "Deleted" || x.Title == "Nothing",
            Cancellation)).ShouldBeFalse();
    }
}
