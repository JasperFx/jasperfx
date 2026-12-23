using System.Reflection;

namespace JasperFx.Events.Projections;

/// <summary>
///     marten#6420: tells the processes of one release of an application from those of another one
/// </summary>
internal static class ReleaseIdentity
{
    /// <summary>
    ///     The builds of the application and of the assembly that <paramref name="projectionType" /> is in.
    /// </summary>
    public static string Of(Type projectionType)
    {
        var application = Assembly.GetEntryAssembly();
        return application == null || application == projectionType.Assembly
            ? buildOf(projectionType.Assembly)
            : $"{buildOf(application)}+{buildOf(projectionType.Assembly)}";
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
