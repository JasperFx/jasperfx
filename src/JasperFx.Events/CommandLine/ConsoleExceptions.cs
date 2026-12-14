using System.Runtime.CompilerServices;
using Spectre.Console;

namespace JasperFx.Events.CommandLine;

/// <summary>
/// Writes an exception out from the projection commands, in a Native AOT image as well.
/// </summary>
/// <remarks>
/// jasperfx#1417: Spectre.Console's <c>WriteException</c> is <c>[RequiresDynamicCode]</c> (its ExceptionFormatter is not
/// AOT-compatible), so ILC reported every call to it in a native image that reaches the projection commands. The
/// <see cref="RuntimeFeature.IsDynamicCodeSupported" /> check is a feature guard both the analyzer and ILC understand:
/// a JIT process keeps Spectre's formatted output, and a native image writes the exception's own text and never
/// reaches the formatter.
/// </remarks>
internal static class ConsoleExceptions
{
    public static void Write(IAnsiConsole console, Exception exception)
    {
        if (RuntimeFeature.IsDynamicCodeSupported)
        {
            console.WriteException(exception);
        }
        else
        {
            console.WriteLine(exception.ToString());
        }
    }
}
