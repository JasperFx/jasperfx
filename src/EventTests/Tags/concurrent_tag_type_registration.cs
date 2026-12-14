using JasperFx.Events;
using JasperFx.Events.Tags;
using Shouldly;

namespace EventTests.Tags;

// jasperfx#1413: EventRegistry kept its tag types in a List, looked up with a linear scan and added with a
// find-then-add, read without a lock on append threads. Two registrations of one tag type that both got past the
// lookup could both add it. DefaultTagTableSuffixFor runs after the public lookup, so holding every registration
// there puts all of them past it at once; the last find-then-add inside AddTagType has no hook to hold, so the
// many-round version that catches the unguarded add is RegistryConcurrencyStressTests in StressTests.
public class concurrent_tag_type_registration
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public record struct ConcurrentOrderId(Guid Value);

    public record struct ConcurrentCustomerId(Guid Value);

    [Fact]
    public async Task two_registrations_of_one_tag_type_that_overlap_leave_one_entry()
    {
        var registry = new HeldRegistry(participants: 2);

        var registrations = await Task.WhenAll(
            Task.Run(() => registry.RegisterTagType<ConcurrentOrderId>(), TestContext.Current.CancellationToken),
            Task.Run(() => registry.RegisterTagType<ConcurrentOrderId>(), TestContext.Current.CancellationToken))
            .WaitAsync(Timeout, TestContext.Current.CancellationToken);

        registry.HeldBoth.ShouldBeTrue();

        registry.TagTypes.Count.ShouldBe(1);
        registrations[0].ShouldBeSameAs(registrations[1]);
        registry.FindTagType(typeof(ConcurrentOrderId)).ShouldBeSameAs(registrations[0]);
    }

    [Fact]
    public async Task overlapping_registrations_of_different_tag_types_are_all_kept_and_found_by_type()
    {
        var registry = new HeldRegistry(participants: 4);

        var registrations = await Task.WhenAll(
            Task.Run(() => registry.RegisterTagType<ConcurrentOrderId>(), TestContext.Current.CancellationToken),
            Task.Run(() => registry.RegisterTagType<ConcurrentCustomerId>(), TestContext.Current.CancellationToken),
            Task.Run(() => registry.RegisterTagType<ConcurrentOrderId>(), TestContext.Current.CancellationToken),
            Task.Run(() => registry.RegisterTagType<ConcurrentCustomerId>(), TestContext.Current.CancellationToken))
            .WaitAsync(Timeout, TestContext.Current.CancellationToken);

        registry.HeldBoth.ShouldBeTrue();

        registry.TagTypes.Select(x => x.TagType).OrderBy(x => x.Name)
            .ShouldBe([typeof(ConcurrentCustomerId), typeof(ConcurrentOrderId)]);

        registry.FindTagType(typeof(ConcurrentOrderId)).ShouldBeSameAs(registrations[0]);
        registrations[2].ShouldBeSameAs(registrations[0]);
        registry.FindTagType(typeof(ConcurrentCustomerId)).ShouldBeSameAs(registrations[1]);
        registrations[3].ShouldBeSameAs(registrations[1]);
    }

    [Fact]
    public void tag_types_read_earlier_is_a_snapshot_a_later_registration_does_not_change()
    {
        var registry = new EventRegistry();
        registry.RegisterTagType<ConcurrentOrderId>();

        var before = registry.TagTypes;
        registry.RegisterTagType<ConcurrentCustomerId>();

        before.Select(x => x.TagType).ShouldBe([typeof(ConcurrentOrderId)]);
        registry.TagTypes.Select(x => x.TagType).ShouldBe([typeof(ConcurrentOrderId), typeof(ConcurrentCustomerId)]);
    }

    // Holds every registration between its lookup and its add until all of them have got that far
    private sealed class HeldRegistry(int participants) : EventRegistry
    {
        private readonly Barrier _gate = new(participants);

        public bool HeldBoth { get; private set; } = true;

        protected override string DefaultTagTableSuffixFor(Type tagType)
        {
            if (!_gate.SignalAndWait(Timeout)) HeldBoth = false;

            return base.DefaultTagTableSuffixFor(tagType);
        }
    }
}
