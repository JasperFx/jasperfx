using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using JasperFx;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Documents;
using JasperFx.Events;

namespace JasperFx.Events.InMemory;

/// <summary>
/// The reference <see cref="IDocumentStoreDiagnostics" /> and <see cref="IDocumentStoreDiagnosticsWriter" />
/// (jasperfx#870), plus the row metadata, soft deletes and hierarchies they are defined over.
/// </summary>
/// <remarks>
/// <para>
/// Here for the reason every other capability in this double is: <c>DocumentStoreDiagnosticsCompliance</c>
/// should be run by something before Marten, Polecat and Fisher are held to it. The metadata lives beside
/// the documents rather than on them, which is the shape every real store has — columns next to the JSON.
/// </para>
/// <para>
/// <b>Criteria are applied with LINQ to objects (jasperfx#869).</b> <see cref="DocumentQueryOptions.Where" />
/// and <see cref="DocumentQueryOptions.OrderBy" /> go through
/// <see cref="DocumentQueryCriteria.ApplyCriteriaTo{T}" /> exactly as a real store's do; the only difference
/// is that the "provider" is <see cref="EnumerableQuery{T}" />, so the reference implementation of the
/// criteria facts runs here, ahead of Marten, Polecat and Fisher.
/// </para>
/// </remarks>
public partial class InMemoryDocumentStore : IDocumentStoreDiagnostics, IDocumentStoreDiagnosticsWriter,
    IDocumentStoreUsageSource
{
    private readonly ConcurrentDictionary<(Type Root, string Tenant, object Id), RowMetadata> _metadata = new();

    /// <summary>Every declared document type — the replay of <c>DocumentComplianceConfig.DocumentTypes</c>.</summary>
    public HashSet<Type> DocumentTypes { get; } = new();

    /// <summary>Soft-deleted roots — the replay of <c>DocumentComplianceConfig.SoftDeletedDocuments</c>.</summary>
    public HashSet<Type> SoftDeletedTypes { get; } = new();

    /// <summary>Sub-class → root — the replay of <c>DocumentComplianceConfig.SubClasses</c>.</summary>
    public Dictionary<Type, Type> SubClassRoots { get; } = new();

    public Uri Subject { get; } = new("inmemory://main");

    internal Type RootOf(Type documentType) => SubClassRoots.GetValueOrDefault(documentType, documentType);

    internal bool IsDeleted(Type documentType, string scope, object id)
        => _metadata.TryGetValue((RootOf(documentType), scope, id), out var row) && row.IsDeleted;

    internal void RecordWrite(Type documentType, string scope, object id, Type runtimeType)
    {
        var now = DateTimeOffset.UtcNow;
        _metadata.AddOrUpdate((RootOf(documentType), scope, id),
            _ => new RowMetadata(Guid.NewGuid(), now, now, runtimeType, false, null),
            (_, existing) => existing with
            {
                Version = Guid.NewGuid(), LastModified = now, DocumentType = runtimeType, IsDeleted = false,
                DeletedAt = null
            });
    }

    /// <summary>
    /// A session delete: a soft delete for a type declared that way, a real removal otherwise.
    /// </summary>
    internal void Remove(Type documentType, string tenantId, object id)
    {
        var root = RootOf(documentType);
        var scope = ScopeFor(root, tenantId);

        if (SoftDeletedTypes.Contains(root))
        {
            var now = DateTimeOffset.UtcNow;

            // An already-deleted row keeps its original deletion time, as on all three real stores
            // (polecat#419, jasperfx#785): a delete that changes nothing must not restamp it.
            _metadata.AddOrUpdate((root, scope, id),
                _ => new RowMetadata(Guid.NewGuid(), now, now, documentType, true, now),
                (_, existing) => existing.IsDeleted
                    ? existing
                    : existing with { Version = Guid.NewGuid(), LastModified = now, IsDeleted = true, DeletedAt = now });
            return;
        }

        StorageFor(root, tenantId).TryRemove(id, out _);
        _metadata.TryRemove((root, scope, id), out _);
    }

    /// <summary>
    /// The inverse of a soft delete: the row is live again, with a new version and the deletion time cleared
    /// rather than kept, so it cannot be found again by <c>DeletedSince</c> (jasperfx#785). The document itself
    /// never left its bucket, so only the metadata changes — as only the deleted flag columns do on a real store.
    /// </summary>
    internal void Restore(Type documentType, string tenantId, object id)
    {
        var root = RootOf(documentType);
        var now = DateTimeOffset.UtcNow;
        _metadata.AddOrUpdate((root, ScopeFor(root, tenantId), id),
            _ => throw new InvalidOperationException($"There is no row for {root.Name} '{id}' to restore."),
            (_, existing) => existing with { Version = Guid.NewGuid(), LastModified = now, IsDeleted = false, DeletedAt = null });
    }

    /// <summary>A removal that ignores soft deletes: the row and its metadata are gone.</summary>
    internal void HardRemove(Type documentType, string tenantId, object id)
    {
        var root = RootOf(documentType);
        StorageFor(root, tenantId).TryRemove(id, out _);
        _metadata.TryRemove((root, ScopeFor(root, tenantId), id), out _);
    }

    Task<DocumentStoreUsage?> IDocumentStoreUsageSource.TryCreateUsage(CancellationToken token)
        => Task.FromResult<DocumentStoreUsage?>(null);

    // ------------------------------------------------------------------ reads

    Task<IReadOnlyList<DocumentTypeRef>> IDocumentStoreDiagnostics.DocumentTypesAsync(CancellationToken token)
        => Task.FromResult<IReadOnlyList<DocumentTypeRef>>(DocumentTypes
            .Concat(SubClassRoots.Keys)
            .Distinct()
            .Select(x => new DocumentTypeRef(x.FullNameInCode(), x.Name.ToLowerInvariant(), "inmemory")
            {
                RootTypeName = SubClassRoots.TryGetValue(x, out var root) ? root.FullNameInCode() : null,
                IsSoftDeleted = SoftDeletedTypes.Contains(RootOf(x))
            })
            .OrderBy(x => x.TypeName, StringComparer.Ordinal)
            .ToList());

    Task<DocumentQueryResult> IDocumentStoreDiagnostics.QueryDocumentsAsync(string documentTypeName,
        DocumentQueryOptions options, CancellationToken token)
    {
        options.AssertValidTenantScope();

        var pageNumber = Math.Max(1, options.PageNumber);
        var pageSize = Math.Max(1, options.PageSize);

        if (Resolve(documentTypeName) is not { } requested)
        {
            return Task.FromResult(new DocumentQueryResult((IReadOnlyList<StoredDocument>)[], 0, pageNumber, pageSize));
        }

        // The prototyping store keeps no correlation, causation or last-modified-by metadata on a stored
        // document, so a filter on one is refused rather than ignored (jasperfx#1077).
        options.AssertMetadataFiltersAreCaptured(documentTypeName, false, false, false);

        var rows = (options.AllTenants ? RowsOfEveryTenant(requested) : RowsOf(requested, options.TenantId))
            .Where(x => options.IncludeSoftDeleted || !x.IsDeleted);

        if (options.IdEquals is { } idText)
        {
            var id = ConvertIdentity(requested, idText);
            rows = rows.Where(x => Equals(x.RawId, id));
        }

        // Tenant first, so a page never repeats a row from another tenant's page (jasperfx#928). With an
        // ordering, the query's own order comes second; without one, the id does.
        var all = options.HasCriteria()
            ? ApplyCriteria(requested, rows.ToList(), options)
            : rows.OrderBy(x => x.Document.TenantId, StringComparer.Ordinal)
                .ThenBy(x => x.Document.Id, StringComparer.Ordinal).ToList();
        if (options.OrderByMetadata is { } metadataOrder)
        {
            all = OrderByMetadata(all, metadataOrder);
        }

        var page = all.Skip((pageNumber - 1) * pageSize).Take(pageSize).Select(x => x.Document).ToList();

        return Task.FromResult(new DocumentQueryResult(page, all.Count, pageNumber, pageSize));
    }

    Task<StoredDocument?> IDocumentStoreDiagnostics.LoadDocumentAsync(string documentTypeName, string id,
        string? tenantId, CancellationToken token)
        => Task.FromResult(Find(documentTypeName, id, tenantId)?.Document);

    private Type? Resolve(string documentTypeName)
        => DocumentTypes.Concat(SubClassRoots.Keys)
            .FirstOrDefault(x => string.Equals(x.FullNameInCode(), documentTypeName, StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(x.Name, documentTypeName, StringComparison.OrdinalIgnoreCase));

    private sealed record Row(object RawId, bool IsDeleted, StoredDocument Document, object Instance);

    private static readonly MethodInfo _applyCriteria = typeof(InMemoryDocumentStore)
        .GetMethod(nameof(ApplyCriteriaFor), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static List<Row> ApplyCriteria(Type requested, List<Row> rows, DocumentQueryOptions options)
    {
        try
        {
            return (List<Row>)_applyCriteria.MakeGenericMethod(requested).Invoke(null, [rows, options])!;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    /// <summary>
    /// The rows the criteria select, in tenant order and then the criteria's own order (or the id, without
    /// one).
    /// </summary>
    private static List<Row> ApplyCriteriaFor<T>(List<Row> rows, DocumentQueryOptions options)
    {
        var tieBreaker = DocumentIdentity.FindIdMember(typeof(T))?.Name;
        var composed = options.ApplyCriteriaTo(rows.Select(x => (T)x.Instance).AsQueryable(), tieBreaker);

        List<T> selected;
        try
        {
            selected = composed.ToList();
        }
        catch (Exception e) when (DocumentQueryCriteria.IsTranslationFailure(e) || e is NullReferenceException)
        {
            // LINQ to objects has no null propagation, so ShipTo.City over a null ShipTo throws here where a
            // database would compare against null. Still a refusal, never an unfiltered page.
            throw options.Untranslatable(e);
        }

        var position = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < selected.Count; i++) position[selected[i]!] = i;

        var kept = rows.Where(x => position.ContainsKey(x.Instance))
            .OrderBy(x => x.Document.TenantId, StringComparer.Ordinal);
        return string.IsNullOrWhiteSpace(options.OrderBy)
            ? kept.ThenBy(x => x.Document.Id, StringComparer.Ordinal).ToList()
            : kept.ThenBy(x => position[x.Instance]).ToList();
    }

    /// <summary>
    /// Tenant, then the metadata key, then the order the rows are already in — the text ordering's, or the id
    /// — which a stable sort keeps for the ties (jasperfx#1058).
    /// </summary>
    private static List<Row> OrderByMetadata(List<Row> rows, DocumentMetadataOrder order)
    {
        Func<Row, DateTimeOffset?> key = order.Field switch
        {
            DocumentMetadataField.LastModified => x => x.Document.LastModified,
            DocumentMetadataField.Created => x => x.Document.Created,
            _ => throw new DocumentCriteriaNotSupportedException(nameof(DocumentQueryOptions.OrderByMetadata),
                $"this store versions documents with a Guid, which has no meaningful order, so it cannot order by {order.Field}. Order by {nameof(DocumentMetadataField.LastModified)} instead.")
        };

        var byTenant = rows.OrderBy(x => x.Document.TenantId, StringComparer.Ordinal);
        return (order.Descending ? byTenant.ThenByDescending(key) : byTenant.ThenBy(key)).ToList();
    }

    /// <summary>
    /// Every row, deleted or not, that is a <paramref name="requested" /> — soft deletes are the caller's
    /// decision, hierarchy filtering is not.
    /// </summary>
    private IEnumerable<Row> RowsOf(Type requested, string? tenantId)
    {
        var tenant = DocumentQueryOptions.NormalizeTenantId(tenantId) ?? StorageConstants.DefaultTenantId;
        return RowsIn(requested, ScopeFor(RootOf(requested), tenant));
    }

    /// <summary>
    /// <see cref="RowsOf" /> for every tenant bucket the root has — no tenant predicate, the conjoined
    /// reading of <see cref="DocumentQueryOptions.AllTenants" />. A single-tenanted root only ever has the
    /// default tenant's bucket, so this reads exactly as the default read does.
    /// </summary>
    private IEnumerable<Row> RowsOfEveryTenant(Type requested)
    {
        var root = RootOf(requested);
        return _documents.Keys.Where(x => x.Type == root).Select(x => x.Tenant).Distinct()
            .SelectMany(scope => RowsIn(requested, scope));
    }

    private IEnumerable<Row> RowsIn(Type requested, string scope)
    {
        var root = RootOf(requested);

        foreach (var (id, document) in StorageFor(root, scope))
        {
            if (!requested.IsInstanceOfType(document)) continue;
            if (!_metadata.TryGetValue((root, scope, id), out var meta)) continue;

            yield return new Row(id, meta.IsDeleted, new StoredDocument(idText(id),
                JsonSerializer.Serialize(document, document.GetType()))
            {
                Version = meta.Version.ToString(),
                LastModified = meta.LastModified,
                Created = meta.Created,
                TenantId = scope,
                IsDeleted = meta.IsDeleted,
                DeletedAt = meta.DeletedAt,
                DocumentType = meta.DocumentType.FullNameInCode()
            }, document);
        }
    }

    private Row? Find(string documentTypeName, string id, string? tenantId)
    {
        if (Resolve(documentTypeName) is not { } requested) return null;

        var raw = ConvertIdentity(requested, id);
        return RowsOf(requested, tenantId).FirstOrDefault(x => Equals(x.RawId, raw));
    }

    /// <summary>
    /// The text id converted to the stored identity type — the rule jasperfx#870 §3 set, and the reason an
    /// upper-case Guid still matches.
    /// </summary>
    private static object ConvertIdentity(Type documentType, string id)
    {
        var idType = documentType.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance)?.PropertyType;

        // jasperfx#1453: a DateOnly id, raw or wrapped, is keyed by its canonical yyyy-MM-dd text
        if (idType != null && isDateOnlyId(idType) && DocumentIdentity.TryParseId(id, idType, out var day)) return day;

        if (idType == typeof(Guid) && Guid.TryParse(id, out var guid)) return guid;
        if (idType == typeof(int) && int.TryParse(id, out var i)) return i;
        if (idType == typeof(long) && long.TryParse(id, out var l)) return l;

        return id;
    }

    // jasperfx#1453: a DateOnly id, raw or wrapped, is listed by its canonical text; a record's ToString() would format
    // the date with the current culture. Every other id keeps the text it always had.
    private static string idText(object id)
        => isDateOnlyId(id.GetType()) ? DocumentIdentity.FormatId(id) : id.ToString()!;

    private static bool isDateOnlyId(Type idType)
        => StrongTypedIdResolver.StoredTypeFor(idType, StrongTypedIdStyle.AnyType) == typeof(DateOnly);

    // ------------------------------------------------------------------ writes

    async Task<DocumentWriteResult> IDocumentStoreDiagnosticsWriter.SaveDocumentJsonAsync(DocumentWriteRequest request,
        CancellationToken token)
    {
        var (requested, document) = DeserializeForWrite(request);
        var tenant = DocumentQueryOptions.NormalizeTenantId(request.TenantId) ?? StorageConstants.DefaultTenantId;

        if (request.ExpectedVersion is not null && Conflict(request.DocumentTypeName, request.Id, tenant,
                request.ExpectedVersion) is { } conflict)
        {
            return conflict;
        }

        // Through a session — the store's normal pipeline — never by writing the bucket directly.
        await using (var session = LightweightSession(tenant))
        {
            _store.MakeGenericMethod(requested).Invoke(session, [ToArray(requested, document)]);
            await session.SaveChangesAsync(token).ConfigureAwait(false);
        }

        return new DocumentWriteResult(DocumentWriteStatus.Saved,
            Find(request.DocumentTypeName, request.Id, tenant)?.Document);
    }

    async Task<DocumentWriteResult> IDocumentStoreDiagnosticsWriter.DeleteDocumentAsync(DocumentDeleteRequest request,
        CancellationToken token)
    {
        var requested = ResolveForWrite(request.DocumentTypeName);
        var tenant = DocumentQueryOptions.NormalizeTenantId(request.TenantId) ?? StorageConstants.DefaultTenantId;

        var current = Find(request.DocumentTypeName, request.Id, tenant);
        if (current is null || current.IsDeleted)
        {
            return new DocumentWriteResult(DocumentWriteStatus.NotFound);
        }

        if (request.ExpectedVersion is not null && Conflict(request.DocumentTypeName, request.Id, tenant,
                request.ExpectedVersion) is { } conflict)
        {
            return conflict;
        }

        await using (var session = LightweightSession(tenant))
        {
            var id = current.RawId;
            var delete = id is Guid ? _deleteByGuid : _deleteByString;
            delete.MakeGenericMethod(requested).Invoke(session, [id is Guid ? id : id.ToString()]);
            await session.SaveChangesAsync(token).ConfigureAwait(false);
        }

        return new DocumentWriteResult(DocumentWriteStatus.Deleted);
    }

    /// <summary>
    /// The save's own deserialize step and refusals, then the serialize a stored document goes through — and
    /// nothing else (jasperfx#1071).
    /// </summary>
    Task<string> IDocumentStoreDiagnosticsWriter.PreviewDocumentJsonAsync(DocumentWriteRequest request,
        CancellationToken token)
    {
        var (_, document) = DeserializeForWrite(request);
        return Task.FromResult(JsonSerializer.Serialize(document, document.GetType()));
    }

    /// <summary>
    /// Shared by a save and its preview: resolve the type, deserialize the JSON as that type, and refuse an id
    /// in the JSON that disagrees with the requested one.
    /// </summary>
    private (Type Requested, object Document) DeserializeForWrite(DocumentWriteRequest request)
    {
        var requested = ResolveForWrite(request.DocumentTypeName);

        var document = JsonSerializer.Deserialize(request.Json, requested)
                       ?? throw new ArgumentException("The JSON deserialized to null.", nameof(request));

        var expectedId = ConvertIdentity(requested, request.Id);
        var actualId = document.GetType().GetProperty("Id")?.GetValue(document);
        if (!Equals(actualId, expectedId))
        {
            throw new ArgumentException(
                $"The id in the JSON ({actualId}) does not match the requested id ({request.Id}).",
                nameof(request));
        }

        return (requested, document);
    }

    Task<DocumentWriteResult> IDocumentStoreDiagnosticsWriter.UndeleteDocumentAsync(DocumentUndeleteRequest request,
        CancellationToken token)
    {
        var requested = ResolveForWrite(request.DocumentTypeName);
        if (!SoftDeletedTypes.Contains(RootOf(requested)))
        {
            return Task.FromResult(new DocumentWriteResult(DocumentWriteStatus.NotSupported));
        }

        var tenant = DocumentQueryOptions.NormalizeTenantId(request.TenantId) ?? StorageConstants.DefaultTenantId;

        var current = Find(request.DocumentTypeName, request.Id, tenant);
        if (current is not { IsDeleted: true })
        {
            return Task.FromResult(new DocumentWriteResult(DocumentWriteStatus.NotFound));
        }

        if (request.ExpectedVersion is not null && current.Document.Version != request.ExpectedVersion)
        {
            return Task.FromResult(new DocumentWriteResult(DocumentWriteStatus.ConcurrencyConflict, current.Document));
        }

        Restore(requested, tenant, current.RawId);

        return Task.FromResult(new DocumentWriteResult(DocumentWriteStatus.Undeleted,
            Find(request.DocumentTypeName, request.Id, tenant)?.Document));
    }

    private Type ResolveForWrite(string documentTypeName)
        => Resolve(documentTypeName)
           ?? throw new ArgumentException($"Unknown document type '{documentTypeName}'.", nameof(documentTypeName));

    /// <summary>
    /// Not atomic with the write that follows — acceptable in a single-process test double, and exactly the
    /// part a real store does inside its transaction.
    /// </summary>
    private DocumentWriteResult? Conflict(string documentTypeName, string id, string tenant, string expectedVersion)
    {
        var current = Find(documentTypeName, id, tenant);
        return current is not null && !current.IsDeleted && current.Document.Version == expectedVersion
            ? null
            : new DocumentWriteResult(DocumentWriteStatus.ConcurrencyConflict,
                current is { IsDeleted: false } ? current.Document : null);
    }

    private static Array ToArray(Type type, object document)
    {
        var array = Array.CreateInstance(type, 1);
        array.SetValue(document, 0);
        return array;
    }

    private static readonly MethodInfo _store = typeof(InMemoryDocumentSession).GetMethod(nameof(InMemoryDocumentSession.Store))!;

    private static readonly MethodInfo _deleteByGuid = typeof(InMemoryDocumentSession).GetMethods()
        .Single(x => x.Name == nameof(InMemoryDocumentSession.Delete) && x.GetParameters()[0].ParameterType == typeof(Guid));

    private static readonly MethodInfo _deleteByString = typeof(InMemoryDocumentSession).GetMethods()
        .Single(x => x.Name == nameof(InMemoryDocumentSession.Delete) && x.GetParameters()[0].ParameterType == typeof(string));

    private sealed record RowMetadata(
        Guid Version,
        DateTimeOffset LastModified,
        DateTimeOffset Created,
        Type DocumentType,
        bool IsDeleted,
        DateTimeOffset? DeletedAt);
}
