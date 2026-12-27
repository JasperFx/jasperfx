#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using JasperFx.Events.Documents;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// Where-clause filtering (jasperfx#1473): comparison operators on every scalar member kind, bool members, enum
/// equality, nested member paths, nullable members, boolean logic and negation, captured and static values, membership
/// in a captured collection, modulo, <c>CompareTo</c> against zero and member-to-member comparisons.
/// </summary>
/// <remarks>
/// <para>
/// Every fact here replaces tests Marten, Polecat and Fisher kept in step by hand: Marten's
/// <c>Acceptance/where_clauses</c> oracle and its <c>Bug_*</c> regressions, Polecat's <c>basic_where_queries</c>,
/// <c>additional_linq_operator_tests</c> and <c>compare_to_operator_tests</c>, and Fisher's <c>where_clause_parsing</c>,
/// <c>nullable_negation_semantics</c> and <c>compare_to_comparisons</c>. The comment above each fact names its sources.
/// Most facts use LINQ to Objects as the oracle, as the stores' own ports did.
/// </para>
/// <para>
/// Two divergences are kept out of the unflagged facts: <c>!=</c> against a member holding null (gated on
/// <see cref="DocumentStorageComplianceFixture.LinqFollowsCSharpNullSemantics" />), and string case (the data here
/// never has two strings that differ only by case). The <c>IsOneOf</c> / <c>In</c> markers are each store's own
/// extension methods, so membership is pinned through <c>Contains</c> over a captured collection, which is what those
/// markers translate to.
/// </para>
/// </remarks>
public abstract partial class LinqWhereCompliance<TFixture> : LinqComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static readonly string[] Names =
        ["alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel"];

    /// <summary>
    /// Eight documents covering every scalar member kind. NullableNumber, NullableFlag and NullableDecimal hold nulls,
    /// so they only appear unflagged in predicates whose C# and SQL answers agree (<c>&gt;</c>, <c>== null</c>,
    /// <c>HasValue</c>).
    /// </summary>
    private static ComplianceLinqTarget[] theTargets() => Enumerable.Range(1, 8).Select(i => new ComplianceLinqTarget
    {
        Id = Guid.NewGuid(),
        Number = i,
        AnotherNumber = i * 3 % 5 + 2,
        Long = i * 1_000_000L,
        Double = i * 1.5,
        Decimal = i * 2.5m,
        Float = i * 0.5f,
        Flag = i % 3 != 0,
        Color = (ComplianceLinqColor)(i % 4),
        String = Names[i - 1],
        OtherString = i % 2 == 0 ? Names[i - 1] : "zulu",
        NullableNumber = i % 3 == 0 ? null : i * 10,
        NullableFlag = i % 3 == 0 ? null : i % 2 == 0,
        NullableDecimal = i % 4 == 0 ? null : i * 1.25m,
        OtherGuid = OrderedGuid(i),
        Inner = new ComplianceLinqInner
        {
            Number = i % 3, Long = i % 2, String = Names[8 - i], City = i <= 4 ? "oslo" : "rome"
        },
        NumberArray = [i, i * 2, 7 - i]
    }).ToArray();

    private static Guid OrderedGuid(int i) => LinqWherePredicates.OrderedGuid(i);

    private static TheoryData<string> namesOf(IEnumerable<string> keys)
    {
        var data = new TheoryData<string>();
        foreach (var key in keys) data.Add(key);
        return data;
    }

    /// <summary>
    /// Run <paramref name="predicate" /> against the store and against the seed, comparing the matched Numbers. Guards
    /// against a vacuous predicate: each one must select something and leave something out.
    /// </summary>
    private async Task whereShouldMatchAsync(IReadOnlyList<ComplianceLinqTarget> seed,
        Expression<Func<ComplianceLinqTarget, bool>> predicate, string name)
    {
        var expected = seed.AsQueryable().Where(predicate).Select(x => x.Number).OrderBy(x => x).ToList();
        expected.ShouldNotBeEmpty(name);
        expected.Count.ShouldBeLessThan(seed.Count, name);

        var actual = await QueryAsync<ComplianceLinqTarget, int>(q => q.Where(predicate).Select(x => x.Number));
        actual.OrderBy(x => x).ToList().ShouldBe(expected, name);
    }

    private async Task<int[]> numbersWhereAsync(Expression<Func<ComplianceLinqTarget, bool>> predicate)
    {
        var actual = await QueryAsync<ComplianceLinqTarget, int>(q => q.Where(predicate).Select(x => x.Number));
        return actual.OrderBy(x => x).ToArray();
    }

    public static TheoryData<string> ScalarPredicateNames => namesOf(LinqWherePredicates.Scalar().Keys);

    // Ported from: Marten Acceptance/where_clauses.cs::run_query (the Number/Long/Double/Decimal/Flag/Inner rows,
    // constant-on-left, captured values, negation, && and ||, member to member), number_filtering.cs::can_query_by_float,
    // deep_searches.cs::query_two_deep, Operators/negation_operator.cs, Operators/modulo_operator.cs (use_modulo,
    // use_modulo_operands_reversed), Bugs/Bug_1703_Equality_Not_Symmetric.cs, enum_usage.cs
    // (use_enum_values_with_jil_that_are_not_duplicated); Polecat basic_where_queries.cs (where_int_greater_than,
    // where_int_less_than_or_equal, where_long_comparison, where_double_comparison, where_decimal_comparison,
    // where_boolean_true/false/equals_true/equals_false, where_enum_comparison, where_nested_property,
    // where_and_condition, where_or_condition, where_with_closure_variable, where_string_equals), additional_linq_operator_tests.cs
    // (negating_predicate_with_and_operator, negating_predicate_with_or_operator, use_modulo, use_modulo_operands_reversed);
    // Fisher where_clause_parsing.cs (numeric_comparison_needs_no_cast, a_reversed_comparison_reverses_the_operator,
    // a_boolean_member_compares_against_the_integer_stored, an_enum_compares_against_its_stored_integer,
    // a_nested_member_resolves_through_the_json_path, compound_predicates_parenthesise_and_bind_correctly,
    // a_closure_variable_is_evaluated_when_the_query_is_built), querying_documents.cs::a_where_clause_filters,
    // decimal_comparisons.cs (greater/less/equality/inequality/inclusive bounds), float_comparisons.cs
    // (equality_against_a_float_literal_finds_the_row, every_operator_agrees_with_linq_to_objects),
    // decimal_arithmetic_in_predicates.cs (integral_modulo), member_to_member_comparisons.cs (int_*),
    // nullable_negation_semantics.cs (int_negated_*, int_nested_negation, modulo_not_equal).
    [Theory]
    [MemberData(nameof(ScalarPredicateNames))]
    public async Task where_on_a_scalar_member_matches_linq_to_objects(string name)
    {
        var seed = await SeedAsync(theTargets());
        await whereShouldMatchAsync(seed, LinqWherePredicates.Scalar()[name], name);
    }

    public static TheoryData<string> NullablePredicateNames => namesOf(LinqWherePredicates.Nullable().Keys);

    // Ported from: Marten Acceptance/nullable_types.cs (query_against_non_null, query_against_null_1/2/3/6,
    // query_against_not_null), where_clauses.cs (null == x.NullableNumber); Polecat additional_linq_operator_tests.cs
    // (query_against_non_null_nullable, query_nullable_equals_null, query_nullable_has_value,
    // query_nullable_not_has_value, query_nullable_boolean_not_has_value), clr_only_member_tests.cs
    // (has_value_compared_to_a_bool_is_a_null_check, has_value_alone_still_translates,
    // nullable_value_reads_the_stored_value); Fisher nullable_negation_semantics.cs (int_greater,
    // int_not_equal_null), decimal_comparisons.cs (a_nullable_decimal_compares_as_a_number_and_still_answers_null),
    // members_below_a_scalar.cs (nullable_value_is_the_member_itself_in_a_predicate).
    [Theory]
    [MemberData(nameof(NullablePredicateNames))]
    public async Task where_on_a_nullable_member_matches_linq_to_objects(string name)
    {
        var seed = await SeedAsync(theTargets());
        await whereShouldMatchAsync(seed, LinqWherePredicates.Nullable()[name], name);
    }

    public static TheoryData<string> CSharpNullPredicateNames => namesOf(LinqWherePredicates.CSharpNulls().Keys);

    // Ported from: Marten Acceptance/nullable_types.cs (query_against_nullable_bool_not_true,
    // query_against_nullable_bool_not_false), enum_usage.cs (use_nullable_enum_values_as_part_of_in_query,
    // ..._notin_query: a null in the membership list); Fisher
    // nullable_negation_semantics.cs::every_shape_agrees_with_linq_to_objects (bool_not_equal, int_not_equal,
    // decimal_not_equal, int_negated_equal, int_negated_greater, contains_with_a_null, negated_contains_with_a_null).
    // Polecat answers these with SQL's three-valued logic instead
    // (additional_linq_operator_tests.cs::query_nullable_boolean_not_true), hence the gate.
    [Theory]
    [MemberData(nameof(CSharpNullPredicateNames))]
    public async Task not_equal_and_negation_keep_null_rows_as_csharp_does(string name)
    {
        Require(theFixture.LinqFollowsCSharpNullSemantics,
            nameof(DocumentStorageComplianceFixture.LinqFollowsCSharpNullSemantics));

        var seed = await SeedAsync(theTargets());
        await whereShouldMatchAsync(seed, LinqWherePredicates.CSharpNulls()[name], name);
    }

    public static TheoryData<string> MembershipPredicateNames => namesOf(LinqWherePredicates.Membership().Keys);

    // Ported from: Marten Operators/is_one_of_operator.cs (can_query_against_integers/guids/strings, the _list and
    // _with_not_operator variants), where_clauses.cs (numbers.Contains(x.Number) over List and IList),
    // Bugs/Bug_449_IsOneOf_query_with_enum_types.cs, Bugs/Bug_2383_contains_in_where_clause.cs (can_query_through,
    // can_query_through_deeper), Bugs/Bug_enum_asstring_array_contains.cs (contains_array/list...); Polecat
    // linq_extensions.cs (is_one_of_with_params_array, is_one_of_with_list, in_extension, is_one_of_with_enum),
    // collection_querying.cs (names.Contains(x.Name)), enum_asstring_naming_policy_queries.cs
    // (contains_membership_matches...); Fisher where_clause_parsing.cs (a_collection_contains_becomes_an_in_clause,
    // a_contains_over_ids_converts_each_element), querying_documents.cs::an_in_clause_over_ids_matches,
    // marker_operators.cs::is_one_of_and_in, decimal_comparisons.cs (set_membership_over_decimals_matches),
    // float_comparisons.cs::is_one_of_and_contains_over_floats_match,
    // contains_over_many_values.cs::an_enum_array_contains_translates_on_every_target_framework,
    // nullable_negation_semantics.cs (negated_contains, negated_is_one_of, negated_string_is_one_of).
    [Theory]
    [MemberData(nameof(MembershipPredicateNames))]
    public async Task membership_in_a_captured_collection_matches_linq_to_objects(string name)
    {
        var seed = await SeedAsync(theTargets());
        await whereShouldMatchAsync(seed, LinqWherePredicates.Membership()[name], name);
    }

    // Ported from: Marten Bugs/Bug_enum_asstring_array_contains.cs::contains_empty_collection_on_AsString_enum_member_executes;
    // Polecat linq_extensions.cs::is_one_of_with_empty_list; Fisher
    // where_clause_parsing.cs::an_empty_collection_contains_matches_nothing_rather_than_failing (SQL text only there).
    [Fact]
    public async Task membership_in_an_empty_collection_matches_nothing()
    {
        await SeedAsync(theTargets());

        var noNumbers = new List<int>();
        var noColors = Array.Empty<ComplianceLinqColor>();
        var noNames = Array.Empty<string>();

        (await numbersWhereAsync(x => noNumbers.Contains(x.Number))).ShouldBeEmpty();
        (await numbersWhereAsync(x => noColors.Contains(x.Color))).ShouldBeEmpty();
        (await numbersWhereAsync(x => noNames.Contains(x.String))).ShouldBeEmpty();
        (await numbersWhereAsync(x => !noNumbers.Contains(x.Number))).Length.ShouldBe(8);
    }

    // Ported from: Polecat large_in_list_tests.cs (contains_over_three_thousand_ids,
    // a_large_list_with_no_matches_returns_nothing); Fisher contains_over_many_values.cs
    // (contains_over_more_values_than_sqlite_binds_returns_the_matches,
    // a_large_set_matches_what_a_small_one_matches_for_every_kind_of_value).
    [Fact]
    public async Task membership_in_a_large_collection_matches_what_a_small_one_does()
    {
        var seed = await SeedAsync(theTargets());

        var ids = Enumerable.Range(0, 3000).Select(_ => Guid.NewGuid()).ToList();
        ids.Insert(1234, seed[1].Id);
        ids.Insert(2345, seed[4].Id);
        (await numbersWhereAsync(x => ids.Contains(x.Id))).ShouldBe(new[] { 2, 5 });

        var numbers = Enumerable.Range(1000, 3000).Concat(new[] { 3, 7 }).ToArray();
        (await numbersWhereAsync(x => numbers.Contains(x.Number))).ShouldBe(new[] { 3, 7 });

        var strangers = Enumerable.Range(0, 3000).Select(_ => Guid.NewGuid()).ToArray();
        (await numbersWhereAsync(x => strangers.Contains(x.Id))).ShouldBeEmpty();
    }

    private static ComplianceLinqTarget[] theCompareToTargets() => Enumerable.Range(1, 20).Select(i =>
        new ComplianceLinqTarget
        {
            Id = Guid.NewGuid(),
            Number = i,
            Long = i * 1000L,
            Double = i * 1.5,
            Decimal = i * 2.5m,
            Float = i * 0.5f,
            String = $"name-{i:D2}",
            OtherGuid = OrderedGuid(i)
        }).ToArray();

    public static TheoryData<string> CompareToPredicateNames => namesOf(LinqWherePredicates.CompareTo().Keys);

    // Ported from: Marten Operators/compare_to_operator.cs (int/long/double/decimal/float_compare_to,
    // constant_receiver_compare_to_member, string_compare_to_still_works), Operators/string_compare_operator.cs
    // (string_compare_to_works), Operators/guid_compare_operator.cs::guid_compare_to_works; Polecat
    // compare_to_operator_tests.cs (int_compare_to_with_every_operator, the_other_primitives, string_compare_to,
    // guid_compare_to, the_call_can_sit_on_either_side_of_the_operator, the_document_can_sit_on_either_side_of_the_call,
    // compare_to_composes_with_other_predicates); Fisher compare_to_comparisons.cs (the same names). The twenty-row
    // seed is the one Polecat and Fisher share.
    [Theory]
    [MemberData(nameof(CompareToPredicateNames))]
    public async Task compare_to_against_zero_matches_linq_to_objects(string name)
    {
        var seed = await SeedAsync(theCompareToTargets());
        await whereShouldMatchAsync(seed, LinqWherePredicates.CompareTo()[name], name);
    }

    // Ported from: Marten Operators/compare_to_operator.cs::compare_to_against_non_zero_throws; Polecat
    // compare_to_operator_tests.cs and Fisher compare_to_comparisons.cs::compare_to_against_anything_but_zero_is_refused.
    [Fact]
    public async Task compare_to_against_anything_but_zero_is_refused()
    {
        await SeedAsync(theCompareToTargets());

        var one = 1;
        await ShouldBeRefusedAsync<ComplianceLinqTarget, int>(q =>
            q.Where(x => x.Number.CompareTo(10) > 1).Select(x => x.Number));
        await ShouldBeRefusedAsync<ComplianceLinqTarget, int>(q =>
            q.Where(x => x.Number.CompareTo(10) == -1).Select(x => x.Number));
        await ShouldBeRefusedAsync<ComplianceLinqTarget, int>(q =>
            q.Where(x => one < x.Number.CompareTo(10)).Select(x => x.Number));
    }

    // Ported from: Polecat compare_to_operator_tests.cs::compare_to_used_as_a_value_is_refused; Fisher
    // compare_to_comparisons.cs::compare_to_used_as_a_value_is_refused.
    [Fact]
    public async Task compare_to_used_as_a_value_is_refused()
    {
        await SeedAsync(theCompareToTargets());

        await ShouldBeRefusedAsync<ComplianceLinqTarget, int>(q =>
            q.Where(x => x.Number.CompareTo(10) + 1 > 0).Select(x => x.Number));
    }

    // Ported from: Marten Acceptance/chained_where_clauses.cs (two_where_clauses, three_where_clauses); Polecat
    // basic_where_queries.cs::chained_where_clauses; Fisher querying_documents.cs::stacked_where_clauses_are_anded.
    [Fact]
    public async Task chained_where_clauses_are_anded()
    {
        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), AnotherNumber = 1, Number = 1, String = "foo", Long = 5 },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), AnotherNumber = 2, Number = 2, String = "foo", Long = 5 },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), AnotherNumber = 3, Number = 1, String = "bar", Long = 5 },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), AnotherNumber = 4, Number = 1, String = "foo", Long = 6 },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), AnotherNumber = 5, Number = 2, String = "bar", Long = 5 });

        var two = await QueryAsync<ComplianceLinqTarget, int>(q =>
            q.Where(x => x.Number == 1).Where(x => x.String == "foo").Select(x => x.AnotherNumber));
        two.OrderBy(x => x).ShouldBe(new[] { 1, 4 });

        var three = await QueryAsync<ComplianceLinqTarget, int>(q =>
            q.Where(x => x.Number == 1).Where(x => x.String == "foo").Where(x => x.Long == 5)
                .Select(x => x.AnotherNumber));
        three.ShouldBe(new[] { 1 });
    }

    // Ported from: Marten Operators/negation_operator.cs
    // (negating_predicate_with_an_and_operator_results_in_a_correct_query, ..._or_operator...); Polecat
    // additional_linq_operator_tests.cs (negating_predicate_with_and_operator, negating_predicate_with_or_operator);
    // Fisher nullable_negation_semantics.cs (int_negated_and, int_negated_or).
    [Fact]
    public async Task negating_a_compound_predicate()
    {
        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), String = "tony", Number = 10 },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), String = "mark", Number = 20 },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), String = "steve", Number = 10 },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), String = "leeroy", Number = 20 });

        var notAnd = await QueryAsync<ComplianceLinqTarget, string>(q =>
            q.Where(x => !(x.String == "tony" && x.Number == 10)).Select(x => x.String));
        notAnd.OrderBy(x => x, StringComparer.Ordinal).ShouldBe(new[] { "leeroy", "mark", "steve" });

        var notOr = await QueryAsync<ComplianceLinqTarget, string>(q =>
            q.Where(x => !(x.String == "tony" || x.Number == 10)).Select(x => x.String));
        notOr.OrderBy(x => x, StringComparer.Ordinal).ShouldBe(new[] { "leeroy", "mark" });
    }

    // Ported from: Marten Acceptance/nested_boolean_logic.cs::TestModalOrQuery,
    // Bugs/Bug_3035_crazy_nested_boolean_conditions.cs; Fisher
    // where_clause_parsing.cs::or_nested_under_and_keeps_its_grouping.
    [Fact]
    public async Task an_or_nested_under_an_and_keeps_its_grouping()
    {
        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, Flag = true, String = "frodo" },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, Flag = false, String = "samwise" },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 3, Flag = false, String = "merry" },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 4, Flag = true, String = "pippin" });

        (await numbersWhereAsync(x => x.Flag && (x.String == "frodo" || x.String == "samwise"))).ShouldBe(new[] { 1 });
        (await numbersWhereAsync(x => (x.Flag && x.String == "frodo") || x.String == "samwise")).ShouldBe(new[] { 1, 2 });
        (await numbersWhereAsync(x => x.Flag && !(x.String == "frodo" || x.String == "merry"))).ShouldBe(new[] { 4 });
    }

    // Ported from: Marten Acceptance/where_clauses.cs (Inner == null, Inner != null),
    // Bugs/Bug_503_query_on_null_complex_object.cs::should_not_blow_up_when_querying_for_null_object,
    // null_or_not_null_querying.cs::CanQueryNullNotNullAtArbitraryDepth; Polecat
    // object_valued_member_tests.cs::an_object_is_null_only_when_it_is_null.
    [Fact]
    public async Task a_nested_object_is_null_only_when_it_is_null()
    {
        await SeedAsync(
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 1, Inner = new ComplianceLinqInner { Number = 5, City = "oslo" }
            },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, Inner = new ComplianceLinqInner() },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 3, Inner = null });

        (await numbersWhereAsync(x => x.Inner == null)).ShouldBe(new[] { 3 });
        (await numbersWhereAsync(x => x.Inner != null)).ShouldBe(new[] { 1, 2 });
        (await numbersWhereAsync(x => !(x.Inner == null))).ShouldBe(new[] { 1, 2 });
        (await numbersWhereAsync(x => x.Inner != null && x.Inner.Number == 5)).ShouldBe(new[] { 1 });
    }

    // Ported from: Marten Bugs/Bug_5361_enum_compared_to_a_variable.cs::queries_an_enum_against_a_captured_variable;
    // Fisher nullable_negation_semantics.cs (enum_not_equal, enum_negated_equal over a captured value). Equality only:
    // an enum range depends on how the enum is stored, and Fisher refuses one stored as a string.
    [Fact]
    public async Task an_enum_compares_against_a_captured_variable()
    {
        await SeedAsync(theTargets());

        var blue = ComplianceLinqColor.Blue;
        ComplianceLinqColor? maybeBlue = ComplianceLinqColor.Blue;

        (await numbersWhereAsync(x => x.Color == blue)).ShouldBe(new[] { 2, 6 });
        (await numbersWhereAsync(x => x.Color != blue)).ShouldBe(new[] { 1, 3, 4, 5, 7, 8 });
        (await numbersWhereAsync(x => !(x.Color == blue))).ShouldBe(new[] { 1, 3, 4, 5, 7, 8 });
        (await numbersWhereAsync(x => x.Color == maybeBlue)).ShouldBe(new[] { 2, 6 });
        (await numbersWhereAsync(x => blue == x.Color)).ShouldBe(new[] { 2, 6 });
    }

    // Ported from: Marten Bugs/captured_nullable_members_in_where.cs (query_with_an_empty_captured_nullable,
    // query_with_a_populated_captured_nullable); Polecat clr_only_member_tests.cs
    // (an_empty_captured_nullable_answers_the_guard_before_the_query_runs,
    // a_populated_captured_nullable_reaches_the_right_hand_side).
    [Fact]
    public async Task a_captured_nullable_guard_is_decided_before_the_query_runs()
    {
        await SeedAsync(theTargets());

        int? empty = null;
        (await numbersWhereAsync(x => !empty.HasValue || x.Number != empty)).Length.ShouldBe(8);

        int? three = 3;
        (await numbersWhereAsync(x => !three.HasValue || x.Number != three.Value))
            .ShouldBe(new[] { 1, 2, 4, 5, 6, 7, 8 });
    }

    public static TheoryData<string> StaticPredicateNames => namesOf(new LinqWhereStaticPredicates().All().Keys);

    // Ported from: Marten Bugs/Bug_5943_static_members_inside_predicates.cs::where_matches_linq_to_objects; Polecat
    // static_member_predicate_tests.cs::static_predicate_matches_linq_to_objects (the same predicate dictionary);
    // Fisher closed_values_in_queries.cs (arithmetic_over_a_static_member_is_a_constant,
    // arithmetic_mixing_a_static_member_and_a_document_member). The Any(...) shapes Polecat refuses, and the
    // document-dictionary shapes, are left out.
    [Theory]
    [MemberData(nameof(StaticPredicateNames))]
    public async Task static_members_in_a_predicate_are_constants(string name)
    {
        var seed = await SeedAsync(theTargets());
        await whereShouldMatchAsync(seed, new LinqWhereStaticPredicates().All()[name], name);
    }

    // Ported from: Marten Bugs/Bug_5943_static_members_inside_predicates.cs::the_static_value_is_read_on_every_execution;
    // Polecat static_member_predicate_tests.cs::the_static_value_is_read_on_every_execution.
    [Fact]
    public async Task a_static_value_is_read_again_on_every_execution()
    {
        await SeedAsync(theTargets());

        var original = ComplianceLinqWhereStatics.Reread[1][0];
        try
        {
            (await numbersWhereAsync(x => x.Number == ComplianceLinqWhereStatics.Reread[1][0])).ShouldBe(new[] { 3 });

            ComplianceLinqWhereStatics.Reread[1][0] = 5;

            (await numbersWhereAsync(x => x.Number == ComplianceLinqWhereStatics.Reread[1][0])).ShouldBe(new[] { 5 });
        }
        finally
        {
            ComplianceLinqWhereStatics.Reread[1][0] = original;
        }
    }

    // Ported from: Polecat chained_string_method_tests.cs::comparing_two_members (x.Text == x.Other, !=); Fisher
    // member_to_member_comparisons.cs (string_equal, string_not_equal). Neither member is ever null.
    [Fact]
    public async Task string_members_compare_to_each_other()
    {
        var seed = await SeedAsync(theTargets());

        await whereShouldMatchAsync(seed, x => x.String == x.OtherString, "string_equal");
        await whereShouldMatchAsync(seed, x => x.String != x.OtherString, "string_not_equal");
    }

    // Ported from: Marten Acceptance/where_clauses.cs::run_query (x.Number.Equals(3), !x.Number.Equals(3),
    // x.Flag.Equals(true/false)); Polecat additional_linq_operator_tests.cs (equals_method_on_int,
    // equals_method_on_guid, equals_method_with_and_combination).
    [Fact]
    public async Task the_equals_method_compares_like_the_operator()
    {
        var seed = await SeedAsync(theTargets());
        var id = seed[3].Id;

        (await numbersWhereAsync(x => x.Number.Equals(3))).ShouldBe(new[] { 3 });
        (await numbersWhereAsync(x => !x.Number.Equals(3))).ShouldBe(new[] { 1, 2, 4, 5, 6, 7, 8 });
        (await numbersWhereAsync(x => x.Id.Equals(id))).ShouldBe(new[] { 4 });
        (await numbersWhereAsync(x => x.Number.Equals(4) && x.Flag.Equals(true))).ShouldBe(new[] { 4 });
        (await numbersWhereAsync(x => x.Flag.Equals(false))).ShouldBe(new[] { 3, 6 });
    }
}

