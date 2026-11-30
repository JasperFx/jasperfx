namespace JasperFx.Documents;

/// <summary>
/// Store-agnostic, read-only query surface over a document store's stored documents (#544 / #545,
/// JasperFx/CritterWatch). Mirrors the role <c>JasperFx.Events.IEventStore</c> plays for event streams:
/// it lets a monitoring console (which must not reference Marten / Polecat directly) browse, page, and
/// fetch stored documents as JSON regardless of the backing store. Implemented by Marten, Polecat and
/// Fisher and registered in DI; consumers use the graceful-no-op pattern
/// (<c>services.GetServices&lt;IDocumentStoreDiagnostics&gt;()</c> is empty on a store that predates this,
/// so the feature degrades to "not available").
/// </summary>
/// <remarks>
/// <para>
/// <b>Defined semantics (jasperfx#870).</b> The three implementations used to disagree on every one of
/// these, so they are now part of the contract and pinned by <c>DocumentStoreDiagnosticsCompliance</c>:
/// </para>
/// <list type="bullet">
/// <item><description><b>Soft deletes.</b> <see cref="QueryDocumentsAsync"/> excludes soft-deleted rows
/// unless <see cref="DocumentQueryOptions.IncludeSoftDeleted"/> is set. A load by id
/// (<see cref="LoadDocumentAsync"/>) is explicit, so it returns a soft-deleted row flagged with
/// <see cref="StoredDocument.IsDeleted"/> rather than hiding it.</description></item>
/// <item><description><b>Hierarchies.</b> The result is filtered to the requested type: naming a
/// sub-class returns only that sub-class's rows, naming the root returns every row in the table
/// (each of them <em>is</em> a root). <see cref="StoredDocument.DocumentType"/> says which.</description></item>
/// <item><description><b>Tenancy.</b> A null, empty or whitespace tenant id means the default tenant —
/// never "all tenants", and never a tenant literally named <c>""</c>. See
/// <see cref="DocumentQueryOptions.NormalizeTenantId"/>. For database-per-tenant the implementation
/// targets that tenant's physical database. Reading every tenant is its own explicit request,
/// <see cref="DocumentQueryOptions.AllTenants"/> (jasperfx#928), and a query-only one: a load by id
/// stays single-tenant.</description></item>
/// <item><description><b>Identity.</b> An id arrives as text and is converted to the mapping's stored
/// identity type before it is compared, so the comparison can use the primary-key index and so an
/// upper-case Guid still matches.</description></item>
/// <item><description><b>Unknown type names</b> read as empty — an empty page, a null load — rather than
/// failing.</description></item>
/// </list>
/// <para>
/// <b>Type names.</b> <see cref="DocumentTypeRef.TypeName"/> is the type's
/// <c>FullNameInCode()</c>, and every member taking a <c>documentTypeName</c> accepts that spelling for
/// both mapped roots and registered sub-classes. Stores may additionally accept the short name or alias.
/// </para>
/// <para>
/// <b>Growing this contract (jasperfx#931, jasperfx#933).</b> A member added after the contract first
/// shipped carries a default implementation. The stores implement this interface on their
/// <c>DocumentStore</c>, and every store declares an open-ended JasperFx range, so a store build compiled
/// against an older JasperFx is routinely loaded beside a newer one; a new abstract member turns that
/// into a <see cref="TypeLoadException"/> at startup that restore and build never report. A default
/// either answers the part that is answerable without the store, or throws
/// <see cref="NotSupportedException"/> naming the implementing type, so only a caller of the new member
/// fails. The shared compliance suite is what holds a current store to the real behavior.
/// </para>
/// </remarks>
public interface IDocumentStoreDiagnostics
{
    /// <summary>
    /// Stable URI identifying the store this surface reads (jasperfx#870 §2). Marten and Polecat register
    /// one <see cref="IDocumentStoreDiagnostics"/> for the main store and another per ancillary store, so
    /// <c>GetService&lt;IDocumentStoreDiagnostics&gt;()</c> alone cannot target a particular one.
    /// </summary>
    /// <remarks>
    /// Must equal the same store's <c>JasperFx.Events.IDocumentStoreUsageSource.Subject</c> — the value a
    /// console already reads off <c>DocumentStoreUsage.SubjectUri</c> — so the two can be paired without
    /// a lookup table. On every current store the <c>DocumentStore</c> implements both interfaces, and a
    /// single <c>Subject</c> property satisfies them together.
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// From the default implementation only, on a store built against a JasperFx older than 2.77.
    /// </exception>
    Uri Subject
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IDocumentStoreDiagnostics)}.{nameof(Subject)}, which was added in JasperFx 2.77. The store was built against an older JasperFx; upgrade the store package to a version built against JasperFx 2.77 or later.");

    /// <summary>
    /// The document types this store can query (CLR type name + table alias + schema), so a
    /// console can populate a type picker without a separate metadata round-trip.
    /// </summary>
    /// <remarks>
    /// <b>Sub-classes are listed (jasperfx#932).</b> Every mapped root is listed, and so is every
    /// sub-class registered under one, because every member taking a <c>documentTypeName</c> already
    /// accepts a sub-class name and narrows to its rows — a picker that could not offer it would hide a
    /// capability the contract guarantees. A sub-class entry names its mapped root in
    /// <see cref="DocumentTypeRef.RootTypeName"/>, so a picker can group or indent it; a root leaves it
    /// <see langword="null"/>. Pinned by <c>DocumentStoreDiagnosticsCompliance</c>.
    /// </remarks>
    Task<IReadOnlyList<DocumentTypeRef>> DocumentTypesAsync(CancellationToken token = default);

    /// <summary>
    /// A page of documents of the named type, each as raw JSON plus its metadata, and the total matching
    /// count.
    /// </summary>
    /// <remarks>
    /// An implementation that does not understand a criterion on <paramref name="options"/> — most likely
    /// <see cref="DocumentQueryOptions.Where"/> or <see cref="DocumentQueryOptions.OrderBy"/> — must throw
    /// <see cref="DocumentCriteriaNotSupportedException"/>. Silently returning the unfiltered page is the
    /// one wrong answer: a console cannot tell it apart from a filter that matched everything.
    /// <see cref="DocumentQueryOptions.AllTenants"/> is held to the same rule — see there.
    /// </remarks>
    Task<DocumentQueryResult> QueryDocumentsAsync(
        string documentTypeName, DocumentQueryOptions options, CancellationToken token = default);

    /// <summary>
    /// One document of the named type by its string id, as raw JSON, or <see langword="null"/> when
    /// not found. Reads the default tenant.
    /// </summary>
    /// <remarks>
    /// Superseded by <see cref="LoadDocumentAsync"/>, which takes a tenant and returns metadata. The
    /// default implementation forwards there, so a store implements the load once. A store built against
    /// a JasperFx older than 2.77 implements this member and not that one, and the default of
    /// <see cref="LoadDocumentAsync"/> forwards back here for exactly that case.
    /// </remarks>
    async Task<string?> LoadDocumentJsonAsync(
        string documentTypeName, string id, CancellationToken token = default)
        => (await LoadDocumentAsync(documentTypeName, id, null, token).ConfigureAwait(false))?.Json;

    /// <summary>
    /// One document of the named type by its string id, with its metadata, or <see langword="null"/>
    /// when not found (jasperfx#870 §3).
    /// </summary>
    /// <param name="documentTypeName">The document type — see the type-name rule on the interface.</param>
    /// <param name="id">The id as text; converted to the stored identity type before comparison.</param>
    /// <param name="tenantId">
    /// The tenant to read. Null, empty or whitespace means the default tenant, exactly as it does for
    /// <see cref="DocumentQueryOptions.TenantId"/>.
    /// </param>
    /// <param name="token">Cancellation.</param>
    /// <remarks>
    /// <para>
    /// Added in JasperFx 2.77 and default-implemented so that a store built against an older JasperFx
    /// still loads (jasperfx#931). Such a store implements the older <see cref="LoadDocumentJsonAsync"/>
    /// instead, so the default answers the part that member can: a default-tenant load, forwarded to it
    /// and returned as a <see cref="StoredDocument"/> carrying the JSON and no metadata. A tenant it
    /// cannot honor throws <see cref="NotSupportedException"/> rather than silently reading the default
    /// tenant.
    /// </para>
    /// <para>
    /// The forward happens only when the store's own type implements <see cref="LoadDocumentJsonAsync"/>;
    /// a store implementing neither member gets the exception, never a recursion between the two
    /// defaults.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// From the default implementation only: on a store that implements neither load, or when a tenant
    /// is named on a store that only implements <see cref="LoadDocumentJsonAsync"/>.
    /// </exception>
    Task<StoredDocument?> LoadDocumentAsync(
        string documentTypeName, string id, string? tenantId, CancellationToken token = default)
    {
        if (!implementsLegacyJsonLoad(GetType()))
        {
            throw new NotSupportedException(
                $"{GetType().FullName} does not implement {nameof(IDocumentStoreDiagnostics)}.{nameof(LoadDocumentAsync)}, which was added in JasperFx 2.77. The store was built against an older JasperFx; upgrade the store package to a version built against JasperFx 2.77 or later.");
        }

        if (DocumentQueryOptions.NormalizeTenantId(tenantId) is { } tenant)
        {
            throw new NotSupportedException(
                $"{GetType().FullName} was built against a JasperFx older than 2.77 and can only load a document from the default tenant, so it cannot load '{id}' for tenant '{tenant}'. Upgrade the store package to a version built against JasperFx 2.77 or later.");
        }

        return loadThroughLegacyJsonAsync(documentTypeName, id, token);
    }

    /// <summary>
    /// How the store would execute <see cref="QueryDocumentsAsync"/> for the same arguments: how many rows it
    /// read, how many it returned, and which indexes it used (jasperfx#1078) — the "did this filter scan?"
    /// question only the store can answer, because only the store has the SQL its LINQ provider generated.
    /// </summary>
    /// <param name="documentTypeName">The document type — see the type-name rule on the interface.</param>
    /// <param name="options">
    /// Exactly what <see cref="QueryDocumentsAsync"/> takes, including paging. The plan is of that page query.
    /// </param>
    /// <param name="token">Cancellation.</param>
    /// <returns>
    /// The plan, or <see langword="null"/> when this store cannot explain a query — which a console renders as
    /// "unknown", never as "no scan".
    /// </returns>
    /// <remarks>
    /// <para>
    /// The same refusals as <see cref="QueryDocumentsAsync"/>, with the same exceptions: a criterion the store
    /// cannot apply is a <see cref="DocumentCriteriaNotSupportedException"/>. An unknown type name reads as
    /// <see langword="null"/>, there being no query to explain. A known type whose read is answered without
    /// running a statement — its table does not exist yet, the id cannot be an identity, the tenant has no
    /// database — gets a plan of nothing: <see cref="DocumentQueryPlan.RowsExamined"/> and
    /// <see cref="DocumentQueryPlan.RowsReturned"/> 0, <see cref="DocumentQueryPlan.ScansTable"/> false, and a
    /// <see cref="DocumentQueryPlan.PlanText"/> saying no query was executed and why. A read that runs more than one page
    /// query — <see cref="DocumentQueryOptions.AllTenants"/> across several databases — may be explained by
    /// its first query, in tenant order, or refused with
    /// <see cref="DocumentCriteriaNotSupportedException"/> naming <c>nameof(AllTenants)</c>. An engine whose explain executes the
    /// query (PostgreSQL's <c>EXPLAIN ANALYZE</c>) runs it so that nothing can be written.
    /// </para>
    /// <para>
    /// Added in JasperFx 2.95 and default-implemented so that a store built against an older JasperFx still
    /// loads (jasperfx#933). The default returns <see langword="null"/>, the same answer as a store that
    /// cannot explain.
    /// </para>
    /// </remarks>
    Task<DocumentQueryPlan?> ExplainDocumentQueryAsync(
        string documentTypeName, DocumentQueryOptions options, CancellationToken token = default)
        => Task.FromResult<DocumentQueryPlan?>(null);

    /// <summary>
    /// The indexes on a document type's table and what each one costs and earns: scans, writes and size, over a
    /// stated statistics window (jasperfx#1319). The other direction from <see cref="ExplainDocumentQueryAsync"/>,
    /// which says what one query uses: this says which of the existing indexes nothing uses.
    /// </summary>
    /// <param name="documentTypeName">The document type — see the type-name rule on the interface.</param>
    /// <param name="token">Cancellation.</param>
    /// <returns>
    /// The report, or <see langword="null"/> when this store cannot report index usage (the default) or does not
    /// know the type. Never an empty report standing in for "cannot say".
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>What is reported.</b> Every index on the table that stores the type, primary key and unique indexes
    /// included and flagged as such, ordered by <see cref="IndexUsage.Name"/> (ordinal). A sub-class name reports
    /// its root's table, which it shares; <see cref="DocumentIndexUsage.DocumentTypeName"/> echoes the name as
    /// asked. A known type whose table does not exist yet reports no indexes, with a
    /// <see cref="DocumentIndexUsage.Note"/> saying so.
    /// </para>
    /// <para>
    /// <b>Numbers.</b> Each count is optional. <see langword="null"/> means the engine does not keep it, which a
    /// console renders as "not counted", never as zero: SQLite keeps no usage statistics at all, and reports its
    /// indexes with null <see cref="IndexUsage.Scans"/>. Counters run from
    /// <see cref="DocumentIndexUsage.WindowStart"/> (PostgreSQL's <c>stats_reset</c>, SQL Server's instance start),
    /// and are the engine's, not this application's. Statistics an engine updates asynchronously may trail the
    /// latest reads and writes. Where the reading is partial or per server — a read replica keeps its own counters,
    /// SQL Server needs <c>VIEW DATABASE STATE</c> — the store says so in <see cref="DocumentIndexUsage.Note"/>
    /// rather than failing.
    /// </para>
    /// <para>
    /// <b>Tenancy.</b> Indexes belong to the table, so there is no tenant argument. Under database-per-tenant the
    /// report is of the default database.
    /// </para>
    /// <para>
    /// Reading the report writes nothing. It is advisory: an index declared in the store's configuration is
    /// recreated by the next migration if it is dropped by hand, so the advice for one is to change the
    /// configuration.
    /// </para>
    /// <para>
    /// Added in JasperFx 3.20 and default-implemented so that a store built against an older JasperFx still loads
    /// (jasperfx#933). The default returns <see langword="null"/>, the same answer as a store that cannot report.
    /// </para>
    /// </remarks>
    Task<DocumentIndexUsage?> DescribeIndexUsageAsync(string documentTypeName, CancellationToken token = default)
        => Task.FromResult<DocumentIndexUsage?>(null);

    /// <summary>
    /// The document of the named type with this id, built now by live-aggregating its stream through the
    /// registered single-stream projection, as the JSON the store would store for it — without storing
    /// anything (jasperfx#1082). Diffed against <see cref="LoadDocumentAsync"/>, it answers "is this read
    /// model stale or wrong?".
    /// </summary>
    /// <param name="documentTypeName">The document type — see the type-name rule on the interface.</param>
    /// <param name="id">The document id as text, which is the stream's id or key; converted as a load converts it.</param>
    /// <param name="tenantId">
    /// The tenant whose stream to aggregate. Null, empty or whitespace means the default tenant, as for
    /// <see cref="LoadDocumentAsync"/>.
    /// </param>
    /// <param name="token">Cancellation.</param>
    /// <returns>
    /// The JSON, or <see langword="null"/> when the stream does not exist or aggregates to nothing (a
    /// projection that deletes the document, say) — and for an id that cannot be a stream id at all, as a
    /// load answers it.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Rendered by the store's own serializer, exactly as a projection would store it — casing, enum storage
    /// and custom converters included — so it can be compared field by field with <see cref="StoredDocument.Json"/>.
    /// A client-side rendering cannot be, which is why this is the store's job. The aggregation uses the
    /// projection the store registered for the type, with its own apply methods and stream identity.
    /// </para>
    /// <para>
    /// Only a type produced by a single-stream projection has one source stream per document.
    /// <see cref="DocumentTypeRef.SingleStreamProjection"/> names it. Only a top-level registration counts: a
    /// single-stream projection registered only inside a composite is not one. Any other known type — a plain
    /// document, a multi-stream projection's, a composite member's — is refused with
    /// <see cref="InvalidOperationException"/> naming the type. An unknown type name is an
    /// <see cref="ArgumentException"/>.
    /// </para>
    /// <para>
    /// Added in JasperFx 2.95 and default-implemented so that a store built against an older JasperFx still
    /// loads (jasperfx#933). The default throws <see cref="NotSupportedException"/> naming the implementing type.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">
    /// From the default implementation only, on a store built against a JasperFx older than 2.95.
    /// </exception>
    Task<string?> AggregateDocumentJsonAsync(
        string documentTypeName, string id, string? tenantId, CancellationToken token = default)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement {nameof(IDocumentStoreDiagnostics)}.{nameof(AggregateDocumentJsonAsync)}, which was added in JasperFx 2.95. The store was built against an older JasperFx; upgrade the store package to a version built against JasperFx 2.95 or later.");

    private async Task<StoredDocument?> loadThroughLegacyJsonAsync(
        string documentTypeName, string id, CancellationToken token)
    {
        var json = await LoadDocumentJsonAsync(documentTypeName, id, token).ConfigureAwait(false);
        return json is null ? null : new StoredDocument(id, json) { DocumentType = documentTypeName };
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> _legacyJsonLoad = new();

    /// <summary>
    /// Whether <paramref name="type"/> supplies its own <see cref="LoadDocumentJsonAsync"/>, rather
    /// than inheriting the default that forwards to <see cref="LoadDocumentAsync"/>.
    /// </summary>
    private static bool implementsLegacyJsonLoad(Type type) => _legacyJsonLoad.GetOrAdd(type, static t =>
    {
        var map = t.GetInterfaceMap(typeof(IDocumentStoreDiagnostics));
        var index = Array.FindIndex(map.InterfaceMethods, m => m.Name == nameof(LoadDocumentJsonAsync));
        return map.TargetMethods[index].DeclaringType != typeof(IDocumentStoreDiagnostics);
    });
}

