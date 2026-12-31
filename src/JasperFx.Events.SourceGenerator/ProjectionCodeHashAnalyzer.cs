using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace JasperFx.Events.SourceGenerator;

/// <summary>
/// The code half of a projection's definition (jasperfx#1575, marten#6006): one hash per conventional handler and
/// one for the rest of the class, for every projection class, the document it builds and every self-aggregating type
/// declared in the compilation. Emitted as <c>[assembly: ProjectionCodeHash(...)]</c>, which JasperFx.Events reads back when it
/// builds a projection's definition. Nothing reads a method body at runtime.
/// </summary>
/// <remarks>
/// <para>
/// The hash covers the tokens of a declaration and nothing else. Whitespace, comments, line endings and the
/// path of the file are not part of it, so it is the same on every machine. It does not follow calls: a helper
/// in another class can change without changing any hash here.
/// </para>
/// <para>
/// The result is strings only and compares by value, so an edit elsewhere in the project leaves the output step
/// cached.
/// </para>
/// </remarks>
internal static class ProjectionCodeHashAnalyzer
{
    internal const string AttributeMetadataName =
        "JasperFx.Events.Projections.Definitions.ProjectionCodeHashAttribute";

    internal const string FrameworkAssemblyAttributeMetadataName =
        "JasperFx.Events.Projections.Definitions.ProjectionFrameworkAssemblyAttribute";

    internal const string FileName = "JasperFxProjectionCodeHashes.g.cs";

    internal const string TrackingName = "JasperFxProjectionCodeHashes";

    internal const string ClassComponent = "class";

    internal const string OptionsComponent = "options";

    /// <summary>
    /// The hashing scheme, written into every attribute. It says what the components of a class cover, so it moves with
    /// every change that gives unchanged code another hash or other components. Two schemes are never compared.
    /// </summary>
    /// <remarks>
    /// 1: handlers and the rest of the class. An attribute without a scheme. 2: the class of the document and its base
    /// classes too, "options" of its own beside the class, and the version of the projection in none of them.
    /// </remarks>
    internal const int Scheme = 2;

    // The settings of AsyncOptions that decide how a projection runs, and never what is in a document. A setting that
    // could change a document in any way, or that isn't known to be harmless, is not here and stays in the class.
    private static readonly HashSet<string> RuntimeSettings = new(StringComparer.Ordinal)
    {
        "BatchSize", "MaximumHopperSize", "CacheLimitPerTenant", "RebuildFlushThreshold", "RebuildByIdentityPageSize",
        "GateSideEffectsBehindPriorVersion", "UpstreamStateIsEnough",

        // jasperfx#1573: whether one document can be repaired by itself
        "HasOneUpstreamDocument"
    };

    // The same for its methods: statements about what the projection reads. Each is a component of its own as well
    private static readonly HashSet<string> RuntimeCalls = new(StringComparer.Ordinal)
    {
        "ReadsDocumentsOf", "ReadsNoOtherMember",

        // jasperfx#1571: keeping a slice index, and for how long. RerunCustomGroupingOnReplay() isn't here, because a
        // replay can then give an identity other events
        "UseSliceIndex", "KeepEverything", "CarryOverFromPreviousVersion"
    };

    // Mirrors ProjectionDefinitions.IsFrameworkAssembly in JasperFx.Events: assemblies whose projection base classes
    // belong to a framework. Their code is not part of an application's projection definitions.
    private static readonly HashSet<string> FrameworkAssemblyNames = new(StringComparer.Ordinal)
    {
        "JasperFx.Events",
        "Marten",
        "Marten.EntityFrameworkCore",
        "Polecat",
        "Polecat.EntityFrameworkCore",
        "Fisher",
        "Fisher.EntityFrameworkCore"
    };

    private static readonly HashSet<string> ProjectionHandlerNames = new(StringComparer.Ordinal)
    {
        "Apply", "Create", "ShouldDelete", "Project", "Transform", "Evolve", "EvolveAsync", "DetermineAction",
        "DetermineActionAsync", "ApplyAsync",

        // Not handlers, but they run after the grouping too, and a change to one is worth its own name (jasperfx#1571)
        "EnrichEventsAsync", "RaiseSideEffects"
    };

    private static readonly HashSet<string> AggregateHandlerNames = new(StringComparer.Ordinal)
    {
        "Apply", "Create", "ShouldDelete", "Evolve", "EvolveAsync"
    };

