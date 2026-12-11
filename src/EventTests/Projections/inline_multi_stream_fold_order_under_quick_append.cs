using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections;

// jasperfx#1399 (reported as marten#6265): under a Quick append the store runs inline projections before it
// assigns sequences, so every event of the save has Sequence == 0. EventSlice's sort on Sequence then did
// nothing, and a multi-stream slice folded its events in grouping order (one identity rule, i.e. one event
// type, at a time) instead of the order they were appended in, which is what the daemon folds.
public class inline_multi_stream_fold_order_under_quick_append
{
    private static IEvent labeled<T>(T data) where T : notnull
        => new Event<T>(data) { StreamId = Guid.NewGuid(), TenantId = "foo", Id = Guid.NewGuid() };

    private static async Task<List<string>> foldInline(
        JasperFxMultiStreamProjectionBase<LabelView, string, FakeOperations, FakeSession> projection,
        params StreamAction[] streams)
    {
        var operations = new FakeOperations
        {
            ProjectionStorage = Substitute.For<IProjectionStorage<LabelView, string>>()
        };

        await projection.As<IInlineProjection<FakeOperations>>()
            .ApplyAsync(operations, streams, CancellationToken.None);

        return ((LabelingProjection)projection).Folded;
    }

    [Fact]
    public async Task the_events_of_one_save_fold_in_append_order()
    {
        // Two streams, so the order is the flattened one across streams, as the store appends them
        var first = StreamAction.Start(Guid.NewGuid(), [labeled(new A("a1")), labeled(new B("b1")), labeled(new A("a2"))]);
        var second = StreamAction.Start(Guid.NewGuid(), [labeled(new B("b2")), labeled(new A("a3"))]);

        var folded = await foldInline(new OneIdentityRulePerEventType(), first, second);

        folded.ShouldBe(["a1", "b1", "a2", "b2", "a3"]);
    }

    [Fact]
    public async Task a_new_event_added_before_the_save_folds_first()
    {
        var stream = StreamAction.Start(Guid.NewGuid(), [labeled(new A("a")), labeled(new B("b"))]);

        var folded = await foldInline(new CustomGroupingProjection(events =>
            [labeled(new C("c")), events[0], events[1]]), stream);

        folded.ShouldBe(["c", "a", "b"]);
    }

    [Fact]
    public async Task a_new_event_added_after_the_save_folds_first_as_it_does_in_the_daemon()
    {
        var stream = StreamAction.Start(Guid.NewGuid(), [labeled(new A("a")), labeled(new B("b"))]);

        var folded = await foldInline(new CustomGroupingProjection(events =>
            [events[1], events[0], labeled(new C("c"))]), stream);

        folded.ShouldBe(["c", "a", "b"]);
    }

    [Fact]
    public async Task an_event_made_with_WithData_folds_right_behind_its_source()
    {
        var stream = StreamAction.Start(Guid.NewGuid(), [labeled(new A("a")), labeled(new B("b"))]);

        var folded = await foldInline(new CustomGroupingProjection(events =>
            [events[1], events[0], events[0].WithData(new C("c"))]), stream);

        folded.ShouldBe(["a", "c", "b"]);
    }

    [Fact]
    public async Task a_fan_out_folds_each_child_right_behind_its_parent()
    {
        var stream = StreamAction.Start(Guid.NewGuid(),
            [labeled(new B("b1")), labeled(new A("a1")), labeled(new B("b2")), labeled(new A("a2"))]);

        var folded = await foldInline(new FanningOut(), stream);

        folded.ShouldBe(["b1", "a1", "a1-child", "b2", "a2", "a2-child"]);
    }

    [Fact]
    public void clone_carries_the_inline_ordinal_of_its_source()
    {
        var source = labeled(new A("a"));
        ((IInlineOrdinal)source).InlineOrdinal = 3;

        var clone = source.CloneEventWithNewData(new C("c"));

        ((IInlineOrdinal)clone).InlineOrdinal.ShouldBe(3);
    }

    [Fact]
    public void known_sequences_keep_insertion_order_between_equal_sequences()
    {
        // A Rich append, or the daemon: a hand-built event that copies another event's Sequence stays where the
        // grouping put it, whether or not either event carries an inline ordinal
        var a = labeled(new A("a"));
        a.Sequence = 1;
        ((IInlineOrdinal)a).InlineOrdinal = 0;

        var b = labeled(new B("b"));
        b.Sequence = 2;
        ((IInlineOrdinal)b).InlineOrdinal = 1;

        var c = labeled(new C("c"));
        c.Sequence = 1;

        var slice = new EventSlice<LabelView, string>("all", "foo", [a, c, b]);
        slice.ApplyFanOutRules([]);
        slice.Events().Select(label).ShouldBe(["a", "c", "b"]);

        var copiedLater = labeled(new C("c"));
        copiedLater.Sequence = 2;
        slice = new EventSlice<LabelView, string>("all", "foo", [b, copiedLater, a]);
        slice.ApplyFanOutRules([]);
        slice.Events().Select(label).ShouldBe(["a", "b", "c"]);
    }

    private static string label(IEvent e) => e.Data switch
    {
        A x => x.Label,
        B x => x.Label,
        C x => x.Label,
        _ => throw new ArgumentOutOfRangeException()
    };

    public record A(string Label);

    public record B(string Label);

    public record C(string Label);

    public class LabelView;

    private abstract class LabelingProjection
        : JasperFxMultiStreamProjectionBase<LabelView, string, FakeOperations, FakeSession>
    {
        public List<string> Folded { get; } = new();

        public override LabelView? Evolve(LabelView? snapshot, string id, IEvent e)
        {
            Folded.Add(label(e));
            return snapshot ?? new LabelView();
        }
    }

    private class OneIdentityRulePerEventType : LabelingProjection
    {
        public OneIdentityRulePerEventType()
        {
            Identity<A>(_ => "all");
            Identity<B>(_ => "all");
        }
    }

    private class CustomGroupingProjection : LabelingProjection
    {
        public CustomGroupingProjection(Func<IReadOnlyList<IEvent>, IEvent[]> group)
        {
            CustomGrouping((_, events, grouping) =>
            {
                foreach (var e in group(events)) grouping.AddEvent("all", e);
                return Task.CompletedTask;
            });
        }
    }

    private class FanningOut : LabelingProjection
    {
        public FanningOut()
        {
            Identity<A>(_ => "all");
            Identity<B>(_ => "all");
            Identity<C>(_ => "all");
            FanOut<A, C>(x => [new C(x.Label + "-child")], FanoutMode.AfterGrouping);
        }
    }
}
