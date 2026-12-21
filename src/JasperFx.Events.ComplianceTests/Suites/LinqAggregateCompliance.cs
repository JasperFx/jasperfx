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
/// LINQ aggregates and single-value terminators (jasperfx#1473): <c>Count</c> / <c>LongCount</c>, <c>Sum</c>,
/// <c>Min</c>, <c>Max</c>, <c>Average</c>, <c>First</c>, <c>Single</c>, <c>Last</c> and <c>Any</c>, on their own,
/// after a <c>Where</c>, and over a page (marten#5920).
/// </summary>
/// <remarks>
/// <para>
/// Only <c>CountAsync</c>, <c>AnyAsync</c> and <c>FirstOrDefaultAsync</c> are on the document contract; the rest go
/// through <see cref="DocumentStorageComplianceFixture.LinqTerminators" />, so most facts skip on a store that has not
/// handed its terminators over.
/// </para>
/// <para>
/// An aggregate over no rows is pinned only for <c>Sum</c>, which is zero in every store and in C#. <c>Min</c>,
/// <c>Max</c> and <c>Average</c> over no rows throw in LINQ to Objects and answer the default in Fisher, and nothing
/// else tests them, so they stay out.
/// </para>
/// </remarks>
public abstract class LinqAggregateCompliance<TFixture> : LinqComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private Task<IReadOnlyList<ComplianceLinqTarget>> numbersAsync(params int[] numbers)
    {
        return SeedAsync(numbers.Select((n, i) => new ComplianceLinqTarget
        {
            Id = Guid.NewGuid(),
            Number = n,
            Long = n * 1000L,
            Category = new[] { "red", "green", "blue" }[i % 3]
        }).ToArray());
    }

    private Task<IReadOnlyList<ComplianceLinqTarget>> oneThroughAsync(int count)
        => numbersAsync(Enumerable.Range(1, count).ToArray());

    #region Count, LongCount and Any

    // Ported from: Marten Operators/count_operator.cs::count_without_any_where, count_with_a_where_clause,
    // long_count_without_any_where, long_count_with_a_where_clause; Polecat single_value_queries.cs::count_async,
    // count_async_with_predicate, long_count_async; Fisher querying_documents.cs::counting_with_and_without_a_filter,
    // aggregating_queries.cs::the_predicate_overloads
    [Fact]
    public async Task count_and_long_count_with_and_without_a_predicate()
    {
        RequireTerminators();
        await oneThroughAsync(6);

        await using var query = QuerySession();
        var targets = query.Query<ComplianceLinqTarget>();

        (await targets.CountAsync(Cancellation)).ShouldBe(6);
        (await targets.CountAsync(x => x.Number > 3, Cancellation)).ShouldBe(3);
        (await targets.Where(x => x.Number > 3).CountAsync(Cancellation)).ShouldBe(3);

        (await Terminators.LongCountAsync(targets, Cancellation)).ShouldBe(6L);
        (await Terminators.LongCountAsync(targets.Where(x => x.Number > 3), Cancellation)).ShouldBe(3L);
    }

    // Ported from: Marten count_operator.cs::count_ignores_order_by; Polecat group_by_ordering_tests.cs::
    // an_ungrouped_count_still_ignores_an_ordering, an_ungrouped_sum_still_ignores_an_ordering
    [Fact]
    public async Task count_ignores_an_ordering()
    {
        await oneThroughAsync(6);

        await using var query = QuerySession();

        (await query.Query<ComplianceLinqTarget>().OrderBy(x => x.Number).CountAsync(Cancellation)).ShouldBe(6);
        (await query.Query<ComplianceLinqTarget>().OrderByDescending(x => x.String).CountAsync(Cancellation)).ShouldBe(6);
    }

    // Ported from: Polecat group_by_ordering_tests.cs::an_ungrouped_sum_still_ignores_an_ordering. Marten fails it
    // (42803, "column d.data must appear in the GROUP BY clause"), hence the flag.
    [Fact]
    public async Task sum_ignores_an_ordering()
    {
        RequireTerminators();
        Require(theFixture.SupportsAggregatesOverOrderedOrPagedQueries,
            nameof(DocumentStorageComplianceFixture.SupportsAggregatesOverOrderedOrPagedQueries));
        await oneThroughAsync(6);

        await using var query = QuerySession();

        (await Terminators.SumAsync(query.Query<ComplianceLinqTarget>().OrderBy(x => x.Number), x => x.Number,
            Cancellation)).ShouldBe(21);
    }

    // Ported from: Marten Operators/any_operator.cs::naked_any_hit, naked_any_miss, any_miss_with_query,
    // any_hit_with_only_one_document, any_should_ignore_order; Polecat single_value_queries.cs::any_async_true,
    // any_async_false, any_async_with_predicate; Fisher querying_documents.cs::any_reports_existence
    [Fact]
    public async Task any_reports_existence_and_ignores_an_ordering()
    {
        await using (var empty = QuerySession())
        {
            (await empty.Query<ComplianceLinqTarget>().AnyAsync(Cancellation)).ShouldBeFalse();
        }

        await numbersAsync(1, 2, 3);

        await using var query = QuerySession();
        (await query.Query<ComplianceLinqTarget>().AnyAsync(Cancellation)).ShouldBeTrue();
        (await query.Query<ComplianceLinqTarget>().AnyAsync(x => x.Number == 2, Cancellation)).ShouldBeTrue();
        (await query.Query<ComplianceLinqTarget>().Where(x => x.Number > 3).AnyAsync(Cancellation)).ShouldBeFalse();
        (await query.Query<ComplianceLinqTarget>().OrderBy(x => x.Number).AnyAsync(x => x.Number == 3, Cancellation))
            .ShouldBeTrue();
    }

    #endregion

    #region Sum, Min, Max, Average

    // Ported from: Marten Operators/aggregate_functions.cs::get_sum_of_integers, sum_without_any_where; Polecat
    // single_value_queries.cs::sum_async_int; Fisher aggregating_queries.cs::sum_over_the_three_numeric_shapes
    [Fact]
    public async Task sum_of_integers()
    {
        RequireTerminators();
        await numbersAsync(1, 2, 3, 4);

        await using var query = QuerySession();
        (await Terminators.SumAsync(query.Query<ComplianceLinqTarget>(), x => x.Number, Cancellation)).ShouldBe(10);
        (await Terminators.SumAsync(query.Query<ComplianceLinqTarget>(), x => x.Long, Cancellation)).ShouldBe(10_000L);
    }

    // Ported from: Marten aggregate_functions.cs::get_sum_of_decimals; Fisher aggregating_queries.cs::
    // sum_over_the_three_numeric_shapes, decimal_aggregates.cs::top_level_sum_matches_csharp,
    // top_level_min_and_max_match_csharp
    [Fact]
    public async Task sum_min_and_max_of_decimals_are_exact()
    {
        RequireTerminators();
        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Decimal = 1.1m },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Decimal = 2.2m },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Decimal = 3.3m });

        await using var query = QuerySession();
        (await Terminators.SumAsync(query.Query<ComplianceLinqTarget>(), x => x.Decimal, Cancellation)).ShouldBe(6.6m);
        (await Terminators.MinAsync(query.Query<ComplianceLinqTarget>(), x => x.Decimal, Cancellation)).ShouldBe(1.1m);
        (await Terminators.MaxAsync(query.Query<ComplianceLinqTarget>(), x => x.Decimal, Cancellation)).ShouldBe(3.3m);
    }

    // Ported from: Fisher aggregating_queries.cs::sum_over_the_three_numeric_shapes; Marten Acceptance/where_clauses
    // Double cases (sum of a double member exactly representable in binary)
    [Fact]
    public async Task sum_of_doubles()
    {
        RequireTerminators();
        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Double = 1.5 },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Double = 2.25 },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Double = 4.0 });

        await using var query = QuerySession();
        (await Terminators.SumAsync(query.Query<ComplianceLinqTarget>(), x => x.Double, Cancellation)).ShouldBe(7.75);
    }

    // Ported from: Marten aggregate_functions.cs::get_max; Polecat single_value_queries.cs::max_async; Fisher
    // aggregating_queries.cs::min_and_max
    [Fact]
    public async Task max_of_integers()
    {
        RequireTerminators();
        await numbersAsync(1, 42, 3, 4);

        await using var query = QuerySession();
        (await Terminators.MaxAsync(query.Query<ComplianceLinqTarget>(), x => x.Number, Cancellation)).ShouldBe(42);
    }

    // Ported from: Marten aggregate_functions.cs::get_min; Polecat single_value_queries.cs::min_async; Fisher
    // aggregating_queries.cs::min_and_max
    [Fact]
    public async Task min_of_integers()
    {
        RequireTerminators();
        await numbersAsync(1, 2, -5, 42);

        await using var query = QuerySession();
        (await Terminators.MinAsync(query.Query<ComplianceLinqTarget>(), x => x.Number, Cancellation)).ShouldBe(-5);
    }

    // Ported from: Marten aggregate_functions.cs::get_average; Polecat single_value_queries.cs::average_async; Fisher
    // aggregating_queries.cs::average
    [Fact]
    public async Task average_of_integers_is_a_double()
    {
        RequireTerminators();
        await numbersAsync(1, 2, -5, 42);

        await using var query = QuerySession();
        (await Terminators.AverageAsync(query.Query<ComplianceLinqTarget>(), x => x.Number, Cancellation)).ShouldBe(10.0);

        await PersistAsync(new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1 });
        await using var again = QuerySession();
        (await Terminators.AverageAsync(again.Query<ComplianceLinqTarget>(), x => x.Number, Cancellation)).ShouldBe(8.2);
    }

    // Ported from: Marten aggregate_functions.cs::get_sum_of_integers_with_where; Fisher aggregating_queries.cs::
    // an_aggregate_respects_a_where
    [Fact]
    public async Task an_aggregate_respects_a_where()
    {
        RequireTerminators();
        await numbersAsync(1, 2, 3, 4);

        await using var query = QuerySession();
        var lowNumbers = query.Query<ComplianceLinqTarget>().Where(x => x.Number < 4);

        (await Terminators.SumAsync(lowNumbers, x => x.Number, Cancellation)).ShouldBe(6);
        (await Terminators.MaxAsync(lowNumbers, x => x.Number, Cancellation)).ShouldBe(3);
        (await Terminators.MinAsync(query.Query<ComplianceLinqTarget>().Where(x => x.Number > 1), x => x.Number,
            Cancellation)).ShouldBe(2);
        (await Terminators.AverageAsync(lowNumbers, x => x.Number, Cancellation)).ShouldBe(2.0);
    }

    // Ported from: Marten aggregate_functions.cs::get_sum_of_empty_table; Polecat paged_aggregate_tests.cs::
    // aggregates_after_take_or_skip_aggregate_the_page (Skip(20).Sum == 0); Fisher aggregating_queries.cs::
    // aggregates_over_no_rows_are_the_default, decimal_aggregates.cs::an_empty_sum_is_zero_as_it_is_in_csharp
    [Fact]
    public async Task a_sum_over_no_rows_is_zero()
    {
        RequireTerminators();

        await using (var empty = QuerySession())
        {
            (await Terminators.SumAsync(empty.Query<ComplianceLinqTarget>(), x => x.Number, Cancellation)).ShouldBe(0);
            (await Terminators.SumAsync(empty.Query<ComplianceLinqTarget>(), x => x.Decimal, Cancellation)).ShouldBe(0m);
        }

        await numbersAsync(1, 2, 3);

        await using var query = QuerySession();
        (await Terminators.SumAsync(query.Query<ComplianceLinqTarget>().Where(x => x.Number > 10), x => x.Number,
            Cancellation)).ShouldBe(0);
    }

    // Ported from: Polecat paged_aggregate_tests.cs::aggregates_after_take_or_skip_aggregate_the_page; Fisher
    // aggregating_queries.cs::an_aggregate_over_a_page_applies_to_the_page, decimal_aggregates.cs::
    // top_level_sum_over_a_page_matches_csharp, operators_after_paging.cs::last_and_the_aggregates_read_the_filtered_page
    [Fact]
    public async Task an_aggregate_after_paging_aggregates_the_page()
    {
        RequireTerminators();
        Require(theFixture.SupportsAggregatesOverOrderedOrPagedQueries,
            nameof(DocumentStorageComplianceFixture.SupportsAggregatesOverOrderedOrPagedQueries));
        await oneThroughAsync(10);

        await using var query = QuerySession();
        var ordered = query.Query<ComplianceLinqTarget>().OrderBy(x => x.Number);

        (await Terminators.SumAsync(ordered.Take(3), x => x.Number, Cancellation)).ShouldBe(6);
        (await Terminators.MaxAsync(ordered.Take(3), x => x.Number, Cancellation)).ShouldBe(3);
        (await Terminators.MinAsync(ordered.Skip(8), x => x.Number, Cancellation)).ShouldBe(9);
        (await Terminators.AverageAsync(ordered.Take(4), x => x.Number, Cancellation)).ShouldBe(2.5);
        (await Terminators.SumAsync(ordered.Skip(2).Take(3), x => x.Number, Cancellation)).ShouldBe(12);
        (await Terminators.SumAsync(ordered.Skip(20), x => x.Number, Cancellation)).ShouldBe(0);
    }

    // Ported from: Marten Bugs/Bug_5942_computed_top_level_select.cs::aggregates_of_a_computed_projection; Polecat
    // computed_select_tests.cs::aggregates_of_a_computed_projection. Fisher refuses an aggregate over anything but a
    // member (aggregating_queries.cs::an_aggregate_over_something_that_is_not_a_member_is_refused).
    [Fact]
    public async Task an_aggregate_over_a_computed_selector()
    {
        RequireTerminators();
        Require(theFixture.SupportsComputedAggregateSelectors,
            nameof(DocumentStorageComplianceFixture.SupportsComputedAggregateSelectors));

        var docs = await oneThroughAsync(10);

        await using var query = QuerySession();
        var targets = query.Query<ComplianceLinqTarget>();

        (await Terminators.SumAsync(targets, x => x.Number % 3, Cancellation)).ShouldBe(docs.Sum(x => x.Number % 3));
        (await Terminators.MaxAsync(targets, x => x.Number * 7 % 10, Cancellation))
            .ShouldBe(docs.Max(x => x.Number * 7 % 10));
        (await Terminators.MinAsync(targets, x => x.Number - 20, Cancellation)).ShouldBe(docs.Min(x => x.Number - 20));
        (await Terminators.AverageAsync(targets, x => x.Number * 2, Cancellation))
            .ShouldBe(docs.Average(x => x.Number * 2));
    }

    #endregion

    #region Count and Any over a page (marten#5920)

    private async Task countsOverAPageMatchAsync<TResult>(Func<IQueryable<ComplianceLinqTarget>, IQueryable<TResult>> shape,
        string description)
    {
        var docs = await oneThroughAsync(10);
        var expected = shape(docs.AsQueryable()).Count();

        await using var query = QuerySession();
        (await shape(query.Query<ComplianceLinqTarget>()).CountAsync(Cancellation)).ShouldBe(expected, description);

        if (theFixture.SupportsLinqTerminators)
        {
            (await Terminators.LongCountAsync(shape(query.Query<ComplianceLinqTarget>()), Cancellation))
                .ShouldBe(expected, description);
        }
    }

    // Ported from: Marten Bugs/Bug_5920_count_over_paged_queries.cs::take; Polecat paged_aggregate_tests.cs::
    // count_after_take; Fisher querying_documents.cs::counting_a_paged_query_counts_the_page
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(25)]
    public Task count_after_take_counts_the_page(int take)
        => countsOverAPageMatchAsync(q => q.Take(take), $"Take({take})");

    // Ported from: Marten Bug_5920::skip; Polecat paged_aggregate_tests.cs::count_after_skip
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(10)]
    [InlineData(15)]
    public Task count_after_skip_counts_what_is_left(int skip)
        => countsOverAPageMatchAsync(q => q.Skip(skip), $"Skip({skip})");

    // Ported from: Marten Bug_5920::skip_then_take, order_by_skip_take, where_then_skip_take,
    // select_scalar_then_skip_take, distinct_then_skip_take; Polecat paged_aggregate_tests.cs::count_after_skip_then_take,
    // count_after_order_by_skip_take, count_after_where_then_skip_take, count_after_select_scalar_then_skip_take,
    // count_after_distinct_then_skip_take; Fisher querying_documents.cs::counting_a_paged_query_counts_the_page
    [Theory]
    [InlineData(0, 3)]
    [InlineData(4, 3)]
    [InlineData(8, 5)]
    [InlineData(10, 3)]
    [InlineData(15, 2)]
    [InlineData(2, 25)]
    [InlineData(3, 0)]
    public async Task count_after_skip_and_take_counts_the_page(int skip, int take)
    {
        await countsOverAPageMatchAsync(q => q.Skip(skip).Take(take), "skip_then_take");
        await cleanAsync();
        await countsOverAPageMatchAsync(q => q.OrderBy(x => x.Number).Skip(skip).Take(take), "order_by_skip_take");
        await cleanAsync();
        await countsOverAPageMatchAsync(q => q.Where(x => x.Number > 3).OrderBy(x => x.Number).Skip(skip).Take(take),
            "where_then_skip_take");
        await cleanAsync();
        await countsOverAPageMatchAsync(q => q.OrderBy(x => x.Number).Select(x => x.Number).Skip(skip).Take(take),
            "select_scalar_then_skip_take");
        await cleanAsync();
        await countsOverAPageMatchAsync(q => q.Select(x => x.Category).Distinct().Skip(skip).Take(take),
            "distinct_then_skip_take");
    }

    private Task cleanAsync() => theFixture.CleanDocumentDataAsync();

    // Ported from: Marten Bug_5920::any_after_skip_take; Polecat paged_aggregate_tests.cs::any_after_skip_take,
    // any_after_take_zero_is_false; Fisher operators_after_paging.cs::a_terminal_predicate_filters_the_page
    [Theory]
    [InlineData(0, 3)]
    [InlineData(8, 5)]
    [InlineData(10, 3)]
    [InlineData(3, 0)]
    public async Task any_after_skip_and_take_asks_about_the_page(int skip, int take)
    {
        var docs = await oneThroughAsync(10);

        await using var query = QuerySession();
        (await query.Query<ComplianceLinqTarget>().OrderBy(x => x.Number).Skip(skip).Take(take).AnyAsync(Cancellation))
            .ShouldBe(docs.OrderBy(x => x.Number).Skip(skip).Take(take).Any());
        (await query.Query<ComplianceLinqTarget>().Take(0).AnyAsync(Cancellation)).ShouldBeFalse();
    }

    // Ported from: Polecat operators_after_paging_tests.cs::a_where_after_a_page_filters_that_page; Fisher
    // operators_after_paging.cs::a_terminal_predicate_filters_the_page; Marten Bug_5920 (count over a page)
    [Fact]
    public async Task a_counting_predicate_after_a_page_filters_the_page()
    {
        Require(theFixture.SupportsOperatorsAfterPaging, nameof(DocumentStorageComplianceFixture.SupportsOperatorsAfterPaging));
        await oneThroughAsync(10);

        await using var query = QuerySession();
        (await query.Query<ComplianceLinqTarget>().OrderBy(x => x.Number).Take(5).CountAsync(x => x.Number > 3,
            Cancellation)).ShouldBe(2);
        (await query.Query<ComplianceLinqTarget>().OrderBy(x => x.Number).Take(5).AnyAsync(x => x.Number > 5,
            Cancellation)).ShouldBeFalse();
    }

    #endregion

    #region First, Single, Last

    // Ported from: Marten Operators/first_operator.cs::first_hit_with_only_one_document,
    // first_correct_hit_with_more_than_one_match, first_or_default_correct_hit_with_more_than_one_match_async_in_combo_with_order_by;
    // Polecat single_value_queries.cs::first_async, first_async_with_predicate, first_or_default_async_with_result;
    // Fisher querying_documents.cs::first_honours_the_ordering, aggregating_queries.cs::the_predicate_overloads
    [Fact]
    public async Task first_takes_the_first_row_of_the_ordering()
    {
        RequireTerminators();
        await numbersAsync(3, 1, 4, 2);

        await using var query = QuerySession();
        (await Terminators.FirstAsync(query.Query<ComplianceLinqTarget>().OrderBy(x => x.Number), Cancellation))
            .Number.ShouldBe(1);
        (await Terminators.FirstAsync(query.Query<ComplianceLinqTarget>().OrderByDescending(x => x.Number), Cancellation))
            .Number.ShouldBe(4);
        (await Terminators.FirstAsync(
                query.Query<ComplianceLinqTarget>().Where(x => x.Number > 2).OrderBy(x => x.Number), Cancellation))
            .Number.ShouldBe(3);

        var hit = await query.Query<ComplianceLinqTarget>().OrderByDescending(x => x.Number)
            .FirstOrDefaultAsync(x => x.Number < 3, Cancellation);
        hit.ShouldNotBeNull();
        hit.Number.ShouldBe(2);
    }

    // Ported from: Marten first_operator.cs::first_miss, first_or_default_miss; Polecat single_value_queries.cs::
    // first_or_default_async_no_result; Fisher querying_documents.cs::first_or_default_returns_null_when_nothing_matches,
    // first_on_an_empty_result_throws
    [Fact]
    public async Task first_over_no_rows_throws_and_first_or_default_is_null()
    {
        RequireTerminators();
        await numbersAsync(1, 2);

        await using var query = QuerySession();
        var none = query.Query<ComplianceLinqTarget>().Where(x => x.Number > 5);

        await Should.ThrowAsync<InvalidOperationException>(() => Terminators.FirstAsync(none, Cancellation));
        (await none.FirstOrDefaultAsync(Cancellation)).ShouldBeNull();
    }

    // Ported from: Marten Operators/single_operator.cs::single_hit_with_only_one_document, single_or_default_miss,
    // single_hit_with_more_than_one_match; Polecat single_value_queries.cs::single_async, single_or_default_async_no_result,
    // single_async_throws_on_multiple; Fisher querying_documents.cs::single_throws_when_more_than_one_matches,
    // a_terminal_predicate_filters_like_a_where
    [Fact]
    public async Task single_answers_one_match_and_throws_on_two()
    {
        RequireTerminators();
        await numbersAsync(1, 2, 2, 3);

        await using var query = QuerySession();

        (await Terminators.SingleAsync(query.Query<ComplianceLinqTarget>().Where(x => x.Number == 3), Cancellation))
            .Number.ShouldBe(3);
        (await Terminators.SingleOrDefaultAsync(query.Query<ComplianceLinqTarget>().Where(x => x.Number == 1),
            Cancellation))!.Number.ShouldBe(1);
        (await Terminators.SingleOrDefaultAsync(query.Query<ComplianceLinqTarget>().Where(x => x.Number == 9),
            Cancellation)).ShouldBeNull();

        await Should.ThrowAsync<InvalidOperationException>(() =>
            Terminators.SingleAsync(query.Query<ComplianceLinqTarget>().Where(x => x.Number == 2), Cancellation));
    }

    // Ported from: Marten single_operator.cs::single_miss; Polecat projected_single_value_tests.cs::
    // no_rows_is_what_each_operator_says_it_is
    [Fact]
    public async Task single_over_no_rows_throws()
    {
        RequireTerminators();
        await numbersAsync(1, 2);

        await using var query = QuerySession();
        await Should.ThrowAsync<InvalidOperationException>(() =>
            Terminators.SingleAsync(query.Query<ComplianceLinqTarget>().Where(x => x.Number == 9), Cancellation));
        await Should.ThrowAsync<InvalidOperationException>(() =>
            Terminators.SingleAsync(query.Query<ComplianceLinqTarget>().Where(x => x.Number == 9).Select(x => x.Number),
                Cancellation));
    }

    // Ported from: Marten single_operator.cs::single_hit_with_more_than_one_match_and_take_one_should_not_throw; Polecat
    // paged_aggregate_tests.cs::first_and_single_after_take_read_the_page, operators_after_paging_tests.cs::
    // single_values_after_a_reordered_or_filtered_page_read_that_page; Fisher operators_after_paging.cs::
    // a_terminal_does_not_lift_a_smaller_limit
    [Fact]
    public async Task first_and_single_after_take_read_the_page()
    {
        RequireTerminators();
        await numbersAsync(1, 2, 2, 3);

        await using var query = QuerySession();

        (await Terminators.SingleAsync(
                query.Query<ComplianceLinqTarget>().Where(x => x.Number == 2).Take(1), Cancellation))
            .Number.ShouldBe(2);
        (await Terminators.FirstAsync(query.Query<ComplianceLinqTarget>().OrderBy(x => x.Number).Skip(3).Take(1),
            Cancellation)).Number.ShouldBe(3);
        (await query.Query<ComplianceLinqTarget>().OrderBy(x => x.Number).Take(0).FirstOrDefaultAsync(Cancellation))
            .ShouldBeNull();
        await Should.ThrowAsync<InvalidOperationException>(() =>
            Terminators.FirstAsync(query.Query<ComplianceLinqTarget>().OrderBy(x => x.Number).Take(0), Cancellation));
    }

    // Ported from: Polecat additional_linq_operator_tests.cs::last_async_with_order_by, last_async_with_predicate,
    // last_or_default_async_with_descending_order, last_or_default_async_with_no_match, operators_after_paging_tests.cs::
    // last_after_a_page_is_the_last_row_of_the_page; Fisher aggregating_queries.cs::last_of_an_ordered_query,
    // last_of_a_paged_query_is_the_last_of_the_page, last_or_default_over_no_rows. Marten refuses Last().
    [Fact]
    public async Task last_reverses_the_ordering()
    {
        RequireTerminators();
        Require(theFixture.SupportsLinqLast, nameof(DocumentStorageComplianceFixture.SupportsLinqLast));

        await oneThroughAsync(10);

        await using var query = QuerySession();
        var ordered = query.Query<ComplianceLinqTarget>().OrderBy(x => x.Number);

        (await Terminators.LastAsync(ordered, Cancellation)).Number.ShouldBe(10);
        (await Terminators.LastAsync(query.Query<ComplianceLinqTarget>().OrderByDescending(x => x.Number), Cancellation))
            .Number.ShouldBe(1);
        (await Terminators.LastAsync(ordered.Take(3), Cancellation)).Number.ShouldBe(3);
        (await Terminators.LastAsync(
                query.Query<ComplianceLinqTarget>().Where(x => x.Number < 6).OrderBy(x => x.Number), Cancellation))
            .Number.ShouldBe(5);
        (await Terminators.LastOrDefaultAsync(
                query.Query<ComplianceLinqTarget>().OrderByDescending(x => x.Number), Cancellation))!
            .Number.ShouldBe(1);

        var none = query.Query<ComplianceLinqTarget>().Where(x => x.Number > 20).OrderBy(x => x.Number);
        (await Terminators.LastOrDefaultAsync(none, Cancellation)).ShouldBeNull();
        await Should.ThrowAsync<InvalidOperationException>(() => Terminators.LastAsync(none, Cancellation));
    }

    #endregion
}
