using JasperFx;
using JasperFx.CommandLine;
using Shouldly;

namespace CommandLineTests.Bugs;

/// <summary>
/// GH-1437: command discovery's "Searching '&lt;assembly&gt;' for commands" lines go to standard error (GH-1328), which
/// container log tooling such as Datadog reports as errors on every startup. They are written only for a command-line
/// command, never while the application runs as a host, and JasperFxEnvironment.QuietCommandDiscovery (or the
/// JASPERFX_QUIET_COMMAND_DISCOVERY environment variable) turns them off entirely.
/// </summary>
[Collection(Bug_1328_command_discovery_writes_to_standard_error.Isolated)]
public class Bug_1437_quiet_command_discovery
{
    private static string discoveryOutput(Action<CommandFactory>? configure = null)
    {
        var stderr = new StringWriter();
        var originalError = Console.Error;
        var appliedExtensions = CommandFactory.HasAppliedExtensions;
        CommandFactory.HasAppliedExtensions = false;
        Console.SetError(stderr);
        try
        {
            var factory = new CommandFactory();
            configure?.Invoke(factory);
            factory.RegisterCommandsFromExtensionAssemblies();
        }
        finally
        {
            Console.SetError(originalError);
            CommandFactory.HasAppliedExtensions = appliedExtensions;
        }

        return stderr.ToString();
    }

    [Fact]
    public void a_command_line_command_still_reports_discovery()
    {
        discoveryOutput().ShouldContain("Searching '");
    }

    [Fact]
    public void running_as_a_host_reports_nothing()
    {
        discoveryOutput(x => x.RunningAsHost = true).ShouldBeEmpty();
    }

    [Fact]
    public void the_quiet_switch_turns_it_off_for_every_command()
    {
        try
        {
            JasperFxEnvironment.QuietCommandDiscovery = true;
            discoveryOutput().ShouldBeEmpty();
        }
        finally
        {
            JasperFxEnvironment.QuietCommandDiscovery = false;
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("1", true)]
    public void the_environment_variable_reads_as_a_switch(string? value, bool quiet)
    {
        JasperFxEnvironment.IsTrue(value).ShouldBe(quiet);
    }

    [Theory]
    [InlineData(new string[0], true)]
    [InlineData(new[] { "run" }, true)]
    [InlineData(new[] { "RUN", "--environment", "Production" }, true)]
    [InlineData(new[] { "--environment", "Production" }, true)]
    [InlineData(new[] { "describe" }, false)]
    [InlineData(new[] { "resources", "setup" }, false)]
    public void running_as_a_host_is_run_or_no_command_at_all(string[] args, bool host)
    {
        CommandLineHostingExtensions.IsHostRun(args).ShouldBe(host);
    }
}
