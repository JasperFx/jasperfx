using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Daemon.HighWater;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

public record HighWaterAdvanceStarted(string Name);

/// <summary>
/// The store-agnostic operator controls over the high water mark, <see cref="IEventStore.PreviewHighWaterAdvanceAsync" />
/// and <see cref="IEventStore.AdvanceHighWaterMarkToLatestAsync" /> (jasperfx#1031), reached through
/// <see cref="IEventStore" /> the way CritterWatch reaches them, on a database that keeps one store-global mark
/// (jasperfx#1470).
/// </summary>
/// <remarks>
/// <para>
/// Ported from Marten's and Polecat's <c>high_water_advance_contract_tests</c>, which assert the same outcomes over
/// their own tables. The facts there that pin a per-tenant mark (Polecat's, and Marten's tenant-partitioned copy)
/// and Marten's <c>Advanced</c> overload stay in the stores.
/// </para>
/// <para>
/// No daemon runs: the stored mark is written through
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.WriteHighWaterMarkAsync" />, and the hole a
/// rolled back append leaves is made with
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.DeleteStreamEventRowsAsync" />. Gated by
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.SupportsHighWaterAdvance" />.
/// </para>
/// </remarks>
[RequiresCapability("SupportsHighWaterAdvance")]
public abstract class HighWaterAdvanceCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_high_water_advance";
        config.AddEventType<HighWaterAdvanceStarted>();
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsHighWaterAdvance,
            "This event store does not support previewing and advancing the high water mark through the compliance seam");
    }

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).Single();

    /// <summary>
    /// Three appends with the middle one removed, so one sequence number between them has no committed event, and
    /// the stored mark set to the first append. Anchoring the mark matters: a store's sequence does not restart when
    /// the suite cleans its data, so a mark of zero would also count every earlier fact's numbers.
    /// </summary>
    private async Task<(long Floor, long Max)> appendWithAHoleAsync()
    {
        var before = await startStreamAsync("Before");
        var hole = await startStreamAsync("Rolled back");
        var after = await startStreamAsync("After");
        await theFixture.DeleteStreamEventRowsAsync(hole, Cancellation);

        var floor = await sequenceOfAsync(before);
        await theFixture.WriteHighWaterMarkAsync(floor, Cancellation);

        // The committed ceiling: the last append, nothing having been appended since
        return (floor, await sequenceOfAsync(after));
    }

    private async Task<Guid> startStreamAsync(string name)
    {
        var id = Guid.NewGuid();
        await using var session = OpenSession();
        EventsFor(session).StartStream(id, new HighWaterAdvanceStarted(name));
        await SaveChangesAsync(session);
        return id;
    }

    private async Task<long> sequenceOfAsync(Guid streamId)
    {
        await using var session = OpenSession();
        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        return events.Max(x => x.Sequence);
    }

    private async Task<long?> readMarkAsync()
    {
        var progress = await (await theDatabaseAsync()).AllProjectionProgress(Cancellation);
        return progress.SingleOrDefault(x => x.ShardName == ShardState.HighWaterMark)?.Sequence;
    }

    [Fact]
    public async Task the_preview_reports_the_mark_the_ceiling_and_the_hole_and_writes_nothing()
    {
        SkipUnlessSupported();
        var (floor, max) = await appendWithAHoleAsync();
        var database = await theDatabaseAsync();

        var preview = (await EventStore.PreviewHighWaterAdvanceAsync(database, null, Cancellation)).Single();

        preview.DatabaseIdentifier.ShouldBe(database.Identifier);
        preview.TenantId.ShouldBeNull();
        preview.CurrentMark.ShouldBe(floor);
        preview.CommittedCeiling.ShouldBe(max);
        preview.MissingSequenceCount.ShouldBe(1);
        preview.WouldAdvance.ShouldBeTrue();

        (await readMarkAsync()).ShouldBe(floor);
    }

    [Fact]
    public async Task an_advance_against_the_previewed_mark_moves_it_and_counts_what_it_skipped()
    {
        SkipUnlessSupported();
        var (floor, max) = await appendWithAHoleAsync();
        var database = await theDatabaseAsync();
        var preview = (await EventStore.PreviewHighWaterAdvanceAsync(database, null, Cancellation)).Single();

        var advance = (await EventStore.AdvanceHighWaterMarkToLatestAsync(database, null, preview.CurrentMark,
            Cancellation)).Single();

        advance.DatabaseIdentifier.ShouldBe(database.Identifier);
        advance.Outcome.ShouldBe(HighWaterAdvanceOutcome.Advanced);
        advance.PreviousMark.ShouldBe(floor);
        advance.NewMark.ShouldBe(max);
        advance.SkippedSequenceCount.ShouldBe(1);
        (await readMarkAsync()).ShouldBe(max);
    }

    /// <summary>The operator looked at an older mark, and the daemon has moved it on by itself since.</summary>
    [Fact]
    public async Task a_stale_expectation_is_refused_and_writes_nothing()
    {
        SkipUnlessSupported();
        var (floor, max) = await appendWithAHoleAsync();

        var advance = (await EventStore.AdvanceHighWaterMarkToLatestAsync(await theDatabaseAsync(), null, floor - 1,
            Cancellation)).Single();

        advance.Outcome.ShouldBe(HighWaterAdvanceOutcome.RefusedStaleExpectation);
        advance.PreviousMark.ShouldBe(floor);
        advance.NewMark.ShouldBe(floor);
        advance.SkippedSequenceCount.ShouldBe(0);
        (await readMarkAsync()).ShouldBe(floor);
        max.ShouldBeGreaterThan(floor);
    }

    [Fact]
    public async Task a_mark_at_the_ceiling_is_left_alone_and_never_moves_backwards()
    {
        SkipUnlessSupported();
        var (_, max) = await appendWithAHoleAsync();
        await theFixture.WriteHighWaterMarkAsync(max + 10, Cancellation);

        var advance = (await EventStore.AdvanceHighWaterMarkToLatestAsync(await theDatabaseAsync(), null, null,
            Cancellation)).Single();

        advance.Outcome.ShouldBe(HighWaterAdvanceOutcome.AlreadyAtCeiling);
        advance.PreviousMark.ShouldBe(max + 10);
        advance.NewMark.ShouldBe(max + 10);
        (await readMarkAsync()).ShouldBe(max + 10);
    }

    /// <summary>
    /// Marten's fact of the same name, without its two counts of missing sequence numbers: counted from zero they
    /// include the numbers every earlier fact used, which is why Polecat's copy leaves this fact out.
    /// </summary>
    [Fact]
    public async Task a_mark_never_stored_counts_as_zero_and_the_advance_writes_its_first_row()
    {
        SkipUnlessSupported();
        await startStreamAsync("One");
        var max = await sequenceOfAsync(await startStreamAsync("Two"));
        var database = await theDatabaseAsync();

        var preview = (await EventStore.PreviewHighWaterAdvanceAsync(database, null, Cancellation)).Single();
        preview.CurrentMark.ShouldBe(0);
        (await readMarkAsync()).ShouldBeNull();

        var advance = (await EventStore.AdvanceHighWaterMarkToLatestAsync(database, null, 0, Cancellation)).Single();

        advance.Outcome.ShouldBe(HighWaterAdvanceOutcome.Advanced);
        advance.PreviousMark.ShouldBe(0);
        advance.NewMark.ShouldBe(max);
        (await readMarkAsync()).ShouldBe(max);
    }

    [Fact]
    public async Task no_events_is_already_at_the_ceiling_and_writes_nothing()
    {
        SkipUnlessSupported();

        var advance = (await EventStore.AdvanceHighWaterMarkToLatestAsync(await theDatabaseAsync(), null, null,
            Cancellation)).Single();

        advance.Outcome.ShouldBe(HighWaterAdvanceOutcome.AlreadyAtCeiling);
        advance.NewMark.ShouldBe(0);
        (await readMarkAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task a_named_tenant_is_refused_where_the_database_keeps_one_mark()
    {
        SkipUnlessSupported();
        var (floor, _) = await appendWithAHoleAsync();
        var database = await theDatabaseAsync();

        await Should.ThrowAsync<ArgumentException>(
            () => EventStore.PreviewHighWaterAdvanceAsync(database, "red", Cancellation));
        await Should.ThrowAsync<ArgumentException>(
            () => EventStore.AdvanceHighWaterMarkToLatestAsync(database, "red", null, Cancellation));

        (await readMarkAsync()).ShouldBe(floor);
    }
}
