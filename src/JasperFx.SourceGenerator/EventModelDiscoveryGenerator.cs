#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace JasperFx.SourceGenerator;

/// <summary>
/// Discovers <c>JasperFx.Events.EventModeling.EventModelDefinition</c> subclasses at compile time and
/// emits a per-assembly <c>JasperFx.Generated.DiscoveredEventModels.DefinitionTypes</c> manifest, so
/// <c>AddDiscoveredEventModels(assembly)</c> registers an app's definitions without listing each one and
/// without an <c>Assembly.ExportedTypes</c> scan (jasperfx#993).
/// </summary>
/// <remarks>
/// <para>
/// A definition qualifies when it is concrete, public all the way out (so nested inside public types is
/// fine), not generic, and has a public constructor. The constructor may take parameters: definitions are
/// built through <c>ActivatorUtilities</c>, so constructor-injected services are allowed. The manifest
/// roots each definition's public constructors with <c>[DynamicDependency]</c> so a trimmed app keeps
/// them.
/// </para>
/// <para>
/// Emitted whenever the compilation can see <c>EventModelDefinition</c> — an empty manifest included —
/// because an empty manifest is the evidence that the generator ran: without it, the runtime cannot tell
/// "no definitions here" from "never generated", and would fall back to the reflective scan.
/// </para>
/// <para>
/// <b>Field shapes</b> (jasperfx#1299). For every type a definition names through a type-first verb in its
/// <c>Configure</c> method — <c>Command&lt;T&gt;</c>, <c>Emits&lt;T&gt;</c>, <c>View&lt;T&gt;</c>, <c>Against&lt;T&gt;</c>
/// and the rest — the manifest also carries the type's fields as <c>TypeShapeDescriptor</c>s, under
/// <c>DiscoveredEventModels.Shapes</c> keyed by definition type. Read off the type's public properties and
/// fields with <c>typeof</c>, never reflection, so the console path stays AOT-clean. Flags come from
/// attributes only: <c>[Identity]</c> / <c>[Key]</c> (and the <c>Id</c> convention) for identity,
/// <c>[Generated]</c> / <c>[DatabaseGenerated]</c>, <c>[Pii]</c>, <c>[Required]</c> or <c>required</c> against
/// nullability for optional. Nothing is inferred from a method body.
/// </para>
/// <para>
/// <b>Labels.</b> An <c>[EventModelLabel]</c> on a property, a field or a record's positional parameter is
/// written into the manifest as the field's <c>Label</c>, the member's own before the parameter's. A type's label
/// comes with <c>TypeDescriptor.For</c>, except for a type the manifest names by name, which carries it in the
/// generated code. As at run time, any attribute class of that name counts, in any namespace.
/// </para>
/// <para>
/// <b>Projection shapes</b> (jasperfx#1371). The documents the assembly's aggregation projections and
/// self-aggregating types build, and the events their <c>Apply</c> / <c>Create</c> / <c>ShouldDelete</c> methods take,
/// go under <c>DiscoveredEventModels.ProjectionShapes</c>, written only when there is one. Read off the signatures,
/// never a method body; <c>JasperFx.Events.EventModeling.TypeShapes</c> reads them at run time.
/// </para>
/// </remarks>
[Generator]
public sealed class EventModelDiscoveryGenerator : IIncrementalGenerator
{
    private const string DefinitionMetadataName = "JasperFx.Events.EventModeling.EventModelDefinition";
    private const string ShapeMetadataName = "JasperFx.Events.EventModeling.TypeShapeDescriptor";
    private const string ModelingNamespace = "JasperFx.Events.EventModeling";
    private const string ModuleInitializerMetadataName = "System.Runtime.CompilerServices.ModuleInitializerAttribute";

    /// <summary>The fixed name of the manifest, which <c>AddDiscoveredEventModels</c> looks up by name.</summary>
    internal const string ManifestTypeName = "JasperFx.Generated.DiscoveredEventModels";

    /// <summary>
    /// Compiles the manifest's Native AOT roots out of the generated code. For the AOT smoke test's negative
    /// control only (src/JasperFx.EventModelAotSmoke), which has to prove that ILC trims the manifest without them.
    /// </summary>
    internal const string RootsDisabledSymbol = "JASPERFX_EVENT_MODEL_AOT_ROOTS_DISABLED";

    /// <summary>
    /// The type-first verbs whose type argument names a modelled element with fields worth describing. Handler
    /// types, projections, tags, specifications and identity types are deliberately left out: their members are
    /// services and plumbing, not information the model carries.
    /// </summary>
    private static readonly HashSet<string> ShapedVerbs = new(StringComparer.Ordinal)
    {
        "Command", "Against", "UsesAggregate", "StartsStream", "DeciderModel", "DcbModel", "Decides",
        "Emits", "Publishes", "On", "From", "Reads", "Produces", "View", "Query", "Automation",
        "Aggregate", "ForAggregate", "Shape", "TriggeredBy", "Describe", "AccumulatedFrom",
    };

