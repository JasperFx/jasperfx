using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace JasperFx.Events.EventModeling;

/// <summary>
/// Reads Event Model labels: the text a canvas shows for a type or a field, in the domain's own language, when the
/// code is written in another one. Declared with <see cref="EventModelLabelAttribute" />.
/// </summary>
/// <remarks>
/// <para>
/// Matches the attribute by name, in any namespace, so a project that references no JasperFx can declare its own. The
/// label is the constructor argument for the parameter named <c>label</c>; without one, the constructor's only string
/// argument; else a named argument called <c>Label</c>. A constructor taking two strings and no <c>label</c>, such as
/// <c>(culture, text)</c>, gives no label from its arguments. The label is trimmed, and an attribute without text is
/// no label.
/// </para>
/// <para>
/// Reads attribute data rather than attribute instances, so a same-named attribute is never constructed. A label names
/// the member it is written on: a type's label is not inherited by derived types, and a closed generic type shares the
/// label of its definition. Reading never throws: a label is cosmetic, and a type whose attributes can't be read has
/// none.
/// </para>
/// </remarks>
public static class EventModelLabels
{
    /// <summary>The attribute's class name, matched in any namespace.</summary>
    public const string AttributeName = nameof(EventModelLabelAttribute);

    /// <summary>The named argument a same-named attribute may carry its label in.</summary>
    public const string LabelArgument = "Label";

    /// <summary>The constructor parameter a same-named attribute takes its label in, when it takes more than one string.</summary>
    public const string LabelParameter = "label";

    // Weakly keyed, so a collectible assembly's types can still be unloaded
    private static readonly ConditionalWeakTable<Type, StrongBox<string?>> _types = new();

    private static readonly ConditionalWeakTable<Type, StrongBox<IReadOnlyDictionary<string, string>?>> _members = new();

    /// <summary>The label of <paramref name="type" />, or null when it has none.</summary>
    public static string? Of(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return _types.GetValue(type, static t => new StrongBox<string?>(read(t))).Value;
    }

    /// <summary>
    /// The labels of an enum's members, by member name, or null when <paramref name="type" /> is no enum or none of its
    /// members carries a label (jasperfx#1369). What a specification body shows for an enum value instead of the code's
    /// name. A label on a member names that member only, as on a type.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? OfMembers(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!type.IsEnum) return null;

        return _members.GetValue(type, static t => new StrongBox<IReadOnlyDictionary<string, string>?>(readMembers(t))).Value;
    }

    /// <summary>
    /// The label of a property, a field or a type, or null when it has none. A positional record parameter carries its
    /// own: read it with <see cref="Of(ParameterInfo)" />.
    /// </summary>
    public static string? Of(MemberInfo member)
    {
        ArgumentNullException.ThrowIfNull(member);
        return member is Type type ? Of(type) : read(member);
    }

    /// <summary>The label of a parameter, such as a positional record parameter, or null when it has none.</summary>
    public static string? Of(ParameterInfo parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);

        try
        {
            return Of(parameter.GetCustomAttributesData());
        }
        catch (Exception)
        {
            // Cosmetic: a parameter whose attributes can't be read has no label, and describing the model goes on
            return null;
        }
    }

    /// <summary>The label among <paramref name="attributes" />, or null when none of them is a label with text.</summary>
    public static string? Of(IEnumerable<CustomAttributeData> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);

        foreach (var attribute in attributes)
        {
            if (!string.Equals(attribute.AttributeType.Name, AttributeName, StringComparison.Ordinal)) continue;

            var text = textOf(attribute);
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }

        return null;
    }

    /// <summary>
    /// Whether a label claimed on <paramref name="candidate"/> beats a different one on <paramref name="current"/>
    /// for the same type or field. A declared label wins, because a person wrote it for the people who read the
    /// model; between two other rungs the higher one wins, as for every claim; a tie keeps the current, so the
    /// first label wins as the first claim does.
    /// </summary>
    internal static bool WinsOver(EventModelProvenance candidate, EventModelProvenance current)
    {
        if (candidate == current) return false;
        if (candidate == EventModelProvenance.Declared) return true;
        if (current == EventModelProvenance.Declared) return false;
        return candidate.Outranks(current);
    }

    /// <summary>A label as a claim shows it: in quotes, since a label is free text and may hold spaces.</summary>
    internal static string Quoted(string label) => $"\"{label}\"";

    private static string? textOf(CustomAttributeData attribute)
    {
        if (constructorTextOf(attribute) is { } fromConstructor) return fromConstructor;

        foreach (var named in attribute.NamedArguments)
        {
            if (string.Equals(named.MemberName, LabelArgument, StringComparison.Ordinal) &&
                named.TypedValue.Value is string text)
            {
                return text;
            }
        }

        return null;
    }

    // The constructor argument for the parameter named label, else the only string argument there is. A home-made
    // attribute taking (culture, label) must not have its culture read as the label.
    private static string? constructorTextOf(CustomAttributeData attribute)
    {
        var arguments = attribute.ConstructorArguments;
        if (arguments.Count == 0) return null;

        var parameters = attribute.Constructor.GetParameters();
        for (var i = 0; i < parameters.Length && i < arguments.Count; i++)
        {
            if (string.Equals(parameters[i].Name, LabelParameter, StringComparison.OrdinalIgnoreCase))
            {
                return arguments[i].Value as string;
            }
        }

        string? single = null;
        foreach (var argument in arguments)
        {
            if (argument.ArgumentType != typeof(string)) continue;
            if (single is not null) return null;
            single = argument.Value as string ?? string.Empty;
        }

        return single;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Labels are cosmetic. An enum member the trimmer removed has no name to show either, and one " +
                        "whose attributes were removed shows its code name, as an unlabelled member does.")]
    private static IReadOnlyDictionary<string, string>? readMembers(Type type)
    {
        try
        {
            Dictionary<string, string>? labels = null;
            foreach (var member in type.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (read(member) is { } label) (labels ??= new Dictionary<string, string>(StringComparer.Ordinal))[member.Name] = label;
            }

            return labels;
        }
        catch (Exception)
        {
            // Cosmetic, like every other label: an enum whose members can't be read has none
            return null;
        }
    }

    private static string? read(MemberInfo member)
    {
        try
        {
            return Of(member.GetCustomAttributesData());
        }
        catch (Exception)
        {
            // Cosmetic: a member whose attributes can't be read (an attribute type that won't load, say) has no label,
            // and describing the model goes on
            return null;
        }
    }
}
