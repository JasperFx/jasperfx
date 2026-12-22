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
/// Projections through <c>Query&lt;T&gt;()</c> (jasperfx#1473): <c>Select</c> to a scalar, an anonymous type, a DTO or
/// a nested object; computed top-level projections (marten#5942); <c>Distinct</c> and <c>DistinctBy</c>; and
/// <c>SelectMany</c> over child collections with the paging and operators around it (marten#5928, marten#5933,
/// marten#5921, marten#5941).
/// </summary>
/// <remarks>
/// Every fact is behaviour at least two of Marten, Polecat and Fisher already test, most of it ported bug for bug with
/// LINQ to Objects as the oracle; each fact names its sources. A projection a store refuses where another computes it
/// (untranslatable expressions, a projection of constants only) is left out rather than pinned, and the operators
/// Fisher refuses after a projection sit behind <see cref="DocumentStorageComplianceFixture.SupportsWhereAfterSelect" />.
/// </remarks>
public abstract class LinqSelectCompliance<TFixture> : LinqComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static ComplianceLinqTarget Target(int number, string text, decimal amount = 0,
        ComplianceLinqColor color = ComplianceLinqColor.Red, bool flag = false) => new()
    {
        Id = Guid.NewGuid(),
        Number = number,
        String = text,
        Decimal = amount,
        Color = color,
        Flag = flag,
        OtherGuid = Guid.NewGuid(),
        Inner = new ComplianceLinqInner { Number = number * 10, String = "inner-" + text, City = text + "ville" }
    };

    /// <summary>
    /// <see cref="LinqComplianceSuite{TFixture}.QueryAsync{T,TResult}" /> over <see cref="ComplianceLinqTarget" />, so the
    /// result type of an anonymous projection is inferred.
    /// </summary>
    private Task<IReadOnlyList<TResult>> queryTargetsAsync<TResult>(
        Func<IQueryable<ComplianceLinqTarget>, IQueryable<TResult>> query) => QueryAsync(query);

    private Task<IReadOnlyList<ComplianceLinqTarget>> fiveTargetsAsync() => SeedAsync(
        Target(30, "charlie", 1.5m, ComplianceLinqColor.Blue),
        Target(25, "alice", 2.25m, ComplianceLinqColor.Green, true),
        Target(35, "bob", 10m, ComplianceLinqColor.Red, true),
        Target(28, "diana", 0.75m, ComplianceLinqColor.Yellow),
        Target(22, "eve", 3m, ComplianceLinqColor.Blue, true));

    // ---------------------------------------------------------------------------------------------------------------
    // Select shapes
    // ---------------------------------------------------------------------------------------------------------------

    // Ported from: Marten Acceptance/select_clause_usage.cs::use_select_in_query_for_one_field; Polecat
    // select_projections.cs::select_scalar_string, select_scalar_int; Fisher projecting_queries.cs::a_scalar_projection
    [Fact]
    public async Task select_a_scalar_member()
    {
        var docs = await fiveTargetsAsync();

        (await QueryAsync<ComplianceLinqTarget, string>(q => q.OrderBy(x => x.String).Select(x => x.String)))
            .ShouldBe(new[] { "alice", "bob", "charlie", "diana", "eve" });

        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs, q => q.Select(x => x.Number));
    }

    // Ported from: Marten Acceptance/select_clause_usage.cs::use_select_to_transform_to_an_anonymous_type_async,
    // Acceptance/select_clauses.cs::run_query; Polecat select_projections.cs::select_anonymous_type, select_with_where;
    // Fisher projecting_queries.cs::an_anonymous_type
    [Fact]
    public async Task select_to_an_anonymous_type()
    {
        var docs = await fiveTargetsAsync();

        var bob = await queryTargetsAsync(q => q.Where(x => x.String == "bob").Select(x => new { x.String, x.Number }));
        bob.ShouldBe(new[] { new { String = "bob", Number = 35 } });

        await ShouldMatchLinqToObjectsAsync(docs,
            q => q.OrderBy(x => x.Number).Select(x => new { x.Number, Name = x.String, x.Flag }));
    }

    // Ported from: Marten Acceptance/select_clause_usage.cs::use_select_to_another_type; Polecat
    // select_projections.cs::select_dto_type; Fisher projecting_queries.cs::an_object_initialiser
    [Fact]
    public async Task select_to_a_type_through_an_object_initializer()
    {
        var docs = await fiveTargetsAsync();

        var actual = await QueryAsync<ComplianceLinqTarget, LinqSelectSummary>(q => q.OrderBy(x => x.Number)
            .Select(x => new LinqSelectSummary { Name = x.String, Number = x.Number, Amount = x.Decimal }));

        actual.Select(x => (x.Name, x.Number, x.Amount)).ShouldBe(docs.OrderBy(x => x.Number)
            .Select(x => (x.String, x.Number, x.Decimal)).ToList());
    }

    // Ported from: Marten Acceptance/select_clause_usage.cs::transform_with_deep_properties_to_type_using_constructor;
    // Fisher projecting_queries.cs::a_constructor; Polecat select_projections.cs::select_dto_type
    [Fact]
    public async Task select_to_a_record_through_its_constructor()
    {
        var docs = await fiveTargetsAsync();

        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number)
            .Select(x => new LinqSelectPair(x.Number, x.String)));
        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number)
            .Select(x => new LinqSelectPair(x.Inner!.Number, x.Inner.City)));
    }

    // Ported from: Marten Acceptance/select_clause_usage.cs::transform_with_deep_properties; Fisher
    // projecting_queries.cs::a_nested_member_projects; Polecat projected_member_tests.cs::a_whole_object_member_can_be_projected
    [Fact]
    public async Task select_a_nested_member()
    {
        var docs = await fiveTargetsAsync();

        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.Inner!.Number));
        await ShouldMatchLinqToObjectsAsync(docs,
            q => q.OrderBy(x => x.Number).Select(x => new { x.Number, City = x.Inner!.City }));
    }

    // Ported from: Fisher projecting_queries.cs::projected_values_use_the_same_conversions_a_document_read_does; Polecat
    // projected_single_value_tests.cs::every_kind_of_scalar_reads_as_its_own_type; Marten
    // Acceptance/select_clauses.cs::run_query (enum, decimal, Guid members in a projection)
    [Fact]
    public async Task projected_values_read_as_a_loaded_document_reads_them()
    {
        var docs = await fiveTargetsAsync();

        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.Color));
        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.Decimal));
        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.OtherGuid));
        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.Flag));
        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number)
            .Select(x => new { x.Color, x.Decimal, x.OtherGuid, x.Flag }));
    }

    // Ported from: Fisher projecting_queries.cs::a_projection_composes_with_where_order_and_paging; Polecat
    // select_projections.cs::select_with_where; Marten Acceptance/select_clauses.cs::run_query
    [Fact]
    public async Task a_projection_composes_with_where_ordering_and_paging()
    {
        var docs = await fiveTargetsAsync();

        await ShouldMatchLinqToObjectsAsync(docs, q => q.Where(x => x.Number > 22).OrderByDescending(x => x.Number)
            .Skip(1).Take(2).Select(x => new { x.String, x.Number }));
    }

    // Ported from: Marten Acceptance/select_clause_usage.cs::use_select_in_query_for_one_object_property; Polecat
    // projected_member_tests.cs::a_whole_object_member_can_be_projected,
    // projected_single_value_tests.cs::a_projected_object_comes_back_as_itself; Fisher
    // projecting_object_members.cs::an_object_member, a_missing_object_comes_back_null
    [Fact]
    public async Task select_a_whole_object_member()
    {
        var docs = (await fiveTargetsAsync()).ToList();

        var empty = Target(40, "frank");
        empty.Inner = null;
        await PersistAsync(empty);
        docs.Add(empty);

        var actual = await QueryAsync<ComplianceLinqTarget, ComplianceLinqInner?>(q =>
            q.OrderBy(x => x.Number).Select(x => x.Inner));

        actual.Select(x => x?.City).ShouldBe(docs.OrderBy(x => x.Number).Select(x => x.Inner?.City).ToList());
        actual.Select(x => x?.Number).ShouldBe(docs.OrderBy(x => x.Number).Select(x => x.Inner?.Number).ToList());
    }

    // Ported from: Marten Acceptance/select_clauses.cs::run_query (arrays and child collections in a projection); Fisher
    // projecting_object_members.cs::a_collection_of_primitives, a_collection_of_objects, inside_an_anonymous_type_and_a_named_one
    [Fact]
    public async Task select_a_collection_member()
    {
        await SeedAsync(
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(), Number = 1, Tags = ["red", "green"],
                Children = [new ComplianceLinqChild { Name = "kid", Number = 7 }]
            },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, Tags = [] });

        var tags = await QueryAsync<ComplianceLinqTarget, List<string>>(q => q.OrderBy(x => x.Number).Select(x => x.Tags));
        tags.Count.ShouldBe(2);
        tags[0].ShouldBe(new[] { "red", "green" });
        tags[1].ShouldBeEmpty();

        var children = await QueryAsync<ComplianceLinqTarget, List<ComplianceLinqChild>>(q =>
            q.OrderBy(x => x.Number).Select(x => x.Children));
        children[0].Single().Name.ShouldBe("kid");
        children[0].Single().Number.ShouldBe(7);
        children[1].ShouldBeEmpty();

        var both = await queryTargetsAsync(q => q.Where(x => x.Number == 1).Select(x => new { x.Number, Count = x.Tags.Count }));
        both.ShouldBe(new[] { new { Number = 1, Count = 2 } });
    }

    // Ported from: Polecat projected_single_value_tests.cs::a_scalar_comes_back_as_itself_from_every_operator; Marten
    // Acceptance/select_clause_usage.cs::use_select_in_query_for_one_field_and_first; Fisher
    // projecting_queries.cs::the_terminals_work_over_a_projection
    [Fact]
    public async Task the_shared_terminals_over_a_scalar_projection()
    {
        await fiveTargetsAsync();

        await using var session = QuerySession();
        var names = session.Query<ComplianceLinqTarget>().OrderBy(x => x.Number).Select(x => x.String);

        (await names.FirstOrDefaultAsync(Cancellation)).ShouldBe("eve");
        (await names.CountAsync(Cancellation)).ShouldBe(5);
        (await names.AnyAsync(Cancellation)).ShouldBeTrue();
        (await session.Query<ComplianceLinqTarget>().Where(x => x.Number > 100).Select(x => x.String)
            .FirstOrDefaultAsync(Cancellation)).ShouldBeNull();
    }

    // Ported from: Polecat projected_single_value_tests.cs::two_rows_is_too_many_for_single; Marten
    // Acceptance/select_clause_usage.cs::use_select_to_another_type_with_first; Fisher
    // projecting_queries.cs::the_terminals_work_over_a_projection
    [Fact]
    public async Task first_and_single_over_a_scalar_projection()
    {
        RequireTerminators();
        await fiveTargetsAsync();

        await using var session = QuerySession();
        var names = session.Query<ComplianceLinqTarget>().OrderBy(x => x.Number).Select(x => x.String);

        (await Terminators.FirstAsync(names, Cancellation)).ShouldBe("eve");
        (await Terminators.SingleAsync(
            session.Query<ComplianceLinqTarget>().Where(x => x.Number == 35).Select(x => x.String), Cancellation))
            .ShouldBe("bob");

        await Should.ThrowAsync<InvalidOperationException>(() => Terminators.SingleAsync(
            session.Query<ComplianceLinqTarget>().Where(x => x.Number > 29).Select(x => x.String), Cancellation));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // marten#5942: computed top-level projections
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly string[] Pool = ["alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf"];

    private Task<IReadOnlyList<ComplianceLinqTarget>> computedTargetsAsync()
        => SeedAsync(new[] { 3, 8, 1, 6, 4, 7, 2, 5, 10, 9 }.Select(i => new ComplianceLinqTarget
        {
            Id = Guid.NewGuid(),
            Number = i,
            String = Pool[i % Pool.Length] + i
        }).ToArray());

    /// <summary>
    /// The Marten and Polecat harness for marten#5942: the rows, then the terminators, each against LINQ to Objects.
    /// </summary>
    private async Task computedMatchesAsync<T>(IReadOnlyList<ComplianceLinqTarget> docs,
        Func<IQueryable<ComplianceLinqTarget>, IQueryable<T>> query, bool ordered, string description)
    {
        var expected = query(docs.AsQueryable()).ToList();

        await using var session = QuerySession();
        var actual = await query(session.Query<ComplianceLinqTarget>()).ToListAsync(Cancellation);

        if (ordered)
        {
            actual.ShouldBe(expected, description);
        }
        else
        {
            actual.ShouldBe(expected, ignoreOrder: true, customMessage: description);
        }

        (await query(session.Query<ComplianceLinqTarget>()).CountAsync(Cancellation)).ShouldBe(expected.Count, description);
        (await query(session.Query<ComplianceLinqTarget>()).AnyAsync(Cancellation)).ShouldBe(expected.Any(), description);

        if (theFixture.SupportsLinqTerminators)
        {
            (await Terminators.LongCountAsync(query(session.Query<ComplianceLinqTarget>()), Cancellation))
                .ShouldBe(expected.LongCount(), description);
        }

        if (!ordered) return;

        (await query(session.Query<ComplianceLinqTarget>()).FirstOrDefaultAsync(Cancellation))
            .ShouldBe(expected.FirstOrDefault(), description);

        if (expected.Any() && theFixture.SupportsLinqTerminators)
        {
            (await Terminators.FirstAsync(query(session.Query<ComplianceLinqTarget>()), Cancellation))
                .ShouldBe(expected.First(), description);
        }
    }

    private Task computedCombinationAsync<TResult>(IReadOnlyList<ComplianceLinqTarget> docs, string combination,
        Expression<Func<ComplianceLinqTarget, TResult>> select, Expression<Func<TResult, bool>> after)
    {
        return combination switch
        {
            "plain" => computedMatchesAsync(docs, q => q.OrderBy(x => x.Number).Select(select), true, combination),
            "unordered" => computedMatchesAsync(docs, q => q.Select(select), false, combination),
            "where_before" => computedMatchesAsync(docs,
                q => q.Where(x => x.Number > 3).OrderBy(x => x.Number).Select(select), true, combination),
            "take_after" => computedMatchesAsync(docs, q => q.OrderBy(x => x.Number).Select(select).Take(4), true,
                combination),
            "skip_take_before" => computedMatchesAsync(docs,
                q => q.OrderBy(x => x.Number).Skip(2).Take(5).Select(select), true, combination),
            "skip_take_before_and_after" => computedMatchesAsync(docs,
                q => q.OrderBy(x => x.Number).Skip(2).Take(5).Select(select).Skip(1).Take(2), true, combination),
            "nothing" => computedMatchesAsync(docs,
                q => q.Where(x => x.Number > 100).OrderBy(x => x.Number).Select(select), true, combination),

            // Operators that read the computed value itself: Fisher computes a projection like this in .NET and so
            // refuses any operator over it.
            "where_after" => computedMatchesAsync(docs, q => q.OrderBy(x => x.Number).Select(select).Where(after), true,
                combination),
            "order_by_after" => computedMatchesAsync(docs, q => q.Select(select).OrderBy(r => r), true, combination),
            "order_by_descending_after" => computedMatchesAsync(docs, q => q.Select(select).OrderByDescending(r => r),
                true, combination),
            "distinct" => computedMatchesAsync(docs, q => q.Select(select).Distinct(), false, combination),
            "where_after_take" => computedMatchesAsync(docs,
                q => q.OrderBy(x => x.Number).Select(select).Where(after).Take(2), true, combination),
            _ => throw new ArgumentOutOfRangeException(nameof(combination))
        };
    }

    private static bool readsTheComputedValue(string combination)
        => combination is "where_after" or "order_by_after" or "order_by_descending_after" or "distinct"
            or "where_after_take";

    // Ported from: Marten Bugs/Bug_5942_computed_top_level_select.cs::modulo, arithmetic, negation, int_to_string,
    // to_upper, concatenation; Polecat computed_select_tests.cs::computed_select_* (the same list); Fisher
    // projecting_queries.cs::computation_around_the_members_runs_in_dotnet,
    // computed_projection_ordering_and_distinct.cs::a_computed_projection_with_no_operator_over_it_still_computes_in_dotnet.
    // The projections Marten refuses and Polecat and Fisher compute (Math.Abs, a conditional, Substring, decimal
    // division, a narrowing cast, floating modulo) are left out.
    [Theory]
    [InlineData("modulo", "plain")]
    [InlineData("modulo", "unordered")]
    [InlineData("modulo", "where_before")]
    [InlineData("modulo", "take_after")]
    [InlineData("modulo", "skip_take_before")]
    [InlineData("modulo", "skip_take_before_and_after")]
    [InlineData("modulo", "nothing")]
    [InlineData("modulo", "where_after")]
    [InlineData("modulo", "order_by_after")]
    [InlineData("modulo", "order_by_descending_after")]
    [InlineData("modulo", "distinct")]
    [InlineData("modulo", "where_after_take")]
    [InlineData("arithmetic", "plain")]
    [InlineData("arithmetic", "unordered")]
    [InlineData("arithmetic", "where_before")]
    [InlineData("arithmetic", "take_after")]
    [InlineData("arithmetic", "skip_take_before")]
    [InlineData("arithmetic", "skip_take_before_and_after")]
    [InlineData("arithmetic", "nothing")]
    [InlineData("arithmetic", "where_after")]
    [InlineData("arithmetic", "order_by_after")]
    [InlineData("arithmetic", "distinct")]
    [InlineData("negation", "plain")]
    [InlineData("negation", "unordered")]
    [InlineData("negation", "take_after")]
    [InlineData("negation", "skip_take_before_and_after")]
    [InlineData("negation", "where_after")]
    [InlineData("negation", "order_by_after")]
    [InlineData("int_to_string", "plain")]
    [InlineData("int_to_string", "unordered")]
    [InlineData("int_to_string", "skip_take_before")]
    [InlineData("int_to_string", "where_after")]
    [InlineData("to_upper", "plain")]
    [InlineData("to_upper", "unordered")]
    [InlineData("to_upper", "where_before")]
    [InlineData("to_upper", "skip_take_before_and_after")]
    [InlineData("to_upper", "where_after")]
    [InlineData("to_upper", "order_by_descending_after")]
    [InlineData("concatenation", "plain")]
    [InlineData("concatenation", "unordered")]
    [InlineData("concatenation", "take_after")]
    [InlineData("concatenation", "nothing")]
    [InlineData("concatenation", "where_after")]
    public async Task a_computed_projection_matches_linq_to_objects(string projection, string combination)
    {
        if (readsTheComputedValue(combination))
        {
            Require(theFixture.SupportsWhereAfterSelect, nameof(DocumentStorageComplianceFixture.SupportsWhereAfterSelect));
        }

        var docs = await computedTargetsAsync();

        await (projection switch
        {
            "modulo" => computedCombinationAsync(docs, combination, x => x.Number % 3, m => m == 1),
            "arithmetic" => computedCombinationAsync(docs, combination, x => x.Number * 2 + 1 - x.Number / 4, m => m > 8),
            "negation" => computedCombinationAsync(docs, combination, x => -x.Number, m => m < -5),
            "int_to_string" => computedCombinationAsync(docs, combination, x => x.Number.ToString(),
                s => s.StartsWith("1")),
            "to_upper" => computedCombinationAsync(docs, combination, x => x.String.ToUpper(), s => s.StartsWith("D")),
            "concatenation" => computedCombinationAsync(docs, combination, x => x.String + "-" + x.Number,
                s => s.EndsWith("0")),
            _ => throw new ArgumentOutOfRangeException(nameof(projection))
        });
    }

    // Ported from: Marten Bugs/Bug_5942_computed_top_level_select.cs::single_of_a_computed_projection; Polecat
    // computed_select_tests.cs::single_of_a_computed_projection
    [Fact]
    public async Task single_of_a_computed_projection()
    {
        RequireTerminators();
        await computedTargetsAsync();

        await using var session = QuerySession();
        (await Terminators.SingleAsync(
                session.Query<ComplianceLinqTarget>().Where(x => x.Number == 7).Select(x => x.Number * 3), Cancellation))
            .ShouldBe(21);
    }

    // Ported from: Marten Bugs/Bug_5942_computed_top_level_select.cs::a_captured_value; Polecat
    // computed_select_tests.cs::computed_projection_with_a_captured_value
    [Fact]
    public async Task a_computed_projection_with_a_captured_value()
    {
        var docs = await computedTargetsAsync();

        foreach (var divisor in new[] { 2, 3, 4 })
        {
            await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.Number % divisor),
                $"divisor {divisor}");
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Distinct and DistinctBy
    // ---------------------------------------------------------------------------------------------------------------

    private Task<IReadOnlyList<ComplianceLinqTarget>> distinctTargetsAsync() => SeedAsync(
        Target(1, "alpha", 1m, flag: true),
        Target(1, "bravo", 1m),
        Target(2, "charlie", 2m, flag: true),
        Target(2, "delta", 3m),
        Target(3, "echo", 3m, flag: true),
        Target(3, "alpha", 3m));

    // Ported from: Marten Operators/distinct_operator.cs::get_distinct_number, get_distinct_string; Polecat
    // select_projections.cs::distinct_scalar; Fisher projecting_queries.cs::distinct_over_a_projection
    [Fact]
    public async Task distinct_over_a_scalar_projection()
    {
        var docs = await distinctTargetsAsync();

        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs, q => q.Select(x => x.Number).Distinct());
        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs, q => q.Select(x => x.String).Distinct());
    }

    // Ported from: Marten Operators/distinct_operator.cs::get_distinct_numbers; Polecat
    // distinct_projection_tests.cs::an_anonymous_projection_is_distinct_across_all_of_its_members,
    // an_object_initializer_works_like_an_anonymous_type; Fisher
    // computed_projection_ordering_and_distinct.cs::distinct_over_a_computed_anonymous_projection
    [Fact]
    public async Task distinct_over_an_anonymous_projection_compares_every_member()
    {
        var docs = await distinctTargetsAsync();

        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs, q => q.Select(x => new { x.Number, x.Decimal }).Distinct());
        (await queryTargetsAsync(q => q.Select(x => new { x.Number, x.Decimal }).Distinct())).Count.ShouldBe(4);
    }

    // Ported from: Polecat distinct_projection_tests.cs::it_filters_first, it_can_be_ordered_either_side_of_the_distinct,
    // it_pages_the_distinct_rows; Fisher projecting_queries.cs::distinct_over_a_projection; Marten
    // Bugs/Bug_5942_computed_top_level_select.cs ("distinct" combination)
    [Fact]
    public async Task distinct_composes_with_where_ordering_and_paging()
    {
        var docs = await distinctTargetsAsync();

        await ShouldMatchLinqToObjectsAsync(docs, q => q.Select(x => x.String).Distinct().OrderBy(s => s));
        await ShouldMatchLinqToObjectsAsync(docs, q => q.Where(x => x.Number > 1).Select(x => x.String).Distinct()
            .OrderByDescending(s => s));
        await ShouldMatchLinqToObjectsAsync(docs, q => q.Select(x => x.String).Distinct().OrderBy(s => s).Skip(1).Take(2));
    }

    // Ported from: Polecat distinct_projection_tests.cs::counting_counts_the_distinct_rows; Fisher
    // projecting_queries.cs::counting_a_distinct_projection_counts_the_distinct_values,
    // computed_projection_ordering_and_distinct.cs::counting_a_distinct_modulo_projection_counts_the_remainders
    [Fact]
    public async Task counting_a_distinct_projection_counts_the_distinct_values()
    {
        var docs = await distinctTargetsAsync();

        await using var session = QuerySession();
        (await session.Query<ComplianceLinqTarget>().Select(x => x.Number).Distinct().CountAsync(Cancellation))
            .ShouldBe(docs.Select(x => x.Number).Distinct().Count());
        (await session.Query<ComplianceLinqTarget>().Select(x => x.String).Distinct().CountAsync(Cancellation))
            .ShouldBe(docs.Select(x => x.String).Distinct().Count());
        (await session.Query<ComplianceLinqTarget>().Select(x => x.Number % 2).Distinct().CountAsync(Cancellation))
            .ShouldBe(2);
    }

    // Ported from: Polecat distinct_by_operator.cs; Fisher projecting_queries.cs::distinct_by_keeps_one_document_per_key,
    // distinct_by_composes_with_where_and_paging. Marten refuses DistinctBy over whole documents (marten#4565).
    [Fact]
    public async Task distinct_by_over_documents_keeps_one_document_per_key()
    {
        Require(theFixture.SupportsDistinctByOnDocuments,
            nameof(DocumentStorageComplianceFixture.SupportsDistinctByOnDocuments));

        await distinctTargetsAsync();

        var all = await QueryAsync<ComplianceLinqTarget, ComplianceLinqTarget>(q => q.DistinctBy(x => x.String));
        all.Select(x => x.String).OrderBy(x => x)
            .ShouldBe(new[] { "alpha", "bravo", "charlie", "delta", "echo" });

        var filtered = await QueryAsync<ComplianceLinqTarget, ComplianceLinqTarget>(q =>
            q.Where(x => x.Number > 1).DistinctBy(x => x.Decimal));
        filtered.Select(x => x.Decimal).OrderBy(x => x).ShouldBe(new[] { 2m, 3m });
    }

    // Ported from: Marten Operators/distinct_by_operator.cs::distinct_by_a_projected_member,
    // distinct_by_combined_with_where; Polecat distinct_by_operator.cs. Fisher refuses DistinctBy after a projection.
    [Fact]
    public async Task distinct_by_after_a_projection_keeps_one_row_per_key()
    {
        Require(theFixture.SupportsDistinctByAfterSelect,
            nameof(DocumentStorageComplianceFixture.SupportsDistinctByAfterSelect));

        await distinctTargetsAsync();

        var rows = await QueryAsync<ComplianceLinqTarget, LinqSelectPair>(q =>
            q.Select(x => new LinqSelectPair(x.Number, x.String)).DistinctBy(x => x.Number));
        rows.Select(x => x.Number).OrderBy(x => x).ShouldBe(new[] { 1, 2, 3 });

        var flagged = await QueryAsync<ComplianceLinqTarget, LinqSelectPair>(q =>
            q.Where(x => x.Flag && x.Number < 3).Select(x => new LinqSelectPair(x.Number, x.String))
                .DistinctBy(x => x.Number));
        flagged.Select(x => x.Number).OrderBy(x => x).ShouldBe(new[] { 1, 2 });
    }

    // ---------------------------------------------------------------------------------------------------------------
    // A Where after a Select reads the projection
    // ---------------------------------------------------------------------------------------------------------------

    // Ported from: Marten Bugs/Bug_3009_select_before_where.cs::select_before_where_with_different_type; Polecat
    // projected_member_tests.cs::a_where_reads_a_member_of_a_projected_object. Fisher refuses a Where after a Select.
    // A Where after an anonymous or object-initializer projection is in the next section (jasperfx#1490).
    [Fact]
    public async Task a_where_after_a_select_reads_the_projection()
    {
        Require(theFixture.SupportsWhereAfterSelect, nameof(DocumentStorageComplianceFixture.SupportsWhereAfterSelect));

        var docs = await fiveTargetsAsync();

        var inners = await QueryAsync<ComplianceLinqTarget, ComplianceLinqInner>(q =>
            q.Select(x => x.Inner!).Where(i => i.Number > 280));
        inners.Select(x => x.Number).OrderBy(x => x).ShouldBe(new[] { 300, 350 });

        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number).Select(x => x.Number)
            .Where(n => n > 25));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // A Where after an anonymous or object-initializer projection (jasperfx#1490, marten#6389)
    // ---------------------------------------------------------------------------------------------------------------

    // Ported from: Marten Bugs/Select/Bug_3009_select_before_where.cs (select_regressions)::
    // where_after_an_anonymous_projection; Polecat projected_member_tests.cs::a_where_reads_an_anonymous_projection_and_a_dto,
    // a_nested_projection_is_followed_all_the_way_down. Fisher refuses a Where after a Select.
    [Fact]
    public async Task a_where_after_an_anonymous_projection_filters_on_the_projected_members()
    {
        Require(theFixture.SupportsWhereAfterAnonymousSelect,
            nameof(DocumentStorageComplianceFixture.SupportsWhereAfterAnonymousSelect));

        var docs = await fiveTargetsAsync();

        var rows = await queryTargetsAsync(q => q.Select(x => new { N = x.String, V = x.Number })
            .Where(y => y.V > 28 && y.N != "bob"));
        rows.Single().N.ShouldBe("charlie");

        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs,
            q => q.Select(x => new { N = x.String, V = x.Number, x.Flag }).Where(y => y.Flag && y.V < 30));

        // A whole object inside a nested anonymous projection, filtered on one of its members and on a sibling
        var nested = await queryTargetsAsync(q => q.Select(x => new { Outer = new { x.Inner, Label = x.String } })
            .Where(y => y.Outer.Inner!.City == "dianaville" && y.Outer.Label == "diana"));
        nested.Single().Outer.Inner!.Number.ShouldBe(280);

        var nestedMiss = await queryTargetsAsync(q => q.Select(x => new { Outer = new { x.Inner, Label = x.String } })
            .Where(y => y.Outer.Inner!.City == "dianaville" && y.Outer.Label == "bob"));
        nestedMiss.ShouldBeEmpty();
    }

    // Ported from: Marten Bugs/Select/Bug_3009_select_before_where.cs (select_regressions)::
    // where_after_an_object_initializer_projection; Polecat projected_member_tests.cs::
    // a_where_reads_an_anonymous_projection_and_a_dto (the DTO half). Fisher refuses a Where after a Select.
    [Fact]
    public async Task a_where_after_an_object_initializer_projection_filters_on_the_projected_members()
    {
        Require(theFixture.SupportsWhereAfterAnonymousSelect,
            nameof(DocumentStorageComplianceFixture.SupportsWhereAfterAnonymousSelect));

        await fiveTargetsAsync();

        var young = await QueryAsync<ComplianceLinqTarget, LinqSelectSummary>(q => q
            .Select(x => new LinqSelectSummary { Name = x.String, Number = x.Number, Amount = x.Decimal })
            .Where(y => y.Number < 28));
        young.Select(x => x.Name).OrderBy(x => x).ShouldBe(new[] { "alice", "eve" });

        var dear = await QueryAsync<ComplianceLinqTarget, LinqSelectSummary>(q => q
            .Select(x => new LinqSelectSummary { Name = x.String, Number = x.Number, Amount = x.Decimal })
            .Where(y => y.Amount >= 3m && y.Name != "nobody"));
        dear.Select(x => (x.Name, x.Number, x.Amount)).OrderBy(x => x.Name)
            .ShouldBe(new[] { ("bob", 35, 10m), ("eve", 22, 3m) });
    }

    // Ported from: Marten Bugs/Select/Bug_3009_select_before_where.cs (select_regressions)::
    // predicate_terminators_after_an_anonymous_projection; Polecat projected_member_tests.cs::
    // a_terminal_operator_reads_the_projection. Fisher refuses a predicate terminator after a Select.
    [Fact]
    public async Task predicate_terminators_after_an_anonymous_projection_read_the_projection()
    {
        Require(theFixture.SupportsWhereAfterAnonymousSelect,
            nameof(DocumentStorageComplianceFixture.SupportsWhereAfterAnonymousSelect));

        await fiveTargetsAsync();

        await using var session = QuerySession();
        var projected = session.Query<ComplianceLinqTarget>().Select(x => new { N = x.String, V = x.Number });

        (await projected.CountAsync(y => y.V > 26, Cancellation)).ShouldBe(3);
        (await projected.CountAsync(y => y.N == "nobody", Cancellation)).ShouldBe(0);
        (await projected.AnyAsync(y => y.N == "nobody", Cancellation)).ShouldBeFalse();
        (await projected.AnyAsync(y => y.N == "eve" && y.V == 22, Cancellation)).ShouldBeTrue();
        (await projected.Where(y => y.N == "alice").ToListAsync(Cancellation)).Single().V.ShouldBe(25);

        if (theFixture.SupportsLinqTerminators)
        {
            (await Terminators.SingleAsync(projected.Where(y => y.N == "alice"), Cancellation)).V.ShouldBe(25);
        }
    }

    // jasperfx#1490: the one behaviour no store may have is answering as though the Where were not there. Every store
    // runs this, flag or no flag: a store either applies the Where to the projection, agreeing with LINQ to Objects, or
    // refuses the query. Sources: Marten Bugs/Select/Bug_3009_select_before_where.cs (select_regressions)::
    // untranslatable_where_after_a_projection_is_refused and marten#6386 (Marten refuses the constructor, the unset
    // member and the paged shapes); Polecat projected_member_tests.cs (translates them); Fisher refuses a Where after a
    // Select.
    [Theory]
    [InlineData("anonymous")]
    [InlineData("nested_anonymous")]
    [InlineData("object_initializer")]
    [InlineData("constructor")]
    [InlineData("member_the_initializer_does_not_set")]
    [InlineData("anonymous_after_paging")]
    [InlineData("count_predicate")]
    [InlineData("any_predicate")]
    public async Task a_where_after_a_projection_is_applied_or_refused_never_dropped(string shape)
    {
        var docs = await fiveTargetsAsync();

        await (shape switch
        {
            "anonymous" => appliedOrRefusedAsync(docs,
                q => q.Select(x => new { N = x.String, V = x.Number }).Where(y => y.V > 28), x => $"{x}"),
            "nested_anonymous" => appliedOrRefusedAsync(docs,
                q => q.Select(x => new { Outer = new { V = x.Number, N = x.String } })
                    .Where(y => y.Outer.V < 26 && y.Outer.N != "eve"), x => $"{x}"),
            "object_initializer" => appliedOrRefusedAsync(docs,
                q => q.Select(x => new LinqSelectSummary { Name = x.String, Number = x.Number })
                    .Where(y => y.Number > 28), x => $"{x.Name}:{x.Number}"),
            "constructor" => appliedOrRefusedAsync(docs,
                q => q.Select(x => new LinqSelectPair(x.Number, x.String)).Where(y => y.Number > 28), x => $"{x}"),
            // LINQ to Objects says no row: the projection never sets Number. Reading the document's Number instead is
            // as wrong as dropping the Where.
            "member_the_initializer_does_not_set" => appliedOrRefusedAsync(docs,
                q => q.Select(x => new LinqSelectSummary { Name = x.String }).Where(y => y.Number > 28),
                x => $"{x.Name}:{x.Number}"),
            // The Where applies to the page of three, not to every row before the paging
            "anonymous_after_paging" => appliedOrRefusedAsync(docs,
                q => q.OrderBy(x => x.Number).Select(x => new { N = x.String, V = x.Number }).Take(3)
                    .Where(y => y.V > 24), x => $"{x}", ordered: true),
            "count_predicate" => appliedOrRefusedAsync(
                session => session.Query<ComplianceLinqTarget>().Select(x => new { N = x.String, V = x.Number })
                    .CountAsync(y => y.V > 26, Cancellation), 3),
            "any_predicate" => appliedOrRefusedAsync(
                session => session.Query<ComplianceLinqTarget>().Select(x => new { N = x.String, V = x.Number })
                    .AnyAsync(y => y.V > 100, Cancellation), false),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        });
    }

    private async Task appliedOrRefusedAsync<TResult>(IReadOnlyList<ComplianceLinqTarget> docs,
        Func<IQueryable<ComplianceLinqTarget>, IQueryable<TResult>> query, Func<TResult, string> describe,
        bool ordered = false)
    {
        var expected = query(docs.AsQueryable()).Select(describe).ToList();

        IReadOnlyList<TResult> actual;
        try
        {
            actual = await QueryAsync(query);
        }
        catch (Exception e) when (isARefusal(e))
        {
            return;
        }

        var described = actual.Select(describe).ToList();
        if (ordered)
        {
            described.ShouldBe(expected, "The Where after the projection was not applied as LINQ applies it");
        }
        else
        {
            described.ShouldBe(expected, ignoreOrder: true,
                customMessage: "The Where after the projection was not applied as LINQ applies it");
        }
    }

    private async Task appliedOrRefusedAsync<TValue>(Func<IDocumentReadOperations, Task<TValue>> query, TValue expected)
    {
        await using var session = QuerySession();

        TValue actual;
        try
        {
            actual = await query(session);
        }
        catch (Exception e) when (isARefusal(e))
        {
            return;
        }

        actual.ShouldBe(expected, "The predicate after the projection was not applied");
    }

    /// <summary>
    /// A store that claims <see cref="DocumentStorageComplianceFixture.RefusesUntranslatableLinqExpressions" /> refuses
    /// with <see cref="BadLinqExpressionException" /> or <see cref="NotSupportedException" />; on any other store any
    /// exception is a refusal. Either way a wrong answer is not.
    /// </summary>
    private bool isARefusal(Exception e)
        => !theFixture.RefusesUntranslatableLinqExpressions || e is BadLinqExpressionException or NotSupportedException;

    // ---------------------------------------------------------------------------------------------------------------
    // SelectMany over child collections (marten#5928, #5933, #5921, #5941)
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly string[] Titles = ["ab", "abcdef", "xyz123", "hello", "six", "seven77"];

    /// <summary>
    /// Six parents, Number 1 to 6, each with <c>Number % 3 + 1</c> children, values and words, except parent 4, which
    /// has nothing to flatten. Stored out of Number order. A child's <see cref="ComplianceLinqChild.Double" /> is its
    /// parent's Number.
    /// </summary>
    private Task<IReadOnlyList<ComplianceLinqTarget>> flatParentsAsync()
        => SeedAsync(Enumerable.Range(1, 6).OrderByDescending(n => n % 3).ThenByDescending(n => n).Select(n =>
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(),
                Number = n,
                String = Titles[n - 1],
                Children = n == 4
                    ? []
                    : Enumerable.Range(0, n % 3 + 1).Select(i => new ComplianceLinqChild
                    {
                        Name = $"c{n}-{i}", Number = i, Double = n
                    }).ToList(),
                NumberArray = n == 4 ? [] : Enumerable.Range(0, n % 3 + 1).Select(i => n * 10 + i).ToArray(),
                Tags = n == 4 ? [] : Enumerable.Range(0, n % 3 + 1).Select(i => $"word{n}{i}").ToList()
            }).ToArray());

    private static IQueryable<ComplianceLinqTarget> ordered(IQueryable<ComplianceLinqTarget> parents)
        => parents.OrderBy(x => x.Number);

    // Ported from: Marten Bugs/Bug_5928_paging_before_select_many.cs::take_then_select_many_children,
    // skip_take_then_select_many_values, take_select_many_take, select_many_then_take, where_before_the_paging,
    // where_after_the_select_many, order_by_after_the_select_many; Polecat
    // select_many_over_document_collections_tests.cs::paging_around_select_many; Fisher
    // select_many_over_document_collections.cs::paging_around_select_many
    [Theory]
    [InlineData("take_then_children")]
    [InlineData("skip_then_children")]
    [InlineData("skip_take_then_children")]
    [InlineData("take_then_values")]
    [InlineData("skip_take_then_values")]
    [InlineData("take_select_many_take")]
    [InlineData("skip_take_select_many_skip_take")]
    [InlineData("select_many_then_take")]
    [InlineData("where_before_the_paging")]
    [InlineData("where_after_the_select_many")]
    [InlineData("order_by_after_the_select_many")]
    [InlineData("select_after_the_select_many")]
    [InlineData("unpaged_children")]
    [InlineData("unpaged_values")]
    [InlineData("order_by_descending_value")]
    [InlineData("order_by_descending_parents")]
    public async Task paging_around_select_many(string shape)
    {
        var docs = await flatParentsAsync();

        switch (shape)
        {
            case "take_then_children":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).Take(3).SelectMany(x => x.Children).Select(c => c.Name), shape);
                break;
            case "skip_then_children":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).Skip(2).SelectMany(x => x.Children).Select(c => c.Name), shape);
                break;
            case "skip_take_then_children":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).Skip(1).Take(3).SelectMany(x => x.Children).Select(c => c.Name), shape);
                break;
            case "take_then_values":
                await ShouldMatchLinqToObjectsAsync(docs, q => ordered(q).Take(3).SelectMany(x => x.NumberArray), shape);
                break;
            case "skip_take_then_values":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).Skip(1).Take(3).SelectMany(x => x.NumberArray), shape);
                break;
            case "take_select_many_take":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).Take(3).SelectMany(x => x.Children).Take(2).Select(c => c.Name), shape);
                break;
            case "skip_take_select_many_skip_take":
                await ShouldMatchLinqToObjectsAsync(docs, q => ordered(q).Skip(1).Take(5).SelectMany(x => x.Children)
                    .Skip(1).Take(3).Select(c => c.Name), shape);
                break;
            case "select_many_then_take":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).SelectMany(x => x.Children).Take(4).Select(c => c.Name), shape);
                break;
            case "where_before_the_paging":
                await ShouldMatchLinqToObjectsAsync(docs, q => q.Where(x => x.Number > 2).OrderBy(x => x.Number).Skip(1)
                    .Take(2).SelectMany(x => x.Children).Select(c => c.Name), shape);
                break;
            case "where_after_the_select_many":
                await ShouldMatchLinqToObjectsAsync(docs, q => ordered(q).Skip(1).Take(5).SelectMany(x => x.Children)
                    .Where(c => c.Number > 0).Select(c => c.Name), shape);
                break;
            case "order_by_after_the_select_many":
                await ShouldMatchLinqToObjectsAsync(docs, q => ordered(q).Take(5).SelectMany(x => x.Children)
                    .OrderByDescending(c => c.Number).ThenBy(c => c.Double).Select(c => c.Name), shape);
                break;
            case "select_after_the_select_many":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).Skip(2).Take(4).SelectMany(x => x.Children).Select(c => c.Number), shape);
                break;
            case "unpaged_children":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).SelectMany(x => x.Children).Select(c => c.Name), shape);
                break;
            case "unpaged_values":
                await ShouldMatchLinqToObjectsAsync(docs, q => ordered(q).SelectMany(x => x.NumberArray), shape);
                break;
            case "order_by_descending_value":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => q.SelectMany(x => x.NumberArray).OrderByDescending(v => v), shape);
                break;
            case "order_by_descending_parents":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => q.OrderByDescending(x => x.Number).SelectMany(x => x.NumberArray), shape);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape));
        }
    }

    // Ported from: Marten Acceptance/select_many.cs; Polecat
    // select_many_over_document_collections_tests.cs::child_documents_come_back_whole; Fisher
    // select_many_over_document_collections.cs::child_documents_come_back_whole
    [Fact]
    public async Task child_documents_come_back_whole()
    {
        var docs = await flatParentsAsync();

        var actual = await QueryAsync<ComplianceLinqTarget, ComplianceLinqChild>(q =>
            ordered(q).SelectMany(x => x.Children));

        actual.Select(c => (c.Double, c.Number, c.Name)).ShouldBe(docs.OrderBy(x => x.Number)
            .SelectMany(x => x.Children).Select(c => (c.Double, c.Number, c.Name)).ToList());
    }

    // Ported from: Marten Bugs/Bug_5928_paging_before_select_many.cs::distinct_after_the_select_many; Polecat
    // select_many_over_document_collections_tests.cs::distinct_values; Fisher
    // select_many_over_document_collections.cs::distinct_values
    [Fact]
    public async Task distinct_flattened_values()
    {
        var docs = await flatParentsAsync();

        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs, q => q.SelectMany(x => x.NumberArray).Distinct());
        await ShouldMatchLinqToObjectsIgnoringOrderAsync(docs,
            q => q.SelectMany(x => x.NumberArray).Select(v => v % 3).Distinct());
    }

    // Ported from: Marten Bugs/Bug_5928_paging_before_select_many.cs::any_after_paged_select_many; Polecat
    // select_many_over_document_collections_tests.cs::counts_and_any; Fisher
    // select_many_over_document_collections.cs::counts_any_and_aggregates
    [Fact]
    public async Task counts_and_any_over_flattened_rows()
    {
        var docs = await flatParentsAsync();
        var local = docs.AsQueryable();

        await using var session = QuerySession();
        var parents = session.Query<ComplianceLinqTarget>();

        (await ordered(parents).Take(3).SelectMany(x => x.Children).CountAsync(Cancellation))
            .ShouldBe(ordered(local).Take(3).SelectMany(x => x.Children).Count());
        (await ordered(parents).Skip(3).Take(1).SelectMany(x => x.Children).AnyAsync(Cancellation))
            .ShouldBe(ordered(local).Skip(3).Take(1).SelectMany(x => x.Children).Any());
        (await parents.Where(x => x.Number == 4).SelectMany(x => x.Children).AnyAsync(Cancellation)).ShouldBeFalse();
        (await parents.SelectMany(x => x.NumberArray).AnyAsync(Cancellation)).ShouldBeTrue();
        (await parents.SelectMany(x => x.NumberArray).CountAsync(v => v > 30, Cancellation))
            .ShouldBe(local.SelectMany(x => x.NumberArray).Count(v => v > 30));
        (await parents.SelectMany(x => x.NumberArray).Distinct().CountAsync(Cancellation))
            .ShouldBe(local.SelectMany(x => x.NumberArray).Distinct().Count());
    }

    // Ported from: Polecat select_many_over_document_collections_tests.cs::counts_and_any; Fisher
    // select_many_over_document_collections.cs::counts_any_and_aggregates. Fisher's Sum/Max over the flattened rows is
    // left out: only Fisher tests it, and Marten cannot answer it ("SUM cannot be used with non-simple types").
    [Fact]
    public async Task long_count_over_flattened_rows()
    {
        RequireTerminators();

        var docs = await flatParentsAsync();
        var local = docs.AsQueryable();

        await using var session = QuerySession();
        var parents = session.Query<ComplianceLinqTarget>();

        (await Terminators.LongCountAsync(ordered(parents).Skip(1).Take(3).SelectMany(x => x.NumberArray), Cancellation))
            .ShouldBe(ordered(local).Skip(1).Take(3).SelectMany(x => x.NumberArray).LongCount());
    }

    // Ported from: Marten Acceptance/first_and_single_after_select_many.cs,
    // Bugs/Bug_5928_paging_before_select_many.cs::first_or_default_after_paged_select_many; Polecat
    // select_many_over_document_collections_tests.cs::first_and_single; Fisher
    // select_many_over_document_collections.cs::first_and_single (marten#5921)
    [Fact]
    public async Task first_and_single_over_flattened_rows()
    {
        var docs = await flatParentsAsync();
        var local = ordered(docs.AsQueryable()).SelectMany(x => x.Children);

        await using var session = QuerySession();
        var flattened = ordered(session.Query<ComplianceLinqTarget>()).SelectMany(x => x.Children);

        (await flattened.FirstOrDefaultAsync(Cancellation))!.Name.ShouldBe(local.First().Name);
        (await flattened.FirstOrDefaultAsync(c => c.Number == 2, Cancellation))!.Name
            .ShouldBe(local.First(c => c.Number == 2).Name);
        (await flattened.FirstOrDefaultAsync(c => c.Number == 100, Cancellation)).ShouldBeNull();
        (await flattened.OrderBy(c => c.Number).ThenByDescending(c => c.Double).FirstOrDefaultAsync(Cancellation))!.Name
            .ShouldBe(local.OrderBy(c => c.Number).ThenByDescending(c => c.Double).First().Name);
        (await ordered(session.Query<ComplianceLinqTarget>()).SelectMany(x => x.NumberArray)
            .FirstOrDefaultAsync(Cancellation)).ShouldBe(ordered(docs.AsQueryable()).SelectMany(x => x.NumberArray).First());

        if (!theFixture.SupportsLinqTerminators) return;

        (await Terminators.SingleAsync(flattened.Where(c => c.Name == "c3-0"), Cancellation)).Name.ShouldBe("c3-0");
        await Should.ThrowAsync<InvalidOperationException>(() => Terminators.SingleAsync(flattened, Cancellation));
        await Should.ThrowAsync<InvalidOperationException>(() => Terminators.FirstAsync(
            session.Query<ComplianceLinqTarget>().Where(x => x.Number == 4).SelectMany(x => x.Children), Cancellation));
    }

    // Ported from: Marten Bugs/Bug_5933_select_after_select_many.cs::int_modulo, string_to_upper, child_int_member,
    // child_anonymous_type, value_anonymous_type; Polecat select_many_over_document_collections_tests.cs::select_after_select_many;
    // Fisher select_many_over_document_collections.cs::select_after_select_many
    [Theory]
    [InlineData("int_modulo")]
    [InlineData("int_to_string")]
    [InlineData("string_to_upper")]
    [InlineData("string_length")]
    [InlineData("value_anonymous_type")]
    [InlineData("child_int_member")]
    [InlineData("child_arithmetic")]
    [InlineData("child_string_method")]
    [InlineData("child_anonymous_type")]
    [InlineData("result_selector")]
    [InlineData("result_selector_then_take")]
    public async Task a_select_after_select_many_projects_the_flattened_rows(string shape)
    {
        var docs = await flatParentsAsync();

        switch (shape)
        {
            case "int_modulo":
                await ShouldMatchLinqToObjectsAsync(docs, q => ordered(q).SelectMany(x => x.NumberArray).Select(v => v % 3),
                    shape);
                break;
            case "int_to_string":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).SelectMany(x => x.NumberArray).Select(v => v.ToString()), shape);
                break;
            case "string_to_upper":
                await ShouldMatchLinqToObjectsAsync(docs, q => ordered(q).SelectMany(x => x.Tags).Select(s => s.ToUpper()),
                    shape);
                break;
            case "string_length":
                await ShouldMatchLinqToObjectsAsync(docs, q => ordered(q).SelectMany(x => x.Tags).Select(s => s.Length),
                    shape);
                break;
            case "value_anonymous_type":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).SelectMany(x => x.NumberArray).Select(v => new { V = v, M = v % 3 }), shape);
                break;
            case "child_int_member":
                await ShouldMatchLinqToObjectsAsync(docs, q => ordered(q).SelectMany(x => x.Children).Select(c => c.Number),
                    shape);
                break;
            case "child_arithmetic":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).SelectMany(x => x.Children).Select(c => c.Number * 10 + 1), shape);
                break;
            case "child_string_method":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).SelectMany(x => x.Children).Select(c => c.Name.ToUpper()), shape);
                break;
            case "child_anonymous_type":
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).SelectMany(x => x.Children).Select(c => new { c.Number, c.Name }), shape);
                break;
            case "result_selector":
                // Polecat and Fisher translate the result-selector overload; Marten refuses it ("does not (yet) support
                // member string.String"), hence the flag.
                Require(theFixture.SupportsSelectManyResultSelectors,
                    nameof(DocumentStorageComplianceFixture.SupportsSelectManyResultSelectors));
                await ShouldMatchLinqToObjectsAsync(docs,
                    q => ordered(q).SelectMany(x => x.Children, (x, c) => new { x.Number, x.String, c.Name }), shape);
                break;
            case "result_selector_then_take":
                Require(theFixture.SupportsSelectManyResultSelectors,
                    nameof(DocumentStorageComplianceFixture.SupportsSelectManyResultSelectors));
                await ShouldMatchLinqToObjectsAsync(docs, q => ordered(q)
                    .SelectMany(x => x.Children, (x, c) => new { x.Number, Index = c.Number, c.Name }).Skip(1).Take(3),
                    shape);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape));
        }
    }

    // Ported from: Marten Bugs/Bug_5941_string_members_after_select_many.cs::matches_linq_to_objects; Polecat
    // select_many_over_document_collections_tests.cs::string_elements; Fisher
    // select_many_over_document_collections.cs::string_elements
    [Fact]
    public async Task string_members_of_flattened_strings()
    {
        var docs = await flatParentsAsync();

        await ShouldMatchLinqToObjectsAsync(docs, q => ordered(q).SelectMany(x => x.Tags).Where(w => w.Length == 6));
        await ShouldMatchLinqToObjectsAsync(docs,
            q => ordered(q).SelectMany(x => x.Tags).Where(w => w.ToUpper() == "WORD10"));
        await ShouldMatchLinqToObjectsAsync(docs,
            q => ordered(q).SelectMany(x => x.Tags).Where(w => w.StartsWith("word1")));
        await ShouldMatchLinqToObjectsAsync(docs,
            q => ordered(q).SelectMany(x => x.Tags).OrderBy(w => w.Length).ThenByDescending(w => w));
    }
}

/// <summary>
/// A projection target built through an object initializer.
/// </summary>
public class LinqSelectSummary
{
    public string Name { get; set; } = string.Empty;

    public int Number { get; set; }

    public decimal Amount { get; set; }
}

/// <summary>
/// A projection target built through its constructor.
/// </summary>
public record LinqSelectPair(int Number, string Name);
