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

[Generator]
public sealed class AggregateEvolverGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // Pipeline 1: types with Apply/Create/Evolve methods
        var directCandidates = context.SyntaxProvider.CreateSyntaxProvider(
            predicate: static (node, _) => IsCandidateClass(node),
            transform: static (ctx, ct) => AggregateAnalyzer.Analyze(ctx, ct))
            .Where(static info => info != null)
            .Collect();

        // Pipeline 2: aggregate types referenced by IRefersToAggregate parameters
        var refCandidates = context.SyntaxProvider.CreateSyntaxProvider(
            predicate: static (node, _) => IsMethodWithAttributedParameter(node),
            transform: static (ctx, ct) => AnalyzeRefersToAggregateParameters(ctx, ct))
            .SelectMany(static (infos, _) => infos)
            .Where(static info => info != null)
            .Collect();

        // Pipeline 3: aggregate types registered via `Snapshot<T>(...)` / `LiveStreamAggregation<T>(...)` /
        // `SingleStreamProjection<T>(...)` call sites. Marten's `opts.Projections.Snapshot<T>(...)` etc.
        // instantiate the framework-side `SingleStreamProjection<T, TId>` directly, so there is no user
        // subclass for pipeline 1 to find. The aggregate type itself still owns the Apply/Create methods,
        // so we analyze it as a self-aggregating candidate keyed off the call-site type argument. See #293.
        var snapshotCandidates = context.SyntaxProvider.CreateSyntaxProvider(
            predicate: static (node, _) => IsSnapshotRegistrationInvocation(node),
            transform: static (ctx, ct) => AnalyzeSnapshotInvocation(ctx, ct))
            .Where(static info => info != null)
            .Collect();

        var combined = directCandidates.Combine(refCandidates).Combine(snapshotCandidates);
        context.RegisterSourceOutput(combined,
            static (spc, triple) => ExecuteCombined(spc, triple.Left.Left, triple.Left.Right, triple.Right));

        // The marker (jasperfx#887): emitted whether or not this compilation has a single candidate,
        // which is the entire point — an assembly the analyzer processed and an assembly it never saw
        // were otherwise indistinguishable at runtime, so "No source-generated dispatcher found" had to
        // describe a csproj problem and a code-shape problem at once.
        //
        // Not RegisterPostInitializationOutput, because post-initialization cannot see the compilation:
        // this package is analyzer-only and declares no dependency, so a project can carry the analyzer
        // without referencing JasperFx.Events at all, and an unconditional `[assembly: ...]` would turn
        // that build from "compiles, silently ungenerated" into CS0246. Selecting the availability of the
        // attribute down to a bool keeps this incremental — the output re-runs only when that bool flips,
        // never on an edit — while still being independent of the candidate pipelines.
        var markerAvailable = context.CompilationProvider.Select(static (compilation, _) =>
            compilation.GetTypeByMetadataName(MarkerAttributeMetadataName) != null);

        context.RegisterSourceOutput(markerAvailable, static (spc, available) =>
        {
            if (!available) return;
            spc.AddSource("JasperFxSourceGeneratorApplied.g.cs", MarkerSource);
        });

        // Pipeline 4: the events each handler method appends, inferred from its body and recorded as
        // an assembly-level manifest so Wolverine can stop asking users to write [Emits]
        // (jasperfx#990). Each method reduces to a value-equatable EmittedEventsInfo, so an edit to one
        // method leaves every other method's analysis cached. Gated on the manifest attribute existing,
        // for the same reason as the marker above: an older JasperFx.Events must not turn into CS0246.
        var emittedEvents = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) => EmittedEventsAnalyzer.IsPossibleCandidate(node),
                transform: static (ctx, ct) => EmittedEventsAnalyzer.Analyze(ctx, ct))
            .Where(static info => info != null)
            .WithTrackingName(EmittedEventsTrackingName)
            .Collect();

        var manifestAvailable = context.CompilationProvider.Select(static (compilation, _) =>
            compilation.GetTypeByMetadataName(EmittedEventsAnalyzer.ManifestAttributeMetadataName) != null);

        context.RegisterSourceOutput(emittedEvents.Combine(manifestAvailable), static (spc, pair) =>
        {
            if (!pair.Right || pair.Left.IsDefaultOrEmpty) return;
            spc.AddSource(EmittedEventsFileName, EmittedEventsAnalyzer.EmitManifest(pair.Left));
        });

        // Pipeline 7: the code half of a projection's definition (jasperfx#1575, marten#6006). One hash per
        // conventional handler and one for the rest of the class, as [assembly: ProjectionCodeHash(...)]. Each
        // type reduces to strings that compare by value, so an edit elsewhere leaves the output cached. Gated on
        // the attribute existing, like the marker, and skipped for a framework assembly. It reports no
        // diagnostics, and nothing reads the attributes unless a projection's definition is asked for.
        var codeHashes = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) => ProjectionCodeHashAnalyzer.IsPossibleCandidate(node),
                transform: static (ctx, ct) => ProjectionCodeHashAnalyzer.Analyze(ctx, ct))
            .Where(static info => info != null)
            .WithTrackingName(ProjectionCodeHashAnalyzer.TrackingName)
            .Collect();

        var codeHashesEnabled = context.CompilationProvider.Select(static (compilation, _) =>
            ProjectionCodeHashAnalyzer.IsEnabledFor(compilation));

        context.RegisterSourceOutput(codeHashes.Combine(codeHashesEnabled), static (spc, pair) =>
        {
            if (!pair.Right || pair.Left.IsDefaultOrEmpty) return;
            spc.AddSource(ProjectionCodeHashAnalyzer.FileName, ProjectionCodeHashAnalyzer.Emit(pair.Left));
        });

        // Pipeline 5: natural key validation (JFXEVT010-015). Diagnostics only. Collected so that a type
        // split across partial declarations is reported once, not once per declaration.
        var naturalKeyDiagnostics = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) => NaturalKeyAnalyzer.IsPossibleCandidate(node),
                transform: static (ctx, ct) => NaturalKeyAnalyzer.Analyze(ctx, ct))
            .Where(static diagnostics => !diagnostics.IsDefaultOrEmpty)
            .Collect();

        context.RegisterSourceOutput(naturalKeyDiagnostics, static (spc, all) =>
        {
            foreach (var diagnostic in all.SelectMany(x => x).Distinct())
            {
                spc.ReportDiagnostic(diagnostic);
            }
        });

        // Pipeline 5b: an owned natural key that nothing in the project sets (JFXEVT018). Off by default; when
        // it is off, this returns at once without looking at the compilation.
        var unsetNaturalKeyDiagnostics = context.CompilationProvider
            .Select(static (compilation, ct) => NaturalKeyAnalyzer.AnalyzeUnsetKeys(compilation, ct));

        context.RegisterSourceOutput(unsetNaturalKeyDiagnostics, static (spc, diagnostics) =>
        {
            foreach (var diagnostic in diagnostics)
            {
                spc.ReportDiagnostic(diagnostic);
            }
        });

        // Pipeline 6: the natural key type named by Wolverine's model attributes (JFXEVT016-017)
        var modelNaturalKeyDiagnostics = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) => NaturalKeyAnalyzer.IsPossibleModelParameter(node),
                transform: static (ctx, ct) => NaturalKeyAnalyzer.AnalyzeModelParameter(ctx, ct))
            .Where(static diagnostics => !diagnostics.IsDefaultOrEmpty);

        context.RegisterSourceOutput(modelNaturalKeyDiagnostics, static (spc, diagnostics) =>
        {
            foreach (var diagnostic in diagnostics)
            {
                spc.ReportDiagnostic(diagnostic);
            }
        });
    }

    /// <summary>Tracking name of the per-method emitted-events step, for incrementality tests.</summary>
    internal const string EmittedEventsTrackingName = "JasperFxEmittedEvents";

    internal const string EmittedEventsFileName = "JasperFxEmittedEvents.g.cs";

    /// <summary>
    /// Mirrors <c>JasperFx.Events.Aggregation.JasperFxSourceGeneratorAppliedAttribute</c>, which this
    /// netstandard2.0 analyzer cannot reference. The attribute allows multiple applications on purpose,
    /// so a compilation that loads this analyzer twice (jasperfx#462) gets two markers rather than CS0579.
    /// </summary>
    private const string MarkerAttributeMetadataName =
        "JasperFx.Events.Aggregation.JasperFxSourceGeneratorAppliedAttribute";

    private const string MarkerSource = """
        // <auto-generated/>
        // Emitted unconditionally by JasperFx.Events.SourceGenerator so the runtime can tell an assembly
        // this generator processed from one it never saw. See jasperfx#887.
        //
        // ── If you arrived here chasing a CS0433 ────────────────────────────────────────────────────
        // "The type 'XEvolver' exists in both 'YourAssembly' and 'YourAssembly'" -- the SAME assembly on
        // both sides -- means this generator was loaded TWICE over one compilation, and both copies
        // emitted this file and the evolvers beside it at identical paths. The evolvers are file-scoped,
        // so file-local name mangling derives the same name from the same path and the two collide.
        //
        // The usual cause is a store package that bundles this analyzer (Marten does, marten#4557)
        // alongside a direct PackageReference on JasperFx.Events.SourceGenerator. Dropping the direct
        // reference normally fixes it. JasperFx.Events also ships an MSBuild target that keeps exactly
        // one copy; if you set JasperFxEventsDedupeSourceGeneratorAnalyzers=false, that is why it is not
        // helping. See jasperfx#902.
        //
        // This note is here rather than only in a build warning because the states that produce the
        // CS0433 are the ones where no target of ours is guaranteed to run -- but this generator, by
        // definition, did. It is the one place that can explain the error wherever it happens.
        // ───────────────────────────────────────────────────────────────────────────────────────────
        [assembly: global::JasperFx.Events.Aggregation.JasperFxSourceGeneratorApplied]
        """;

    private static bool IsCandidateClass(SyntaxNode node)
    {
        // Classes and records are treated identically. A self-aggregating type owns its
        // Apply/Create/ShouldDelete (or Evolve/EvolveAsync) methods; a projection subclass
        // declares Apply/Create/ShouldDelete/Project/Transform (ApplyAsync covers an
        // EventProjection override that still needs published-type registration).
        //
        // Records are NOT special-cased: a self-aggregating `record` with Apply/Create must
        // get an evolver emitted from its OWN declaration (Pipeline 1) so it works regardless
        // of where — or whether — a `Snapshot<T>` / `AggregateStream<T>` call site is visible,
        // and crucially without ever requiring the record to be `partial`. Otherwise a record
        // aggregate defined in one assembly but registered in another (the common
        // domain-library + composition-root split) never gets a `[GeneratedEvolver]` emitted
        // into its own assembly — which is exactly where the runtime scans. See marten#4557.
        //
        // (Pre-#4557 records were filtered to Evolve/EvolveAsync only, on the assumption that
        // Apply/Create on a record were dispatched by a runtime reflection path. That path was
        // removed in the 9.0 projections rework, so a self-aggregating record must be
        // source-generated exactly like a class.)
        if (node is ClassDeclarationSyntax or RecordDeclarationSyntax)
        {
            var typeDecl = (TypeDeclarationSyntax)node;
            if (typeDecl.Members.OfType<MethodDeclarationSyntax>()
                .Any(m => m.Identifier.ValueText is "Apply" or "Create" or "ShouldDelete" or "Project" or "Transform" or "Evolve" or "EvolveAsync" or "ApplyAsync"))
            {
                return true;
            }

            // A [BoundaryAggregate] with no conventional method at all is admitted purely so the
            // analyzer can report JFXEVT007 on it. The attribute is an explicit opt-in, so silence
            // for such a type is a bug rather than a courtesy — and the runtime failure it causes
            // arrives at fetch time naming neither the type nor the reason. See #730.
            return HasBoundaryAggregateAttributeSyntax(typeDecl);
        }

        return false;
    }

    /// <summary>
    /// Syntactic, name-only check for <c>[BoundaryAggregate]</c>. Deliberately not semantic: this runs
    /// in the syntax predicate, which must stay cheap and has no semantic model. A false positive here
    /// costs one extra symbol-level analysis that then declines the type.
    /// </summary>
    private static bool HasBoundaryAggregateAttributeSyntax(TypeDeclarationSyntax typeDecl)
    {
        foreach (var list in typeDecl.AttributeLists)
        {
            foreach (var attribute in list.Attributes)
            {
                var name = attribute.Name switch
                {
                    QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
                    SimpleNameSyntax simple => simple.Identifier.ValueText,
                    _ => null
                };

                if (name is "BoundaryAggregate" or "BoundaryAggregateAttribute") return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Lightweight syntax check: a method with at least one attributed parameter. Deliberately
    /// name-blind — <see cref="AnalyzeRefersToAggregateParameters"/> gates on the
    /// <c>IRefersToAggregate</c> marker, and filtering here on "Aggregate" in the attribute name hid
    /// Wolverine's [WriteModel] / [ReadModel] / [DcbModel] and any user alias from it. See jasperfx#990.
    /// </summary>
    private static bool IsMethodWithAttributedParameter(SyntaxNode node)
    {
        if (node is not MethodDeclarationSyntax method) return false;

        foreach (var param in method.ParameterList.Parameters)
        {
            if (param.AttributeLists.Count > 0) return true;

            // An IEventBoundary<T> parameter makes T a boundary model with no attribute at all (jasperfx#1454).
            if (IsEventBoundarySyntax(param.Type)) return true;
        }

        return false;
    }

    /// <summary>
    /// Syntactic, name-only check for an <c>IEventBoundary&lt;T&gt;</c> parameter type, nullable or qualified.
    /// The semantic check happens in the transform.
    /// </summary>
    private static bool IsEventBoundarySyntax(TypeSyntax? type)
    {
        var name = type switch
        {
            NullableTypeSyntax nullable => nullable.ElementType,
            _ => type
        };

        if (name is QualifiedNameSyntax qualified) name = qualified.Right;

        return name is GenericNameSyntax { TypeArgumentList.Arguments.Count: 1 } generic
               && generic.Identifier.ValueText == "IEventBoundary";
    }

    /// <summary>
    /// <c>IEventBoundary&lt;T&gt;</c>, by name as the generator matches <c>[DcbTag]</c> and <c>[BoundaryAggregate]</c>.
    /// </summary>
    private static bool IsEventBoundary(INamedTypeSymbol type)
    {
        return type is { IsGenericType: true, Name: "IEventBoundary", TypeArguments.Length: 1 };
    }

    /// <summary>
    /// Method names that register a self-aggregating snapshot/projection keyed on a single
    /// generic aggregate type argument. The intent is to catch consumer code like:
    ///   <c>opts.Projections.Snapshot&lt;TAggregate&gt;(...)</c>
    ///   <c>opts.Projections.LiveStreamAggregation&lt;TAggregate&gt;(...)</c>
    ///   <c>opts.Projections.SingleStreamProjection&lt;TAggregate&gt;(...)</c>
    /// We match by simple name only — semantic-model resolution happens in
    /// <see cref="AnalyzeSnapshotInvocation"/>, so a same-named user helper that isn't a
    /// Marten/JasperFx registration is naturally filtered by the analysis step. See #293.
    /// </summary>
    private static readonly HashSet<string> SnapshotRegistrationNames = new()
    {
        // Registration APIs that close `SingleStreamProjection<T, TId>` over T:
        "Snapshot",
        "LiveStreamAggregation",
        "SingleStreamProjection",

        // Per-call APIs on Marten's IEventStore / IEventStream surface. These
        // also internally construct `SingleStreamProjection<T, TId>` and need
        // a generated dispatcher for T. Adding them here lets a user who only
        // calls e.g. `theSession.Events.AggregateStreamAsync<MyAgg>(streamId)`
        // (without ever registering MyAgg via `Snapshot<T>(...)`) still get a
        // dispatcher. See #297.
        "AggregateStreamAsync",
        "AggregateStream",
        "AggregateStreamToLastKnownAsync",
        "FetchLatest",
        "FetchForWriting",
        "FetchForExclusiveWriting",
    };

    /// <summary>
    /// Lightweight syntax check: does <paramref name="node"/> look like a generic
    /// method invocation whose simple name is one of the snapshot/self-aggregating
    /// registration entry points? Final filtering happens in <see cref="AnalyzeSnapshotInvocation"/>.
    /// </summary>
    private static bool IsSnapshotRegistrationInvocation(SyntaxNode node)
    {
        if (node is not InvocationExpressionSyntax invocation) return false;

        var name = invocation.Expression switch
        {
            MemberAccessExpressionSyntax m => m.Name,
            GenericNameSyntax g => g,
            _ => null
        };

        if (name is not GenericNameSyntax generic) return false;
        if (generic.TypeArgumentList.Arguments.Count != 1) return false;

        return SnapshotRegistrationNames.Contains(generic.Identifier.ValueText)
               || BoundaryCallNames.Contains(generic.Identifier.ValueText);
    }

    /// <summary>
    /// The DCB read entry points whose type argument is a boundary model (jasperfx#1454). <c>QueryByTagsAsync</c>
    /// is not one: it returns the matching events, not a model, and takes no type argument.
    /// </summary>
    private static readonly HashSet<string> BoundaryCallNames = new()
    {
        "FetchForWritingByTags",
        "AggregateByTagsAsync",
    };

    private static bool IsKnownBoundaryApi(IMethodSymbol method)
    {
        // The DCB surface is declared on JasperFx.Events' IEventStoreOperations / IQueryEventStore, and each store
        // may redeclare it on its own session interfaces.
        var ns = method.ContainingType?.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return ns.StartsWith("JasperFx.Events", StringComparison.Ordinal)
               || ns.StartsWith("Marten", StringComparison.Ordinal)
               || ns.StartsWith("Polecat", StringComparison.Ordinal)
               || ns.StartsWith("Fisher", StringComparison.Ordinal);
    }

    /// <summary>
    /// Pipeline 3: resolve <c>Snapshot&lt;T&gt;()</c> (and equivalents) call sites,
    /// extract the aggregate type argument, and analyze it as self-aggregating.
    /// </summary>
    private static CandidateInfo? AnalyzeSnapshotInvocation(GeneratorSyntaxContext ctx, CancellationToken ct)
    {
        var invocation = (InvocationExpressionSyntax)ctx.Node;

        var generic = invocation.Expression switch
        {
            MemberAccessExpressionSyntax m => m.Name as GenericNameSyntax,
            GenericNameSyntax g => g,
            _ => null
        };

        if (generic is null) return null;
        if (generic.TypeArgumentList.Arguments.Count != 1) return null;

        var typeArgSyntax = generic.TypeArgumentList.Arguments[0];
        var aggregateSymbol = ctx.SemanticModel.GetSymbolInfo(typeArgSyntax, ct).Symbol;
        // Skip generic helper methods (e.g. a user wrapper that forwards
        // `Snapshot<T>(...)` for arbitrary T) — the type arg is an open
        // TypeParameterSymbol, not a concrete aggregate. Trying to cast
        // it to INamedTypeSymbol threw InvalidCastException at compile time
        // and aborted the whole SG run for that compilation. See #297.
        if (aggregateSymbol is not INamedTypeSymbol aggregateType)
            return null;
        aggregateType = NormalizeAggregateType(aggregateType);

        // Resolve the invoked method and require it to be defined on a JasperFx.Events
        // or Marten projections-collection-style API. The conservative check: the
        // containing namespace path must include "JasperFx.Events" or "Marten". This
        // prevents matching a same-named helper in unrelated user code that happens to
        // have a single generic type argument named Snapshot/LiveStreamAggregation/etc.
        if (ctx.SemanticModel.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol method)
            return null;

        // FetchForWritingByTags<T>() / AggregateByTagsAsync<T>(): T is a boundary model, a boundary aggregate
        // with or without [BoundaryAggregate] (jasperfx#1454). Their arguments are tag queries, so there is no
        // stream identity hint to read.
        if (BoundaryCallNames.Contains(generic.Identifier.ValueText))
        {
            if (!IsKnownBoundaryApi(method)) return null;

            return AnalyzeBoundaryModel(ctx, aggregateType,
                $"the {generic.Identifier.ValueText}<{aggregateType.Name}>() call", typeArgSyntax.GetLocation(), ct);
        }

        if (!IsKnownSnapshotApi(method)) return null;

        // A value type is never a valid aggregate, whatever methods it has, so it is reported here at the
        // call site without analyzing its declaration (which may not even be in this compilation). See #1404.
        if (aggregateType.IsValueType) return ValueTypeAggregateAt(aggregateType, typeArgSyntax.GetLocation());

        // Some call sites carry a stream identity argument (e.g.
        // `AggregateStreamAsync<MyAgg>(streamId, ...)` or
        // `FetchForWriting<MyAgg>(streamId, ...)`). When the aggregate type
        // itself has no Id property and no [AggregateIdentity] attribute,
        // we fall back to the first non-trivially-typed positional argument's
        // compile-time type as the TId hint. This covers anonymous-aggregate
        // live aggregation patterns common in tests:
        //
        //     theSession.Events.AggregateStreamAsync<CountOfLetters>(streamId);
        //
        // — where CountOfLetters has Apply methods but no Id of its own. See #297.
        INamedTypeSymbol? idHint = null;
        foreach (var arg in invocation.ArgumentList.Arguments)
        {
            var argType = ctx.SemanticModel.GetTypeInfo(arg.Expression, ct).Type;
            if (argType is INamedTypeSymbol named && IsLikelyStreamIdType(named))
            {
                idHint = named;
                break;
            }
        }

        return AggregateAnalyzer.AnalyzeRefersToAggregate(aggregateType, ct, idHint);
    }

    private static CandidateInfo ValueTypeAggregateAt(INamedTypeSymbol aggregateType, Location usage)
    {
        return new CandidateInfo
        {
            Mode = CandidateMode.ValueTypeAggregate,
            ClassSymbol = aggregateType,
            AggregateType = aggregateType,
            UsageLocation = usage
        };
    }

    private static bool IsLikelyStreamIdType(INamedTypeSymbol type)
    {
        var name = type.ToDisplayString();
        return name is "System.Guid" or "string" or "System.String";
    }

    private static bool IsKnownSnapshotApi(IMethodSymbol method)
    {
        // Walk the containing-type chain and check whether any owning namespace is a
        // JasperFx.Events / Marten projections surface. We don't require an exact
        // type match because the registration entry point can live on several
        // user-facing collection types (e.g. Marten's ProjectionOptions).
        var ns = method.ContainingType?.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return ns.StartsWith("Marten", StringComparison.Ordinal)
               || ns.StartsWith("JasperFx.Events", StringComparison.Ordinal);
    }

    /// <summary>
    /// For pipeline 2: resolve IRefersToAggregate attributes on method parameters
    /// and analyze each such parameter's type as a self-aggregating aggregate type.
    /// Every parameter is analyzed, not just the first one with the marker: a handler can
    /// take more than one aggregate (jasperfx#1423).
    /// </summary>
    private static ImmutableArray<CandidateInfo?> AnalyzeRefersToAggregateParameters(GeneratorSyntaxContext ctx,
        CancellationToken ct)
    {
        var method = (MethodDeclarationSyntax)ctx.Node;
        var candidates = ImmutableArray.CreateBuilder<CandidateInfo?>();

        foreach (var param in method.ParameterList.Parameters)
        {
            var candidate = AnalyzeRefersToAggregateParameter(ctx, method, param, ct);
            if (candidate != null) candidates.Add(candidate);
        }

        return candidates.ToImmutable();
    }

    private static CandidateInfo? AnalyzeRefersToAggregateParameter(GeneratorSyntaxContext ctx,
        MethodDeclarationSyntax method, ParameterSyntax param, CancellationToken ct)
    {
        string describe(string marker)
        {
            var owner = method.Parent is TypeDeclarationSyntax type ? type.Identifier.ValueText + "." : "";
            return $"parameter '{param.Identifier.ValueText}' of {owner}{method.Identifier.ValueText} ({marker})";
        }

        foreach (var attrList in param.AttributeLists)
        {
            foreach (var attr in attrList.Attributes)
            {
                var attrSymbolInfo = ctx.SemanticModel.GetSymbolInfo(attr, ct);
                if (attrSymbolInfo.Symbol is not IMethodSymbol attrCtor) continue;

                var attrType = attrCtor.ContainingType;

                // [DcbModel] / [BoundaryModel] / [ReadDcbModel]: the parameter's type is a boundary model, a
                // boundary aggregate with or without [BoundaryAggregate] (jasperfx#1454). Ahead of the
                // IRefersToAggregate check, which these attributes also pass, so the parameter is analyzed once,
                // as a boundary model.
                if (AggregateAnalyzer.BoundaryModelAttributeName(attrType) is { } boundaryAttribute)
                {
                    if (ctx.SemanticModel.GetDeclaredSymbol(param, ct) is not IParameterSymbol { Type: INamedTypeSymbol modelType })
                        return null;

                    return AnalyzeBoundaryModel(ctx, modelType, describe($"[{boundaryAttribute}]"), param.GetLocation(), ct);
                }

                if (!AggregateAnalyzer.ImplementsIRefersToAggregate(attrType)) continue;

                // Get the parameter type (the aggregate type)
                var paramSymbol = ctx.SemanticModel.GetDeclaredSymbol(param, ct) as IParameterSymbol;
                if (paramSymbol?.Type is not INamedTypeSymbol aggregateType) continue;
                aggregateType = NormalizeAggregateType(aggregateType);

                if (aggregateType.IsValueType) return ValueTypeAggregateAt(aggregateType, param.GetLocation());

                return AggregateAnalyzer.AnalyzeRefersToAggregate(aggregateType, ct);
            }
        }

        // An IEventBoundary<T> parameter, with no attribute: T is a boundary model (jasperfx#1454).
        if (IsEventBoundarySyntax(param.Type)
            && ctx.SemanticModel.GetDeclaredSymbol(param, ct) is IParameterSymbol { Type: INamedTypeSymbol boundaryType }
            && IsEventBoundary(UnwrapNullable(boundaryType)))
        {
            return AnalyzeBoundaryModel(ctx, boundaryType,
                describe($"IEventBoundary<{UnwrapNullable(boundaryType).TypeArguments[0].Name}>"), param.GetLocation(), ct);
        }

        return null;
    }

    private static INamedTypeSymbol UnwrapNullable(INamedTypeSymbol type)
    {
        return type is { IsGenericType: true, OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }
               && type.TypeArguments[0] is INamedTypeSymbol inner
            ? inner
            : type;
    }

    /// <summary>
    /// A type used as a DCB boundary model (jasperfx#1454), unwrapped from <c>T?</c> and <c>IEventBoundary&lt;T&gt;</c>,
    /// analyzed as a boundary aggregate whether or not it carries <c>[BoundaryAggregate]</c>.
    /// </summary>
    private static CandidateInfo? AnalyzeBoundaryModel(GeneratorSyntaxContext ctx, INamedTypeSymbol modelType,
        string usage, Location location, CancellationToken ct)
    {
        modelType = UnwrapNullable(modelType);
        if (IsEventBoundary(modelType))
        {
            if (modelType.TypeArguments[0] is not INamedTypeSymbol inner) return null;
            modelType = UnwrapNullable(inner);
        }

        if (modelType.TypeKind == TypeKind.Error) return null;
        modelType = (INamedTypeSymbol)modelType.WithNullableAnnotation(NullableAnnotation.NotAnnotated);

        if (modelType.IsValueType) return ValueTypeAggregateAt(modelType, location);

        var boundary = new BoundaryModelUsage(usage, location, ctx.SemanticModel.Compilation);

        return AggregateAnalyzer.AnalyzeRefersToAggregate(modelType, ct, boundary: boundary);
    }

    private static INamedTypeSymbol NormalizeAggregateType(INamedTypeSymbol aggregateType)
    {
        if (aggregateType.IsGenericType &&
            aggregateType.ConstructedFrom.ToDisplayString() == "System.Nullable<T>")
        {
            aggregateType = (INamedTypeSymbol)aggregateType.TypeArguments[0];
        }

        if (aggregateType.IsGenericType &&
            aggregateType.ConstructedFrom.ToDisplayString().Contains("IEventStream"))
        {
            aggregateType = (INamedTypeSymbol)aggregateType.TypeArguments[0];
        }

        if (aggregateType.IsGenericType &&
            aggregateType.ConstructedFrom.ToDisplayString() == "System.Nullable<T>")
        {
            aggregateType = (INamedTypeSymbol)aggregateType.TypeArguments[0];
        }

        return (INamedTypeSymbol)aggregateType.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
    }

    private static void ExecuteCombined(
        SourceProductionContext spc,
        ImmutableArray<CandidateInfo?> direct,
        ImmutableArray<CandidateInfo?> refs,
        ImmutableArray<CandidateInfo?> snapshots)
    {
        ReportNonPublicHandlers(spc, direct, refs, snapshots);
        var valueTypesReportedAtUse = ReportValueTypeAggregatesAtUse(spc, refs, snapshots);

        var seen = new HashSet<string>();

        // Pipeline 1 candidates have priority.
        //
        // A self-aggregating type (or projection subclass) whose Apply/Create/etc. methods are
        // split across multiple `partial` declarations surfaces one candidate PER declaration that
        // carries a conventional method (jasperfx#432). Method collection is symbol-based
        // (classSymbol.GetMembers()), so every candidate for the same type already holds the full,
        // identical method set — emitting more than one would re-add the same hintName and trip the
        // driver's "hintName must be unique" guard (CS8785). Dedupe so each (aggregate type, identity)
        // emits exactly one evolver regardless of how many partial declarations contribute methods.
        //
        // The dedupe MUST use a set distinct from `seen`: `seen` is the cross-pipeline coordination set
        // and MarkSeen seeds it with BOTH the class symbol AND (for partial projections) the aggregate
        // type. jasperfx#432's original `seen.Add(SymbolKey(ClassSymbol))` guard therefore falsely
        // skipped a self-aggregating type whose key had already been added to `seen` by an earlier
        // candidate's MarkSeen (e.g. a projection subclass aggregating that same type) — dropping its
        // dispatcher entirely and surfacing at runtime as "No source-generated dispatcher found" for a
        // self-aggregating SingleStreamProjection<T, TId>. Keyed by (type, identity) to match the
        // emitted hintName granularity so distinct identities each still emit.
        var directEmitted = new HashSet<string>();
        var covered = CollectCoveredAggregates(direct, refs, snapshots);
        foreach (var info in direct)
        {
            if (info == null) continue;
            var emitKey = SymbolKey(info.ClassSymbol) + "::" +
                          (info.IdentityType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? "");
            if (!directEmitted.Add(emitKey)) continue;

            // JFXEVT020 (#1404): an evolver for a value-type aggregate cannot compile, so nothing is emitted.
            // A projection over one is reported on the projection; a self-aggregating record struct on its
            // declaration, unless a call site or parameter in this compilation already reported it.
            if (ValueTypeAggregateOf(info) is { } valueType)
            {
                if (info.Mode == CandidateMode.PartialProjection
                    || !valueTypesReportedAtUse.Contains(SymbolKey(valueType)))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.ValueTypeAggregate,
                        info.ClassSyntax.Identifier.GetLocation(),
                        valueType.Name));
                }

                continue;
            }

            MarkSeen(seen, info);
            if (SkipUnnameableSelfAggregate(spc, info, covered)) continue;
            Execute(spc, info);

            // A [BoundaryAggregate] keyed on a non-string Id also gets the string-keyed evolver the
            // DCB surface looks up (jasperfx#1184). Keyed into the same dedupe set, so partial
            // declarations of one boundary aggregate still emit it exactly once.
            if (info.BoundaryStringIdentity != null)
            {
                var twin = info.CloneAsBoundaryStringTwin();
                var twinKey = SymbolKey(twin.ClassSymbol) + "::" +
                              twin.IdentityType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                if (directEmitted.Add(twinKey)) Execute(spc, twin);
            }
        }

        // Pipeline 2: only for types not already handled by pipeline 1. A boundary model use is kept for the
        // boundary pass at the end (jasperfx#1454).
        foreach (var info in refs)
        {
            if (info == null || info.BoundaryUsage != null || ValueTypeAggregateOf(info) != null) continue;
            var key = SymbolKey(info.ClassSymbol);
            if (seen.Add(key) && !IsUnnameableSelfAggregate(info))
            {
                Execute(spc, info);
                directEmitted.Add(EmitKey(info));
            }
        }

        // Pipeline 3: emit one dispatcher per unique (TDoc, TId) pair that
        // Pipelines 1/2 didn't already cover. An aggregate without its own
        // Id property (e.g. `CountOfLetters` used only via
        // `AggregateStreamAsync<T>(streamId)`) can be invoked with multiple
        // stream identity types in the same compilation — a Guid stream in
        // one test, a string stream in another. We need one dispatcher per
        // (TDoc, TId) so the runtime's `[GeneratedEvolver]` attribute scan
        // finds the matching `IGeneratedSyncEvolver<TDoc, TId>` for each
        // configured StreamIdentity. Many call sites can share the same
        // (TDoc, TId) — emit once per unique pair so the SG doesn't trip
        // the "hintName must be unique" guard. See #297.
        var pipeline3Pairs = new System.Collections.Generic.HashSet<string>();
        foreach (var info in snapshots)
        {
            if (info == null || info.BoundaryUsage != null || ValueTypeAggregateOf(info) != null) continue;
            var classKey = info.ClassSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            // Skip aggregates whose closed-shape evolver was already covered
            // by Pipelines 1/2 — those don't depend on call-site TId hints.
            if (seen.Contains(classKey)) continue;

            // A call site inside a generic method can close the aggregate over its own type parameter
            // (`AggregateStreamAsync<Agg<T>>`), and one inside a type can name a private nested
            // aggregate. Neither can be named from the generated file. Skipped silently: the
            // declaration's own pipeline-1 analysis is where JFXEVT008 is reported. See #1194.
            if (IsUnnameableSelfAggregate(info)) continue;

            var idKey = info.IdentityType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? "";
            var pairKey = $"{classKey}::{idKey}";
            if (pipeline3Pairs.Add(pairKey))
            {
                Execute(spc, info);
                directEmitted.Add(pairKey);
            }
        }

        ExecuteBoundaryModels(spc, refs.Concat(snapshots), covered, directEmitted);
    }

    /// <summary>
    /// The boundary pass (jasperfx#1454): every type this compilation uses as a DCB boundary model — a
    /// <c>[DcbModel]</c>, <c>[BoundaryModel]</c> or <c>[ReadDcbModel]</c> parameter, an <c>IEventBoundary&lt;T&gt;</c>
    /// parameter, or a <c>FetchForWritingByTags&lt;T&gt;</c> / <c>AggregateByTagsAsync&lt;T&gt;</c> call — is a
    /// boundary aggregate, with or without <c>[BoundaryAggregate]</c>.
    ///
    /// <para>Last, and keyed by (type, identity) on the set every other pipeline records its emissions in, so a
    /// boundary use adds exactly what is missing: the <c>string</c>-keyed evolver of an identity-less type, or the
    /// <c>string</c>-keyed twin of one with another identity, and never a second copy of what a declaration,
    /// an aggregate parameter or a <c>Snapshot&lt;T&gt;</c>-style call already emitted. It runs after pipeline 3
    /// and marks nothing in <c>seen</c>, so it cannot stop pipeline 3 emitting an identity-less type's evolver
    /// for the stream identity a live aggregation call uses.</para>
    /// </summary>
    private static void ExecuteBoundaryModels(
        SourceProductionContext spc,
        IEnumerable<CandidateInfo?> candidates,
        HashSet<string> covered,
        HashSet<string> emitted)
    {
        var reported = new HashSet<string>();
        var registered = new HashSet<string>();

        foreach (var info in candidates)
        {
            if (info?.BoundaryUsage == null) continue;

            switch (info.Mode)
            {
                case CandidateMode.InvalidBoundaryAggregate:
                case CandidateMode.ForeignBoundaryModel:
                    // One report per type, at the first use. A partial projection in this compilation that
                    // aggregates the type may be what folds it, so say nothing then.
                    var key = SymbolKey(info.ClassSymbol);
                    if (covered.Contains(key) || !reported.Add(key)) continue;
                    Execute(spc, info);
                    break;

                case CandidateMode.SelfAggregating:
                case CandidateMode.SelfAggregatingEvolve:
                    if (info.ClassSymbol.IsValueType || IsUnnameableSelfAggregate(info)) continue;

                    if (emitted.Add(EmitKey(info))) Execute(spc, info);

                    if (info.BoundaryStringIdentity != null)
                    {
                        var twin = info.CloneAsBoundaryStringTwin();
                        if (emitted.Add(EmitKey(twin))) Execute(spc, twin);
                    }

                    RegisterBoundaryAggregate(spc, info, registered);
                    break;
            }
        }
    }

    /// <summary>
    /// <c>[assembly: GeneratedBoundaryAggregate(typeof(T))]</c>, once per inferred boundary aggregate, in a file of its
    /// own so it does not depend on which pipeline emitted the <c>string</c>-keyed evolver. An event store decides
    /// the identity of a boundary fetch's projection from it, through <c>BoundaryAggregates.IsBoundaryAggregate</c>,
    /// as it does from <c>[BoundaryAggregate]</c>; a type that carries the attribute needs nothing more.
    /// </summary>
    private static void RegisterBoundaryAggregate(SourceProductionContext spc, CandidateInfo info,
        HashSet<string> registered)
    {
        if (!info.BoundaryUsage!.MarkerAvailable) return;
        if (info.ClassSymbol.GetAttributes()
            .Any(a => a.AttributeClass?.Name is "BoundaryAggregateAttribute" or "BoundaryAggregate")) return;

        var key = SymbolKey(info.ClassSymbol);
        if (!registered.Add(key)) return;

        spc.AddSource(SafeHintName(info.ClassSymbol, ".BoundaryAggregate"), $$"""
            // <auto-generated/>
            // {{info.ClassSymbol.Name}} is a DCB boundary model: {{info.BoundaryUsage.Description}} (jasperfx#1454).
            [assembly: global::JasperFx.Events.Aggregation.GeneratedBoundaryAggregate(typeof({{key}}))]
            """);
    }

    private static string EmitKey(CandidateInfo info)
    {
        return SymbolKey(info.ClassSymbol) + "::" +
               (info.IdentityType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? "");
    }

    /// <summary>
    /// JFXEVT009 (#1196): one warning per non-public member that has the shape of a conventional
    /// handler. Every pipeline can reach the same aggregate, and a type split across partial
    /// declarations is analyzed once per declaration, so each member is reported once however many
    /// candidates carry it.
    /// </summary>
    private static void ReportNonPublicHandlers(
        SourceProductionContext spc,
        ImmutableArray<CandidateInfo?> direct,
        ImmutableArray<CandidateInfo?> refs,
        ImmutableArray<CandidateInfo?> snapshots)
    {
        var reported = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        foreach (var info in direct.Concat(refs).Concat(snapshots))
        {
            if (info == null) continue;

            foreach (var member in info.NonPublicHandlers)
            {
                if (!reported.Add(member.OriginalDefinition)) continue;

                var location = member.Locations.FirstOrDefault(l => l.IsInSource);
                if (location == null) continue;

                var isConstructor = member is IMethodSymbol { MethodKind: MethodKind.Constructor };
                var remedy = isConstructor
                    ? "Make it public if it should create the aggregate from that event."
                    : "Make it public, or rename it if it is not a handler.";

                spc.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.NonPublicHandler,
                    location,
                    member.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat),
                    remedy));
            }
        }
    }

    /// <summary>
    /// The value type a candidate would fold events into, or null when it is a reference type or the
    /// candidate emits no evolver. See #1404.
    /// </summary>
    private static INamedTypeSymbol? ValueTypeAggregateOf(CandidateInfo info)
    {
        return info.Mode switch
        {
            CandidateMode.ValueTypeAggregate => info.ClassSymbol,
            CandidateMode.SelfAggregating or CandidateMode.SelfAggregatingEvolve when info.ClassSymbol.IsValueType
                => info.ClassSymbol,
            CandidateMode.PartialProjection when info.AggregateType is { IsValueType: true } => info.AggregateType,
            _ => null
        };
    }

    /// <summary>
    /// JFXEVT020 (#1404) at each distinct place a call site or an <c>IRefersToAggregate</c> parameter names a
    /// value type as an aggregate. Returns the keys of the value types reported, so their declarations are
    /// not reported a second time.
    /// </summary>
    private static HashSet<string> ReportValueTypeAggregatesAtUse(
        SourceProductionContext spc,
        ImmutableArray<CandidateInfo?> refs,
        ImmutableArray<CandidateInfo?> snapshots)
    {
        var reportedTypes = new HashSet<string>();
        var reportedLocations = new HashSet<Location>();

        foreach (var info in refs.Concat(snapshots))
        {
            if (info?.UsageLocation == null || ValueTypeAggregateOf(info) is not { } valueType) continue;

            reportedTypes.Add(SymbolKey(valueType));
            if (!reportedLocations.Add(info.UsageLocation)) continue;

            spc.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.ValueTypeAggregate,
                info.UsageLocation,
                valueType.Name));
        }

        return reportedTypes;
    }

    private static bool IsSelfAggregatingMode(CandidateInfo info)
    {
        return info.Mode is CandidateMode.SelfAggregating or CandidateMode.SelfAggregatingEvolve;
    }

    /// <summary>
    /// A self-aggregating evolver is a <c>file</c>-scoped type at namespace level, registered by an
    /// assembly-level <c>typeof(...)</c>. Neither can name an open generic aggregate nor one behind
    /// private / protected, and emitting it anyway broke the consumer's build with CS0246 / CS0122
    /// inside a generated file. See #1194.
    /// </summary>
    private static bool IsUnnameableSelfAggregate(CandidateInfo info)
    {
        return IsSelfAggregatingMode(info)
               && EvolverCodeEmitter.DescribeWhyAggregateNotNameableFromFileScope(info.ClassSymbol) != null;
    }

    /// <summary>
    /// Skips a self-aggregating declaration the generated file cannot name, reporting JFXEVT008 unless
    /// another dispatcher in this compilation already covers it (see <see cref="CollectCoveredAggregates"/>).
    /// </summary>
    private static bool SkipUnnameableSelfAggregate(SourceProductionContext spc, CandidateInfo info,
        HashSet<string> covered)
    {
        if (!IsSelfAggregatingMode(info)) return false;

        var why = EvolverCodeEmitter.DescribeWhyAggregateNotNameableFromFileScope(info.ClassSymbol);
        if (why == null) return false;

        if (covered.Contains(SymbolKey(info.ClassSymbol))) return true;

        var remedy = info.ClassSymbol.TypeArguments.Any(a => a is ITypeParameterSymbol)
            ? "an evolver is generated instead for each closed form the generator sees, from a call such as "
              + $"Snapshot<{info.ClassSymbol.Name}<...>>() or AggregateStreamAsync<{info.ClassSymbol.Name}<...>>(), "
              + "or from a partial SingleStreamProjection over a closed form; fetching or projecting a form with "
              + "neither fails at runtime with 'No source-generated dispatcher found'"
            : "make it and its containing types internal or public, or dispatch it from a partial "
              + "SingleStreamProjection declared beside it, with every containing type declared partial";

        spc.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.UnnameableSelfAggregate,
            info.ClassSyntax.Identifier.GetLocation(),
            info.ClassSymbol.Name,
            why,
            remedy));

        return true;
    }

    /// <summary>
    /// Keys of the aggregate declarations that some other generated dispatcher in this compilation
    /// already reaches, so JFXEVT008 stays quiet for them: the aggregate of a partial projection (which
    /// can be dispatched from inside the user's own partial class, where a private aggregate is in
    /// scope), and the generic definition behind any closed form a call site or projection emits for.
    /// </summary>
    private static HashSet<string> CollectCoveredAggregates(
        ImmutableArray<CandidateInfo?> direct,
        ImmutableArray<CandidateInfo?> refs,
        ImmutableArray<CandidateInfo?> snapshots)
    {
        var covered = new HashSet<string>();

        void cover(INamedTypeSymbol type)
        {
            covered.Add(SymbolKey(type));
            covered.Add(SymbolKey(type.OriginalDefinition));
        }

        foreach (var info in direct)
        {
            if (info is { Mode: CandidateMode.PartialProjection, AggregateType: not null } && info.Methods.Count > 0)
            {
                cover(info.AggregateType);
            }
        }

        foreach (var info in refs.Concat(snapshots))
        {
            if (info == null || !IsSelfAggregatingMode(info) || IsUnnameableSelfAggregate(info)
                || ValueTypeAggregateOf(info) != null) continue;
            cover(info.ClassSymbol);
        }

        return covered;
    }

    private static void MarkSeen(HashSet<string> seen, CandidateInfo info)
    {
        seen.Add(SymbolKey(info.ClassSymbol));

        if (info.Mode == CandidateMode.PartialProjection && info.AggregateType != null && info.Methods.Count > 0)
        {
            seen.Add(SymbolKey(info.AggregateType));
        }
    }

    private static string SymbolKey(INamedTypeSymbol symbol)
    {
        return symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    private static void Execute(SourceProductionContext context, CandidateInfo info)
    {
        switch (info.Mode)
        {
            case CandidateMode.PartialProjection:
                EmitPartialProjection(context, info);
                break;

            case CandidateMode.SelfAggregating:
                EmitSelfAggregating(context, info);
                break;

            case CandidateMode.SelfAggregatingEvolve:
                EmitSelfAggregatingEvolve(context, info);
                break;

            case CandidateMode.EventProjection:
                EmitEventProjection(context, info);
                break;

            case CandidateMode.EventProjectionTypeRegistrationOnly:
                EmitEventProjectionTypeRegistration(context, info);
                break;

            case CandidateMode.InvalidBoundaryAggregate:
                // [BoundaryAggregate] is an explicit opt-in, so a type carrying it that generates
                // nothing is unambiguously wrong — unlike a bare no-Id aggregate, where silence is
                // correct because a missing Id is more likely a mistake than an intentional boundary
                // aggregate. Without this the failure first appears as an InvalidProjectionException
                // from FetchForWritingByTags<T>, naming neither the type nor the reason. See #730.
                // A use as a DCB boundary model is just as explicit, and is reported where it is, naming
                // it (jasperfx#1454).
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.BoundaryAggregateWithoutEvolver,
                    info.BoundaryUsage?.Location ?? info.ClassSyntax.Identifier.GetLocation(),
                    info.ClassSymbol.Name,
                    info.BoundaryUsage == null
                        ? "is marked [BoundaryAggregate]"
                        : $"is used as a DCB boundary model by {info.BoundaryUsage.Description}"));
                break;

            case CandidateMode.ForeignBoundaryModel:
                // jasperfx#1454: the evolver would have to be emitted into the type's own assembly, which
                // cannot see this use.
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.ForeignBoundaryModel,
                    info.BoundaryUsage!.Location,
                    info.ClassSymbol.Name,
                    info.BoundaryUsage.Description,
                    info.ClassSymbol.ContainingAssembly?.Name ?? "another assembly"));
                break;

            case CandidateMode.NonPublicHandlersOnly:
                // Nothing to emit: the only thing to say about it is JFXEVT009, reported for every
                // candidate up front in ReportNonPublicHandlers. See #1196.
                break;

            case CandidateMode.None:
                // The only remaining reason an analyzed candidate lands here is a non-partial
                // EventProjection subclass: its dispatcher IS an ApplyAsync override written into the
                // user's class, so `partial` is genuinely required (unlike the aggregation subclasses,
                // whose dispatcher is a standalone file-scoped evolver — see AnalyzeProjectionSubclass).
                if (!info.IsPartial
                    && info.ClassSymbol != null
                    && AggregateAnalyzer.FindEventProjectionBase(info.ClassSymbol) != null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.NotPartial,
                        info.ClassSyntax.Identifier.GetLocation(),
                        info.ClassSymbol.Name,
                        $"'{info.ClassSymbol.Name}' is not declared partial",
                        "an EventProjection's ApplyAsync dispatcher is generated as an override on the projection class itself"));
                }
                break;
        }
    }

    private static string SafeHintName(INamedTypeSymbol symbol, string suffix)
    {
        var fullName = SanitizeHintNamePart(symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        return $"{fullName}{suffix}.g.cs";
    }

    private static string SanitizeHintNamePart(string value)
    {
        var builder = new StringBuilder(value.Length);

        foreach (var ch in value)
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        }

        return builder.ToString();
    }

    /// <summary>
    /// Self-aggregating evolvers emitted via Pipeline 3 (Snapshot/LiveStream/
    /// AggregateStreamAsync call sites) can target the same aggregate with
    /// multiple TId types depending on the configured StreamIdentity. Include
    /// TId in the hint name so two emissions for the same TDoc but different
    /// TId (e.g. `CountOfLetters` with Guid AND string) don't trip the
    /// "hintName must be unique" guard. See #297.
    /// </summary>
    private static string SafeSelfAggregatingHintName(CandidateInfo info, string suffix)
    {
        var typeName = info.ClassSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var idName = info.IdentityType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty;
        return $"{SanitizeHintNamePart(typeName + "_" + idName)}{suffix}.g.cs";
    }

    private static void EmitPartialProjection(SourceProductionContext context, CandidateInfo info)
    {
        if (info.Methods.Count == 0) return;

        // Nearly every projection is dispatched by a standalone file-scoped evolver that needs nothing
        // from the user's declaration — including the DI-activated shape, which since #653 receives the
        // registered projection through the evolver's constructor. What is left needing the dispatcher
        // written into the projection class itself is what a separate file cannot name: a generic
        // projection, or one behind private/protected. Those need `partial` there and on every
        // containing type. Fail loudly when it is missing; the alternative is CS0260 inside a file the
        // consumer cannot edit.
        if (EvolverCodeEmitter.RequiresMemberInjection(info))
        {
            var missing = EvolverCodeEmitter.DescribeMissingPartialDeclaration(info);
            if (missing != null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.NotPartial,
                    info.ClassSyntax.Identifier.GetLocation(),
                    info.ClassSymbol.Name,
                    missing,
                    DescribeWhyMemberInjectionIsNeeded(info)));
                return;
            }
        }

        var source = EvolverCodeEmitter.EmitPartialProjection(info);
        context.AddSource(SafeHintName(info.ClassSymbol, ".Evolver"), source);
    }

    /// <summary>
    /// The half of JFXEVT003 that tells the user WHY the dispatcher has to live in their own class,
    /// so "declare it partial" does not read as an arbitrary framework demand. Only one reason remains
    /// since #653 handed the evolver the registered projection: the generator cannot name the
    /// projection from a separate file.
    /// </summary>
    private static string DescribeWhyMemberInjectionIsNeeded(CandidateInfo info)
    {
        return $"{EvolverCodeEmitter.DescribeWhyNotNameableFromFileScope(info.ClassSymbol)}, "
               + "so the dispatcher cannot be generated as a separate type";
    }

    private static void EmitEventProjection(SourceProductionContext context, CandidateInfo info)
    {
        if (info.Methods.Count == 0) return;

        var source = EvolverCodeEmitter.EmitEventProjectionPartial(info);
        context.AddSource(SafeHintName(info.ClassSymbol, ".EventProjection"), source);
    }

    private static void EmitEventProjectionTypeRegistration(SourceProductionContext context, CandidateInfo info)
    {
        // A non-partial projection cannot receive the generated PublishedTypes() override. Say so once,
        // naming what went unregistered, rather than skipping in silence. The per-operation JFXEVT005
        // notes are suppressed here — nothing at all is being registered for this projection, so
        // pointing at individual unregistrable calls would only add noise. See #654.
        if (!info.IsPartial)
        {
            if (info.DiscoveredPublishedTypes.Count > 0)
            {
                var typeList = string.Join(", ", info.DiscoveredPublishedTypes
                    .Select(t => $"'{t.Name}'")
                    .Distinct());

                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.UnregisteredPublishedTypes,
                    info.ClassSyntax.Identifier.GetLocation(),
                    info.ClassSymbol.Name,
                    typeList));
            }

            return;
        }

        foreach (var unresolved in info.UnresolvedDocumentOperations)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.UnregistrableDocumentOperation,
                unresolved.Location,
                info.ClassSymbol.Name,
                unresolved.MethodName,
                unresolved.DocumentTypeDisplay));
        }

        if (info.DiscoveredPublishedTypes.Count == 0) return;

        var source = EvolverCodeEmitter.EmitEventProjectionTypeRegistrationPartial(info);
        context.AddSource(SafeHintName(info.ClassSymbol, ".TypeRegistration"), source);
    }

    private static void EmitSelfAggregatingEvolve(SourceProductionContext context, CandidateInfo info)
    {
        if (info.EvolveMethod == null) return;

        // Must be able to infer identity
        if (info.IdentityType == null)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.CannotInferIdentity,
                info.ClassSyntax.Identifier.GetLocation(),
                info.ClassSymbol.Name));
            return;
        }

        var source = EvolverCodeEmitter.EmitSelfAggregatingEvolveEvolver(info);
        context.AddSource(SafeSelfAggregatingHintName(info, "EvolveEvolver"), source);
    }

    private static void EmitSelfAggregating(SourceProductionContext context, CandidateInfo info)
    {
        if (info.Methods.Count == 0 && info.EventConstructors.Count == 0) return;

        // Async self-aggregating Apply/Create methods (e.g. a
        // `static async Task<T> Create(SomeEvent, IQuerySession)` that does
        // a DB lookup during creation) are now supported via
        // EmitSelfAggregatingEvolveAsync — the SG emits
        // IGeneratedAsyncEvolver. See #297.

        // Must be able to infer identity
        if (info.IdentityType == null)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.CannotInferIdentity,
                info.ClassSyntax.Identifier.GetLocation(),
                info.ClassSymbol.Name));
            return;
        }

        var source = EvolverCodeEmitter.EmitSelfAggregatingEvolver(info);
        context.AddSource(SafeSelfAggregatingHintName(info, "Evolver"), source);
    }
}