/// <summary>
/// The predicate dictionaries <see cref="LinqWhereCompliance{TFixture}" /> runs against LINQ to Objects, kept outside
/// the generic suite so each is defined once, with the keys the theories enumerate.
/// </summary>
internal static class LinqWherePredicates
{
    /// <summary>
    /// A Guid that differs from its neighbours only in its last byte, which .NET, PostgreSQL and SQL Server all order the
    /// same way (Polecat's <c>compare_to_operator_tests.OrderedGuid</c>).
    /// </summary>
    public static Guid OrderedGuid(int i) => new(0, 0, 0, new byte[] { 0, 0, 0, 0, 0, 0, 0, (byte)i });

    /// <summary>Predicates over members that are never null in the seed.</summary>
    public static Dictionary<string, Expression<Func<ComplianceLinqTarget, bool>>> Scalar()
    {
        var num = 3;
        var cutoff = 4_000_000L;
        var price = 10m;
        var city = "oslo";

        return new()
        {
            // int
            ["int_equal"] = x => x.Number == 3,
            ["int_not_equal"] = x => x.Number != 3,
            ["int_greater"] = x => x.Number > 3,
            ["int_less"] = x => x.Number < 3,
            ["int_greater_or_equal"] = x => x.Number >= 3,
            ["int_less_or_equal"] = x => x.Number <= 3,

            // a constant on the left reverses the operator
            ["constant_equal_on_left"] = x => 2 == x.Number,
            ["constant_less_on_left"] = x => 3 < x.Number,
            ["constant_greater_or_equal_on_left"] = x => 5 >= x.Number,

            // captured values, on either side
            ["captured_equal"] = x => x.Number == num,
            ["captured_on_left"] = x => num == x.Number,
            ["captured_greater"] = x => x.Long > cutoff,

            // long, double, decimal, float
            ["long_equal"] = x => x.Long == 3_000_000L,
            ["long_greater_or_equal"] = x => x.Long >= 2_000_000L,
            ["long_not_equal"] = x => x.Long != 2_000_000L,
            ["double_greater_or_equal"] = x => x.Double >= 9.0,
            ["double_less"] = x => x.Double < 4.5,
            ["double_equal"] = x => x.Double == 6.0,
            ["decimal_greater"] = x => x.Decimal > price,
            ["decimal_less"] = x => x.Decimal < price,
            ["decimal_equal"] = x => x.Decimal == 12.5m,
            ["decimal_not_equal"] = x => x.Decimal != 12.5m,
            ["decimal_inclusive_bounds"] = x => x.Decimal >= 10m && x.Decimal <= 15m,
            ["float_equal"] = x => x.Float == 1.5f,
            ["float_greater"] = x => x.Float > 2.0f,

            // bool members, bare and compared
            ["bool_bare"] = x => x.Flag,
            ["bool_negated"] = x => !x.Flag,
            ["bool_equals_true"] = x => x.Flag == true,
            ["bool_equals_false"] = x => x.Flag == false,

            // enums, equality only
            ["enum_equal"] = x => x.Color == ComplianceLinqColor.Green,
            ["enum_not_equal"] = x => x.Color != ComplianceLinqColor.Green,

            // nested member paths
            ["nested_int_equal"] = x => x.Inner!.Number == 2,
            ["nested_string_equal"] = x => x.Inner!.City == city,
            ["nested_and_top_level"] = x => x.Inner!.Number == 1 && x.Number > 3,

            // && and ||
            ["and"] = x => x.Number > 2 && x.Flag,
            ["or"] = x => x.Number == 1 || x.String == "hotel",
            ["and_or_grouped"] = x => (x.Number < 3 || x.Number > 6) && x.Flag,

            // negation
            ["negated_equal"] = x => !(x.Number == 3),
            ["negated_greater"] = x => !(x.Number > 3),
            ["negated_less_or_equal"] = x => !(x.Number <= 3),
            ["negated_not_equal"] = x => !(x.Number != 3),
            ["negated_and"] = x => !(x.Number > 2 && x.Flag),
            ["negated_or"] = x => !(x.Number == 1 || x.Flag),
            ["nested_negation"] = x => !(!(x.Number > 4) || x.Number == 7),

            // modulo, either way round
            ["modulo"] = x => x.Number % 2 == 0 && x.Number < 6,
            ["modulo_reversed"] = x => 0 == x.Number % 2,
            ["modulo_not_equal"] = x => x.Number % 3 != 0,

            // member to member
            ["member_equal_member"] = x => x.Number == x.AnotherNumber,
            ["member_less_member"] = x => x.Number < x.AnotherNumber,
            ["member_greater_member"] = x => x.Number > x.AnotherNumber,
            ["member_less_or_equal_member"] = x => x.Number <= x.AnotherNumber,
            ["member_greater_or_equal_member"] = x => x.Number >= x.AnotherNumber,

            // strings, with no case collisions in the data
            ["string_equal"] = x => x.String == "charlie",
            ["string_not_equal"] = x => x.String != "charlie"
        };
    }

