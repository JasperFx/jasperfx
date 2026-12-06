using System.Text;
using Microsoft.CodeAnalysis.CSharp;

namespace JasperFx.SourceGenerator;

/// <summary>
/// Names for generated types that both an application assembly and an assembly seeing its internals declare
/// (jasperfx#1352, after #1348). A test project with <c>InternalsVisibleTo</c> access imports the application's
/// generated types; when generated code names a type both of them declare, that is CS0436, an error under
/// TreatWarningsAsErrors. The same scheme as <c>DcbTagReaderGenerator</c> in JasperFx.Events.SourceGenerator.
/// </summary>
internal static class GeneratedTypeNames
{
    /// <summary>
    /// <paramref name="name" />, then an underscore and <paramref name="assemblyName" /> with every character that
    /// cannot be part of a C# identifier turned into an underscore: <c>SampleInputParser_My_App</c> for
    /// <c>My.App</c>. Just <paramref name="name" /> when the compilation has no assembly name.
    /// </summary>
    public static string ForAssembly(string name, string? assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName)) return name;

        return name + "_" + Sanitize(assemblyName!);
    }

    /// <summary><paramref name="text" /> with every character that cannot be part of a C# identifier turned into an underscore.</summary>
    public static string Sanitize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            sb.Append(SyntaxFacts.IsIdentifierPartCharacter(c) ? c : '_');
        }

        return sb.ToString();
    }
}
