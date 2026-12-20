using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace JasperFx.Core;

/// <summary>
///     jasperfx#1453: the one culture-independent text form of the simple values the Critter Stack keys things by --
///     document identities (<see cref="DocumentIdentity.FormatId" />) and DCB tag values (<c>TagValueCodec</c>) -- so
///     the two can never disagree. A <see cref="DateOnly" /> is <c>yyyy-MM-dd</c> on the Gregorian calendar, whatever
///     the current culture or its calendar.
/// </summary>
internal static class InvariantValueText
{
    public const string DateOnlyFormat = "yyyy-MM-dd";

    public static string Format(object value)
    {
        ArgumentNullException.ThrowIfNull(value);

        return value switch
        {
            string s => s,
            Guid g => g.ToString("d"),
            DateOnly d => d.ToString(DateOnlyFormat, CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }

    /// <summary>
    ///     Parse the canonical text of a <see cref="string" />, <see cref="Guid" />, <see cref="int" />, <see cref="long" />,
    ///     <see cref="short" /> or <see cref="DateOnly" />. False for any other type, or text that isn't canonical.
    /// </summary>
    public static bool TryParse(string text, Type type, [NotNullWhen(true)] out object? value)
    {
        value = null;

        if (type == typeof(string))
        {
            value = text;
            return true;
        }

        if (type == typeof(Guid))
        {
            if (!Guid.TryParse(text, out var guid)) return false;
            value = guid;
            return true;
        }

        if (type == typeof(int))
        {
            if (!int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i)) return false;
            value = i;
            return true;
        }

        if (type == typeof(long))
        {
            if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return false;
            value = l;
            return true;
        }

        if (type == typeof(short))
        {
            if (!short.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var s)) return false;
            value = s;
            return true;
        }

        if (type == typeof(DateOnly))
        {
            if (!DateOnly.TryParseExact(text, DateOnlyFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                return false;
            }

            value = d;
            return true;
        }

        return false;
    }
}
