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
    /// slice_index is slice-index there.
    /// </summary>
    internal static string Describe(Type enumType) => string.Join("|",
        Enum.GetNames(enumType).Select(x => char.IsLetter(x[0]) ? x.Replace('_', '-') : x));

    private static object parse(Type type, string text)
    {
        // A number keeps its sign
        var name = text.Length > 0 && char.IsLetter(text[0]) ? text.Replace('-', '_') : text;
        if (Enum.TryParse(type, name, ignoreCase: true, out var value)) return value!;

        throw new ArgumentException($"'{text}' is not one of {Describe(type)}");
    }
}
// ENDSAMPLE