    /// <summary>Predicates over the nullable members whose C# and SQL answers agree.</summary>
    public static Dictionary<string, Expression<Func<ComplianceLinqTarget, bool>>> Nullable() => new()
    {
        ["nullable_greater_excludes_nulls"] = x => x.NullableNumber > 15,
        ["nullable_less_or_equal_excludes_nulls"] = x => x.NullableNumber <= 40,
        ["nullable_equal_value"] = x => x.NullableNumber == 20,
        ["nullable_equals_null"] = x => x.NullableNumber == null,
        ["null_equals_nullable"] = x => null == x.NullableNumber,
        ["nullable_not_equal_null"] = x => x.NullableNumber != null,
        ["has_value"] = x => x.NullableNumber.HasValue,
        ["not_has_value"] = x => !x.NullableNumber.HasValue,
        ["has_value_equals_false"] = x => x.NullableNumber.HasValue == false,
        ["false_equals_has_value"] = x => false == x.NullableNumber.HasValue,
        ["has_value_not_equal_true"] = x => x.NullableNumber.HasValue != true,
        ["has_value_equals_true"] = x => x.NullableNumber.HasValue == true,
        ["has_value_and_value"] = x => x.NullableNumber.HasValue && x.NullableNumber.Value > 30,
        ["nullable_bool_not_has_value"] = x => !x.NullableFlag.HasValue,
        ["nullable_bool_equals_true"] = x => x.NullableFlag == true,
        ["nullable_decimal_greater"] = x => x.NullableDecimal > 4m,
        ["nullable_decimal_equals_null"] = x => x.NullableDecimal == null
    };