    /// <summary>
    /// One qualifying definition: its fully qualified name, and the C# for its shapes. A struct with value
    /// equality so the incremental pipeline caches it; a record would need IsExternalInit on netstandard2.0.
    /// </summary>
    private readonly struct Candidate : IEquatable<Candidate>
    {
        public Candidate(string typeName, string shapesCode)
        {
            TypeName = typeName;
            ShapesCode = shapesCode;
        }

        public string TypeName { get; }
        public string ShapesCode { get; }

        public bool Equals(Candidate other)
            => string.Equals(TypeName, other.TypeName, StringComparison.Ordinal)
               && string.Equals(ShapesCode, other.ShapesCode, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is Candidate other && Equals(other);

        public override int GetHashCode() => unchecked(TypeName.GetHashCode() * 397 ^ ShapesCode.GetHashCode());
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var definitions = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) => node is ClassDeclarationSyntax cds
                                               && cds.BaseList != null
                                               && !cds.Modifiers.Any(SyntaxKind.AbstractKeyword)
                                               && !cds.Modifiers.Any(SyntaxKind.StaticKeyword),
                transform: static (ctx, ct) => AnalyzeClass(ctx, ct))
            .Where(static candidate => candidate.HasValue)
            .Collect();

        var available = context.CompilationProvider.Select(static (compilation, _) =>
            (definitions: compilation.GetTypeByMetadataName(DefinitionMetadataName) != null,
                shapes: compilation.GetTypeByMetadataName(ShapeMetadataName) != null));

