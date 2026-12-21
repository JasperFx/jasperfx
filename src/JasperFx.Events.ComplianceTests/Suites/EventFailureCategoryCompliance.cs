using System;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// jasperfx#1469: the event store failure categories that <see cref="ComplianceExceptionKind" /> declared and no
/// running fact asserted: <see cref="ComplianceExceptionKind.NonExistentStream" />,
/// <see cref="ComplianceExceptionKind.UnknownEventType" />,
/// <see cref="ComplianceExceptionKind.EventDeserializationFailure" /> and
/// <see cref="ComplianceExceptionKind.StreamLocked" />. Each is asserted by category, so a store that owns its
/// exception hierarchy names its type through
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.ExceptionTypeFor" />.
/// </summary>
/// <remarks>
/// <para>
/// Ported from Marten: <c>append_events_with_optimistic_or_exclusive_locks</c> (the optimistic and exclusive sad
/// paths for a missing stream and for a locked one), <c>fetching_live_aggregates_for_writing</c>
/// (<c>fetch_existing_stream_for_writing_Guid_identifier_sad_path</c>) and
/// <c>Bug_1019_event_type_not_found_bad_exception_message</c>. Polecat and Fisher keep parity copies of the first
/// two.
/// </para>
/// <para>
/// The non-existent stream facts run on every store. The others need a seam that reaches underneath the store or
/// a lock a second session can run into, so they are gated: <c>SupportsUnknownEventTypes</c>,
/// <c>SupportsUnreadableEvents</c> and <c>SupportsStreamLocking</c>.
/// </para>
/// </remarks>
public abstract class EventFailureCategoryCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_failures";
        config.AddEventType<AccountOpened>();
        config.AddEventType<MoneyDeposited>();
        config.AddEventType<MoneyWithdrawn>();
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private async Task<Guid> anAccountAsync()
    {
        var id = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream<ComplianceAccount>(id, new AccountOpened("Ishmael"), new MoneyDeposited(10));
        await SaveChangesAsync(session);

        return id;
    }

    private async Task<long> lastSequenceOfAsync(Guid id)
    {
        await using var session = OpenSession();
        var events = await EventsFor(session).FetchStreamAsync(id, token: Cancellation);
        return events.Last().Sequence;
    }

    [Fact]
    public async Task append_optimistic_to_a_stream_that_does_not_exist_fails_as_a_non_existent_stream()
    {
        await using var session = OpenSession();

        await ShouldFailWithAsync(ComplianceExceptionKind.NonExistentStream, async () =>
        {
            await EventsFor(session).AppendOptimistic(Guid.NewGuid(), Cancellation, new MoneyDeposited(1));
            await SaveChangesAsync(session);
        });
    }

    [Fact]
    public async Task append_exclusive_to_a_stream_that_does_not_exist_fails_as_a_non_existent_stream()
    {
        await using var session = OpenSession();

        await ShouldFailWithAsync(ComplianceExceptionKind.NonExistentStream, async () =>
        {
            await EventsFor(session).AppendExclusive(Guid.NewGuid(), Cancellation, new MoneyDeposited(1));
            await SaveChangesAsync(session);
        });
    }

    [Fact]
    public async Task reading_a_stream_with_an_event_of_an_unknown_type_fails_as_an_unknown_event_type()
    {
        Assert.SkipUnless(theFixture.SupportsUnknownEventTypes,
            "This event store's fixture cannot make a stored event's type unknown");

        var id = await anAccountAsync();
        await theFixture.MakeEventTypeUnknownAsync(await lastSequenceOfAsync(id));

        await using var session = OpenSession();
        await ShouldFailWithAsync(ComplianceExceptionKind.UnknownEventType,
            async () => await EventsFor(session).FetchStreamAsync(id, token: Cancellation));
    }

    [Fact]
    public async Task reading_a_stream_with_an_unreadable_event_fails_as_a_deserialization_failure()
    {
        Assert.SkipUnless(theFixture.SupportsUnreadableEvents,
            "This event store's fixture cannot make a stored event unreadable");

        var id = await anAccountAsync();
        await theFixture.MakeEventUnreadableAsync(await lastSequenceOfAsync(id));

        await using var session = OpenSession();
        await ShouldFailWithAsync(ComplianceExceptionKind.EventDeserializationFailure,
            async () => await EventsFor(session).FetchStreamAsync(id, token: Cancellation));
    }

    [Fact]
    public async Task an_exclusive_fetch_of_a_stream_another_session_holds_fails_as_stream_locked()
    {
        Assert.SkipUnless(theFixture.SupportsStreamLocking,
            "This event store does not take a stream lock a second session can run into");

        var id = await anAccountAsync();

        await using var holder = OpenSession();
        var held = await EventsFor(holder).FetchForExclusiveWriting<ComplianceAccount>(id, Cancellation);
        held.Aggregate.ShouldNotBeNull().Balance.ShouldBe(10);

        await using var other = theFixture.OpenSessionThatGivesUpOnLocksQuickly();
        await ShouldFailWithAsync(ComplianceExceptionKind.StreamLocked,
            async () => await EventsFor(other).FetchForExclusiveWriting<ComplianceAccount>(id, Cancellation));
    }

    [Fact]
    public async Task append_exclusive_to_a_stream_another_session_holds_fails_as_stream_locked()
    {
        Assert.SkipUnless(theFixture.SupportsStreamLocking,
            "This event store does not take a stream lock a second session can run into");

        var id = await anAccountAsync();

        await using var holder = OpenSession();
        await EventsFor(holder).AppendExclusive(id, Cancellation, new MoneyDeposited(5));

        await using var other = theFixture.OpenSessionThatGivesUpOnLocksQuickly();
        await ShouldFailWithAsync(ComplianceExceptionKind.StreamLocked, async () =>
        {
            await EventsFor(other).AppendExclusive(id, Cancellation, new MoneyWithdrawn(1));
            await SaveChangesAsync(other);
        });
    }
}
