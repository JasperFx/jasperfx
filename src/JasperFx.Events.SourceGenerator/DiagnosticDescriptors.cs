using Microsoft.CodeAnalysis;

namespace JasperFx.Events.SourceGenerator;

internal static class DiagnosticDescriptors
{
    /// <summary>
    ///     Every descriptor's help link is its row on the Build Diagnostics page, which ends with the callout
    ///     naming the AI skill that covers these diagnostics (jasperfx#1341).
    /// </summary>
    private const string HelpLinkRoot = "https://shared-libs.jasperfx.net/codegen/diagnostics#";

    public static readonly DiagnosticDescriptor CannotInferIdentity = new(
        id: "JFXEVT002",
        title: "Cannot infer identity type",
        messageFormat: "Cannot infer identity type for '{0}'; add [AggregateIdentity] or an Id property",
        helpLinkUri: HelpLinkRoot + "jfxevt002",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    /// <summary>
    /// The projection has conventional methods the generator cannot dispatch without a second
    /// declaration of the user's class. There is no runtime fallback for this — the projection throws
    /// <c>InvalidProjectionException</c> when the store is built (see
    /// <c>JasperFxAggregationProjectionBase.AssembleAndAssertValidity</c>) — so this is an error rather
    /// than the Info-level "falling back to runtime expression compilation" note it used to be. That
    /// message described the pre-2.0 FEC fallback, which the 9.0 projections rework deleted, and Info
    /// severity kept it out of CLI builds entirely.
    /// </summary>
    public static readonly DiagnosticDescriptor NotPartial = new(
        id: "JFXEVT003",
        title: "Projection must be declared partial",
        messageFormat:
            "No dispatcher can be generated for projection '{0}' because {1} — {2}. Conventional Apply/Create/ShouldDelete methods are dispatched by the compile-time source generator and there is no runtime fallback.",
        helpLinkUri: HelpLinkRoot + "jfxevt003",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// An EventProjection's explicit ApplyAsync writes a document whose type the generator cannot
    /// name, so no published-type registration is emitted for it. Silent otherwise: the store will
    /// still provision that document's storage on demand, and only the ahead-of-time surfaces
    /// (schema creation, known document types, rebuild teardown) come up short.
    /// </summary>
    public static readonly DiagnosticDescriptor UnregistrableDocumentOperation = new(
        id: "JFXEVT005",
        title: "Document type cannot be registered from this operation",
        messageFormat:
            "'{0}' calls {1} on its session with document type '{2}', which cannot be registered as a published type; call it with a concrete document type so the projection registers it",
        helpLinkUri: HelpLinkRoot + "jfxevt005",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true);

    /// <summary>
    /// An EventProjection with an explicit <c>ApplyAsync</c> writes documents the generator can name,
    /// but the registration is a <c>PublishedTypes()</c> override emitted into the projection class, so
    /// a non-partial projection cannot receive one. Warning rather than error: nothing fails at runtime,
    /// the store provisions that document's storage on demand, and only the ahead-of-time surfaces
    /// (schema creation, known document types, rebuild teardown) come up short. Before this the skip was
    /// entirely silent. See #654.
    /// </summary>
    public static readonly DiagnosticDescriptor UnregisteredPublishedTypes = new(
        id: "JFXEVT006",
        title: "Published document types cannot be registered",
        messageFormat:
            "'{0}' writes document type(s) {1} from its ApplyAsync override, but is not declared partial, so they are not registered as published types; declare the projection partial, or register them with RegisterPublishedType",
        helpLinkUri: HelpLinkRoot + "jfxevt006",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    /// <summary>
    /// A type carries <c>[BoundaryAggregate]</c> but the generator found nothing to fold events with,
    /// so no evolver is emitted and <c>FetchForWritingByTags&lt;T&gt;</c> will throw
    /// <c>InvalidProjectionException: No source-generated dispatcher found</c> the first time the type
    /// is fetched.
    /// </summary>
    /// <remarks>
    /// Error rather than warning, and unlike a bare no-<c>Id</c> aggregate — where silence is correct,
    /// because a missing <c>Id</c> is far more likely a mistake than an intentional boundary aggregate
    /// (#324) — this attribute is an explicit opt-in. A type carrying it and generating nothing is
    /// unambiguously wrong, and the runtime failure it produces arrives at fetch time naming neither
    /// the type nor the reason. See #730.
    /// <para>
    /// Since jasperfx#1454 a type is also a boundary aggregate when this compilation uses it as a DCB boundary
    /// model (a <c>[DcbModel]</c>, <c>[BoundaryModel]</c> or <c>[ReadDcbModel]</c> parameter, an
    /// <c>IEventBoundary&lt;T&gt;</c> parameter, or a <c>FetchForWritingByTags&lt;T&gt;</c> /
    /// <c>AggregateByTagsAsync&lt;T&gt;</c> call). That use is just as explicit, so the same error is reported
    /// there, naming it. {1} is "is marked [BoundaryAggregate]" or "is used as a DCB boundary model by ...".
    /// </para>
    /// </remarks>
    public static readonly DiagnosticDescriptor BoundaryAggregateWithoutEvolver = new(
        id: "JFXEVT007",
        title: "Boundary aggregate has nothing to fold events with",
        messageFormat:
            "'{0}' {1} but declares no Evolve method and no conventional Apply/Create methods, so no evolver can be generated and fetching it by tags will fail at runtime",
        helpLinkUri: HelpLinkRoot + "jfxevt007",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// A self-aggregating type has conventional methods, but its evolver would be a <c>file</c>-scoped
    /// type at namespace level registered by an assembly-level <c>typeof(...)</c>, and neither can name an
    /// open generic type (CS0246) or one behind <c>private</c> / <c>protected</c> (CS0122). Before #1194
    /// the generator emitted that code anyway and broke the consumer's build inside a file they cannot
    /// edit. Now nothing is emitted from the declaration and this explains what does reach it.
    /// </summary>
    /// <remarks>
    /// Warning rather than error: the build is fine, and the type may never be fetched or projected on
    /// its own. Not reported at all when the same compilation already generates a dispatcher that covers
    /// the type — a closed form of a generic aggregate from a <c>Snapshot&lt;T&gt;</c>-style call site, or
    /// a partial projection over it — because then nothing is missing.
    /// </remarks>
    public static readonly DiagnosticDescriptor UnnameableSelfAggregate = new(
        id: "JFXEVT008",
        title: "Aggregate type cannot be named by a generated evolver",
        messageFormat:
            "No evolver is generated from '{0}' because {1}, so a generated file cannot name it; {2}",
        helpLinkUri: HelpLinkRoot + "jfxevt008",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    /// <summary>
    /// A method on a projection or self-aggregating type has the name and parameter shape of a
    /// conventional handler (Apply, Create, ShouldDelete, or Project / Create / Transform on an
    /// EventProjection), or a constructor has the shape of an implicit Create, but it is not public.
    /// Generated dispatch calls public members only, so the projection compiles, runs and never applies
    /// that event. Before generated dispatch handlers were found by reflection, so this is exactly the
    /// shape an upgrade leaves behind. See #1196.
    /// </summary>
    /// <remarks>
    /// Warning rather than error, so a deliberately private helper that happens to be called Apply can
    /// be suppressed, renamed, or marked [JasperFxIgnore].
    /// </remarks>
    public static readonly DiagnosticDescriptor NonPublicHandler = new(
        id: "JFXEVT009",
        title: "Conventional projection handler is not public",
        messageFormat: "'{0}' looks like a projection handler but is not public, so it will not be called. {1}",
        helpLinkUri: HelpLinkRoot + "jfxevt009",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    // ── Natural keys (JFXEVT010-015). The runtime raises the same per-aggregate problems from
    //    AssembleAndAssertValidity; these move them to build time, and add the cross-projection checks
    //    on SourceProjection that the runtime can only make once every projection is registered. ──

    /// <summary>
    /// More than one owned natural key on one aggregate. Discovery refuses it at configuration time, and
    /// this reports it at build time.
    /// </summary>
    public static readonly DiagnosticDescriptor MultipleOwnedNaturalKeys = new(
        id: "JFXEVT010",
        title: "An aggregate can own at most one natural key",
        messageFormat:
            "'{0}' marks both '{1}' and '{2}' with [NaturalKey], but an aggregate can own at most one natural key; map the others to the projection that owns them with [MappedNaturalKey<T>]",
        helpLinkUri: HelpLinkRoot + "jfxevt010",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// Fetching by natural key is keyed on the .NET type of the key, so two keys of one type on the same
    /// aggregate would be indistinguishable.
    /// </summary>
    public static readonly DiagnosticDescriptor DuplicateNaturalKeyType = new(
        id: "JFXEVT011",
        title: "Natural keys on one aggregate need distinct types",
        messageFormat:
            "'{0}' has natural keys '{1}' and '{2}' of the same type '{3}'; every natural key on an aggregate needs a distinct type, so wrap one of them in its own strong-typed identifier",
        helpLinkUri: HelpLinkRoot + "jfxevt011",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NaturalKeySourceIsSelf = new(
        id: "JFXEVT012",
        title: "A natural key cannot be mapped to its own aggregate",
        messageFormat:
            "Natural key '{0}.{1}' names its own aggregate as its source projection; remove the source projection to make it an owned key",
        helpLinkUri: HelpLinkRoot + "jfxevt012",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// The source is neither an aggregate projection nor an aggregate with an owned [NaturalKey], so
    /// there is no lookup to resolve the mapped key through.
    /// </summary>
    public static readonly DiagnosticDescriptor NaturalKeySourceHasNoKey = new(
        id: "JFXEVT013",
        title: "The source projection of a mapped natural key has no natural key",
        messageFormat:
            "Natural key '{0}.{1}' is mapped to '{2}', which {3}",
        helpLinkUri: HelpLinkRoot + "jfxevt013",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    /// Mapped keys resolve through exactly one lookup table, the one the source owns, so a source whose
    /// key of that type is itself mapped cannot serve it.
    /// </summary>
    public static readonly DiagnosticDescriptor NaturalKeySourceIsMapped = new(
        id: "JFXEVT014",
        title: "Mapped natural keys cannot be chained",
        messageFormat:
            "Natural key '{0}.{1}' is mapped to '{2}', whose '{3}' key is itself mapped; map it to the projection that owns the key instead",
        helpLinkUri: HelpLinkRoot + "jfxevt014",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NaturalKeySourceTypeMismatch = new(
        id: "JFXEVT015",
        title: "A mapped natural key must have the type of its source's natural key",
        messageFormat:
            "Natural key '{0}.{1}' has type '{2}', but its source '{3}' owns natural key '{4}' of type '{5}'; declare it as '{5}', or map it to a projection that owns a key of type '{2}'",
        helpLinkUri: HelpLinkRoot + "jfxevt015",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    ///     An owned natural key that nothing in this project sets: no <c>[NaturalKeySource]</c> method and no
    ///     <c>NaturalKeyFor()</c> registration. The runtime refuses it when the projection is registered.
    ///
    ///     <para>Off by default (jasperfx#1287). A registration can be made where no analyzer can see it: in
    ///     another assembly that declares the projection or calls <c>NaturalKeyFor()</c>, in a referenced
    ///     library's generic helper, or through <c>IAggregateProjection.NaturalKeyDefinition</c>. So the check
    ///     only holds for a project that contains every natural key registration for its aggregates, and the
    ///     project says so by turning it on: <c>dotnet_diagnostic.JFXEVT018.severity = warning</c>. Even then it
    ///     stays silent wherever this project itself could register a mapping it cannot attribute, such as a
    ///     <c>NaturalKeyFor()</c> call in generic code or any direct <c>AddOrReplaceMapping()</c> call.</para>
    /// </summary>
    public static readonly DiagnosticDescriptor UnsetNaturalKey = new(
        id: "JFXEVT018",
        title: "A natural key must be set by an event",
        messageFormat:
            "Natural key '{0}.{1}' is never set by any event in this project, so its lookup would never be written; mark a method that derives it from an event with [NaturalKeySource], or register the mapping with NaturalKeyFor(x => x.SetBy<TEvent>(...))",
        helpLinkUri: HelpLinkRoot + "jfxevt018",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: false);

    // ── Wolverine's [WriteAggregate<TKey>] / [ReadAggregate<TKey>] / [WriteModel<TKey>] / [ReadModel<TKey>]
    //    (JFXEVT016-017). Matched by name, so this analyzer needs no reference to Wolverine. The named key
    //    type has to be one the aggregate declares, which is all attributes the checks above already read;
    //    Wolverine checks the same at codegen against the registered projections. ──

    /// <summary>
    ///     A handler parameter names a natural key type its aggregate does not have.
    /// </summary>
    public static readonly DiagnosticDescriptor ModelNaturalKeyNotFound = new(
        id: "JFXEVT016",
        title: "The natural key type named for a model must be one of the model's natural keys",
        messageFormat: "Parameter '{0}' names natural key type '{1}', but '{2}' {3}",
        helpLinkUri: HelpLinkRoot + "jfxevt016",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>
    ///     A handler parameter names <c>TKey?</c> as the natural key type. The key is <c>TKey</c>; a <c>TKey?</c>
    ///     member is still matched to it.
    /// </summary>
    public static readonly DiagnosticDescriptor ModelNaturalKeyIsNullable = new(
        id: "JFXEVT017",
        title: "Name a natural key by its non-nullable type",
        messageFormat:
            "Parameter '{0}' names natural key type '{1}'; name '{2}' instead, which a '{1}' member is still matched to",
        helpLinkUri: HelpLinkRoot + "jfxevt017",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    // ── Value-type aggregates (JFXEVT020, jasperfx#1404) ──

    /// <summary>
    ///     A <c>struct</c> or <c>record struct</c> used as an event-sourced aggregate: registered with a
    ///     <c>Snapshot&lt;T&gt;</c>-style call, named by an <c>IRefersToAggregate</c> parameter, folded by a
    ///     projection, or declared with conventional <c>Apply</c> / <c>Create</c> / <c>Evolve</c> methods on a
    ///     <c>record struct</c>. The evolver the generator would emit cannot compile for a value type
    ///     (<c>T?</c> becomes <c>Nullable&lt;T&gt;</c>, and the body tests <c>snapshot == null</c>), so before
    ///     this the consumer's build failed with CS0535 inside a generated file.
    /// </summary>
    /// <remarks>
    ///     Error, and the evolver is not emitted. Value-type aggregates aren't supported by Marten, Polecat or
    ///     Fisher in any case: <c>StartStream&lt;T&gt;</c>, <c>AggregateStreamAsync&lt;T&gt;</c>,
    ///     <c>FetchForWriting&lt;T&gt;</c> and <c>FetchLatest&lt;T&gt;</c> are <c>where T : class</c>, and there
    ///     is no runtime fallback for <c>Snapshot&lt;TStruct&gt;()</c> (wolverine#6490).
    /// </remarks>
    public static readonly DiagnosticDescriptor ValueTypeAggregate = new(
        id: "JFXEVT020",
        title: "Event-sourced aggregates must be reference types",
        messageFormat:
            "Aggregate type '{0}' is a value type; event-sourced aggregates must be reference types (class or record), so no evolver is generated for it. Declare '{0}' as a class or a record class instead of a struct or record struct.",
        helpLinkUri: HelpLinkRoot + "jfxevt020",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    // ── Boundary models from another assembly (JFXEVT022, jasperfx#1454) ──

    /// <summary>
    ///     A type this compilation uses as a DCB boundary model, declared in another assembly, with neither
    ///     <c>[BoundaryAggregate]</c> nor an identity of its own. The generator infers a boundary aggregate from its
    ///     use, but only for a type declared in the same compilation: the runtime finds a generated evolver in the
    ///     aggregate's own assembly (and the fetching projection's, which for a DCB fetch is the store's), and that
    ///     assembly's generator cannot see this use. So the explicit attribute is still needed there.
    /// </summary>
    /// <remarks>
    ///     A warning rather than an error: the other assembly may have the evolver by some other means this
    ///     compilation cannot see, and an upgrade must not break a build that runs.
    /// </remarks>
    public static readonly DiagnosticDescriptor ForeignBoundaryModel = new(
        id: "JFXEVT022",
        title: "A DCB boundary model from another assembly needs [BoundaryAggregate]",
        messageFormat:
            "'{0}' is used as a DCB boundary model by {1}, but it is declared in '{2}', and the source generator can only infer a boundary aggregate from a use in the type's own assembly; mark '{0}' [BoundaryAggregate] in '{2}', or fetching it by tags will fail at runtime with 'No source-generated dispatcher found'",
        helpLinkUri: HelpLinkRoot + "jfxevt022",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    // ── [DcbTag] (JFXEVT019, jasperfx#1342) ──

    /// <summary>
    ///     A <c>[DcbTag]</c> member the generated reader cannot read. The runtime refuses the same member when it reads
    ///     the event by reflection, so this is the same failure, at compile time.
    /// </summary>
    public static readonly DiagnosticDescriptor UnreadableDcbTagMember = new(
        id: "JFXEVT019",
        title: "A [DcbTag] member must be a readable instance property or field",
        messageFormat:
            "[DcbTag] on '{0}.{1}' cannot be read because the member {2}; a DCB tag is read from a public or internal instance property or field whose type is accessible in this assembly",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkRoot + "jfxevt019");

    // ── [DcbTag] tag type discovery (JFXEVT021, jasperfx#1451) ──
    //    A [DcbTag] member whose type is a single-value wrapper around something a tag can't hold. Discovery skips it
    //    at runtime with a logged warning, and a store refuses it when it is registered by hand, so this only moves the
    //    news to build time. A warning, not an error: nothing was generated wrong, and an upgrade must not break a build.
    public static readonly DiagnosticDescriptor UnsupportedDcbTagValueType = new(
        id: "JFXEVT021",
        title: "A [DcbTag] member's tag type wraps a value a tag can't hold",
        messageFormat:
            "[DcbTag] on '{0}.{1}' has the tag type '{2}', which wraps a '{3}'; a DCB tag value must be a string, Guid, int, long, short or DateOnly, so the tag type is not discovered",
        category: "JasperFx.Events",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLinkRoot + "jfxevt021");
}
