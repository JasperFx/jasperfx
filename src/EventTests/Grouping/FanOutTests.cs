using JasperFx;
using EventTests.TestingSupport;
using JasperFx.Events;
using JasperFx.Events.Grouping;
using Shouldly;

namespace EventTests.Grouping;

/// <summary>
/// jasperfx#1521: every child a fan-out produces stays in the slice, and the two event slicers agree on fan-out that
/// runs before grouping.
/// </summary>
public class FanOutTests
{
    private static Travel travelWith(int movements, int stops)
    {
        var travel = new Travel { Day = 1 };
        for (var i = 0; i < movements; i++)
        {
            travel.Movements.Add(new Movement { Direction = Direction.East, Distance = i + 1 });
        }

        for (var i = 0; i < stops; i++)
        {
            travel.Stops.Add(new Stop { State = "TX", Duration = i + 10 });
        }

        return travel;
    }

    private static IEvent eventFor<T>(T data, long sequence = 1) where T : notnull
    {
        return new Event<T>(data) { Id = Guid.NewGuid(), Sequence = sequence };
    }

    private static string typesIn(IEnumerable<IEvent> events)
    {
        return string.Join(",", events.Select(x => x.Data.GetType().Name));
    }

    [Fact]
    public void separate_fan_out_calls_on_one_slice_keep_every_child()
    {
        var slice = new EventSlice<SimpleAggregate, Guid>(Guid.NewGuid(), StorageConstants.DefaultTenantId,
            [eventFor(travelWith(3, 2))]);

        slice.FanOut<Travel, Movement>(x => x.Movements);
        typesIn(slice.Events()).ShouldBe("Travel,Movement,Movement,Movement");

        slice.FanOut<Travel, Stop>(x => x.Stops);
        typesIn(slice.Events()).ShouldBe("Travel,Stop,Stop,Movement,Movement,Movement");
    }

    [Fact]
    public void separate_fan_out_rules_on_one_slice_keep_every_child()
    {
        var slice = new EventSlice<SimpleAggregate, Guid>(Guid.NewGuid(), StorageConstants.DefaultTenantId,
            [eventFor(travelWith(3, 2))]);

        slice.ApplyFanOutRules([new FanOutEventDataOperator<Travel, Movement>(x => x.Movements)]);
        slice.ApplyFanOutRules([new FanOutEventDataOperator<Travel, Stop>(x => x.Stops)]);

        typesIn(slice.Events()).ShouldBe("Travel,Stop,Stop,Movement,Movement,Movement");
    }

    [Fact]
    public void fan_out_on_each_called_twice_keeps_every_child()
    {
        var group = new SliceGroup<SimpleAggregate, int>();
        group.AddEvent(7, eventFor(travelWith(3, 2)));

        group.FanOutOnEach<Travel, Movement>(x => x.Movements);
        group.FanOutOnEach<Travel, Stop>(x => x.Stops);

        typesIn(group.Slices[7].Events()).ShouldBe("Travel,Stop,Stop,Movement,Movement,Movement");
    }

    [Fact]
    public void one_event_routed_twice_to_the_same_identity_still_appears_once()
    {
        var travel = eventFor(travelWith(0, 0));
        var group = new SliceGroup<SimpleAggregate, int>();
        group.AddEvents<Travel>(_ => new[] { 7, 7 }, [travel]);
        group.Slices[7].Events().Count.ShouldBe(2);

        group.ApplyFanOutRules([]);

        group.Slices[7].Events().ShouldBe([travel]);
    }

    [Fact]
    public void children_keep_sequence_order_against_other_events_after_a_second_fan_out()
    {
        var first = eventFor(travelWith(2, 1), 1);
        var second = eventFor(travelWith(1, 0), 2);
        var slice = new EventSlice<SimpleAggregate, Guid>(Guid.NewGuid(), StorageConstants.DefaultTenantId,
            [second, first]);

        slice.FanOut<Travel, Movement>(x => x.Movements);
        slice.FanOut<Travel, Stop>(x => x.Stops);

        slice.Events().Select(x => x.Sequence).ShouldBe([1L, 1, 1, 1, 2, 2]);
        typesIn(slice.Events()).ShouldBe("Travel,Stop,Movement,Movement,Travel,Movement");
    }

    [Fact]
    public async Task before_grouping_fan_out_in_the_three_argument_slicer_keeps_every_child()
    {
        var slicer = new EventSlicer<SimpleAggregate, int, object>()
            .FanOut<Travel, Movement>(x => x.Movements, FanoutMode.BeforeGrouping)
            .Identity<Movement>(_ => 7);

        var group = new SliceGroup<SimpleAggregate, int>();
        await slicer.SliceAsync(new object(), [eventFor(travelWith(3, 0))], group);

        typesIn(group.Slices[7].Events()).ShouldBe("Movement,Movement,Movement");
    }

    [Fact]
    public async Task before_grouping_fan_out_in_the_two_argument_slicer_keeps_every_child()
    {
        var slicer = new EventSlicer<SimpleAggregate, int>()
            .FanOut<Travel, Movement>(x => x.Movements, FanoutMode.BeforeGrouping)
            .Identity<Movement>(_ => 7);

        var group = new SliceGroup<SimpleAggregate, int>();
        await slicer.SliceAsync([eventFor(travelWith(3, 0))], group);

        typesIn(group.Slices[7].Events()).ShouldBe("Movement,Movement,Movement");
    }

    [Fact]
    public async Task before_grouping_fan_out_in_the_two_argument_slicer_leaves_the_callers_events_alone()
    {
        var slicer = new EventSlicer<SimpleAggregate, int>()
            .FanOut<Travel, Movement>(x => x.Movements, FanoutMode.BeforeGrouping)
            .Identity<Movement>(_ => 7);

        var events = new List<IEvent> { eventFor(travelWith(3, 0)) };
        await slicer.SliceAsync(events, new SliceGroup<SimpleAggregate, int>());

        typesIn(events).ShouldBe("Travel");
    }
}
