#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// String operators in LINQ predicates and projections (jasperfx#1473): equality, <c>Contains</c> /
/// <c>StartsWith</c> / <c>EndsWith</c>, case folding, <c>Trim</c>, <c>Length</c>, <c>IsNullOrEmpty</c> /
/// <c>IsNullOrWhiteSpace</c>, <c>CompareTo</c> and member-to-member comparison: the string tests Marten, Polecat and
/// Fisher each kept a copy of.
/// </summary>
/// <remarks>
/// <para>
/// The unflagged facts use data with no case collisions and no null receivers, because those are where the stores part
/// company by default. Polecat compares under the database collation, which is case-insensitive on SQL Server's
/// default, so the case-sensitive answers sit behind
/// <see cref="DocumentStorageComplianceFixture.SupportsCaseSensitiveStringComparison" />. Polecat refuses
/// <c>StartsWith</c> / <c>EndsWith</c> / <c>Contains</c> with a <see cref="StringComparison" />, so those sit behind
/// <see cref="DocumentStorageComplianceFixture.SupportsStringComparisonOverloads" />. Polecat drops null rows from
/// <c>!=</c>, so the C# answer sits behind <see cref="DocumentStorageComplianceFixture.LinqFollowsCSharpNullSemantics" />.
/// </para>
/// <para>
/// Left in each store: LIKE-wildcard escaping and <c>EqualsIgnoreCase</c> (Marten only), padding-free comparison and
/// long strings past <c>JSON_VALUE</c>'s limit (Polecat only), <c>TrimStart</c> / <c>TrimEnd</c> and
/// <c>ToLowerInvariant</c> (Polecat only), static <c>string.Compare</c> (Marten translates it, Polecat refuses it), and
/// the SQL each store emits.
/// </para>
/// </remarks>
public abstract class LinqStringCompliance<TFixture> : LinqComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static ComplianceLinqTarget target(int number, string value)
        => new() { Id = Guid.NewGuid(), Number = number, String = value };

    private static ComplianceLinqTarget nullable(int number, string? value)
        => new() { Id = Guid.NewGuid(), Number = number, NullableString = value };

    private Task<IReadOnlyList<string>> stringsWhere(
        Func<IQueryable<ComplianceLinqTarget>, IQueryable<ComplianceLinqTarget>> filter)
        => QueryAsync<ComplianceLinqTarget, string>(q => filter(q).OrderBy(x => x.Number).Select(x => x.String));

    private Task<IReadOnlyList<int>> numbersWhere(
        Func<IQueryable<ComplianceLinqTarget>, IQueryable<ComplianceLinqTarget>> filter)
        => QueryAsync<ComplianceLinqTarget, int>(q => filter(q).OrderBy(x => x.Number).Select(x => x.Number));

    // Ported from: Marten Acceptance/where_clauses.cs::run_query (x.String == "A", x.String.Equals("A"));
    // Polecat basic_where_queries.cs::where_string_equals; Fisher where_clause_parsing.cs::equality_on_a_string_member
    [Fact]
    public async Task string_equals_a_constant()
    {
        await SeedAsync(target(1, "han"), target(2, "luke"), target(3, "leia"));

        (await stringsWhere(q => q.Where(x => x.String == "han"))).ShouldBe(["han"]);
        (await stringsWhere(q => q.Where(x => x.String.Equals("leia")))).ShouldBe(["leia"]);
        (await stringsWhere(q => q.Where(x => "luke" == x.String))).ShouldBe(["luke"]);
        (await stringsWhere(q => q.Where(x => x.String == "chewie"))).ShouldBeEmpty();
    }

    // Ported from: Marten Acceptance/where_clauses.cs::run_query (x.String != "A", !x.String.Equals("A"));
    // Polecat basic_where_queries.cs::where_string_not_equals; Fisher nullable_negation_semantics.cs (string_not_equal)
    [Fact]
    public async Task string_not_equals_a_constant()
    {
        await SeedAsync(target(1, "han"), target(2, "luke"), target(3, "leia"));

        (await stringsWhere(q => q.Where(x => x.String != "han"))).ShouldBe(["luke", "leia"]);
        (await stringsWhere(q => q.Where(x => !x.String.Equals("luke")))).ShouldBe(["han", "leia"]);
    }

    // Ported from: Fisher nullable_negation_semantics.cs::every_shape_agrees_with_linq_to_objects (string_not_equal).
    // Marten keeps the null rows as C# does; Polecat drops them (basic_where_queries.cs::where_string_not_equals), so this
    // is the C# answer, behind LinqFollowsCSharpNullSemantics.
    [Fact]
    public async Task not_equal_keeps_the_rows_whose_member_is_null()
    {
        Require(theFixture.LinqFollowsCSharpNullSemantics,
            nameof(DocumentStorageComplianceFixture.LinqFollowsCSharpNullSemantics));

        var seed = await SeedAsync(nullable(1, "han"), nullable(2, "luke"), nullable(3, null));

        await ShouldMatchLinqToObjectsAsync(seed,
            q => q.Where(x => x.NullableString != "han").OrderBy(x => x.Number).Select(x => x.Number));
        (await numbersWhere(q => q.Where(x => x.NullableString != "han"))).ShouldBe([2, 3]);
    }

    // Ported from: Marten where_clauses.cs::run_query (String.Contains("B"), StartsWith("Bar"), EndsWith("Foo"));
    // Polecat string_querying.cs::string_contains, string_starts_with, string_ends_with;
    // Fisher querying_documents.cs::string_methods_translate,
    // where_clause_parsing.cs::ends_with_binds_one_parameter_using_the_known_needle_length
    [Fact]
    public async Task contains_starts_with_and_ends_with()
    {
        await SeedAsync(target(1, "alice smith"), target(2, "bob johnson"), target(3, "carol jones"));

        (await stringsWhere(q => q.Where(x => x.String.Contains("smith")))).ShouldBe(["alice smith"]);
        (await stringsWhere(q => q.Where(x => x.String.Contains("o")))).ShouldBe(["bob johnson", "carol jones"]);
        (await stringsWhere(q => q.Where(x => x.String.StartsWith("bob")))).ShouldBe(["bob johnson"]);
        (await stringsWhere(q => q.Where(x => x.String.EndsWith("jones")))).ShouldBe(["carol jones"]);
        (await stringsWhere(q => q.Where(x => x.String.EndsWith("son")))).ShouldBe(["bob johnson"]);
        (await stringsWhere(q => q.Where(x => x.String.Contains("zed")))).ShouldBeEmpty();
    }

    // Ported from: Marten Acceptance/string_filtering.cs::CanQueryByNotContains, CanQueryByNotStartsWith,
    // CanQueryByNotEndsWith; Fisher nullable_negation_semantics.cs::a_negated_string_method_keeps_sql_semantics_for_a_null_receiver
    // (its non-null rows)
    [Fact]
    public async Task negated_string_methods_are_the_complement()
    {
        await SeedAsync(target(1, "anne"), target(2, "bob"), target(3, "carl"));

        (await stringsWhere(q => q.Where(x => !x.String.StartsWith("a")))).ShouldBe(["bob", "carl"]);
        (await stringsWhere(q => q.Where(x => !x.String.Contains("o")))).ShouldBe(["anne", "carl"]);
        (await stringsWhere(q => q.Where(x => !x.String.EndsWith("l")))).ShouldBe(["anne", "bob"]);
    }

    // Ported from: Fisher where_clause_parsing.cs::string_equality_is_case_sensitive,
    // contains_is_case_sensitive_like_the_clr_method, starts_with_is_case_sensitive;
    // Marten Acceptance/string_filtering.cs (plain comparisons are case-sensitive: "zap" with CurrentCulture finds nothing)
    [Fact]
    public async Task plain_comparisons_and_string_methods_are_case_sensitive()
    {
        Require(theFixture.SupportsCaseSensitiveStringComparison,
            nameof(DocumentStorageComplianceFixture.SupportsCaseSensitiveStringComparison));

        await SeedAsync(target(1, "Frodo"), target(2, "frodo"), target(3, "Samwise"));

        (await stringsWhere(q => q.Where(x => x.String == "Frodo"))).ShouldBe(["Frodo"]);
        (await stringsWhere(q => q.Where(x => x.String == "frodo"))).ShouldBe(["frodo"]);
        (await stringsWhere(q => q.Where(x => x.String.Contains("rod")))).ShouldBe(["Frodo", "frodo"]);
        (await stringsWhere(q => q.Where(x => x.String.Contains("Rod")))).ShouldBeEmpty();
        (await stringsWhere(q => q.Where(x => x.String.StartsWith("Fro")))).ShouldBe(["Frodo"]);
        (await stringsWhere(q => q.Where(x => x.String.EndsWith("do")))).ShouldBe(["Frodo", "frodo"]);
    }

    // Ported from: Marten Acceptance/string_filtering.cs::CanQueryByStartsWith, CanQueryByContains, CanQueryByEndsWith
    // (OrdinalIgnoreCase rows); Fisher where_clause_parsing.cs::an_explicit_ignore_case_comparison_folds_both_sides.
    // Polecat refuses these overloads (linq_support_summary_tests.cs::a_string_method_with_a_string_comparison_is_refused).
    [Fact]
    public async Task string_methods_with_ordinal_ignore_case()
    {
        Require(theFixture.SupportsStringComparisonOverloads,
            nameof(DocumentStorageComplianceFixture.SupportsStringComparisonOverloads));

        await SeedAsync(target(1, "Beeblebrox"), target(2, "Bee"), target(3, "Zaphod"), target(4, "Zap"));

        (await stringsWhere(q => q.Where(x => x.String.StartsWith("zap", StringComparison.OrdinalIgnoreCase))))
            .ShouldBe(["Zaphod", "Zap"]);
        (await stringsWhere(q => q.Where(x => x.String.Contains("ZAP", StringComparison.OrdinalIgnoreCase))))
            .ShouldBe(["Zaphod", "Zap"]);
        (await stringsWhere(q => q.Where(x => x.String.EndsWith("HOD", StringComparison.OrdinalIgnoreCase))))
            .ShouldBe(["Zaphod"]);
        (await stringsWhere(q => q.Where(x => !x.String.StartsWith("BEE", StringComparison.OrdinalIgnoreCase))))
            .ShouldBe(["Zaphod", "Zap"]);
    }

    // Ported from: Marten Acceptance/string_filtering.cs::CanQueryByEquals, can_search_case_insensitive_with_StringComparison,
    // where_clauses.cs (Equals(v, OrdinalIgnoreCase), Equals(v, Ordinal)); Polecat string_querying.cs::string_case_insensitive_equals,
    // linq_support_summary_tests.cs::a_case_insensitive_equals_is_translated, string_equality_tests.cs::the_equals_methods_do_not_pad
    [Fact]
    public async Task equals_with_a_string_comparison()
    {
        await SeedAsync(target(1, "alpha smith"), target(2, "bravo jones"));

        (await stringsWhere(q => q.Where(x => x.String.Equals("ALPHA SMITH", StringComparison.OrdinalIgnoreCase))))
            .ShouldBe(["alpha smith"]);
        (await stringsWhere(q => q.Where(x => x.String.Equals("bravo jones", StringComparison.Ordinal))))
            .ShouldBe(["bravo jones"]);
        (await stringsWhere(q => q.Where(x => x.String.Equals("Charlie", StringComparison.OrdinalIgnoreCase))))
            .ShouldBeEmpty();
    }

    // Ported from: Marten where_clauses.cs::run_query (String.ToLower() == "red", ToUpper() == "RED");
    // Polecat linq_string_methods_tests.cs::where_to_lower_equals, where_to_upper_equals;
    // Fisher where_clause_parsing.cs::to_lower_transforms_the_locator
    [Fact]
    public async Task to_lower_and_to_upper_in_a_predicate()
    {
        await SeedAsync(target(1, "Alice"), target(2, "Bob"), target(3, "CAROL"));

        (await stringsWhere(q => q.Where(x => x.String.ToLower() == "alice"))).ShouldBe(["Alice"]);
        (await stringsWhere(q => q.Where(x => x.String.ToLower() == "carol"))).ShouldBe(["CAROL"]);
        (await stringsWhere(q => q.Where(x => x.String.ToUpper() == "BOB"))).ShouldBe(["Bob"]);
    }

    // Ported from: Fisher where_clause_parsing.cs::to_lower_transforms_the_locator ("Frodo" and "frodo" both match);
    // Marten where_clauses.cs::run_query (ToLower over mixed-case data, checked against LINQ to Objects)
    [Fact]
    public async Task to_lower_folds_rows_that_differ_only_by_case()
    {
        Require(theFixture.SupportsCaseSensitiveStringComparison,
            nameof(DocumentStorageComplianceFixture.SupportsCaseSensitiveStringComparison));

        await SeedAsync(target(1, "Frodo"), target(2, "frodo"), target(3, "Samwise"));

        (await stringsWhere(q => q.Where(x => x.String.ToLower() == "frodo"))).ShouldBe(["Frodo", "frodo"]);
        (await stringsWhere(q => q.Where(x => x.String.ToUpper() == "SAMWISE"))).ShouldBe(["Samwise"]);
    }

    // Ported from: Marten where_clauses.cs::run_query (PaddedString.Trim() == "red");
    // Polecat linq_string_methods_tests.cs::where_trim_equals
    [Fact]
    public async Task trim_in_a_predicate()
    {
        await SeedAsync(target(1, "  abc  "), target(2, "abc"), target(3, " abd "));

        (await numbersWhere(q => q.Where(x => x.String.Trim() == "abc"))).ShouldBe([1, 2]);
        (await numbersWhere(q => q.Where(x => x.String.Trim() == "abd"))).ShouldBe([3]);
        (await numbersWhere(q => q.Where(x => x.String == "abc"))).ShouldBe([2]);
    }

    // Ported from: Polecat chained_string_method_tests.cs::transforms_compose, a_text_operator_reads_a_transform;
    // Marten Bugs/Bug_5941_string_members_after_select_many.cs (where_lower_starts_with)
    [Fact]
    public async Task chained_string_methods_compose()
    {
        await SeedAsync(target(1, "  Hello  "), target(2, "hello"), target(3, "world"));

        (await numbersWhere(q => q.Where(x => x.String.Trim().ToLower() == "hello"))).ShouldBe([1, 2]);
        (await numbersWhere(q => q.Where(x => x.String.ToLower().StartsWith("hel")))).ShouldBe([2]);
        (await numbersWhere(q => q.Where(x => x.String.Trim().Contains("ell")))).ShouldBe([1, 2]);
    }

    // Ported from: Polecat linq_string_methods_tests.cs::where_string_length_equals, where_string_length_greater_than,
    // clr_only_member_tests.cs::string_length_counts_trailing_spaces_as_dotnet_does;
    // Fisher where_clause_parsing.cs::string_length_uses_sqlites_length_function;
    // Marten Bugs/Bug_5941_string_members_after_select_many.cs::matches_linq_to_objects (length_of_a_document_member)
    [Fact]
    public async Task length_in_a_predicate_counts_every_character()
    {
        await SeedAsync(target(1, "alice"), target(2, "bob"), target(3, "carol"), target(4, "bob  "));

        (await numbersWhere(q => q.Where(x => x.String.Length == 3))).ShouldBe([2]);
        (await numbersWhere(q => q.Where(x => x.String.Length > 3))).ShouldBe([1, 3, 4]);

        // .NET counts trailing spaces; a store whose length function trims them would answer [1, 3] here.
        (await numbersWhere(q => q.Where(x => x.String.Length == 5))).ShouldBe([1, 3, 4]);
    }

    // Ported from: Polecat clr_only_member_execution_path_tests.cs::select_reads_each_translation_per_row (Select(Name.Length));
    // Fisher members_below_a_scalar.cs::has_value_and_length_work_outside_a_predicate
    [Fact]
    public async Task length_can_be_ordered_and_projected()
    {
        await SeedAsync(target(1, "abcd"), target(2, "ab"), target(3, ""));

        var lengths = await QueryAsync<ComplianceLinqTarget, int>(q =>
            q.OrderByDescending(x => x.String.Length).Select(x => x.String.Length));

        lengths.ShouldBe([4, 2, 0]);
    }

    // Ported from: Marten Acceptance/string_filtering.cs::CanQueryByIsNullOrEmpty, CanQueryByNotIsNullOrEmpty;
    // Polecat string_querying.cs::string_is_null_or_empty,
    // whitespace_string_predicate_tests.cs::is_null_or_empty_does_not_match_spaces
    [Fact]
    public async Task is_null_or_empty()
    {
        await SeedAsync(nullable(1, ""), nullable(2, "   "), nullable(3, "zaph"), nullable(4, null));

        (await numbersWhere(q => q.Where(x => string.IsNullOrEmpty(x.NullableString)))).ShouldBe([1, 4]);
        (await numbersWhere(q => q.Where(x => !string.IsNullOrEmpty(x.NullableString)))).ShouldBe([2, 3]);
    }

    // Ported from: Marten Acceptance/string_filtering.cs::CanQueryByIsNullOrWhiteSpace, CanQueryByNotIsNullOrWhiteSpace,
    // Bugs/is_null_or_white_space_matches_all_whitespace.cs::whitespace_only_value_is_null_or_white_space;
    // Polecat whitespace_string_predicate_tests.cs::is_null_or_white_space_matches_tabs_and_line_breaks;
    // Fisher white_space_predicates.cs::tabs_and_line_breaks_count_as_white_space, the_negated_form_is_the_other_half
    [Fact]
    public async Task is_null_or_white_space_counts_tabs_and_line_breaks()
    {
        await SeedAsync(
            nullable(1, null), nullable(2, ""), nullable(3, "   "), nullable(4, "\t"), nullable(5, " \r\n "),
            nullable(6, "a"), nullable(7, " a "), nullable(8, "\ttext\n"));

        (await numbersWhere(q => q.Where(x => string.IsNullOrWhiteSpace(x.NullableString))))
            .ShouldBe([1, 2, 3, 4, 5]);
        (await numbersWhere(q => q.Where(x => !string.IsNullOrWhiteSpace(x.NullableString))))
            .ShouldBe([6, 7, 8]);
    }

    // Ported from: Marten Operators/compare_to_operator.cs::string_compare_to_still_works,
    // Operators/string_compare_operator.cs::string_compare_to_works; Polecat compare_to_operator_tests.cs::string_compare_to,
    // the_call_can_sit_on_either_side_of_the_operator, the_document_can_sit_on_either_side_of_the_call;
    // Fisher compare_to_comparisons.cs (the same three)
    [Fact]
    public async Task compare_to_against_a_constant()
    {
        var seed = await SeedAsync(Enumerable.Range(1, 20).Select(i => target(i, $"name-{i:00}")).ToArray());

        await ShouldMatchLinqToObjectsAsync(seed,
            q => q.Where(x => x.String.CompareTo("name-10") > 0).OrderBy(x => x.Number).Select(x => x.Number), "> 0");
        await ShouldMatchLinqToObjectsAsync(seed,
            q => q.Where(x => x.String.CompareTo("name-10") <= 0).OrderBy(x => x.Number).Select(x => x.Number), "<= 0");
        await ShouldMatchLinqToObjectsAsync(seed,
            q => q.Where(x => x.String.CompareTo("name-10") == 0).OrderBy(x => x.Number).Select(x => x.Number), "== 0");
        await ShouldMatchLinqToObjectsAsync(seed,
            q => q.Where(x => "name-10".CompareTo(x.String) <= 0).OrderBy(x => x.Number).Select(x => x.Number),
            "constant receiver");
        await ShouldMatchLinqToObjectsAsync(seed,
            q => q.Where(x => 0 == x.String.CompareTo("name-04")).OrderBy(x => x.Number).Select(x => x.Number),
            "zero on the left");

        (await numbersWhere(q => q.Where(x => x.String.CompareTo("name-18") > 0))).ShouldBe([19, 20]);
    }

    // Ported from: Polecat chained_string_method_tests.cs::comparing_two_members;
    // Fisher member_to_member_comparisons.cs::translates_and_agrees_with_linq_to_objects (string_equal, string_not_equal)
    [Fact]
    public async Task comparing_two_string_members()
    {
        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, String = "plain", OtherString = "plain" },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, String = "hello", OtherString = "x" },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 3, String = "world", OtherString = "y" });

        (await numbersWhere(q => q.Where(x => x.String == x.OtherString))).ShouldBe([1]);
        (await numbersWhere(q => q.Where(x => x.String != x.OtherString))).ShouldBe([2, 3]);
    }

    // Ported from: Marten Bugs/Bug_5941_string_members_after_select_many.cs::matches_linq_to_objects;
    // Polecat select_many_over_document_collections_tests.cs::string_elements;
    // Fisher select_many_over_document_collections.cs::string_elements
    [Fact]
    public async Task string_methods_over_flattened_string_elements()
    {
        var seed = await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, Tags = ["word10", "word11", "word2"] },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, Tags = ["word12", "other"] },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 3, Tags = [] });

        await ShouldMatchLinqToObjectsIgnoringOrderAsync(seed,
            q => q.SelectMany(x => x.Tags).Where(w => w.Length == 6), "length");
        await ShouldMatchLinqToObjectsIgnoringOrderAsync(seed,
            q => q.SelectMany(x => x.Tags).Where(w => w.ToUpper() == "WORD10"), "upper");
        await ShouldMatchLinqToObjectsIgnoringOrderAsync(seed,
            q => q.SelectMany(x => x.Tags).Where(w => w.StartsWith("word1")), "starts with");
    }
}
