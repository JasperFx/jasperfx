using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using Shouldly;

namespace EventTests.Projections;

// jasperfx#1536: with an explicit Evolve / EvolveAsync, a DeleteEvent<T>() event used to delete the document
// even when later events in the same batch created it again, because buildActionAsync checked the whole batch
// for a delete type before folding anything. The conventional (source-generated) DetermineAction nulls the
// snapshot at the delete event and keeps folding, so the explicit form's result depended on where a batch
// happened to end. Every projection form below must now give the same answer, in one batch or in two.
public class ExplicitEvolveDeleteEventTests
{
    public static TheoryData<string> Forms => new() { "Evolve", "EvolveAsync", "Conventional" };

    private static JasperFxSingleStreamProjectionBase<MyAggregate, Guid, FakeOperations, FakeSession> projectionFor(
        string form)
    {
        JasperFxSingleStreamProjectionBase<MyAggregate, Guid, FakeOperations, FakeSession> projection = form switch
        {
            "Evolve" => new ExplicitEvolveWithDeleteEvent(),
            "EvolveAsync" => new ExplicitEvolveAsyncWithDeleteEvent(),
            "Conventional" => new ConventionalWithDeleteEvent(),
            _ => throw new ArgumentOutOfRangeException(nameof(form))
        };

        projection.AssembleAndAssertValidity();
        return projection;
    }

    private static Task<(MyAggregate?, ActionType)> determineAsync(
        JasperFxSingleStreamProjectionBase<MyAggregate, Guid, FakeOperations, FakeSession> projection,
        MyAggregate? snapshot, params object[] data)
    {
        var events = data.Select((x, i) =>
        {
            var e = (IEvent)Activator.CreateInstance(typeof(Event<>).MakeGenericType(x.GetType()), x)!;
            e.Sequence = i + 1;
            return e;
        }).ToArray();

        return projection.DetermineActionAsync(new FakeSession(), snapshot, Guid.NewGuid(),
            new NulloIdentitySetter<MyAggregate, Guid>(), events, CancellationToken.None).AsTask();
    }

    private static MyAggregate existing() => new() { ACount = 5, BCount = 5 };

    // jasperfx#1536: the event types are the async loader's allow list in every store. An explicit Evolve handles
    // every event, which the empty list says; the DeleteEvent<T>() registration used to narrow it to CEvent alone,
    // so an async shard loaded only the delete events and never built a document.
    [Theory]
    [InlineData("Evolve")]
    [InlineData("EvolveAsync")]
    public void a_delete_event_does_not_narrow_an_explicit_evolve_to_the_delete_events(string form)
    {
        projectionFor(form).AllEventTypes.ShouldBeEmpty();
    }

    [Fact]
    public void a_delete_event_still_extends_an_allow_list_declared_with_include_type()
    {
        var projection = new ExplicitEvolveWithDeleteEvent();
        projection.IncludeType<AEvent>();
        projection.AssembleAndAssertValidity();

        projection.AllEventTypes.ShouldContain(typeof(AEvent));
        projection.AllEventTypes.ShouldContain(typeof(CEvent));
        projection.AllEventTypes.ShouldNotContain(typeof(BEvent));
    }

