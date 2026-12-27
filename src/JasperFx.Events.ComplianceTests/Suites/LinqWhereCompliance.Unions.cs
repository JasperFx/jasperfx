#nullable enable

#if NET11_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1529: LINQ over a document member typed as a C# union. .NET 11 only; gated on SupportsUnionTypes.
//
// Sources: Marten's LinqTests/Unions/union_member_linq_tests.cs and Bug_6329_union_case_gains_a_property.cs, Polecat's
// Polecat.EventSourcingTests/Unions/union_member_linq_tests.cs and Bug_1234_1235_union_patch_and_case_evolution.cs,
// and Fisher's Fisher.Tests/Unions/union_members.cs and union_case_evolution_and_patch.cs.
//
// The facts run on a configuration of their own, so a store that does not claim unions never maps a union member.
//
// Two kinds of expression. A guarded one (x.Tender.Value is Card && ((Card)x.Tender.Value).Last4 == ...) answers the
// same in SQL and in LINQ to Objects, so every store runs it. An unguarded cast, ((Card)x.Tender.Value).Last4 == ..., is
// what the stores' own tests pin: SQL reads the member only while the union holds that case, where C# would throw an
// InvalidCastException on a row of another case. Those halves run only where the store translates rather than
// evaluates, on a store that claims RefusesUntranslatableLinqExpressions (every database-backed store).
public abstract partial class LinqWhereCompliance<TFixture>
{
    private static readonly Action<DocumentComplianceConfig> _unionConfiguration = config =>
    {
        config.SchemaName = "compliance_linq_unions";
        config.AddDocumentType<ComplianceUnionTill>();
        config.AddDocumentType<ComplianceUnionAccount>();
        config.AddDocumentType<ComplianceUnionOddity>();
        config.AddDocumentType<ComplianceEvolvingInvoice>();
    };

    private static readonly DateTimeOffset UnionExpiry = new(2027, 6, 30, 0, 0, 0, TimeSpan.Zero);

    private async Task useUnionsAsync()
    {
        Require(theFixture.SupportsUnionTypes, nameof(DocumentStorageComplianceFixture.SupportsUnionTypes));
        await theFixture.ConfigureAsync(_unionConfiguration);
        await theFixture.CleanDocumentDataAsync();
    }

    private bool translatesUnionCasts => theFixture.RefusesUntranslatableLinqExpressions;

    private sealed record Tills(Guid Card, Guid OtherCard, Guid Cash, Guid Voucher, Guid Empty);

