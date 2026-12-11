using System.Reflection;
using JasperFx.CommandLine;
using JasperFx.CommandLine.Parsing;
using JasperFx.Core.Reflection;
using Shouldly;

namespace CommandLineTests;

// jasperfx#1398: NetCoreInput gave -v to both --env-variable and --verbose, so every command built on it listed -v
// twice and -v meant neither flag.
public class NetCoreInputShortFlagTests
{
    private static IEnumerable<(MemberInfo Member, FlagAliases Aliases)> flagsWithAShortForm()
    {
        var properties = typeof(NetCoreInput).GetProperties().Where(x => x.CanWrite).OfType<MemberInfo>();
        var fields = typeof(NetCoreInput).GetFields(BindingFlags.Public | BindingFlags.Instance);

        return properties.Concat(fields)
            .Where(x => !x.HasAttribute<IgnoreOnCommandLineAttribute>())
            .Where(x => x.Name.EndsWith("Flag") || x.HasAttribute<FlagAliasAttribute>())
            // A dictionary flag is only ever --name:key, with no short form
            .Where(x => !x.GetMemberType()!.CanBeCastTo<IDictionary<string, string>>())
            .Select(x => (x, InputParser.ToFlagAliases(x)))
            .Where(x => !x.Item2.LongFormOnly);
    }

    [Fact]
    public void no_two_of_its_own_flags_share_a_short_form()
    {
        var clashes = flagsWithAShortForm()
            .GroupBy(x => x.Aliases.ShortForm)
            .Where(x => x.Count() > 1)
            .Select(x => $"{x.Key}: {string.Join(", ", x.Select(f => f.Member.Name))}")
            .ToArray();

        clashes.ShouldBeEmpty();
    }

    [Fact]
    public void dash_v_is_verbose()
    {
        flagsWithAShortForm().Where(x => x.Aliases.Matches("-v")).Select(x => x.Member.Name)
            .ShouldBe([nameof(NetCoreInput.VerboseFlag)]);
    }

    [Fact]
    public void env_variable_is_long_only()
    {
        var aliases = InputParser.ToFlagAliases(typeof(NetCoreInput).GetProperty(nameof(NetCoreInput.EnvironmentVariableFlag))!);

        aliases.LongFormOnly.ShouldBeTrue();
        aliases.Matches("--env-variable").ShouldBeTrue();
        aliases.Matches("-v").ShouldBeFalse();
    }
}