    /// <summary>Predicates whose answer depends on keeping the null rows, as C# does.</summary>
    public static Dictionary<string, Expression<Func<ComplianceLinqTarget, bool>>> CSharpNulls()
    {
        var wanted = new int?[] { null, 20 };

        return new()
        {
            ["nullable_bool_not_true"] = x => x.NullableFlag != true,
            ["nullable_bool_not_false"] = x => x.NullableFlag != false,
            ["nullable_int_not_equal"] = x => x.NullableNumber != 20,
            ["nullable_int_negated_equal"] = x => !(x.NullableNumber == 20),
            ["nullable_int_negated_greater"] = x => !(x.NullableNumber > 15),
            ["nullable_decimal_not_equal"] = x => x.NullableDecimal != 2.5m,
            ["null_in_membership_list"] = x => wanted.Contains(x.NullableNumber),
            ["null_in_negated_membership_list"] = x => !wanted.Contains(x.NullableNumber)
        };
    }

    /// <summary>Membership in a captured collection, which every store's IsOneOf / In marker translates to.</summary>
    public static Dictionary<string, Expression<Func<ComplianceLinqTarget, bool>>> Membership()
    {
        var numberArray = new[] { 2, 4, 7 };
        var numberList = new List<int> { 2, 4, 7 };
        IList<int> numberIList = new List<int> { 1, 8 };
        IEnumerable<int> numberEnumerable = new List<int> { 3, 5 };
        var strings = new[] { "alpha", "echo" };
        var stringList = new List<string> { "bravo" };
        var colors = new[] { ComplianceLinqColor.Blue, ComplianceLinqColor.Red };
        var decimals = new[] { 5m, 12.5m };
        var floats = new[] { 1.0f, 2.5f };
        var nestedNumbers = new[] { 0, 2 };
        var guids = new[]
        {
            OrderedGuid(3),
            OrderedGuid(6)
        };

        return new()
        {
            ["int_array"] = x => numberArray.Contains(x.Number),
            ["int_list"] = x => numberList.Contains(x.Number),
            ["int_ilist"] = x => numberIList.Contains(x.Number),
            ["int_enumerable"] = x => numberEnumerable.Contains(x.Number),
            ["negated_int_array"] = x => !numberArray.Contains(x.Number),
            ["string_array"] = x => strings.Contains(x.String),
            ["string_list"] = x => stringList.Contains(x.String),
            ["negated_string_array"] = x => !strings.Contains(x.String),
            ["enum_array"] = x => colors.Contains(x.Color),
            ["negated_enum_array"] = x => !colors.Contains(x.Color),
            ["decimal_array"] = x => decimals.Contains(x.Decimal),
            ["float_array"] = x => floats.Contains(x.Float),
            ["guid_array"] = x => guids.Contains(x.OtherGuid),
            ["nested_member"] = x => nestedNumbers.Contains(x.Inner!.Number),
            ["membership_and_comparison"] = x => numberList.Contains(x.Number) && x.Flag
        };
    }