/// <summary>A queryable document type on a store: CLR type name, table alias, and schema.</summary>
/// <remarks>
/// Grows through init-only members rather than positional parameters, so the constructor and
/// <c>Deconstruct</c> a store compiled against an older JasperFx calls stay where they were.
/// </remarks>
public record DocumentTypeRef(string TypeName, string Alias, string SchemaName)
{
    /// <summary>
    /// For a sub-class registered under a mapped root, that root's <see cref="TypeName"/> — the type
    /// whose table holds its rows. <see langword="null"/> for a mapped root itself (jasperfx#932).
    /// </summary>
    public string? RootTypeName { get; init; }

    /// <summary>Whether this entry is a sub-class of a mapped root rather than a root.</summary>
    public bool IsSubClass => RootTypeName is not null;

    /// <summary>
    /// True when deleting a document of this type marks the row deleted rather than removing it — what a
    /// <see cref="IDocumentStoreDiagnosticsWriter.DeleteDocumentAsync" /> will do, known before it is called,
    /// so a console can tell an operator whether a delete is permanent (jasperfx#1070). A sub-class reports
    /// its root's delete style, since the root's table holds its rows.
    /// </summary>
    /// <remarks>
    /// Added in JasperFx 2.94. A store built against an older JasperFx leaves it <see langword="false" />,
    /// which reads as "permanent" — the cautious answer for a confirmation prompt.
    /// </remarks>
    public bool IsSoftDeleted { get; init; }

