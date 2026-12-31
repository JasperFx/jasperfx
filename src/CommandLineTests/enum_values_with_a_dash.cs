using JasperFx.CommandLine;
using JasperFx.CommandLine.Parsing;
using Shouldly;

namespace CommandLineTests;

public enum DashAction
{
    rebuild,
    slice_index
}

public class DashInput
{
    public DashAction Action { get; set; }
    public int Number { get; set; }
    public bool FillFlag { get; set; }
    public DashAction? OtherFlag { get; set; }
    public DayOfWeek DayFlag { get; set; }
}

public class DashCommand : JasperFxCommand<DashInput>
{
    public override bool Execute(DashInput input) => true;
}

/// <summary>
/// An enum member can't have a dash in its name, so the member slice_index is slice-index on the command line. The same
/// with the generated parser and with the one that uses reflection.
/// </summary>
public class enum_values_with_a_dash
{
    private static List<ITokenHandler> handlers(bool generated)
        => generated
            ? GeneratedParserRegistry.TryGetHandlers(typeof(DashInput)).ShouldNotBeNull().ToList()
            : InputParser.GetHandlers(typeof(DashInput)).ToList();

    private static DashInput parse(bool generated, params string[] args)
    {
        var all = handlers(generated);
        var input = new DashInput();
        var tokens = new Queue<string>(ArgPreprocessor.Process(args));
        while (tokens.Count > 0)
        {
            if (!all.Any(x => x.Handle(input, tokens)))
            {
                throw new InvalidOperationException($"Nothing handled '{tokens.Peek()}'");
            }
        }

        return input;
    }

    [Theory]
    [InlineData(true, "slice-index")]
    [InlineData(false, "slice-index")]
    [InlineData(true, "Slice-Index")]
    [InlineData(false, "Slice-Index")]
    [InlineData(true, "slice_index")]
    [InlineData(false, "slice_index")]
    public void with_a_dash_or_by_its_member_name(bool generated, string text)
    {
        parse(generated, text).Action.ShouldBe(DashAction.slice_index);
        parse(generated, "rebuild", "--other", text).OtherFlag.ShouldBe(DashAction.slice_index);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void a_flag_right_after_it_is_still_a_flag(bool generated)
    {
        var input = parse(generated, "slice-index", "--fill");
        (input.Action, input.FillFlag).ShouldBe((DashAction.slice_index, true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void a_negative_number_keeps_its_sign(bool generated)
    {
        var input = parse(generated, "slice-index", "-5", "--day", "-1");
        (input.Action, input.Number, input.DayFlag).ShouldBe((DashAction.slice_index, -5, (DayOfWeek)(-1)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void a_wrong_value_is_answered_with_the_right_ones(bool generated)
    {
        Should.Throw<ArgumentException>(() => parse(generated, "slice-indx")).Message
            .ShouldBe("'slice-indx' is not one of rebuild|slice-index");
        Should.Throw<ArgumentException>(() => parse(generated, "rebuild", "--other", "slice-indx")).Message
            .ShouldBe("'slice-indx' is not one of rebuild|slice-index");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void the_help_shows_the_dash(bool generated)
        => handlers(generated).Single(x => x.MemberName == nameof(DashInput.Action)).ToUsageDescription()
            .ShouldBe("rebuild|slice-index");
}