    /// <summary>The CompareTo shapes Marten, Polecat and Fisher all pin over the same twenty-row seed.</summary>
    public static Dictionary<string, Expression<Func<ComplianceLinqTarget, bool>>> CompareTo()
    {
        var pivot = OrderedGuid(15);

        return new()
        {
            ["int_greater"] = x => x.Number.CompareTo(10) > 0,
            ["int_greater_or_equal"] = x => x.Number.CompareTo(10) >= 0,
            ["int_less"] = x => x.Number.CompareTo(10) < 0,
            ["int_less_or_equal"] = x => x.Number.CompareTo(10) <= 0,
            ["int_equal"] = x => x.Number.CompareTo(10) == 0,
            ["int_not_equal"] = x => x.Number.CompareTo(10) != 0,
            ["long"] = x => x.Long.CompareTo(7000L) >= 0,
            ["double"] = x => x.Double.CompareTo(15.0) < 0,
            ["decimal"] = x => x.Decimal.CompareTo(25.0m) > 0,
            ["float"] = x => x.Float.CompareTo(5.0f) < 0,
            ["string_greater"] = x => x.String.CompareTo("name-10") > 0,
            ["string_less_or_equal"] = x => x.String.CompareTo("name-10") <= 0,
            ["string_equal"] = x => x.String.CompareTo("name-10") == 0,
            ["guid_less"] = x => x.OtherGuid.CompareTo(pivot) < 0,
            ["guid_greater_or_equal"] = x => x.OtherGuid.CompareTo(pivot) >= 0,
            ["zero_on_the_left"] = x => 0 < x.Number.CompareTo(10),
            ["zero_on_the_left_or_equal"] = x => 0 >= x.Number.CompareTo(10),
            ["zero_on_the_left_string"] = x => 0 == x.String.CompareTo("name-04"),
            ["constant_receiver"] = x => 10.CompareTo(x.Number) > 0,
            ["constant_receiver_string"] = x => "name-10".CompareTo(x.String) <= 0,
            ["constant_receiver_guid"] = x => pivot.CompareTo(x.OtherGuid) > 0,
            ["constant_receiver_zero_on_the_left"] = x => 0 > 10.CompareTo(x.Number),
            ["composed_with_and"] = x => x.Number.CompareTo(5) > 0 && x.Number.CompareTo(15) < 0,
            ["composed_with_negation_and_or"] = x =>
                !(x.Number.CompareTo(5) > 0) || x.String.CompareTo("name-19") >= 0
        };
    }
}