    /// <summary>
    /// The name of the registered single-stream projection that produces this type, so a console knows it
    /// can offer <see cref="IDocumentStoreDiagnostics.AggregateDocumentJsonAsync" /> — a stored-versus-rebuilt
    /// comparison — for it (jasperfx#1082). <see langword="null" /> for any type that is not produced by one,
    /// including a type whose single-stream projection is <c>Live</c>: that stores no document to compare with.
    /// </summary>
    /// <remarks>
    /// Added in JasperFx 2.95. A store built against an older JasperFx leaves it <see langword="null" />, and
    /// cannot rebuild a document either.
    /// </remarks>
    public string? SingleStreamProjection { get; init; }
}

/// <summary>
/// Options for <see cref="IDocumentStoreDiagnostics.QueryDocumentsAsync"/>. Paging is required; the
/// optional <see cref="IdEquals"/> narrows to a single id. Everything else is an init-only member so the
/// record stays binary-compatible as it grows.
/// </summary>
public record DocumentQueryOptions(int PageNumber, int PageSize, string? IdEquals = null)
{
    /// <summary>
    /// Optional tenant id to scope the query to. For conjoined tenancy the implementation filters by the
    /// store's tenant column; for database-per-tenant it targets that tenant's physical database. Null,
    /// empty or whitespace queries the default tenant — see <see cref="NormalizeTenantId"/>. Added as an
    /// init-only member (not a positional parameter) so the record stays binary-compatible. See
    /// JasperFx/CritterWatch EVENT_STORE_EXPLORER_PLAN §3.1.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// Optional exact-match filter on the document's correlation id metadata. Null applies no filter.
    /// Added as an init-only member so the record stays binary-compatible. See JasperFx/CritterWatch #629.
    /// </summary>
    /// <remarks>
    /// Whether the column exists is a property of the queried type, not of the store: a store that
    /// captures correlation ids for one type may not for another. On a type whose mapping does not capture the
    /// column, the store throws <see cref="DocumentCriteriaNotSupportedException"/> naming
    /// <c>nameof(CorrelationId)</c> (jasperfx#1077) — it used to skip the filter and return the unfiltered page,
    /// which reads as a filtered one. <see cref="JasperFx.Descriptors.DocumentMappingDescriptor.Metadata"/>
    /// says per type what is captured, so a console can stop offering the filter before submitting it.
    /// </remarks>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Optional exact-match filter on the document's causation id metadata. Null applies no filter.
    /// Added as an init-only member so the record stays binary-compatible. See JasperFx/CritterWatch #629.
    /// </summary>
    /// <remarks>
    /// Whether the column exists is a property of the queried type, not of the store: a store that
    /// captures causation ids for one type may not for another. On a type whose mapping does not capture the
    /// column, the store throws <see cref="DocumentCriteriaNotSupportedException"/> naming
    /// <c>nameof(CausationId)</c> (jasperfx#1077) — it used to skip the filter and return the unfiltered page,
    /// which reads as a filtered one. <see cref="JasperFx.Descriptors.DocumentMappingDescriptor.Metadata"/>
    /// says per type what is captured, so a console can stop offering the filter before submitting it.
    /// </remarks>
    public string? CausationId { get; init; }