    private static readonly HashSet<string> NoHandlerNames = new(StringComparer.Ordinal);

    private static readonly SymbolDisplayFormat ShortTypeFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    private static readonly SymbolDisplayFormat QualifiedTypeFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    /// <summary>
    /// Should this compilation get code hashes at all? Not when the referenced JasperFx.Events has no attribute for
    /// them (an older version must keep compiling), and not for a framework assembly.
    /// </summary>
    public static bool IsEnabledFor(Compilation compilation)
    {
        if (compilation.GetTypeByMetadataName(AttributeMetadataName) == null) return false;

        return !IsFramework(compilation.Assembly);
    }

    private static bool IsFramework(IAssemblySymbol assembly)
    {
        return FrameworkAssemblyNames.Contains(assembly.Name) || assembly.GetAttributes()
            .Any(x => x.AttributeClass?.ToDisplayString() == FrameworkAssemblyAttributeMetadataName);
    }

    /// <summary>
    /// Cheap and syntactic: a class or record with a base list (a projection class may hold nothing but a
    /// constructor) or with a method named like an aggregate's handler. A document that has neither is found through the
    /// projection that builds it.
    /// </summary>
    public static bool IsPossibleCandidate(SyntaxNode node)
    {
        if (node is not (ClassDeclarationSyntax or RecordDeclarationSyntax)) return false;

        var type = (TypeDeclarationSyntax)node;
        if (type.BaseList != null) return true;

        foreach (var member in type.Members)
        {
            if (member is MethodDeclarationSyntax method && AggregateHandlerNames.Contains(method.Identifier.ValueText))
            {
                return true;
            }
        }

        return false;
    }

    public static ProjectionCodeHashInfo? Analyze(GeneratorSyntaxContext context, CancellationToken ct)
    {
        if (context.Node is not TypeDeclarationSyntax declaration) return null;
        if (context.SemanticModel.GetDeclaredSymbol(declaration, ct) is not INamedTypeSymbol type) return null;
        if (type.IsValueType || type.TypeKind is not TypeKind.Class) return null;

        if (InheritsProjectionBase(type))
        {
            var apart = FindApart(type, context.SemanticModel.Compilation, ct);
            return HashType(type, ProjectionHandlerNames, apart, DocumentClasses(DocumentTypeOf(type), type, ct), ct);
        }

        // A grouping has no handlers: all of it decides who gets an event
        if (ImplementsGrouping(type)) return HashType(type, NoHandlerNames, null, null, ct);

        // An aggregate that is its own projection, also when it takes every handler from its base class
        for (var current = type; current != null; current = current.BaseType)
        {
            if (!DeclaresAggregateHandler(current)) continue;

            return HashType(type, AggregateHandlerNames, null, DocumentClasses(type.BaseType, type, ct), ct);
        }

        return null;
    }

