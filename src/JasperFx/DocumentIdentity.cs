using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.Core;
using JasperFx.Core.Reflection;

namespace JasperFx;

/// <summary>
/// Side-effect-free document ID-resolution convention shared by the Critter Stack stores.
/// Resolves the identity member of a document type via the same attribute-then-convention
/// intent both stores used: <see cref="IdentityAttribute"/> first, then a case-insensitive
/// "Id" member.
/// </summary>
/// <remarks>
/// Lifted from Marten's <c>DocumentMapping.FindIdMember</c> and Polecat's
/// <c>DocumentMapping.FindIdProperty</c>. The shared helper returns <see cref="MemberInfo"/>
/// (Marten supports fields; Polecat was property-only — fields are a strict superset and
/// harmless) and is deliberately free of provider side effects: it does <b>not</b> register
/// Postgres provider mappings or run strong-typed-id detection. Each store keeps that
/// provider-coupled value-type registration on its own side and can supply its richer
/// candidate-type predicate via the <see cref="FindIdMember(Type, Func{Type, bool})"/>
/// overload to preserve its exact resolution behavior. Part of the Critter Stack 2026 dedupe
/// pillar (<see href="https://github.com/JasperFx/jasperfx/issues/214">#214</see>) — see
/// <see href="https://github.com/JasperFx/jasperfx/issues/335">#335</see>.
/// </remarks>
public static class DocumentIdentity
{
    /// <summary>
    /// The canonical scalar identity types the stores accept: <see cref="int"/>,
    /// <see cref="Guid"/>, <see cref="long"/>, <see cref="string"/> and, since 3.32.0,
    /// <see cref="DateOnly"/> (jasperfx#1453). Stores that also accept strong-typed ids layer
    /// that on top via their own predicate — this set is the provider-agnostic core.
    /// </summary>
    /// <remarks>
    /// A <see cref="DateOnly"/> identity is always <em>assigned</em>: no store generates one, and
    /// <c>default(DateOnly)</c> (0001-01-01) should be refused as "not assigned", the way an empty
    /// string is. Its text form is <see cref="FormatId"/>'s <c>yyyy-MM-dd</c>.
    /// </remarks>
    public static readonly Type[] ValidIdTypes = [typeof(int), typeof(Guid), typeof(long), typeof(string), typeof(DateOnly)];

    /// <summary>
    /// The text form of a <see cref="DateOnly"/> identity: <c>yyyy-MM-dd</c>, always under the
    /// invariant culture and the Gregorian calendar.
    /// </summary>
    public const string DateOnlyFormat = InvariantValueText.DateOnlyFormat;

    /// <summary>
    /// jasperfx#1453: the canonical, culture-independent text of a document identity, for anywhere an id has to be
    /// text -- a route segment, a diagnostics or CritterWatch document key, a log line, an identity-map key built from
    /// text. A <see cref="DateOnly"/> is <c>yyyy-MM-dd</c>, a <see cref="Guid"/> is lowercase and hyphenated, numbers
    /// are invariant. A strong-typed identifier is written as the value it wraps.
    /// </summary>
    /// <param name="id">A raw identity, or a strong-typed identifier around one.</param>
    public static string FormatId(object id)
    {
        ArgumentNullException.ThrowIfNull(id);

        var type = id.GetType();
        if (!isRawIdType(type) && StrongTypedIdResolver.TryResolve(type, out var info, StrongTypedIdStyle.AnyType))
        {
            return InvariantValueText.Format(StrongTypedIdResolver.Unwrap(info, id));
        }

        return InvariantValueText.Format(id);
    }

    /// <summary>
    /// Read <see cref="FormatId"/>'s text back as an identity of <paramref name="idType"/>, which may be a raw
    /// identity type (or its nullable form) or a strong-typed identifier around one. Only the canonical text is
    /// accepted: a <see cref="DateOnly"/> must be <c>yyyy-MM-dd</c>, so <c>12/01/2026</c> is refused rather than read
    /// in whatever order the current culture uses.
    /// </summary>
    /// <exception cref="FormatException">The text is not the canonical text of an identity of that type.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="idType"/> is not an identity type.</exception>
    public static object ParseId(string text, Type idType)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(idType);

        var type = Nullable.GetUnderlyingType(idType) ?? idType;
        if (!isRawIdType(type) && !StrongTypedIdResolver.TryResolve(type, out _, StrongTypedIdStyle.AnyType))
        {
            throw new ArgumentOutOfRangeException(nameof(idType),
                $"{type.FullNameInCode()} is not an identity type: use int, long, Guid, string, DateOnly or a strong-typed identifier around one");
        }