    /// <summary>
    /// Optional exact-match filter on the document's "last modified by" user metadata. Null applies no
    /// filter. Added as an init-only member so the record stays binary-compatible. See
    /// JasperFx/CritterWatch #629.
    /// </summary>
    /// <remarks>
    /// Refused with <see cref="DocumentCriteriaNotSupportedException"/> naming <c>nameof(LastModifiedBy)</c>
    /// on a type whose mapping does not capture the column, as <see cref="CorrelationId"/> is (jasperfx#1077).
    /// </remarks>
    public string? LastModifiedBy { get; init; }

    /// <summary>
    /// Optional predicate over the document's own members, as Dynamic LINQ text — e.g.
    /// <c>Status = "Open" and Total &gt; @0</c> (jasperfx#870 §1, translated per jasperfx#869).
    /// </summary>
    /// <remarks>
    /// The store applies it to its own <c>IQueryable&lt;T&gt;</c> for the named type, so member casing,
    /// enum storage, tenancy, soft deletes and hierarchy filtering stay the store's job rather than a
    /// consumer's hand-built SQL. Prefer typed <see cref="Arguments"/> (<c>@0</c>, <c>@1</c>, …) over
    /// literals: date literals parse in the server's local time zone. A store that cannot apply a
    /// predicate — no predicate support at all, or this one fails to parse or translate — throws
    /// <see cref="DocumentCriteriaNotSupportedException"/>.
    /// </remarks>
    public string? Where { get; init; }

