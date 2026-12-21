using System;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Metadata events

public record ShipmentBooked(string Reference);

public record ShipmentDispatched(DateTimeOffset When);

#endregion

/// <summary>
/// The <see cref="IEvent"/> contract itself — the envelope every store hands back around a user's
/// event body: identity, per-stream version, store-global sequence, server timestamp, type naming,
/// tenant, and the header dictionary.
/// </summary>
/// <remarks>
/// <para>
/// This is the surface most likely to drift quietly between implementations, because none of it is
/// what a test is usually looking at — it is what a test takes for granted. Two independently
/// written event stores can easily disagree on whether <c>Sequence</c> is per-stream or global, or
/// whether <c>Timestamp</c> comes from the client or the server, and nothing fails until someone
/// builds tooling on top.
/// </para>
/// <para>
/// Headers need <see cref="ComplianceStoreConfig.EnableHeaders"/> (off by default in both products),
/// but stamping them needs no fixture member — <see cref="IEvent.SetHeader"/> is shared, so the
/// suite builds an envelope with <c>BuildEvent</c> and appends it.
/// </para>
/// </remarks>
public abstract class EventMetadataCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_event_metadata";
        config.EnableHeaders = true;
        config.AddEventType<ShipmentBooked>();
        config.AddEventType<ShipmentDispatched>();
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    [Fact]
    public async Task the_envelope_is_fully_populated_after_a_round_trip()
    {
        var streamId = Guid.NewGuid();
        var before = DateTimeOffset.UtcNow.AddMinutes(-1);

        await using var session = OpenSession();
        EventsFor(session).StartStream(streamId, new ShipmentBooked("SHP-1"));
        await SaveChangesAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        var @event = events.Single();

        @event.Id.ShouldNotBe(Guid.Empty);
        @event.StreamId.ShouldBe(streamId);
        @event.Version.ShouldBe(1);
        @event.Sequence.ShouldBeGreaterThan(0);
        @event.Data.ShouldBeOfType<ShipmentBooked>();
        @event.EventType.ShouldBe(typeof(ShipmentBooked));
        @event.EventTypeName.ShouldBe(EventTypeNameFor<ShipmentBooked>());
        @event.DotNetTypeName.ShouldNotBeNullOrEmpty();
        @event.IsArchived.ShouldBeFalse();

        // Server-assigned, so all the suite can assert portably is that it is real and recent.
        @event.Timestamp.ShouldBeGreaterThan(before);
    }

    [Fact]
    public async Task version_is_per_stream_and_one_based()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream(first, new ShipmentBooked("A-1"), new ShipmentBooked("A-2"));
        EventsFor(session).StartStream(second, new ShipmentBooked("B-1"));
        await SaveChangesAsync(session);

        var firstEvents = await EventsFor(session).FetchStreamAsync(first, token: Cancellation);
        var secondEvents = await EventsFor(session).FetchStreamAsync(second, token: Cancellation);

        firstEvents.Select(x => x.Version).ShouldBe(new long[] { 1, 2 });

        // Restarts at 1 for a different stream -- Version is not the global counter.
        secondEvents.Single().Version.ShouldBe(1);
    }

    [Fact]
    public async Task sequence_is_store_global_and_monotonic_across_streams()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream(first, new ShipmentBooked("A-1"));
        await SaveChangesAsync(session);

        EventsFor(session).StartStream(second, new ShipmentBooked("B-1"));
        await SaveChangesAsync(session);

        var firstEvents = await EventsFor(session).FetchStreamAsync(first, token: Cancellation);
        var secondEvents = await EventsFor(session).FetchStreamAsync(second, token: Cancellation);

        secondEvents.Single().Sequence.ShouldBeGreaterThan(firstEvents.Single().Sequence);
    }

    [Fact]
    public async Task timestamps_advance_with_the_stream()
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream(streamId, new ShipmentBooked("SHP-1"));
        await SaveChangesAsync(session);

        await Task.Delay(50, Cancellation);

        EventsFor(session).Append(streamId, new ShipmentDispatched(DateTimeOffset.UtcNow));
        await SaveChangesAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);

        events[1].Timestamp.ShouldBeGreaterThan(events[0].Timestamp);

        // Ordering by timestamp agrees with ordering by sequence within one stream.
        events.OrderBy(x => x.Timestamp).Select(x => x.Sequence)
            .ShouldBe(events.OrderBy(x => x.Sequence).Select(x => x.Sequence));
    }

    [Fact]
    public async Task event_type_name_matches_the_registry()
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream(streamId, new ShipmentBooked("SHP-1"), new ShipmentDispatched(DateTimeOffset.UtcNow));
        await SaveChangesAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);

        // Asserted through the shared registry surface rather than any store-internal generic, so
        // this stays a zero-InternalsVisibleTo suite.
        events[0].EventTypeName.ShouldBe(EventTypeNameFor<ShipmentBooked>());
        events[1].EventTypeName.ShouldBe(EventTypeNameFor<ShipmentDispatched>());
        events[0].EventTypeName.ShouldNotBe(events[1].EventTypeName);
    }

    [Fact]
    public async Task headers_survive_the_round_trip()
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        var events = EventsFor(session);

        var wrapped = events.BuildEvent(new ShipmentBooked("SHP-1"));
        wrapped.SetHeader("origin", "compliance");
        wrapped.SetHeader("attempt", 3);
        events.StartStream(streamId, wrapped);
        await SaveChangesAsync(session);

        var stored = (await events.FetchStreamAsync(streamId, token: Cancellation)).Single();

        stored.GetHeader("origin").ShouldNotBeNull();
        stored.GetHeader("origin").ToString().ShouldBe("compliance");
        stored.GetHeader("attempt").ShouldNotBeNull();
        stored.GetHeader("attempt").ToString().ShouldBe("3");
    }

    [Fact]
    public async Task an_event_without_headers_reports_no_header_rather_than_throwing()
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream(streamId, new ShipmentBooked("SHP-1"));
        await SaveChangesAsync(session);

        var stored = (await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation)).Single();

        stored.GetHeader("nope").ShouldBeNull();
    }

    [Fact]
    public async Task events_carry_the_default_tenant_in_a_single_tenant_store()
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream(streamId, new ShipmentBooked("SHP-1"));
        await SaveChangesAsync(session);

        var stored = (await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation)).Single();

        stored.TenantId.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task the_typed_event_wrapper_exposes_the_same_metadata()
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream(streamId, new ShipmentBooked("SHP-1"));
        await SaveChangesAsync(session);

        var stored = (await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation)).Single();
        var typed = await EventsFor(session).LoadAsync<ShipmentBooked>(stored.Id, Cancellation);

        typed.ShouldNotBeNull();
        typed.Id.ShouldBe(stored.Id);
        typed.Version.ShouldBe(stored.Version);
        typed.Sequence.ShouldBe(stored.Sequence);
        typed.StreamId.ShouldBe(stored.StreamId);
        typed.Data.Reference.ShouldBe("SHP-1");
    }

    #region Opt-in metadata (jasperfx#1472)

    // Every optional column on: correlation and causation, user name and headers. Marten's
    // MetadataConfig.EnableAll(), Fisher's Events.EnableAllEventMetadata().
    private static readonly Action<ComplianceStoreConfig> _allMetadataConfiguration = config =>
    {
        config.SchemaName = "compliance_event_metadata_all";
        config.EnableCorrelationTracking = true;
        config.EnableUserNameTracking = true;
        config.EnableHeaders = true;
        config.AddEventType<ShipmentBooked>();
        config.AddEventType<ShipmentDispatched>();
    };

    // Every optional column off, which is the default in Marten 10, Polecat 6 and Fisher 2.
    private static readonly Action<ComplianceStoreConfig> _noMetadataConfiguration = config =>
    {
        config.SchemaName = "compliance_event_metadata_none";
        config.AddEventType<ShipmentBooked>();
        config.AddEventType<ShipmentDispatched>();
    };

    private async Task<Guid> startThreeEventStreamAsync(TOperations session, Action<StreamAction>? alter = null)
    {
        var streamId = Guid.NewGuid();
        var action = EventsFor(session).StartStream(streamId, new ShipmentBooked("SHP-1"),
            new ShipmentDispatched(DateTimeOffset.UtcNow), new ShipmentBooked("SHP-2"));
        alter?.Invoke(action);
        await SaveChangesAsync(session);
        return streamId;
    }

    /// <summary>
    /// Marten's <c>flexible_event_metadata.check_metadata_correlation_id_enabled</c> and
    /// <c>check_metadata_causation_id_enabled</c>; Fisher's
    /// <c>enable_all_event_metadata.stores_the_rest_of_the_session_metadata_too</c>.
    /// </summary>
    [Fact]
    public async Task the_session_correlation_and_causation_ids_are_stamped_on_every_event_when_enabled()
    {
        await theFixture.ConfigureAsync(_allMetadataConfiguration);

        await using var session = OpenSession();
        SetCorrelationId(session, "test-correlation-id");
        theFixture.SetCausationId(session, "test-causation-id");
        var streamId = await startThreeEventStreamAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        events.Count.ShouldBe(3);
        foreach (var @event in events)
        {
            @event.CorrelationId.ShouldBe("test-correlation-id");
            @event.CausationId.ShouldBe("test-causation-id");
        }
    }

    /// <summary>
    /// Marten's <c>flexible_event_metadata.check_metadata_correlation_id_disabled</c> and
    /// <c>check_metadata_causation_id_disabled</c>: a store that does not track them drops them.
    /// </summary>
    [Fact]
    public async Task the_session_correlation_and_causation_ids_are_dropped_when_disabled()
    {
        await theFixture.ConfigureAsync(_noMetadataConfiguration);

        await using var session = OpenSession();
        SetCorrelationId(session, "test-correlation-id");
        theFixture.SetCausationId(session, "test-causation-id");
        var streamId = await startThreeEventStreamAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        events.Count.ShouldBe(3);
        foreach (var @event in events)
        {
            @event.CorrelationId.ShouldBeNullOrEmpty();
            @event.CausationId.ShouldBeNullOrEmpty();
        }
    }

    /// <summary>
    /// Marten's <c>flexible_event_metadata.enable_all_also_enables_the_user_name</c>; Fisher's
    /// <c>enable_all_event_metadata.enable_all_also_enables_the_user_name</c>.
    /// </summary>
    [Fact]
    public async Task the_session_user_name_is_stamped_on_every_event_when_enabled()
    {
        await theFixture.ConfigureAsync(_allMetadataConfiguration);

        await using var session = OpenSession();
        SetUserName(session, "Last Person");
        var streamId = await startThreeEventStreamAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        events.ShouldNotBeEmpty();
        foreach (var @event in events)
        {
            @event.UserName.ShouldBe("Last Person");
        }
    }

    /// <summary>The disabled half of the user name pair, by analogy with the correlation facts.</summary>
    [Fact]
    public async Task the_session_user_name_is_dropped_when_disabled()
    {
        await theFixture.ConfigureAsync(_noMetadataConfiguration);

        await using var session = OpenSession();
        SetUserName(session, "Last Person");
        var streamId = await startThreeEventStreamAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        foreach (var @event in events)
        {
            @event.UserName.ShouldBeNullOrEmpty();
        }
    }

    /// <summary>
    /// Marten's <c>flexible_event_metadata.check_user_defined_metadata_enabled</c> and
    /// <c>check_flexible_metadata_with_all_enabled</c>.
    /// </summary>
    [Fact]
    public async Task a_session_header_is_stamped_on_every_event_when_enabled()
    {
        Assert.SkipUnless(theFixture.SupportsSessionHeaders,
            "This event store does not expose session-level headers through the compliance fixture.");
        await theFixture.ConfigureAsync(_allMetadataConfiguration);

        await using var session = OpenSession();
        SetCorrelationId(session, "test-correlation-id");
        theFixture.SetCausationId(session, "test-causation-id");
        theFixture.SetSessionHeader(session, "my-custom-metadata", "my-custom-metadata-value");
        var streamId = await startThreeEventStreamAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        events.Count.ShouldBe(3);
        foreach (var @event in events)
        {
            @event.CorrelationId.ShouldBe("test-correlation-id");
            @event.CausationId.ShouldBe("test-causation-id");
            @event.GetHeader("my-custom-metadata").ShouldNotBeNull();
            @event.GetHeader("my-custom-metadata")!.ToString().ShouldBe("my-custom-metadata-value");

            // Marten's check_user_defined_metadata_not_exists (marten#2100): a header nobody set reads null
            @event.GetHeader("my-custom-metadata-2").ShouldBeNull();
        }
    }

    /// <summary>Marten's <c>flexible_event_metadata.check_user_defined_metadata_disabled</c>.</summary>
    [Fact]
    public async Task a_session_header_is_dropped_when_headers_are_disabled()
    {
        Assert.SkipUnless(theFixture.SupportsSessionHeaders,
            "This event store does not expose session-level headers through the compliance fixture.");
        await theFixture.ConfigureAsync(_noMetadataConfiguration);

        await using var session = OpenSession();
        theFixture.SetSessionHeader(session, "my-custom-metadata", "my-custom-metadata-value");
        var streamId = await startThreeEventStreamAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        foreach (var @event in events)
        {
            @event.GetHeader("my-custom-metadata").ShouldBeNull();
        }
    }

    /// <summary>
    /// Marten's <c>flexible_event_metadata.check_writing_empty_headers_system_text_json</c>: with every column on,
    /// an event that carries no header at all still saves and reads back.
    /// </summary>
    [Fact]
    public async Task an_event_with_no_headers_saves_with_every_metadata_column_enabled()
    {
        await theFixture.ConfigureAsync(_allMetadataConfiguration);

        await using var session = OpenSession();
        var streamId = Guid.NewGuid();
        EventsFor(session).StartStream(streamId, new ShipmentBooked("SHP-1"));
        await SaveChangesAsync(session);

        var stored = (await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation)).Single();
        stored.GetHeader("anything").ShouldBeNull();
    }

    #endregion

    #region Metadata set on one event (jasperfx#1472, Marten's overriding_metadata)

    /// <summary>
    /// Marten's <c>overriding_metadata.capture_user_name_information</c>: a user name set on one event beats the
    /// session's, and the rest take the session's.
    /// </summary>
    [Fact]
    public async Task a_user_name_set_on_one_event_beats_the_sessions()
    {
        await theFixture.ConfigureAsync(_allMetadataConfiguration);

        await using var session = OpenSession();
        SetUserName(session, "Larry Bird");
        var streamId = await startThreeEventStreamAsync(session, action => action.Events[0].UserName = "Kevin McHale");

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        events[0].UserName.ShouldBe("Kevin McHale");
        events[1].UserName.ShouldBe("Larry Bird");
        events[2].UserName.ShouldBe("Larry Bird");
    }

    /// <summary>
    /// Marten's <c>overriding_metadata.override_correlation_and_causation</c>: ids set on one event beat the
    /// session's, and the rest take the session's.
    /// </summary>
    [Fact]
    public async Task correlation_and_causation_set_on_one_event_beat_the_sessions()
    {
        await theFixture.ConfigureAsync(_allMetadataConfiguration);

        var sessionCorrelation = Guid.NewGuid().ToString();
        var sessionCausation = Guid.NewGuid().ToString();
        var eventCorrelation = Guid.NewGuid().ToString();
        var eventCausation = Guid.NewGuid().ToString();

        await using var session = OpenSession();
        SetCorrelationId(session, sessionCorrelation);
        theFixture.SetCausationId(session, sessionCausation);
        var streamId = await startThreeEventStreamAsync(session, action =>
        {
            action.Events[0].CorrelationId = eventCorrelation;
            action.Events[0].CausationId = eventCausation;
        });

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        events[0].CorrelationId.ShouldBe(eventCorrelation);
        events[0].CausationId.ShouldBe(eventCausation);
        events[1].CorrelationId.ShouldBe(sessionCorrelation);
        events[1].CausationId.ShouldBe(sessionCausation);
    }

    /// <summary>Marten's <c>overriding_metadata.override_event_id_on_start</c>.</summary>
    [Fact]
    public async Task an_event_id_set_before_the_save_is_kept()
    {
        var eventId = Guid.NewGuid();

        await using var session = OpenSession();
        var streamId = await startThreeEventStreamAsync(session, action => action.Events[1].Id = eventId);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        events[1].Id.ShouldBe(eventId);
    }

    /// <summary>
    /// Marten's <c>overriding_metadata.set_header_on_individual_events</c>: each event keeps its own value of one
    /// header.
    /// </summary>
    [Fact]
    public async Task each_event_keeps_its_own_value_of_a_header()
    {
        await using var session = OpenSession();
        var streamId = await startThreeEventStreamAsync(session, action =>
        {
            action.Events[0].SetHeader("color", "red");
            action.Events[1].SetHeader("color", "blue");
            action.Events[2].SetHeader("color", "green");
        });

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        events[0].GetHeader("color")!.ToString().ShouldBe("red");
        events[1].GetHeader("color")!.ToString().ShouldBe("blue");
        events[2].GetHeader("color")!.ToString().ShouldBe("green");
    }

    /// <summary>
    /// Marten's <c>overriding_metadata.override_header_on_event_with_as_type_then_get_header_but_declared_as_object</c>:
    /// an event built from a body typed <c>object</c> is still the typed wrapper, and its header is kept on an
    /// append to an existing stream.
    /// </summary>
    [Fact]
    public async Task a_header_on_an_event_built_from_an_object_typed_body_is_kept_on_append()
    {
        await using var session = OpenSession();
        var streamId = await startThreeEventStreamAsync(session);

        object data = new ShipmentBooked("SHP-3");
        var withHeader = EventsFor(session).BuildEvent(data).WithHeader("color", "orange");
        withHeader.ShouldBeAssignableTo<IEvent<ShipmentBooked>>();
        EventsFor(session).Append(streamId, withHeader);
        await SaveChangesAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        events.Count.ShouldBe(4);
        events.Last().GetHeader("color")!.ToString().ShouldBe("orange");
    }

    /// <summary>
    /// Marten's <c>overriding_metadata.override_timestamp_on_start</c> and
    /// <c>override_timestamp_on_start_with_wrapper</c>.
    /// </summary>
    [Fact]
    public async Task a_timestamp_set_on_an_event_that_starts_a_stream_is_kept()
    {
        Assert.SkipUnless(theFixture.SupportsEventTimestampOverrides,
            "This event store stamps its own timestamps on appended events.");

        var timestamp = (DateTimeOffset)DateTime.Today.AddHours(-1).ToUniversalTime();

        await using var session = OpenSession();
        var first = await startThreeEventStreamAsync(session, action => action.Events[0].Timestamp = timestamp);

        var second = Guid.NewGuid();
        EventsFor(session).StartStream(second, new ShipmentBooked("SHP-1").AsEvent().AtTimestamp(timestamp),
            new ShipmentBooked("SHP-2"));
        await SaveChangesAsync(session);

        (await EventsFor(session).FetchStreamAsync(first, token: Cancellation))[0].Timestamp.ShouldBe(timestamp);
        (await EventsFor(session).FetchStreamAsync(second, token: Cancellation))[0].Timestamp.ShouldBe(timestamp);
    }

    /// <summary>
    /// Marten's <c>overriding_metadata.override_timestamp_on_append</c> and
    /// <c>override_timestamp_on_append_with_wrapper</c>.
    /// </summary>
    [Fact]
    public async Task a_timestamp_set_on_an_appended_event_is_kept()
    {
        Assert.SkipUnless(theFixture.SupportsEventTimestampOverrides,
            "This event store stamps its own timestamps on appended events.");

        var timestamp = (DateTimeOffset)DateTime.Today.AddHours(-1).ToUniversalTime();

        await using var session = OpenSession();
        var streamId = await startThreeEventStreamAsync(session);

        var action = EventsFor(session).Append(streamId, new ShipmentBooked("SHP-3"), new ShipmentBooked("SHP-4"));
        action.Events[0].Timestamp = timestamp;
        await SaveChangesAsync(session);

        var wrapped = Event.For(new ShipmentBooked("SHP-5"));
        wrapped.Timestamp = timestamp;
        EventsFor(session).Append(streamId, wrapped);
        await SaveChangesAsync(session);

        var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
        events[3].Timestamp.ShouldBe(timestamp);
        events[5].Timestamp.ShouldBe(timestamp);
    }

    #endregion
}