/// <summary>
/// The static values <see cref="LinqWhereStaticPredicates" /> reads (marten#5943). Every one is a constant as far as
/// the query is concerned: the store has to read its value on the client rather than translate it.
/// </summary>
public static class ComplianceLinqWhereStatics
{
    public const int Constant = 3;
    public const string ConstantName = "charlie";

    public static int Field = 3;
    public static readonly int ReadonlyField = 3;
    public static int Property { get; set; } = 3;
    public static string Name = "charlie";

    public static int[] Array = [1, 2, 3, 4];
    public static int[][] Jagged = [[1, 2], [3, 4]];
    public static int[,] Matrix = { { 1, 2 }, { 3, 4 } };
    public static string[] Names = ["alpha", "bravo", "charlie"];
    public static List<int> List = [1, 2, 3, 4];
    public static IList<int> InterfaceList = new List<int> { 1, 2, 3, 4 };
    public static Dictionary<string, int> Dictionary = new() { ["three"] = 3, ["one"] = 1 };
    public static IReadOnlyDictionary<int, string> NamesByNumber = new Dictionary<int, string> { [3] = "charlie" };

    public static ComplianceLinqWhereStaticConfig Config = new()
    {
        Limit = 3, Values = [1, 2, 3], Inner = new ComplianceLinqWhereStaticConfig { Limit = 2, Values = [5, 2] }
    };

