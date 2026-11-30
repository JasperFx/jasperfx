using System.Linq.Expressions;
using JasperFx.CommandLine;
using JasperFx.CommandLine.Internal.Conversion;
using JasperFx.CommandLine.Parsing;
using JasperFx.CommandLine.Parsing.Generated;
using JasperFx.Core.Reflection;
using Shouldly;

namespace CommandLineTests;

// An enumerable flag written twice (`--tag a --tag b`) kept only the last occurrence's values, because
// each occurrence built a new list and assigned it over the earlier one. Both handlers now add to the
// list the flag's first occurrence started for that input, and the first occurrence still replaces a
// member's default value rather than appending to it.
public class a_repeated_enumerable_flag_accumulates
{
    private static Queue<string> tokens(params string[] values) => new(values);

    private static EnumerableFlag flagFor(Expression<Func<RepeatedInput, object>> expression)
        => new(ReflectionHelper.GetProperty(expression), new Conversions());

    /// <summary>Hands every token to the first handler that takes it, as UsageGraph.BuildInput does.</summary>
    private static void parse(RepeatedInput input, IReadOnlyList<ITokenHandler> handlers, Queue<string> queue)
    {
        while (queue.Count > 0)
        {
            var next = queue.Peek();
            handlers.FirstOrDefault(h => h.Handle(input, queue)).ShouldNotBeNull($"nothing took {next}");
        }
    }

    [Fact]
    public void the_reflection_flag_keeps_every_occurrence()
    {
        var input = new RepeatedInput();
        var flag = flagFor(x => x.TagFlag);
        var queue = tokens("--tag", "a", "--tag", "b", "c");

        flag.Handle(input, queue).ShouldBeTrue();
        flag.Handle(input, queue).ShouldBeTrue();

        input.TagFlag.ShouldBe(["a", "b", "c"]);
    }

    [Fact]
    public void the_reflection_flag_replaces_a_default_and_then_accumulates()
    {
        var input = new RepeatedInput();
        var flag = flagFor(x => x.ColorFlag);
        var queue = tokens("--color", "red", "--color", "blue");

        flag.Handle(input, queue).ShouldBeTrue();
        input.ColorFlag.ShouldBe(["red"]);

        flag.Handle(input, queue).ShouldBeTrue();
        input.ColorFlag.ShouldBe(["red", "blue"]);
    }

    [Fact]
    public void the_reflection_flag_accumulates_into_an_array_member()
    {
        var input = new RepeatedInput();
        var flag = flagFor(x => x.AgesFlag);
        var queue = tokens("--ages", "1", "--ages", "2", "3");

        flag.Handle(input, queue).ShouldBeTrue();
        flag.Handle(input, queue).ShouldBeTrue();

        input.AgesFlag.ShouldBe([1, 2, 3]);
    }

    [Fact]
    public void the_reflection_flag_starts_over_for_another_input()
    {
        var flag = flagFor(x => x.TagFlag);

        var first = new RepeatedInput();
        flag.Handle(first, tokens("--tag", "a")).ShouldBeTrue();

        var second = new RepeatedInput();
        flag.Handle(second, tokens("--tag", "b")).ShouldBeTrue();

        first.TagFlag.ShouldBe(["a"]);
        second.TagFlag.ShouldBe(["b"]);
    }

    [Fact]
    public void the_reflection_parser_keeps_a_repeated_flag_around_other_flags()
    {
        var input = new RepeatedInput();

        parse(input, InputParser.GetHandlers(typeof(RepeatedInput)).ToList(),
            tokens("--tag", "a", "--verbose", "--tag", "b", "--ages", "4", "--tag", "c"));

        input.TagFlag.ShouldBe(["a", "b", "c"]);
        input.AgesFlag.ShouldBe([4]);
        input.VerboseFlag.ShouldBeTrue();
    }

    [Fact]
    public void the_generated_flag_keeps_every_occurrence()
    {
        var input = new RepeatedInput();
        var flag = new GeneratedEnumerableFlag<string>("TagFlag", "",
            new FlagAliases { LongForm = "--tag", ShortForm = "-t" }, (obj, val) => ((RepeatedInput)obj).TagFlag = val, x => x);
        var queue = tokens("--tag", "a", "-t", "b", "c");

        flag.Handle(input, queue).ShouldBeTrue();
        flag.Handle(input, queue).ShouldBeTrue();

        input.TagFlag.ShouldBe(["a", "b", "c"]);
    }

    [Fact]
    public void the_generated_flag_replaces_a_default_and_then_accumulates()
    {
        var input = new RepeatedInput();
        var flag = new GeneratedEnumerableFlag<string>("ColorFlag", "",
            new FlagAliases { LongForm = "--color", ShortForm = "-c" }, (obj, val) => ((RepeatedInput)obj).ColorFlag = val, x => x);
        var queue = tokens("--color", "red", "--color", "blue");

        flag.Handle(input, queue).ShouldBeTrue();
        input.ColorFlag.ShouldBe(["red"]);

        flag.Handle(input, queue).ShouldBeTrue();
        input.ColorFlag.ShouldBe(["red", "blue"]);
    }

    [Fact]
    public void the_generated_parser_keeps_a_repeated_flag()
    {
        var usages = new RepeatedCommand().Usages;

        // This project references the source generator, so the command's input binds through generated handlers
        usages.Flags.Single(x => x.MemberName == nameof(RepeatedInput.TagFlag))
            .ShouldBeOfType<GeneratedEnumerableFlag<string>>();

        var input = (RepeatedInput)usages.BuildInput(
            tokens("--tag", "a", "--verbose", "--tag", "b", "c", "--ages", "1", "--ages", "2", "--color", "green"),
            new ActivatorCommandCreator());

        input.TagFlag.ShouldBe(["a", "b", "c"]);
        input.AgesFlag.ShouldBe([1, 2]);
        input.ColorFlag.ShouldBe(["green"]);
        input.VerboseFlag.ShouldBeTrue();
    }

    [Fact]
    public void a_repeated_flag_still_needs_a_value_every_time()
    {
        var flag = flagFor(x => x.TagFlag);
        var input = new RepeatedInput();
        var queue = tokens("--tag", "a", "--tag");

        flag.Handle(input, queue).ShouldBeTrue();

        Should.Throw<InvalidUsageException>(() => flag.Handle(input, queue))
            .Message.ShouldBe("No values specified for flag --tag.");
    }

    public class RepeatedInput
    {
        [FlagAlias("tag", 't')]
        public IEnumerable<string> TagFlag { get; set; } = [];

        [FlagAlias("color", 'c')]
        public List<string> ColorFlag { get; set; } = ["black"];

        public int[] AgesFlag { get; set; } = [];

        public bool VerboseFlag { get; set; }
    }

    public class RepeatedCommand : JasperFxCommand<RepeatedInput>
    {
        public override bool Execute(RepeatedInput input) => true;
    }
}
