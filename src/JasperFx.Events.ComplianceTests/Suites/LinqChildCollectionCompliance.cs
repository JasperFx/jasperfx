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
/// LINQ over the collections a document carries (jasperfx#1473): <c>Contains</c> on a member collection, the
/// <c>Count</c> property, <c>Any</c> / <c>All</c> / <c>Count()</c> with and without a predicate, collection predicates
/// two levels down, and indexing into arrays and lists (marten#5949).
/// </summary>
/// <remarks>
/// <para>
/// <c>Contains</c>, the <c>Count</c> property and indexing run on every store. The collection operators run behind
/// <see cref="DocumentStorageComplianceFixture.SupportsChildCollectionOperators" />, because Polecat refuses <c>Any</c>,
/// <c>All</c> and the <c>Count()</c> method on a child collection.
/// </para>
/// <para>
/// An index past the end of an array matches nothing in all three stores, but LINQ to Objects throws
/// <see cref="IndexOutOfRangeException" /> there, so those facts sit behind
/// <see cref="DocumentStorageComplianceFixture.ReadsAnIndexPastTheEndAsMissing" /> and the reference store skips them.
/// Ordering by an index past the end puts the missing values last in Marten and first in Fisher and Polecat; the one
/// fact that orders such rows asks the fixture where they go
/// (<see cref="DocumentStorageComplianceFixture.MissingArrayElementsSort" />), and every other ordering fact orders only
/// rows that have the element (jasperfx#1523). Every collection here is seeded non-null for the same reason:
/// <c>x.Children.Any()</c> over a null collection throws in LINQ to Objects.
/// </para>
/// </remarks>
public abstract class LinqChildCollectionCompliance<TFixture> : LinqComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private void requireCollectionOperators()
        => Require(theFixture.SupportsChildCollectionOperators,
            nameof(DocumentStorageComplianceFixture.SupportsChildCollectionOperators));

    private Task<IReadOnlyList<ComplianceLinqTarget>> theThreeCollectionsAsync()
    {
        return SeedAsync(
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 1, String = "x", Tags = ["a", "b", "c"], NumberArray = [1, 2, 3],
                NumberList = [1, 2, 3]
            },
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 2, String = "y", Tags = ["c", "d", "e"], NumberArray = [3, 4, 5],
                NumberList = [3, 4, 5]
            },
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 3, String = "x", Tags = ["d", "e", "f"], NumberArray = [5, 6, 7],
                NumberList = [5, 6, 7, 8]
            });
    }

    private async Task<List<int>> numbersWhereAsync(Expression<Func<ComplianceLinqTarget, bool>> predicate)
    {
        var numbers = await QueryAsync<ComplianceLinqTarget, int>(q => q.Where(predicate).Select(x => x.Number));
        return numbers.OrderBy(x => x).ToList();
    }

    // Ported from: Marten ChildCollections/query_against_child_collections.cs::query_against_string_array,
    // query_against_number_array, query_against_number_list; Polecat collection_querying.cs::collection_contains_string,
    // collection_contains_no_match; Fisher child_collections.cs::contains_on_a_scalar_collection_is_a_correlated_exists,
    // contains_on_an_int_array
    [Fact]
    public async Task contains_on_a_scalar_collection_member()
    {
        await theThreeCollectionsAsync();

        (await numbersWhereAsync(x => x.Tags.Contains("c"))).ShouldBe(new[] { 1, 2 });
        (await numbersWhereAsync(x => x.NumberArray.Contains(3))).ShouldBe(new[] { 1, 2 });
        (await numbersWhereAsync(x => x.NumberList.Contains(5))).ShouldBe(new[] { 2, 3 });
        (await numbersWhereAsync(x => x.Tags.Contains("zz"))).ShouldBeEmpty();
    }

    // Ported from: Polecat collection_querying.cs::collection_contains_combined_with_other_where; Marten
    // query_against_child_collections.cs::query_against_number_list_with_count_property_and_other_operators;
    // Fisher child_collections.cs::contains_on_a_scalar_collection_is_a_correlated_exists
    [Fact]
    public async Task contains_on_a_collection_member_combines_with_another_predicate()
    {
        await theThreeCollectionsAsync();

        (await numbersWhereAsync(x => x.Tags.Contains("c") && x.String == "x")).ShouldBe(new[] { 1 });
        (await numbersWhereAsync(x => x.Tags.Contains("d") || x.Number == 1)).ShouldBe(new[] { 1, 2, 3 });
    }

    // Ported from: Marten query_against_child_collections.cs::query_against_number_list_with_count_property; Polecat
    // non_identifier_key_tests.cs::a_collection_is_read_from_its_key (Tags.Count == 2); Fisher
    // child_collections.cs::the_count_property_and_array_length_translate_like_count
    [Fact]
    public async Task the_count_property_of_a_list_member()
    {
        await theThreeCollectionsAsync();

        (await numbersWhereAsync(x => x.NumberList.Count == 4)).ShouldBe(new[] { 3 });
        (await numbersWhereAsync(x => x.Tags.Count == 3)).ShouldBe(new[] { 1, 2, 3 });
        (await numbersWhereAsync(x => x.NumberList.Count > 3)).ShouldBe(new[] { 3 });
    }

    // Ported from: Marten query_against_child_collections.cs::query_against_number_array_count,
    // query_against_string_array_with_Length; Fisher child_collections.cs::the_count_property_and_array_length_translate_like_count.
    // Polecat has no test for an array's Length, so it rides on the collection-operator flag.
    [Fact]
    public async Task the_length_of_an_array_member()
    {
        requireCollectionOperators();
        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, NumberArray = [1, 2, 3] },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, NumberArray = [1, 2, 3, 4] },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 3, NumberArray = [] });

        (await numbersWhereAsync(x => x.NumberArray.Length == 4)).ShouldBe(new[] { 2 });
        (await numbersWhereAsync(x => x.NumberArray.Length > 0)).ShouldBe(new[] { 1, 2 });
    }

    // Ported from: Marten query_against_child_collections.cs::naked_any_hit_without_predicate,
    // query_against_number_list_with_any; Fisher child_collections.cs::bare_any_asks_whether_the_collection_holds_anything
    [Fact]
    public async Task bare_any_asks_whether_a_collection_holds_anything()
    {
        requireCollectionOperators();
        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, NumberList = [1, 2, 3], Children = [] },
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 2, NumberList = [],
                Children = [new ComplianceLinqChild { Name = "x", Number = 1 }]
            },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 3, NumberList = [5], Children = [] });

        (await numbersWhereAsync(x => x.Children.Any())).ShouldBe(new[] { 2 });
        (await numbersWhereAsync(x => !x.Children.Any())).ShouldBe(new[] { 1, 3 });
        (await numbersWhereAsync(x => x.NumberList.Any())).ShouldBe(new[] { 1, 3 });

        await using var query = QuerySession();
        (await query.Query<ComplianceLinqTarget>().CountAsync(x => x.NumberList.Any(), Cancellation)).ShouldBe(2);
    }

    private static ComplianceLinqTarget[] childDocuments()
    {
        return Enumerable.Range(1, 6).Select(i => new ComplianceLinqTarget
        {
            Id = Guid.NewGuid(),
            Number = i,
            Children =
            [
                new ComplianceLinqChild { Name = "c" + i, Number = i, Double = i % 2 == 0 ? -1 : 1, Active = i % 2 == 0 },
                new ComplianceLinqChild { Name = "d" + (7 - i), Number = i + 3, Double = -1, Active = true },
                new ComplianceLinqChild { Name = "e" + i, Number = 10 - i, Double = i, Active = i > 3 }
            ],
            Tags = ["t" + i, "u" + (i % 3)],
            NumberArray = [i, i * 10]
        }).ToArray();
    }

    // Ported from: Marten query_against_child_collections.cs::can_query_with_an_any_operator,
    // can_query_with_an_any_operator_that_does_a_multiple_search_within_the_collection, jsonpath_any_filters.cs::
    // inequality_predicate_uses_jsonpath_and_matches_in_memory; Fisher child_collections.cs::
    // any_with_a_child_predicate_extracts_from_the_element
    [Theory]
    [InlineData("equality")]
    [InlineData("both_conditions_on_one_element")]
    [InlineData("greater_than")]
    [InlineData("string_member")]
    [InlineData("negated")]
    public async Task any_with_a_predicate_on_child_documents(string shape)
    {
        requireCollectionOperators();
        var docs = await SeedAsync(childDocuments());

        Expression<Func<ComplianceLinqTarget, bool>> predicate = shape switch
        {
            "equality" => x => x.Children.Any(c => c.Number == 6),
            // Both conditions must hold on the SAME element: three documents hold a 6, two of them with Double -1
            "both_conditions_on_one_element" => x => x.Children.Any(c => c.Number == 6 && c.Double == -1),
            "greater_than" => x => x.Children.Any(c => c.Number > 8),
            "string_member" => x => x.Children.Any(c => c.Name == "d4"),
            "negated" => x => !x.Children.Any(c => c.Number > 8),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };

        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs, q => q.Where(predicate).Select(x => x.Number), shape);
    }

    // Ported from: Marten query_against_child_collections.cs::query_against_string_array_with_Any,
    // query_against_number_list_with_any, jsonpath_any_filters.cs::value_collection_inequality_is_now_supported; Fisher
    // child_collections.cs::a_bare_element_comparison_in_any, string_methods_and_length_on_the_element
    [Theory]
    [InlineData("string_equality")]
    [InlineData("number_greater_than")]
    [InlineData("starts_with")]
    public async Task any_with_a_predicate_on_a_scalar_collection(string shape)
    {
        requireCollectionOperators();
        var docs = await SeedAsync(childDocuments());

        Expression<Func<ComplianceLinqTarget, bool>> predicate = shape switch
        {
            "string_equality" => x => x.Tags.Any(t => t == "u1"),
            "number_greater_than" => x => x.NumberArray.Any(n => n > 35),
            "starts_with" => x => x.Tags.Any(t => t.StartsWith("t2")),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };

        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs, q => q.Where(predicate).Select(x => x.Number), shape);
    }

    // Ported from: Marten jsonpath_any_filters.cs::not_equal_predicate_uses_jsonpath_with_csharp_null_semantics; Fisher
    // child_collections.cs::a_null_element_member_is_compared_as_csharp_compares_it
    [Fact]
    public async Task a_null_child_member_is_not_equal_to_a_value_as_in_csharp()
    {
        requireCollectionOperators();
        Require(theFixture.LinqFollowsCSharpNullSemantics,
            nameof(DocumentStorageComplianceFixture.LinqFollowsCSharpNullSemantics));

        await SeedAsync(
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 1, Children = [new ComplianceLinqChild { Name = "a", String = null }]
            },
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 2, Children = [new ComplianceLinqChild { Name = "b", String = "x" }]
            },
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 3, Children = [new ComplianceLinqChild { Name = "c", String = "y" }]
            });

        (await numbersWhereAsync(x => x.Children.Any(c => c.String != "x"))).ShouldBe(new[] { 1, 3 });
        (await numbersWhereAsync(x => x.Children.All(c => c.String != "x"))).ShouldBe(new[] { 1, 3 });
    }

    // Ported from: Marten query_against_child_collections.cs::query_against_string_array_with_Count_method,
    // query_against_number_list_with_count_method; Fisher child_collections.cs::count_comparisons_use_a_count_subquery,
    // a_reversed_count_comparison_reverses_the_operator, a_null_or_empty_collection_counts_as_zero
    [Fact]
    public async Task the_count_method_on_a_collection_member()
    {
        requireCollectionOperators();
        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, Tags = ["a", "b", "c"], NumberList = [1, 2, 3] },
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 2, Tags = ["a", "b", "c", "d"], NumberList = [1, 2, 3, 4]
            },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 3, Tags = [], NumberList = [] });

        (await numbersWhereAsync(x => x.Tags.Count() == 4)).ShouldBe(new[] { 2 });
        (await numbersWhereAsync(x => x.NumberList.Count() == 4)).ShouldBe(new[] { 2 });
        (await numbersWhereAsync(x => x.Tags.Count() > 1)).ShouldBe(new[] { 1, 2 });
        (await numbersWhereAsync(x => 1 < x.Tags.Count())).ShouldBe(new[] { 1, 2 });
        (await numbersWhereAsync(x => x.Tags.Count() == 0)).ShouldBe(new[] { 3 });
    }

    // Ported from: Marten Bugs/Bug_5223_count_with_predicate_in_select.cs::
    // the_bare_boolean_predicate_from_the_issue_now_works_in_a_where_clause_too,
    // the_count_agrees_with_the_same_predicate_in_a_where_clause; Fisher child_collections.cs::
    // count_with_a_predicate_counts_matching_elements_only
    [Fact]
    public async Task count_with_a_predicate_counts_only_the_matching_elements()
    {
        requireCollectionOperators();
        await SeedAsync(
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 1,
                Children =
                [
                    new ComplianceLinqChild { Name = "a", Active = true, Number = 2 },
                    new ComplianceLinqChild { Name = "b", Active = false, Number = 5 },
                    new ComplianceLinqChild { Name = "c", Active = true, Number = 1 },
                    new ComplianceLinqChild { Name = "d", Active = true, Number = 9 }
                ]
            },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, Children = [] });

        (await numbersWhereAsync(x => x.Children.Count(c => c.Active) == 3)).ShouldBe(new[] { 1 });
        (await numbersWhereAsync(x => x.Children.Count(c => c.Number > 1) == 3)).ShouldBe(new[] { 1 });
        (await numbersWhereAsync(x => x.Children.Count(c => c.Active) == 0)).ShouldBe(new[] { 2 });
    }

    // Ported from: Marten Operators/all_operator.cs::invoking_queryable_all_operation_test1..test8,
    // jsonpath_string_all_contains_filters.cs::all_with_inequality_uses_negated_jsonpath; Fisher child_collections.cs::
    // all_is_a_negated_exists_and_vacuously_true_when_empty, a_bare_element_comparison_in_all
    [Fact]
    public async Task all_over_a_collection_member_is_vacuously_true_when_empty()
    {
        requireCollectionOperators();
        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, Tags = ["r1", "r2"] },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, Tags = ["r3", "r5"] },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 3, Tags = ["r1", "r1"] },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 4, Tags = ["r1"] },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 5, Tags = [] });

        (await numbersWhereAsync(x => x.Tags.All(t => t == "r1"))).ShouldBe(new[] { 3, 4, 5 });
        (await numbersWhereAsync(x => x.Tags.All(t => t != "r1"))).ShouldBe(new[] { 2, 5 });
    }

    // Ported from: Marten Operators/all_operator.cs (All over child documents); Fisher child_collections.cs::
    // all_is_a_negated_exists_and_vacuously_true_when_empty
    [Fact]
    public async Task all_over_child_documents()
    {
        requireCollectionOperators();
        var docs = await SeedAsync(childDocuments());

        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs,
            q => q.Where(x => x.Children.All(c => c.Number > 3)).Select(x => x.Number));
        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs,
            q => q.Where(x => x.Children.All(c => c.Name != "d4")).Select(x => x.Number));
    }

    // Ported from: Marten ChildCollections/Bug_5549_nested_any_containment_locator.cs::
    // nested_value_collection_contains_with_a_sibling_predicate, nested_value_collection_any,
    // nested_any_with_no_sibling_predicate, querying_through_n_deep_sub_collections.cs; Fisher child_collections.cs::
    // a_nested_collection_predicate_aliases_one_depth_deeper
    [Fact]
    public async Task collection_predicates_two_levels_down()
    {
        requireCollectionOperators();
        await SeedAsync(
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 1,
                Children =
                [
                    new ComplianceLinqChild
                    {
                        Name = "a", Number = 1, Tags = ["fuel", "oil"],
                        Grandchildren = [new ComplianceLinqGrandchild { Name = "bill" }]
                    }
                ]
            },
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 2,
                Children =
                [
                    new ComplianceLinqChild
                    {
                        Name = "b", Number = 2, Tags = ["water"],
                        Grandchildren = [new ComplianceLinqGrandchild { Name = "ann" }]
                    },
                    new ComplianceLinqChild { Name = "c", Number = 3, Tags = ["fuel"] }
                ]
            },
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 3,
                Children = [new ComplianceLinqChild { Name = "d", Number = 4, Tags = ["water"] }]
            });

        (await numbersWhereAsync(x => x.Children.Any(c => c.Tags.Contains("fuel")))).ShouldBe(new[] { 1, 2 });
        (await numbersWhereAsync(x => x.Children.Any(c => c.Tags.Contains("fuel") && c.Number > 1))).ShouldBe(new[] { 2 });
        (await numbersWhereAsync(x => x.Children.Any(c => c.Grandchildren.Any(g => g.Name == "bill")))).ShouldBe(new[] { 1 });
        (await numbersWhereAsync(x => x.Children.Any(c => c.Grandchildren.Any()))).ShouldBe(new[] { 1, 2 });
    }

    #region marten#5949 indexing into arrays and lists

    private static ComplianceLinqTarget[] indexedDocuments()
    {
        return Enumerable.Range(1, 6).Select(i => new ComplianceLinqTarget
        {
            Id = Guid.NewGuid(),
            Number = i,
            Category = i % 2 == 0 ? "even" : "odd",
            NumberArray = [i, 10 - i, i * 3],
            NumberList = [i * 2, 7 - i, i],
            Tags = ["n" + i, "m" + (7 - i)],
            Grid = [[i, 7 - i], [i * 2, 10 - i]],
            Children =
            [
                new ComplianceLinqChild { Name = "c" + (7 - i), Number = i * 2 },
                new ComplianceLinqChild { Name = "x" + i, Number = 10 - i }
            ]
        }).ToArray();
    }

    private static Expression<Func<ComplianceLinqTarget, bool>> indexedPredicate(string name)
    {
        var zero = 0;
        var one = 1;

        return name switch
        {
            "array_literal" => x => x.NumberArray[1] == 7,
            "array_local" => x => x.NumberArray[one] > 6,
            "list_literal" => x => x.NumberList[1] == 4,
            "list_local" => x => x.NumberList[zero] >= 8,
            "string_list" => x => x.Tags[1] == "m4",
            "string_list_not_equal" => x => x.Tags[0] != "n2",
            "jagged_literal" => x => x.Grid[1][0] == 4,
            "jagged_locals" => x => x.Grid[one][zero] > 6,
            "jagged_not_equal" => x => x.Grid[0][1] != 3,
            "indexed_child_member" => x => x.Children[1].Number > 6,
            "indexed_child_string_member" => x => x.Children[0].Name == "c3",
            "index_and_member" => x => x.Grid[1][1] >= 6 && x.Number != 2,
            "index_or_index" => x => x.Grid[0][0] == 1 || x.Tags[1] == "m2",
            "negated_index" => x => !(x.Grid[1][0] == 4),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
    }

    // Ported from: Marten Bugs/Bug_5949_indexing_document_arrays.cs::where_matches_linq_to_objects; Polecat
    // document_array_index_tests.cs::where_on_an_index_matches_linq_to_objects; Fisher document_array_indexes.cs::
    // where_matches_linq_to_objects (the predicate names are the stores' own)
    [Theory]
    [InlineData("array_literal")]
    [InlineData("array_local")]
    [InlineData("list_literal")]
    [InlineData("list_local")]
    [InlineData("string_list")]
    [InlineData("string_list_not_equal")]
    [InlineData("jagged_literal")]
    [InlineData("jagged_locals")]
    [InlineData("jagged_not_equal")]
    [InlineData("indexed_child_member")]
    [InlineData("indexed_child_string_member")]
    [InlineData("index_and_member")]
    [InlineData("index_or_index")]
    [InlineData("negated_index")]
    public async Task where_on_an_index_matches_linq_to_objects(string name)
    {
        var docs = await SeedAsync(indexedDocuments());
        var predicate = indexedPredicate(name);

        // Every predicate selects something and leaves something out, as in the stores' own versions
        var expected = docs.AsQueryable().Where(predicate).Select(x => x.Number).OrderBy(x => x).ToList();
        expected.ShouldNotBeEmpty(name);
        expected.Count.ShouldBeLessThan(docs.Count, name);

        (await numbersWhereAsync(predicate)).ShouldBe(expected, name);
    }

    private async Task orderingByAnIndexMatchesAsync<TKey>(Expression<Func<ComplianceLinqTarget, TKey>> key,
        bool descending)
    {
        var docs = await SeedAsync(indexedDocuments());

        await ShouldMatchLinqToObjectsAsync(docs,
            q => (descending ? q.OrderByDescending(key) : q.OrderBy(key)).ThenBy(x => x.Number).Select(x => x.Number),
            key.ToString());
    }

    // Ported from: Marten Bug_5949::order_by_value_array_index, order_by_value_array_index_from_a_local,
    // order_by_list_indexer, order_by_jagged_array_index, order_by_member_of_list_indexed_child; Polecat
    // document_array_index_tests.cs (same names); Fisher document_array_indexes.cs (same names)
    [Theory]
    [InlineData("array", false)]
    [InlineData("array", true)]
    [InlineData("array_local", false)]
    [InlineData("list", false)]
    [InlineData("list", true)]
    [InlineData("jagged", false)]
    [InlineData("jagged", true)]
    [InlineData("indexed_child_member", false)]
    [InlineData("indexed_child_member", true)]
    public Task order_by_an_index(string shape, bool descending)
    {
        var two = 2;
        return shape switch
        {
            "array" => orderingByAnIndexMatchesAsync(x => x.NumberArray[1], descending),
            "array_local" => orderingByAnIndexMatchesAsync(x => x.NumberArray[two], descending),
            "list" => orderingByAnIndexMatchesAsync(x => x.NumberList[1], descending),
            "jagged" => orderingByAnIndexMatchesAsync(x => x.Grid[1][0], descending),
            "indexed_child_member" => orderingByAnIndexMatchesAsync(x => x.Children[1].Number, descending),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
    }

    // Ported from: Marten Bug_5949::then_by_an_index; Polecat document_array_index_tests.cs::then_by_an_index; Fisher
    // document_array_indexes.cs::indexing_in_where_and_order_by
    [Fact]
    public async Task then_by_an_index()
    {
        var docs = await SeedAsync(indexedDocuments());

        await ShouldMatchLinqToObjectsAsync(docs,
            q => q.OrderBy(x => x.Category).ThenByDescending(x => x.NumberList[0]).Select(x => x.Number));
        await ShouldMatchLinqToObjectsAsync(docs,
            q => q.Where(x => x.NumberArray[0] > 1).OrderBy(x => x.Grid[0][1]).Select(x => x.Number));
    }

    // Ported from: Marten Bug_5949::select_value_array_index, select_list_indexer, select_string_array_index,
    // select_jagged_array_index, select_member_of_indexed_child; Polecat document_array_index_tests.cs (same names);
    // Fisher document_array_indexes.cs (same names)
    [Fact]
    public async Task select_an_index()
    {
        var docs = await SeedAsync(indexedDocuments());

        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.NumberArray[1]));
        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.NumberList[2]));
        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.Tags[0]));
        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.Grid[1][0]));
        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.Children[1].Name));
    }

    // Ported from: Marten Bug_5949::a_negative_index_is_refused; Polecat document_array_index_tests.cs::
    // a_negative_index_in_where_is_refused, a_negative_index_in_order_by_is_refused, a_negative_index_in_select_is_refused;
    // Fisher document_array_indexes.cs::a_negative_index_is_refused
    [Fact]
    public async Task a_negative_index_is_refused()
    {
        var index = -1;

        await ShouldBeRefusedAsync<ComplianceLinqTarget, ComplianceLinqTarget>(
            q => q.Where(x => x.NumberArray[index] == 3));
        await ShouldBeRefusedAsync<ComplianceLinqTarget, ComplianceLinqTarget>(q => q.Where(x => x.Grid[0][index] == 3));
        await ShouldBeRefusedAsync<ComplianceLinqTarget, ComplianceLinqTarget>(q => q.OrderBy(x => x.NumberArray[index]));
        await ShouldBeRefusedAsync<ComplianceLinqTarget, int>(q => q.Select(x => x.NumberList[index]));
    }

    #endregion

    #region jasperfx#1523 indexing every shape the stores test

    private static readonly DateTimeOffset Noon = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private static ComplianceIndexedDocument[] everyShape()
    {
        return Enumerable.Range(1, 6).Select(i => new ComplianceIndexedDocument
        {
            Id = Guid.NewGuid(),
            Number = i,
            Category = i % 2 == 0 ? "even" : "odd",
            Values = [i, 10 - i, i * 3],
            List = [i * 2, 7 - i, i],
            Names = ["n" + i, "m" + (7 - i)],
            NameList = ["p" + (7 - i), "q" + i],
            Flags = [i % 2 == 0, i > 3],
            Ratios = [i / 4.0, (7 - i) / 2.0],
            Shades = [(ComplianceIndexedShade)(i % 3), (ComplianceIndexedShade)((i + 1) % 3)],
            Stamps = [Noon.AddHours(i), Noon.AddHours(-i).ToOffset(TimeSpan.FromHours(i % 3))],
            Keys = [new Guid($"00000000-0000-0000-0000-00000000000{i}"), Guid.NewGuid()],
            Grid = [[i, 7 - i], [i * 2, 10 - i]],
            Nested = [[7 - i, i], [i % 3, i]],
            Words = [["a" + i, "b" + (7 - i)], ["c" + i % 2, "d" + i]],
            Cube = [[[i, 1], [2, 7 - i]], [[i * 3, 4], [5, i % 4]]],
            Children =
            [
                new ComplianceIndexedChild { Name = "c" + (7 - i), Score = i * 2, Marks = [i, 1] },
                new ComplianceIndexedChild { Name = "x" + i, Score = 10 - i, Marks = [7 - i] }
            ],
            ChildList =
            [
                new ComplianceIndexedChild { Name = "y" + i, Score = 7 - i },
                new ComplianceIndexedChild { Name = "z" + (7 - i), Score = i }
            ],
            ChildGrid =
            [
                [new ComplianceIndexedChild { Name = "g" + i, Score = i }],
                [new ComplianceIndexedChild { Name = "h" + (7 - i), Score = 7 - i }]
            ]
        }).ToArray();
    }

    private static Expression<Func<ComplianceIndexedDocument, bool>> everyShapePredicate(string name)
    {
        var zero = 0;
        var one = 1;

        return name switch
        {
            "element_at" => x => x.Values.ElementAt(2) > 9,
            "element_at_of_a_list" => x => x.List.ElementAt(1) < 3,
            "string_array" => x => x.Names[1] == "m4",
            "string_list" => x => x.NameList[1] != "q2",
            "double_array" => x => x.Ratios[0] > 1.0,
            "bool_array" => x => x.Flags[1],
            "not_bool_array" => x => !x.Flags[0],
            "bool_array_compared" => x => x.Flags[0] == true && x.Number < 5,
            "nested_list" => x => x.Nested[1][0] == 0,
            "nested_list_locals" => x => x.Nested[one][zero] == 2,
            "jagged_string" => x => x.Words[1][0] == "c1",
            "three_deep" => x => x.Cube[1][1][1] == 3,
            "three_deep_locals" => x => x.Cube[one][zero][zero] > 9,
            "array_indexed_child_member" => x => x.Children[1].Score > 6,
            "list_indexed_child_member" => x => x.ChildList[0].Name == "y3",
            "jagged_indexed_child_member" => x => x.ChildGrid[1][0].Score < 3,
            "two_indexes_compared" => x => x.Grid[0][0] < x.Values[1],
            "jagged_or_jagged_string" => x => x.Grid[0][0] == 1 || x.Words[0][1] == "b2",
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
    }

    // Ported from: Marten Bug_5949::where_matches_linq_to_objects (IndexedPredicates); Polecat
    // document_array_index_tests.cs::where_on_an_index_matches_linq_to_objects (CalcIndexedPredicates); Fisher
    // document_array_indexes.cs::where_matches_linq_to_objects (the predicates the three share; the names are theirs)
    [Theory]
    [InlineData("element_at")]
    [InlineData("element_at_of_a_list")]
    [InlineData("string_array")]
    [InlineData("string_list")]
    [InlineData("double_array")]
    [InlineData("bool_array")]
    [InlineData("not_bool_array")]
    [InlineData("bool_array_compared")]
    [InlineData("nested_list")]
    [InlineData("nested_list_locals")]
    [InlineData("jagged_string")]
    [InlineData("three_deep")]
    [InlineData("three_deep_locals")]
    [InlineData("array_indexed_child_member")]
    [InlineData("list_indexed_child_member")]
    [InlineData("jagged_indexed_child_member")]
    [InlineData("two_indexes_compared")]
    [InlineData("jagged_or_jagged_string")]
    public async Task where_on_an_index_of_every_shape_matches_linq_to_objects(string name)
    {
        var docs = await SeedAsync(everyShape());
        var predicate = everyShapePredicate(name);

        // Every predicate selects something and leaves something out
        var expected = docs.AsQueryable().Where(predicate).Select(x => x.Number).OrderBy(x => x).ToList();
        expected.ShouldNotBeEmpty(name);
        expected.Count.ShouldBeLessThan(docs.Count, name);

        var actual = await QueryAsync<ComplianceIndexedDocument, int>(q => q.Where(predicate).Select(x => x.Number));
        actual.OrderBy(x => x).ToList().ShouldBe(expected, name);
    }

    private async Task orderingByAnIndexOfEveryShapeMatchesAsync<TKey>(
        Expression<Func<ComplianceIndexedDocument, TKey>> key, bool descending)
    {
        var docs = await SeedAsync(everyShape());

        await ShouldMatchLinqToObjectsAsync(docs,
            q => (descending ? q.OrderByDescending(key) : q.OrderBy(key)).ThenBy(x => x.Number).Select(x => x.Number),
            key.ToString());
    }

    // Ported from: Marten Bug_5949::order_by_element_at, order_by_string_array_index, order_by_string_list_indexer,
    // order_by_double_array_index, order_by_jagged_array_index_from_locals, order_by_nested_list_indexer,
    // order_by_jagged_string_array_index, order_by_three_deep_index, order_by_member_of_indexed_child,
    // order_by_member_of_list_indexed_child, order_by_member_of_jagged_indexed_child; Polecat
    // document_array_index_tests.cs (the same names it has); Fisher document_array_indexes.cs (the same names it has,
    // and order_by_string_indexes). Strings sort the same ordinally and by culture here: a letter and a digit.
    [Theory]
    [InlineData("element_at", false)]
    [InlineData("element_at", true)]
    [InlineData("string_array", false)]
    [InlineData("string_array", true)]
    [InlineData("string_list", false)]
    [InlineData("string_list", true)]
    [InlineData("double_array", false)]
    [InlineData("double_array", true)]
    [InlineData("jagged_locals", false)]
    [InlineData("jagged_locals", true)]
    [InlineData("nested_list", false)]
    [InlineData("nested_list", true)]
    [InlineData("jagged_string", false)]
    [InlineData("jagged_string", true)]
    [InlineData("three_deep", false)]
    [InlineData("three_deep", true)]
    [InlineData("array_indexed_child_member", false)]
    [InlineData("array_indexed_child_member", true)]
    [InlineData("list_indexed_child_member", false)]
    [InlineData("list_indexed_child_member", true)]
    [InlineData("jagged_indexed_child_member", false)]
    [InlineData("jagged_indexed_child_member", true)]
    public Task order_by_an_index_of_every_shape(string shape, bool descending)
    {
        var row = 0;
        var column = 1;
        return shape switch
        {
            "element_at" => orderingByAnIndexOfEveryShapeMatchesAsync(x => x.Values.ElementAt(2), descending),
            "string_array" => orderingByAnIndexOfEveryShapeMatchesAsync(x => x.Names[1], descending),
            "string_list" => orderingByAnIndexOfEveryShapeMatchesAsync(x => x.NameList[0], descending),
            "double_array" => orderingByAnIndexOfEveryShapeMatchesAsync(x => x.Ratios[1], descending),
            "jagged_locals" => orderingByAnIndexOfEveryShapeMatchesAsync(x => x.Grid[row][column], descending),
            "nested_list" => orderingByAnIndexOfEveryShapeMatchesAsync(x => x.Nested[1][0], descending),
            "jagged_string" => orderingByAnIndexOfEveryShapeMatchesAsync(x => x.Words[0][1], descending),
            "three_deep" => orderingByAnIndexOfEveryShapeMatchesAsync(x => x.Cube[1][1][1], descending),
            "array_indexed_child_member" => orderingByAnIndexOfEveryShapeMatchesAsync(x => x.Children[1].Score, descending),
            "list_indexed_child_member" => orderingByAnIndexOfEveryShapeMatchesAsync(x => x.ChildList[0].Name, descending),
            "jagged_indexed_child_member" => orderingByAnIndexOfEveryShapeMatchesAsync(x => x.ChildGrid[1][0].Score, descending),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
    }

    // Ported from: Marten Bug_5949::then_by_an_index (ThenByDescending over a jagged index); Fisher
    // document_array_indexes.cs::then_by_an_index
    [Fact]
    public async Task then_by_a_jagged_index_descending()
    {
        var docs = await SeedAsync(everyShape());

        await ShouldMatchLinqToObjectsAsync(docs,
            q => q.OrderBy(x => x.Category).ThenByDescending(x => x.Grid[1][1]).Select(x => x.Number));
    }

    private async Task selectingAnIndexOfEveryShapeMatchesAsync<T>(Expression<Func<ComplianceIndexedDocument, T>> projection)
    {
        var docs = await SeedAsync(everyShape());

        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(projection), projection.ToString());
    }

    // Ported from: Marten Bug_5949::select_value_array_index_from_a_local, select_element_at,
    // select_string_list_indexer, select_bool_array_index, select_double_array_index,
    // select_jagged_array_index_from_locals, select_nested_list_indexer, select_jagged_string_array_index,
    // select_three_deep_index, select_member_of_list_indexed_child, select_member_of_jagged_indexed_child,
    // select_indexed_child; Polecat document_array_index_tests.cs (same names); Fisher document_array_indexes.cs::
    // selecting_an_index_answers_as_linq_to_objects
    [Theory]
    [InlineData("array_local")]
    [InlineData("element_at")]
    [InlineData("string_list")]
    [InlineData("bool_array")]
    [InlineData("double_array")]
    [InlineData("jagged_locals")]
    [InlineData("nested_list")]
    [InlineData("jagged_string")]
    [InlineData("three_deep")]
    [InlineData("list_indexed_child_member")]
    [InlineData("jagged_indexed_child_member")]
    [InlineData("indexed_child")]
    public Task select_an_index_of_every_shape(string shape)
    {
        var index = 2;
        var row = 1;
        var column = 1;
        return shape switch
        {
            "array_local" => selectingAnIndexOfEveryShapeMatchesAsync(x => x.Values[index]),
            "element_at" => selectingAnIndexOfEveryShapeMatchesAsync(x => x.List.ElementAt(1)),
            "string_list" => selectingAnIndexOfEveryShapeMatchesAsync(x => x.NameList[1]),
            "bool_array" => selectingAnIndexOfEveryShapeMatchesAsync(x => x.Flags[1]),
            "double_array" => selectingAnIndexOfEveryShapeMatchesAsync(x => x.Ratios[0]),
            "jagged_locals" => selectingAnIndexOfEveryShapeMatchesAsync(x => x.Grid[row][column]),
            "nested_list" => selectingAnIndexOfEveryShapeMatchesAsync(x => x.Nested[1][1]),
            "jagged_string" => selectingAnIndexOfEveryShapeMatchesAsync(x => x.Words[1][0]),
            "three_deep" => selectingAnIndexOfEveryShapeMatchesAsync(x => x.Cube[1][0][0]),
            "list_indexed_child_member" => selectingAnIndexOfEveryShapeMatchesAsync(x => x.ChildList[0].Score),
            "jagged_indexed_child_member" => selectingAnIndexOfEveryShapeMatchesAsync(x => x.ChildGrid[1][0].Name),
            "indexed_child" => selectingAnIndexOfEveryShapeMatchesAsync(x => x.Children[0]),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
    }

    // Ported from: Marten Bug_5949::select_indexed_row_of_a_jagged_array; Polecat document_array_index_tests.cs::
    // select_indexed_row_of_a_jagged_array. An int[] row compares by reference, so the rows are compared as text, as
    // Polecat's copy does.
    [Fact]
    public async Task select_an_indexed_row_of_a_jagged_array()
    {
        var docs = await SeedAsync(everyShape());

        var rows = await QueryAsync<ComplianceIndexedDocument, int[]>(q => q.OrderBy(x => x.Number).Select(x => x.Grid[1]));

        rows.Select(x => string.Join(",", x)).ToList()
            .ShouldBe(docs.OrderBy(x => x.Number).Select(x => string.Join(",", x.Grid[1])).ToList());
    }

    // Ported from: Marten Bug_5949::select_indexes_into_an_anonymous_type; Polecat document_array_index_tests.cs::
    // select_indexes_into_an_anonymous_type; Fisher document_array_indexes.cs::selecting_an_index_answers_as_linq_to_objects
    [Fact]
    public async Task select_indexes_into_an_anonymous_type()
    {
        var docs = await SeedAsync(everyShape());

        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => new
        {
            x.Number,
            Value = x.Values[2],
            Listed = x.List[0],
            Cell = x.Grid[1][0],
            Nested = x.Nested[0][1],
            Word = x.Words[1][1],
            Deep = x.Cube[0][1][1],
            Child = x.Children[0].Name,
            Listed2 = x.ChildList[1].Score
        }));
    }

    // Ported from: Marten Bug_5949::select_indexes_into_a_record; Polecat document_array_index_tests.cs::
    // select_indexes_into_a_record
    [Fact]
    public async Task select_indexes_into_a_record()
    {
        var docs = await SeedAsync(everyShape());

        await ShouldMatchLinqToObjectsAsync(docs,
            q => q.OrderBy(x => x.Number).Select(x => new ComplianceIndexedProjection(x.Number, x.Grid[0][1], x.Words[0][0])));
    }

    // Ported from: Fisher document_array_indexes.cs::where_matches_linq_to_objects (enum_array, timestamp_array),
    // order_by_timestamp_array_index. Guid elements are in no store's copy and are added with the issue's list.
    [Fact]
    public async Task an_indexed_enum_timestamp_or_guid_element()
    {
        Require(theFixture.SupportsIndexedEnumTimestampAndGuidElements,
            nameof(DocumentStorageComplianceFixture.SupportsIndexedEnumTimestampAndGuidElements));

        var docs = await SeedAsync(everyShape());
        var key = new Guid("00000000-0000-0000-0000-000000000004");
        var cutoff = Noon.AddHours(-3);

        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs,
            q => q.Where(x => x.Shades[0] == ComplianceIndexedShade.Mid).Select(x => x.Number), "enum");
        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs,
            q => q.Where(x => x.Stamps[1] < cutoff).Select(x => x.Number), "timestamp");
        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs,
            q => q.Where(x => x.Keys[0] == key).Select(x => x.Number), "guid");

        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Stamps[1]).Select(x => x.Number), "timestamp ascending");
        await ShouldMatchLinqToObjectsAsync(docs,
            q => q.OrderByDescending(x => x.Stamps[1]).Select(x => x.Number), "timestamp descending");

        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.Shades[1]), "select enum");
        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.Keys[0]), "select guid");

        // A timestamp read back is the same instant, whatever offset it carries
        var stamps = await QueryAsync<ComplianceIndexedDocument, DateTimeOffset>(q => q.OrderBy(x => x.Number).Select(x => x.Stamps[1]));
        stamps.Select(x => x.UtcDateTime).ToList()
            .ShouldBe(docs.OrderBy(x => x.Number).Select(x => x.Stamps[1].UtcDateTime).ToList());
    }

    // Ported from: Fisher document_array_indexes.cs::where_matches_linq_to_objects (index_of_an_indexed_child_member)
    [Fact]
    public async Task an_index_into_a_collection_of_an_indexed_child()
    {
        Require(theFixture.SupportsIndexingACollectionOfAnIndexedChild,
            nameof(DocumentStorageComplianceFixture.SupportsIndexingACollectionOfAnIndexedChild));

        var docs = await SeedAsync(everyShape());

        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs,
            q => q.Where(x => x.Children[0].Marks[0] >= 4).Select(x => x.Number));
        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.Children[1].Marks[0]));
    }

    // Ported from: Marten Bug_5949::an_index_past_the_end_matches_nothing; Polecat document_array_index_tests.cs::
    // an_index_past_the_end_matches_nothing; Fisher document_array_indexes.cs::
    // an_index_past_the_end_or_into_a_missing_array_matches_nothing
    [Fact]
    public async Task an_index_past_the_end_matches_nothing()
    {
        Require(theFixture.ReadsAnIndexPastTheEndAsMissing,
            nameof(DocumentStorageComplianceFixture.ReadsAnIndexPastTheEndAsMissing));

        await SeedAsync(everyShape());

        (await QueryAsync<ComplianceIndexedDocument, int>(q => q.Where(x => x.Values[7] == 3).Select(x => x.Number)))
            .ShouldBeEmpty();
        (await QueryAsync<ComplianceIndexedDocument, int>(q => q.Where(x => x.Grid[1][7] == 3).Select(x => x.Number)))
            .ShouldBeEmpty();
        (await QueryAsync<ComplianceIndexedDocument, int>(q => q.Where(x => x.Grid[7][0] == 3).Select(x => x.Number)))
            .ShouldBeEmpty();
        (await QueryAsync<ComplianceIndexedDocument, int>(q => q.Where(x => x.Children[5].Score > 0).Select(x => x.Number)))
            .ShouldBeEmpty();
        (await QueryAsync<ComplianceIndexedDocument, int>(q => q.Where(x => x.Names[7] == "n1").Select(x => x.Number)))
            .ShouldBeEmpty();
    }

    // Ported from: Marten Bug_5949::selecting_an_index_past_the_end_reads_null_or_default; Polecat
    // document_array_index_tests.cs::selecting_an_index_past_the_end_reads_default
    [Fact]
    public async Task selecting_an_index_past_the_end_reads_the_default()
    {
        Require(theFixture.SelectsAnIndexPastTheEndAsDefault,
            nameof(DocumentStorageComplianceFixture.SelectsAnIndexPastTheEndAsDefault));

        await SeedAsync(everyShape());

        (await QueryAsync<ComplianceIndexedDocument, int>(q => q.Select(x => x.Values[7]))).ShouldAllBe(x => x == 0);
        (await QueryAsync<ComplianceIndexedDocument, string?>(q => q.Select(x => (string?)x.Names[7]))).ShouldAllBe(x => x == null);
        (await QueryAsync<ComplianceIndexedDocument, int>(q => q.Select(x => x.Grid[1][7]))).ShouldAllBe(x => x == 0);
    }

    // Ported from: Marten Bug_5949::order_by_an_index_past_the_end_sorts_the_missing_values_last; Fisher
    // document_array_indexes.cs::order_by_an_index_past_the_end_sorts_the_missing_values_first. The stores answer
    // differently, as their databases do, so the fixture says which (MissingArrayElementsSort).
    [Fact]
    public async Task ordering_by_an_index_past_the_end_puts_the_missing_values_where_the_store_says()
    {
        Require(theFixture.ReadsAnIndexPastTheEndAsMissing,
            nameof(DocumentStorageComplianceFixture.ReadsAnIndexPastTheEndAsMissing));
        Require(theFixture.MissingArrayElementsSort != ComplianceMissingValueOrder.Unstated,
            nameof(DocumentStorageComplianceFixture.MissingArrayElementsSort));

        var docs = await SeedAsync(everyShape());
        var missingFirst = theFixture.MissingArrayElementsSort == ComplianceMissingValueOrder.First;

        // Every key is missing: the tie-break decides
        (await QueryAsync<ComplianceIndexedDocument, int>(q =>
                q.OrderBy(x => x.Values[7]).ThenBy(x => x.Number).Select(x => x.Number)))
            .ShouldBe(docs.Select(x => x.Number).OrderBy(x => x).ToList());

        // One document whose array is too short sorts before or after every value
        var shortRow = new ComplianceIndexedDocument
        {
            Id = Guid.NewGuid(), Number = 99, Category = "short", Values = [1]
        };
        await SeedAsync(shortRow);

        var ascending = await QueryAsync<ComplianceIndexedDocument, int>(q =>
            q.OrderBy(x => x.Values[1]).ThenBy(x => x.Number).Select(x => x.Number));
        var present = docs.OrderBy(x => x.Values[1]).ThenBy(x => x.Number).Select(x => x.Number).ToList();

        ascending.ShouldBe(missingFirst ? present.Prepend(99).ToList() : present.Append(99).ToList(),
            $"MissingArrayElementsSort is {theFixture.MissingArrayElementsSort}");
    }

    // Ported from: Fisher document_array_indexes.cs::an_index_computed_from_the_document_is_refused
    [Fact]
    public async Task an_index_computed_from_the_document_is_refused()
    {
        Require(theFixture.RefusesAnIndexComputedFromTheDocument,
            nameof(DocumentStorageComplianceFixture.RefusesAnIndexComputedFromTheDocument));

        await ShouldBeRefusedAsync<ComplianceIndexedDocument, ComplianceIndexedDocument>(
            q => q.Where(x => x.Values[x.Number] == 3));
    }

    #endregion
}