    private async Task<Tills> seedTillsAsync()
    {
        var tills = new Tills(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await PersistAsync(
            new ComplianceUnionTill
            {
                Id = tills.Card, Name = "card", Tender = new ComplianceTender(new ComplianceUnionCard("1234", UnionExpiry)),
                Maybe = new ComplianceTender(new ComplianceUnionCard("9999", UnionExpiry))
            },
            new ComplianceUnionTill
            {
                Id = tills.OtherCard, Name = "other card",
                Tender = new ComplianceTender(new ComplianceUnionCard("5678", UnionExpiry.AddYears(2)))
            },
            new ComplianceUnionTill
            {
                Id = tills.Cash, Name = "cash", Tender = new ComplianceTender(7), Maybe = new ComplianceTender("voucher")
            },
            // The voucher's whole value is the text "1234", the card's Last4
            new ComplianceUnionTill { Id = tills.Voucher, Name = "voucher", Tender = new ComplianceTender("1234") },
            new ComplianceUnionTill { Id = tills.Empty, Name = "empty" });
        return tills;
    }

    private async Task<string[]> tillNames(Func<IQueryable<ComplianceUnionTill>, IQueryable<ComplianceUnionTill>> filter)
    {
        await using var session = QuerySession();
        var names = await filter(session.Query<ComplianceUnionTill>()).Select(x => x.Name).ToListAsync(Cancellation);
        return names.OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    // Marten/Polecat: the_documents_read_back_with_their_cases, the_default_union, a_nullable_union_and_a_nested_one;
    // Fisher: a_document_with_a_union_member_round_trips
    [Fact]
    public async Task a_document_with_a_union_member_round_trips()
    {
        await useUnionsAsync();
        var tills = await seedTillsAsync();

        await using var session = QuerySession();
        var card = (await session.LoadAsync<ComplianceUnionTill>(tills.Card, Cancellation)).ShouldNotBeNull();
        card.Tender.Value.ShouldBe(new ComplianceUnionCard("1234", UnionExpiry));
        card.Maybe.ShouldNotBeNull().Value.ShouldBe(new ComplianceUnionCard("9999", UnionExpiry));

        var cash = (await session.LoadAsync<ComplianceUnionTill>(tills.Cash, Cancellation)).ShouldNotBeNull();
        cash.Tender.Value.ShouldBe(7);
        cash.Maybe.ShouldNotBeNull().Value.ShouldBe("voucher");

        (await session.LoadAsync<ComplianceUnionTill>(tills.Voucher, Cancellation)).ShouldNotBeNull()
            .Tender.Value.ShouldBe("1234");

        // The default union reads back as the default union, and a null nullable union as null
        var empty = (await session.LoadAsync<ComplianceUnionTill>(tills.Empty, Cancellation)).ShouldNotBeNull();
        empty.Tender.Value.ShouldBeNull();
        empty.Maybe.ShouldBeNull();

        // A LINQ query materializes the cases too
        var cards = await session.Query<ComplianceUnionTill>().Where(x => x.Tender.Value is ComplianceUnionCard)
            .ToListAsync(Cancellation);
        cards.Select(x => x.Tender.Value).OrderBy(x => ((ComplianceUnionCard)x!).Last4)
            .ShouldBe([new ComplianceUnionCard("1234", UnionExpiry), new ComplianceUnionCard("5678", UnionExpiry.AddYears(2))]);
    }

    // Marten/Polecat: type_test_on_an_object_case, a_primitive_case; Fisher: a_type_test_finds_an_object_case,
    // a_type_test_finds_a_primitive_case, a_negated_type_test_keeps_the_other_cases. The negation is paired with a
    // non-null test, as Fisher's is: whether a negated type test keeps the default union is left open.
    [Fact]
    public async Task a_type_test_finds_the_documents_holding_that_case()
    {
        await useUnionsAsync();
        await seedTillsAsync();

        (await tillNames(q => q.Where(x => x.Tender.Value is ComplianceUnionCard))).ShouldBe(["card", "other card"]);
        (await tillNames(q => q.Where(x => x.Tender.Value is int))).ShouldBe(["cash"]);
        (await tillNames(q => q.Where(x => x.Tender.Value is string))).ShouldBe(["voucher"]);
        (await tillNames(q => q.Where(x => x.Tender.Value is ComplianceUnionCard || x.Tender.Value is int)))
            .ShouldBe(["card", "cash", "other card"]);
        (await tillNames(q => q.Where(x => !(x.Tender.Value is ComplianceUnionCard) && x.Tender.Value != null)))
            .ShouldBe(["cash", "voucher"]);
    }

    // Marten/Polecat: the_default_union; Fisher: the_default_union_is_a_null_test
    [Fact]
    public async Task the_default_union_is_a_null_test()
    {
        await useUnionsAsync();
        await seedTillsAsync();

        (await tillNames(q => q.Where(x => x.Tender.Value == null))).ShouldBe(["empty"]);
        (await tillNames(q => q.Where(x => x.Tender.Value != null))).ShouldBe(["card", "cash", "other card", "voucher"]);
    }

    // Marten/Polecat: a_member_of_a_case, a_case_member_is_only_read_while_the_union_holds_that_case; Fisher:
    // a_case_member_is_compared, a_case_member_does_not_match_a_row_of_another_case_holding_the_same_text,
    // a_timestamp_inside_a_case_compares_as_an_instant
    [Fact]
    public async Task a_case_member_is_compared_and_matches_only_while_the_union_holds_that_case()
    {
        await useUnionsAsync();
        await seedTillsAsync();

        (await tillNames(q => q.Where(x =>
                x.Tender.Value is ComplianceUnionCard && ((ComplianceUnionCard)x.Tender.Value).Last4 == "1234")))
            .ShouldBe(["card"]);
        (await tillNames(q => q.Where(x =>
                x.Tender.Value is ComplianceUnionCard && ((ComplianceUnionCard)x.Tender.Value).Expires > UnionExpiry.AddYears(1))))
            .ShouldBe(["other card"]);

        if (!translatesUnionCasts) return;

        // The cast alone is the type test: no row of another case comes back, not even the voucher whose whole value is
        // "1234", and a negated comparison does not pick up the rows whose case has no Last4 at all.
        (await tillNames(q => q.Where(x => ((ComplianceUnionCard)x.Tender.Value!).Last4 == "1234"))).ShouldBe(["card"]);
        (await tillNames(q => q.Where(x => ((ComplianceUnionCard)x.Tender.Value!).Last4 != "5678"))).ShouldBe(["card"]);
        (await tillNames(q => q.Where(x => (x.Tender.Value as ComplianceUnionCard)!.Last4.StartsWith("56"))))
            .ShouldBe(["other card"]);
        (await tillNames(q => q.Where(x => ((ComplianceUnionCard)x.Tender.Value!).Expires > UnionExpiry.AddYears(1))))
            .ShouldBe(["other card"]);
    }

    // Marten/Polecat: ordering_and_projecting_a_case_member; Fisher: a_case_member_can_be_ordered_and_selected
    [Fact]
    public async Task a_case_member_is_ordered_and_selected()
    {
        await useUnionsAsync();
        await seedTillsAsync();

        await using var session = QuerySession();
        var last4 = await session.Query<ComplianceUnionTill>()
            .Where(x => x.Tender.Value is ComplianceUnionCard)
            .OrderByDescending(x => ((ComplianceUnionCard)x.Tender.Value!).Last4)
            .Select(x => ((ComplianceUnionCard)x.Tender.Value!).Last4)
            .ToListAsync(Cancellation);

        last4.ShouldBe(["5678", "1234"]);

        var names = await session.Query<ComplianceUnionTill>()
            .Where(x => x.Tender.Value is ComplianceUnionCard)
            .OrderBy(x => ((ComplianceUnionCard)x.Tender.Value!).Expires)
            .Select(x => x.Name)
            .ToListAsync(Cancellation);

        names.ShouldBe(["card", "other card"]);
    }

    // Marten/Polecat: a_primitive_case; Fisher: a_primitive_case_is_compared_through_its_cast
    [Fact]
    public async Task a_primitive_case_is_compared_through_its_cast()
    {
        await useUnionsAsync();
        await seedTillsAsync();

        (await tillNames(q => q.Where(x => x.Tender.Value is int && (int)x.Tender.Value > 5))).ShouldBe(["cash"]);
        (await tillNames(q => q.Where(x => x.Tender.Value is string && (string)x.Tender.Value == "1234")))
            .ShouldBe(["voucher"]);

        if (!translatesUnionCasts) return;

        // The text "1234" is a string case, not the card whose Last4 holds the same text
        (await tillNames(q => q.Where(x => (int)x.Tender.Value! > 5))).ShouldBe(["cash"]);
        (await tillNames(q => q.Where(x => (int)x.Tender.Value! == 7))).ShouldBe(["cash"]);
        (await tillNames(q => q.Where(x => (string)x.Tender.Value! == "1234"))).ShouldBe(["voucher"]);
    }

    // Marten/Polecat: a_nullable_union_and_a_nested_one; Fisher: a_nullable_union_member_is_tested_through_its_value
    [Fact]
    public async Task a_nullable_union_member_is_tested_through_its_value()
    {
        await useUnionsAsync();
        await seedTillsAsync();
        Require(translatesUnionCasts, nameof(DocumentStorageComplianceFixture.RefusesUntranslatableLinqExpressions));

        (await tillNames(q => q.Where(x => x.Maybe!.Value.Value is ComplianceUnionCard))).ShouldBe(["card"]);
        (await tillNames(q => q.Where(x => x.Maybe!.Value.Value is string))).ShouldBe(["cash"]);
    }

    // Marten/Polecat: one_case_whose_shape_contains_the_other; Fisher:
    // overlapping_object_cases_are_told_apart_by_what_one_lacks, a_member_shared_by_two_cases_is_read_only_for_the_cast_case;
    // and all three: a_case_still_requires_the_property_that_tells_it_from_another_case (marten#6329, polecat#1235)
    [Fact]
    public async Task one_case_whose_shape_contains_the_other_is_told_apart_by_what_it_lacks()
    {
        await useUnionsAsync();

        // System.Text.Json cannot read this union back, so a store that keeps documents by copying them through JSON (the
        // in-memory reference store) cannot hold one. The database stores never materialize one here: every query
        // selects the name.
        Require(translatesUnionCasts, nameof(DocumentStorageComplianceFixture.RefusesUntranslatableLinqExpressions));

        await PersistAsync(
            new ComplianceUnionAccount
            {
                Id = Guid.NewGuid(), Name = "small deposit", Last = new ComplianceMovement(new ComplianceUnionDeposited(1m))
            },
            new ComplianceUnionAccount
            {
                Id = Guid.NewGuid(), Name = "big deposit", Last = new ComplianceMovement(new ComplianceUnionDeposited(500m))
            },
            // Amount is written at the same path as a deposit's; only Code tells this row apart
            new ComplianceUnionAccount
            {
                Id = Guid.NewGuid(), Name = "big withdrawal",
                Last = new ComplianceMovement(new ComplianceUnionWithdrawn(500m, 3))
            });

        async Task<string[]> names(Func<IQueryable<ComplianceUnionAccount>, IQueryable<ComplianceUnionAccount>> filter)
        {
            await using var session = QuerySession();
            var found = await filter(session.Query<ComplianceUnionAccount>()).Select(x => x.Name).ToListAsync(Cancellation);
            return found.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        (await names(q => q.Where(x => x.Last.Value is ComplianceUnionDeposited))).ShouldBe(["big deposit", "small deposit"]);
        (await names(q => q.Where(x => x.Last.Value is ComplianceUnionWithdrawn))).ShouldBe(["big withdrawal"]);
        (await names(q => q.Where(x =>
                x.Last.Value is ComplianceUnionDeposited && ((ComplianceUnionDeposited)x.Last.Value).Amount > 100m)))
            .ShouldBe(["big deposit"]);

        // The withdrawal also stores Amount = 500 at the same path; without the case test it would come back here
        (await names(q => q.Where(x => ((ComplianceUnionDeposited)x.Last.Value!).Amount > 100m))).ShouldBe(["big deposit"]);
    }

    // Marten: Bug_6329_union_case_gains_a_property; Polecat: Bug_1234_1235_union_patch_and_case_evolution; Fisher:
    // union_case_gains_a_property, all rows_stored_before_a_case_gained_a_property_are_still_that_case. A case used to be
    // recognised by requiring every property it always writes; adding a property to it hid every older row from LINQ,
    // while the same rows still loaded as that case.
    [Fact]
    public async Task rows_stored_before_a_case_gained_a_property_are_still_that_case()
    {
        await useUnionsAsync();
        Require(theFixture.SupportsOverwritingStoredJson,
            nameof(DocumentStorageComplianceFixture.SupportsOverwritingStoredJson));

        var oldCard = Guid.NewGuid();
        var oldCash = Guid.NewGuid();
        await PersistAsync(
            new ComplianceEvolvingInvoice
            {
                Id = Guid.NewGuid(), Name = "new card",
                Payment = new ComplianceEvolvingPayment(new ComplianceEvolvingCard("1234", 2029))
            },
            new ComplianceEvolvingInvoice
            {
                Id = oldCard, Name = "old card", Payment = new ComplianceEvolvingPayment(new ComplianceEvolvingCard("1234", 2028))
            },
            new ComplianceEvolvingInvoice
            {
                Id = oldCash, Name = "old cash", Payment = new ComplianceEvolvingPayment(new ComplianceEvolvingCash(1m))
            });

        // Version 1 of the application wrote the card without ExpiryYear
        string member(string name) => "\"" + theFixture.StoredMemberName(name) + "\"";
        await theFixture.OverwriteStoredJsonAsync<ComplianceEvolvingInvoice>(oldCard,
            "{" + member(nameof(ComplianceEvolvingInvoice.Id)) + ":\"" + oldCard + "\","
            + member(nameof(ComplianceEvolvingInvoice.Name)) + ":\"old card\","
            + member(nameof(ComplianceEvolvingInvoice.Payment)) + ":{" + member(nameof(ComplianceEvolvingCard.Last4)) + ":\"1234\"}}");

        await using var session = QuerySession();
        var docs = session.Query<ComplianceEvolvingInvoice>();

        async Task<string[]> names(IQueryable<ComplianceEvolvingInvoice> query)
            => (await query.Select(x => x.Name).ToListAsync(Cancellation)).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        // What loads, and what LINQ has to agree with
        var loaded = await docs.ToListAsync(Cancellation);
        loaded.Where(x => x.Payment.Value is ComplianceEvolvingCard).Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal)
            .ShouldBe(["new card", "old card"]);

        (await names(docs.Where(x => x.Payment.Value is ComplianceEvolvingCard))).ShouldBe(["new card", "old card"]);
        (await names(docs.Where(x => !(x.Payment.Value is ComplianceEvolvingCard) && x.Payment.Value != null)))
            .ShouldBe(["old cash"]);
        (await names(docs.Where(x => x.Payment.Value is ComplianceEvolvingCash))).ShouldBe(["old cash"]);

        // A member that did not change still finds the old row
        (await names(docs.Where(x =>
                x.Payment.Value is ComplianceEvolvingCard && ((ComplianceEvolvingCard)x.Payment.Value).Last4 == "1234")))
            .ShouldBe(["new card", "old card"]);
    }

    // ---- Refusals. The stores word these differently, so each fact asserts only that the query is refused, with
    // BadLinqExpressionException (all three throw it). Marten and Polecat hold theirs in one `refusals` test; Fisher
    // tests them by name.

    // Marten/Polecat refusals ("is not a case of"); Fisher: a_type_that_is_not_a_case_is_refused_naming_the_cases
    [Fact]
    public async Task a_type_test_for_a_type_that_is_not_a_case_is_refused()
    {
        await useUnionsAsync();
        await ShouldBeRefusedAsync<ComplianceUnionTill, ComplianceUnionTill>(q =>
            q.Where(x => x.Tender.Value is ComplianceUnionDeposited));
        await ShouldBeRefusedAsync<ComplianceUnionTill, ComplianceUnionTill>(q =>
            q.Where(x => ((ComplianceUnionDeposited)x.Tender.Value!).Amount > 1m));
    }

    // Marten/Polecat refusals ("both written as a JSON Number"); Fisher: two_primitive_cases_of_one_json_kind_are_refused
    [Fact]
    public async Task a_type_test_between_two_primitive_cases_of_one_json_kind_is_refused()
    {
        await useUnionsAsync();
        await ShouldBeRefusedAsync<ComplianceUnionOddity, ComplianceUnionOddity>(q => q.Where(x => x.Size.Value is int));
    }

    // Marten/Polecat refusals ("only compared to null"); Fisher: a_bare_value_is_refused_by_name
    [Fact]
    public async Task the_union_compared_to_a_value_is_refused()
    {
        await useUnionsAsync();
        await ShouldBeRefusedAsync<ComplianceUnionTill, ComplianceUnionTill>(q =>
            q.Where(x => x.Tender.Value == (object)"1234"));
    }

    // Marten/Polecat refusals ("no one value SQL can sort"); Polecat: ordering_by_the_union_itself_is_refused; Fisher:
    // the_whole_union_is_refused_as_an_ordering_key
    [Fact]
    public async Task ordering_by_the_whole_union_is_refused()
    {
        await useUnionsAsync();
        await ShouldBeRefusedAsync<ComplianceUnionTill, ComplianceUnionTill>(q => q.OrderBy(x => x.Tender));
    }
}
#endif
