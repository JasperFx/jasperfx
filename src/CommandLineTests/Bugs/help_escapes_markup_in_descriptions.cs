using System.Text.RegularExpressions;
using JasperFx.CommandLine;
using JasperFx.CommandLine.Help;
using Shouldly;
using Spectre.Console;

namespace CommandLineTests.Bugs;

/// <summary>
/// wolverine#7034: <c>help scaffold</c> crashed because a flag's description said <c>[assembly: ...]</c>, and the help
/// output handed every description to Spectre.Console as markup, where square brackets are style tags. A description is
/// the application's text, not markup, so help writes it as it is.
/// </summary>
[Collection("SetConsoleOutput")]
public class help_escapes_markup_in_descriptions : IDisposable
{
    private readonly StringWriter theOutput = new();
    private readonly IAnsiConsole theOriginalAnsiConsole;

    public help_escapes_markup_in_descriptions()
    {
        theOriginalAnsiConsole = AnsiConsole.Console;

        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(theOutput),
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors
        });
        AnsiConsole.Profile.Width = 240;
    }

    public void Dispose()
    {
        AnsiConsole.Console = theOriginalAnsiConsole;
    }

    /// <summary>
    /// What was written, without ANSI escape codes. Spectre turns ANSI on under CI (GITHUB_ACTIONS) even when told not
    /// to, which puts bold codes between "app" and the command name; these facts are about the text, not its styling.
    /// </summary>
    private string written => Regex.Replace(theOutput.ToString(), @"\x1b\[[0-9;]*m", string.Empty);

    [Fact]
    public void a_flag_description_with_square_brackets_renders_as_written()
    {
        new BracketedCommand().Usages.WriteUsages("app");

        written.ShouldContain("Adds an [assembly: WolverineModule] attribute");
    }

    [Fact]
    public void an_argument_description_with_square_brackets_renders_as_written()
    {
        new BracketedCommand().Usages.WriteUsages("app");

        written.ShouldContain("The [Target] project");
    }

    [Fact]
    public void the_command_and_usage_descriptions_with_square_brackets_render_as_written()
    {
        new BracketedCommand().Usages.WriteUsages("app");

        written.ShouldContain("Scaffolds [handlers] and [specs]");
        written.ShouldContain("Scaffold into the [default] project");
    }

    [Fact]
    public void the_flag_usages_still_render_in_brackets()
    {
        new BracketedCommand().Usages.WriteUsages("app");

        written.ShouldContain("[-m, --module]");
    }

    [Fact]
    public void a_command_description_with_square_brackets_renders_in_the_command_list()
    {
        new HelpCommand().Execute(new HelpInput { CommandTypes = [typeof(BracketedCommand)] });

        written.ShouldContain("Scaffolds [handlers] and [specs]");
    }

    [Fact]
    public void a_single_usage_with_square_brackets_renders_as_written()
    {
        new BracketedCommand().Usages.Usages.First().WriteUsage("app", "bracketed");

        written.ShouldContain("app bracketed <target> [-m, --module]");
    }
}

public class BracketedInput
{
    [Description("The [Target] project")] public string Target { get; set; } = null!;

    [Description("Adds an [assembly: WolverineModule] attribute")]
    public bool ModuleFlag { get; set; }
}

[Description("Scaffolds [handlers] and [specs]", Name = "bracketed")]
public class BracketedCommand : JasperFxCommand<BracketedInput>
{
    public BracketedCommand()
    {
        Usage("Scaffold into the [default] project").Arguments(x => x.Target);
    }

    public override bool Execute(BracketedInput input) => true;
}