    /// <summary>
    /// Optional ordering over the document's own members, as Dynamic LINQ text — e.g.
    /// <c>PlacedAt desc, Id</c>. Null leaves the store's own stable order (by id). A store that cannot
    /// apply an ordering throws <see cref="DocumentCriteriaNotSupportedException"/>.
    /// </summary>
    public string? OrderBy { get; init; }

    /// <summary>
    /// Optional ordering by a metadata column every document table carries — last modified, version, or
    /// created — rather than by a member of the document (jasperfx#1058). <see cref="DocumentMetadataOrder.NewestFirst"/>
    /// is the "newest first" a document explorer opens with.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description>It composes with <see cref="Where"/>, <see cref="IdEquals"/>, soft deletes and
    /// tenancy exactly as <see cref="OrderBy"/> does.</description></item>
    /// <item><description>The metadata key comes first. A given <see cref="OrderBy"/> breaks its ties, and
    /// the identity breaks whatever ties remain, so paging stays stable.</description></item>
    /// <item><description>With <see cref="AllTenants"/>, the tenant id still comes first, as it does for
    /// every all-tenants read.</description></item>
    /// <item><description>A store that cannot order by the requested column throws
    /// <see cref="DocumentCriteriaNotSupportedException"/> naming <c>nameof(OrderByMetadata)</c>: a type
    /// whose table does not track <see cref="DocumentMetadataField.Created"/>, say, or a
    /// <see cref="DocumentMetadataField.Version"/> that is a Guid and so has no meaningful order. Ignoring
    /// it is the one wrong answer, as it is for every criterion.</description></item>
    /// </list>
    /// <para>
    /// Added in JasperFx 2.93. A store built against an older JasperFx does not know this member exists
    /// and returns its default order, so a console should pair it with a store version it knows honours it.
    /// </para>
    /// </remarks>
    public DocumentMetadataOrder? OrderByMetadata { get; init; }

