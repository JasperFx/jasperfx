#nullable enable

#if NET11_0_OR_GREATER
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1529: patching a document member typed as a C# union. .NET 11 only; gated on SupportsPatching and
// SupportsUnionTypes. A union is stored as its bare active case, so a member of a case has no fixed path and a patch
// through the union's Value is refused, while the whole union member has a path and can be set.
//
// Sources: Marten's LinqTests/Unions/polecat_1234_patch_through_union_value.cs and union_member_linq_tests.cs
// (patching_through_a_case_is_refused_and_the_whole_union_can_be_patched), Polecat's
// Polecat.EventSourcingTests/Unions/Bug_1234_1235_union_patch_and_case_evolution.cs and Fisher's
// Fisher.Tests/Unions/union_case_evolution_and_patch.cs.
public abstract partial class PatchingCompliance<TFixture>
{
    private static readonly Action<DocumentComplianceConfig> _unionConfiguration = config =>
    {
        config.SchemaName = "compliance_patching_unions";
        config.AddDocumentType<ComplianceUnionTill>();
    };

    private async Task<Guid> aTillPaidByCardAsync()
    {
        skipUnlessPatching();
        Assert.SkipUnless(theFixture.SupportsUnionTypes, "This store does not claim SupportsUnionTypes (jasperfx#1529).");

        await theFixture.ConfigureAsync(_unionConfiguration);
        await theFixture.CleanDocumentDataAsync();

        var id = Guid.NewGuid();
        await PersistAsync(new ComplianceUnionTill
        {
            Id = id, Name = "till", Tender = new ComplianceTender(new ComplianceUnionCard("1234", DateTimeOffset.UnixEpoch))
        });
        return id;
    }

    private async Task<ComplianceUnionTill> loadTillAsync(Guid id)
    {
        await using var query = QuerySession();
        return (await query.LoadAsync<ComplianceUnionTill>(id, Cancellation)).ShouldNotBeNull();
    }

    // Marten: polecat_1234_patch_through_union_value; Marten, Polecat and Fisher:
    // patching_the_value_of_a_union_is_refused_and_nothing_is_written. All three refuse with BadLinqExpressionException
    // when the patch is declared; the wording is each store's own.
    [Fact]
    public async Task patching_through_the_value_of_a_union_is_refused_and_nothing_is_written()
    {
        var id = await aTillPaidByCardAsync();

        await using (var session = LightweightSession())
        {
            Should.Throw<BadLinqExpressionException>(() =>
                theFixture.Patch<ComplianceUnionTill>(session, id).Set(x => x.Tender.Value, (object?)7));

            Should.Throw<BadLinqExpressionException>(() =>
                theFixture.Patch<ComplianceUnionTill>(session, id)
                    .Set(x => ((ComplianceUnionCard)x.Tender.Value!).Last4, "9999"));

            await session.SaveChangesAsync(Cancellation);
        }

        (await loadTillAsync(id)).Tender.Value.ShouldBe(new ComplianceUnionCard("1234", DateTimeOffset.UnixEpoch));
    }

    // Polecat: patching_the_whole_union_member_still_works; Fisher: patching_the_whole_union_member_writes_the_new_case;
    // Marten: patching_through_a_case_is_refused_and_the_whole_union_can_be_patched
    [Fact]
    public async Task patching_the_whole_union_member_writes_the_new_case()
    {
        var id = await aTillPaidByCardAsync();

        await using (var session = LightweightSession())
        {
            theFixture.Patch<ComplianceUnionTill>(session, id).Set(x => x.Tender, new ComplianceTender(7));
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadTillAsync(id)).Tender.Value.ShouldBe(7);

        // Back to an object case, and a LINQ type test sees the new case too
        var card = new ComplianceUnionCard("5678", DateTimeOffset.UnixEpoch);
        await using (var session = LightweightSession())
        {
            theFixture.Patch<ComplianceUnionTill>(session, id).Set(x => x.Tender, new ComplianceTender(card));
            await session.SaveChangesAsync(Cancellation);
        }

        (await loadTillAsync(id)).Tender.Value.ShouldBe(card);

        await using var query = QuerySession();
        (await query.Query<ComplianceUnionTill>().Where(x => x.Tender.Value is ComplianceUnionCard).Select(x => x.Id)
            .ToListAsync(Cancellation)).ShouldBe([id]);
    }
}
#endif
