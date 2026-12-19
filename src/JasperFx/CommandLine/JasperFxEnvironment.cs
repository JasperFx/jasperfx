namespace JasperFx.CommandLine;

public static class JasperFxEnvironment
{
    /// <summary>
    ///     If using JasperFx as the run command in .Net Core applications with WebApplication,
    ///     this will force JasperFx to automatically start up the IHost when the Program.Main()
    ///     method runs. Very useful for WebApplicationFactory testing
    /// </summary>
    public static bool AutoStartHost { get; set; }
    
    public static bool RunQuiet { get; set; }

    /// <summary>
    ///     The environment variable that turns on <see cref="QuietCommandDiscovery" /> without a code change:
    ///     <c>JASPERFX_QUIET_COMMAND_DISCOVERY=true</c> (or <c>1</c>).
    /// </summary>
    public const string QuietCommandDiscoveryVariable = "JASPERFX_QUIET_COMMAND_DISCOVERY";

    private static bool? _quietCommandDiscovery;

    /// <summary>
    ///     jasperfx#1437: when true, command discovery writes none of its <c>Searching '&lt;assembly&gt;' for commands</c>
    ///     lines to standard error. Those lines are only ever written for a command-line command anyway; an application
    ///     that is just running as a host (no arguments, or <c>run</c>) is quiet without this. Defaults to the
    ///     <see cref="QuietCommandDiscoveryVariable" /> environment variable, and setting it in code wins over that.
    /// </summary>
    public static bool QuietCommandDiscovery
    {
        get => _quietCommandDiscovery ?? IsTrue(System.Environment.GetEnvironmentVariable(QuietCommandDiscoveryVariable));
        set => _quietCommandDiscovery = value;
    }

    internal static bool IsTrue(string? value)
        => value != null && (value.Trim() == "1" || value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));
}