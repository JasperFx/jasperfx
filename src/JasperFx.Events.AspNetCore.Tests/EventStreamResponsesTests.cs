using System.Text.Json;
using JasperFx.Events;
using JasperFx.Events.AspNetCore;
using Shouldly;

namespace JasperFx.Events.AspNetCore.Tests;

public record SomethingHappened(string Name);

public class ComplianceWidget;

public class EventStreamResponsesTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void a_stream_state_projects_its_aggregate_type_to_its_simple_name()
    {
        var created = new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);
        var state = new StreamState(Guid.NewGuid(), 3, typeof(ComplianceWidget), created.AddMinutes(5), created)
        {
            IsArchived = true
        };

        var response = StreamStateResponse.From(state);

        response.Id.ShouldBe(state.Id);
        response.Key.ShouldBeNull();
        response.Version.ShouldBe(3);
        response.AggregateTypeName.ShouldBe(nameof(ComplianceWidget));
        response.LastTimestamp.ShouldBe(created.AddMinutes(5));
        response.Created.ShouldBe(created);
        response.IsArchived.ShouldBeTrue();
    }

    [Fact]
    public void a_string_keyed_stream_state_carries_its_key()
    {
        var state = new StreamState("ledger-1", 2, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var response = StreamStateResponse.From(state);

        response.Id.ShouldBe(Guid.Empty);
        response.Key.ShouldBe("ledger-1");
        response.AggregateTypeName.ShouldBeNull();
    }

    // The wire shape the stores' own records write: the same property names, no Type anywhere
    [Fact]
    public void a_stream_state_serializes_to_the_stores_wire_shape()
    {
        var state = new StreamState(Guid.NewGuid(), 3, typeof(ComplianceWidget), DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(StreamStateResponse.From(state), Web));

        json.RootElement.EnumerateObject().Select(x => x.Name).ShouldBe(
        [
            "id", "key", "version", "aggregateTypeName", "lastTimestamp", "created", "isArchived"
        ]);
        json.RootElement.GetProperty("aggregateTypeName").GetString().ShouldBe(nameof(ComplianceWidget));
    }

    [Fact]
    public void an_event_projects_its_metadata_and_body()
    {
        var e = new Event<SomethingHappened>(new SomethingHappened("one"))
        {
            Id = Guid.NewGuid(),
            Version = 2,
            Sequence = 17,
            StreamId = Guid.NewGuid(),
            EventTypeName = "something_happened",
            Timestamp = DateTimeOffset.UtcNow,
            TenantId = "red",
            CausationId = "cause",
            CorrelationId = "correlation"
        };
        e.SetHeader("source", "test");

        var response = EventResponse.From(e);

        response.Id.ShouldBe(e.Id);
        response.Version.ShouldBe(2);
        response.Sequence.ShouldBe(17);
        response.StreamId.ShouldBe(e.StreamId);
        response.StreamKey.ShouldBeNull();
        response.EventTypeName.ShouldBe("something_happened");
        response.Timestamp.ShouldBe(e.Timestamp);
        response.TenantId.ShouldBe("red");
        response.IsArchived.ShouldBeFalse();
        response.CausationId.ShouldBe("cause");
        response.CorrelationId.ShouldBe("correlation");
        response.Headers.ShouldNotBeNull()["source"].ShouldBe("test");
        response.Data.ShouldBe(new SomethingHappened("one"));
    }

    [Fact]
    public void a_list_of_events_projects_in_order()
    {
        IReadOnlyList<IEvent> events =
        [
            new Event<SomethingHappened>(new SomethingHappened("one")) { Version = 1 },
            new Event<SomethingHappened>(new SomethingHappened("two")) { Version = 2 }
        ];

        EventResponse.From(events).Select(x => x.Version).ShouldBe([1L, 2L]);
    }

    [Fact]
    public void an_event_serializes_without_its_dotnet_type()
    {
        var e = new Event<SomethingHappened>(new SomethingHappened("one")) { EventTypeName = "something_happened" };

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(EventResponse.From(e), Web));

        json.RootElement.EnumerateObject().Select(x => x.Name).ShouldBe(
        [
            "id", "version", "sequence", "streamId", "streamKey", "eventTypeName", "timestamp", "tenantId",
            "isArchived", "causationId", "correlationId", "headers", "data"
        ]);
        json.RootElement.GetProperty("data").GetProperty("name").GetString().ShouldBe("one");
    }

    [Fact]
    public void null_arguments_are_refused()
    {
        Should.Throw<ArgumentNullException>(() => StreamStateResponse.From(null!));
        Should.Throw<ArgumentNullException>(() => EventResponse.From((IEvent)null!));
        Should.Throw<ArgumentNullException>(() => EventResponse.From((IReadOnlyList<IEvent>)null!));
    }
}