        if (TryParseId(text, idType, out var id)) return id;

        throw new FormatException(
            $"'{text}' is not the canonical text of a {type.FullNameInCode()} identity"
            + (StrongTypedIdResolver.StoredTypeFor(type, StrongTypedIdStyle.AnyType) == typeof(DateOnly) ? $" ({DateOnlyFormat})" : ""));
    }

    /// <summary>
    /// Read <see cref="FormatId"/>'s text back as an identity of <paramref name="idType"/>, or answer false when the text
    /// isn't canonical or the type isn't an identity type. See <see cref="ParseId"/>.
    /// </summary>
    public static bool TryParseId(string? text, Type idType, [NotNullWhen(true)] out object? id)
    {
        ArgumentNullException.ThrowIfNull(idType);

        id = null;
        if (text == null) return false;

        var type = Nullable.GetUnderlyingType(idType) ?? idType;
        if (isRawIdType(type))
        {
            return InvariantValueText.TryParse(text, type, out id);
        }

        if (!StrongTypedIdResolver.TryResolve(type, out var info, StrongTypedIdStyle.AnyType)) return false;
        if (!InvariantValueText.TryParse(text, info.SimpleType, out var inner)) return false;

        id = StrongTypedIdResolver.Wrap(info, inner);
        return true;
    }

    private static bool isRawIdType(Type type) => Array.IndexOf(ValidIdTypes, type) >= 0;

    /// <summary>
    /// Resolve the identity member of <paramref name="documentType"/> using the canonical
    /// <see cref="ValidIdTypes"/> as the candidate-type filter. Side-effect-free.
    /// </summary>
    /// <returns>The identity member, or <c>null</c> if none is found.</returns>
    public static MemberInfo? FindIdMember(Type documentType)
        => FindIdMember(documentType, t => ValidIdTypes.Contains(t));

    /// <summary>
    /// Resolve the identity member of <paramref name="documentType"/>, using the supplied
    /// <paramref name="isValidIdType"/> predicate to decide which member types are eligible.
    /// Stores pass their own predicate (which may recognize strong-typed ids) to preserve
    /// their exact resolution behavior while keeping this traversal side-effect-free.
    /// </summary>
    /// <remarks>
    /// Resolution order (Marten's superset): <see cref="IdentityAttribute"/> on a property,
    /// then on a field, then a case-insensitive "id" property, then an "id" field.
    /// </remarks>
    /// <returns>The identity member, or <c>null</c> if none is found.</returns>
    // jasperfx#1417: suppressed rather than annotated. A [DynamicallyAccessedMembers] on documentType would push the
    // requirement onto every store's DocumentMapping, which receives document types as plain Type values from
    // registration. The member this looks for is the one the store's own (pre-generated) code reads and writes for
    // every document, so a trimmed application keeps it; a type whose identity member really was removed resolves to
    // null, which each store already reports as a document type without a usable identity rather than misbehaving.
    [UnconditionalSuppressMessage("Trimming", "IL2070:DynamicallyAccessedMembers",
        Justification = "Identity resolution over a registered document type; the identity member is kept by the store's own code that reads and writes it, and a missing one resolves to null, which the store refuses by name. See the comment above.")]
    public static MemberInfo? FindIdMember(Type documentType, Func<Type, bool> isValidIdType)
    {
        ArgumentNullException.ThrowIfNull(documentType);
        ArgumentNullException.ThrowIfNull(isValidIdType);

        var candidateProperties = GetProperties(documentType)
            .Where(p => isValidIdType(p.PropertyType))
            .ToArray();

        var candidateFields = documentType.GetFields()
            .Where(f => isValidIdType(f.FieldType))
            .ToArray();

        return candidateProperties.FirstOrDefault(x => x.HasAttribute<IdentityAttribute>())
               ?? candidateFields.FirstOrDefault(x => x.HasAttribute<IdentityAttribute>())
               ?? (MemberInfo?)candidateProperties.FirstOrDefault(x => x.Name.Equals("id", StringComparison.OrdinalIgnoreCase))
               ?? candidateFields.FirstOrDefault(x => x.Name.Equals("id", StringComparison.OrdinalIgnoreCase));
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070:DynamicallyAccessedMembers",
        Justification = "Only called from FindIdMember, for the document type it was given; see the justification there.")]
    private static PropertyInfo[] GetProperties(Type type)
    {
        return type.GetTypeInfo().IsInterface
            ? new[] { type }
                .Concat(type.GetInterfaces())
                .SelectMany(i => i.GetProperties())
                .ToArray()
            : type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .OrderByDescending(x => x.DeclaringType == type)
                .ToArray();
    }
}
