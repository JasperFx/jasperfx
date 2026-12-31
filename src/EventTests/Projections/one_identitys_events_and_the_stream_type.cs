using EventTests.Daemon.Parking;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections;

/// <summary>
/// FilterIncomingEventsOnStreamType() keeps the events of other streams away from a projection. Rebuilding one identity,
/// and replaying a parked one, read the events of the identity again, so they have to leave out the same ones.
/// </summary>
public class one_identitys_events_and_the_stream_type
{
    private readonly IEventStore<FakeOperations, FakeSession> theStore =
        Substitute.For<IEventStore<FakeOperations, FakeSession>>();

    private readonly List<IdentityEventLoadRequest> theRequests = new();

    public one_identitys_events_and_the_stream_type()
    {
        theStore.LoadEventsForIdentityAsync(Arg.Any<IEventDatabase>(),
                Arg.Do<IdentityEventLoadRequest>(x => theRequests.Add(x)), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<IEvent>>([]));
    }

    private Task readAsync(TaggedOrders projection, bool scan)
        => projection.ReadIdentityChunkAsync(theStore, Substitute.For<IEventDatabase>(), new FakeSession(), "t1",
            Guid.NewGuid(), 0, 100, 10, false, scan, CancellationToken.None);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task the_filter_goes_along(bool scan)
    {
        var projection = new TaggedOrders();
        projection.FilterIncomingEventsOnStreamType(typeof(OrderSummary));

        await readAsync(projection, scan);

        theRequests.ShouldNotBeEmpty();
        theRequests.ShouldAllBe(x => x.StreamType == typeof(OrderSummary));
    }

    [Fact]
    public async Task without_one_every_stream_counts()
    {
        await readAsync(new TaggedOrders(), false);

        theRequests.ShouldNotBeEmpty();
        theRequests.ShouldAllBe(x => x.StreamType == null);
    }
}
