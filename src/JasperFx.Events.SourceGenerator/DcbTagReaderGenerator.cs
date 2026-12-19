using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace JasperFx.Events.SourceGenerator;

/// <summary>
/// Emits the readers for <c>[DcbTag]</c> event members (jasperfx#1342), so an event's DCB tags are read without
/// reflection, which keeps the attribute trim- and Native AOT-safe, the way <c>RegisterTagType&lt;TTag, TInner&gt;</c>
/// keeps tag type registration safe.
/// </summary>
/// <remarks>
/// <para>
/// One file per compilation, <c>JasperFxDcbTagReaders.g.cs</c>: a module initializer that tells
/// <c>JasperFx.Events.Tags.DcbTagMembers</c> the generator ran over this assembly, then registers a reader for every
/// <c>[DcbTag]</c> member of every type it can name. The first call is emitted even when no type has a
/// <c>[DcbTag]</c> member, because it is what lets the runtime skip reflecting over this assembly's event types.
/// </para>
/// <para>
/// A type the generator cannot name -- generic, file-local, or nested inside a private or protected type -- gets no
/// reader, and the runtime reads it by reflection instead, following the same rule
/// (<c>DcbTagMembers.GeneratorCouldName</c>). A member it cannot read -- static, private, protected, without a getter,
/// or of a type this assembly cannot name -- is JFXEVT019, the same refusal the runtime makes.
/// </para>
/// <para>
/// The generated class is named after the assembly (<c>JasperFx.Generated.JasperFxDcbTagReaders_My_App</c> for
/// <c>My.App</c>), because every assembly referencing JasperFx.Events gets one: an assembly that can see another's
/// internals through <c>InternalsVisibleTo</c> would otherwise import a second type of the same name and fail with
/// CS0436 (jasperfx#1348).
/// </para>
/// <para>
/// Gated on the compilation seeing both <c>DcbTagMembers</c> (an older JasperFx.Events has none) and
/// <c>ModuleInitializerAttribute</c> (absent on netstandard2.0); without either nothing is emitted, and the runtime
/// falls back to reflection.
/// </para>
/// </remarks>
[Generator]
public sealed class DcbTagReaderGenerator : IIncrementalGenerator
{
    internal const string AttributeMetadataName = "JasperFx.Events.DcbTagAttribute";
    internal const string MembersMetadataName = "JasperFx.Events.Tags.DcbTagMembers";
    internal const string FileName = "JasperFxDcbTagReaders.g.cs";
    internal const string ClassNamePrefix = "JasperFxDcbTagReaders";
    internal const string RegisterTagTypeMethodName = "RegisterTagType";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var types = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) => IsCandidate(node),
                transform: static (ctx, ct) => Analyze(ctx, ct))
            .Where(static x => x != null)
            .Collect();

        // The generated class's name when the compilation can register readers, otherwise null, and whether the
        // JasperFx.Events it references has the tag type catalog (jasperfx#1451)
        var className = context.CompilationProvider.Select(static (compilation, _) =>
        {
            var members = compilation.GetTypeByMetadataName(MembersMetadataName);
            if (members == null
                || compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.ModuleInitializerAttribute") == null)
            {
                return null;
            }

            var catalog = members.GetMembers(RegisterTagTypeMethodName).OfType<IMethodSymbol>().Any(x => x.TypeParameters.Length == 2);
            return new EmitTarget(ClassNameFor(compilation.AssemblyName), catalog);
        });

        context.RegisterSourceOutput(types.Combine(className), static (spc, pair) =>
        {
            var all = pair.Left;

            // Reported whether or not anything can be emitted: the runtime refuses the same members
            foreach (var diagnostic in all.SelectMany(x => x!.Diagnostics).Distinct())
            {
                spc.ReportDiagnostic(diagnostic);
            }

            if (pair.Right == null) return;

            spc.AddSource(FileName, Emit(all!, pair.Right.ClassName, pair.Right.CatalogTagTypes));
        });
    }

    /// <summary>
    /// The generated class's name in <paramref name="assemblyName" />: unique per assembly, so two assemblies where one
    /// sees the other's internals do not both declare <c>JasperFx.Generated.JasperFxDcbTagReaders</c> (CS0436,
    /// jasperfx#1348). Every character that cannot be part of a C# identifier becomes an underscore.
    /// </summary>
    internal static string ClassNameFor(string? assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName)) return ClassNamePrefix;

        var sb = new StringBuilder(ClassNamePrefix.Length + 1 + assemblyName!.Length);
        sb.Append(ClassNamePrefix).Append('_');
        foreach (var c in assemblyName)
        {
            sb.Append(SyntaxFacts.IsIdentifierPartCharacter(c) ? c : '_');
        }

        return sb.ToString();
    }

    /// <summary>A type declaration with an attribute named like <c>DcbTag</c> on a member or a primary-constructor parameter.</summary>
    internal static bool IsCandidate(SyntaxNode node)
    {
        if (node is not TypeDeclarationSyntax type) return false;

        foreach (var member in type.Members)
        {
            if (member is PropertyDeclarationSyntax or FieldDeclarationSyntax && hasDcbTagName(member.AttributeLists))
            {
                return true;
            }
        }

        return type.ParameterList?.Parameters.Any(p => hasDcbTagName(p.AttributeLists)) == true;
    }

    private static bool hasDcbTagName(SyntaxList<AttributeListSyntax> lists)
    {
        foreach (var list in lists)
        {
            foreach (var attribute in list.Attributes)
            {
                var name = attribute.Name switch
                {
                    QualifiedNameSyntax q => q.Right.Identifier.ValueText,
                    AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
                    SimpleNameSyntax s => s.Identifier.ValueText,
                    _ => attribute.Name.ToString()
                };

                if (name is "DcbTag" or "DcbTagAttribute") return true;
            }
        }

        return false;
    }

    internal static DcbTagTypeInfo? Analyze(GeneratorSyntaxContext context, CancellationToken token)
    {
        if (context.SemanticModel.GetDeclaredSymbol(context.Node, token) is not INamedTypeSymbol type) return null;

        var attribute = context.SemanticModel.Compilation.GetTypeByMetadataName(AttributeMetadataName);
        if (attribute == null) return null;

        var members = new List<DcbTagMemberInfo>();
        var diagnostics = new List<Diagnostic>();
        var typeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var nameable = couldName(type);

        foreach (var member in type.GetMembers())
        {
            token.ThrowIfCancellationRequested();

            if (member is not (IPropertySymbol or IFieldSymbol)) continue;
            if (member.IsImplicitlyDeclared && member is IFieldSymbol) continue; // backing fields
            if (!member.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, attribute))) continue;

            // Only the declarations in this syntax node's own partial part, so a partial type is analyzed once per member
            if (!member.DeclaringSyntaxReferences.Any(r => isWithin(r, context.Node))) continue;

            var location = member.Locations.FirstOrDefault() ?? Location.None;
            var memberType = member is IPropertySymbol p ? p.Type : ((IFieldSymbol)member).Type;
            var problem = problemWith(member);

            // A type the generator cannot name is read by reflection, which can read a member of any type
            if (problem == null && nameable && !isNameable(memberType))
            {
                problem = "has a type this assembly cannot name";
            }

            if (problem != null)
            {
                diagnostics.Add(Diagnostic.Create(DiagnosticDescriptors.UnreadableDcbTagMember, location,
                    type.ToDisplayString(), member.Name, problem));
                continue;
            }

            var wrapper = nameable ? wrapperOf(memberType) : null;
            if (wrapper is { IsSupported: false })
            {
                diagnostics.Add(Diagnostic.Create(DiagnosticDescriptors.UnsupportedDcbTagValueType, location,
                    type.ToDisplayString(), member.Name, wrapper.Value.TagTypeDisplay, wrapper.Value.InnerTypeDisplay));
            }

            members.Add(new DcbTagMemberInfo(member.Name, tagTypeName(memberType),
                wrapper is { IsSupported: true } w ? w.InnerTypeName : null,
                wrapper is { IsSupported: true } v ? v.ValueMember : null));
        }

        if (members.Count == 0 && diagnostics.Count == 0) return null;

        return new DcbTagTypeInfo(typeName, nameable, members.ToImmutableArray(), diagnostics.ToImmutableArray());
    }

    private static bool isWithin(SyntaxReference reference, SyntaxNode node)
        => reference.SyntaxTree == node.SyntaxTree && node.Span.Contains(reference.Span);

    private static string? problemWith(ISymbol member)
    {
        if (member.IsStatic) return "is static";

        if (member is IPropertySymbol property)
        {
            if (property.IsIndexer) return "is an indexer";
            if (property.GetMethod == null) return "has no getter";
            if (!isAssemblyVisible(property.GetMethod.DeclaredAccessibility)) return "is not public or internal";
            return null;
        }

        return isAssemblyVisible(member.DeclaredAccessibility) ? null : "is not public or internal";
    }

    private static bool isAssemblyVisible(Accessibility accessibility)
        => accessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;

    /// <summary>
    /// Whether generated code at assembly level can cast to <paramref name="type" />. Mirrors the runtime's
    /// <c>DcbTagMembers.GeneratorCouldName</c>, so "registered nothing" only ever means "declares nothing".
    /// </summary>
    private static bool couldName(INamedTypeSymbol type)
    {
        for (var current = type; current != null; current = current.ContainingType)
        {
            if (current.IsGenericType || current.IsFileLocal) return false;
            if (!isAssemblyVisible(current.DeclaredAccessibility)) return false;
        }

        return true;
    }

    private static bool isNameable(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                return isNameable(array.ElementType);
            case INamedTypeSymbol named:
                if (named.IsFileLocal) return false;
                if (named.TypeArguments.Any(x => !isNameable(x))) return false;
                for (INamedTypeSymbol? current = named; current != null; current = current.ContainingType)
                {
                    if (!isAssemblyVisible(current.DeclaredAccessibility) && current.DeclaredAccessibility != Accessibility.NotApplicable)
                    {
                        return false;
                    }
                }

                return true;
            default:
                return type is not ITypeParameterSymbol;
        }
    }

    // The value types a DCB tag may hold, raw or wrapped; JasperFx.Events.Tags.TagValueCodec.SupportedValueTypes
    private static readonly string[] SupportedValueTypeNames =
    [
        "string", "global::System.Guid", "int", "long", "short", "global::System.DateOnly"
    ];

    /// <summary>
    /// jasperfx#1451: the tag type of a <c>[DcbTag]</c> member as a single-value wrapper, read the way the runtime's
    /// <c>ValueTypeInfo.ForType</c> reads it: exactly one public, readable instance property (a property named <c>Tag</c>
    /// aside), and a public constructor or static builder taking that property's type. Null when the tag type is a raw
    /// value, a framework type, or not a wrapper at all, which leaves it to the runtime as before.
    /// </summary>
    private static WrapperShape? wrapperOf(ITypeSymbol memberType)
    {
        if (memberType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            memberType = nullable.TypeArguments[0];
        }

        if (memberType is not INamedTypeSymbol tagType) return null;
        if (tagType.SpecialType != SpecialType.None || tagType.TypeKind == TypeKind.Enum || tagType.IsGenericType) return null;
        if (!isNameable(tagType)) return null;

        var ns = tagType.ContainingNamespace?.ToDisplayString() ?? "";
        if (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal)) return null;

        var properties = new List<IPropertySymbol>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var current = tagType; current != null && current.SpecialType == SpecialType.None; current = current.BaseType)
        {
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsStatic || property.IsIndexer || property.DeclaredAccessibility != Accessibility.Public) continue;
                if (property.Name == "Tag") continue;
                if (names.Add(property.Name)) properties.Add(property);
            }
        }

        if (properties.Count != 1) return null;

        var value = properties[0];
        if (value.GetMethod is not { DeclaredAccessibility: Accessibility.Public }) return null;

        var inner = value.Type;
        var buildable = tagType.InstanceConstructors.Any(c => c.DeclaredAccessibility == Accessibility.Public
                                                             && c.Parameters.Length == 1
                                                             && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, inner))
                        || tagType.GetMembers().OfType<IMethodSymbol>().Any(m => m.IsStatic
                            && m.DeclaredAccessibility == Accessibility.Public
                            && m.MethodKind == MethodKind.Ordinary
                            && m.Parameters.Length == 1
                            && SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, inner));
        if (!buildable) return null;

        var innerName = inner.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
            .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        return new WrapperShape(tagType.ToDisplayString(), inner.ToDisplayString(), innerName, value.Name,
            SupportedValueTypeNames.Contains(innerName) && isNameable(inner));
    }

    private readonly struct WrapperShape
    {
        public WrapperShape(string tagTypeDisplay, string innerTypeDisplay, string innerTypeName, string valueMember, bool isSupported)
        {
            TagTypeDisplay = tagTypeDisplay;
            InnerTypeDisplay = innerTypeDisplay;
            InnerTypeName = innerTypeName;
            ValueMember = valueMember;
            IsSupported = isSupported;
        }

        public string TagTypeDisplay { get; }
        public string InnerTypeDisplay { get; }
        public string InnerTypeName { get; }
        public string ValueMember { get; }
        public bool IsSupported { get; }
    }

    private static string tagTypeName(ITypeSymbol memberType)
    {
        if (memberType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            memberType = nullable.TypeArguments[0];
        }

        return memberType.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
            .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    internal static string Emit(ImmutableArray<DcbTagTypeInfo?> types, string className, bool catalogTagTypes = true)
    {
        // A partial type is found once per declaration; its members are split between them
        var byType = types
            .Where(x => x != null && x.CouldName && x.Members.Length > 0)
            .GroupBy(x => x!.TypeName, StringComparer.Ordinal)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(g => (TypeName: g.Key, Members: g.SelectMany(x => x!.Members).Distinct().ToList()))
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// The readers for [DcbTag] event members, emitted by JasperFx.Events.SourceGenerator (jasperfx#1342), so");
        sb.AppendLine("// an event's DCB tags are read without reflection.");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("namespace JasperFx.Generated");
        sb.AppendLine("{");
        sb.AppendLine($"    internal static class {className}");
        sb.AppendLine("    {");
        // Runs when the module is initialized: eagerly at startup in a Native AOT image, and under the JIT whenever
        // DcbTagMembers forces it through RunModuleConstructor. CA2255 warns libraries off [ModuleInitializer];
        // registering is exactly what this is for.
        sb.AppendLine("#pragma warning disable CA2255");
        sb.AppendLine("        [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine("        internal static void Register()");
        sb.AppendLine("        {");
        sb.AppendLine($"            global::JasperFx.Events.Tags.DcbTagMembers.RegisterAssembly(typeof({className}).Assembly);");

        foreach (var (typeName, members) in byType)
        {
            sb.AppendLine();
            sb.AppendLine($"            global::JasperFx.Events.Tags.DcbTagMembers.Register(typeof({typeName}),");
            for (var i = 0; i < members.Count; i++)
            {
                var member = members[i];
                var separator = i == members.Count - 1 ? ");" : ",";
                sb.AppendLine(
                    $"                new global::JasperFx.Events.Tags.DcbTagMember(typeof({typeName}), \"{member.Name}\", typeof({member.TagTypeName}), e => (({typeName})e).{member.Name}){separator}");
            }
        }

        // jasperfx#1451: each wrapper tag type once, so AutoDiscoverTagTypes can register it without reflection
        var tagTypes = catalogTagTypes
            ? byType.SelectMany(x => x.Members)
                .Where(x => x.InnerTypeName != null && x.ValueMember != null)
                .GroupBy(x => x.TagTypeName, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderBy(x => x.TagTypeName, StringComparer.Ordinal)
                .ToList()
            : new List<DcbTagMemberInfo>();

        if (tagTypes.Count > 0) sb.AppendLine();

        foreach (var tag in tagTypes)
        {
            sb.AppendLine(
                $"            global::JasperFx.Events.Tags.DcbTagMembers.RegisterTagType<{tag.TagTypeName}, {tag.InnerTypeName}>(static x => x.{tag.ValueMember});");
        }

        sb.AppendLine("        }");
        sb.AppendLine("#pragma warning restore CA2255");
        sb.AppendLine("    }");
        sb.AppendLine("}");

        return sb.ToString();
    }
}

/// <summary>One <c>[DcbTag]</c> member: its name, and the fully qualified tag type its value is added as.</summary>
internal readonly struct DcbTagMemberInfo : IEquatable<DcbTagMemberInfo>
{
    public DcbTagMemberInfo(string name, string tagTypeName, string? innerTypeName = null, string? valueMember = null)
    {
        Name = name;
        TagTypeName = tagTypeName;
        InnerTypeName = innerTypeName;
        ValueMember = valueMember;
    }

    public string Name { get; }
    public string TagTypeName { get; }

    /// <summary>The supported value type the tag type wraps, when it is a wrapper the catalog can register (jasperfx#1451).</summary>
    public string? InnerTypeName { get; }

    /// <summary>The wrapper's value property, alongside <see cref="InnerTypeName" />.</summary>
    public string? ValueMember { get; }

    public bool Equals(DcbTagMemberInfo other)
        => string.Equals(Name, other.Name, StringComparison.Ordinal)
           && string.Equals(TagTypeName, other.TagTypeName, StringComparison.Ordinal)
           && string.Equals(InnerTypeName, other.InnerTypeName, StringComparison.Ordinal)
           && string.Equals(ValueMember, other.ValueMember, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is DcbTagMemberInfo other && Equals(other);

    public override int GetHashCode() => (Name.GetHashCode() * 397) ^ TagTypeName.GetHashCode();
}

/// <summary>The <c>[DcbTag]</c> members one type declaration carries, value-equatable for the incremental pipeline.</summary>
internal sealed class DcbTagTypeInfo : IEquatable<DcbTagTypeInfo>
{
    public DcbTagTypeInfo(string typeName, bool couldName, ImmutableArray<DcbTagMemberInfo> members,
        ImmutableArray<Diagnostic> diagnostics)
    {
        TypeName = typeName;
        CouldName = couldName;
        Members = members;
        Diagnostics = diagnostics;
    }

    public string TypeName { get; }
    public bool CouldName { get; }
    public ImmutableArray<DcbTagMemberInfo> Members { get; }
    public ImmutableArray<Diagnostic> Diagnostics { get; }

    public bool Equals(DcbTagTypeInfo? other)
        => other != null
           && string.Equals(TypeName, other.TypeName, StringComparison.Ordinal)
           && CouldName == other.CouldName
           && Members.SequenceEqual(other.Members)
           && Diagnostics.SequenceEqual(other.Diagnostics);

    public override bool Equals(object? obj) => Equals(obj as DcbTagTypeInfo);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(TypeName);
}

/// <summary>Where the readers go, and whether the referenced JasperFx.Events has the tag type catalog.</summary>
internal sealed class EmitTarget : IEquatable<EmitTarget>
{
    public EmitTarget(string className, bool catalogTagTypes)
    {
        ClassName = className;
        CatalogTagTypes = catalogTagTypes;
    }

    public string ClassName { get; }
    public bool CatalogTagTypes { get; }

    public bool Equals(EmitTarget? other)
        => other != null && string.Equals(ClassName, other.ClassName, StringComparison.Ordinal) && CatalogTagTypes == other.CatalogTagTypes;

    public override bool Equals(object? obj) => Equals(obj as EmitTarget);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(ClassName) ^ (CatalogTagTypes ? 1 : 0);
}
