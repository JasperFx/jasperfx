using System.Reflection;
using JasperFx.Core;

namespace JasperFx.Events.Projections;

/// <summary>
///     marten#6420: tells the processes of one release of an application from those of another one
/// </summary>
internal static class ReleaseIdentity
{
    /// <summary>
    ///     The builds of the application and of every assembly that the code of a projection is in.
    /// </summary>
    public static string Of(IEnumerable<Type> code)
    {
        var assemblies = code.Select(x => x.Assembly);
        if (Assembly.GetEntryAssembly() is { } application) assemblies = assemblies.Append(application);

        return assemblies.Select(buildOf).Distinct().Order(StringComparer.Ordinal).Join("+");
    }

    private static string buildOf(Assembly assembly)
    {
        try
        {
            return assembly.ManifestModule.ModuleVersionId.ToString("N");
        }
        catch (InvalidOperationException)
        {
            // Not kept by every native compilation
            return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                   ?? assembly.FullName ?? "";
        }
    }
}
