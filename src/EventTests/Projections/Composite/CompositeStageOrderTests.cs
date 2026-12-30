using JasperFx.Events.Projections.Composite;
using Shouldly;

namespace EventTests.Projections.Composite;

public class CompositeStageOrderTests
{
    // Stage 1 is always there. The others run in the order they were asked for in, which 4.0 may change and 3.x doesn't.
    [Fact]
    public void stages_are_in_the_order_of_registration()
    {
        var composite = new CompositeProjection<FakeOperations, FakeSession>("Composite");

        composite.StageFor(3).Order.ShouldBe(3);
        composite.StageFor(2).Order.ShouldBe(2);
        composite.StageFor(1).Order.ShouldBe(1);

        composite.Stages.Select(x => x.Order).ShouldBe([1, 3, 2]);
        composite.StageFor(2).ShouldBeSameAs(composite.Stages[2]);

        // Without members nothing runs in the wrong order
        composite.StagesRunOutOfOrder().ShouldBeNull();
    }
}
