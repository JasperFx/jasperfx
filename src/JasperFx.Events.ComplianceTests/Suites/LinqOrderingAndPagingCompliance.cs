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
/// Ordering and paging through <c>Query&lt;T&gt;()</c> (jasperfx#1473): multi-key orderings, a second <c>OrderBy</c>
/// (marten#5959), computed keys (marten#5957), keys that read nothing from the document (marten#5950), ordering after a
/// projection or a <c>SelectMany</c> (marten#5955, marten#5968), and the operators that follow a page.
/// </summary>
/// <remarks>
/// Every one of these was kept in step by hand across Marten, Polecat and Fisher, mostly as ports of the same Marten
/// bug file with the same seed data and LINQ to Objects as the oracle; each fact names its sources. Orderings are total
/// (a unique key closes every chain) so LINQ to Objects' answer is the only correct one, and sort keys are lower-case
/// ASCII so collation cannot change the answer. Paged lists, query statistics and streaming are store-specific APIs and
/// stay in each store.
/// </remarks>
public abstract class LinqOrderingAndPagingCompliance<TFixture> : LinqComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static ComplianceLinqTarget Target(int number, string text, double score = 0, int innerNumber = 0) => new()
    {
        Id = Guid.NewGuid(),
        Number = number,
        String = text,
        Double = score,
        Inner = new ComplianceLinqInner { Number = innerNumber, String = "inner" + number }
    };

    // ---------------------------------------------------------------------------------------------------------------
    // Plain orderings and paging
    // ---------------------------------------------------------------------------------------------------------------

    private Task<IReadOnlyList<ComplianceLinqTarget>> fiveTargetsAsync() => SeedAsync(
        Target(30, "charlie", 7, 2),
        Target(25, "alice", 9, 1),
        Target(35, "bob", 8, 1),
        Target(28, "diana", 9, 3),
        Target(22, "eve", 6, 2));

    // Ported from: Marten Acceptance/order_by_clauses.cs::run_query; Polecat ordering_and_paging.cs::order_by_string,
    // order_by_descending, order_by_int; Fisher querying_documents.cs::ordering_ascending_and_descending
    [Fact]
    public async Task order_by_and_order_by_descending()
    {
        await fiveTargetsAsync();

        (await QueryAsync<ComplianceLinqTarget, string>(q => q.OrderBy(x => x.String).Select(x => x.String)))
            .ShouldBe(new[] { "alice", "bob", "charlie", "diana", "eve" });

        (await QueryAsync<ComplianceLinqTarget, string>(q => q.OrderByDescending(x => x.Number).Select(x => x.String)))
            .ShouldBe(new[] { "bob", "charlie", "diana", "alice", "eve" });
    }

    // Ported from: Marten Acceptance/order_by_clauses.cs::run_query; Polecat ordering_and_paging.cs::then_by,
    // then_by_descending, where_with_order_by; Fisher querying_documents.cs::then_by_refines_the_primary_ordering
    [Fact]
    public async Task then_by_and_then_by_descending_break_ties()
    {
        await fiveTargetsAsync();

        (await QueryAsync<ComplianceLinqTarget, string>(q =>
                q.OrderBy(x => x.Double).ThenBy(x => x.String).Select(x => x.String)))
            .ShouldBe(new[] { "eve", "charlie", "bob", "alice", "diana" });

        (await QueryAsync<ComplianceLinqTarget, string>(q =>
                q.OrderBy(x => x.Double).ThenByDescending(x => x.String).Select(x => x.String)))
            .ShouldBe(new[] { "eve", "charlie", "bob", "diana", "alice" });

        (await QueryAsync<ComplianceLinqTarget, string>(q =>
                q.Where(x => x.Number > 24).OrderBy(x => x.Double).ThenBy(x => x.String).Select(x => x.String)))
            .ShouldBe(new[] { "charlie", "bob", "alice", "diana" });
    }

    // Ported from: Marten Acceptance/order_by_clauses.cs::run_query (OrderByDescending(Inner.Number)); Fisher
    // querying_documents.cs::then_by_refines_the_primary_ordering (a nested key, Home.City)
    [Fact]
    public async Task a_nested_member_orders_and_breaks_ties()
    {
        var docs = await fiveTargetsAsync();

        await ShouldMatchLinqToObjectsAsync(docs, q =>
            q.OrderBy(x => x.Inner!.Number).ThenByDescending(x => x.Number).Select(x => x.String));
        await ShouldMatchLinqToObjectsAsync(docs, q =>
            q.OrderByDescending(x => x.Inner!.Number).ThenBy(x => x.String).Select(x => x.String));
    }

    // Ported from: Marten Acceptance/take_and_skip.cs::run_query; Polecat ordering_and_paging.cs::take, skip,
    // skip_and_take, where_with_order_by_and_take; Fisher querying_documents.cs::take_and_skip_page_the_result,
    // skip_without_take_returns_the_rest
    [Fact]
    public async Task take_and_skip_page_an_ordered_result()
    {
        await fiveTargetsAsync();

        (await QueryAsync<ComplianceLinqTarget, string>(q => q.OrderBy(x => x.String).Take(3).Select(x => x.String)))
            .ShouldBe(new[] { "alice", "bob", "charlie" });
        (await QueryAsync<ComplianceLinqTarget, string>(q => q.OrderBy(x => x.String).Skip(2).Select(x => x.String)))
            .ShouldBe(new[] { "charlie", "diana", "eve" });
        (await QueryAsync<ComplianceLinqTarget, string>(q =>
                q.OrderBy(x => x.String).Skip(1).Take(2).Select(x => x.String)))
            .ShouldBe(new[] { "bob", "charlie" });
        (await QueryAsync<ComplianceLinqTarget, string>(q =>
                q.Where(x => x.Number > 24).OrderBy(x => x.Number).Take(2).Select(x => x.String)))
            .ShouldBe(new[] { "alice", "diana" });
        (await QueryAsync<ComplianceLinqTarget, string>(q => q.OrderBy(x => x.String).Skip(0).Select(x => x.String)))
            .Count.ShouldBe(5);
        (await QueryAsync<ComplianceLinqTarget, string>(q => q.OrderBy(x => x.String).Skip(10).Select(x => x.String)))
            .ShouldBeEmpty();
    }

    // Ported from: Polecat ordering_and_paging.cs::take_without_order_by; Marten Acceptance/take_and_skip.cs::run_query
    // (Take(20)); Fisher querying_documents.cs::take_and_skip_page_the_result
    [Fact]
    public async Task take_without_an_ordering_returns_that_many_rows()
    {
        await fiveTargetsAsync();

        (await QueryAsync<ComplianceLinqTarget, int>(q => q.Take(2).Select(x => x.Number))).Count.ShouldBe(2);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // marten#5959: a second OrderBy re-sorts, and the earlier ordering only breaks its ties
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly string[] ReorderNames = ["h", "c", "f", "a", "g", "d", "b", "e"];

    private Task<IReadOnlyList<ComplianceLinqTarget>> reorderTargetsAsync()
        => SeedAsync(Enumerable.Range(1, 8).OrderBy(i => ReorderNames[i - 1]).Select(i => new ComplianceLinqTarget
        {
            Id = Guid.NewGuid(),
            Number = i,
            String = ReorderNames[i - 1],
            Category = i % 2 == 0 ? "x" : "y",
            AnotherNumber = i % 3
        }).ToArray());

    private static Func<IQueryable<ComplianceLinqTarget>, IQueryable<ComplianceLinqTarget>> reorderChain(string name)
        => name switch
        {
            "order_by_then_order_by" => q => q.OrderBy(x => x.String).OrderBy(x => x.Category),
            "order_by_then_order_by_descending" => q => q.OrderBy(x => x.Number).OrderByDescending(x => x.AnotherNumber),
            "descending_then_order_by" => q => q.OrderByDescending(x => x.String).OrderBy(x => x.Category),
            "three_order_bys" => q =>
                q.OrderBy(x => x.Number).OrderBy(x => x.Category).OrderByDescending(x => x.AnotherNumber),
            "chain_then_order_by" => q => q.OrderBy(x => x.Category).ThenBy(x => x.String).OrderBy(x => x.AnotherNumber),
            "order_by_then_chain" => q =>
                q.OrderByDescending(x => x.Number).OrderBy(x => x.AnotherNumber).ThenByDescending(x => x.Category),
            "chain_then_chain" => q => q.OrderBy(x => x.AnotherNumber).ThenByDescending(x => x.Number)
                .OrderByDescending(x => x.Category).ThenBy(x => x.AnotherNumber),
            "same_key_twice" => q => q.OrderBy(x => x.String).OrderByDescending(x => x.String),
            "where_then_reorder" => q => q.Where(x => x.Number > 2).OrderBy(x => x.String).OrderBy(x => x.Category),
            "reorder_then_take" => q => q.OrderBy(x => x.Number).OrderByDescending(x => x.Category).Take(3),
            "reorder_then_skip_take" => q => q.OrderBy(x => x.String).OrderBy(x => x.AnotherNumber)
                .ThenByDescending(x => x.Category).Skip(2).Take(4),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };

    // Ported from: Marten Bugs/Bug_5959_second_order_by_resets.cs::chain_matches_linq_to_objects; Polecat
    // second_order_by_tests.cs::chain_matches_linq_to_objects, second_order_by_marten_parity_tests.cs; Fisher
    // repeated_order_by.cs::a_second_order_by_becomes_the_primary_key, the_earlier_order_by_breaks_the_ties,
    // descending_keys_keep_their_direction, an_order_by_after_a_then_by_goes_in_front_of_both,
    // a_then_by_after_a_second_order_by_refines_the_new_primary_key, take_pages_the_new_order
    [Theory]
    [InlineData("order_by_then_order_by")]
    [InlineData("order_by_then_order_by_descending")]
    [InlineData("descending_then_order_by")]
    [InlineData("three_order_bys")]
    [InlineData("chain_then_order_by")]
    [InlineData("order_by_then_chain")]
    [InlineData("chain_then_chain")]
    [InlineData("same_key_twice")]
    [InlineData("where_then_reorder")]
    [InlineData("reorder_then_take")]
    [InlineData("reorder_then_skip_take")]
    public async Task a_second_order_by_matches_linq_to_objects(string chain)
    {
        var docs = await reorderTargetsAsync();
        var query = reorderChain(chain);

        await ShouldMatchLinqToObjectsAsync(docs, q => query(q).Select(x => x.Number), chain);
    }

    // Ported from: Marten Bugs/Bug_5959_second_order_by_resets.cs::first_after_a_second_order_by; Polecat
    // second_order_by_tests.cs::first_after_a_second_order_by; Fisher repeated_order_by.cs::first_reads_the_new_primary_key
    [Fact]
    public async Task first_after_a_second_order_by_reads_the_new_order()
    {
        var docs = await reorderTargetsAsync();

        await using var session = QuerySession();
        var first = await session.Query<ComplianceLinqTarget>().OrderBy(x => x.Number)
            .OrderByDescending(x => x.AnotherNumber).FirstOrDefaultAsync(Cancellation);

        first.ShouldNotBeNull();
        first.Number.ShouldBe(docs.OrderBy(x => x.Number).OrderByDescending(x => x.AnotherNumber).First().Number);
    }

    // Ported from: Polecat second_order_by_tests.cs::last_after_a_second_order_by; Fisher
    // repeated_order_by.cs::last_reverses_every_key_in_the_new_order. Marten refuses Last().
    [Fact]
    public async Task last_after_a_second_order_by_reads_the_new_order()
    {
        RequireTerminators();
        Require(theFixture.SupportsLinqLast, nameof(DocumentStorageComplianceFixture.SupportsLinqLast));

        var docs = await reorderTargetsAsync();

        await using var session = QuerySession();
        var last = await Terminators.LastAsync(
            session.Query<ComplianceLinqTarget>().OrderBy(x => x.String).OrderBy(x => x.Category), Cancellation);

        last.Number.ShouldBe(docs.OrderBy(x => x.String).OrderBy(x => x.Category).Last().Number);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // marten#5957: computed ordering keys
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly string[] Fruit = ["pear", "fig", "banana", "kiwi", "apple", "plum", "cherry", "date", "lime"];

    private Task<IReadOnlyList<ComplianceLinqTarget>> computedKeyTargetsAsync()
        => SeedAsync(Enumerable.Range(1, 9).OrderBy(i => Fruit[i - 1]).Select(i => new ComplianceLinqTarget
        {
            Id = Guid.NewGuid(),
            Number = i,
            String = Fruit[i - 1],
            Category = i % 2 == 0 ? "b" : "a",
            Flag = i % 3 == 0,
            Double = (i % 4) * 1.25 - i / 10.0,
            Decimal = i * 1.5m,
            Inner = new ComplianceLinqInner { Number = (i * 5) % 7, String = new[] { "x", "yy", "zzz" }[i % 3] }
        }).ToArray());

    private static Func<IQueryable<ComplianceLinqTarget>, bool, IOrderedQueryable<ComplianceLinqTarget>> key<TKey>(
        Expression<Func<ComplianceLinqTarget, TKey>> key)
        => (q, descending) => descending ? q.OrderByDescending(key) : q.OrderBy(key);

    private static Func<IQueryable<ComplianceLinqTarget>, bool, IOrderedQueryable<ComplianceLinqTarget>> computedKey(
        string name)
    {
        var divisor = 4;

        return name switch
        {
            "negate" => key(x => -x.Number),
            "negate_nested" => key(x => -x.Inner!.Number),
            "modulo" => key(x => x.Number % 3),
            "modulo_by_local" => key(x => x.Number % divisor),
            "add_members" => key(x => x.Number + x.Inner!.Number),
            "subtract_members" => key(x => x.Inner!.Number - x.Number),
            "multiply_by_negative" => key(x => x.Number * -2),
            "integer_division" => key(x => x.Number / 3),
            "string_length" => key(x => x.String.Length),
            "nested_string_length" => key(x => x.Inner!.String.Length),
            "string_concat" => key(x => x.Category + x.String),
            "to_upper_of_concat" => key(x => (x.Inner!.String + x.Category).ToUpper()),
            "int_to_string" => key(x => x.Inner!.Number.ToString()),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
    }

    // Ported from: Marten Bugs/Bug_5957_computed_ordering_keys.cs::ordering_matches_linq_to_objects; Polecat
    // computed_ordering_key_tests.cs::computed_key_ordering_matches_linq_to_objects; Fisher
    // computed_ordering_keys.cs::numeric_keys_order_as_linq_to_objects_does, text_keys_order_as_linq_to_objects_does.
    // Integer and text keys only: Fisher refuses long, double and decimal arithmetic in a key.
    [Theory]
    [InlineData("negate", false)]
    [InlineData("negate", true)]
    [InlineData("negate_nested", false)]
    [InlineData("negate_nested", true)]
    [InlineData("modulo", false)]
    [InlineData("modulo", true)]
    [InlineData("modulo_by_local", false)]
    [InlineData("modulo_by_local", true)]
    [InlineData("add_members", false)]
    [InlineData("add_members", true)]
    [InlineData("subtract_members", false)]
    [InlineData("subtract_members", true)]
    [InlineData("multiply_by_negative", false)]
    [InlineData("multiply_by_negative", true)]
    [InlineData("integer_division", false)]
    [InlineData("integer_division", true)]
    [InlineData("string_length", false)]
    [InlineData("string_length", true)]
    [InlineData("nested_string_length", false)]
    [InlineData("nested_string_length", true)]
    [InlineData("string_concat", false)]
    [InlineData("string_concat", true)]
    [InlineData("to_upper_of_concat", false)]
    [InlineData("to_upper_of_concat", true)]
    [InlineData("int_to_string", false)]
    [InlineData("int_to_string", true)]
    public async Task a_computed_key_orders_as_linq_to_objects_does(string name, bool descending)
    {
        var docs = await computedKeyTargetsAsync();
        var order = computedKey(name);

        await ShouldMatchLinqToObjectsAsync(docs, q => order(q, descending).ThenBy(x => x.Number).Select(x => x.Number),
            $"{name} {(descending ? "descending" : "ascending")}");
    }

    // Ported from: Marten Bugs/Bug_5957_computed_ordering_keys.cs::negation_is_not_ordered_by_the_member_underneath;
    // Polecat computed_ordering_key_tests.cs (same name); Fisher computed_ordering_keys.cs (same name)
    [Fact]
    public async Task negation_is_not_ordered_by_the_member_underneath()
    {
        var docs = await computedKeyTargetsAsync();

        (await QueryAsync<ComplianceLinqTarget, int>(q => q.OrderBy(x => -x.Number).Select(x => x.Number)))
            .ShouldBe(docs.Select(x => x.Number).OrderByDescending(x => x).ToList());
    }

    // Ported from: Marten Bugs/Bug_5957_computed_ordering_keys.cs::then_by_a_computed_key; Polecat
    // computed_ordering_key_tests.cs::then_by_a_computed_key; Fisher computed_ordering_keys.cs::then_by_computed_keys
    [Fact]
    public async Task then_by_a_computed_key()
    {
        var docs = await computedKeyTargetsAsync();

        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Category).ThenByDescending(x => x.Number % 4)
            .ThenBy(x => -x.Inner!.Number).ThenBy(x => x.Number).Select(x => x.Number));
    }

    // Ported from: Marten Bugs/Bug_5957_computed_ordering_keys.cs::paging_after_a_computed_key_pages_the_ordered_rows;
    // Polecat computed_ordering_key_tests.cs and Fisher computed_ordering_keys.cs (same name)
    [Fact]
    public async Task paging_after_a_computed_key_pages_the_ordered_rows()
    {
        var docs = await computedKeyTargetsAsync();

        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => x.Number % 3).ThenByDescending(x => x.Number)
            .Skip(2).Take(4).Select(x => x.Number));
    }

    // Ported from: Marten Bugs/Bug_5957_computed_ordering_keys.cs::first_after_a_computed_key; Polecat
    // computed_ordering_key_tests.cs::first_after_a_computed_key; Fisher
    // computed_ordering_keys.cs::first_and_last_after_a_computed_key
    [Fact]
    public async Task first_after_a_computed_key()
    {
        var docs = await computedKeyTargetsAsync();

        await using var session = QuerySession();
        var first = await session.Query<ComplianceLinqTarget>().OrderBy(x => x.Inner!.Number - x.Number)
            .ThenBy(x => x.Number).FirstOrDefaultAsync(Cancellation);

        first.ShouldNotBeNull();
        first.Number.ShouldBe(docs.OrderBy(x => x.Inner!.Number - x.Number).ThenBy(x => x.Number).First().Number);
    }

    // Ported from: Marten Bugs/Bug_5957_computed_ordering_keys.cs::where_and_a_computed_key; Polecat
    // computed_ordering_key_tests.cs::where_and_a_computed_key; Fisher computed_ordering_keys.cs::a_where_and_a_computed_key
    [Fact]
    public async Task a_where_and_a_computed_key()
    {
        var docs = await computedKeyTargetsAsync();

        await ShouldMatchLinqToObjectsAsync(docs, q => q.Where(x => x.Number > 2)
            .OrderByDescending(x => x.String.Length).ThenBy(x => x.String).Select(x => x.Number));
    }

    // Ported from: Marten Bugs/Bug_5957_computed_ordering_keys.cs::a_second_order_by_with_a_computed_key; Polecat
    // computed_ordering_key_tests.cs and Fisher computed_ordering_keys.cs (same name)
    [Fact]
    public async Task a_second_order_by_with_a_computed_key()
    {
        var docs = await computedKeyTargetsAsync();

        await ShouldMatchLinqToObjectsAsync(docs,
            q => q.OrderBy(x => x.Number).OrderBy(x => x.Number % 3).Select(x => x.Number));
    }

    // Ported from: Marten Bugs/Bug_5957_computed_ordering_keys.cs::a_key_without_an_exact_translation_is_refused;
    // Polecat computed_ordering_key_tests.cs (same name); Fisher
    // computed_ordering_keys.cs::a_key_without_an_exact_translation_is_refused_by_name. Every store refuses these
    // with BadLinqExpressionException (their messages differ, so only the type is pinned).
    [Theory]
    [InlineData("decimal_division")]
    [InlineData("floating_modulo")]
    [InlineData("narrowing_cast")]
    [InlineData("conditional")]
    [InlineData("math_call")]
    [InlineData("substring")]
    [InlineData("not")]
    [InlineData("double_to_string")]
    public async Task a_computed_key_without_an_exact_translation_is_refused(string name)
    {
        await computedKeyTargetsAsync();

        Func<IQueryable<ComplianceLinqTarget>, IQueryable<ComplianceLinqTarget>> order = name switch
        {
            "decimal_division" => q => q.OrderBy(x => x.Decimal / 3m),
            "floating_modulo" => q => q.OrderBy(x => x.Double % 2.0),
            "narrowing_cast" => q => q.OrderBy(x => (byte)x.Number),
            "conditional" => q => q.OrderBy(x => x.Flag ? 1 : 0),
            "math_call" => q => q.OrderBy(x => Math.Abs(x.Number - 5)),
            "substring" => q => q.OrderBy(x => x.Number).ThenBy(x => x.String.Substring(1)),
            "not" => q => q.OrderBy(x => !x.Flag),
            "double_to_string" => q => q.OrderBy(x => x.Double.ToString()),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };

        await ShouldBeRefusedAsync(order);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // marten#5950: a key that reads nothing from the document leaves the order to the other keys
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly string[] ClosedNames = ["f", "c", "a", "e", "b", "d"];

    private Task<IReadOnlyList<ComplianceLinqTarget>> closedKeyTargetsAsync()
        => SeedAsync(Enumerable.Range(1, 6).Select(i => new ComplianceLinqTarget
        {
            Id = Guid.NewGuid(),
            Number = i,
            String = ClosedNames[i - 1],
            Category = i % 2 == 0 ? "even" : "odd",
            NumberArray = [i, 7 - i]
        }).ToArray());

    private static Func<IQueryable<ComplianceLinqTarget>, IQueryable<ComplianceLinqTarget>> closedOrdering(string name)
    {
        var local = 7;
        var localName = "z";

        return name switch
        {
            "static_then_member" => q => q.OrderBy(x => LinqClosedOrderingProbe.Value).ThenBy(x => x.String),
            "static_then_member_descending" => q =>
                q.OrderByDescending(x => LinqClosedOrderingProbe.Value).ThenByDescending(x => x.Number),
            "local_then_member" => q => q.OrderBy(x => local).ThenByDescending(x => x.String),
            "literal_then_member" => q => q.OrderBy(x => 1).ThenBy(x => x.String),
            "string_literal_then_member" => q => q.OrderBy(x => "same").ThenByDescending(x => x.String),
            "indexed_static_then_member" => q =>
                q.OrderBy(x => LinqClosedOrderingProbe.Jagged[1][0]).ThenBy(x => x.String),
            "arithmetic_then_member" => q =>
                q.OrderBy(x => LinqClosedOrderingProbe.Value * 2 + local).ThenBy(x => x.String),
            "member_then_static" => q =>
                q.OrderBy(x => x.Category).ThenBy(x => LinqClosedOrderingProbe.Value).ThenBy(x => x.Number),
            "member_static_member" => q =>
                q.OrderBy(x => x.Category).ThenByDescending(x => localName).ThenByDescending(x => x.String),
            "static_member_static_member" => q => q.OrderBy(x => LinqClosedOrderingProbe.String)
                .ThenBy(x => x.Category).ThenByDescending(x => LinqClosedOrderingProbe.Value)
                .ThenByDescending(x => x.Number),
            "static_then_document_index" => q =>
                q.OrderBy(x => LinqClosedOrderingProbe.Value).ThenBy(x => x.NumberArray[1]),
            "where_then_static_then_member" => q =>
                q.Where(x => x.Number > 2).OrderBy(x => LinqClosedOrderingProbe.Value).ThenBy(x => x.String),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
    }

    // Ported from: Marten Bugs/Bug_5950_ordering_by_a_closed_value.cs::ordering_matches_linq_to_objects; Polecat
    // closed_ordering_key_tests.cs::closed_key_ordering_matches_linq_to_objects; Fisher
    // closed_values_in_queries.cs::order_by_a_captured_local_named_like_a_document_member, order_by_a_literal_constant,
    // a_closed_key_in_the_middle_of_the_ordering
    [Theory]
    [InlineData("static_then_member")]
    [InlineData("static_then_member_descending")]
    [InlineData("local_then_member")]
    [InlineData("literal_then_member")]
    [InlineData("string_literal_then_member")]
    [InlineData("indexed_static_then_member")]
    [InlineData("arithmetic_then_member")]
    [InlineData("member_then_static")]
    [InlineData("member_static_member")]
    [InlineData("static_member_static_member")]
    [InlineData("static_then_document_index")]
    [InlineData("where_then_static_then_member")]
    public async Task a_closed_key_leaves_the_order_to_the_other_keys(string name)
    {
        var docs = await closedKeyTargetsAsync();
        var order = closedOrdering(name);

        await ShouldMatchLinqToObjectsAsync(docs, q => order(q).Select(x => x.Number), name);
    }

    // Ported from: Marten Bugs/Bug_5950_ordering_by_a_closed_value.cs::only_closed_keys_leave_no_order_by; Polecat
    // closed_ordering_key_tests.cs::only_closed_keys_leave_no_order_by; Fisher
    // closed_values_in_queries.cs::a_closed_order_by_still_re_sorts
    [Fact]
    public async Task only_closed_keys_still_return_every_row()
    {
        var docs = await closedKeyTargetsAsync();
        var local = 5;

        var actual = await QueryAsync<ComplianceLinqTarget, int>(q => q.OrderBy(x => LinqClosedOrderingProbe.Value)
            .ThenByDescending(x => local).ThenBy(x => 1).Select(x => x.Number));

        actual.OrderBy(x => x).ShouldBe(docs.Select(x => x.Number));
    }

    // Ported from: Marten Bugs/Bug_5950_ordering_by_a_closed_value.cs::a_static_named_like_a_document_member_is_not_read_from_the_document;
    // Polecat closed_ordering_key_tests.cs (same name); Fisher
    // closed_values_in_queries.cs::order_by_a_static_member_named_like_a_document_member
    [Fact]
    public async Task a_static_named_like_a_document_member_is_not_read_from_the_document()
    {
        var docs = await closedKeyTargetsAsync();

        // LinqClosedOrderingProbe.String shares its name with ComplianceLinqTarget.String
        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => LinqClosedOrderingProbe.String)
            .ThenByDescending(x => x.Number).Select(x => x.Number));
    }

    // Ported from: Marten Bugs/Bug_5950_ordering_by_a_closed_value.cs::first_after_a_closed_key; Polecat
    // closed_ordering_key_tests.cs::first_after_a_closed_key
    [Fact]
    public async Task first_after_a_closed_key()
    {
        var docs = await closedKeyTargetsAsync();

        await using var session = QuerySession();
        var first = await session.Query<ComplianceLinqTarget>().OrderBy(x => LinqClosedOrderingProbe.Value)
            .ThenByDescending(x => x.Number).FirstOrDefaultAsync(Cancellation);

        first.ShouldNotBeNull();
        first.Number.ShouldBe(docs.Max(x => x.Number));
    }

    // Ported from: Marten Bugs/Bug_5950_ordering_by_a_closed_value.cs::paging_after_a_closed_key; Polecat
    // closed_ordering_key_tests.cs::paging_after_a_closed_key
    [Fact]
    public async Task paging_after_a_closed_key()
    {
        var docs = await closedKeyTargetsAsync();

        await ShouldMatchLinqToObjectsAsync(docs, q => q.OrderBy(x => LinqClosedOrderingProbe.Jagged[1][0])
            .ThenBy(x => x.String).Skip(1).Take(3).Select(x => x.Number));
    }

    // Ported from: Marten Bugs/Bug_5950_ordering_by_a_closed_value.cs::a_closed_key_with_a_comparer; Polecat
    // closed_ordering_key_tests.cs::a_closed_key_with_a_comparer
    [Fact]
    public async Task a_closed_key_with_a_comparer()
    {
        var docs = await closedKeyTargetsAsync();

        await ShouldMatchLinqToObjectsAsync(docs, q => q
            .OrderBy(x => LinqClosedOrderingProbe.String, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.String).Select(x => x.Number));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Operators after a page apply to the page
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly string[] PageNames = ["d", "b", "a", "c", "e", "a", "b", "c", "d", "e"];

    private Task<IReadOnlyList<ComplianceLinqTarget>> pagedTargetsAsync()
        => SeedAsync(new[] { 3, 8, 1, 6, 4, 7, 2, 5, 10, 9 }.Select(i => new ComplianceLinqTarget
        {
            Id = Guid.NewGuid(),
            Number = i,
            String = PageNames[i - 1],
            Category = new[] { "red", "green", "blue" }[i % 3]
        }).ToArray());

    // Ported from: Marten Bugs/Bug_5955_order_by_after_projection.cs::after_select("paged_before"); Polecat
    // operators_after_paging_tests.cs::an_ordering_after_a_page_reorders_that_page,
    // order_by_after_projection_tests.cs::an_ordering_after_take_reorders_the_page_rather_than_choosing_another;
    // Fisher operators_after_paging.cs::order_by_after_take_re_sorts_the_page
    [Theory]
    [InlineData("take_then_reverse")]
    [InlineData("take_then_other_member")]
    [InlineData("skip_take_then_other_member")]
    [InlineData("skip_then_reverse")]
    [InlineData("through_a_scalar_select")]
    public async Task an_ordering_after_a_page_reorders_that_page(string shape)
    {
        Require(theFixture.SupportsOperatorsAfterPaging, nameof(DocumentStorageComplianceFixture.SupportsOperatorsAfterPaging));
        var docs = await pagedTargetsAsync();

        Func<IQueryable<ComplianceLinqTarget>, IQueryable<int>> query = shape switch
        {
            "take_then_reverse" => q =>
                q.OrderBy(x => x.Number).Take(4).OrderByDescending(x => x.Number).Select(x => x.Number),
            "take_then_other_member" => q =>
                q.OrderBy(x => x.Number).Take(4).OrderBy(x => x.String).ThenBy(x => x.Number).Select(x => x.Number),
            "skip_take_then_other_member" => q => q.OrderBy(x => x.Number).Skip(3).Take(4)
                .OrderByDescending(x => x.String).ThenBy(x => x.Number).Select(x => x.Number),
            "skip_then_reverse" => q =>
                q.OrderBy(x => x.Number).Skip(7).OrderByDescending(x => x.Number).Select(x => x.Number),
            "through_a_scalar_select" => q =>
                q.OrderBy(x => x.Number).Take(6).Select(x => x.Number).OrderByDescending(n => n),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };

        await ShouldMatchLinqToObjectsAsync(docs, query, shape);
    }

    // Ported from: Polecat second_order_by_tests.cs::an_ordering_after_a_page_is_tie_broken_by_the_pages_ordering;
    // Fisher operators_after_paging.cs::a_re_sort_keeps_the_page_order_among_its_ties
    [Fact]
    public async Task a_re_sort_of_a_page_keeps_the_page_order_among_its_ties()
    {
        Require(theFixture.SupportsOperatorsAfterPaging, nameof(DocumentStorageComplianceFixture.SupportsOperatorsAfterPaging));
        var docs = await pagedTargetsAsync();

        // LINQ's sort is stable, so rows tied on String keep the order the page put them in
        await ShouldMatchLinqToObjectsAsync(docs,
            q => q.OrderByDescending(x => x.Number).Take(6).OrderBy(x => x.String).Select(x => x.Number));
    }

    // Ported from: Polecat operators_after_paging_tests.cs::paging_twice_composes_the_pages,
    // computed_select_tests.cs::paging_twice_composes_the_pages; Fisher operators_after_paging.cs::
    // take_then_take_is_the_smaller_take, skips_add_up, take_then_skip_skips_into_the_page, skip_then_take_is_unchanged.
    // Marten's Bugs/Bug_261_double_take_or_skip.cs pins the opposite: the later operator replaces the earlier one.
    [Theory]
    [InlineData("take_take_wider")]
    [InlineData("take_take_narrower")]
    [InlineData("take_skip")]
    [InlineData("skip_skip")]
    [InlineData("skip_take_skip_take")]
    [InlineData("take_skip_past")]
    [InlineData("skip_take_skip_past")]
    public async Task paging_twice_composes_the_pages(string shape)
    {
        Require(theFixture.ComposesRepeatedPaging, nameof(DocumentStorageComplianceFixture.ComposesRepeatedPaging));

        var docs = await pagedTargetsAsync();

        Func<IQueryable<ComplianceLinqTarget>, IQueryable<ComplianceLinqTarget>> paged = shape switch
        {
            "take_take_wider" => q => q.OrderBy(x => x.Number).Take(2).Take(5),
            "take_take_narrower" => q => q.OrderBy(x => x.Number).Take(5).Take(2),
            "take_skip" => q => q.OrderBy(x => x.Number).Take(5).Skip(1),
            "skip_skip" => q => q.OrderBy(x => x.Number).Skip(2).Skip(3),
            "skip_take_skip_take" => q => q.OrderBy(x => x.Number).Skip(2).Take(5).Skip(1).Take(2),
            "take_skip_past" => q => q.OrderBy(x => x.Number).Take(3).Skip(5),
            "skip_take_skip_past" => q => q.OrderBy(x => x.Number).Skip(1).Take(3).Skip(3).Take(4),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };

        await ShouldMatchLinqToObjectsAsync(docs, q => paged(q).Select(x => x.Number), shape);
    }

    // Ported from: Polecat operators_after_paging_tests.cs::a_where_after_a_page_filters_that_page; Fisher
    // operators_after_paging.cs::where_after_take, where_after_skip, paging_a_filtered_page
    [Fact]
    public async Task a_where_after_a_page_filters_that_page()
    {
        Require(theFixture.SupportsOperatorsAfterPaging, nameof(DocumentStorageComplianceFixture.SupportsOperatorsAfterPaging));
        var docs = await pagedTargetsAsync();

        await ShouldMatchLinqToObjectsAsync(docs,
            q => q.OrderBy(x => x.Number).Take(5).Where(x => x.Number > 3).Select(x => x.Number));
        await ShouldMatchLinqToObjectsAsync(docs,
            q => q.OrderBy(x => x.Number).Skip(6).Where(x => x.Number % 2 == 0).Select(x => x.Number));
        await ShouldMatchLinqToObjectsAsync(docs,
            q => q.Where(x => x.Number > 2).OrderBy(x => x.Number).Take(3).Select(x => x.Number));
    }

    // Ported from: Polecat operators_after_paging_tests.cs::single_values_after_a_reordered_or_filtered_page_read_that_page;
    // Fisher operators_after_paging.cs::a_terminal_predicate_filters_the_page
    [Fact]
    public async Task the_terminals_after_a_page_read_that_page()
    {
        Require(theFixture.SupportsOperatorsAfterPaging, nameof(DocumentStorageComplianceFixture.SupportsOperatorsAfterPaging));
        var docs = await pagedTargetsAsync();
        var page = docs.OrderBy(x => x.Number).Take(5).ToList();

        await using var session = QuerySession();
        var query = session.Query<ComplianceLinqTarget>();

        (await query.OrderBy(x => x.Number).Take(5).Where(x => x.Number > 3).CountAsync(Cancellation))
            .ShouldBe(page.Count(x => x.Number > 3));
        (await query.OrderBy(x => x.Number).Take(5).CountAsync(x => x.Number > 3, Cancellation))
            .ShouldBe(page.Count(x => x.Number > 3));
        (await query.OrderBy(x => x.Number).Take(5).AnyAsync(x => x.Number > 5, Cancellation)).ShouldBeFalse();

        var first = await query.OrderBy(x => x.Number).Take(4).OrderByDescending(x => x.Number)
            .FirstOrDefaultAsync(Cancellation);
        first.ShouldNotBeNull();
        first.Number.ShouldBe(4);
    }

    // Ported from: Polecat operators_after_paging_tests.cs::last_after_a_page_is_the_last_row_of_the_page; Fisher
    // aggregating_queries.cs::last_of_a_paged_query_is_the_last_of_the_page,
    // operators_after_paging.cs::last_and_the_aggregates_read_the_filtered_page. Marten refuses Last().
    [Fact]
    public async Task last_after_a_page_is_the_last_row_of_the_page()
    {
        RequireTerminators();
        Require(theFixture.SupportsLinqLast, nameof(DocumentStorageComplianceFixture.SupportsLinqLast));

        await pagedTargetsAsync();

        await using var session = QuerySession();
        var ordered = session.Query<ComplianceLinqTarget>().OrderBy(x => x.Number);

        (await Terminators.LastAsync(ordered.Take(3), Cancellation)).Number.ShouldBe(3);
        (await Terminators.LastOrDefaultAsync(ordered.Skip(2).Take(3), Cancellation))!.Number.ShouldBe(5);
        (await Terminators.LastAsync(ordered.Skip(4), Cancellation)).Number.ShouldBe(10);
        (await Terminators.LastAsync(ordered.Take(4).OrderByDescending(x => x.Number), Cancellation)).Number
            .ShouldBe(1);
        (await Terminators.LastOrDefaultAsync(ordered.Take(0), Cancellation)).ShouldBeNull();
    }

    // Ported from: Polecat operators_after_paging_tests.cs::a_distinct_after_a_page_is_over_that_page; Fisher
    // operators_after_paging.cs::distinct_after_take
    [Fact]
    public async Task a_distinct_after_a_page_is_over_that_page()
    {
        Require(theFixture.SupportsOperatorsAfterPaging, nameof(DocumentStorageComplianceFixture.SupportsOperatorsAfterPaging));
        var docs = await pagedTargetsAsync();
        var expected = docs.OrderBy(x => x.Number).Skip(1).Take(3).Select(x => x.Category).Distinct().ToList();

        var actual = await QueryAsync<ComplianceLinqTarget, string>(q =>
            q.OrderBy(x => x.Number).Skip(1).Take(3).Select(x => x.Category).Distinct());

        actual.OrderBy(x => x).ShouldBe(expected.OrderBy(x => x));

        await using var session = QuerySession();
        (await session.Query<ComplianceLinqTarget>().OrderBy(x => x.Number).Skip(1).Take(3).Select(x => x.Category)
            .Distinct().CountAsync(Cancellation)).ShouldBe(expected.Count);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // marten#5955: an ordering after a projection orders the projected values
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly string[] Pool = ["alpha", "bravo", "charlie", "delta", "echo", "foxtrot", "golf", "hotel"];

    private Task<IReadOnlyList<ComplianceLinqTarget>> projectionTargetsAsync()
        => SeedAsync(new[] { 3, 8, 1, 6, 4, 7, 2, 5, 10, 9 }.Select(i => new ComplianceLinqTarget
        {
            Id = Guid.NewGuid(),
            Number = i,
            String = Pool[i % Pool.Length] + i,
            NumberArray = Enumerable.Range(0, i % 3 + 1).Select(v => i * 10 + v).ToArray(),
            Inner = new ComplianceLinqInner { Number = 100 - i, String = "inner" + i }
        }).ToArray());

    /// <summary>
    /// The Marten and Polecat harness for marten#5955: the shape, then the shape paged and through the terminators,
    /// each against LINQ to Objects.
    /// </summary>
    private async Task orderedProjectionMatchesAsync<T>(IReadOnlyList<ComplianceLinqTarget> docs,
        Func<IQueryable<ComplianceLinqTarget>, IQueryable<T>> query, string shape)
    {
        var expected = query(docs.AsQueryable()).ToList();

        await using var session = QuerySession();
        (await query(session.Query<ComplianceLinqTarget>()).ToListAsync(Cancellation)).ShouldBe(expected, shape);
        (await query(session.Query<ComplianceLinqTarget>()).Skip(2).Take(3).ToListAsync(Cancellation))
            .ShouldBe(expected.Skip(2).Take(3).ToList(), shape);
        (await query(session.Query<ComplianceLinqTarget>()).Take(1).ToListAsync(Cancellation))
            .ShouldBe(expected.Take(1).ToList(), shape);
        (await query(session.Query<ComplianceLinqTarget>()).CountAsync(Cancellation)).ShouldBe(expected.Count, shape);
        (await query(session.Query<ComplianceLinqTarget>()).AnyAsync(Cancellation)).ShouldBe(expected.Any(), shape);
        (await query(session.Query<ComplianceLinqTarget>()).FirstOrDefaultAsync(Cancellation))
            .ShouldBe(expected.FirstOrDefault(), shape);
    }

    // Ported from: Marten Bugs/Bug_5955_order_by_after_projection.cs::after_select; Polecat
    // order_by_after_projection_tests.cs::after_select; Fisher repeated_order_by.cs::an_order_by_after_a_select_re_sorts_the_projected_value,
    // computed_projection_ordering_and_distinct.cs::ordering_a_modulo_projection_orders_by_the_remainder,
    // a_length_projection_still_orders_and_deduplicates. Shapes Fisher refuses (an ordering over a multiplied or
    // concatenated projection) are left out.
    [Theory]
    [InlineData("member")]
    [InlineData("member_descending")]
    [InlineData("member_negation")]
    [InlineData("member_modulo_then_member")]
    [InlineData("string_member")]
    [InlineData("string_member_length_then_member")]
    [InlineData("distinct")]
    [InlineData("paged_before")]
    [InlineData("nested_member")]
    public async Task an_ordering_after_a_select_orders_the_projected_values(string shape)
    {
        var docs = await projectionTargetsAsync();

        switch (shape)
        {
            case "member":
                await orderedProjectionMatchesAsync(docs, q => q.Select(x => x.Number).OrderBy(n => n), shape);
                break;
            case "member_descending":
                await orderedProjectionMatchesAsync(docs, q => q.Select(x => x.Number).OrderByDescending(n => n), shape);
                break;
            case "member_negation":
                await orderedProjectionMatchesAsync(docs, q => q.Select(x => x.Number).OrderBy(n => -n), shape);
                break;
            case "member_modulo_then_member":
                await orderedProjectionMatchesAsync(docs,
                    q => q.Select(x => x.Number).OrderBy(n => n % 3).ThenBy(n => n), shape);
                break;
            case "string_member":
                await orderedProjectionMatchesAsync(docs, q => q.Select(x => x.String).OrderByDescending(n => n), shape);
                break;
            case "string_member_length_then_member":
                await orderedProjectionMatchesAsync(docs,
                    q => q.Select(x => x.String).OrderBy(n => n.Length).ThenBy(n => n), shape);
                break;
            case "distinct":
                await orderedProjectionMatchesAsync(docs,
                    q => q.Select(x => x.Number % 4).Distinct().OrderBy(n => n), shape);
                break;
            case "paged_before":
                await orderedProjectionMatchesAsync(docs,
                    q => q.OrderBy(x => x.Number).Take(6).Select(x => x.Number).OrderByDescending(n => n), shape);
                break;
            case "nested_member":
                await orderedProjectionMatchesAsync(docs, q => q.Select(x => x.Inner!.Number).OrderBy(n => n), shape);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape));
        }
    }

    // Ported from: Marten Bugs/Bug_5955_order_by_after_projection.cs::after_select_many; Polecat
    // order_by_after_projection_tests.cs::ordering_the_values_a_select_many_flattens; Fisher
    // computed_ordering_keys_over_children_and_joins.cs::after_select_many_over_child_documents ("value_negation",
    // "value_modulo_then_value"), select_many_over_document_collections.cs::paging_around_select_many
    // ("order_by_descending_value")
    [Theory]
    [InlineData("negation")]
    [InlineData("modulo_then_value")]
    [InlineData("value_descending")]
    [InlineData("value")]
    public async Task an_ordering_of_flattened_values_orders_the_values(string shape)
    {
        var docs = await projectionTargetsAsync();

        Func<IQueryable<ComplianceLinqTarget>, IQueryable<int>> query = shape switch
        {
            "negation" => q => q.SelectMany(x => x.NumberArray).OrderBy(v => -v),
            "modulo_then_value" => q => q.SelectMany(x => x.NumberArray).OrderBy(v => v % 3).ThenBy(v => v),
            "value_descending" => q => q.SelectMany(x => x.NumberArray).OrderByDescending(v => v),
            "value" => q => q.SelectMany(x => x.NumberArray).OrderBy(v => v),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };

        await ShouldMatchLinqToObjectsAsync(docs, query, shape);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // marten#5968: computed ordering keys over flattened child documents
    // ---------------------------------------------------------------------------------------------------------------

    private Task<IReadOnlyList<ComplianceLinqTarget>> parentsWithChildrenAsync()
        => SeedAsync(new[] { 4, 1, 6, 3, 5, 2 }.Select(n => new ComplianceLinqTarget
        {
            Id = Guid.NewGuid(),
            Number = n,
            Children = Enumerable.Range(0, n % 3 + 1).Select(i => new ComplianceLinqChild
            {
                Name = new[] { "kilo", "lima", "mike" }[(n + i) % 3] + n,
                Number = n * 10 + i,
                Double = n
            }).ToList()
        }).ToArray());

    // Ported from: Marten Bugs/Bug_5968_computed_ordering_keys_over_children_and_joins.cs::after_select_many_over_child_documents;
    // Polecat computed_ordering_keys_over_joins_tests.cs::over_flattened_child_documents; Fisher
    // computed_ordering_keys_over_children_and_joins.cs::after_select_many_over_child_documents
    [Theory]
    [InlineData("negation")]
    [InlineData("modulo_then_member")]
    [InlineData("modulo_descending_then_negation")]
    [InlineData("multiplication")]
    [InlineData("concatenation")]
    [InlineData("to_lower_then_member")]
    [InlineData("length_then_member")]
    [InlineData("member")]
    [InlineData("where_then_negation")]
    [InlineData("paged_parents_negation")]
    public async Task a_computed_key_over_flattened_children(string shape)
    {
        var docs = await parentsWithChildrenAsync();

        Func<IQueryable<ComplianceLinqTarget>, IQueryable<int>> query = shape switch
        {
            "negation" => q => q.SelectMany(x => x.Children).OrderBy(c => -c.Number).Select(c => c.Number),
            "modulo_then_member" => q =>
                q.SelectMany(x => x.Children).OrderBy(c => c.Number % 3).ThenBy(c => c.Number).Select(c => c.Number),
            "modulo_descending_then_negation" => q => q.SelectMany(x => x.Children).OrderByDescending(c => c.Number % 4)
                .ThenBy(c => -c.Number).Select(c => c.Number),
            "multiplication" => q =>
                q.SelectMany(x => x.Children).OrderBy(c => c.Number * -2 + 1).Select(c => c.Number),
            "concatenation" => q => q.SelectMany(x => x.Children).OrderBy(c => c.Name + c.Number).Select(c => c.Number),
            "to_lower_then_member" => q => q.SelectMany(x => x.Children).OrderBy(c => c.Name.ToLower())
                .ThenBy(c => c.Number).Select(c => c.Number),
            "length_then_member" => q => q.SelectMany(x => x.Children).OrderBy(c => c.Name.Length)
                .ThenByDescending(c => c.Number).Select(c => c.Number),
            "member" => q => q.SelectMany(x => x.Children).OrderByDescending(c => c.Number).Select(c => c.Number),
            "where_then_negation" => q => q.SelectMany(x => x.Children).Where(c => c.Number % 2 == 0)
                .OrderBy(c => -c.Number).Select(c => c.Number),
            "paged_parents_negation" => q => q.OrderBy(x => x.Number).Skip(1).Take(3).SelectMany(x => x.Children)
                .OrderBy(c => -c.Number).Select(c => c.Number),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };

        await ShouldMatchLinqToObjectsAsync(docs, query, shape);
    }
}

/// <summary>
/// Values a closed ordering key reads (marten#5950). <see cref="String" /> is named like
/// <see cref="ComplianceLinqTarget.String" /> on purpose: a store that resolves a static's name against the document
/// orders by the document's member instead.
/// </summary>
public static class LinqClosedOrderingProbe
{
    public static int Value = 3;

    public static string String = "b";

    public static int[][] Jagged = [[1, 2], [3, 4]];
}