    [Fact]
    public void conventional_methods_still_list_their_events_and_the_delete_event()
    {
        var types = projectionFor("Conventional").AllEventTypes;

        types.ShouldContain(typeof(AEvent));
        types.ShouldContain(typeof(BEvent));
        types.ShouldContain(typeof(CEvent));
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task a_later_event_in_the_same_batch_creates_the_document_again(string form)
    {
        var (snapshot, action) = await determineAsync(projectionFor(form), existing(), new CEvent(), new AEvent());

        action.ShouldBe(ActionType.Store);
        snapshot.ShouldNotBeNull();

        // Folded from nothing after the delete, not onto the document that was there before
        snapshot.ACount.ShouldBe(1);
        snapshot.BCount.ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task one_batch_and_two_batches_end_with_the_same_document(string form)
    {
        var projection = projectionFor(form);

        var (oneBatch, oneBatchAction) = await determineAsync(projection, existing(), new CEvent(), new AEvent(), new BEvent());

        var (afterFirst, firstAction) = await determineAsync(projection, existing(), new CEvent());
        firstAction.ShouldBe(ActionType.Delete);

        // What a store persists between the two batches: nothing, once the document was deleted
        var (twoBatches, secondAction) = await determineAsync(projection, null, new AEvent(), new BEvent());

        oneBatchAction.ShouldBe(ActionType.Store);
        secondAction.ShouldBe(ActionType.Store);
        oneBatch.ShouldNotBeNull();
        twoBatches.ShouldNotBeNull();
        oneBatch.ACount.ShouldBe(twoBatches.ACount);
        oneBatch.BCount.ShouldBe(twoBatches.BCount);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task a_delete_as_the_last_event_still_deletes(string form)
    {
        var (_, action) = await determineAsync(projectionFor(form), existing(), new AEvent(), new CEvent(), new AEvent(), new CEvent());

        action.ShouldBe(ActionType.Delete);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task a_delete_with_no_document_and_nothing_after_it_is_nothing(string form)
    {
        var (snapshot, action) = await determineAsync(projectionFor(form), null, new AEvent(), new CEvent());

        snapshot.ShouldBeNull();
        action.ShouldBe(ActionType.Nothing);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task a_delete_followed_by_an_archived_marker_still_deletes(string form)
    {
        // The idiomatic "delete, then archive the stream, in one save". Archived has no arm in a conventional
        // projection, so it cannot bring the document back there; an explicit Evolve that creates a document
        // from any event must not bring it back either.
        var (_, action) = await determineAsync(projectionFor(form), existing(), new CEvent(), new Archived("done"));

        action.ShouldBe(ActionType.Delete);
    }

    [Fact]
    public async Task an_explicit_evolve_never_sees_the_delete_event_or_anything_before_it()
    {
        // As before #1536: a registered delete event is never handed to Evolve, and nothing ahead of it can
        // change the outcome, so it is not folded either: the BEvent ahead of the delete would throw.
        var projection = new RecordingEvolveWithDeleteEvent();
        projection.AssembleAndAssertValidity();

        var (snapshot, action) = await determineAsync(projection, existing(), new BEvent(), new CEvent(), new AEvent());

        action.ShouldBe(ActionType.Store);
        snapshot!.ACount.ShouldBe(1);
        projection.Seen.ShouldBe([typeof(AEvent)]);
    }

    [Fact]
    public async Task a_batch_with_no_delete_event_folds_as_it_always_did()
    {
        var (snapshot, action) = await determineAsync(projectionFor("Evolve"), existing(), new AEvent(), new BEvent());

        action.ShouldBe(ActionType.Store);
        snapshot!.ACount.ShouldBe(6);
        snapshot.BCount.ShouldBe(6);
    }

    // Creates a document from any event it is handed, including an Archived marker, the way a
    // `snapshot ??= new ...` Evolve does.
    public class ExplicitEvolveWithDeleteEvent: SingleStreamProjection<MyAggregate, Guid>
    {
        public ExplicitEvolveWithDeleteEvent()
        {
            DeleteEvent<CEvent>();
        }

        public override MyAggregate? Evolve(MyAggregate? snapshot, Guid id, IEvent e)
        {
            snapshot ??= new MyAggregate();
            switch (e.Data)
            {
                case AEvent:
                    snapshot.ACount++;
                    break;
                case BEvent:
                    snapshot.BCount++;
                    break;
                case CEvent:
                    throw new InvalidOperationException("A registered delete event is never handed to Evolve");
            }

            return snapshot;
        }
    }

    public class ExplicitEvolveAsyncWithDeleteEvent: SingleStreamProjection<MyAggregate, Guid>
    {
        public ExplicitEvolveAsyncWithDeleteEvent()
        {
            DeleteEvent<CEvent>();
        }

        public override async ValueTask<MyAggregate?> EvolveAsync(MyAggregate? snapshot, Guid id, FakeSession session,
            IEvent e, CancellationToken cancellation)
        {
            await Task.Yield();

            snapshot ??= new MyAggregate();
            switch (e.Data)
            {
                case AEvent:
                    snapshot.ACount++;
                    break;
                case BEvent:
                    snapshot.BCount++;
                    break;
                case CEvent:
                    throw new InvalidOperationException("A registered delete event is never handed to EvolveAsync");
            }

            return snapshot;
        }
    }

    public class RecordingEvolveWithDeleteEvent: SingleStreamProjection<MyAggregate, Guid>
    {
        public List<Type> Seen { get; } = new();

        public RecordingEvolveWithDeleteEvent()
        {
            DeleteEvent<CEvent>();
        }

        public override MyAggregate? Evolve(MyAggregate? snapshot, Guid id, IEvent e)
        {
            Seen.Add(e.EventType);
            snapshot ??= new MyAggregate();
            if (e.Data is AEvent) snapshot.ACount++;
            if (e.Data is BEvent) throw new InvalidOperationException("ahead of the delete, so never folded");
            return snapshot;
        }
    }
}

// The reference: conventional methods, dispatched through the source-generated DetermineAction.
public partial class ConventionalWithDeleteEvent: SingleStreamProjection<MyAggregate, Guid>
{
    public ConventionalWithDeleteEvent()
    {
        DeleteEvent<CEvent>();
    }

    public void Apply(AEvent e, MyAggregate aggregate) => aggregate.ACount++;

    public void Apply(BEvent e, MyAggregate aggregate) => aggregate.BCount++;
}
