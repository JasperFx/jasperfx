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
/// <c>GroupBy</c> followed by a <c>Select</c> over the groups (jasperfx#1473): keys, the aggregates over a group,
/// <c>Where</c> before the grouping and <c>HAVING</c> after it, <c>Count(predicate)</c> inside a group (marten#5625),
/// the terminators over a grouped query, and ordering and paging the groups (marten#5557).
/// </summary>
/// <remarks>
/// <para>
/// Every fact follows the <c>GroupBy</c> with a <c>Select</c>: Fisher refuses a bare grouping and Marten requires the
/// projection, so a store-agnostic caller always writes one. Polecat ports Marten's <c>group_by_operator</c> line for
/// line, and Fisher's <c>grouping_queries</c> covers the same ground with its own data.
/// </para>
/// <para>
/// Left out, because the stores disagree: a <c>Sum</c> over a nullable member in a group whose values are all null
/// (Marten answers null, Polecat 0, Fisher null), a bare <c>GroupBy(...).CountAsync()</c> without a <c>Select</c>
/// (Polecat answers it, Fisher refuses it), and grouping keys whose order is store-specific (Guid keys).
/// </para>
/// </remarks>
[RequiresCapability(nameof(DocumentStorageComplianceFixture.SupportsLinqGroupBy))]
public abstract class LinqGroupByCompliance<TFixture> : LinqComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private void requireGroupBy()
        => Require(theFixture.SupportsLinqGroupBy, nameof(DocumentStorageComplianceFixture.SupportsLinqGroupBy));

    // Marten's group_by_operator data, as Polecat's group_by_operator ports it. Each colour's group has a different
    // size (Green 3, Blue 2, Red 1) and a different sum (Green 120, Red 60, Blue 30), so an ordering by either is
    // unambiguous. Category is the colour's name, for the string-keyed facts.
    private Task<IReadOnlyList<ComplianceLinqTarget>> seedAsync()
    {
        return SeedAsync(
            target(ComplianceLinqColor.Blue, 10, "alpha", 1.5),
            target(ComplianceLinqColor.Blue, 20, "alpha", 2.5),
            target(ComplianceLinqColor.Green, 30, "beta", 3.5),
            target(ComplianceLinqColor.Green, 40, "beta", 4.5),
            target(ComplianceLinqColor.Green, 50, "gamma", 5.5),
            target(ComplianceLinqColor.Red, 60, "gamma", 6.5));

        static ComplianceLinqTarget target(ComplianceLinqColor color, int number, string text, double value)
            => new()
            {
                Id = Guid.NewGuid(),
                Color = color,
                Category = color.ToString().ToLowerInvariant(),
                Number = number,
                String = text,
                Double = value,
                Decimal = number * 1.1m
            };
    }

    // Polecat's group_by_aggregate_predicate_tests data (the port of marten#5625): three groups whose counts under
    // a predicate differ from their sizes.
    private Task<IReadOnlyList<ComplianceLinqTarget>> seedForCountPredicatesAsync()
    {
        return SeedAsync(
            aged("alpha", 10, true),
            aged("alpha", 20, false),
            aged("beta", 40, true),
            aged("beta", 50, false),
            aged("beta", 60, true),
            aged("gamma", 70, false),
            aged("gamma", 71, false));

        static ComplianceLinqTarget aged(string name, int number, bool flag)
            => new() { Id = Guid.NewGuid(), String = name, Number = number, Flag = flag };
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_simple_key_with_count;
    // Polecat group_by_operator.cs::group_by_simple_key_with_count; Fisher grouping_queries.cs::group_and_count
    [Fact]
    public async Task group_by_a_key_and_count_each_group()
    {
        requireGroupBy();
        await seedAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByColorCount>(q =>
            q.GroupBy(x => x.Color).Select(g => new LinqGroupByColorCount { Color = g.Key, Count = g.Count() }));

        rows.Count.ShouldBe(3);
        rows.Single(x => x.Color == ComplianceLinqColor.Blue).Count.ShouldBe(2);
        rows.Single(x => x.Color == ComplianceLinqColor.Green).Count.ShouldBe(3);
        rows.Single(x => x.Color == ComplianceLinqColor.Red).Count.ShouldBe(1);
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_simple_key_with_sum;
    // Polecat group_by_operator.cs::group_by_simple_key_with_sum; Fisher grouping_queries.cs::every_aggregate_over_a_group
    [Fact]
    public async Task group_by_a_key_and_sum_each_group()
    {
        requireGroupBy();
        await seedAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByColorAggregates>(q =>
            q.GroupBy(x => x.Color)
                .Select(g => new LinqGroupByColorAggregates { Color = g.Key, Total = g.Sum(x => x.Number) }));

        rows.Count.ShouldBe(3);
        rows.Single(x => x.Color == ComplianceLinqColor.Blue).Total.ShouldBe(30);
        rows.Single(x => x.Color == ComplianceLinqColor.Green).Total.ShouldBe(120);
        rows.Single(x => x.Color == ComplianceLinqColor.Red).Total.ShouldBe(60);
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_simple_key_with_multiple_aggregates;
    // Polecat group_by_operator.cs::group_by_simple_key_with_multiple_aggregates;
    // Fisher grouping_queries.cs::every_aggregate_over_a_group
    [Fact]
    public async Task several_aggregates_over_one_group()
    {
        requireGroupBy();
        await seedAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByColorAggregates>(q =>
            q.GroupBy(x => x.Color).Select(g => new LinqGroupByColorAggregates
            {
                Color = g.Key,
                Count = g.Count(),
                Total = g.Sum(x => x.Number),
                Min = g.Min(x => x.Number),
                Max = g.Max(x => x.Number)
            }));

        rows.Count.ShouldBe(3);

        var blue = rows.Single(x => x.Color == ComplianceLinqColor.Blue);
        blue.Count.ShouldBe(2);
        blue.Total.ShouldBe(30);
        blue.Min.ShouldBe(10);
        blue.Max.ShouldBe(20);

        var green = rows.Single(x => x.Color == ComplianceLinqColor.Green);
        green.Count.ShouldBe(3);
        green.Total.ShouldBe(120);
        green.Min.ShouldBe(30);
        green.Max.ShouldBe(50);
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_with_average;
    // Polecat group_by_operator.cs::group_by_with_average; Fisher grouping_queries.cs::every_aggregate_over_a_group (Mean)
    [Fact]
    public async Task average_over_a_group()
    {
        requireGroupBy();
        await seedAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByColorAggregates>(q =>
            q.GroupBy(x => x.Color)
                .Select(g => new LinqGroupByColorAggregates { Color = g.Key, Average = g.Average(x => x.Double) }));

        rows.Count.ShouldBe(3);
        rows.Single(x => x.Color == ComplianceLinqColor.Blue).Average.ShouldBe(2.0, 0.01);
        rows.Single(x => x.Color == ComplianceLinqColor.Green).Average.ShouldBe(4.5, 0.01);
        rows.Single(x => x.Color == ComplianceLinqColor.Red).Average.ShouldBe(6.5, 0.01);
    }

    // Ported from: Polecat group_by_json_mapping_tests.cs::a_decimal_sum_and_average;
    // Fisher decimal_aggregates.cs::a_projected_group_sum_and_average_match_csharp,
    // grouping_queries.cs::every_aggregate_over_a_group (Fees)
    [Fact]
    public async Task a_decimal_sum_over_a_group_is_exact()
    {
        requireGroupBy();
        await seedAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByColorAggregates>(q =>
            q.GroupBy(x => x.Color)
                .Select(g => new LinqGroupByColorAggregates { Color = g.Key, DecimalTotal = g.Sum(x => x.Decimal) }));

        rows.Single(x => x.Color == ComplianceLinqColor.Blue).DecimalTotal.ShouldBe(33.0m);
        rows.Single(x => x.Color == ComplianceLinqColor.Green).DecimalTotal.ShouldBe(132.0m);
        rows.Single(x => x.Color == ComplianceLinqColor.Red).DecimalTotal.ShouldBe(66.0m);
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_string_key;
    // Polecat group_by_operator.cs::group_by_string_key; Fisher grouping_queries.cs::group_and_count
    [Fact]
    public async Task group_by_a_string_key()
    {
        requireGroupBy();
        await seedAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByStringCount>(q =>
            q.GroupBy(x => x.String).Select(g => new LinqGroupByStringCount { Key = g.Key, Count = g.Count() }));

        rows.Count.ShouldBe(3);
        rows.Single(x => x.Key == "alpha").Count.ShouldBe(2);
        rows.Single(x => x.Key == "beta").Count.ShouldBe(2);
        rows.Single(x => x.Key == "gamma").Count.ShouldBe(2);
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_composite_key;
    // Polecat group_by_operator.cs::group_by_composite_key; Fisher grouping_queries.cs::a_constructor_over_a_group
    [Fact]
    public async Task group_by_a_composite_key()
    {
        requireGroupBy();
        await seedAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByCompositeCount>(q =>
            q.GroupBy(x => new { x.Color, x.String })
                .Select(g => new LinqGroupByCompositeCount { Color = g.Key.Color, Text = g.Key.String, Count = g.Count() }));

        rows.Count.ShouldBe(4);
        rows.Single(x => x.Color == ComplianceLinqColor.Blue && x.Text == "alpha").Count.ShouldBe(2);
        rows.Single(x => x.Color == ComplianceLinqColor.Green && x.Text == "beta").Count.ShouldBe(2);
        rows.Single(x => x.Color == ComplianceLinqColor.Green && x.Text == "gamma").Count.ShouldBe(1);
        rows.Single(x => x.Color == ComplianceLinqColor.Red && x.Text == "gamma").Count.ShouldBe(1);
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_select_key_only;
    // Polecat group_by_operator.cs::group_by_select_key_only; Fisher grouping_queries.cs::the_key_alone
    [Fact]
    public async Task selecting_the_key_alone()
    {
        requireGroupBy();
        await seedAsync();

        var keys = await QueryAsync<ComplianceLinqTarget, ComplianceLinqColor>(q =>
            q.GroupBy(x => x.Color).Select(g => g.Key));

        keys.ShouldBe([ComplianceLinqColor.Blue, ComplianceLinqColor.Green, ComplianceLinqColor.Red], ignoreOrder: true);
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_with_long_count;
    // Polecat group_by_operator.cs::group_by_with_long_count;
    // Fisher grouped_count_predicates.cs::long_count_with_and_without_a_predicate
    [Fact]
    public async Task long_count_over_a_group()
    {
        requireGroupBy();
        await seedAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByColorAggregates>(q =>
            q.GroupBy(x => x.Color)
                .Select(g => new LinqGroupByColorAggregates { Color = g.Key, LongCount = g.LongCount() }));

        rows.Single(x => x.Color == ComplianceLinqColor.Blue).LongCount.ShouldBe(2L);
        rows.Single(x => x.Color == ComplianceLinqColor.Green).LongCount.ShouldBe(3L);
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_with_where_before_group;
    // Polecat group_by_operator.cs::group_by_with_where_before_group;
    // Fisher grouping_queries.cs::a_where_before_the_group_filters_rows
    [Fact]
    public async Task a_where_before_the_group_filters_rows()
    {
        requireGroupBy();
        await seedAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByColorCount>(q =>
            q.Where(x => x.Number > 20)
                .GroupBy(x => x.Color)
                .Select(g => new LinqGroupByColorCount { Color = g.Key, Count = g.Count() }));

        // Blue's 10 and 20 are both filtered out before grouping, so Blue has no group at all
        rows.Count.ShouldBe(2);
        rows.Single(x => x.Color == ComplianceLinqColor.Green).Count.ShouldBe(3);
        rows.Single(x => x.Color == ComplianceLinqColor.Red).Count.ShouldBe(1);
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_with_having;
    // Polecat group_by_operator.cs::group_by_with_having; Fisher grouping_queries.cs::a_where_after_the_group_becomes_having
    [Fact]
    public async Task a_where_after_the_group_filters_groups()
    {
        requireGroupBy();
        await seedAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByColorCount>(q =>
            q.GroupBy(x => x.Color)
                .Where(g => g.Count() > 1)
                .Select(g => new LinqGroupByColorCount { Color = g.Key, Count = g.Count() }));

        rows.Count.ShouldBe(2);
        rows.ShouldNotContain(x => x.Color == ComplianceLinqColor.Red);
    }

    // Ported from: Polecat group_by_terminal_operator_tests.cs::two_wheres_each_become_having_clauses;
    // Fisher grouping_queries.cs::having_composes_and_reverses;
    // Marten grouped_projection_ordering.cs::ordering_survives_a_having_clause
    [Fact]
    public async Task having_clauses_compose_and_reverse()
    {
        requireGroupBy();
        await seedAsync();

        var compound = await QueryAsync<ComplianceLinqTarget, string>(q =>
            q.GroupBy(x => x.Category)
                .Where(g => g.Count() > 1 && g.Max(x => x.Number) > 40)
                .Select(g => g.Key));
        compound.ShouldBe(["green"]);

        var reversed = await QueryAsync<ComplianceLinqTarget, string>(q =>
            q.GroupBy(x => x.Category)
                .Where(g => 1 < g.Count())
                .Select(g => g.Key)
                .OrderBy(x => x));
        reversed.ShouldBe(["blue", "green"]);

        var twoWheres = await QueryAsync<ComplianceLinqTarget, string>(q =>
            q.GroupBy(x => x.Category)
                .Where(g => g.Count() > 1)
                .Where(g => g.Sum(x => x.Number) > 50)
                .Select(g => g.Key));
        twoWheres.ShouldBe(["green"]);
    }

    // Ported from: Marten Operators/group_by_predicate_aggregates.cs::scalar_key_count_null_predicate,
    // predicates_use_normal_where_translation_and_parameters;
    // Polecat group_by_aggregate_predicate_tests.cs::a_count_predicate_in_select_counts_only_what_matches;
    // Fisher grouped_count_predicates.cs::count_with_a_boolean_predicate
    [Fact]
    public async Task count_with_a_predicate_counts_only_the_matching_rows_of_a_group()
    {
        requireGroupBy();
        await seedForCountPredicatesAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByStringCount>(q =>
            q.GroupBy(x => x.String)
                .Select(g => new LinqGroupByStringCount { Key = g.Key, Count = g.Count(x => x.Number > 30) }));

        rows.Single(x => x.Key == "alpha").Count.ShouldBe(0);
        rows.Single(x => x.Key == "beta").Count.ShouldBe(3);
        rows.Single(x => x.Key == "gamma").Count.ShouldBe(2);
    }

    // Ported from: Polecat group_by_aggregate_predicate_tests.cs::a_scalar_count_predicate;
    // Marten group_by_predicate_aggregates.cs::scalar_aggregate_projections_keep_count_and_long_count_types
    [Fact]
    public async Task a_scalar_count_predicate_over_each_group()
    {
        requireGroupBy();
        await seedForCountPredicatesAsync();

        var counts = await QueryAsync<ComplianceLinqTarget, int>(q =>
            q.GroupBy(x => x.String).Select(g => g.Count(x => x.Number > 45)));

        counts.OrderBy(x => x).ShouldBe([0, 2, 2]);
    }

    // Ported from: Marten Operators/group_by_predicate_aggregates.cs::scalar_key_long_count_null_predicate;
    // Polecat group_by_aggregate_predicate_tests.cs::a_long_count_predicate;
    // Fisher grouped_count_predicates.cs::long_count_with_and_without_a_predicate
    [Fact]
    public async Task long_count_with_a_predicate_over_a_group()
    {
        requireGroupBy();
        await seedForCountPredicatesAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByStringCount>(q =>
            q.GroupBy(x => x.String)
                .Select(g => new LinqGroupByStringCount { Key = g.Key, LongCount = g.LongCount(x => x.Number > 30) }));

        rows.Single(x => x.Key == "alpha").LongCount.ShouldBe(0L);
        rows.Single(x => x.Key == "beta").LongCount.ShouldBe(3L);
    }

    // Ported from: Polecat group_by_aggregate_predicate_tests.cs::two_predicates_in_one_projection_stay_independent,
    // a_compound_predicate; Fisher grouped_count_predicates.cs::several_columns_of_different_kinds_stay_in_their_slots,
    // count_with_a_null_test_and_a_compound_predicate
    [Fact]
    public async Task several_count_predicates_in_one_projection_stay_independent()
    {
        requireGroupBy();
        await seedForCountPredicatesAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByCountPredicateRow>(q =>
            q.GroupBy(x => x.String).Select(g => new LinqGroupByCountPredicateRow
            {
                Key = g.Key,
                Young = g.Count(x => x.Number < 50),
                Old = g.Count(x => x.Number >= 50),
                Middle = g.Count(x => x.Number > 40 && x.Number < 60),
                Flagged = g.Count(x => x.Flag),
                All = g.Count()
            }));

        var beta = rows.Single(x => x.Key == "beta");
        beta.Young.ShouldBe(1);
        beta.Old.ShouldBe(2);
        beta.Middle.ShouldBe(1);
        beta.Flagged.ShouldBe(2);
        beta.All.ShouldBe(3);

        var gamma = rows.Single(x => x.Key == "gamma");
        gamma.Young.ShouldBe(0);
        gamma.Old.ShouldBe(2);
        gamma.Flagged.ShouldBe(0);
    }

    // Ported from: Polecat group_by_aggregate_predicate_tests.cs::a_count_predicate_in_having_filters_the_groups;
    // Fisher grouped_count_predicates.cs::a_filtered_count_in_a_having
    [Fact]
    public async Task a_count_predicate_in_a_having_filters_the_groups()
    {
        requireGroupBy();
        Require(theFixture.SupportsCountPredicatesInHaving, nameof(DocumentStorageComplianceFixture.SupportsCountPredicatesInHaving));
        await seedForCountPredicatesAsync();

        var keys = await QueryAsync<ComplianceLinqTarget, string>(q =>
            q.GroupBy(x => x.String)
                .Where(g => g.Count(x => x.Number > 30) >= 1)
                .Select(g => g.Key));

        keys.ShouldBe(["beta", "gamma"], ignoreOrder: true);
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_count (#4278);
    // Polecat group_by_terminal_operator_tests.cs::count_counts_the_groups_rather_than_the_rows;
    // Fisher grouping_queries.cs::grouping_composes_with_paging_and_the_terminals
    [Fact]
    public async Task count_after_a_grouping_counts_the_groups()
    {
        requireGroupBy();
        await seedAsync();

        await using var session = QuerySession();
        var count = await session.Query<ComplianceLinqTarget>()
            .GroupBy(x => x.Color)
            .Select(g => g.Key)
            .CountAsync(Cancellation);

        count.ShouldBe(3);
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_long_count (#4278);
    // Polecat group_by_terminal_operator_tests.cs::long_count
    [Fact]
    public async Task long_count_after_a_grouping_counts_the_groups()
    {
        requireGroupBy();
        RequireTerminators();
        await seedAsync();

        await using var session = QuerySession();
        var count = await Terminators.LongCountAsync(
            session.Query<ComplianceLinqTarget>().GroupBy(x => x.Color).Select(g => g.Key), Cancellation);

        count.ShouldBe(3L);
    }

    // Ported from: Polecat group_by_terminal_operator_tests.cs::any_is_true_with_groups_and_false_without,
    // count_of_no_groups; Fisher grouping_queries.cs::grouping_composes_with_paging_and_the_terminals
    [Fact]
    public async Task any_and_count_over_groups_and_over_no_groups()
    {
        requireGroupBy();
        await seedAsync();

        await using var session = QuerySession();

        (await session.Query<ComplianceLinqTarget>().GroupBy(x => x.Color).Select(g => g.Key).AnyAsync(Cancellation))
            .ShouldBeTrue();

        (await session.Query<ComplianceLinqTarget>().GroupBy(x => x.Color)
            .Where(g => g.Count() > 5).Select(g => g.Key).AnyAsync(Cancellation)).ShouldBeFalse();

        (await session.Query<ComplianceLinqTarget>().Where(x => x.Number > 1000)
            .GroupBy(x => x.Color).Select(g => g.Key).CountAsync(Cancellation)).ShouldBe(0);
    }

    // Ported from: Polecat group_by_terminal_operator_tests.cs::first_of_a_projection;
    // Fisher grouping_queries.cs::grouping_composes_with_paging_and_the_terminals (FirstAsync after an ordering by count)
    [Fact]
    public async Task first_of_groups_ordered_by_their_size()
    {
        requireGroupBy();
        await seedAsync();

        await using var session = QuerySession();
        var largest = await session.Query<ComplianceLinqTarget>()
            .GroupBy(x => x.Category)
            .Select(g => new LinqGroupByStringCount { Key = g.Key, Count = g.Count() })
            .OrderByDescending(x => x.Count)
            .FirstOrDefaultAsync(Cancellation);

        largest.ShouldNotBeNull();
        largest.Key.ShouldBe("green");
        largest.Count.ShouldBe(3);
    }

    // Ported from: Marten Operators/grouped_projection_ordering.cs::scalar_string_key_ordered_ascending,
    // scalar_string_key_ordered_descending; Polecat group_by_ordering_tests.cs::by_the_key_it_selected,
    // by_the_key_descending; Fisher grouping_queries.cs::the_key_alone
    [Fact]
    public async Task ordering_the_selected_keys()
    {
        requireGroupBy();
        await seedAsync();

        (await QueryAsync<ComplianceLinqTarget, string>(q =>
                q.GroupBy(x => x.Category).Select(g => g.Key).OrderBy(x => x)))
            .ShouldBe(["blue", "green", "red"]);

        (await QueryAsync<ComplianceLinqTarget, string>(q =>
                q.GroupBy(x => x.Category).Select(g => g.Key).OrderByDescending(x => x)))
            .ShouldBe(["red", "green", "blue"]);
    }

    // Ported from: Marten Operators/grouped_projection_ordering.cs::scalar_count_ordered_descending,
    // scalar_count_ordered_ascending, scalar_sum_ordered_descending;
    // Polecat group_by_ordering_tests.cs::by_the_scalar_it_selected, by_a_scalar_sum;
    // Fisher grouping_queries.cs::ordering_by_an_aggregate
    [Fact]
    public async Task ordering_a_scalar_aggregate_projection()
    {
        requireGroupBy();
        await seedAsync();

        (await QueryAsync<ComplianceLinqTarget, int>(q =>
                q.GroupBy(x => x.Category).Select(g => g.Count()).OrderByDescending(x => x)))
            .ShouldBe([3, 2, 1]);

        (await QueryAsync<ComplianceLinqTarget, int>(q =>
                q.GroupBy(x => x.Category).Select(g => g.Count()).OrderBy(x => x)))
            .ShouldBe([1, 2, 3]);

        (await QueryAsync<ComplianceLinqTarget, int>(q =>
                q.GroupBy(x => x.Category).Select(g => g.Sum(x => x.Number)).OrderByDescending(x => x)))
            .ShouldBe([120, 60, 30]);
    }

    // Ported from: Marten Operators/grouped_projection_ordering.cs::anonymous_projection_ordered_by_aggregate;
    // Polecat group_by_ordering_tests.cs::by_a_projected_member, by_a_renamed_member_of_a_projected_dto;
    // Fisher grouping_queries.cs::ordering_by_an_aggregate
    [Fact]
    public async Task ordering_a_projection_by_one_of_its_aggregates()
    {
        requireGroupBy();
        await seedAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqGroupByRollup>(q =>
            q.GroupBy(x => x.Category)
                .Select(g => new LinqGroupByRollup { Name = g.Key, Total = g.Sum(x => x.Number), Smallest = g.Min(x => x.Number) })
                .OrderByDescending(x => x.Total));

        rows.Select(x => x.Name).ShouldBe(["green", "red", "blue"]);
        rows.Select(x => x.Total).ShouldBe([120, 60, 30]);
    }

    // Ported from: Marten Operators/grouped_projection_ordering.cs::scalar_key_ordered_and_paged,
    // scalar_aggregate_ordered_and_paged_takes_the_right_page,
    // group_by_operator.cs::order_and_page_a_grouped_projection_by_renamed_aggregate_and_key;
    // Polecat group_by_ordering_tests.cs::with_skip_and_take, with_take_alone;
    // Fisher grouping_queries.cs::grouping_composes_with_paging_and_the_terminals
    [Fact]
    public async Task ordering_and_paging_the_groups_takes_the_right_page()
    {
        requireGroupBy();
        await seedAsync();

        static IQueryable<LinqGroupByRollup> grouped(IQueryable<ComplianceLinqTarget> q)
            => q.Where(x => x.Number >= 10)
                .GroupBy(x => x.Category)
                .Select(g => new LinqGroupByRollup { Name = g.Key, Total = g.Sum(x => x.Number), Smallest = g.Min(x => x.Number) });

        var middle = await QueryAsync<ComplianceLinqTarget, LinqGroupByRollup>(q =>
            grouped(q).OrderByDescending(x => x.Total).Skip(1).Take(1));
        middle.Single().Name.ShouldBe("red");
        middle.Single().Total.ShouldBe(60);
        middle.Single().Smallest.ShouldBe(60);

        var first = await QueryAsync<ComplianceLinqTarget, LinqGroupByRollup>(q =>
            grouped(q).OrderByDescending(x => x.Total).Take(1));
        first.Single().Name.ShouldBe("green");

        var last = await QueryAsync<ComplianceLinqTarget, LinqGroupByRollup>(q =>
            grouped(q).OrderByDescending(x => x.Total).Skip(2).Take(1));
        last.Single().Name.ShouldBe("blue");

        var keys = await QueryAsync<ComplianceLinqTarget, string>(q =>
            q.GroupBy(x => x.Category).Select(g => g.Key).OrderBy(x => x).Skip(1).Take(2));
        keys.ShouldBe(["green", "red"]);
    }

    // Ported from: Polecat group_by_ordering_tests.cs::by_the_group_itself_before_the_select;
    // Fisher grouping_queries.cs::the_key_alone, grouping_composes_with_paging_and_the_terminals.
    // Marten has no test of an ordering placed between the GroupBy and the Select.
    [Fact]
    public async Task ordering_the_groups_before_the_select()
    {
        requireGroupBy();
        Require(theFixture.SupportsOrderingGroupsBeforeTheSelect, nameof(DocumentStorageComplianceFixture.SupportsOrderingGroupsBeforeTheSelect));
        await seedAsync();

        (await QueryAsync<ComplianceLinqTarget, string>(q =>
                q.GroupBy(x => x.Category).OrderBy(g => g.Key).Select(g => g.Key)))
            .ShouldBe(["blue", "green", "red"]);

        (await QueryAsync<ComplianceLinqTarget, string>(q =>
                q.GroupBy(x => x.Category).OrderByDescending(g => g.Count()).Select(g => g.Key)))
            .ShouldBe(["green", "blue", "red"]);
    }

    // Ported from: Marten Operators/grouped_projection_ordering.cs::ordering_by_a_member_the_projection_did_not_select_is_refused;
    // Polecat group_by_ordering_tests.cs::a_member_the_projection_does_not_have_is_refused
    [Fact]
    public async Task ordering_by_a_member_the_projection_did_not_set_is_refused()
    {
        requireGroupBy();
        await seedAsync();

        await ShouldBeRefusedAsync<ComplianceLinqTarget, LinqGroupByRollup>(q =>
            q.GroupBy(x => x.Category)
                .Select(g => new LinqGroupByRollup { Name = g.Key, Total = g.Sum(x => x.Number) })
                .OrderBy(x => x.Smallest));
    }

    // ---------------------------------------------------------------- jasperfx#1562: anonymous-type projections

    private void requireAnonymousProjections()
    {
        requireGroupBy();
        Require(theFixture.SupportsAnonymousTypeGroupByProjections,
            nameof(DocumentStorageComplianceFixture.SupportsAnonymousTypeGroupByProjections));
    }

    // The member-init facts above, projected into anonymous types instead, which a store may parse separately.
    // Ported from: Marten Operators/group_by_operator.cs::group_by_simple_key_with_multiple_aggregates;
    // Fisher grouping_queries.cs (anonymous projections of a group's aggregates)
    [Fact]
    public async Task several_aggregates_over_one_group_into_an_anonymous_type()
    {
        requireAnonymousProjections();
        await seedAsync();

        var rows = await QueryAsync((IQueryable<ComplianceLinqTarget> q) => q.GroupBy(x => x.Color).Select(g => new
        {
            Color = g.Key,
            Count = g.Count(),
            Total = g.Sum(x => x.Number),
            Min = g.Min(x => x.Number),
            Max = g.Max(x => x.Number)
        }));

        rows.Count.ShouldBe(3);

        var blue = rows.Single(x => x.Color == ComplianceLinqColor.Blue);
        blue.Count.ShouldBe(2);
        blue.Total.ShouldBe(30);
        blue.Min.ShouldBe(10);
        blue.Max.ShouldBe(20);

        var green = rows.Single(x => x.Color == ComplianceLinqColor.Green);
        green.Count.ShouldBe(3);
        green.Total.ShouldBe(120);
        green.Min.ShouldBe(30);
        green.Max.ShouldBe(50);
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_with_average
    [Fact]
    public async Task average_over_a_group_into_an_anonymous_type()
    {
        requireAnonymousProjections();
        await seedAsync();

        var rows = await QueryAsync((IQueryable<ComplianceLinqTarget> q) =>
            q.GroupBy(x => x.Color).Select(g => new { Color = g.Key, Avg = g.Average(x => x.Double) }));

        rows.Count.ShouldBe(3);
        rows.Single(x => x.Color == ComplianceLinqColor.Blue).Avg.ShouldBe(2.0, tolerance: 0.01);
        rows.Single(x => x.Color == ComplianceLinqColor.Green).Avg.ShouldBe(4.5, tolerance: 0.01);
        rows.Single(x => x.Color == ComplianceLinqColor.Red).Avg.ShouldBe(6.5, tolerance: 0.01);
    }

    // Ported from: Marten Operators/group_by_operator.cs::group_by_with_long_count
    [Fact]
    public async Task long_count_over_a_group_into_an_anonymous_type()
    {
        requireAnonymousProjections();
        await seedAsync();

        var rows = await QueryAsync((IQueryable<ComplianceLinqTarget> q) =>
            q.GroupBy(x => x.Color).Select(g => new { Color = g.Key, Count = g.LongCount() }));

        rows.Count.ShouldBe(3);
        rows.Single(x => x.Color == ComplianceLinqColor.Blue).Count.ShouldBe(2L);
        rows.Single(x => x.Color == ComplianceLinqColor.Green).Count.ShouldBe(3L);
    }
}

public class LinqGroupByColorCount
{
    public ComplianceLinqColor Color { get; set; }
    public int Count { get; set; }
}

public class LinqGroupByColorAggregates
{
    public ComplianceLinqColor Color { get; set; }
    public int Count { get; set; }
    public long LongCount { get; set; }
    public int Total { get; set; }
    public decimal DecimalTotal { get; set; }
    public int Min { get; set; }
    public int Max { get; set; }
    public double Average { get; set; }
}

public class LinqGroupByStringCount
{
    public string Key { get; set; } = string.Empty;
    public int Count { get; set; }
    public long LongCount { get; set; }
}

public class LinqGroupByCompositeCount
{
    public ComplianceLinqColor Color { get; set; }
    public string Text { get; set; } = string.Empty;
    public int Count { get; set; }
}

public class LinqGroupByCountPredicateRow
{
    public string Key { get; set; } = string.Empty;
    public int Young { get; set; }
    public int Old { get; set; }
    public int Middle { get; set; }
    public int Flagged { get; set; }
    public int All { get; set; }
}

public class LinqGroupByRollup
{
    public string Name { get; set; } = string.Empty;
    public int Total { get; set; }
    public int Smallest { get; set; }
}