    public static ComplianceLinqWhereStaticConfig ConfigProperty { get; } = new() { Limit = 3, Values = [3, 1] };

    public static List<ComplianceLinqWhereStaticConfig> Configs =
        [new() { Limit = 1 }, new() { Limit = 3, Values = [2, 4] }];

    public static int One = 1;

    /// <summary>Mutated by the re-read fact only, so no other fact races it.</summary>
    public static int[][] Reread = [[1, 2], [3, 4]];
}

/// <summary>A value <see cref="ComplianceLinqWhereStatics" /> holds members and arrays of.</summary>
public class ComplianceLinqWhereStaticConfig
{
    public int Limit { get; set; }

    public int[] Values { get; set; } = [];

    public ComplianceLinqWhereStaticConfig? Inner { get; set; }
}

/// <summary>
/// marten#5943's predicate dictionary, which Marten and Polecat share verbatim, over <see cref="ComplianceLinqTarget" />.
/// </summary>
internal class LinqWhereStaticPredicates
{
    // Instance fields reach the predicate as Member(Constant(this), ...), the shape of a captured local: controls.
    private readonly int[][] _jagged = [[1, 2], [3, 4]];
    private readonly List<int> _list = [1, 2, 3, 4];
    private readonly ComplianceLinqWhereStaticConfig _config = new() { Limit = 3, Values = [1, 2, 3] };

