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
/// Joins between two document types (jasperfx#1473): the hand-written <c>GroupJoin</c> + <c>SelectMany</c> inner and
/// left joins, the .NET 10 <c>Join</c>, <c>LeftJoin</c> and <c>RightJoin</c> operators (marten#5910), the operators a
/// caller applies after a join, ordering joined rows by a side's identity (marten#6318), and the shapes every store
/// refuses.
/// </summary>
/// <remarks>
/// <para>
/// Both sides of every join come from the same session's <c>Query&lt;T&gt;()</c>. Marten's and Polecat's
/// <c>join_operators</c> share their data (Alice and Bob with orders, Charlie with none, and an order whose customer
/// does not exist); Fisher's <c>joined_queries</c> and <c>left_and_right_joins</c> assert the same shapes over its own.
/// </para>
/// <para>
/// A projection that reads the nullable side of a left or right join guards it (<c>o == null ? null : o.Status</c>),
/// which is how Polecat and Fisher write it. Marten also accepts the unguarded <c>(decimal?)o.Amount</c> and reads null
/// for the unmatched row, and Polecat pins the same (its <c>Bug_1243</c>), but that form throws under LINQ to Objects. The
/// <c>*_without_a_null_check</c> facts cover it behind
/// <see cref="DocumentStorageComplianceFixture.SupportsUnguardedReadsOfAnUnmatchedJoinSide" /> (jasperfx#1562), with the
/// expected rows written out. <c>Include</c> is store-specific API and stays in the stores' own suites.
/// </para>
/// </remarks>
[RequiresCapability(nameof(DocumentStorageComplianceFixture.SupportsLinqJoins))]
public abstract class LinqJoinCompliance<TFixture> : LinqComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private readonly Guid _alice = Guid.NewGuid();
    private readonly Guid _bob = Guid.NewGuid();
    private readonly Guid _charlie = Guid.NewGuid();

    private void requireJoins()
        => Require(theFixture.SupportsLinqJoins, nameof(DocumentStorageComplianceFixture.SupportsLinqJoins));

    // Marten's join_operators / group_join_operator data, which Polecat's join_operator_tests and group_join_tests copy.
    private async Task seedAsync()
    {
        await PersistAsync(
            new ComplianceLinqCustomer { Id = _alice, Name = "Alice", City = "Seattle" },
            new ComplianceLinqCustomer { Id = _bob, Name = "Bob", City = "Portland" },
            // Charlie has no orders
            new ComplianceLinqCustomer { Id = _charlie, Name = "Charlie", City = "Seattle" });

        await PersistAsync(
            new ComplianceLinqOrder { Id = Guid.NewGuid(), CustomerId = _alice, Status = "Active", Amount = 100m },
            new ComplianceLinqOrder { Id = Guid.NewGuid(), CustomerId = _alice, Status = "Shipped", Amount = 200m },
            new ComplianceLinqOrder { Id = Guid.NewGuid(), CustomerId = _bob, Status = "Active", Amount = 300m },
            // An order whose customer does not exist, for the right join
            new ComplianceLinqOrder { Id = Guid.NewGuid(), CustomerId = Guid.NewGuid(), Status = "Orphaned", Amount = 400m });
    }

    /// <summary>
    /// Run a query built over one session, so both sides of the join read through it.
    /// </summary>
    private async Task<IReadOnlyList<TResult>> joinAsync<TResult>(Func<IDocumentReadOperations, IQueryable<TResult>> query)
    {
        await using var session = QuerySession();
        return await query(session).ToListAsync(Cancellation);
    }

    private async Task shouldBeRefusedAsync<TResult>(Func<IDocumentReadOperations, IQueryable<TResult>> query)
    {
        Require(theFixture.RefusesUntranslatableLinqExpressions,
            nameof(DocumentStorageComplianceFixture.RefusesUntranslatableLinqExpressions));

        await using var session = QuerySession();
        await Should.ThrowAsync<BadLinqExpressionException>(async () => await query(session).ToListAsync(Cancellation));
    }

    private static readonly LinqJoinRow[] theInnerJoin =
    [
        new("Alice", "Active", 100m),
        new("Alice", "Shipped", 200m),
        new("Bob", "Active", 300m)
    ];

    // ---------------------------------------------------------------- GroupJoin + SelectMany

    // Ported from: Marten Operators/group_join_operator.cs::GroupJoin_simple_inner_join, GroupJoin_project_to_anonymous_type;
    // Polecat group_join_tests.cs::inner_join_basic, inner_join_with_projection;
    // Fisher joined_queries.cs::an_inner_join_returns_one_row_per_match, the_query_syntax_form_is_the_same_join
    [Fact]
    public async Task group_join_with_select_many_is_an_inner_join()
    {
        requireJoins();
        await seedAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => new LinqJoinRow(x.c.Name, o.Status, o.Amount)));

        rows.ShouldBe(theInnerJoin, ignoreOrder: true);
    }

    // Ported from: Marten Operators/group_join_operator.cs::GroupJoin_select_outer_entity_properties;
    // Polecat group_join_tests.cs::inner_join_with_projection; Fisher joined_queries.cs::an_inner_join_returns_one_row_per_match
    [Fact]
    public async Task group_join_projects_members_of_the_outer_side()
    {
        requireJoins();
        await seedAsync();

        var cities = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => x.c.City));

        cities.OrderBy(x => x).ShouldBe(["Portland", "Seattle", "Seattle"]);
    }

    // Ported from: Marten Operators/group_join_operator.cs::GroupJoin_DefaultIfEmpty_left_join,
    // GroupJoin_left_join_on_id_with_query_session; Polecat group_join_tests.cs::left_join_includes_unmatched,
    // left_join_with_null_guard; Fisher joined_queries.cs::a_left_join_keeps_an_outer_row_with_no_match
    [Fact]
    public async Task group_join_with_default_if_empty_is_a_left_join()
    {
        requireJoins();
        await seedAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders.DefaultIfEmpty(),
                (x, o) => new LinqJoinRow(x.c.Name, o == null ? null : o.Status, o == null ? (decimal?)null : o.Amount)));

        rows.ShouldBe([..theInnerJoin, new LinqJoinRow("Charlie", null, null)], ignoreOrder: true);
    }

    // Ported from: Marten Operators/group_join_operator.cs::GroupJoin_inner_join_with_where_on_inner_source;
    // Polecat group_join_tests.cs::inner_join_with_where; Fisher joined_queries.cs::the_inner_querys_predicate_is_applied
    [Fact]
    public async Task a_where_on_the_inner_source_of_an_inner_join()
    {
        requireJoins();
        await seedAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>().Where(o => o.Status == "Active"), c => c.Id, o => o.CustomerId,
                (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => new LinqJoinRow(x.c.Name, o.Status, o.Amount)));

        rows.ShouldBe([new LinqJoinRow("Alice", "Active", 100m), new LinqJoinRow("Bob", "Active", 300m)], ignoreOrder: true);
    }

    // Ported from: Marten Operators/group_join_operator.cs::GroupJoin_left_join_with_where_on_inner_source;
    // Fisher joined_queries.cs::an_inner_predicate_does_not_turn_a_left_join_into_an_inner_one
    [Fact]
    public async Task a_where_on_the_inner_source_does_not_turn_a_left_join_into_an_inner_one()
    {
        requireJoins();
        await seedAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>().Where(o => o.Status == "Active"), c => c.Id, o => o.CustomerId,
                (c, orders) => new { c, orders })
            .SelectMany(x => x.orders.DefaultIfEmpty(),
                (x, o) => new LinqJoinRow(x.c.Name, o == null ? null : o.Status, o == null ? (decimal?)null : o.Amount)));

        rows.ShouldBe(
        [
            new LinqJoinRow("Alice", "Active", 100m),
            new LinqJoinRow("Bob", "Active", 300m),
            new LinqJoinRow("Charlie", null, null)
        ], ignoreOrder: true);
    }

    // Ported from: Marten Operators/group_join_operator.cs::OrderBy_after_the_join_is_applied,
    // OrderBy_and_paging_after_the_join_return_the_asked_for_page, OrderBy_after_the_join_can_order_by_the_outer_side;
    // Polecat group_join_tests.cs::inner_join_with_order_by; Fisher joined_queries.cs::ordering_after_the_join_by_either_side
    [Fact]
    public async Task ordering_and_paging_after_the_join()
    {
        requireJoins();
        await seedAsync();

        (await joinAsync(s => s.Query<ComplianceLinqCustomer>()
                .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
                .SelectMany(x => x.orders, (x, o) => o)
                .OrderByDescending(o => o.Amount)
                .Select(o => o.Amount)))
            .ShouldBe([300m, 200m, 100m]);

        (await joinAsync(s => s.Query<ComplianceLinqCustomer>()
                .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
                .SelectMany(x => x.orders, (x, o) => o)
                .OrderByDescending(o => o.Amount)
                .Skip(1)
                .Take(1)
                .Select(o => o.Amount)))
            .ShouldBe([200m]);

        (await joinAsync(s => s.Query<ComplianceLinqCustomer>()
                .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
                .SelectMany(x => x.orders, (x, o) => new { x.c.Name, o.Amount })
                .OrderByDescending(z => z.Name)
                .ThenBy(z => z.Amount)
                .Select(z => z.Name)))
            .ShouldBe(["Bob", "Alice", "Alice"]);
    }

    // Ported from: Marten Operators/group_join_operator.cs::Where_after_the_join_is_applied_when_the_projection_is_the_inner_side;
    // Polecat operators_after_group_join_tests.cs::where_order_by_then_first; Fisher joined_queries.cs::ordering_after_the_join_by_either_side
    [Fact]
    public async Task a_where_after_the_join_filters_the_joined_rows()
    {
        requireJoins();
        await seedAsync();

        var amounts = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => o)
            .Where(o => o.Amount > 150m)
            .OrderBy(o => o.Amount)
            .Select(o => o.Amount));

        amounts.ShouldBe([200m, 300m]);
    }

    // Ported from: Marten Operators/group_join_operator.cs::GroupJoin_with_Count, Count_after_the_join_respects_a_post_join_Where,
    // Count_after_the_join_counts_the_join_and_not_the_outer_side, GroupJoin_with_Any_asks_about_the_join_rather_than_the_outer_side;
    // Polecat group_join_tests.cs::inner_join_with_count, operators_after_group_join_tests.cs::any_asks_whether_the_join_has_a_row;
    // Fisher joined_queries.cs::counting_paging_and_any_over_a_join
    [Fact]
    public async Task count_and_any_over_a_join_ask_about_the_joined_rows()
    {
        requireJoins();
        await seedAsync();

        // Diana has no orders: the outer side has four customers, the join three rows
        await PersistAsync(new ComplianceLinqCustomer { Id = Guid.NewGuid(), Name = "Diana", City = "Seattle" });

        await using var s = QuerySession();

        (await s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => o)
            .CountAsync(Cancellation)).ShouldBe(3);

        (await s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => o)
            .Where(o => o.Amount > 150m)
            .CountAsync(Cancellation)).ShouldBe(2);

        (await s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => new { x.c.Name, o.Amount })
            .Where(x => x.Amount > 1000m)
            .AnyAsync(Cancellation)).ShouldBeFalse();

        (await s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => new { x.c.Name, o.Amount })
            .AnyAsync(Cancellation)).ShouldBeTrue();

        // Charlie exists on the outer side, but has no joined row
        (await s.Query<ComplianceLinqCustomer>()
            .Where(c => c.Name == "Charlie")
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => new { x.c.Name, o.Amount })
            .AnyAsync(Cancellation)).ShouldBeFalse();
    }

    // Ported from: Polecat operators_after_group_join_tests.cs::count_after_take_counts_the_page;
    // Fisher joined_queries.cs::counting_paging_and_any_over_a_join
    [Fact]
    public async Task count_over_a_paged_join_counts_the_page()
    {
        requireJoins();
        await seedAsync();

        await using var s = QuerySession();

        (await s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => new { x.c.Name, o.Amount })
            .OrderBy(x => x.Amount)
            .Take(2)
            .CountAsync(Cancellation)).ShouldBe(2);

        (await s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => new { x.c.Name, o.Amount })
            .OrderBy(x => x.Amount)
            .Take(10)
            .CountAsync(Cancellation)).ShouldBe(3);
    }

    // Ported from: Marten Operators/group_join_operator.cs::GroupJoin_with_First;
    // Polecat group_join_tests.cs::inner_join_with_first, operators_after_group_join_tests.cs::where_order_by_then_first;
    // Fisher joined_queries.cs::first_and_single_over_a_join
    [Fact]
    public async Task first_over_a_join()
    {
        requireJoins();
        await seedAsync();

        await using var s = QuerySession();

        var cheapest = await s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => new LinqJoinRow(x.c.Name, o.Status, o.Amount))
            .OrderBy(x => x.Amount)
            .FirstOrDefaultAsync(Cancellation);
        cheapest.ShouldBe(new LinqJoinRow("Alice", "Active", 100m));

        var dearestActive = await s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => new LinqJoinRow(x.c.Name, o.Status, o.Amount))
            .Where(x => x.Status == "Active")
            .OrderByDescending(x => x.Amount)
            .FirstOrDefaultAsync(Cancellation);
        dearestActive.ShouldBe(new LinqJoinRow("Bob", "Active", 300m));
    }

    // Ported from: Marten Operators/group_join_operator.cs::GroupJoin_as_final_operator_should_throw (NotSupportedException);
    // Polecat group_join_tests.cs::group_join_without_select_many_should_throw;
    // Fisher joined_queries.cs::a_group_join_without_a_select_many_is_refused (both BadLinqExpressionException)
    [Fact]
    public async Task a_group_join_without_a_select_many_is_refused()
    {
        requireJoins();
        Require(theFixture.RefusesUntranslatableLinqExpressions,
            nameof(DocumentStorageComplianceFixture.RefusesUntranslatableLinqExpressions));
        await seedAsync();

        await using var s = QuerySession();
        var ex = await Should.ThrowAsync<Exception>(async () => await s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, orders) => new { c.Name, Orders = orders.ToList() })
            .ToListAsync(Cancellation));

        // Marten refuses with NotSupportedException, Polecat and Fisher with BadLinqExpressionException: either is a refusal
        (ex is BadLinqExpressionException or NotSupportedException).ShouldBeTrue($"Unexpected {ex.GetType().FullName}: {ex.Message}");
    }

    // ---------------------------------------------------------------- .NET 10 Join / LeftJoin / RightJoin

    // Ported from: Marten Operators/join_operators.cs::join_returns_the_matching_rows;
    // Polecat join_operator_tests.cs::join_returns_the_matching_rows;
    // Fisher joined_queries.cs::a_plain_join_is_the_inner_join_without_the_grouping_step
    [Fact]
    public async Task join_returns_the_matching_rows()
    {
        requireJoins();
        await seedAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .Join(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c.Name, o.Status, o.Amount)));

        rows.ShouldBe(theInnerJoin, ignoreOrder: true);
    }

    // Ported from: Marten Operators/join_operators.cs::join_with_where_before_and_after_and_on_the_inner_source;
    // Polecat join_operator_tests.cs::join_with_where_before_on_both_sources_and_after;
    // Fisher left_and_right_joins.cs::left_join_with_where_before_on_the_inner_source_and_after
    [Fact]
    public async Task join_with_a_where_before_on_both_sources_and_after()
    {
        requireJoins();
        await seedAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .Where(c => c.City == "Seattle")
            .Join(s.Query<ComplianceLinqOrder>().Where(o => o.Status != "Cancelled"), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c.Name, o.Status, o.Amount))
            .Where(x => x.Amount > 150m));

        rows.ShouldBe([new LinqJoinRow("Alice", "Shipped", 200m)]);
    }

    // Ported from: Marten Operators/join_operators.cs::join_ordered_and_paged_after_the_join;
    // Polecat join_operator_tests.cs::join_then_order_by_skip_and_take; Fisher left_and_right_joins.cs::left_join_ordered_and_paged
    [Fact]
    public async Task join_ordered_and_paged_after_the_join()
    {
        requireJoins();
        await seedAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .Join(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c.Name, o.Status, o.Amount))
            .OrderByDescending(x => x.Amount)
            .Take(2));

        rows.Select(x => x.Amount).ShouldBe([300m, 200m]);
        rows.Select(x => x.Customer).ShouldBe(["Bob", "Alice"]);
    }

    // Ported from: Marten Operators/join_operators.cs::count_and_any_over_a_join;
    // Polecat join_operator_tests.cs::join_then_count_and_any; Fisher left_and_right_joins.cs::the_terminals_over_a_left_join
    [Fact]
    public async Task count_and_any_over_a_plain_join()
    {
        requireJoins();
        await seedAsync();

        await using var s = QuerySession();

        IQueryable<LinqJoinRow> joined() => s.Query<ComplianceLinqCustomer>()
            .Join(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c.Name, o.Status, o.Amount));

        (await joined().CountAsync(Cancellation)).ShouldBe(3);
        (await joined().Where(x => x.Amount > 250m).CountAsync(Cancellation)).ShouldBe(1);
        (await joined().AnyAsync(Cancellation)).ShouldBeTrue();
        (await joined().Where(x => x.Amount > 1000m).AnyAsync(Cancellation)).ShouldBeFalse();
    }

    // Ported from: Marten Operators/join_operators.cs::join_on_a_string_key, group_join_operator.cs::GroupJoin_on_string_field;
    // Polecat group_join_tests.cs::inner_join_on_string_property, cross_type_inner_join_on_string_field
    [Fact]
    public async Task join_on_a_string_key()
    {
        requireJoins();
        await seedAsync();

        // Customers in the same city: a self join on a member that is not the identity
        var pairs = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .Join(s.Query<ComplianceLinqCustomer>(), a => a.City, b => b.City,
                (a, b) => new LinqJoinPair(a.Name, b.Name)));

        pairs.Select(x => $"{x.First}-{x.Second}").OrderBy(x => x, StringComparer.Ordinal).ShouldBe(
        [
            "Alice-Alice", "Alice-Charlie", "Bob-Bob", "Charlie-Alice", "Charlie-Charlie"
        ]);
    }

    // Ported from: Marten Operators/join_operators.cs::left_join_keeps_an_unmatched_outer_with_a_null_inner,
    // count_over_a_left_join; Polecat join_operator_tests.cs::left_join_keeps_an_outer_row_with_no_match,
    // left_join_count_and_any_count_the_unmatched_rows; Fisher left_and_right_joins.cs::left_join_keeps_an_outer_row_with_no_match,
    // the_terminals_over_a_left_join
    [Fact]
    public async Task left_join_keeps_an_unmatched_outer_row()
    {
        requireJoins();
        await seedAsync();

        await using var s = QuerySession();

        IQueryable<LinqJoinRow> joined() => s.Query<ComplianceLinqCustomer>()
            .LeftJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c.Name, o == null ? null : o.Status, o == null ? (decimal?)null : o.Amount));

        var rows = await joined().ToListAsync(Cancellation);
        rows.ShouldBe([..theInnerJoin, new LinqJoinRow("Charlie", null, null)], ignoreOrder: true);

        (await joined().CountAsync(Cancellation)).ShouldBe(4);
    }

    // Ported from: Marten Operators/join_operators.cs::left_join_with_where_before_and_ordering_after,
    // left_join_then_a_where_on_the_outer_side; Fisher left_and_right_joins.cs::left_join_with_where_before_on_the_inner_source_and_after,
    // left_join_ordered_and_paged
    [Fact]
    public async Task left_join_with_a_where_before_and_an_ordering_after()
    {
        requireJoins();
        await seedAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .Where(c => c.City == "Seattle")
            .LeftJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c.Name, o == null ? null : o.Status, o == null ? (decimal?)null : o.Amount))
            .OrderBy(x => x.Customer));

        rows.Select(x => x.Customer).ShouldBe(["Alice", "Alice", "Charlie"]);
        rows.Last().Amount.ShouldBeNull();

        // A filter on the kept side means the same before and after the join
        var charlie = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .LeftJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c.Name, o == null ? null : o.Status, o == null ? (decimal?)null : o.Amount))
            .Where(x => x.Customer == "Charlie"));

        charlie.ShouldBe([new LinqJoinRow("Charlie", null, null)]);
    }

    // Ported from: Marten Operators/join_operators.cs::right_join_keeps_an_unmatched_inner_with_a_null_outer;
    // Polecat join_operator_tests.cs::right_join_keeps_an_inner_row_with_no_match;
    // Fisher left_and_right_joins.cs::right_join_keeps_an_inner_row_with_no_match
    [Fact]
    public async Task right_join_keeps_an_unmatched_inner_row()
    {
        requireJoins();
        await seedAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .RightJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c == null ? null : c.Name, o.Status, o.Amount)));

        rows.ShouldBe([..theInnerJoin, new LinqJoinRow(null, "Orphaned", 400m)], ignoreOrder: true);
        rows.ShouldNotContain(x => x.Customer == "Charlie");
    }

    // Ported from: Marten Operators/join_operators.cs::right_join_filters_both_sources;
    // Polecat join_operator_tests.cs::right_join_with_where_before_on_both_sources;
    // Fisher left_and_right_joins.cs::right_join_filters_both_sources
    [Fact]
    public async Task right_join_filters_both_sources()
    {
        requireJoins();
        await seedAsync();

        // The Where on the customers keeps every order, and blanks the customer of the ones it removes
        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .Where(c => c.City == "Seattle")
            .RightJoin(s.Query<ComplianceLinqOrder>().Where(o => o.Status == "Active"), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c == null ? null : c.Name, o.Status, o.Amount)));

        rows.ShouldBe([new LinqJoinRow("Alice", "Active", 100m), new LinqJoinRow(null, "Active", 300m)], ignoreOrder: true);
    }

    // ---------------------------------------------------------------- jasperfx#1562: the unguarded missing side

    // The left and right join facts above with the null checks taken out: the result selector reads the missing side
    // as it would the matched one, and a store that translates it reads null. LINQ to Objects throws on that form, so
    // the expected rows are written out. The '!' only quiets the compiler; it is not in the expression tree.
    private void requireUnguardedReads()
    {
        requireJoins();
        Require(theFixture.SupportsUnguardedReadsOfAnUnmatchedJoinSide,
            nameof(DocumentStorageComplianceFixture.SupportsUnguardedReadsOfAnUnmatchedJoinSide));
    }

    // Ported from: Marten Operators/group_join_operator.cs::GroupJoin_DefaultIfEmpty_left_join
    [Fact]
    public async Task group_join_with_default_if_empty_reads_the_unmatched_side_without_a_null_check()
    {
        requireUnguardedReads();
        await seedAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders.DefaultIfEmpty(),
                (x, o) => new { CustomerName = x.c.Name, OrderAmount = (decimal?)o!.Amount }));

        // All customers appear, Charlie with no orders included: Alice(2) + Bob(1) + Charlie(1 null)
        rows.Count.ShouldBe(4);
        rows.Count(r => r.CustomerName == "Alice").ShouldBe(2);
        rows.Count(r => r.CustomerName == "Bob").ShouldBe(1);
        rows.Count(r => r.CustomerName == "Charlie").ShouldBe(1);
    }

    // Ported from: Marten Operators/join_operators.cs::left_join_keeps_an_unmatched_outer_with_a_null_inner,
    // count_over_a_left_join, left_join_with_where_before_and_ordering_after, left_join_then_a_where_on_the_outer_side;
    // Polecat Bug_1243_left_join_dereferencing_the_unmatched_side.cs::left_join_reads_a_member_of_the_unmatched_side_as_null
    [Fact]
    public async Task left_join_reads_the_unmatched_side_without_a_null_check()
    {
        requireUnguardedReads();
        await seedAsync();

        await using var s = QuerySession();

        var rows = await s.Query<ComplianceLinqCustomer>()
            .LeftJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c.Name, o!.Status, (decimal?)o.Amount))
            .ToListAsync(Cancellation);

        rows.ShouldBe([..theInnerJoin, new LinqJoinRow("Charlie", null, null)], ignoreOrder: true);

        var charlie = rows.Single(x => x.Customer == "Charlie");
        charlie.Status.ShouldBeNull();
        charlie.Amount.ShouldBeNull();

        (await s.Query<ComplianceLinqCustomer>()
            .LeftJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new { c.Name, Amount = (decimal?)o!.Amount })
            .CountAsync(Cancellation)).ShouldBe(4);

        var seattle = await s.Query<ComplianceLinqCustomer>()
            .Where(c => c.City == "Seattle")
            .LeftJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c.Name, o!.Status, (decimal?)o.Amount))
            .OrderBy(x => x.Customer)
            .ToListAsync(Cancellation);

        seattle.Select(x => x.Customer).ShouldBe(["Alice", "Alice", "Charlie"]);
        seattle.Last().Amount.ShouldBeNull();

        // A filter on the kept side means the same before and after the join
        (await s.Query<ComplianceLinqCustomer>()
                .LeftJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                    (c, o) => new LinqJoinRow(c.Name, o!.Status, (decimal?)o.Amount))
                .Where(x => x.Customer == "Charlie")
                .ToListAsync(Cancellation))
            .ShouldBe([new LinqJoinRow("Charlie", null, null)]);
    }

    // Ported from: Marten Operators/join_operators.cs::right_join_keeps_an_unmatched_inner_with_a_null_outer,
    // right_join_filters_both_sources; Polecat Bug_1243_left_join_dereferencing_the_unmatched_side.cs::
    // right_join_reads_a_member_of_the_unmatched_outer_side_as_null
    [Fact]
    public async Task right_join_reads_the_unmatched_side_without_a_null_check()
    {
        requireUnguardedReads();
        await seedAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .RightJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c!.Name, o.Status, o.Amount)));

        rows.ShouldBe([..theInnerJoin, new LinqJoinRow(null, "Orphaned", 400m)], ignoreOrder: true);

        var orphan = rows.Single(x => x.Status == "Orphaned");
        orphan.Customer.ShouldBeNull();
        orphan.Amount.ShouldBe(400m);
        rows.ShouldNotContain(x => x.Customer == "Charlie");

        // The Where on the customers keeps every order, and blanks the customer of the ones it removes
        var filtered = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .Where(c => c.City == "Seattle")
            .RightJoin(s.Query<ComplianceLinqOrder>().Where(o => o.Status == "Active"), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c!.Name, o.Status, o.Amount)));

        filtered.ShouldBe([new LinqJoinRow("Alice", "Active", 100m), new LinqJoinRow(null, "Active", 300m)],
            ignoreOrder: true);
        filtered.Single(x => x.Amount == 300m).Customer.ShouldBeNull();
    }

    // ---------------------------------------------------------------- jasperfx#1562: chained Where()s on the inner side

    // Ported from: Marten Operators/group_join_operator.cs::GroupJoin_inner_join_with_multiple_wheres_on_inner_source
    [Fact]
    public async Task two_wheres_chained_on_the_inner_source_of_an_inner_join()
    {
        requireJoins();
        Require(theFixture.SupportsChainedWheresOnAJoinedSource,
            nameof(DocumentStorageComplianceFixture.SupportsChainedWheresOnAJoinedSource));
        await seedAsync();

        // Two Where calls chained on the inner source: Active AND Amount > 200
        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>().Where(o => o.Status == "Active").Where(o => o.Amount > 200m),
                c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => new { x.c.Name, o.Amount }));

        // Only Bob's Active order with Amount=300 qualifies
        rows.Count.ShouldBe(1);
        rows.Single().Name.ShouldBe("Bob");
        rows.Single().Amount.ShouldBe(300m);
    }

