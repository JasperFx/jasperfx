using System.Linq.Expressions;
using JasperFx.CommandLine;
using JasperFx.CommandLine.Internal.Conversion;
using JasperFx.Core.Reflection;
using Shouldly;

namespace CommandLineTests
{
    
    public class ArgumentTester
    {
        private Argument argFor(Expression<Func<ArgumentTarget, object>> property)
        {
            return new Argument(ReflectionHelper.GetProperty(property), new Conversions());
        }

        [Fact]
        public void description_is_just_the_property_name_if_no_description_attribute()
        {
            argFor(x => x.Name).Description.ShouldBe("Name");
        }

        [Fact]
        public void description_comes_from_the_attribute_if_it_exists()
        {
            argFor(x => x.Age).Description.ShouldBe("age of target");
        }

        [Fact]
        public void to_usage_description_with_a_simple_string_or_number_type()
        {
            argFor(x => x.Name).ToUsageDescription().ShouldBe("<name>");
            argFor(x => x.Age).ToUsageDescription().ShouldBe("<age>");
        }

        [Fact]
        public void to_usage_description_with_an_enumeration()
        {
            argFor(x => x.Enum).ToUsageDescription().ShouldBe("red|blue|green");
        }

        [Fact]
        public void an_earlier_name_works_and_is_not_in_the_usage()
        {
            var argument = argFor(x => x.Action);
            argument.ToUsageDescription().ShouldBe("start|stop");

            var target = new ArgumentTarget();
            argument.Handle(target, new Queue<string>(["halt"])).ShouldBeTrue();
            target.Action.ShouldBe(TargetAction.halt);
        }


    }

    public enum TargetEnum
    {
        red,blue,green
    }

    public enum TargetAction
    {
        start,

        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        halt,

        stop
    }

    public class ArgumentTarget
    {
        public TargetAction Action { get; set; }

        public string Name { get; set; }

        public TargetEnum Enum{ get; set;}

        [Description("age of target")]
        public int Age { get; set; }

    }
}