using System;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Event append events

public record AppendLedgerOpened(string Owner);

public record AppendLedgerCredited(decimal Amount);

public record AppendLedgerNoted(string Note);

#endregion

/// <summary>
/// The stream start and append contract (jasperfx#1472): what <c>StartStream</c>, <c>Append</c>,
/// <c>AppendOptimistic</c> and <c>AppendExclusive</c> refuse, and several streams committed in one unit of work.
/// </summary>
/// <remarks>
/// <para>
/// Ported from Marten's <c>start_stream_should_enforce_that_it_is_a_new_stream</c>,
/// <c>cannot_start_a_stream_with_zero_events</c>,
/// <c>append_events_optimistic_or_exclusive_with_guid_identity</c> / <c>_with_string_identity</c> and
/// <c>event_store_with_string_identifiers_for_stream.store_on_multiple_streams_at_a_time</c>, whose own file says it
/// "has no compliance equivalent". The happy paths of <c>AppendOptimistic</c> / <c>AppendExclusive</c> and the
/// expected-version facts are already in <see cref="FetchForWritingCompliance{TFixture,TOperations,TQuerySession}" />
/// and <see cref="StringStreamIdentityCompliance{TFixture,TOperations,TQuerySession}" />, and the same stream id in
/// two tenants in <see cref="ConjoinedEventTenancyCompliance{TFixture,TOperations,TQuerySession}" />; this suite has
/// the refusals those leave out.
/// </para>
/// <para>
/// This is the first suite that asserts <see cref="ComplianceExceptionKind.ExistingStreamIdCollision" /> and
/// <see cref="ComplianceExceptionKind.NonExistentStream" /> directly: both were declared and never asserted.
/// <see cref="EmptyEventStreamException" /> is asserted by its type, because the refusal is thrown by the shared
/// <c>EventOperationsBase</c> every store's event operations derive from, before anything reaches the store.
/// </para>
/// <para>
/// Not here: a locked stream refusing a second writer during <c>AppendExclusive</c>. Marten reports a lock timeout
/// through its own command exception, and Fisher's single writer waits on SQLite's lock, so there is no shared
/// failure to assert. Nor Marten's <c>UseMandatoryStreamTypeDeclaration</c>, which no other store has.
/// </para>
/// </remarks>
public abstract partial class EventAppendCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static void addEventTypes(ComplianceStoreConfig config)
    {
        config.AddEventType<AppendLedgerOpened>();
        config.AddEventType<AppendLedgerCredited>();
        config.AddEventType<AppendLedgerNoted>();
    }

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_event_append";
        addEventTypes(config);
    };

    private static readonly Action<ComplianceStoreConfig> _stringConfiguration = config =>
    {
        config.SchemaName = "compliance_event_append_string";
        config.StreamIdentity = Events.StreamIdentity.AsString;
        addEventTypes(config);
    };

    private static readonly Action<ComplianceStoreConfig> _conjoinedConfiguration = config =>
    {
        config.SchemaName = "compliance_event_append_conjoined";
        config.ConjoinedEventTenancy = true;
        addEventTypes(config);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private async Task useAsync(Action<ComplianceStoreConfig> configuration)
    {
        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
    }

    private async Task<TOperations> openForTenantAsync(string tenantId)
    {
        var store = (IEventStore<TOperations, TQuerySession>)theFixture.EventStore;
        var database = (await theFixture.EventStore.AllDatabases()).First();
        return store.OpenSession(database, tenantId);
    }

    private static string newKey() => "ledger-" + Guid.NewGuid().ToString("N");

    // ---- StartStream ----

    // Marten: start_stream_should_enforce_that_it_is_a_new_stream.throw_exception_if_start_stream_is_called_on_existing_stream
    [Fact]
    public async Task starting_a_stream_that_already_exists_is_refused()
    {
        var streamId = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(streamId, new AppendLedgerOpened("Ada"));
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(streamId, new AppendLedgerOpened("Grace"));
            await ShouldFailWithAsync(ComplianceExceptionKind.ExistingStreamIdCollision,
                () => SaveChangesAsync(session));
        }

        // The refused start wrote nothing over the stream that was there.
        await using var query = OpenSession();
        var events = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);
        events.Count.ShouldBe(1);
        events[0].Data.ShouldBe(new AppendLedgerOpened("Ada"));
    }

    // Marten: cannot_start_a_stream_with_zero_events.cannot_start_the_same_stream_twice_with_the_same_session
    [Fact]
    public async Task starting_the_same_stream_again_on_the_session_that_started_it_is_refused()
    {
        await useAsync(_stringConfiguration);
        var key = newKey();

        await using var session = OpenSession();
        EventsFor(session).StartStream(key, new AppendLedgerOpened("Ada"));
        await SaveChangesAsync(session);

        EventsFor(session).StartStream(key, new AppendLedgerOpened("Ada"));
        await ShouldFailWithAsync(ComplianceExceptionKind.ExistingStreamIdCollision,
            () => SaveChangesAsync(session));
    }

    // Marten: cannot_start_a_stream_with_zero_events.should_be_unable_to_start_a_stream_without_any_events_as_guid
    [Fact]
    public async Task a_stream_cannot_be_started_without_events()
    {
        await using var session = OpenSession();

        Should.Throw<EmptyEventStreamException>(() => EventsFor(session).StartStream(Guid.NewGuid()));
        Should.Throw<EmptyEventStreamException>(() =>
            EventsFor(session).StartStream<AppendLedger>(Guid.NewGuid()));
    }

    // Marten: cannot_start_a_stream_with_zero_events.should_be_unable_to_start_a_stream_without_any_events_as_string
    [Fact]
    public async Task a_string_keyed_stream_cannot_be_started_without_events()
    {
        await useAsync(_stringConfiguration);

        await using var session = OpenSession();

        Should.Throw<EmptyEventStreamException>(() => EventsFor(session).StartStream(newKey()));
        Should.Throw<EmptyEventStreamException>(() => EventsFor(session).StartStream<AppendLedger>(newKey()));
    }

    // Marten: start_stream_should_enforce_that_it_is_a_new_stream
    //   .does_not_throw_exception_if_start_stream_is_called_on_existing_stream_with_the_same_tenant_and_tenancy_style_conjoined
    // (which, despite its name, asserts the collision)
    [Fact]
    public async Task under_conjoined_tenancy_starting_an_existing_stream_in_its_own_tenant_is_refused()
    {
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy,
            "This event store does not support conjoined event tenancy");
        await useAsync(_conjoinedConfiguration);

        var streamId = Guid.NewGuid();

        await using (var session = await openForTenantAsync("acme"))
        {
            EventsFor(session).StartStream(streamId, new AppendLedgerOpened("Ada"));
            await SaveChangesAsync(session);
        }

        await using (var session = await openForTenantAsync("acme"))
        {
            EventsFor(session).StartStream(streamId, new AppendLedgerOpened("Ada"));
            await ShouldFailWithAsync(ComplianceExceptionKind.ExistingStreamIdCollision,
                () => SaveChangesAsync(session));
        }
    }

    // ---- AppendOptimistic / AppendExclusive against a missing stream ----

    // The Guid-keyed pair (append_*_sad_path_because_the_stream_does_not_already_exist with Guid identity) is pinned
    // by EventFailureCategoryCompliance (jasperfx#1469); only the string-keyed pair is new here.

    // Marten: append_events_optimistic_or_exclusive_with_string_identity
    //   .append_optimistic_sad_path_because_the_stream_does_not_already_exist
    [Fact]
    public async Task appending_optimistically_to_a_string_key_that_does_not_exist_is_refused()
    {
        await useAsync(_stringConfiguration);

        await using var session = OpenSession();
        await ShouldFailWithAsync(ComplianceExceptionKind.NonExistentStream,
            () => EventsFor(session).AppendOptimistic(newKey(), Cancellation, new AppendLedgerCredited(10)));
    }

    // Marten: append_events_optimistic_or_exclusive_with_string_identity
    //   .append_exclusive_sad_path_because_the_stream_does_not_already_exist
    [Fact]
    public async Task appending_exclusively_to_a_string_key_that_does_not_exist_is_refused()
    {
        await useAsync(_stringConfiguration);

        await using var session = OpenSession();
        await ShouldFailWithAsync(ComplianceExceptionKind.NonExistentStream,
            () => EventsFor(session).AppendExclusive(newKey(), Cancellation, new AppendLedgerCredited(10)));
    }

    // ---- AppendOptimistic losing a race ----

    // Marten: append_events_optimistic_or_exclusive_with_guid_identity.append_optimistic_sad_path_with_concurrency_issue
    [Fact]
    public async Task an_optimistic_append_fails_when_another_write_commits_first()
    {
        var streamId = Guid.NewGuid();

        await using var first = OpenSession();
        EventsFor(first).StartStream(streamId, new AppendLedgerOpened("Ada"), new AppendLedgerCredited(10));
        await SaveChangesAsync(first);

        // Reads the stream's version now, and checks it at commit
        await EventsFor(first).AppendOptimistic(streamId, Cancellation, new AppendLedgerCredited(20));

        await using (var second = OpenSession())
        {
            EventsFor(second).Append(streamId, new AppendLedgerNoted("in between"));
            await SaveChangesAsync(second);
        }

        await ShouldFailWithAsync<ConcurrencyException>(() => SaveChangesAsync(first));

        await using var query = OpenSession();
        var state = await EventsFor(query).FetchStreamStateAsync(streamId, Cancellation);
        state.ShouldNotBeNull().Version.ShouldBe(3);
    }

    // Marten: append_events_optimistic_or_exclusive_with_string_identity.append_optimistic_sad_path_with_concurrency_issue
    [Fact]
    public async Task an_optimistic_append_to_a_string_key_fails_when_another_write_commits_first()
    {
        await useAsync(_stringConfiguration);
        var key = newKey();

        await using var first = OpenSession();
        EventsFor(first).StartStream(key, new AppendLedgerOpened("Ada"), new AppendLedgerCredited(10));
        await SaveChangesAsync(first);

        await EventsFor(first).AppendOptimistic(key, Cancellation, new AppendLedgerCredited(20));

        await using (var second = OpenSession())
        {
            EventsFor(second).Append(key, new AppendLedgerNoted("in between"));
            await SaveChangesAsync(second);
        }

        await ShouldFailWithAsync<ConcurrencyException>(() => SaveChangesAsync(first));

        await using var query = OpenSession();
        var state = await EventsFor(query).FetchStreamStateAsync(key, Cancellation);
        state.ShouldNotBeNull().Version.ShouldBe(3);
    }

    // ---- Several streams in one unit of work ----

    // Marten: event_store_with_string_identifiers_for_stream.store_on_multiple_streams_at_a_time
    [Fact]
    public async Task several_string_keyed_streams_commit_in_one_unit_of_work()
    {
        await useAsync(_stringConfiguration);
        var first = newKey();
        var second = newKey();

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(first, new AppendLedgerNoted("a"), new AppendLedgerNoted("b"));
            EventsFor(session).Append(second, new AppendLedgerNoted("c"), new AppendLedgerNoted("d"),
                new AppendLedgerNoted("e"));
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();

        var firstState = (await EventsFor(query).FetchStreamStateAsync(first, Cancellation)).ShouldNotBeNull();
        firstState.Key.ShouldBe(first);
        firstState.Version.ShouldBe(2);

        var secondState = (await EventsFor(query).FetchStreamStateAsync(second, Cancellation)).ShouldNotBeNull();
        secondState.Key.ShouldBe(second);
        secondState.Version.ShouldBe(3);
    }

    // ---- Append at an expected version ----

    // jasperfx#1519: Append(stream, expectedVersion, events) refused a version below the event count only after the
    // events had joined the session's pending action, so an application that caught the refusal and saved the session
    // for its other work stored them with no version check.
    [Fact]
    public async Task a_refused_append_at_an_expected_version_leaves_nothing_to_save()
    {
        var streamId = Guid.NewGuid();
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(streamId, new AppendLedgerOpened("Ada"), new AppendLedgerCredited(5));
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            Should.Throw<ArgumentOutOfRangeException>(() => EventsFor(session).Append(streamId, 1,
                new AppendLedgerCredited(10), new AppendLedgerCredited(20)));

            // An earlier append on the same session keeps its events, and only the refused call's are dropped
            EventsFor(session).Append(streamId, new AppendLedgerNoted("kept"));
            Should.Throw<ArgumentOutOfRangeException>(() =>
                EventsFor(session).Append(streamId, 1, new AppendLedgerCredited(30)));

            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        var events = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);
        events.Select(x => x.Data).ShouldBe(new object[]
        {
            new AppendLedgerOpened("Ada"), new AppendLedgerCredited(5), new AppendLedgerNoted("kept")
        });
    }

    // The string-keyed twin, on a stream that does not exist yet
    [Fact]
    public async Task a_refused_append_at_an_expected_version_to_a_string_key_leaves_nothing_to_save()
    {
        await useAsync(_stringConfiguration);
        var key = newKey();

        await using (var session = OpenSession())
        {
            Should.Throw<ArgumentOutOfRangeException>(() => EventsFor(session).Append(key, 1,
                new AppendLedgerOpened("Ada"), new AppendLedgerCredited(5)));
            Should.Throw<ArgumentOutOfRangeException>(() =>
                EventsFor(session).Append(key, -1, new AppendLedgerCredited(10)));

            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        (await EventsFor(query).FetchStreamStateAsync(key, Cancellation)).ShouldBeNull();
    }

    // The Guid twin of store_on_multiple_streams_at_a_time, mixing a started stream with appends to an existing one
    [Fact]
    public async Task several_streams_commit_in_one_unit_of_work()
    {
        var existing = Guid.NewGuid();
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(existing, new AppendLedgerOpened("Ada"));
            await SaveChangesAsync(session);
        }

        var started = Guid.NewGuid();
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(started, new AppendLedgerOpened("Grace"), new AppendLedgerCredited(5));
            EventsFor(session).Append(existing, new AppendLedgerCredited(10), new AppendLedgerCredited(20));
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        (await EventsFor(query).FetchStreamStateAsync(started, Cancellation)).ShouldNotBeNull().Version.ShouldBe(2);
        (await EventsFor(query).FetchStreamStateAsync(existing, Cancellation)).ShouldNotBeNull().Version.ShouldBe(3);

        var events = await EventsFor(query).FetchStreamAsync(existing, token: Cancellation);
        events.Select(x => x.Version).ShouldBe(new long[] { 1, 2, 3 });
    }
}

/// <summary>
/// The aggregate type the typed <c>StartStream&lt;T&gt;</c> overloads of
/// <see cref="EventAppendCompliance{TFixture,TOperations,TQuerySession}" /> name. Never registered or folded.
/// </summary>
public class AppendLedger
{
    public Guid Id { get; set; }
}
