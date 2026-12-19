using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using JasperFx.Core.Reflection;

namespace JasperFx.Events.Tags;

/// <summary>
///     The one invariant text form of a Dynamic Consistency Boundary tag value, and the one list of the value types a
///     tag may hold (jasperfx#1453). Every store formats a tag value with <see cref="Format" /> wherever the value has
///     to be text -- DCB version keys, HStore pairs, quick-append arrays, stream keys -- and reads stored text back
///     with <see cref="Parse" />, so the text never depends on the current culture or on a database's date style.
/// </summary>
/// <remarks>
///     <list type="bullet">
///         <item><description><see cref="string" />: passed through.</description></item>
///         <item><description><see cref="Guid" />: <c>"d"</c>, lowercase and hyphenated.</description></item>
///         <item><description>
///             <see cref="int" />, <see cref="long" />, <see cref="short" />: <see cref="CultureInfo.InvariantCulture" />,
///             so a negative value is always written with an ASCII <c>-</c>.
///         </description></item>
///         <item><description>
///             <see cref="DateOnly" />: <c>yyyy-MM-dd</c> under the invariant (Gregorian) calendar, which is what
///             PostgreSQL's <c>to_char(value, 'YYYY-MM-DD')</c>, SQL Server's <c>CONVERT(varchar(10), value, 23)</c> and
///             SQLite's ISO text all produce, and which sorts chronologically under an ordinal comparison.
///         </description></item>
///     </list>
///     <para>
///         The text is persisted -- in <c>mt_dcb_tag_version</c>, <c>pc_dcb_tag_version</c>, <c>fi_dcb_tag_version</c>,
///         HStore values and string stream keys -- so it never changes for a value type once that type is supported.
///         <see cref="TagValueStringifier.Stringify" /> is this method under its older name.
///     </para>
/// </remarks>
public static class TagValueCodec
{
    /// <summary>
    ///     The format of a <see cref="DateOnly" /> tag value: <c>yyyy-MM-dd</c>, always under
    ///     <see cref="CultureInfo.InvariantCulture" />.
    /// </summary>
    public const string DateOnlyFormat = "yyyy-MM-dd";

    private static readonly Type[] _supportedValueTypes =
    [
        typeof(string), typeof(Guid), typeof(int), typeof(long), typeof(short), typeof(DateOnly)
    ];

    private static readonly HashSet<Type> _supported = new(_supportedValueTypes);

    /// <summary>
    ///     The value types a tag may hold, raw or wrapped by a strong-typed tag such as <c>record struct
    ///     BookingDay(DateOnly Value)</c>: <see cref="string" />, <see cref="Guid" />, <see cref="int" />,
    ///     <see cref="long" />, <see cref="short" /> and <see cref="DateOnly" />. A store's tag type registration check
    ///     reads this list rather than keeping its own. <see cref="DateTime" />, <see cref="DateTimeOffset" /> and
    ///     <see cref="TimeOnly" /> are deliberately left out: their text form is not a stable key.
    /// </summary>
    public static IReadOnlyList<Type> SupportedValueTypes => _supportedValueTypes;

    /// <summary>
    ///     Whether a tag may hold a value of <paramref name="valueType" />. <c>T?</c> answers as <c>T</c>.
    /// </summary>
    public static bool IsSupportedValueType(Type valueType)
    {
        ArgumentNullException.ThrowIfNull(valueType);
        return _supported.Contains(Nullable.GetUnderlyingType(valueType) ?? valueType);
    }

    /// <summary>
    ///     The canonical, culture-independent text of a tag value.
    /// </summary>
    /// <param name="value">The unwrapped value, not the strong-typed tag.</param>
    /// <remarks>
    ///     A value of a type outside <see cref="SupportedValueTypes" /> is still formatted, under the invariant
    ///     culture when it is <see cref="IFormattable" />, which is what this method has always done for one.
    /// </remarks>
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
    ///     Read the canonical text of a tag value back as <paramref name="valueType" />, the inverse of
    ///     <see cref="Format" />.
    /// </summary>
    /// <param name="text">The stored text.</param>
    /// <param name="valueType">One of <see cref="SupportedValueTypes" />, or its nullable form.</param>
    /// <exception cref="FormatException">The text is not a value of that type in its canonical form.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="valueType" /> is not a supported tag value type.</exception>
    public static object Parse(string text, Type valueType)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(valueType);

        var type = Nullable.GetUnderlyingType(valueType) ?? valueType;
        if (!_supported.Contains(type))
        {
            throw new ArgumentOutOfRangeException(nameof(valueType),
                $"{type.FullNameInCode()} is not a supported tag value type. Supported: {SupportedTypeNames()}");
        }

        if (TryParseSupported(text, type, out var value))
        {
            return value;
        }

        throw new FormatException(
            $"'{text}' is not the canonical text of a {type.FullNameInCode()} tag value"
            + (type == typeof(DateOnly) ? $" ({DateOnlyFormat})" : ""));
    }

    /// <summary>
    ///     Read the canonical text of a tag value back as <paramref name="valueType" />, or answer false when the text
    ///     is not a value of that type in its canonical form or the type is not supported. What a store's keyset
    ///     paging uses to check an <c>After</c> value it was handed.
    /// </summary>
    public static bool TryParse(string? text, Type valueType, [NotNullWhen(true)] out object? value)
    {
        ArgumentNullException.ThrowIfNull(valueType);

        value = null;
        if (text == null) return false;

        var type = Nullable.GetUnderlyingType(valueType) ?? valueType;
        return _supported.Contains(type) && TryParseSupported(text, type, out value);
    }

    /// <summary>
    ///     The strong-typed tag wrapper shape of <paramref name="tagType" />, when it wraps a single value of one of
    ///     <see cref="SupportedValueTypes" />, so a tag such as <c>BookingDay(DateOnly)</c> can be read back and
    ///     unwrapped. Wider than a store's identity rule (<see cref="StrongTypedIdResolver.SupportedInnerTypes" />),
    ///     which a tag must not widen.
    /// </summary>
    public static bool TryResolveWrapper(Type tagType, [NotNullWhen(true)] out ValueTypeInfo? info)
    {
        return StrongTypedIdResolver.TryResolveWrapping(tagType, _supported, out info, StrongTypedIdStyle.AnyType);
    }

    internal static string SupportedTypeNames() => string.Join(", ", _supportedValueTypes.Select(x => x.Name));

    private static bool TryParseSupported(string text, Type type, [NotNullWhen(true)] out object? value)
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
            if (!DateOnly.TryParseExact(text, DateOnlyFormat, CultureInfo.InvariantCulture, DateTimeStyles.None,
                    out var d))
            {
                return false;
            }

            value = d;
            return true;
        }

        return false;
    }
}