        // jasperfx#1371. The documents the assembly's projections and self-aggregating types build, and the events
        // they apply, flattened to one entry per type so an edit to one projection leaves the others cached.
        var projectionShapes = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) => IsProjectionCandidate(node),
                transform: static (ctx, ct) => AnalyzeProjection(ctx, ct))
            .SelectMany(static (entries, _) => entries)
            .Collect();

        context.RegisterSourceOutput(definitions.Combine(projectionShapes).Combine(available),
            static (spc, pair) => Execute(spc, pair.Left.Left, pair.Left.Right, pair.Right.definitions, pair.Right.shapes));

        // jasperfx#1364. The Native AOT roots for the manifest: wherever the manifest is written, so an empty one
        // survives trimming too. Needs ModuleInitializerAttribute (absent on netstandard2.0) and the assembly's
        // name, which the string form of [DynamicDependency] names the manifest by.
        var roots = context.CompilationProvider.Select(static (compilation, _) =>
            compilation.GetTypeByMetadataName(DefinitionMetadataName) != null
            && compilation.GetTypeByMetadataName(ModuleInitializerMetadataName) != null
                ? compilation.AssemblyName
                : null);

        context.RegisterSourceOutput(roots, static (spc, assemblyName) => EmitRoots(spc, assemblyName));
    }

    private static Candidate? AnalyzeClass(GeneratorSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.SemanticModel.GetDeclaredSymbol((ClassDeclarationSyntax)ctx.Node, ct) is not INamedTypeSymbol symbol)
        {
            return null;
        }

        if (symbol.IsAbstract || symbol.IsStatic) return null;
        if (!DerivesFromDefinition(symbol)) return null;
        if (!IsPublicAndClosed(symbol)) return null;

        var hasPublicConstructor = symbol.InstanceConstructors.Any(c => c.DeclaredAccessibility == Accessibility.Public);
        if (!hasPublicConstructor) return null;

        var shapes = ctx.SemanticModel.Compilation.GetTypeByMetadataName(ShapeMetadataName) is null
            ? string.Empty
            : ShapesCodeFor((ClassDeclarationSyntax)ctx.Node, ctx.SemanticModel, ct);

        return new Candidate(symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), shapes);
    }

    private static bool DerivesFromDefinition(INamedTypeSymbol symbol)
    {
        for (var current = symbol.BaseType; current != null; current = current.BaseType)
        {
            if (current.ToDisplayString() == DefinitionMetadataName) return true;
        }

        return false;
    }

    /// <summary>
    /// Public at every level of nesting and generic at none — the only shape a registration from
    /// another assembly can name, and one <c>typeof</c> can close.
    /// </summary>
    private static bool IsPublicAndClosed(INamedTypeSymbol symbol)
    {
        for (var current = symbol; current != null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility != Accessibility.Public) return false;
            if (current.IsGenericType) return false;
        }

        return true;
    }

    // ------------------------------------------------------------------ field shapes (jasperfx#1299)

    /// <summary>
    /// The shapes of every type the definition's <c>Configure</c> names through a shaped verb, as the C# of a
    /// <c>TypeShapeDescriptor[]</c> initializer — or an empty string when it names none.
    /// </summary>
    private static string ShapesCodeFor(ClassDeclarationSyntax declaration, SemanticModel model, CancellationToken ct)
    {
        var types = new List<INamedTypeSymbol>();

        foreach (var method in declaration.Members.OfType<MethodDeclarationSyntax>())
        {
            if (method.Identifier.ValueText != "Configure") continue;

            foreach (var invocation in method.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                ct.ThrowIfCancellationRequested();

                var generic = invocation.Expression switch
                {
                    MemberAccessExpressionSyntax { Name: GenericNameSyntax g } => g,
                    GenericNameSyntax g => g,
                    _ => null,
                };
                if (generic is null || !ShapedVerbs.Contains(generic.Identifier.ValueText)) continue;

                if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol target
                    || target.ContainingType?.ContainingNamespace?.ToDisplayString() != ModelingNamespace)
                {
                    continue;
                }

                // Only the first type argument names an element: By<TCommand, TTag> names the command first, and
                // Tag<TTag, TInner> is not a shaped verb at all.
                var argument = generic.TypeArgumentList.Arguments.FirstOrDefault();
                if (argument is null) continue;

                if (model.GetTypeInfo(argument, ct).Type is not INamedTypeSymbol type) continue;
                if (!IsShapeable(type)) continue;
                if (types.Any(x => SymbolEqualityComparer.Default.Equals(x, type))) continue;

                types.Add(type);
            }
        }

        if (types.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        foreach (var type in types.OrderBy(x => x.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), StringComparer.Ordinal))
        {
            AppendShape(sb, type);
        }

        return sb.ToString();
    }

    /// <summary>
    /// A class, struct or record the manifest can name with <c>typeof</c>: closed, not a primitive, and
    /// accessible from the assembly's own code (public or internal at every level of nesting).
    /// </summary>
    private static bool IsShapeable(INamedTypeSymbol type)
    {
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct)) return false;
        if (type.SpecialType != SpecialType.None) return false;
        if (type.IsUnboundGenericType || type.IsAnonymousType) return false;
        if (ContainsTypeParameter(type)) return false;

        return IsAccessibleHere(type);
    }

    private static bool IsAccessibleHere(INamedTypeSymbol type)
    {
        for (var current = type; current != null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal)) return false;
        }

        return true;
    }

    private static bool ContainsTypeParameter(ITypeSymbol type) => type switch
    {
        ITypeParameterSymbol => true,
        IArrayTypeSymbol array => ContainsTypeParameter(array.ElementType),
        INamedTypeSymbol named => named.TypeArguments.Any(ContainsTypeParameter),
        _ => false,
    };

    private static void AppendShape(StringBuilder sb, INamedTypeSymbol type)
    {
        var typeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        sb.AppendLine("            new global::JasperFx.Events.EventModeling.TypeShapeDescriptor(");
        sb.AppendLine($"                global::JasperFx.Descriptors.TypeDescriptor.For(typeof({typeName})),");
        sb.AppendLine("                new global::JasperFx.Events.EventModeling.FieldDescriptor[]");
        sb.AppendLine("                {");

        foreach (var member in FieldsOf(type))
        {
            AppendField(sb, type, member);
        }

        sb.AppendLine("                })");
        sb.AppendLine("            { Provenance = global::JasperFx.Events.EventModeling.EventModelProvenance.Derived },");
    }

    /// <summary>
    /// The public instance properties (with a getter, not indexers) and public instance fields of the type
    /// and its base types, base first, in declaration order — the members a record's positional parameters
    /// become, and what reflection would see.
    /// </summary>
    private static IEnumerable<ISymbol> FieldsOf(INamedTypeSymbol type)
    {
        var chain = new List<INamedTypeSymbol>();
        for (var current = type; current != null && current.SpecialType == SpecialType.None; current = current.BaseType)
        {
            chain.Insert(0, current);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var level in chain)
        {
            foreach (var member in level.GetMembers())
            {
                if (member.IsStatic || member.IsImplicitlyDeclared || member.DeclaredAccessibility != Accessibility.Public) continue;

                switch (member)
                {
                    case IPropertySymbol { IsIndexer: false, GetMethod: not null } property when seen.Add(property.Name):
                        yield return property;
                        break;
                    case IFieldSymbol { IsConst: false } field when seen.Add(field.Name):
                        yield return field;
                        break;
                }
            }
        }
    }

    private static void AppendField(StringBuilder sb, INamedTypeSymbol owner, ISymbol member)
    {
        var memberType = member switch
        {
            IPropertySymbol p => p.Type,
            IFieldSymbol f => f.Type,
            _ => null,
        };
        if (memberType is null) return;

        var optional = memberType.NullableAnnotation == NullableAnnotation.Annotated;
        var type = memberType;

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            optional = true;
            type = nullable.TypeArguments[0];
        }

        var many = false;
        if (type is IArrayTypeSymbol array)
        {
            many = true;
            type = array.ElementType;
        }
        else if (type.SpecialType != SpecialType.System_String && ElementTypeOf(type) is { } element)
        {
            many = true;
            type = element;
        }

        // The attributes of a record's positional parameter land on the parameter unless targeted at the
        // property, so both places are read.
        var attributes = member.GetAttributes().ToList();
        var parameter = owner.InstanceConstructors
            .SelectMany(x => x.Parameters)
            .FirstOrDefault(x => string.Equals(x.Name, member.Name, StringComparison.Ordinal));
        if (parameter is not null) attributes.AddRange(parameter.GetAttributes());

        bool has(params string[] names) => attributes.Any(a => names.Contains(a.AttributeClass?.ToDisplayString()));

        var identity = has("JasperFx.IdentityAttribute", "System.ComponentModel.DataAnnotations.KeyAttribute")
                       || string.Equals(member.Name, "Id", StringComparison.OrdinalIgnoreCase);
        var generated = has("JasperFx.GeneratedAttribute", "System.ComponentModel.DataAnnotations.Schema.DatabaseGeneratedAttribute");
        var pii = has("JasperFx.PiiAttribute");
        var required = has("System.ComponentModel.DataAnnotations.RequiredAttribute")
                       || (member is IPropertySymbol { IsRequired: true })
                       || (member is IFieldSymbol { IsRequired: true });
        if (required) optional = false;

        // A property's own <summary>, else the <param> the record's doc comment wrote for its positional parameter.
        var description = SummaryOf(member) ?? (parameter is null ? null : ParamDocOf(owner, parameter.Name));

        // The member's attributes come first, so [property: EventModelLabel] wins over the parameter's, as at run time
        var label = LabelOf(attributes);

        sb.Append("                    new global::JasperFx.Events.EventModeling.FieldDescriptor(");
        sb.Append(Literal(member.Name));
        sb.Append(", ");
        sb.Append(TypeDescriptorCode(type));
        sb.Append(')');

        var initializers = new List<string>();
        if (many) initializers.Add("Cardinality = global::JasperFx.Events.EventModeling.FieldCardinality.Many");
        if (optional) initializers.Add("Optional = true");
        if (identity) initializers.Add("Identity = true");
        if (generated) initializers.Add("Generated = true");
        if (pii) initializers.Add("Pii = true");
        if (description is not null) initializers.Add($"Description = {Literal(description)}");
        if (label is not null) initializers.Add($"Label = {Literal(label)}");

        if (initializers.Count > 0)
        {
            sb.Append(" { ").Append(string.Join(", ", initializers)).Append(" }");
        }

        sb.AppendLine(",");
    }

    /// <summary>The <c>T</c> of an <c>IEnumerable&lt;T&gt;</c> the type is or implements, else null.</summary>
    private static ITypeSymbol? ElementTypeOf(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named) return null;

        foreach (var candidate in new[] { named }.Concat(named.AllInterfaces))
        {
            if (candidate.IsGenericType && candidate.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
            {
                return candidate.TypeArguments[0];
            }
        }

        return null;
    }

    /// <summary>
    /// <c>TypeDescriptor.For(typeof(X))</c> when <c>typeof</c> can name the type from this assembly, else a
    /// descriptor by name — the same marker a declaration leaves, so the merge still matches it by name. A type
    /// by name carries its <c>[EventModelLabel]</c> here, since <c>For</c> isn't there to read it.
    /// </summary>
    private static string TypeDescriptorCode(ITypeSymbol type)
    {
        var nameable = !ContainsTypeParameter(type)
                       && type is not IDynamicTypeSymbol
                       && type is not IPointerTypeSymbol
                       && (type is not INamedTypeSymbol named || (!named.IsAnonymousType && IsAccessibleHere(named)));

        if (nameable)
        {
            var display = type.WithNullableAnnotation(NullableAnnotation.None)
                .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            return $"global::JasperFx.Descriptors.TypeDescriptor.For(typeof({display}))";
        }

        var simple = type.Name;
        var full = type.ToDisplayString();
        var byName = $"new global::JasperFx.Descriptors.TypeDescriptor({Literal(simple)}, {Literal(full)}, \"\")";

        var initializers = new List<string>();
        if (LabelOf(type.GetAttributes()) is { } label) initializers.Add($"Label = {Literal(label)}");
        if (MemberLabelsCode(type) is { } members) initializers.Add($"MemberLabels = {members}");

        return initializers.Count == 0 ? byName : $"{byName} {{ {string.Join(", ", initializers)} }}";
    }

    /// <summary>
    /// For an enum, a dictionary of its members' <c>[EventModelLabel]</c>s by member name, as
    /// <c>TypeDescriptor.For</c> reads them at run time (jasperfx#1369); null for any other type or an enum without
    /// labelled members.
    /// </summary>
    private static string? MemberLabelsCode(ITypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Enum) return null;

        var entries = new List<string>();
        foreach (var member in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (!member.HasConstantValue) continue;
            if (LabelOf(member.GetAttributes()) is { } label) entries.Add($"[{Literal(member.Name)}] = {Literal(label)}");
        }

        return entries.Count == 0
            ? null
            : $"new global::System.Collections.Generic.Dictionary<string, string> {{ {string.Join(", ", entries)} }}";
    }

    /// <summary>
    /// The text of the first <c>[EventModelLabel]</c> among <paramref name="attributes"/>, trimmed, or null when none
    /// has text. Read as <c>EventModelLabels</c> reads it at run time: the attribute matched by class name in any
    /// namespace, so a domain project can declare its own; the label the constructor argument for the parameter named
    /// <c>label</c>, else the constructor's only string argument, else a named argument <c>Label</c>.
    /// </summary>
    private static string? LabelOf(IEnumerable<AttributeData> attributes)
    {
        foreach (var attribute in attributes)
        {
            if (!string.Equals(attribute.AttributeClass?.Name, LabelAttributeName, StringComparison.Ordinal)) continue;

            var text = ConstructorLabelOf(attribute)
                       ?? attribute.NamedArguments
                           .Where(x => string.Equals(x.Key, LabelArgument, StringComparison.Ordinal) && x.Value.Kind == TypedConstantKind.Primitive)
                           .Select(x => x.Value.Value)
                           .OfType<string>()
                           .FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(text)) return text!.Trim();
        }

        return null;
    }

    /// <summary>
    /// The constructor argument for the parameter named <c>label</c>, else the constructor's only string argument, or
    /// null. A home-made attribute taking <c>(culture, label)</c> must not have its culture read as the label.
    /// </summary>
    private static string? ConstructorLabelOf(AttributeData attribute)
    {
        var arguments = attribute.ConstructorArguments;
        if (arguments.IsDefaultOrEmpty) return null;

        var parameters = attribute.AttributeConstructor?.Parameters ?? ImmutableArray<IParameterSymbol>.Empty;
        for (var i = 0; i < parameters.Length && i < arguments.Length; i++)
        {
            if (string.Equals(parameters[i].Name, LabelParameter, StringComparison.OrdinalIgnoreCase))
            {
                return arguments[i].Kind == TypedConstantKind.Primitive ? arguments[i].Value as string : null;
            }
        }

        string? single = null;
        foreach (var argument in arguments)
        {
            if (argument.Kind != TypedConstantKind.Primitive || argument.Type?.SpecialType != SpecialType.System_String) continue;
            if (single is not null) return null;
            single = argument.Value as string ?? string.Empty;
        }

        return single;
    }

    private const string LabelAttributeName = "EventModelLabelAttribute";
    private const string LabelArgument = "Label";
    private const string LabelParameter = "label";

    /// <summary>The <c>&lt;summary&gt;</c> of a member's XML doc comment, whitespace collapsed, or null.</summary>
    private static string? SummaryOf(ISymbol symbol)
    {
        var xml = symbol.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml)) return null;

        try
        {
            var summary = XDocument.Parse(xml).Descendants("summary").FirstOrDefault()?.Value;
            if (string.IsNullOrWhiteSpace(summary)) return null;

            return string.Join(" ", summary!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The <c>&lt;param name="…"&gt;</c> of the type's XML doc comment for a positional parameter, or null.</summary>
    private static string? ParamDocOf(INamedTypeSymbol owner, string parameterName)
    {
        var xml = owner.GetDocumentationCommentXml();
        if (string.IsNullOrWhiteSpace(xml)) return null;

        try
        {
            var param = XDocument.Parse(xml).Descendants("param")
                .FirstOrDefault(x => string.Equals((string?)x.Attribute("name"), parameterName, StringComparison.Ordinal))?.Value;
            if (string.IsNullOrWhiteSpace(param)) return null;

            return string.Join(" ", param!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private const char LineSeparator = (char)0x2028;
    private const char ParagraphSeparator = (char)0x2029;

    /// <summary>
    /// A C# string literal for any text. Quotes, backslashes, control characters, the characters C# reads as a line
    /// break (U+2028, U+2029) and unpaired surrogates are escaped; every other character is kept as written, so a
    /// label in any language stays readable in the generated code.
    /// </summary>
    private static string Literal(string value)
    {
        var sb = new StringBuilder(value.Length + 2).Append('"');

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                    {
                        sb.Append(c).Append(value[++i]);
                    }
                    else if (char.IsControl(c) || c == LineSeparator || c == ParagraphSeparator || char.IsSurrogate(c))
                    {
                        sb.Append("\\u").Append(((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        return sb.Append('"').ToString();
    }

    // ------------------------------------------------------------------ projection shapes (jasperfx#1371)

    /// <summary>
    /// One type a projection names, as the C# of its <c>TypeShapeDescriptor</c>. A struct with value equality so the
    /// incremental pipeline caches it.
    /// </summary>
    private readonly struct ProjectionShape : IEquatable<ProjectionShape>
    {
        public ProjectionShape(string typeName, string code)
        {
            TypeName = typeName;
            Code = code;
        }

        public string TypeName { get; }
        public string Code { get; }

        public bool Equals(ProjectionShape other)
            => string.Equals(TypeName, other.TypeName, StringComparison.Ordinal)
               && string.Equals(Code, other.Code, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is ProjectionShape other && Equals(other);

        public override int GetHashCode() => unchecked(TypeName.GetHashCode() * 397 ^ Code.GetHashCode());
    }

    private const string AggregationBaseNamespace = "JasperFx.Events.Aggregation";
    private const string AggregationBaseName = "JasperFxAggregationProjectionBase";

    /// <summary>The conventional methods an aggregate or an aggregation projection applies an event with.</summary>
    private static readonly HashSet<string> ApplyMethods = new(StringComparer.Ordinal) { "Apply", "Create", "ShouldDelete" };

    private static bool IsProjectionCandidate(SyntaxNode node)
        => node is ClassDeclarationSyntax or RecordDeclarationSyntax or StructDeclarationSyntax
           && ((TypeDeclarationSyntax)node).Members.OfType<MethodDeclarationSyntax>()
           .Any(m => ApplyMethods.Contains(m.Identifier.ValueText));

    /// <summary>
    /// The shapes of the document a type builds and the events it applies: an aggregation projection
    /// (<c>SingleStreamProjection&lt;TDoc, TId&gt;</c>, <c>MultiStreamProjection&lt;TDoc, TId&gt;</c> and every other subclass of
    /// <c>JasperFxAggregationProjectionBase</c>) builds its <c>TDoc</c>; a self-aggregating type builds itself. The
    /// events are what the conventional <c>Apply</c>, <c>Create</c> and <c>ShouldDelete</c> methods take, with
    /// <c>IEvent&lt;T&gt;</c> unwrapped. Read off the signatures only, never a method body.
    /// </summary>
    private static ImmutableArray<ProjectionShape> AnalyzeProjection(GeneratorSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.SemanticModel.Compilation.GetTypeByMetadataName(ShapeMetadataName) is null) return ImmutableArray<ProjectionShape>.Empty;
        if (ctx.SemanticModel.GetDeclaredSymbol((TypeDeclarationSyntax)ctx.Node, ct) is not INamedTypeSymbol symbol)
        {
            return ImmutableArray<ProjectionShape>.Empty;
        }

        if (symbol.IsAbstract || symbol.IsStatic || symbol.IsGenericType) return ImmutableArray<ProjectionShape>.Empty;
        if (!IsNameableFromManifest(symbol)) return ImmutableArray<ProjectionShape>.Empty;

        var document = AggregatedDocumentOf(symbol);
        var isProjection = document is not null;
        document ??= symbol;

        var events = new List<INamedTypeSymbol>();
        foreach (var method in symbol.GetMembers().OfType<IMethodSymbol>())
        {
            ct.ThrowIfCancellationRequested();

            if (method.DeclaredAccessibility != Accessibility.Public || !ApplyMethods.Contains(method.Name)) continue;
            if (!isProjection && !AppliesToItself(method, symbol)) continue;

            // The event is the first parameter that is not the document: Apply(TEvent, TDoc) and Apply(TDoc, TEvent)
            // both occur. Sessions, operations and tokens are interfaces or framework types, never shaped.
            foreach (var parameter in method.Parameters)
            {
                var type = UnwrapEvent(parameter.Type);
                if (type is not INamedTypeSymbol named || SymbolEqualityComparer.Default.Equals(named, document)) continue;
                if (!IsShapeable(named) || IsFrameworkType(named)) continue;

                if (!events.Any(x => SymbolEqualityComparer.Default.Equals(x, named))) events.Add(named);
                break;
            }
        }

        // A self-aggregating type with no conventional method is no aggregate at all
        if (!isProjection && events.Count == 0) return ImmutableArray<ProjectionShape>.Empty;

        var shapes = ImmutableArray.CreateBuilder<ProjectionShape>();
        foreach (var type in new[] { document }.Concat(events))
        {
            if (!IsShapeable(type) || IsFrameworkType(type) || !IsNameableFromManifest(type)) continue;

            var sb = new StringBuilder();
            AppendShape(sb, type);
            shapes.Add(new ProjectionShape(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), sb.ToString()));
        }

        return shapes.ToImmutable();
    }

    /// <summary>The <c>TDoc</c> of the <c>JasperFxAggregationProjectionBase</c> the type derives from, else null.</summary>
    private static INamedTypeSymbol? AggregatedDocumentOf(INamedTypeSymbol symbol)
    {
        for (var current = symbol.BaseType; current != null; current = current.BaseType)
        {
            if (current.IsGenericType && current.Name == AggregationBaseName
                                      && current.ContainingNamespace?.ToDisplayString() == AggregationBaseNamespace)
            {
                return current.TypeArguments.FirstOrDefault() as INamedTypeSymbol;
            }
        }

        return null;
    }

    /// <summary>
    /// Is this conventional method one a self-aggregating type applies an event to itself with? An instance
    /// <c>Apply</c> returning nothing or the type, a static <c>Create</c> returning the type, or a
    /// <c>ShouldDelete</c> returning <c>bool</c>: a factory's <c>Create</c> that builds something else is not.
    /// </summary>
    private static bool AppliesToItself(IMethodSymbol method, INamedTypeSymbol owner)
    {
        if (method.Parameters.Length == 0) return false;

        var returned = method.ReturnType is INamedTypeSymbol { IsGenericType: true } wrapper
                       && (wrapper.Name is "Task" or "ValueTask")
                       && wrapper.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks"
            ? wrapper.TypeArguments[0]
            : method.ReturnType;

        var returnsOwner = SymbolEqualityComparer.Default.Equals(returned.WithNullableAnnotation(NullableAnnotation.None), owner);

        return method.Name switch
        {
            "Apply" => !method.IsStatic && (method.ReturnsVoid || returnsOwner),
            "Create" => method.IsStatic && returnsOwner,
            "ShouldDelete" => returned.SpecialType == SpecialType.System_Boolean,
            _ => false,
        };
    }

    private static ITypeSymbol UnwrapEvent(ITypeSymbol type)
        => type is INamedTypeSymbol { IsGenericType: true } named
           && named.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::JasperFx.Events.IEvent<T>"
            ? named.TypeArguments[0]
            : type;

    /// <summary>
    /// Can the manifest, a file of its own, name this type with <c>typeof</c>? Not when it, or a type it is nested in,
    /// is file-local (<c>file class</c>) or generic. Read off the syntax, because this generator builds against a
    /// Roslyn that predates <c>IsFileLocal</c>.
    /// </summary>
    private static bool IsNameableFromManifest(INamedTypeSymbol type)
    {
        for (var current = type; current != null; current = current.ContainingType)
        {
            if (current.IsGenericType) return false;

            foreach (var reference in current.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax() is TypeDeclarationSyntax declaration
                    && declaration.Modifiers.Any(m => m.ValueText == "file"))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>A type from <c>System</c> or <c>Microsoft</c>: a token or a clock, never an event or a document.</summary>
    private static bool IsFrameworkType(INamedTypeSymbol type)
    {
        var ns = type.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal) || ns.StartsWith("Microsoft.", StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ emission

    private static void Execute(SourceProductionContext context, ImmutableArray<Candidate?> definitions,
        ImmutableArray<ProjectionShape> projectionShapes, bool available, bool shapesAvailable)
    {
        if (!available) return;

        var candidates = definitions
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .GroupBy(x => x.TypeName, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderBy(x => x.TypeName, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.Diagnostics.CodeAnalysis;");
        sb.AppendLine();
        sb.AppendLine("namespace JasperFx.Generated;");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// Source-generated manifest of the EventModelDefinition subclasses in this assembly. Read by");
        sb.AppendLine("/// AddDiscoveredEventModels(assembly) in place of a reflective type scan. See jasperfx#993.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("internal static class DiscoveredEventModels");
        sb.AppendLine("{");

        // The definitions are built through ActivatorUtilities, so their public constructors must
        // survive trimming. DynamicDependency is not allowed on a property, hence the backing field.
        foreach (var candidate in candidates)
        {
            sb.AppendLine($"    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof({candidate.TypeName}))]");
        }

        sb.AppendLine("    private static readonly Type[] _definitionTypes =");
        sb.AppendLine("    {");
        foreach (var candidate in candidates)
        {
            sb.AppendLine($"        typeof({candidate.TypeName}),");
        }

        sb.AppendLine("    };");
        sb.AppendLine();
        sb.AppendLine("    public static IReadOnlyList<Type> DefinitionTypes => _definitionTypes;");

        if (shapesAvailable)
        {
            // jasperfx#1299. The fields of the types each definition names, read off the code at compile time
            // so the console path never reflects over a record. Keyed by definition so the shapes land in the
            // model that definition contributes to.
            const string shapeList = "IReadOnlyList<global::JasperFx.Events.EventModeling.TypeShapeDescriptor>";

            sb.AppendLine();
            sb.AppendLine($"    private static readonly Dictionary<Type, {shapeList}> _shapes = new Dictionary<Type, {shapeList}>");
            sb.AppendLine("    {");
            foreach (var candidate in candidates.Where(x => x.ShapesCode.Length > 0))
            {
                sb.AppendLine("        {");
                sb.AppendLine($"            typeof({candidate.TypeName}),");
                sb.AppendLine("            new global::JasperFx.Events.EventModeling.TypeShapeDescriptor[]");
                sb.AppendLine("            {");
                sb.Append(candidate.ShapesCode);
                sb.AppendLine("            }");
                sb.AppendLine("        },");
            }

            sb.AppendLine("    };");
            sb.AppendLine();
            sb.AppendLine("    /// <summary>The field shapes of the types each definition names, derived from the code (jasperfx#1299).</summary>");
            sb.AppendLine($"    public static IReadOnlyDictionary<Type, {shapeList}> Shapes => _shapes;");

            // jasperfx#1371. Written only when the assembly has a projection, so a manifest without one reads as it
            // always has.
            var projections = projectionShapes
                .GroupBy(x => x.TypeName, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderBy(x => x.TypeName, StringComparer.Ordinal)
                .ToList();

            if (projections.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("    private static readonly global::JasperFx.Events.EventModeling.TypeShapeDescriptor[] _projectionShapes =");
                sb.AppendLine("    {");
                foreach (var projection in projections)
                {
                    sb.Append(projection.Code);
                }

                sb.AppendLine("    };");
                sb.AppendLine();
                sb.AppendLine("    /// <summary>");
                sb.AppendLine("    /// The field shapes of the documents this assembly's projections and self-aggregating types build, and of");
                sb.AppendLine("    /// the events they apply, derived from the code (jasperfx#1371).");
                sb.AppendLine("    /// </summary>");
                sb.AppendLine($"    public static {shapeList} ProjectionShapes => _projectionShapes;");
            }
        }

        sb.AppendLine("}");

        context.AddSource("DiscoveredEventModels.g.cs", sb.ToString());
    }

    /// <summary>
    /// jasperfx#1364. Roots the manifest for Native AOT the way the AOT roots companion roots pre-generated code
    /// (jasperfx#743): a <c>[ModuleInitializer]</c> method, which ILC always keeps, carrying a
    /// <c>[DynamicDependency(All)]</c> on the manifest. Nothing references the manifest by type, since
    /// <c>AddDiscoveredEventModels</c> finds it by name, so without the roots ILC trims it, the
    /// <c>[DynamicDependency]</c> on its field that keeps each definition's constructors goes with it, and so do
    /// the generated shapes.
    /// </summary>
    /// <remarks>
    /// The manifest is named by string, with this assembly's name, rather than by <c>typeof</c>: a test assembly
    /// that sees an application's internals through <c>InternalsVisibleTo</c> has two types of that name, and
    /// naming one would be CS0436 (jasperfx#1352). The method is empty and runs once, at module initialization.
    /// </remarks>
    private static void EmitRoots(SourceProductionContext context, string? assemblyName)
    {
        if (string.IsNullOrEmpty(assemblyName)) return;

        const string dynamicDependency = "global::System.Diagnostics.CodeAnalysis.DynamicDependency";
        const string memberTypes = "global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.All";

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine($"#if !{RootsDisabledSymbol}");
        // CA2255 warns libraries off [ModuleInitializer]; rooting is exactly what this one is for.
        sb.AppendLine("#pragma warning disable CA2255");
        sb.AppendLine();
        sb.AppendLine("namespace JasperFx.Generated;");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// Keeps the DiscoveredEventModels manifest, the definitions' constructors and the generated shapes in a");
        sb.AppendLine("/// Native AOT image. AddDiscoveredEventModels(assembly) finds the manifest by name, so nothing else roots it.");
        sb.AppendLine("/// See jasperfx#1364.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("internal static class DiscoveredEventModelsRoots");
        sb.AppendLine("{");
        sb.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine($"    [{dynamicDependency}({memberTypes}, {Literal(ManifestTypeName)}, {Literal(assemblyName!)})]");
        sb.AppendLine("    internal static void Root()");
        sb.AppendLine("    {");
        sb.AppendLine("        // Intentionally empty: the [DynamicDependency] is the payload, and [ModuleInitializer] makes this an ILC root.");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine("#endif");

        context.AddSource("DiscoveredEventModelsRoots.g.cs", sb.ToString());
    }
}
