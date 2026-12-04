using JasperFx.CommandLine;
using Shouldly;

namespace CommandLineTests.Bugs;

/// <summary>
/// GH-1328: the "Searching '&lt;assembly&gt;' for commands" lines command discovery prints before the selected command
/// runs go to standard error, so a command whose standard output is meant for a redirect or a pipe owns all of it.
/// </summary>
public class Bug_1328_command_discovery_writes_to_standard_error
{
    [Fact]
    public void the_searching_lines_go_to_standard_error_and_none_to_standard_output()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var (originalOut, originalError) = (Console.Out, Console.Error);
        // #1337: the "Searching" lines are skipped once any test in this process has applied extensions
        // (CommandFactoryTester does), so start from a factory that has not, and leave the flag as it was found.
        var appliedExtensions = CommandFactory.HasAppliedExtensions;
        CommandFactory.HasAppliedExtensions = false;
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            new CommandFactory().RegisterCommandsFromExtensionAssemblies();
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            CommandFactory.HasAppliedExtensions = appliedExtensions;
        }

        stdout.ToString().ShouldBeEmpty();
        stderr.ToString().ShouldContain("Searching '");
        stderr.ToString().ShouldContain("for commands");
    }
}
