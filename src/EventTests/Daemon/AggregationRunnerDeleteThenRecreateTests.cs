using EventTests.Projections;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

// jasperfx#1536, the async half. ApplyChangesAsync used to delete any slice holding a DeleteEvent<T>() event
// before asking the projection, so an async projection deleted the document when a later event in the same page
// created it again, for the explicit and the conventional form alike, and the result depended on where a page
// ended. Now the projection decides when an event that could bring the document back follows the last delete,
// and the delete short-circuit (with its archive, cache and ProjectionDeleted handling) is unchanged otherwise.
// CEvent is the delete event type throughout.
public class AggregationRunnerDeleteThenRecreateTests
{
    private readonly IAggregationProjection<User, Guid, FakeOperations, FakeSession> theProjection =
        Substitute.For<IAggregationProjection<User, Guid, FakeOperations, FakeSession>>();

    private readonly IProjectionStorage<User, Guid> theStorage = Substitute.For<IProjectionStorage<User, Guid>>();
    private readonly IAggregateCache<Guid, User> theCache = Substitute.For<IAggregateCache<Guid, User>>();
    private readonly IProjectionBatch theBatch = Substitute.For<IProjectionBatch>();

    private readonly AggregationRunner<User, Guid, FakeOperations, FakeSession> theRunner;

    private readonly User theExisting = new("Beast", "Hank McCoy");
    private readonly User theRecreated = new("Hank", "McCoy");

    public AggregationRunnerDeleteThenRecreateTests()
    {
        theProjection.MatchesAnyDeleteType(Arg.Any<IReadOnlyList<IEvent>>())
            .Returns(call => call.Arg<IReadOnlyList<IEvent>>().Any(x => x.Data is CEvent));
        theProjection.Scope.Returns(AggregationScope.MultiStream);
        theProjection
            .TryApplyMetadata(Arg.Any<IReadOnlyList<IEvent>>(), Arg.Any<User?>(), Arg.Any<Guid>(),
                Arg.Any<IProjectionStorage<User, Guid>>())
            .Returns(call => ((IEvent?)null, call.ArgAt<User?>(1)));

        theStorage.TenantId.Returns("foo");

        theRunner = new AggregationRunner<User, Guid, FakeOperations, FakeSession>(
            Substitute.For<IEventStore<FakeOperations, FakeSession>>(),
            Substitute.For<IEventDatabase>(),
            theProjection,
            SliceBehavior.None,
            Substitute.For<IEventSlicer>(),
            NullLogger.Instance);
    }

    private void theProjectionDecides(User? snapshot, ActionType action)
    {
        theProjection
            .DetermineActionAsync(Arg.Any<FakeSession>(), Arg.Any<User?>(), Arg.Any<Guid>(),
                Arg.Any<IProjectionStorage<User, Guid>>(), Arg.Any<IReadOnlyList<IEvent>>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<(User?, ActionType)>((snapshot, action)));
    }

    private async Task<EventSlice<User, Guid>> applyAsync(params object[] data)
    {
        var events = data.Select((x, i) =>
        {
            var e = (IEvent)Activator.CreateInstance(typeof(Event<>).MakeGenericType(x.GetType()), x)!;
            e.Sequence = i + 1;
            return e;
        }).ToArray();

        var slice = new EventSlice<User, Guid>(Guid.NewGuid(), "foo", events) { Snapshot = theExisting };

        await theRunner.ApplyChangesAsync(ShardExecutionMode.Continuous, theBatch, new FakeOperations(), slice,
            theStorage, theCache, CancellationToken.None);

        return slice;
    }

    [Fact]
    public async Task a_later_event_in_the_same_page_creates_the_document_again()
    {
        theProjectionDecides(theRecreated, ActionType.Store);

        var slice = await applyAsync(new CEvent(), new AEvent());

        slice.ResultingAction.ShouldBe(ActionType.Store);
        slice.Snapshot.ShouldBe(theRecreated);
        theStorage.Received().StoreProjection(theRecreated, Arg.Any<IEvent?>(), AggregationScope.MultiStream);
        theStorage.DidNotReceive().Delete(Arg.Any<Guid>());
    }

    [Fact]
    public async Task the_projection_sees_every_event_of_the_slice_including_the_delete()
    {
        theProjectionDecides(theRecreated, ActionType.Store);

        await applyAsync(new AEvent(), new CEvent(), new BEvent());

        await theProjection.Received(1).DetermineActionAsync(Arg.Any<FakeSession>(), theExisting, Arg.Any<Guid>(),
            theStorage, Arg.Is<IReadOnlyList<IEvent>>(x => x.Count == 3), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task an_undelete_and_store_also_counts_as_creating_the_document_again()
    {
        theProjectionDecides(theRecreated, ActionType.UnDeleteAndStore);

        var slice = await applyAsync(new CEvent(), new AEvent());

        slice.ResultingAction.ShouldBe(ActionType.UnDeleteAndStore);
        theStorage.Received().UnDelete(theRecreated);
        theStorage.DidNotReceive().Delete(Arg.Any<Guid>());
    }

    [Fact]
    public async Task the_delete_stands_when_the_projection_does_not_create_the_document_again()
    {
        theProjectionDecides(null, ActionType.Delete);

        var slice = await applyAsync(new CEvent(), new AEvent());

        // Exactly the delete short-circuit: the delete is recorded for downstream stages, and the store deletes
        slice.ResultingAction.ShouldBe(ActionType.Delete);
        slice.Snapshot.ShouldBeNull();
        theStorage.Received().Delete(slice.Id);
        theStorage.DidNotReceive().StoreProjection(Arg.Any<User>(), Arg.Any<IEvent?>(), Arg.Any<AggregationScope>());
    }

    [Fact]
    public async Task a_delete_event_last_in_the_page_deletes_without_asking_the_projection()
    {
        theProjectionDecides(theRecreated, ActionType.Store);

        var slice = await applyAsync(new AEvent(), new CEvent(), new AEvent(), new CEvent());

        slice.ResultingAction.ShouldBe(ActionType.Delete);
        theStorage.Received().Delete(slice.Id);
        await theProjection.DidNotReceive().DetermineActionAsync(Arg.Any<FakeSession>(), Arg.Any<User?>(),
            Arg.Any<Guid>(), Arg.Any<IProjectionStorage<User, Guid>>(), Arg.Any<IReadOnlyList<IEvent>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task an_archived_marker_alone_after_the_delete_does_not_create_the_document_again()
    {
        theProjectionDecides(theRecreated, ActionType.Store);

        var slice = await applyAsync(new CEvent(), new Archived("done"));

        slice.ResultingAction.ShouldBe(ActionType.Delete);
        theStorage.Received().Delete(slice.Id);
        await theProjection.DidNotReceive().DetermineActionAsync(Arg.Any<FakeSession>(), Arg.Any<User?>(),
            Arg.Any<Guid>(), Arg.Any<IProjectionStorage<User, Guid>>(), Arg.Any<IReadOnlyList<IEvent>>(),
            Arg.Any<CancellationToken>());
    }
}