    /// <summary>
    /// Typed values for the <c>@0</c>, <c>@1</c>, … placeholders in <see cref="Where"/>. Ignored when
    /// <see cref="Where"/> is null.
    /// </summary>
    public object?[]? Arguments { get; init; }

    /// <summary>
    /// Include soft-deleted rows. Default <see langword="false"/>: a soft-deleted document is not a live
    /// one, and a console showing it as live is the bug jasperfx#870 §3 recorded on two of three stores.
    /// Irrelevant for a type that hard-deletes.
    /// </summary>
    public bool IncludeSoftDeleted { get; init; }

    /// <summary>
    /// Read every tenant the store knows about instead of one (jasperfx#928). Default
    /// <see langword="false"/>: a blank <see cref="TenantId"/> means the default tenant, so this is the
    /// only way to ask for all of them.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><b>Conjoined:</b> no tenant predicate is applied. A single-tenanted type reads
    /// exactly as it would with no tenant.</description></item>
    /// <item><description><b>Database-per-tenant:</b> the store fans out across its tenant databases —
    /// only the store knows its tenancy.</description></item>
    /// <item><description>Every row carries its <see cref="StoredDocument.TenantId"/>. The same id in two
    /// tenants is two rows.</description></item>
    /// <item><description>Paging is deterministic across tenants: tenant id first, then the query's own
    /// order, so no page repeats a row from another.</description></item>
    /// <item><description>Combined with a non-blank <see cref="TenantId"/> it is a contradiction, and the
    /// store throws <see cref="ArgumentException"/> — see <see cref="AssertValidTenantScope"/>.</description></item>
    /// <item><description>A store that cannot honour it — a database-per-tenant fan-out it does not
    /// implement, say — throws <see cref="DocumentCriteriaNotSupportedException"/> naming
    /// <c>nameof(AllTenants)</c> as its <see cref="DocumentCriteriaNotSupportedException.Criterion"/>. Returning only the
    /// default tenant's rows as though they were all of them is the failure this flag exists to
    /// prevent.</description></item>
    /// </list>
    /// </remarks>
    public bool AllTenants { get; init; }

    /// <summary>
    /// Throws <see cref="ArgumentException"/> when <see cref="AllTenants"/> is combined with a non-blank
    /// <see cref="TenantId"/> — one read cannot be scoped to one tenant and to all of them, and a store
    /// should not pick. Every store calls this before it reads.
    /// </summary>
    public void AssertValidTenantScope()
    {
        if (AllTenants && NormalizeTenantId(TenantId) is { } tenantId)
        {
            throw new ArgumentException(
                $"{nameof(AllTenants)} cannot be combined with {nameof(TenantId)} '{tenantId}'. Clear one of them.");
        }
    }

    /// <summary>
    /// Throws <see cref="DocumentCriteriaNotSupportedException"/> for the first of <see cref="CorrelationId"/>,
    /// <see cref="CausationId"/> and <see cref="LastModifiedBy"/> that is set while the queried type's mapping
    /// does not capture that column (jasperfx#1077) — one wording on every store. A store calls this with the
    /// queried type's own capture flags (its root's, for a sub-class) before it reads.
    /// </summary>
    /// <param name="documentTypeName">The queried type, for the message.</param>
    /// <param name="capturesCorrelationId">Whether the type's table has a correlation id column.</param>
    /// <param name="capturesCausationId">Whether the type's table has a causation id column.</param>
    /// <param name="capturesLastModifiedBy">Whether the type's table has a last-modified-by column.</param>
    public void AssertMetadataFiltersAreCaptured(string documentTypeName, bool capturesCorrelationId,
        bool capturesCausationId, bool capturesLastModifiedBy)
    {
        refuseUncaptured(CorrelationId, capturesCorrelationId, nameof(CorrelationId), "correlation id");
        refuseUncaptured(CausationId, capturesCausationId, nameof(CausationId), "causation id");
        refuseUncaptured(LastModifiedBy, capturesLastModifiedBy, nameof(LastModifiedBy), "last-modified-by");

        void refuseUncaptured(string? value, bool captured, string criterion, string column)
        {
            if (value is not null && !captured)
            {
                throw new DocumentCriteriaNotSupportedException(criterion,
                    $"documents of type '{documentTypeName}' do not capture {column} metadata, so they cannot be filtered on it. Enable {column} metadata for this type, or remove the filter.");
            }
        }
    }