    private static ProjectionCodeHashInfo HashType(INamedTypeSymbol type, HashSet<string> handlerNames,
        ApartFromTheClass? apart, List<ProjectionCodeHashInfo>? documents, CancellationToken ct)
    {
        var handlers = new List<IMethodSymbol>();
        foreach (var member in type.GetMembers())
        {
            if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary } method
                && handlerNames.Contains(method.Name)

                // A helper that only has the name may be called by a handler
                && (method.Name != "RaiseSideEffects" || method.IsOverride)
                && method.DeclaringSyntaxReferences.Length > 0)
            {
                handlers.Add(method);
            }
        }

        var ownComponent = new List<SyntaxNode>();
        var components = new List<KeyValuePair<string, string>>();

        foreach (var group in NameHandlers(handlers))
        {
            ct.ThrowIfCancellationRequested();

            var texts = new List<string>();
            foreach (var reference in group.Value.DeclaringSyntaxReferences)
            {
                var node = reference.GetSyntax(ct);
                ownComponent.Add(node);
                texts.Add(NormalizedText(node, null));
            }

            components.Add(new KeyValuePair<string, string>(group.Key, Hash(texts)));
        }

        if (apart is { Options.Count: > 0 })
        {
            components.Add(new KeyValuePair<string, string>(OptionsComponent, Hash(apart.Options)));
        }

        // The version of a document or an aggregate is only ever an attribute, and its own code can't read it
        ownComponent.AddRange(apart?.Nodes ?? VersionAttributes(type, ct));

        // Everything else in the class, across every partial declaration: constructors and the lambdas in them,
        // fields, properties, helper methods, attributes and the base list.
        var rest = new List<string>(apart?.InTheClassToo ?? []);
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            ct.ThrowIfCancellationRequested();
            rest.Add(NormalizedText(reference.GetSyntax(ct), ownComponent));
        }

        components.Add(new KeyValuePair<string, string>(ClassComponent, Hash(rest)));
        components.Sort((x, y) => string.CompareOrdinal(x.Key, y.Key));

        return new ProjectionCodeHashInfo(MetadataFullName(type), components, documents, apart is { ReadsVersion: true });
    }

    /// <summary>
    /// The document type of an aggregation: the first type argument of its JasperFxAggregationProjectionBase. Null for a
    /// projection of any other kind.
    /// </summary>
    private static INamedTypeSymbol? DocumentTypeOf(INamedTypeSymbol projection)
    {
        for (var current = projection.BaseType; current != null; current = current.BaseType)
        {
            if (current.Name == "JasperFxAggregationProjectionBase" && current.TypeArguments.Length > 0 &&
                current.ContainingNamespace?.ToDisplayString() == "JasperFx.Events.Aggregation")
            {
                return current.TypeArguments[0] as INamedTypeSymbol;
            }
        }

        return null;
    }

    /// <summary>
    /// The class of a document and its base classes, as far as they are declared in this compilation. A document has code
    /// of its own without being an aggregate: a static factory, a computed property, an initializer. A handler that calls
    /// it builds another document when it changes.
    /// </summary>
    private static List<ProjectionCodeHashInfo>? DocumentClasses(INamedTypeSymbol? document, INamedTypeSymbol of,
        CancellationToken ct)
    {
        List<ProjectionCodeHashInfo>? found = null;
        for (var current = document; current is { TypeKind: TypeKind.Class }; current = current.BaseType)
        {
            // A class of another project is hashed there, when that project has the generator and the class is an aggregate
            if (!SymbolEqualityComparer.Default.Equals(current.ContainingAssembly, of.ContainingAssembly)) continue;
            if (current.DeclaringSyntaxReferences.Length == 0) continue;

            (found ??= new List<ProjectionCodeHashInfo>()).Add(HashType(current.OriginalDefinition,
                AggregateHandlerNames, null, null, ct));
        }

        return found;
    }

    /// <summary>
    /// What isn't part of the class: the options that only decide how the projection runs, which are a component of their
    /// own, and its version, which the definition holds and compares by itself. A bump alone would be a change to the
    /// class otherwise. A constructor with nothing else in it is left out as well, so that adding it isn't a change to
    /// the class.
    /// </summary>
    private static ApartFromTheClass FindApart(INamedTypeSymbol type, Compilation compilation, CancellationToken ct)
    {
        var readsVersion = ReadsItsVersion(type, compilation, ct);
        var apart = new ApartFromTheClass(readsVersion);
        if (readsVersion)
        {
            // Then the version decides something, such as which identities an event has. What is set in this class stays
            // in it. What is set elsewhere isn't in the hashes there, and is added here
            for (var current = type.BaseType; current != null; current = current.BaseType)
            {
                apart.InTheClassToo.AddRange(VersionAttributes(current, ct).Select(x => NormalizedText(x, null)));
                apart.InTheClassToo.AddRange(ConstructorExpressions(current, compilation, ct)
                    .Where(x => IsVersion(x.Expression, x.Model, ct)).Select(x => NormalizedText(x.Expression, null)));
            }

            for (var current = DocumentTypeOf(type); current != null; current = current.BaseType)
            {
                apart.InTheClassToo.AddRange(VersionAttributes(current, ct).Select(x => NormalizedText(x, null)));
            }
        }
        else
        {
            apart.Nodes.AddRange(VersionAttributes(type, ct));
        }

        foreach (var constructor in ConstructorExpressions(type, compilation, ct).GroupBy(x => x.Constructor))
        {
            var found = 0;
            foreach (var part in constructor)
            {
                if (IsRuntimeOption(part.Expression, part.Model, ct))
                {
                    apart.Options.Add(NormalizedText(part.Expression, null));
                }
                else if (readsVersion || !IsVersion(part.Expression, part.Model, ct))
                {
                    continue;
                }

                apart.Nodes.Add(part.Node);
                found++;
            }

            var declaration = constructor.Key;
            if (found > 0 && found == (declaration.Body?.Statements.Count ?? 1) && declaration.Initializer == null &&
                declaration.AttributeLists.Count == 0 && declaration.ParameterList.Parameters.Count == 0 &&
                declaration.Modifiers.Any(SyntaxKind.PublicKeyword) && type.InstanceConstructors.Length == 1)
            {
                apart.Nodes.Add(declaration);
            }
        }

        return apart;
    }

    /// <summary>
    /// The expressions that a constructor always runs: its top-level statements, or the one behind its arrow. Not the
    /// ones inside an <c>if</c> or any other statement.
    /// </summary>
    private static IEnumerable<ConstructorExpression> ConstructorExpressions(INamedTypeSymbol type,
        Compilation compilation, CancellationToken ct)
    {
        foreach (var constructor in type.InstanceConstructors)
        {
            foreach (var reference in constructor.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax(ct) is not ConstructorDeclarationSyntax declaration) continue;
                if (!compilation.ContainsSyntaxTree(declaration.SyntaxTree)) continue;

                var model = compilation.GetSemanticModel(declaration.SyntaxTree);
                if (declaration.ExpressionBody is { } arrow)
                {
                    yield return new ConstructorExpression(declaration, arrow.Expression, arrow.Expression, model);
                }

                foreach (var statement in declaration.Body?.Statements ?? default)
                {
                    if (statement is not ExpressionStatementSyntax { Expression: var expression }) continue;

                    yield return new ConstructorExpression(declaration, statement, expression, model);
                }
            }
        }
    }

    private static bool IsRuntimeOption(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        if (expression is AssignmentExpressionSyntax assignment)
        {
            return assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                   && assignment.Left is MemberAccessExpressionSyntax setting
                   && RuntimeSettings.Contains(setting.Name.Identifier.ValueText)
                   && IsOptions(setting.Expression, model, ct)

                   // Anything else could do more than set the option
                   && model.GetConstantValue(assignment.Right, ct).HasValue;
        }

        // Options.ReadsDocumentsOf<A>().ReadsDocumentsOf<B>()
        var current = expression;
        while (current is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call } invocation
               && RuntimeCalls.Contains(call.Name.Identifier.ValueText)
               && invocation.ArgumentList.Arguments.All(x => IsRetention(x.Expression, model, ct)))
        {
            current = call.Expression;
        }

        return current != expression && IsOptions(current, model, ct);
    }

    /// <summary>
    /// <c>SliceIndexRetention.Full</c>, or <c>SliceIndexRetention.ForParking(TimeSpan.FromDays(30))</c> with constants.
    /// </summary>
    private static bool IsRetention(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        if (expression is InvocationExpressionSyntax forParking)
        {
            var arguments = forParking.ArgumentList.Arguments;
            if (arguments.Count != 1 || arguments[0].Expression is not InvocationExpressionSyntax window) return false;
            if (model.GetSymbolInfo(window, ct).Symbol is not IMethodSymbol { ContainingType: { Name: "TimeSpan" } span }) return false;
            if (span.ContainingNamespace?.ToDisplayString() != "System") return false;
            if (!window.ArgumentList.Arguments.All(x => model.GetConstantValue(x.Expression, ct).HasValue)) return false;
        }

        return model.GetSymbolInfo(expression, ct).Symbol is IPropertySymbol { Name: "Full" } or IMethodSymbol { Name: "ForParking" }
               && model.GetTypeInfo(expression, ct).Type is { Name: "SliceIndexRetention" } type
               && type.ContainingNamespace?.ToDisplayString() == "JasperFx.Events.Projections";
    }

    /// <summary><c>Version = 2</c>, with a constant.</summary>
    private static bool IsVersion(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        return expression is AssignmentExpressionSyntax assignment
               && assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
               && assignment.Left is IdentifierNameSyntax or MemberAccessExpressionSyntax
               {
                   Expression: ThisExpressionSyntax or BaseExpressionSyntax
               }
               && IsVersionOfProjection(assignment.Left, model, ct)
               && model.GetConstantValue(assignment.Right, ct).HasValue;
    }

    private static bool IsVersionOfProjection(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        var info = model.GetSymbolInfo(expression, ct);
        return (info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is IPropertySymbol { Name: "Version" } property
               && property.ContainingType.Name == "ProjectionBase"
               && property.ContainingType.ContainingNamespace?.ToDisplayString() == "JasperFx.Events.Projections";
    }

    /// <summary>
    /// Does the class, or a base class of it, do anything with its version other than setting it? A base class from
    /// another project can't be read, so it counts as one that does.
    /// </summary>
    private static bool ReadsItsVersion(INamedTypeSymbol type, Compilation compilation, CancellationToken ct)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            if (!SymbolEqualityComparer.Default.Equals(current.ContainingAssembly, compilation.Assembly))
            {
                if (IsFramework(current.ContainingAssembly) || current.SpecialType == SpecialType.System_Object) continue;

                return true;
            }

            var set = new HashSet<ExpressionSyntax>(ConstructorExpressions(current, compilation, ct)
                .Where(x => IsVersion(x.Expression, x.Model, ct))
                .Select(x => ((AssignmentExpressionSyntax)x.Expression).Left));

            foreach (var reference in current.DeclaringSyntaxReferences)
            {
                var node = reference.GetSyntax(ct);
                foreach (var name in node.DescendantNodes().OfType<IdentifierNameSyntax>())
                {
                    if (name.Identifier.ValueText != "Version") continue;
                    if (set.Contains(name) || (name.Parent is MemberAccessExpressionSyntax access && set.Contains(access))) continue;

                    if (IsVersionOfProjection(name, compilation.GetSemanticModel(name.SyntaxTree), ct)) return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// <c>[ProjectionVersion(2)]</c>. An aggregation reads it from the class of its document, any other projection from
    /// its own.
    /// </summary>
    private static IEnumerable<SyntaxNode> VersionAttributes(INamedTypeSymbol type, CancellationToken ct)
    {
        foreach (var attribute in type.GetAttributes())
        {
            if (attribute.AttributeClass is not { Name: "ProjectionVersionAttribute" } found) continue;
            if (found.ContainingNamespace?.ToDisplayString() != "JasperFx.Events.Projections") continue;
            if (attribute.ApplicationSyntaxReference?.GetSyntax(ct) is not { } node) continue;

            // With its brackets, unless they hold other attributes too
            yield return node.Parent is AttributeListSyntax { Attributes.Count: 1 } list ? list : node;
        }
    }

    private readonly struct ConstructorExpression(ConstructorDeclarationSyntax constructor, SyntaxNode node,
        ExpressionSyntax expression, SemanticModel model)
    {
        public ConstructorDeclarationSyntax Constructor { get; } = constructor;

        /// <summary>The whole statement, or the expression behind the arrow.</summary>
        public SyntaxNode Node { get; } = node;

        public ExpressionSyntax Expression { get; } = expression;
        public SemanticModel Model { get; } = model;
    }

    private sealed class ApartFromTheClass(bool readsVersion)
    {
        /// <summary>A fact that is emitted beside the hashes and is in none of them.</summary>
        public bool ReadsVersion { get; } = readsVersion;

        /// <summary>What isn't hashed with the class.</summary>
        public List<SyntaxNode> Nodes { get; } = new();

        /// <summary>The text of the options component.</summary>
        public List<string> Options { get; } = new();

        /// <summary>What is hashed with the class although it is declared elsewhere.</summary>
        public List<string> InTheClassToo { get; } = new();
    }

    // The projection's own Options, and not something else with that name
    private static bool IsOptions(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        if (expression is not (IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax or BaseExpressionSyntax }))
        {
            return false;
        }

        return model.GetSymbolInfo(expression, ct).Symbol is IPropertySymbol { Name: "Options" } property
               && property.ContainingType.Name == "ProjectionBase"
               && property.ContainingType.ContainingNamespace?.ToDisplayString() == "JasperFx.Events.Projections";
    }

    public static string Emit(ImmutableArray<ProjectionCodeHashInfo?> infos)
    {
        // A type split across partial declarations arrives once per declaration, each time with the same content
        var byType = new SortedDictionary<string, ProjectionCodeHashInfo>(StringComparer.Ordinal);
        foreach (var info in infos)
        {
            if (info == null) continue;

            // A document arrives with every projection that builds it, and by itself when it is an aggregate. All of them
            // hash it the same way
            foreach (var type in info.Documents.Prepend(info))
            {
                if (!byType.ContainsKey(type.TypeName)) byType.Add(type.TypeName, type);
            }
        }

        var builder = new StringBuilder();
        builder.Append("// <auto-generated/>\n");
        builder.Append("// Code hashes of the projection classes, their documents and the aggregates in this assembly, one per\n");
        builder.Append("// conventional handler and one (\"class\") for the rest of each class. JasperFx.Events reads them into\n");
        builder.Append("// a projection's definition, so a changed handler shows up without reading a method body at runtime.\n");
        builder.Append("// A hash covers the tokens of the declaration: not whitespace, comments or the file's path.\n");

        foreach (var info in byType.Values)
        {
            foreach (var component in info.Components)
            {
                builder.Append("[assembly: global::JasperFx.Events.Projections.Definitions.ProjectionCodeHash(");
                AppendLiteral(builder, info.TypeName);
                builder.Append(", ");
                AppendLiteral(builder, component.Key);
                builder.Append(", ");
                AppendLiteral(builder, component.Value);
                builder.Append(", Scheme = ").Append(Scheme);
                if (info.ReadsVersion && component.Key == ClassComponent) builder.Append(", ReadsVersion = true");
                builder.Append(")]\n");
            }
        }

        return builder.ToString();
    }

    private static void AppendLiteral(StringBuilder builder, string value)
    {
        builder.Append('"');
        foreach (var ch in value)
        {
            if (ch is '"' or '\\') builder.Append('\\');
            builder.Append(ch);
        }

        builder.Append('"');
    }

    private static bool InheritsProjectionBase(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current != null; current = current.BaseType)
        {
            if (current.Name == "ProjectionBase"
                && current.ContainingNamespace?.ToDisplayString() == "JasperFx.Events.Projections")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A custom grouping or slicer of a multi-stream projection (jasperfx#1571). Its code decides which identities an
    /// event goes to, so a slice index that an older version of it wrote can't stand for the current one.
    /// </summary>
    private static bool ImplementsGrouping(INamedTypeSymbol type)
    {
        foreach (var implemented in type.AllInterfaces)
        {
            if (implemented.Name is "IJasperFxAggregateGrouper" or "IEventSlicer"
                && implemented.ContainingNamespace?.ToDisplayString() == "JasperFx.Events.Grouping")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The shape of a self-aggregating type: a public Apply, ShouldDelete, Evolve or EvolveAsync that takes
    /// something, or a public Create that returns the type itself. A factory's <c>Create</c> returns another type
    /// and is passed over.
    /// </summary>
    private static bool DeclaresAggregateHandler(INamedTypeSymbol type)
    {
        foreach (var member in type.GetMembers())
        {
            if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method) continue;
            if (method.DeclaredAccessibility != Accessibility.Public || method.Parameters.Length == 0) continue;
            if (!AggregateHandlerNames.Contains(method.Name)) continue;

            if (method.Name != "Create") return true;

            if (SymbolEqualityComparer.Default.Equals(UnwrapTask(method.ReturnType).OriginalDefinition,
                    type.OriginalDefinition))
            {
                return true;
            }
        }

        return false;
    }

    private static ITypeSymbol UnwrapTask(ITypeSymbol type)
    {
        return type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1, Name: "Task" or "ValueTask" } task
            ? task.TypeArguments[0].WithNullableAnnotation(NullableAnnotation.NotAnnotated)
            : type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
    }

    /// <summary>
    /// <c>Apply(OrderPlaced)</c>: the method and its parameter types, by short name. Two overloads whose
    /// parameter types share a short name are told apart by their namespaces.
    /// </summary>
    private static List<KeyValuePair<string, IMethodSymbol>> NameHandlers(List<IMethodSymbol> handlers)
    {
        var names = handlers.Select(x => ComponentName(x, ShortTypeFormat)).ToList();
        var result = new List<KeyValuePair<string, IMethodSymbol>>(handlers.Count);
        var used = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < handlers.Count; i++)
        {
            var name = names[i];
            if (names.Count(x => x == name) > 1) name = ComponentName(handlers[i], QualifiedTypeFormat);

            // Two declarations no name can tell apart (overloads by ref kind, or code that does not compile)
            var unique = name;
            for (var n = 2; !used.Add(unique); n++) unique = name + "#" + n;

            result.Add(new KeyValuePair<string, IMethodSymbol>(unique, handlers[i]));
        }

        return result;
    }

    private static string ComponentName(IMethodSymbol method, SymbolDisplayFormat format)
    {
        var builder = new StringBuilder(method.Name);
        builder.Append('(');
        for (var i = 0; i < method.Parameters.Length; i++)
        {
            if (i > 0) builder.Append(", ");
            builder.Append(method.Parameters[i].Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                .ToDisplayString(format));
        }

        builder.Append(')');
        return builder.ToString();
    }

    /// <summary>
    /// The tokens of <paramref name="node" /> separated by one space, without trivia, leaving out the tokens of
    /// <paramref name="excluded" /> nodes. Line endings inside a token (a verbatim or raw string) are made
    /// <c>\n</c>, so a checkout with CRLF hashes like one with LF.
    /// </summary>
    private static string NormalizedText(SyntaxNode node, List<SyntaxNode>? excluded)
    {
        var builder = new StringBuilder();

        foreach (var token in node.DescendantTokens())
        {
            if (excluded != null && IsInside(token, excluded)) continue;

            var text = token.Text;
            if (text.Length == 0) continue;

            if (builder.Length > 0) builder.Append(' ');

            if (text.IndexOf('\r') >= 0) text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            builder.Append(text);
        }

        return builder.ToString();
    }

    private static bool IsInside(SyntaxToken token, List<SyntaxNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.SyntaxTree == token.SyntaxTree && node.Span.Contains(token.Span)) return true;
        }

        return false;
    }

    /// <summary>
    /// SHA-256 over the UTF-8 of the texts, sorted and joined by a line feed, cut to 64 bits. Sorting makes the
    /// order of partial declarations, which follows file paths, irrelevant.
    /// </summary>
    private static string Hash(List<string> texts)
    {
        texts.Sort(StringComparer.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n", texts));

        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(bytes);

        var builder = new StringBuilder(16);
        for (var i = 0; i < 8; i++) builder.Append(hash[i].ToString("x2"));
        return builder.ToString();
    }

    /// <summary>
    /// What <c>Type.FullName</c> answers at runtime for the type, or for its generic type definition:
    /// <c>Namespace.Outer+Inner`1</c>.
    /// </summary>
    private static string MetadataFullName(INamedTypeSymbol type)
    {
        var definition = type.OriginalDefinition;
        var name = definition.MetadataName;

        for (var outer = definition.ContainingType; outer != null; outer = outer.ContainingType)
        {
            name = outer.MetadataName + "+" + name;
        }

        return definition.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? ns.ToDisplayString() + "." + name
            : name;
    }
}

/// <summary>
/// The code hashes of one type. Strings only, compared by value, so the incremental pipeline can cache on it.
/// </summary>
internal sealed class ProjectionCodeHashInfo : IEquatable<ProjectionCodeHashInfo>
{
    public ProjectionCodeHashInfo(string typeName, List<KeyValuePair<string, string>> components,
        List<ProjectionCodeHashInfo>? documents = null, bool readsVersion = false)
    {
        ReadsVersion = readsVersion;
        TypeName = typeName;
        Components = components;
        Documents = documents ?? new List<ProjectionCodeHashInfo>();
    }

    public string TypeName { get; }

    /// <summary>Does the projection class do anything with its version, or could it?</summary>
    public bool ReadsVersion { get; }

    /// <summary>Component name to hash, in ordinal order of the name.</summary>
    public List<KeyValuePair<string, string>> Components { get; }

    /// <summary>The class of the document the projection builds, and the base classes of the document.</summary>
    public List<ProjectionCodeHashInfo> Documents { get; }

    public bool Equals(ProjectionCodeHashInfo? other)
    {
        if (other is null) return false;
        if (TypeName != other.TypeName || ReadsVersion != other.ReadsVersion || Components.Count != other.Components.Count) return false;
        if (!Documents.SequenceEqual(other.Documents)) return false;

        for (var i = 0; i < Components.Count; i++)
        {
            if (Components[i].Key != other.Components[i].Key || Components[i].Value != other.Components[i].Value)
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as ProjectionCodeHashInfo);

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = TypeName.GetHashCode();
            foreach (var component in Components)
            {
                hash = (hash * 397) ^ component.Key.GetHashCode();
                hash = (hash * 397) ^ component.Value.GetHashCode();
            }

            return hash;
        }
    }
}
