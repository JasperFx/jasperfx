using System.Reflection;
using System.Text.RegularExpressions;

namespace JasperFx.Core.Reflection;

public static partial class TypeNameExtensions
{
    public static readonly Dictionary<Type, string> Aliases = new()
    {
        { typeof(int), "int" },
        { typeof(void), "void" },
        { typeof(string), "string" },
        { typeof(long), "long" },
        { typeof(double), "double" },
        { typeof(bool), "bool" },
        { typeof(object), "object" },
        { typeof(object[]), "object[]" }
    };

    /// <summary>
    ///     Derives the full type name *as it would appear in C# code*
    /// </summary>
    /// <param name="type"></param>
    /// <returns></returns>
    public static string FullNameInCode(this Type type)
    {
        if (Aliases.TryGetValue(type, out var code))
        {
            return code;
        }

        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            var cleanName = type.Name.Split('`').First();
            if (type.IsNested && type.DeclaringType?.IsGenericTypeDefinition == true)
            {
                cleanName = $"{type.ReflectedType!.NameInCode(type.GetGenericArguments())}.{cleanName}";
                return $"{type.Namespace}.{cleanName}";
            }

            var args = type.GetGenericArguments().Select(x => x.FullNameInCode()).Join(", ");

            if (type.IsNested)
            {
                return $"{type.ReflectedType!.FullNameInCode()}.{cleanName}<{args}>";
            }

            return $"{type.Namespace}.{cleanName}<{args}>";
        }

        if (type.IsOpenGeneric())
        {
            return type.Namespace + "." + type.NameInCode();
        }

        if (type.FullName == null)
        {
            return type.Name;
        }

        if (type.IsNested)
        {
            return $"{type.ReflectedType!.FullNameInCode()}.{type.Name}";
        }

