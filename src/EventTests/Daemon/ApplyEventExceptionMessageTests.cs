using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using Shouldly;

namespace EventTests.Daemon.ApplyFailures;

// Top level, so the message reads as it would for an application's own types (a nested type reads Outer.Inner)
public record CartCreated(Guid CartId);

public class CartItems;

/// <summary>
/// jasperfx#1432: a reader that keeps only <see cref="Exception.Message"/> (a test runner's step error, a log line, a
/// dead letter) still sees which event failed, what it was being applied to and what the Apply threw.
/// </summary>
public class ApplyEventExceptionMessageTests
{
    private static Event<CartCreated> anEvent() => new(new CartCreated(Guid.NewGuid()))
    {
        Sequence = 1, Id = Guid.Parse("ef14f530-0000-0000-0000-000000000001"),
    };

    private const string SeeLine = "See https://shared-libs.jasperfx.net/errors/apply-event-exception";

    [Fact]
    public void the_message_names_the_event_type_the_projected_type_and_the_inner_exception()
    {
        var inner = new NotImplementedException("TODO: CartItems.Apply(CartCreated)");
        var ex = new ApplyEventException(anEvent(), inner, typeof(CartItems));

        ex.Message.ShouldBe(
            "Failure to apply event #1 Id(ef14f530-0000-0000-0000-000000000001) (CartCreated) to CartItems: " +
            "NotImplementedException: TODO: CartItems.Apply(CartCreated)" + Environment.NewLine + SeeLine);

        ex.InnerException.ShouldBeSameAs(inner);
        ex.ProjectedType.ShouldBe(typeof(CartItems));
        ex.HelpLink.ShouldBe(ExceptionHelpLink.JasperFxErrorReference + "apply-event-exception");
    }

    [Fact]
    public void without_a_projected_type_the_message_still_names_the_event_and_the_inner_exception()
    {
        // The original two-argument constructor, which a store or user code may still call
        var ex = new ApplyEventException(anEvent(), new DivideByZeroException("boom"));

        ex.ProjectedType.ShouldBeNull();
        ex.Message.ShouldBe(
            "Failure to apply event #1 Id(ef14f530-0000-0000-0000-000000000001) (CartCreated): DivideByZeroException: boom" +
            Environment.NewLine + SeeLine);
    }

    [Fact]
    public void the_message_is_composed_when_read_so_a_rethrowing_wrapper_can_name_the_projected_type()
    {
        var ex = new ApplyEventException(anEvent(), new InvalidOperationException("nope"));
        ex.Message.ShouldNotContain(" to CartItems");

        ex.ProjectedType = typeof(CartItems);

        ex.Message.ShouldContain("(CartCreated) to CartItems: InvalidOperationException: nope");
        ex.ToString().ShouldContain("(CartCreated) to CartItems: InvalidOperationException: nope");
    }

    [Fact]
    public void the_see_line_stays_the_last_line_exactly_once()
    {
        var ex = new ApplyEventException(anEvent(), new Exception("first line"), typeof(CartItems));

        ex.Message.ShouldEndWith(Environment.NewLine + SeeLine);
        ex.Message.Split(SeeLine).Length.ShouldBe(2);
    }

    [Fact]
    public void a_generic_projected_type_reads_as_code()
    {
        var ex = new ApplyEventException(anEvent(), new Exception("x"), typeof(List<CartItems>));
        ex.Message.ShouldContain(" to List<CartItems>: ");
    }
}
