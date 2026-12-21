using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;

namespace EventTests.Projections;

// wolverine#6842: a framework base class with Apply methods of its own, standing in for Wolverine's EventSourcedSaga,
// which applies Wolverine's own events. A language without the JasperFx.Events source generator (F#) folds a subclass
// with a projection that overrides Evolve, and that override has to handle the inherited events as well.
public abstract class FrameworkStateBase
{
    public int FrameworkEvents { get; set; }

    public void Apply(AEvent e) => FrameworkEvents++;
}

public class StateWithInheritedApply : FrameworkStateBase
{
    public Guid Id { get; set; }
    public int OwnEvents { get; set; }
}

public class EvolvesStateWithInheritedApply : SingleStreamProjection<StateWithInheritedApply, Guid>
{
    public override StateWithInheritedApply? Evolve(StateWithInheritedApply? snapshot, Guid id, IEvent e)
    {
        snapshot ??= new StateWithInheritedApply { Id = id };

        switch (e.Data)
        {
            // The override owns the inherited events too, and hands them to the base type itself
            case AEvent a:
                snapshot.Apply(a);
                break;
            case BEvent:
                snapshot.OwnEvents++;
                break;
        }

        return snapshot;
    }
}

// The aggregate's own Apply method still conflicts with the override: the author wrote both
public class StateWithOwnAndInheritedApply : FrameworkStateBase
{
    public Guid Id { get; set; }
    public int OwnEvents { get; set; }

    public void Apply(BEvent e) => OwnEvents++;
}

public class EvolvesStateWithOwnApply : SingleStreamProjection<StateWithOwnAndInheritedApply, Guid>
{
    public override StateWithOwnAndInheritedApply? Evolve(StateWithOwnAndInheritedApply? snapshot, Guid id, IEvent e)
    {
        return snapshot;
    }
}

public class evolve_override_with_apply_methods_inherited_by_the_aggregate
{
    [Fact]
    public void the_override_wins_over_inherited_apply_methods()
    {
        var projection = new EvolvesStateWithInheritedApply();

        // Used to throw "This projection can only use the override of 'Evolve' or conventional
        // Apply/Create/ShouldDelete methods, but not both"
        Should.NotThrow(() => projection.AssembleAndAssertValidity());
    }

    [Fact]
    public void inherited_apply_methods_do_not_narrow_the_event_filter()
    {
        var projection = new EvolvesStateWithInheritedApply();
        projection.AssembleAndAssertValidity();

        // A catch-all Evolve: the inherited Apply(AEvent) must not narrow the filter to AEvent alone
        projection.AllEventTypes.ShouldBeEmpty();
        projection.AppliesTo([typeof(BEvent)]).ShouldBeTrue();
        projection.AppliesTo([typeof(AEvent)]).ShouldBeTrue();
    }

    [Fact]
    public async Task the_override_applies_every_event()
    {
        var projection = new EvolvesStateWithInheritedApply();
        projection.AssembleAndAssertValidity();

        var id = Guid.NewGuid();
        var events = new IEvent[]
        {
            new Event<AEvent>(new AEvent()) { Sequence = 1 },
            new Event<BEvent>(new BEvent()) { Sequence = 2 },
            new Event<AEvent>(new AEvent()) { Sequence = 3 }
        };

        var (snapshot, action) = await projection.DetermineActionAsync(
            new FakeSession(),
            null,
            id,
            new NulloIdentitySetter<StateWithInheritedApply, Guid>(),
            events,
            CancellationToken.None);

        action.ShouldBe(ActionType.Store);
        snapshot.ShouldNotBeNull();
        snapshot.Id.ShouldBe(id);
        snapshot.FrameworkEvents.ShouldBe(2);
        snapshot.OwnEvents.ShouldBe(1);
    }

    [Fact]
    public void an_apply_method_the_aggregate_declares_itself_still_conflicts()
    {
        var ex = Should.Throw<InvalidProjectionException>(() =>
            new EvolvesStateWithOwnApply().AssembleAndAssertValidity());

        ex.Message.ShouldContain("can only use the override of 'Evolve' or conventional Apply/Create/ShouldDelete methods, but not both");
    }
}
