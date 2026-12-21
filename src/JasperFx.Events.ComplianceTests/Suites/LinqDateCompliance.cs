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
/// Dates and times in LINQ predicates and projections (jasperfx#1473): <see cref="DateTime" />,
/// <see cref="DateTimeOffset" />, <see cref="DateOnly" />, <see cref="TimeOnly" /> and <see cref="TimeSpan" /> members
/// compared, ordered, projected and broken into parts: the date tests Marten, Polecat and Fisher each kept a copy of.
/// </summary>
/// <remarks>
/// <para>
/// Every <see cref="DateTime" /> a predicate compares against has <see cref="DateTimeKind.Unspecified" />: Marten refuses
/// a <see cref="DateTimeKind.Utc" /> value against a <see cref="DateTime" /> member (<c>InvalidUtcDateTimeUsageException</c>,
/// Marten's <c>Bug_2198</c>), which is Marten's own documented rule rather than a LINQ behaviour to share.
/// </para>
/// <para>
/// A projected <see cref="DateTimeOffset" /> is compared by instant, never by <see cref="DateTimeOffset.Offset" />:
/// Marten hands one back at the local offset (Npgsql), Polecat and Fisher at the stored one, and all three agree on the
/// instant. Date parts (<c>Year</c>, <c>Month</c>, ...) sit behind
/// <see cref="DocumentStorageComplianceFixture.SupportsDatePartMembers" />: Polecat and Fisher test them, Marten does not.
/// </para>
/// <para>
/// Left in each store: DayOfWeek, DayOfYear and <c>DateTime.Date</c> (Polecat only), equality across offsets and
/// member-to-member timestamp comparisons (Fisher only), and the kind a scalar <see cref="DateTime" /> read comes back
/// with (Polecat only).
/// </para>
/// </remarks>
public abstract class LinqDateCompliance<TFixture> : LinqComplianceSuite<TFixture>
    where TFixture : DocumentStorageComplianceFixture, new()
{
    private static readonly DateTime Start = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Unspecified);

    private Task<IReadOnlyList<int>> numbersWhere(
        Func<IQueryable<ComplianceLinqTarget>, IQueryable<ComplianceLinqTarget>> filter)
        => QueryAsync<ComplianceLinqTarget, int>(q => filter(q).OrderBy(x => x.Number).Select(x => x.Number));

    // Ported from: Marten Acceptance/where_clauses.cs::run_query (Date ==, !=, >, <, >=, <=, Equals, !Equals),
    // Bugs/Bug_432_querying_with_UTC_times_with_offset.cs::can_issue_queries_against_DateTime (constant on the left),
    // Bugs/Bug_6165_datetime_kind_in_object_projections.cs::filtering_and_ordering_on_the_member_still_work;
    // Polecat Bug_1208_datetime_kind_in_json_projections.cs::filtering_and_ordering_on_the_member_still_work_next_to_a_streamed_projection
    [Fact]
    public async Task date_time_comparison_operators()
    {
        var seed = await SeedAsync(Enumerable.Range(1, 5)
            .Select(i => new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = i, Date = Start.AddDays(i) })
            .ToArray());

        var pivot = Start.AddDays(3);

        await ShouldMatchLinqToObjectsAsync(seed, q => q.Where(x => x.Date == pivot).OrderBy(x => x.Number).Select(x => x.Number), "==");
        await ShouldMatchLinqToObjectsAsync(seed, q => q.Where(x => x.Date != pivot).OrderBy(x => x.Number).Select(x => x.Number), "!=");
        await ShouldMatchLinqToObjectsAsync(seed, q => q.Where(x => x.Date > pivot).OrderBy(x => x.Number).Select(x => x.Number), ">");
        await ShouldMatchLinqToObjectsAsync(seed, q => q.Where(x => x.Date >= pivot).OrderBy(x => x.Number).Select(x => x.Number), ">=");
        await ShouldMatchLinqToObjectsAsync(seed, q => q.Where(x => x.Date < pivot).OrderBy(x => x.Number).Select(x => x.Number), "<");
        await ShouldMatchLinqToObjectsAsync(seed, q => q.Where(x => x.Date <= pivot).OrderBy(x => x.Number).Select(x => x.Number), "<=");
        await ShouldMatchLinqToObjectsAsync(seed, q => q.Where(x => x.Date.Equals(pivot)).OrderBy(x => x.Number).Select(x => x.Number), "Equals");
        await ShouldMatchLinqToObjectsAsync(seed, q => q.Where(x => pivot >= x.Date).OrderBy(x => x.Number).Select(x => x.Number), "constant on the left");

        (await numbersWhere(q => q.Where(x => x.Date >= pivot.AddHours(-1) && x.Date < pivot.AddHours(1)))).ShouldBe([3]);
        (await numbersWhere(q => q.Where(x => x.Date > pivot))).ShouldBe([4, 5]);
    }

    // Ported from: Marten Acceptance/date_type_usage.cs::query, Bugs/Bug_432_querying_with_UTC_times_with_offset.cs::can_issue_queries_against_the_datetime_offset;
    // Polecat json_value_returning_tests.cs::returning_query_returns_correct_rows_end_to_end;
    // Fisher querying_documents.cs::range_comparison_on_a_timestamp_compares_instants
    [Fact]
    public async Task date_time_offset_ranges_compare_instants_across_offsets()
    {
        var seed = await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, DateOffset = new DateTimeOffset(2026, 8, 1, 12, 34, 56, 789, TimeSpan.Zero) },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, DateOffset = new DateTimeOffset(2026, 8, 1, 8, 0, 0, TimeSpan.FromHours(-5)) },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 3, DateOffset = new DateTimeOffset(2026, 8, 1, 14, 0, 0, TimeSpan.Zero) },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 4, DateOffset = new DateTimeOffset(2026, 8, 1, 20, 0, 0, TimeSpan.FromHours(9)) });

        // 13:00 UTC, written at a fourth offset.
        var boundary = new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.FromHours(-4));

        (await numbersWhere(q => q.Where(x => x.DateOffset >= boundary))).ShouldBe([2, 3]);
        (await numbersWhere(q => q.Where(x => x.DateOffset < boundary))).ShouldBe([1, 4]);
        (await numbersWhere(q => q.Where(x => boundary > x.DateOffset))).ShouldBe([1, 4]);

        await ShouldMatchLinqToObjectsAsync(seed,
            q => q.Where(x => x.DateOffset > boundary.AddMinutes(-30)).OrderBy(x => x.Number).Select(x => x.Number));
    }

    // Ported from: Marten Acceptance/nullable_types.cs::query_against_null_4;
    // Polecat additional_linq_operator_tests.cs::query_nullable_datetime_has_value_with_or
    [Fact]
    public async Task a_nullable_date_has_value_or_a_comparison()
    {
        var seed = await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, NullableDate = new DateTime(2024, 1, 1) },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, NullableDate = new DateTime(2020, 6, 15) },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 3, NullableDate = null },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 4, NullableDate = new DateTime(2030, 12, 31) },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 5, NullableDate = null });

        var pivot = new DateTime(2025, 1, 1);

        await ShouldMatchLinqToObjectsAsync(seed,
            q => q.Where(x => !x.NullableDate.HasValue || x.NullableDate > pivot).OrderBy(x => x.Number).Select(x => x.Number));
        (await numbersWhere(q => q.Where(x => !x.NullableDate.HasValue || x.NullableDate > pivot))).ShouldBe([3, 4, 5]);
        (await numbersWhere(q => q.Where(x => x.NullableDate.HasValue))).ShouldBe([1, 2, 4]);
    }

    // Ported from: Marten Operators/compare_to_operator.cs::datetime_compare_to, datetimeoffset_compare_to;
    // Polecat compare_to_operator_tests.cs::the_other_primitives; Fisher compare_to_comparisons.cs::the_other_primitives
    [Fact]
    public async Task compare_to_on_date_time_and_date_time_offset()
    {
        var seed = await SeedAsync(Enumerable.Range(1, 20).Select(i => new ComplianceLinqTarget
        {
            Id = Guid.NewGuid(),
            Number = i,
            Date = new DateTime(2026, 1, 1).AddDays(i),
            DateOffset = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(i)
        }).ToArray());

        var date = new DateTime(2026, 1, 11);
        var offset = new DateTimeOffset(2026, 1, 11, 0, 0, 0, TimeSpan.Zero);

        await ShouldMatchLinqToObjectsAsync(seed,
            q => q.Where(x => x.Date.CompareTo(date) > 0).OrderBy(x => x.Number).Select(x => x.Number), "DateTime > 0");
        await ShouldMatchLinqToObjectsAsync(seed,
            q => q.Where(x => x.Date.CompareTo(date) == 0).OrderBy(x => x.Number).Select(x => x.Number), "DateTime == 0");
        await ShouldMatchLinqToObjectsAsync(seed,
            q => q.Where(x => x.DateOffset.CompareTo(offset) <= 0).OrderBy(x => x.Number).Select(x => x.Number), "DateTimeOffset <= 0");
    }

    // Ported from: Polecat compare_to_operator_tests.cs::the_other_primitives (DateOnly);
    // Fisher compare_to_comparisons.cs::the_other_primitives (DateOnly)
    [Fact]
    public async Task compare_to_on_date_only()
    {
        var seed = await SeedAsync(Enumerable.Range(1, 20).Select(i => new ComplianceLinqTarget
        {
            Id = Guid.NewGuid(), Number = i, Day = new DateOnly(2026, 1, 1).AddDays(i)
        }).ToArray());

        var pivot = new DateOnly(2026, 1, 8);

        await ShouldMatchLinqToObjectsAsync(seed,
            q => q.Where(x => x.Day.CompareTo(pivot) < 0).OrderBy(x => x.Number).Select(x => x.Number), "< 0");
        await ShouldMatchLinqToObjectsAsync(seed,
            q => q.Where(x => x.Day.CompareTo(pivot) >= 0).OrderBy(x => x.Number).Select(x => x.Number), ">= 0");
    }

    // Ported from: Polecat clr_only_member_tests.cs::date_time_offset_parts_are_the_local_parts_dotnet_reports, date_time_parts,
    // date_only_and_time_only_parts; Fisher members_below_a_scalar.cs::date_parts_are_read_at_the_values_own_offset,
    // every_date_type_has_its_parts
    [Fact]
    public async Task date_parts_are_read_at_the_values_own_offset()
    {
        Require(theFixture.SupportsDatePartMembers, nameof(DocumentStorageComplianceFixture.SupportsDatePartMembers));

        await SeedAsync(
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(),
                Number = 1,
                // 01:30:45 UTC on the next day: every part differs between the stored offset and UTC.
                DateOffset = new DateTimeOffset(2025, 12, 31, 23, 30, 45, TimeSpan.FromHours(-2)),
                Date = new DateTime(2027, 11, 12, 13, 14, 15),
                Day = new DateOnly(2024, 2, 29),
                Time = new TimeOnly(13, 14, 15)
            },
            new ComplianceLinqTarget
            {
                Id = Guid.NewGuid(),
                Number = 2,
                DateOffset = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero),
                Date = new DateTime(2026, 3, 4, 5, 6, 7),
                Day = new DateOnly(2026, 3, 4),
                Time = new TimeOnly(5, 6, 7)
            });

        (await numbersWhere(q => q.Where(x => x.DateOffset.Year == 2025))).ShouldBe([1]);
        (await numbersWhere(q => q.Where(x => x.DateOffset.Month == 12 && x.DateOffset.Day == 31))).ShouldBe([1]);
        (await numbersWhere(q => q.Where(x => x.DateOffset.Hour == 23 && x.DateOffset.Minute == 30 && x.DateOffset.Second == 45))).ShouldBe([1]);

        (await numbersWhere(q => q.Where(x => x.Date.Year == 2027 && x.Date.Month == 11 && x.Date.Day == 12))).ShouldBe([1]);
        (await numbersWhere(q => q.Where(x => x.Date.Hour == 5 && x.Date.Minute == 6 && x.Date.Second == 7))).ShouldBe([2]);

        (await numbersWhere(q => q.Where(x => x.Day.Year == 2024 && x.Day.Month == 2 && x.Day.Day == 29))).ShouldBe([1]);
        (await numbersWhere(q => q.Where(x => x.Time.Hour == 13 && x.Time.Minute == 14 && x.Time.Second == 15))).ShouldBe([1]);
    }

    // Ported from: Polecat clr_only_member_tests.cs::a_date_part_of_a_nullable_date;
    // Fisher members_below_a_scalar.cs::a_duplicated_date_still_answers_at_its_own_offset (MaybeAt!.Value.Year)
    [Fact]
    public async Task a_date_part_of_a_nullable_date()
    {
        Require(theFixture.SupportsDatePartMembers, nameof(DocumentStorageComplianceFixture.SupportsDatePartMembers));

        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, NullableDate = new DateTime(2023, 5, 6) },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, NullableDate = new DateTime(2024, 5, 6) });

        (await numbersWhere(q => q.Where(x => x.NullableDate!.Value.Year == 2023))).ShouldBe([1]);
    }

    // Ported from: Polecat clr_only_member_execution_path_tests.cs::select_reads_each_translation_per_row (Select(Created.Year));
    // Fisher members_below_a_scalar.cs::a_date_part_can_be_selected_ordered_and_grouped
    [Fact]
    public async Task a_date_part_can_be_ordered_and_projected()
    {
        Require(theFixture.SupportsDatePartMembers, nameof(DocumentStorageComplianceFixture.SupportsDatePartMembers));

        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, Date = new DateTime(2026, 4, 1) },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, Date = new DateTime(2027, 11, 12) },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 3, Date = new DateTime(2001, 1, 1) });

        var years = await QueryAsync<ComplianceLinqTarget, int>(q =>
            q.OrderByDescending(x => x.Date.Year).Select(x => x.Date.Year));

        years.ShouldBe([2027, 2026, 2001]);
    }

    // Ported from: Polecat clr_only_member_tests.cs::a_clr_only_member_with_no_translation_is_refused_in_an_order_by
    // (TimeSpan.TotalHours); Fisher members_below_a_scalar.cs::what_cannot_be_translated_is_refused_by_name_in_every_position
    // (OrderBy(Span.TotalHours))
    [Fact]
    public async Task ordering_by_a_time_span_total_is_refused()
    {
        await ShouldBeRefusedAsync<ComplianceLinqTarget, ComplianceLinqTarget>(q => q.OrderBy(x => x.Duration.TotalHours));
    }

    // Ported from: Marten Acceptance/date_type_usage.cs::can_select_DateTimeOffset_and_will_return_localtime;
    // Polecat projected_single_value_tests.cs::every_kind_of_scalar_reads_as_its_own_type;
    // Fisher projecting_queries.cs::projected_values_use_the_same_conversions_a_document_read_does
    [Fact]
    public async Task a_projected_date_time_offset_is_the_stored_instant()
    {
        var first = new DateTimeOffset(2026, 11, 2, 8, 30, 0, TimeSpan.Zero);
        var second = new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.FromHours(2));

        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, DateOffset = first },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, DateOffset = second });

        var projected = await QueryAsync<ComplianceLinqTarget, DateTimeOffset>(q =>
            q.OrderBy(x => x.Number).Select(x => x.DateOffset));

        // Compared as instants: Marten reads a timestamptz back at the local offset.
        projected.Select(x => x.UtcDateTime).ShouldBe([first.UtcDateTime, second.UtcDateTime]);
    }

    // Ported from: Marten Bugs/Bug_dateonly_timeonly_scalar_projection.cs::select_dateonly_scalar_directly,
    // select_timeonly_scalar_directly, select_dateonly_with_where; Fisher serializer_shaped_projections.cs::a_date_only_member_projects,
    // a_time_only_member_projects, the_serializer_shaped_members_project_together_in_an_anonymous_type
    [Fact]
    public async Task date_only_and_time_only_members_project()
    {
        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, Day = new DateOnly(2026, 4, 29), Time = new TimeOnly(9, 30) },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, Day = new DateOnly(2026, 5, 1), Time = new TimeOnly(14, 0) });

        (await QueryAsync<ComplianceLinqTarget, DateOnly>(q => q.OrderByDescending(x => x.Day).Select(x => x.Day)))
            .ShouldBe([new DateOnly(2026, 5, 1), new DateOnly(2026, 4, 29)]);

        (await QueryAsync<ComplianceLinqTarget, TimeOnly>(q => q.OrderBy(x => x.Number).Select(x => x.Time)))
            .ShouldBe([new TimeOnly(9, 30), new TimeOnly(14, 0)]);

        var minimum = new DateOnly(2026, 5, 1);
        (await QueryAsync<ComplianceLinqTarget, DateOnly>(q => q.Where(x => x.Day >= minimum).Select(x => x.Day)))
            .ShouldBe([new DateOnly(2026, 5, 1)]);

        var both = await QueryAsync<ComplianceLinqTarget, LinqDateOnlyTimeOnlyView>(q =>
            q.OrderBy(x => x.Number).Select(x => new LinqDateOnlyTimeOnlyView { Day = x.Day, Time = x.Time }));
        both.Select(x => (x.Day, x.Time)).ShouldBe([
            (new DateOnly(2026, 4, 29), new TimeOnly(9, 30)),
            (new DateOnly(2026, 5, 1), new TimeOnly(14, 0))
        ]);
    }

    // Ported from: Marten Acceptance/querying_against_timespan.cs::select_to_time_span;
    // Fisher serializer_shaped_projections.cs::a_time_span_member_projects
    [Fact]
    public async Task a_time_span_member_projects()
    {
        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, Duration = TimeSpan.FromSeconds(90) },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, Duration = new TimeSpan(1, 2, 3, 4) });

        (await QueryAsync<ComplianceLinqTarget, TimeSpan>(q => q.OrderBy(x => x.Number).Select(x => x.Duration)))
            .ShouldBe([TimeSpan.FromSeconds(90), new TimeSpan(1, 2, 3, 4)]);
    }

    // Ported from: Marten Bugs/Bug_6165_datetime_kind_in_object_projections.cs::an_anonymous_type_keeps_the_kind_the_loaded_document_has,
    // a_dto_keeps_the_kind_the_loaded_document_has; Polecat Bug_1208_datetime_kind_in_json_projections.cs::the_loaded_document_and_an_in_memory_select_are_utc,
    // a_distinct_anonymous_projection_keeps_the_kind, a_distinct_dto_projection_keeps_the_kind
    [Fact]
    public async Task an_object_projection_keeps_the_kind_of_a_utc_date_time()
    {
        var created = new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Utc);
        var closed = new DateTime(2026, 11, 24, 8, 30, 15, DateTimeKind.Utc);

        await SeedAsync(
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 1, Date = created, NullableDate = closed },
            new ComplianceLinqTarget { Id = Guid.NewGuid(), Number = 2, Date = created, NullableDate = null });

        await using (var session = QuerySession())
        {
            var loaded = await session.Query<ComplianceLinqTarget>().OrderBy(x => x.Number).ToListAsync(Cancellation);
            loaded[0].Date.Kind.ShouldBe(DateTimeKind.Utc);
            loaded[0].NullableDate!.Value.Kind.ShouldBe(DateTimeKind.Utc);
        }

        var anonymous = await QueryAsync<ComplianceLinqTarget, LinqDateKindView>(q =>
            q.OrderBy(x => x.Number).Select(x => new LinqDateKindView { Date = x.Date, NullableDate = x.NullableDate }));

        anonymous.Count.ShouldBe(2);
        anonymous[0].Date.ShouldBe(created);
        anonymous[0].Date.Kind.ShouldBe(DateTimeKind.Utc);
        anonymous[0].NullableDate.ShouldBe(closed);
        anonymous[0].NullableDate!.Value.Kind.ShouldBe(DateTimeKind.Utc);
        anonymous[1].NullableDate.ShouldBeNull();

        await using (var session = QuerySession())
        {
            var projected = await session.Query<ComplianceLinqTarget>()
                .OrderBy(x => x.Number)
                .Select(x => new { x.Date, x.NullableDate })
                .ToListAsync(Cancellation);

            projected[0].Date.ShouldBe(created);
            projected[0].Date.Kind.ShouldBe(DateTimeKind.Utc);
            projected[0].NullableDate!.Value.Kind.ShouldBe(DateTimeKind.Utc);
            projected[1].NullableDate.ShouldBeNull();
        }
    }
}

/// <summary>
/// A member-initialised projection of <see cref="ComplianceLinqTarget" />'s date members.
/// </summary>
public class LinqDateKindView
{
    public DateTime Date { get; set; }

    public DateTime? NullableDate { get; set; }
}

/// <summary>
/// A member-initialised projection of <see cref="ComplianceLinqTarget.Day" /> and <see cref="ComplianceLinqTarget.Time" />.
/// </summary>
public class LinqDateOnlyTimeOnlyView
{
    public DateOnly Day { get; set; }

    public TimeOnly Time { get; set; }
}
