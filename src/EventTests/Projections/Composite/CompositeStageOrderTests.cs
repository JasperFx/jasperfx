using JasperFx.Events.Projections.Composite;
using Shouldly;

namespace EventTests.Projections.Composite;

public class CompositeStageOrderTests
{
    // The stages run in the order of the list, so stage 3 would have run before stage 2
    [Fact]
    public void stages_are_in_the_order_of_their_numbers_whatever_was_registered_first()
    {
        var composite = new CompositeProjection<FakeOperations, FakeSession>("Composite");

        composite.StageFor(3).Order.ShouldBe(3);
        composite.StageFor(1).Order.ShouldBe(1);
        composite.StageFor(2).Order.ShouldBe(2);

        composite.Stages.Select(x => x.Order).ShouldBe([1, 2, 3]);
        composite.StageFor(2).ShouldBeSameAs(composite.Stages[1]);
    }
}