#if NET11_0_OR_GREATER
    // Ported from: Marten Operators/join_operators.cs::tuple_join_returns_both_documents;
    // Polecat join_operator_tests.cs::the_tuple_overload_of_join_returns_both_documents
    [Fact]
    public async Task the_tuple_overload_of_join_returns_both_documents()
    {
        requireJoins();
        await seedAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqCustomer>()
            .Join(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId));

        rows.Select(x => (x.Outer.Name, x.Inner.Amount)).OrderBy(x => x.Amount)
            .ShouldBe([("Alice", 100m), ("Alice", 200m), ("Bob", 300m)]);
    }
#endif

    // ---------------------------------------------------------------- marten#6318: ordering by a side's identity

    private async Task<ComplianceLinqItem[]> seedItemsAsync()
    {
        var parent = new ComplianceLinqItem { Id = Guid.NewGuid(), Code = "17" };
        ComplianceLinqItem[] items =
        [
            parent,
            new ComplianceLinqItem { Id = Guid.NewGuid(), Code = "1700", ParentId = parent.Id },
            new ComplianceLinqItem { Id = Guid.NewGuid(), Code = "17", ParentId = parent.Id },
            new ComplianceLinqItem { Id = Guid.NewGuid(), Code = "19" }
        ];

        await PersistAsync(items);
        return items;
    }

    // Ported from: Marten Bugs/Bug_6318_left_join_order_by_id.cs::order_by_outer_id_after_left_join;
    // Polecat Bug_6318_left_join_order_by_id.cs::order_by_outer_id_after_left_join;
    // Fisher join_ordering_by_a_sides_id.cs::order_by_outer_id_after_left_join.
    // The order of Guid identities is store-specific (Polecat sorts SqlGuid byte groups), so this pins that the
    // ordering executes and returns every row, not where each Guid lands.
    [Fact]
    public async Task ordering_by_the_outer_sides_id_after_a_left_join()
    {
        requireJoins();
        var items = await seedItemsAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqItem>()
            .LeftJoin(s.Query<ComplianceLinqItem>(), c => c.ParentId, p => (Guid?)p.Id,
                (c, p) => new LinqJoinItemRow(c, p == null ? null : p.Code))
            .OrderBy(r => r.Item.Id));

        rows.Select(r => r.Item.Id).ShouldBe(items.Select(x => x.Id), ignoreOrder: true);
        rows.Count(r => r.ParentCode == "17").ShouldBe(2);
    }

    // Ported from: Marten Bugs/Bug_6318_left_join_order_by_id.cs::then_by_outer_id_descending_with_paging_after_left_join;
    // Polecat Bug_6318_left_join_order_by_id.cs::then_by_outer_id_descending_with_paging_after_left_join;
    // Fisher join_ordering_by_a_sides_id.cs::then_by_outer_id_descending_with_paging_after_left_join
    [Fact]
    public async Task then_by_the_outer_sides_id_with_paging_after_a_left_join()
    {
        requireJoins();
        await seedItemsAsync();

        var rows = await joinAsync(s => s.Query<ComplianceLinqItem>()
            .LeftJoin(s.Query<ComplianceLinqItem>(), c => c.ParentId, p => (Guid?)p.Id,
                (c, p) => new LinqJoinItemRow(c, p == null ? null : p.Code))
            .OrderBy(r => r.Item.Code).ThenByDescending(r => r.Item.Id)
            .Skip(1).Take(2));

        // Codes in order: 17, 17, 1700, 19 -- whichever "17" sorts second, the page is 17 then 1700
        rows.Select(r => r.Item.Code).ShouldBe(["17", "1700"]);
    }

    // Bug_6318's third shape, order_by_inner_id_when_the_inner_key_is_not_id, is left out. It orders by the nullable
    // side's Id after a left join: unguarded (c!.Id) it throws under LINQ to Objects, and guarded
    // (c == null ? null : c.Id) Marten refuses the conditional as an OrderBy() key.

    // ---------------------------------------------------------------- aggregates over a join

    // Ported from: Marten Bugs/Bug_groupjoin_distinct_and_scalar_projection.cs::scalar_sum_over_inner_join,
    // scalar_min_and_max_over_inner_join, scalar_average_over_inner_join_returns_double;
    // Fisher joined_queries.cs::the_scalar_aggregates_over_an_inner_side_member.
    // Polecat refuses an aggregate after a join (operators_after_group_join_tests.cs::an_aggregate_after_the_join_is_refused).
    [Fact]
    public async Task scalar_aggregates_over_the_joined_rows()
    {
        requireJoins();
        Require(theFixture.SupportsAggregatesOverJoins, nameof(DocumentStorageComplianceFixture.SupportsAggregatesOverJoins));
        RequireTerminators();
        await seedAsync();

        await using var s = QuerySession();

        IQueryable<LinqJoinAmount> joined() => s.Query<ComplianceLinqCustomer>()
            .GroupJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, orders) => new { c, orders })
            .SelectMany(x => x.orders, (x, o) => new LinqJoinAmount { Customer = x.c.Name, Amount = o.Amount });

        (await Terminators.SumAsync(joined(), x => x.Amount, Cancellation)).ShouldBe(600m);
        (await Terminators.MinAsync(joined(), x => x.Amount, Cancellation)).ShouldBe(100m);
        (await Terminators.MaxAsync(joined(), x => x.Amount, Cancellation)).ShouldBe(300m);
        (await Terminators.AverageAsync(joined(), x => x.Amount, Cancellation)).ShouldBe(200d, 0.0001);
    }

    // ---------------------------------------------------------------- refusals

    // Ported from: Marten Operators/join_operators_are_refused.cs::the_comparer_overload_is_refused;
    // Polecat join_operator_tests.cs (the comparer overload is refused)
    [Fact]
    public async Task the_comparer_overload_of_join_is_refused()
    {
        requireJoins();
        await seedAsync();

        await shouldBeRefusedAsync(s => s.Query<ComplianceLinqCustomer>()
            .Join(s.Query<ComplianceLinqCustomer>(), a => a.City, b => b.City,
                (a, b) => new LinqJoinPair(a.Name, b.Name), StringComparer.OrdinalIgnoreCase));
    }

    // Ported from: Marten Operators/join_operators_are_refused.cs::a_join_of_a_join_is_refused;
    // Polecat join_operator_tests.cs (a join of a join is refused)
    [Fact]
    public async Task a_join_of_a_join_is_refused()
    {
        requireJoins();
        Assert.SkipWhen(theFixture.SupportsChainedJoins,
            $"{typeof(TFixture).Name} translates a join of a join (SupportsChainedJoins); a_join_of_a_join_answers_every_joined_row covers it");
        await seedAsync();

        await shouldBeRefusedAsync(joinOfAJoin);
    }

    // fisher#804: Fisher's chained joins (its #55), which it keeps rather than refusing. Every order's city joined back to
    // every customer in that city: Alice and Charlie live in Seattle, where Alice's two orders are; Bob in Portland.
    [Fact]
    public async Task a_join_of_a_join_answers_every_joined_row()
    {
        requireJoins();
        Require(theFixture.SupportsChainedJoins, nameof(DocumentStorageComplianceFixture.SupportsChainedJoins));
        await seedAsync();

        var rows = await joinAsync(joinOfAJoin);

        rows.Select(x => (x.Customer, x.Amount)).ShouldBe(new[]
        {
            ("Alice", 100m), ("Charlie", 100m),
            ("Alice", 200m), ("Charlie", 200m),
            ("Bob", 300m)
        }, ignoreOrder: true);
    }

    private static IQueryable<LinqJoinAmount> joinOfAJoin(IDocumentReadOperations s) => s.Query<ComplianceLinqCustomer>()
        .Join(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId, (c, o) => new LinqJoinCityAmount { City = c.City, Amount = o.Amount })
        .Join(s.Query<ComplianceLinqCustomer>(), x => x.City, e => e.City, (x, e) => new LinqJoinAmount { Customer = e.Name, Amount = x.Amount });

    // Ported from: Marten Operators/join_operators_are_refused.cs::a_where_on_the_inner_side_after_a_left_join_is_refused;
    // Polecat join_operator_tests.cs::left_join_where_after_on_the_inner_side_is_refused,
    // operators_after_group_join_tests.cs::where_on_the_inner_side_of_a_left_join_is_refused.
    // Applied to the inner rows before joining, such a filter would keep the unmatched outer rows with a null inner
    // -- rows the filter after the join removes -- so it is refused rather than answered wrongly.
    [Fact]
    public async Task a_where_on_the_nullable_side_after_a_left_join_is_refused()
    {
        requireJoins();
        await seedAsync();

        await shouldBeRefusedAsync(s => s.Query<ComplianceLinqCustomer>()
            .LeftJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c.Name, o == null ? null : o.Status, o == null ? (decimal?)null : o.Amount))
            .Where(x => x.Amount > 150m));

        await shouldBeRefusedAsync(s => s.Query<ComplianceLinqCustomer>()
            .RightJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c == null ? null : c.Name, o.Status, o.Amount))
            .Where(x => x.Customer == null));
    }

