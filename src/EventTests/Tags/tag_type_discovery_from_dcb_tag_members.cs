using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;

namespace EventTests.Tags;

public readonly record struct DiscoveredRoomNumber(int Value);

public readonly record struct DiscoveredGuestId(Guid Value);

public readonly record struct DiscoveredStayDay(DateOnly Value);

public readonly record struct DiscoveredPrice(decimal Value);

public record DiscoveredRoomBooked(
    [property: DcbTag] DiscoveredRoomNumber Room,
    [property: DcbTag] DiscoveredGuestId Guest,
    [property: DcbTag] DiscoveredStayDay Day);

// JFXEVT021 on purpose: discovery has to skip this one at runtime, too
#pragma warning disable JFXEVT021
public record DiscoveredRoomPriced([property: DcbTag] DiscoveredRoomNumber Room, [property: DcbTag] DiscoveredPrice Price);
#pragma warning restore JFXEVT021

public record DiscoveredRawTagged([property: DcbTag] Guid Raw);

public record DiscoveredCheckedOut([property: DcbTag] DiscoveredRoomNumber Room);

public class DiscoveredRoom;

/// <summary>
/// jasperfx#1451: with AutoDiscoverTagTypes on, the type of each [DcbTag] member of an event type the store knows at
/// startup is registered as a tag type, from the source generator's catalog rather than by reflection.
/// </summary>
public class tag_type_discovery_from_dcb_tag_members
{
    private readonly EventRegistry theRegistry = new() { AutoDiscoverTagTypes = true };

    private static IAggregateProjection projectionOf<TDoc>(Type identityType, params Type[] eventTypes)
    {
        var projection = Substitute.For<IAggregateProjection>();
        projection.IdentityType.Returns(identityType);
        projection.AggregateType.Returns(typeof(TDoc));
        projection.AllEventTypes.Returns(eventTypes);
        return projection;
    }

    [Fact]
    public void the_generator_records_each_wrapper_tag_type()
    {
        // Forces this assembly's generated module initializer, as discovery does
        DcbTagMembers.For(typeof(DiscoveredRoomBooked));

        DcbTagMembers.HasGeneratedTagType(typeof(DiscoveredRoomNumber)).ShouldBeTrue();
        DcbTagMembers.HasGeneratedTagType(typeof(DiscoveredGuestId)).ShouldBeTrue();
        DcbTagMembers.HasGeneratedTagType(typeof(DiscoveredStayDay)).ShouldBeTrue();

        // A raw value isn't a wrapper, and a wrapper around something a tag can't hold isn't catalogued
        DcbTagMembers.HasGeneratedTagType(typeof(Guid)).ShouldBeFalse();
        DcbTagMembers.HasGeneratedTagType(typeof(DiscoveredPrice)).ShouldBeFalse();
    }

    [Fact]
    public void the_tag_types_of_a_registered_event_type_are_discovered()
    {
        theRegistry.AddEventType(typeof(DiscoveredRoomBooked));

        var discovered = theRegistry.DiscoverTagTypesFrom([]);

        discovered.Select(x => x.TagType).ShouldBe(
            [typeof(DiscoveredRoomNumber), typeof(DiscoveredGuestId), typeof(DiscoveredStayDay)], ignoreOrder: true);

        var room = theRegistry.FindTagType(typeof(DiscoveredRoomNumber))!;
        room.SimpleType.ShouldBe(typeof(int));
        room.TableSuffix.ShouldBe("discovered_room_number");
        room.AggregateType.ShouldBeNull();
        room.ExtractValue(new DiscoveredRoomNumber(101)).ShouldBe(101);

        theRegistry.FindTagType(typeof(DiscoveredStayDay))!.SimpleType.ShouldBe(typeof(DateOnly));
    }

    [Fact]
    public void a_discovered_tag_type_is_applied_when_the_event_is_built()
    {
        theRegistry.AddEventType(typeof(DiscoveredRoomBooked));
        theRegistry.DiscoverTagTypesFrom([]);

        var day = new DateOnly(2026, 12, 21);
        var @event = theRegistry.BuildEvent(new DiscoveredRoomBooked(new(101), new(Guid.NewGuid()), new(day)));

        @event.Tags!.Select(x => x.TagType).ShouldContain(typeof(DiscoveredStayDay));
        @event.Tags!.Single(x => x.TagType == typeof(DiscoveredStayDay)).Value.ShouldBe(new DiscoveredStayDay(day));
    }

    [Fact]
    public void the_event_types_a_projection_handles_are_read_too()
    {
        theRegistry.DiscoverTagTypesFrom([projectionOf<DiscoveredRoom>(typeof(Guid), typeof(DiscoveredCheckedOut))]);

        theRegistry.FindTagType(typeof(DiscoveredRoomNumber)).ShouldNotBeNull();
    }

    [Fact]
    public void a_projection_identity_keeps_its_aggregate_association()
    {
        theRegistry.DiscoverTagTypesFrom([
            projectionOf<DiscoveredRoom>(typeof(DiscoveredRoomNumber), typeof(DiscoveredCheckedOut))
        ]);

        theRegistry.FindTagType(typeof(DiscoveredRoomNumber))!.AggregateType.ShouldBe(typeof(DiscoveredRoom));
    }

    [Fact]
    public void an_explicit_registration_wins()
    {
        var explicitly = theRegistry.RegisterTagType<DiscoveredRoomNumber, int>(x => x.Value, "room");
        theRegistry.AddEventType(typeof(DiscoveredCheckedOut));

        theRegistry.DiscoverTagTypesFrom([]).ShouldBeEmpty();

        theRegistry.FindTagType(typeof(DiscoveredRoomNumber)).ShouldBeSameAs(explicitly);
    }

    [Fact]
    public void a_raw_value_member_is_not_discovered()
    {
        theRegistry.AddEventType(typeof(DiscoveredRawTagged));

        theRegistry.DiscoverTagTypesFrom([]).ShouldBeEmpty();
        theRegistry.FindTagType(typeof(Guid)).ShouldBeNull();
    }

    [Fact]
    public void a_wrapper_around_an_unsupported_value_is_skipped_with_a_warning()
    {
        var logger = new WarningLogger();
        theRegistry.AddEventType(typeof(DiscoveredRoomPriced));

        var discovered = theRegistry.DiscoverTagTypesFrom([], logger);

        discovered.Select(x => x.TagType).ShouldBe([typeof(DiscoveredRoomNumber)]);
        theRegistry.FindTagType(typeof(DiscoveredPrice)).ShouldBeNull();
        logger.Warnings.ShouldContain(x => x.Contains(nameof(DiscoveredPrice)));
    }

    [Fact]
    public void nothing_is_discovered_when_it_is_off()
    {
        theRegistry.AutoDiscoverTagTypes = false;
        theRegistry.AddEventType(typeof(DiscoveredRoomBooked));

        theRegistry.DiscoverTagTypesFrom([]).ShouldBeEmpty();
        theRegistry.TagTypes.ShouldBeEmpty();
    }

    [Fact]
    public void a_store_that_keeps_its_own_event_mappings_names_them()
    {
        var registry = new OwnMappingsRegistry { AutoDiscoverTagTypes = true };

        registry.DiscoverTagTypesFrom([]);

        registry.FindTagType(typeof(DiscoveredRoomNumber)).ShouldNotBeNull();
    }

    private class OwnMappingsRegistry : EventRegistry
    {
        protected override IEnumerable<Type> KnownEventTypes() => [typeof(DiscoveredCheckedOut)];
    }

    private class WarningLogger : ILogger
    {
        public List<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}