    public Dictionary<string, Expression<Func<ComplianceLinqTarget, bool>>> All()
    {
        var localJagged = new[] { new[] { 1, 2 }, new[] { 3, 4 } };
        var localValue = ComplianceLinqWhereStatics.Jagged[1][0];

        return new()
        {
            // the issue
            ["static_jagged_not_equal"] = x => x.Number != ComplianceLinqWhereStatics.Jagged[1][0],
            ["static_jagged_equal"] = x => x.Number == ComplianceLinqWhereStatics.Jagged[1][0],
            ["static_jagged_on_left"] = x => ComplianceLinqWhereStatics.Jagged[1][0] < x.Number,
            ["static_jagged_greater"] = x => x.Number > ComplianceLinqWhereStatics.Jagged[0][1],

            // plain static members
            ["static_field"] = x => x.Number == ComplianceLinqWhereStatics.Field,
            ["static_readonly_field"] = x => x.Number == ComplianceLinqWhereStatics.ReadonlyField,
            ["static_property"] = x => x.Number >= ComplianceLinqWhereStatics.Property,
            ["constant"] = x => x.Number == ComplianceLinqWhereStatics.Constant,
            ["constant_string"] = x => x.String == ComplianceLinqWhereStatics.ConstantName,
            ["static_string"] = x => x.String != ComplianceLinqWhereStatics.Name,

            // indexing into a static
            ["static_array"] = x => x.Number == ComplianceLinqWhereStatics.Array[2],
            ["static_array_length"] = x => x.Number == ComplianceLinqWhereStatics.Array.Length,
            ["static_string_array"] = x => x.String == ComplianceLinqWhereStatics.Names[2],
            ["static_matrix"] = x => x.Number == ComplianceLinqWhereStatics.Matrix[1, 0],
            ["static_list"] = x => x.Number == ComplianceLinqWhereStatics.List[2],
            ["static_interface_list"] = x => x.Number < ComplianceLinqWhereStatics.InterfaceList[2],
            ["static_list_count"] = x => x.Number == ComplianceLinqWhereStatics.List.Count,
            ["static_dictionary"] = x => x.Number == ComplianceLinqWhereStatics.Dictionary["three"],
            ["static_readonly_dictionary"] = x => x.String == ComplianceLinqWhereStatics.NamesByNumber[3],
            ["static_list_element_member"] = x => x.Number == ComplianceLinqWhereStatics.Configs[1].Limit,

            // members of static members
            ["static_member_of_static"] = x => x.Number == ComplianceLinqWhereStatics.Config.Limit,
            ["static_member_of_static_property"] = x => x.Number == ComplianceLinqWhereStatics.ConfigProperty.Limit,
            ["static_nested_member"] = x => x.Number == ComplianceLinqWhereStatics.Config.Inner!.Limit,
            ["static_member_array"] = x => x.Number == ComplianceLinqWhereStatics.Config.Values[2],
            ["static_nested_member_array"] = x => x.Number == ComplianceLinqWhereStatics.Config.Inner!.Values[1],

            // a static in an index or in arithmetic
            ["static_index_into_static"] = x =>
                x.Number == ComplianceLinqWhereStatics.Array[ComplianceLinqWhereStatics.One],
            ["static_jagged_by_static_index"] = x =>
                x.Number == ComplianceLinqWhereStatics.Jagged[ComplianceLinqWhereStatics.One][0],
            ["static_arithmetic"] = x => x.Number == ComplianceLinqWhereStatics.Jagged[1][0] + 1,

            // a static locates a member of the document
            ["document_array_by_static_index"] = x => x.NumberArray[ComplianceLinqWhereStatics.One] == 4,
            ["document_array_against_static"] = x => x.NumberArray[0] == ComplianceLinqWhereStatics.Jagged[1][0],

            // a static collection searched for a document member, or decided on the client
            ["static_jagged_row_contains"] = x => ComplianceLinqWhereStatics.Jagged[1].Contains(x.Number),
            ["static_list_element_contains"] = x =>
                ComplianceLinqWhereStatics.Configs[1].Values.Contains(x.Number) || x.Number == 6,
            ["static_closed_contains_and_member"] = x => ComplianceLinqWhereStatics.List.Contains(3) && x.Number > 4,
            ["static_closed_contains_or_member"] = x => ComplianceLinqWhereStatics.List.Contains(99) || x.Number == 2,
            ["not_static_closed_contains"] = x => !ComplianceLinqWhereStatics.Names.Contains("zero") && x.Number < 3,

            // combined
            ["static_and_static"] = x =>
                x.Number >= ComplianceLinqWhereStatics.Jagged[0][1] && x.Number <= ComplianceLinqWhereStatics.List[3],
            ["static_or_static"] = x =>
                x.Number == ComplianceLinqWhereStatics.Jagged[0][0] || x.String == ComplianceLinqWhereStatics.Names[2],
            ["not_static"] = x => !(x.Number == ComplianceLinqWhereStatics.Jagged[1][0]),

            // controls: captured locals and instance fields
            ["local_value"] = x => x.Number != localValue,
            ["local_jagged"] = x => x.Number == localJagged[1][0],
            ["instance_jagged"] = x => x.Number == _jagged[1][0],
            ["instance_list"] = x => x.Number == _list[2],
            ["instance_member"] = x => x.Number == _config.Values[2]
        };
    }
}