    /// <summary>
    /// The tenant a store should actually read: <see langword="null"/> — the default tenant — for a null,
    /// empty or whitespace id, the id itself otherwise. CritterWatch#1304 measured an empty string read
    /// as a tenant <em>named</em> <c>""</c> (zero rows on conjoined Marten); this is the one definition
    /// every store applies.
    /// </summary>
    public static string? NormalizeTenantId(string? tenantId)
        => string.IsNullOrWhiteSpace(tenantId) ? null : tenantId;
}

/// <summary>A document metadata column that <see cref="DocumentQueryOptions.OrderByMetadata"/> can order by.</summary>
public enum DocumentMetadataField
{
    /// <summary><see cref="StoredDocument.LastModified"/>: when the document was last written.</summary>
    LastModified,

    /// <summary>
    /// <see cref="StoredDocument.Version"/>: meaningful for a numeric revision; a store may refuse it for a
    /// Guid version.
    /// </summary>
    Version,

    /// <summary><see cref="StoredDocument.Created"/>: when the document was first written, where tracked.</summary>
    Created
}

/// <summary>An ordering by one document metadata column (jasperfx#1058).</summary>
/// <param name="Field">The metadata column.</param>
/// <param name="Descending">Largest first — newest first, for the timestamps.</param>
public sealed record DocumentMetadataOrder(DocumentMetadataField Field, bool Descending = false)
{
    /// <summary>The most recently modified documents first.</summary>
    public static DocumentMetadataOrder NewestFirst { get; } = new(DocumentMetadataField.LastModified, true);
}

/// <summary>
/// How a store executed, or would execute, a document query (jasperfx#1078). See
/// <see cref="IDocumentStoreDiagnostics.ExplainDocumentQueryAsync"/>.
/// </summary>
/// <param name="Engine">The database engine — <c>"PostgreSQL"</c>, <c>"SqlServer"</c>, <c>"SQLite"</c>.</param>
/// <param name="PlanText">The engine's own plan, as it printed it and in whatever format it was asked for
/// (PostgreSQL JSON, SQL Server showplan XML, SQLite plan rows), for display.</param>
/// <remarks>
/// Every field below the two positional ones is optional, because the engines do not all say the same
/// things: <see langword="null"/> means "the engine's plan does not say", which a console must not read as
/// zero, none, or false.
/// </remarks>
public sealed record DocumentQueryPlan(string Engine, string PlanText)
{
    /// <summary>
    /// Rows the engine read to answer the query, where its plan counts them — every row a scan produced,
    /// including those a filter or recheck then discarded, across every loop. Compared with
    /// <see cref="RowsReturned"/>, it is the "examined versus returned" a console shows.
    /// </summary>
    public long? RowsExamined { get; init; }

    /// <summary>Rows the query returned, where the plan counts them.</summary>
    public long? RowsReturned { get; init; }

    /// <summary>
    /// The indexes the plan used, by their database names. Empty means it used none; <see langword="null"/>
    /// means the engine cannot say.
    /// </summary>
    public IReadOnlyList<string>? IndexesUsed { get; init; }

    /// <summary>
    /// Whether the plan reads the whole document table rather than seeking through an index — a sequential
    /// scan, a table or clustered-index scan, SQLite's <c>SCAN</c>, or a walk of an index with no seek
    /// condition (PostgreSQL's usual plan for an unindexed filter under <c>ORDER BY id LIMIT</c>, where the
    /// primary key then also appears in <see cref="IndexesUsed"/>). <see langword="null"/> when the engine
    /// cannot say. Answers the "did this filter scan?" question on an engine that does not count rows.
    /// </summary>
    public bool? ScansTable { get; init; }

    /// <summary>
    /// Whether the numbers come from executing the query (<c>EXPLAIN ANALYZE</c>, an actual execution plan)
    /// rather than from the optimizer's estimate.
    /// </summary>
    public bool IsActual { get; init; }
}

/// <summary>
/// What <see cref="IDocumentStoreDiagnostics.DescribeIndexUsageAsync"/> reports for one document type
/// (jasperfx#1319).
/// </summary>
/// <param name="DocumentTypeName">The document type, echoed as asked.</param>
/// <param name="Engine">The engine and its version where known, e.g. <c>"PostgreSQL 16"</c>, <c>"SQL Server 2025"</c>.</param>
/// <param name="WindowStart">
/// When the engine's usage counters started counting: the start of the window every count in
/// <paramref name="Indexes"/> covers. <see langword="null"/> when the engine does not say, or keeps no counters.
/// </param>
/// <param name="Note">
/// Anything a reader needs to weigh the numbers, e.g. "counters are per server; a replica keeps its own", or why
/// a count is missing. <see langword="null"/> when there is nothing to say.
/// </param>
/// <param name="Indexes">Every index on the type's table, ordered by name (ordinal).</param>
public sealed record DocumentIndexUsage(
    string DocumentTypeName,
    string Engine,
    DateTimeOffset? WindowStart,
    string? Note,
    IReadOnlyList<IndexUsage> Indexes);