        return type.FullName.Replace("+", ".");
    }

    /// <summary>
    ///     F# keyword aliases for the primitive .NET types, used by <see cref="FSharpName" />.
    ///     Note the deliberate differences from C#: <c>System.Double</c> is <c>float</c> in F#
    ///     (and <c>System.Single</c> is <c>float32</c>), and <c>System.Void</c> is <c>unit</c>.
    /// </summary>
    public static readonly Dictionary<Type, string> FSharpAliases = new()
    {
        { typeof(void), "unit" },
        { typeof(object), "obj" },
        { typeof(string), "string" },
        { typeof(bool), "bool" },
        { typeof(char), "char" },
        { typeof(byte), "byte" },
        { typeof(sbyte), "sbyte" },
        { typeof(short), "int16" },
        { typeof(ushort), "uint16" },
        { typeof(int), "int" },
        { typeof(uint), "uint32" },
        { typeof(long), "int64" },
        { typeof(ulong), "uint64" },
        { typeof(float), "float32" },
        { typeof(double), "float" },
        { typeof(decimal), "decimal" },
        { typeof(nint), "nativeint" },
        { typeof(nuint), "unativeint" }
    };

    /// <summary>
    ///     Returns true when <paramref name="type"/> is an F# record type, detected via
    ///     <c>Microsoft.FSharp.Core.CompilationMappingAttribute</c> with
    ///     <c>SourceConstructFlags.RecordType = 2</c>. F# record types require record-expression
    ///     construction syntax <c>{ Field = value; ... }</c> rather than positional constructor
    ///     syntax from F# code.
    /// </summary>
    public static bool IsFSharpRecord(this Type type)
        => type.FSharpSourceConstructFlags() == 2; // SourceConstructFlags.RecordType = 2

    /// <summary>
    ///     The <c>SourceConstructFlags</c> of the type's <c>Microsoft.FSharp.Core.CompilationMappingAttribute</c>, or 0
    ///     (<c>SourceConstructFlags.None</c>) when it has none.
    /// </summary>
    /// <remarks>
    ///     jasperfx#1417: read from the attribute's constructor argument through <see cref="CustomAttributeData" />,
    ///     because JasperFx does not reference FSharp.Core. Reading the attribute instance's own
    ///     <c>SourceConstructFlags</c> property by name, as this used to, needs that property's metadata, which the
    ///     trimmer cannot know to keep (IL2075). Every <c>CompilationMappingAttribute</c> constructor that carries
    ///     flags takes them first; the one that does not starts with a resource name, which reads as None.
    /// </remarks>
    internal static int FSharpSourceConstructFlags(this Type? type)
    {
        if (type == null) return 0;

        foreach (var attribute in type.GetCustomAttributesData())
        {
            if (attribute.AttributeType.FullName != "Microsoft.FSharp.Core.CompilationMappingAttribute") continue;

            return attribute.ConstructorArguments.Count > 0
                   && attribute.ConstructorArguments[0].Value is { } value
                   && value is not string
                ? Convert.ToInt32(value)
                : 0;
        }

        return 0;
    }

    /// <summary>
    ///     EXPERIMENTAL. Derives the full type name *as it would appear in F# code*. Handles the
    ///     primitive aliases (see <see cref="FSharpAliases" />), arrays, and closed generic types.
    ///     Throws <see cref="NotSupportedException" /> on cases the F# code generator does not yet
    ///     handle (open generics, generic parameters, by-ref/pointer types, and tuple types) so
    ///     unsupported shapes fail loudly rather than emitting invalid F#.
    /// </summary>
    public static string FSharpName(this Type type)
    {
        if (FSharpAliases.TryGetValue(type, out var alias))
        {
            return alias;
        }

        if (type.IsByRef || type.IsPointer || type.IsGenericParameter)
        {
            throw new NotSupportedException(
                $"F# code generation does not yet support the type '{type}'.");
        }

        if (type.IsArray)
        {
            return $"{type.GetElementType()!.FSharpName()}[]";
        }

        if (type.IsGenericType)
        {
            if (type.IsGenericTypeDefinition)
            {
                throw new NotSupportedException(
                    $"F# code generation does not support the open generic type '{type}'.");
            }

            var definition = type.GetGenericTypeDefinition();
            if (definition.FullName != null &&
                (definition.FullName.StartsWith("System.ValueTuple") ||
                 definition.FullName.StartsWith("System.Tuple")))
            {
                throw new NotSupportedException(
                    $"F# code generation does not yet support the tuple type '{type}'.");
            }

            // F# list type: Microsoft.FSharp.Collections.FSharpList<T> → "T list" in F# source
            if (definition.FullName == "Microsoft.FSharp.Collections.FSharpList`1")
            {
                var elementArg = type.GetGenericArguments()[0].FSharpName();
                return $"{elementArg} list";
            }

            var cleanName = type.Name.Split('`').First();
            var args = type.GetGenericArguments().Select(x => x.FSharpName()).Join(", ");

            if (type.IsNested)
            {
                return $"{type.ReflectedType!.FSharpName()}.{cleanName}<{args}>";
            }

            return $"{type.Namespace}.{cleanName}<{args}>";
        }

        // Non-generic, non-primitive: the fully-qualified C# name is also valid F#.
        return type.FullNameInCode();
    }

    /// <summary>
    ///     Derives the type name *as it would appear in C# code*
    /// </summary>
    /// <param name="type"></param>
    /// <returns></returns>
    public static string NameInCode(this Type type)
    {
        if (Aliases.TryGetValue(type, out var code))
        {
            return code;
        }

        if (type.IsGenericType)
        {
            if (type.IsGenericTypeDefinition)
            {
                var parts = type.Name.Split('`');
                ;
                var cleanName = parts.First().Replace("+", ".");

                var hasArgs = parts.Length > 1;
                if (hasArgs)
                {
                    var numberOfArgs = int.Parse(parts[1]) - 1;
                    cleanName = $"{cleanName}<{"".PadLeft(numberOfArgs, ',')}>";
                }

                if (type.IsNested)
                {
                    cleanName = $"{type.ReflectedType!.NameInCode()}.{cleanName}";
                }

                return cleanName;
            }
            else
            {
                var cleanName = type.Name.Split('`').First().Replace("+", ".");
                if (type.IsNested)
                {
                    cleanName = $"{type.ReflectedType!.NameInCode()}.{cleanName}";
                }

                var args = type.GetGenericArguments().Select(x => x.FullNameInCode()).Join(", ");

                return $"{cleanName}<{args}>";
            }
        }

        if (type.MemberType == MemberTypes.NestedType)
        {
            return $"{type.ReflectedType!.NameInCode()}.{type.Name}";
        }

        return type.Name.Replace("+", ".").Replace("`", "_");
    }

    /// <summary>
    ///     Derives the type name *as it would appear in C# code* for a type with generic parameters
    /// </summary>
    /// <param name="type"></param>
    /// <param name="genericParameterTypes"></param>
    /// <returns></returns>
    public static string NameInCode(this Type type, Type[] genericParameterTypes)
    {
        var cleanName = type.Name.Split('`').First().Replace("+", ".");
        var args = genericParameterTypes.Select(x => x.FullNameInCode()).Join(", ");
        return $"{cleanName}<{args}>";
    }

    public static string ShortNameInCode(this Type type)
    {
        if (Aliases.TryGetValue(type, out var code))
        {
            return code;
        }

        try
        {
            if (type.IsGenericType)
            {
                if (type.IsGenericTypeDefinition)
                {
                    var parts = type.Name.Split('`');

                    var cleanName = parts.First().Replace("+", ".");

                    var hasArgs = parts.Length > 1;
                    if (hasArgs)
                    {
                        var numberOfArgs = int.Parse(parts[1]) - 1;
                        cleanName = $"{cleanName}<{"".PadLeft(numberOfArgs, ',')}>";
                    }

                    if (type.IsNested)
                    {
                        cleanName = $"{type.ReflectedType!.NameInCode()}.{cleanName}";
                    }

                    return cleanName;
                }
                else
                {
                    var cleanName = type.Name.Split('`').First().Replace("+", ".");
                    if (type.IsNested)
                    {
                        cleanName = $"{type.ReflectedType!.NameInCode()}.{cleanName}";
                    }

                    var args = type.GetGenericArguments().Select(x => x.ShortNameInCode()).Join(", ");

                    return $"{cleanName}<{args}>";
                }
            }

            if (type.MemberType == MemberTypes.NestedType)
            {
                return $"{type.ReflectedType!.NameInCode()}.{type.Name}";
            }

            return type.Name.Replace("+", ".");
        }
        catch (Exception)
        {
            return type.Name;
        }
    }

    /// <summary>
    ///     Creates a deterministic class name for the supplied type
    ///     and suffix. Uses a hash of the type's full name to disambiguate
    ///     between derivations on the same original type name
    /// </summary>
    /// <param name="type"></param>
    /// <param name="suffix"></param>
    /// <returns></returns>
    public static string ToSuffixedTypeName(this Type type, string suffix)
    {
        var prefix = type.Name.Split('`').First();
        var hash = Math.Abs(type.FullNameInCode().GetStableHashCode());
        return $"{prefix}{suffix}{hash}".Replace("-", "");
    }
    
    public static string Sanitize(this string value)
    {
        return SanitizeRegex().Replace(value, "_").Replace(" ", "");
    }

    [GeneratedRegex(@"[\#\<\>\,\.\]\[\`\+\-]")]
    private static partial Regex SanitizeRegex();

    public static string ToTypeNamePart(this Type type)
    {
        if (type.IsGenericType)
        {
            return type.Name.Split('`').First() + "_of_" +
                   type.GetGenericArguments().Select(x => x.ToTypeNamePart()).Join("_");
        }

        return type.Name;
    }
}