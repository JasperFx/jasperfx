using System.Text.Json.Serialization;
using JasperFx.Events.EventModeling;

namespace JasperFx.Descriptors;

/// <summary>
/// Just a DTO that represents a .NET Type. This is strictly used in diagnostics
/// </summary>
/// <param name="Name"></param>
/// <param name="FullName"></param>
/// <param name="AssemblyName"></param>
public record TypeDescriptor(string Name, string FullName, string AssemblyName)
{
    // FullName is null for open generics' type parameters; fall back to Name
    // rather than poisoning a diagnostics DTO with a null FullName
    public static TypeDescriptor For(Type type) =>
        new TypeDescriptor(type.Name, type.FullName ?? type.Name, type.Assembly.GetName().Name ?? string.Empty)
        {
            Label = EventModelLabels.Of(type),
            MemberLabels = EventModelLabels.OfMembers(type)
        };

    /// <summary>
    /// The text an Event Model shows for this type, in the domain's own language, when the code is written in another
    /// one: <c>[EventModelLabel("Schaden gemeldet")]</c>. Null when the type has none.
    /// </summary>
    /// <remarks>
    /// Display only, so it takes no part in equality: two descriptors of one type are equal whatever their labels, and
    /// everything that joins on a type (merges, element ids, links) keeps joining on its names. Written only when set,
    /// so an unlabelled descriptor goes on the wire as it always has.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; init; }

    /// <summary>
    /// For an enum, the labels of its members by member name: <c>[EventModelLabel("Offen")] Open</c> gives
    /// <c>{ "Open": "Offen" }</c>. A specification body shows an enum value by its member's label. Null when the type
    /// is no enum or none of its members has a label (jasperfx#1369).
    /// </summary>
    /// <remarks>
    /// Display only, like <see cref="Label" />: no part of equality, and written only when set, so a descriptor without
    /// member labels goes on the wire as it always has.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? MemberLabels { get; init; }

    /// <summary>Equal when the names are: the <see cref="Label" /> and <see cref="MemberLabels" /> are display only.</summary>
    public virtual bool Equals(TypeDescriptor? other)
    {
        if (ReferenceEquals(this, other)) return true;

        return other is not null
               && EqualityContract == other.EqualityContract
               && string.Equals(Name, other.Name, StringComparison.Ordinal)
               && string.Equals(FullName, other.FullName, StringComparison.Ordinal)
               && string.Equals(AssemblyName, other.AssemblyName, StringComparison.Ordinal);
    }

    /// <summary>Hashes the names only, like <see cref="Equals(TypeDescriptor)" />.</summary>
    public override int GetHashCode()
    {
        return HashCode.Combine(EqualityContract, Name, FullName, AssemblyName);
    }

    public override string ToString()
    {
        return FullName;
    }
}
