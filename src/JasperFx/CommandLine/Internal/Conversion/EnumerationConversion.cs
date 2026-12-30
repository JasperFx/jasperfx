using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace JasperFx.CommandLine.Internal.Conversion;

// SAMPLE: EnumerationConversion
public class EnumerationConversion : IConversionProvider
{
    public Func<string, object>? ConverterFor(Type type)
    {
        if (type.GetTypeInfo().IsEnum)
        {
            return x => parse(type, x);
        }

        return null;
    }

    /// <summary>
    /// The values of an enum as they are written on the command line. A member name can't have a dash, so the member
    /// slice_index is slice-index there. A value marked <c>[EditorBrowsable(EditorBrowsableState.Never)]</c> is left out and
    /// still works: it is for an earlier name that scripts use.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070:UnrecognizedReflectionPattern",
        Justification = "The trimmer keeps the fields of an enumeration that is used. Without one, the help would show an earlier name too, and nothing else changes.")]
    internal static string Describe(Type enumType) => string.Join("|",
        Enum.GetNames(enumType)
            .Where(x => enumType.GetField(x)?.GetCustomAttribute<EditorBrowsableAttribute>()?.State != EditorBrowsableState.Never)
            .Select(x => char.IsLetter(x[0]) ? x.Replace('_', '-') : x));

    private static object parse(Type type, string text)
    {
        // A number keeps its sign
        var name = text.Length > 0 && char.IsLetter(text[0]) ? text.Replace('-', '_') : text;
        if (Enum.TryParse(type, name, ignoreCase: true, out var value)) return value!;

        throw new ArgumentException($"'{text}' is not one of {Describe(type)}");
    }
}
// ENDSAMPLE