#if NET11_0_OR_GREATER
    // Ported from: Marten Operators/join_operators_are_refused.cs::full_join_says_there_is_no_translation;
    // Polecat join_operator_tests.cs (FullJoin is refused, naming 'FullJoin')
    [Fact]
    public async Task full_join_is_refused()
    {
        requireJoins();
        await seedAsync();

        await shouldBeRefusedAsync(s => s.Query<ComplianceLinqCustomer>()
            .FullJoin(s.Query<ComplianceLinqOrder>(), c => c.Id, o => o.CustomerId,
                (c, o) => new LinqJoinRow(c == null ? null : c.Name, o == null ? null : o.Status, o == null ? (decimal?)null : o.Amount)));
    }
#endif
}

/// <summary>A joined customer and order, compared by value.</summary>
public record LinqJoinRow(string? Customer, string? Status, decimal? Amount);

/// <summary>Two customers paired by a join.</summary>
public record LinqJoinPair(string First, string Second);

/// <summary>A <see cref="ComplianceLinqItem" /> left-joined to its parent's code (marten#6318).</summary>
public record LinqJoinItemRow(ComplianceLinqItem Item, string? ParentCode);


public class LinqJoinAmount
{
    public string Customer { get; set; } = string.Empty;
    public decimal Amount { get; set; }
}

public class LinqJoinCityAmount
{
    public string City { get; set; } = string.Empty;
    public decimal Amount { get; set; }
}
