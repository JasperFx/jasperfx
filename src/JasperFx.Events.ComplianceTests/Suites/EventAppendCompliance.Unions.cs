#if NET11_0_OR_GREATER
using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1529: a C# union appended as an event. .NET 11 only; gated on SupportsUnionTypes. Ported from the same six
// behaviors in Marten's EventSourcingTests/Unions/union_event_tests.cs, Polecat's
// Polecat.EventSourcingTests/Unions/union_event_tests.cs and Fisher's Fisher.Tests/Unions/union_events.cs.
public abstract partial class EventAppendCompliance<TFixture, TOperations, TQuerySession>
{
    private static readonly Action<ComplianceStoreConfig> _unionConfiguration = config =>
    {
        config.SchemaName = "compliance_event_append_unions";
        config.AddEventType<ComplianceUnionLedgerOpened>();

        // Only the union: registering it registers its cases (and never the union itself)
        config.AddEventType<ComplianceUnionLedgerEvent>();
        config.Snapshot<ComplianceUnionLedger>(SnapshotLifecycle.Inline);
    };

    private async Task useUnionsAsync()
    {
        Assert.SkipUnless(theFixture.SupportsUnionTypes,
            $"{typeof(TFixture).Name} does not claim SupportsUnionTypes (jasperfx#1529)");
        await useAsync(_unionConfiguration);
    }

    private async Task<Guid> aLedgerWithUnionsAsync()
    {
        var id = Guid.NewGuid();
        await using var session = OpenSession();
        EventsFor(session).StartStream<ComplianceUnionLedger>(id,
            new ComplianceUnionLedgerOpened("Ann"),
            new ComplianceUnionLedgerEvent(new ComplianceUnionFundsDeposited(100m)),
            new ComplianceUnionLedgerEvent(new ComplianceUnionFundsWithdrawn(30m, "rent")));
        await SaveChangesAsync(session);
        return id;
    }

    // Marten/Polecat: an_appended_union_is_stored_as_its_case; Fisher: a_union_is_stored_as_its_active_case
    [Fact]
    public async Task an_appended_union_is_stored_as_its_active_case()
    {
        await useUnionsAsync();
        var id = await aLedgerWithUnionsAsync();

        await using var session = OpenSession();
        var events = await EventsFor(session).FetchStreamAsync(id, token: Cancellation);

        events.Select(x => x.Data.GetType()).ShouldBe([
            typeof(ComplianceUnionLedgerOpened), typeof(ComplianceUnionFundsDeposited), typeof(ComplianceUnionFundsWithdrawn)
        ]);
        events[1].EventTypeName.ShouldBe(EventTypeNameFor<ComplianceUnionFundsDeposited>());
        events[2].EventTypeName.ShouldBe(EventTypeNameFor<ComplianceUnionFundsWithdrawn>());
        events[2].Data.ShouldBe(new ComplianceUnionFundsWithdrawn(30m, "rent"));
    }

    // Marten, Polecat and Fisher: appending_to_an_existing_stream_unwraps_too
    [Fact]
    public async Task appending_a_union_to_an_existing_stream_unwraps_it_too()
    {
        await useUnionsAsync();
        var id = await aLedgerWithUnionsAsync();

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(id, new ComplianceUnionLedgerEvent(new ComplianceUnionFundsDeposited(5m)));
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        var events = await EventsFor(query).FetchStreamAsync(id, token: Cancellation);
        events.Count.ShouldBe(4);
        events[^1].Data.ShouldBe(new ComplianceUnionFundsDeposited(5m));
        events[^1].EventTypeName.ShouldBe(EventTypeNameFor<ComplianceUnionFundsDeposited>());
    }

    // Marten/Polecat: live_aggregation_through_apply_of_the_union + an_inline_snapshot_through_apply_of_the_union;
    // Fisher: an_apply_over_the_union_folds_live_and_inline
    [Fact]
    public async Task an_apply_over_the_union_folds_live_and_inline()
    {
        await useUnionsAsync();
        var id = await aLedgerWithUnionsAsync();

        await using var session = OpenSession();
        var live = await EventsFor(session).AggregateStreamAsync<ComplianceUnionLedger>(id, token: Cancellation);
        live.ShouldNotBeNull();
        live.Balance.ShouldBe(70m);
        live.Movements.ShouldBe(2);
        live.Owner.ShouldBe("Ann");

        var inline = await LoadDocumentAsync<ComplianceUnionLedger>(session, id);
        inline.ShouldNotBeNull();
        inline.Balance.ShouldBe(70m);
        inline.Movements.ShouldBe(2);
        inline.Owner.ShouldBe("Ann");
    }

    // Marten/Polecat: registering_a_union_registers_its_cases; Fisher: registering_the_union_registers_its_cases. The
    // store copies read the store's own list of known event types, which is not on a shared contract; the shared fact
    // holds the observable half: a store configured with only the union reads every case back under the case's name.
    [Fact]
    public async Task registering_a_union_registers_its_cases()
    {
        await useUnionsAsync();
        var id = await aLedgerWithUnionsAsync();

        EventTypeNameFor<ComplianceUnionFundsDeposited>()
            .ShouldNotBe(EventTypeNameFor<ComplianceUnionFundsWithdrawn>());

        await using var session = OpenSession();
        var events = await EventsFor(session).FetchStreamAsync(id, token: Cancellation);
        events.Skip(1).Select(x => x.EventType)
            .ShouldBe([typeof(ComplianceUnionFundsDeposited), typeof(ComplianceUnionFundsWithdrawn)]);
    }

    // Marten/Polecat: a_default_union_has_no_event_to_append; Fisher: a_default_union_is_refused. The stores refuse in
    // BuildEvent, which runs at Append in some and at the commit in others, so either may throw; nothing is written.
    [Fact]
    public async Task a_default_union_is_refused_on_append()
    {
        await useUnionsAsync();
        var id = await aLedgerWithUnionsAsync();

        await using (var session = OpenSession())
        {
            await ShouldFailWithAsync<InvalidOperationException>(async () =>
            {
                EventsFor(session).Append(id, default(ComplianceUnionLedgerEvent));
                await SaveChangesAsync(session);
            });
        }

        await using var query = OpenSession();
        (await EventsFor(query).FetchStreamAsync(id, token: Cancellation)).Count.ShouldBe(3);
    }
}
#endif