/// <summary>
/// One index in a <see cref="DocumentIndexUsage"/> report (jasperfx#1319). Every count is
/// <see langword="null"/> when the engine does not keep it, which is not the same answer as zero.
/// </summary>
/// <param name="Name">The index's name in the database.</param>
/// <param name="Definition">The index's definition as the engine renders it, e.g. its <c>CREATE INDEX</c> statement.</param>
/// <param name="IsUnique">Whether the index enforces uniqueness. True for a primary key.</param>
/// <param name="IsPrimaryKey">Whether the index backs the table's primary key.</param>
/// <param name="SizeBytes">The index's size on disk, in bytes.</param>
/// <param name="Scans">
/// How many times a query has used the index since <see cref="DocumentIndexUsage.WindowStart"/> (seeks, scans and
/// lookups together on SQL Server).
/// </param>
/// <param name="LastUsed">When a query last used the index, where the engine records it.</param>
/// <param name="WritesSinceWindowStart">
/// How many times writes have had to maintain the index since <see cref="DocumentIndexUsage.WindowStart"/>: what
/// the index costs every insert, update and delete.
/// </param>
public sealed record IndexUsage(
    string Name,
    string Definition,
    bool IsUnique,
    bool IsPrimaryKey,
    long? SizeBytes,
    long? Scans,
    DateTimeOffset? LastUsed,
    long? WritesSinceWindowStart);

/// <summary>
/// A page of stored documents with the total matching count for pager UIs.
/// </summary>
/// <remarks>
/// <see cref="DocumentsJson"/> is the original, JSON-only shape and is kept for existing consumers.
/// <see cref="Documents"/> carries the same rows, in the same order, with their metadata (jasperfx#870 §4);
/// build the result through the <see cref="DocumentQueryResult(IReadOnlyList{StoredDocument},long,int,int)"/>
/// constructor and both are populated. An implementation predating #870 leaves <see cref="Documents"/>
/// empty, so a consumer that finds it empty while <see cref="DocumentsJson"/> is not should fall back.
/// </remarks>
public record DocumentQueryResult(IReadOnlyList<string> DocumentsJson, long TotalCount, int PageNumber, int PageSize)
{
    /// <summary>
    /// Build a page from metadata-bearing rows, deriving <see cref="DocumentsJson"/> from them.
    /// </summary>
    public DocumentQueryResult(IReadOnlyList<StoredDocument> documents, long totalCount, int pageNumber, int pageSize)
        : this(documents.Select(x => x.Json).ToList(), totalCount, pageNumber, pageSize)
    {
        Documents = documents;
    }

    /// <summary>
    /// The page's rows with their metadata, parallel to <see cref="DocumentsJson"/>.
    /// </summary>
    public IReadOnlyList<StoredDocument> Documents { get; init; } = [];
}

/// <summary>
/// One stored document as a console sees it: its id and raw JSON, plus the metadata columns every
/// document table on every Critter Stack store carries (jasperfx#870 §4).
/// </summary>
/// <param name="Id">The document's identity as text.</param>
/// <param name="Json">The stored JSON, exactly as the store persisted it.</param>
public sealed record StoredDocument(string Id, string Json)
{
    /// <summary>
    /// The concurrency token, as opaque text: the Guid version's string form, or the numeric revision's.
    /// A console echoes it back as <see cref="DocumentWriteRequest.ExpectedVersion"/> unchanged.
    /// </summary>
    public string? Version { get; init; }

    /// <summary>When the document was last written.</summary>
    public DateTimeOffset? LastModified { get; init; }

    /// <summary>When the document was first written, where the store tracks it; otherwise null.</summary>
    public DateTimeOffset? Created { get; init; }

    /// <summary>
    /// The tenant the row belongs to. The store's default tenant id for a single-tenanted type.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>Whether the row is soft-deleted. Always false for a type that hard-deletes.</summary>
    public bool IsDeleted { get; init; }

    /// <summary>When the row was soft-deleted, or null.</summary>
    public DateTimeOffset? DeletedAt { get; init; }

    /// <summary>
    /// The .NET type of this row as its <c>FullNameInCode()</c> — the sub-class for a row in a hierarchy,
    /// the mapped type otherwise.
    /// </summary>
    public string? DocumentType { get; init; }
}

/// <summary>
/// Thrown by an <see cref="IDocumentStoreDiagnostics"/> implementation asked to apply a query criterion it
/// cannot honor (jasperfx#870 §1). The refusal is the contract: returning the unfiltered page instead is
/// indistinguishable, to a console, from a filter that matched every row.
/// </summary>
public class DocumentCriteriaNotSupportedException : NotSupportedException
{
    /// <param name="criterion">The <see cref="DocumentQueryOptions"/> member that could not be applied.</param>
    /// <param name="reason">Why — shown to the operator, so say what to change.</param>
    /// <param name="inner">The underlying parse or translation failure, if any.</param>
    public DocumentCriteriaNotSupportedException(string criterion, string reason, Exception? inner = null)
        : base($"The document query criterion '{criterion}' is not supported: {reason}", inner)
    {
        Criterion = criterion;
    }

    /// <summary>The <see cref="DocumentQueryOptions"/> member that could not be applied.</summary>
    public string Criterion { get; }

    /// <summary>
    /// The zero-based character offset into the criterion's text where parsing stopped, when the refusal is
    /// a parse failure (jasperfx#869) — so a console can point at the place rather than repeat the message.
    /// Null for a refusal that is about a shape or a capability rather than a place.
    /// </summary>
    public int? Position { get; init; }
}
