using System.Linq.Expressions;
using System.Reflection;
using JasperFx.Documents;
using JasperFx.Events;
using JasperFx.Events.ComplianceTests;
using JasperFx.Events.Documents;
using JasperFx.Events.InMemory;

namespace EventStoreTests.Documents;

/// <summary>
/// Enrolls <see cref="InMemoryDocumentStore" /> in the shared document compliance suites.
/// </summary>
/// <remarks>
/// Three overrides, no generics — which is the point being demonstrated. Compare
/// <c>EventStoreComplianceFixture&lt;TOperations, TQuerySession&gt;</c>, whose sixteen abstract
/// members exist because so much of the event surface is only reachable through a product's own
/// session type.
/// </remarks>
public class InMemoryDocumentComplianceFixture : DocumentStorageComplianceFixture
{
    private readonly InMemoryDocumentStore _store = new();

    protected override Task BuildStoreAsync(DocumentComplianceConfig config)
    {
        // Nothing to build for storage: an in-memory store has no schema, and it creates storage for
        // a document type on first use. Both are legitimate answers to this seam member.

        // Commit listeners are the exception, and the reason this override is no longer empty.
        // Registration happens when the store is built, before any session exists, so a fixture that
        // skipped this would fail every fact in DocumentCommitListenerCompliance rather than
        // skipping them -- a listener that was never registered is indistinguishable from a store
        // that never invokes one. Every product spells the same replay against its own
        // StoreOptions.Listeners.
        _store.Listeners.Clear();
        _store.Listeners.AddRange(config.CommitListeners);

        // Conjoined document tenancy (jasperfx#898), replayed the same way: a per-type declaration
        // that decides which bucket a row lands in. The products spell it
        // Schema.For<T>().MultiTenanted(); here it is a set the storage lookup consults. Dropping
        // this replay would not make DocumentConjoinedTenancyCompliance skip -- its isolation facts
        // would FAIL, because a single-tenanted store folds both tenants' writes into one row.
        _store.ConjoinedTypes.Clear();
        foreach (var type in config.ConjoinedDocuments)
        {
            _store.ConjoinedTypes.Add(type);
        }

        // Guid optimistic concurrency (jasperfx#819), replayed for the reason jasperfx#903 made
        // concrete: while this gate was false, the tenancy suite's concurrency fact SKIPPED here and
        // shipped asserting something no correct store could satisfy. Every product spells this
        // Schema.For<T>().UseOptimisticConcurrency(true).
        _store.OptimisticConcurrencyTypes.Clear();
        foreach (var type in config.OptimisticConcurrencyTypes)
        {
            _store.OptimisticConcurrencyTypes.Add(type);
        }

        // polecat#720 — the same guard reached through a member the configuration names. The products
        // spell this Schema.For<T>().Metadata(m => m.Version.MapTo(x => x.Member)); here the member
        // name resolves straight to its MemberInfo, which is all the store needs.
        _store.MappedVersionMembers.Clear();
        foreach (var declaration in config.MappedVersionMembers)
        {
            var member = (MemberInfo?)declaration.DocumentType.GetProperty(declaration.MemberName)
                         ?? declaration.DocumentType.GetField(declaration.MemberName);
            if (member is null)
            {
                throw new InvalidOperationException(
                    $"Document type '{declaration.DocumentType.FullName}' has no member named " +
                    $"'{declaration.MemberName}' to map the version column onto.");
            }

            _store.MappedVersionMembers[declaration.DocumentType] = member;
        }

        // Document types, soft deletes and hierarchies (jasperfx#870): what the diagnostics surface is
        // defined over. The products spell these Schema.For<T>().SoftDeleted() and
        // Schema.For<TRoot>().AddSubClass<TSub>().
        _store.DocumentTypes.Clear();
        _store.DocumentTypes.UnionWith(config.DocumentTypes);

        _store.SoftDeletedTypes.Clear();
        _store.SoftDeletedTypes.UnionWith(config.SoftDeletedDocuments);

        _store.SubClassRoots.Clear();
        foreach (var declaration in config.SubClasses)
        {
            _store.SubClassRoots[declaration.SubClass] = declaration.Root;
        }

        // jasperfx#964: the document-tier event suites declare their stream identity and event types.
        _store.Events.StreamIdentity = config.StreamIdentity ?? StreamIdentity.AsGuid;
        foreach (var eventType in config.EventTypes)
        {
            _store.Events.AddEventType(eventType);
        }

        return Task.CompletedTask;
    }

    public override IDocumentSessionFactory Sessions => _store;

    public override bool SupportsDocumentDiagnostics => true;

    // jasperfx#1453: the reference store for DateOnly document identities
    public override bool SupportsDateOnlyIds => true;

    // marten#6351: the in-memory store keeps the whole document, payload included
    public override bool SupportsBinaryDocuments => true;

    public override IDocumentStoreDiagnostics DocumentDiagnostics => _store;

    // jasperfx#1529: documents are copied through System.Text.Json, which writes and reads a union as its bare case, and
    // LINQ runs as LINQ to Objects over the copies. The union facts exist only on net11.0; the unguarded case casts in
    // them stay with the database stores (RefusesUntranslatableLinqExpressions is off here).
    public override bool SupportsUnionTypes => true;

    // jasperfx#1529: "the stored JSON" of this store is the document it keeps, so an overwrite reads the JSON into the
    // type through System.Text.Json and stores the result over the existing row.
    public override bool SupportsOverwritingStoredJson => true;

    public override async Task OverwriteStoredJsonAsync<T>(object id, string json)
    {
        var document = System.Text.Json.JsonSerializer.Deserialize<T>(json)
                       ?? throw new InvalidOperationException($"'{json}' is not a {typeof(T).Name}");
        await using var session = _store.LightweightSession();
        session.Store(document);
        await session.SaveChangesAsync(Cancellation);
    }

    // jasperfx#1522. The in-memory store has no batch or bulk-insert API of its own, but both have an observable
    // contract small enough to give it honestly here: a batch answers nothing until it executes, and a bulk insert
    // writes outside any caller's session, overwriting only when asked. That is all the facts read, so they run here
    // rather than shipping unexecuted. Identity-map and dirty-tracked sessions, Include and patching stay off: this
    // store has none of them, and faking them would assert the fake.
    public override bool SupportsBatchedDocumentQueries => true;

    public override IComplianceDocumentBatch CreateDocumentBatch(IDocumentReadOperations session)
        => new InMemoryDocumentBatch(session);

    public override bool SupportsBulkInsert => true;

    public override async Task BulkInsertAsync<T>(IReadOnlyCollection<T> documents, bool overwriteExisting,
        string? tenantId, CancellationToken token)
    {
        await using var session = tenantId == null ? _store.LightweightSession() : _store.LightweightSession(tenantId);
        foreach (var document in documents)
        {
            if (overwriteExisting)
            {
                session.Store(document);
            }
            else
            {
                session.Insert(document);
            }
        }

        await session.SaveChangesAsync(token);
    }

    private sealed class InMemoryDocumentBatch(IDocumentReadOperations session) : IComplianceDocumentBatch
    {
        private readonly List<Func<CancellationToken, Task>> _reads = new();

        private Task<TResult> queue<TResult>(Func<CancellationToken, Task<TResult>> read)
        {
            var completion = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _reads.Add(async token => completion.SetResult(await read(token)));
            return completion.Task;
        }

        public Task<T?> Load<T>(object id) where T : class
            => queue(token => session.LoadAsync<T>(id, token));

        public Task<IReadOnlyList<T>> LoadMany<T>(params object[] ids) where T : class
            => queue<IReadOnlyList<T>>(async token =>
            {
                var loaded = new List<T>();
                foreach (var id in ids)
                {
                    if (await session.LoadAsync<T>(id, token) is { } document) loaded.Add(document);
                }

                return loaded;
            });

        public Task<IReadOnlyList<T>> Query<T>(Expression<Func<T, bool>> filter) where T : class
            => queue(token => session.Query<T>().Where(filter).ToListAsync(token));

        public Task<T?> FirstOrDefault<T>(Expression<Func<T, bool>> filter) where T : class
            => queue(token => session.Query<T>().Where(filter).FirstOrDefaultAsync(token));

        public async Task ExecuteAsync(CancellationToken token)
        {
            foreach (var read in _reads) await read(token);
            _reads.Clear();
        }
    }

    public override bool SupportsDocumentDiagnosticWrites => true;

    public override IDocumentStoreDiagnosticsWriter DocumentDiagnosticsWriter => _store;

    public override bool SupportsSoftDeletedDocuments => true;

    public override bool SupportsDocumentUndelete => true;

    public override bool ReportsDocumentDeleteStyle => true;

    public override bool SupportsDocumentWritePreview => true;

    public override bool RefusesUncapturedMetadataFilters => true;

    public override bool SupportsDocumentHierarchies => true;

    public override bool SupportsSoftDeleteOperators => true;

    public override Task<IReadOnlyList<T>> QuerySoftDeletedAsync<T>(IDocumentReadOperations session,
        SoftDeleteFilter filter, CancellationToken token)
    {
        var tenantId = ((InMemoryDocumentSession)session).TenantId;
        Func<bool, DateTimeOffset?, bool> keep = filter.Operator switch
        {
            SoftDeleteOperator.MaybeDeleted => (_, _) => true,
            SoftDeleteOperator.IsDeleted => (deleted, _) => deleted,
            SoftDeleteOperator.DeletedSince => (deleted, at) => deleted && at > filter.At,
            SoftDeleteOperator.DeletedBefore => (deleted, at) => deleted && at < filter.At,
            _ => throw new ArgumentOutOfRangeException(nameof(filter))
        };

        return Task.FromResult(_store.SnapshotIncludingDeleted<T>(tenantId, keep));
    }

    public override void UndoDeleteWhere<T>(IDocumentSessionOperations session, Expression<Func<T, bool>> predicate)
        => ((InMemoryDocumentSession)session).UndoDeleteWhere(predicate);

    public override void HardDeleteWhere<T>(IDocumentSessionOperations session, Expression<Func<T, bool>> predicate)
        => ((InMemoryDocumentSession)session).HardDeleteWhere(predicate);

    public override bool SupportsTrackedDocuments => true;

    public override Task CleanDocumentDataAsync()
    {
        _store.Clear();
        return Task.CompletedTask;
    }

    public override bool SupportsConjoinedDocuments => true;

    public override bool SupportsCrossTenantQueries => true;

    public override bool SupportsTenantScopedWrites => true;

    // jasperfx#1502: a tenant scope reads its tenant's committed documents. The identity-map tenant-view facts still
    // skip, because the store opens lightweight sessions only (SupportsIdentityMapSessions stays false).
    public override bool SupportsTenantScopedReads => true;

    // jasperfx#1469: the store runs the shared save listeners, and refuses shared transaction participants because it
    // has no transaction for one to write in
    public override bool SupportsSharedSaveListeners => true;

    public override bool SupportsDocumentDiagnosticAllTenants => true;

    public override bool SupportsDocumentDiagnosticCriteria => true;

    public override bool SupportsDocumentMetadataOrdering => true;

    /// <summary>
    /// True since jasperfx#903. See <see cref="in_memory_guid_optimistic_concurrency_compliance" /> for
    /// why this is worth implementing in a test double.
    /// </summary>
    public override bool SupportsOptimisticConcurrency => true;

    /// <summary>
    /// True from the suite's first release, deliberately. polecat#720 is the fourth independent
    /// sighting of this field, and two of those came <em>after</em> a shared suite existed for the
    /// marker-interface half — so landing the mapped facts in the state that produced them (gated
    /// false everywhere, never executed) would repeat jasperfx#903 knowingly.
    /// </summary>
    public override bool SupportsMappedConcurrencyMember => true;

    // jasperfx#1503: version-checked deletes and expected-version assertions, Guid versions only. This store has
    // no numeric revisions (SupportsNumericRevisions stays false), so the revision facts skip, and a revision check
    // is refused the way a real store refuses one on a type that is not revisioned.
    public override bool SupportsVersionCheckedDeletes => true;

    public override bool SupportsExpectedVersionAssertions => true;

    public override void DeleteExpectedVersion<T>(IDocumentWriteOperations session, object id, Guid version)
        => ((InMemoryDocumentSession)session).DeleteExpectedVersion<T>(id, version);

    public override void DeleteEntityExpectedVersion<T>(IDocumentWriteOperations session, T entity, Guid version)
        => ((InMemoryDocumentSession)session).DeleteExpectedVersion<T>(InMemoryDocumentStore.IdentityOf(entity), version);

    public override void DeleteExpectedRevision<T>(IDocumentWriteOperations session, object id, long revision)
        => InMemoryDocumentSession.RefuseRevisionCheck<T>("DeleteExpectedRevision");

    public override void DeleteEntityExpectedRevision<T>(IDocumentWriteOperations session, T entity, long revision)
        => InMemoryDocumentSession.RefuseRevisionCheck<T>("DeleteExpectedRevision");

    public override void AssertExpectedVersion<T>(IDocumentWriteOperations session, object id, Guid version)
        => ((InMemoryDocumentSession)session).AssertExpectedVersion<T>(id, version);

    public override void AssertEntityExpectedVersion<T>(IDocumentWriteOperations session, T entity, Guid version)
        => ((InMemoryDocumentSession)session).AssertExpectedVersion<T>(InMemoryDocumentStore.IdentityOf(entity), version);

    public override void AssertExpectedRevision<T>(IDocumentWriteOperations session, object id, long revision)
        => InMemoryDocumentSession.RefuseRevisionCheck<T>("AssertExpectedRevision");

    // jasperfx#1473. The in-memory store answers LINQ through LINQ to Objects, which is the oracle the LINQ suites
    // compare against, so it claims every operator. RefusesUntranslatableLinqExpressions stays false: nothing is
    // untranslatable here, so there is nothing to refuse.
    public override bool SupportsLinqTerminators => true;

    public override ComplianceLinqTerminators LinqTerminators { get; } = new InMemoryLinqTerminators();

    public override bool SupportsLinqLast => true;

    // jasperfx#1523: LINQ to Objects indexes every element type and any depth. It throws on an index past the end, so
    // ReadsAnIndexPastTheEndAsMissing, SelectsAnIndexPastTheEndAsDefault and MissingArrayElementsSort stay at their
    // defaults, and it answers an index computed from the document, so RefusesAnIndexComputedFromTheDocument stays false.
    public override bool SupportsIndexedEnumTimestampAndGuidElements => true;

    public override bool SupportsIndexingACollectionOfAnIndexedChild => true;

    public override bool SupportsCaseSensitiveStringComparison => true;

    public override bool SupportsStringComparisonOverloads => true;

    public override bool LinqFollowsCSharpNullSemantics => true;

    public override bool SupportsChildCollectionOperators => true;

    public override bool SupportsLinqGroupBy => true;

    public override bool SupportsLinqJoins => true;

    // jasperfx#1562. LINQ to Objects projects groups into anonymous types and applies chained Where()s. It throws on an
    // unguarded read of a join's missing side, so SupportsUnguardedReadsOfAnUnmatchedJoinSide stays false.
    public override bool SupportsAnonymousTypeGroupByProjections => true;

    public override bool SupportsChainedWheresOnAJoinedSource => true;

    public override bool SupportsDatePartMembers => true;

    public override bool ComposesRepeatedPaging => true;

    public override bool SupportsWhereAfterSelect => true;

    public override bool SupportsWhereAfterAnonymousSelect => true;

    public override bool SupportsDistinctByOnDocuments => true;

    public override bool SupportsDistinctByAfterSelect => true;

    public override bool SupportsComputedAggregateSelectors => true;

    public override bool SupportsOperatorsAfterPaging => true;

    public override bool SupportsAggregatesOverOrderedOrPagedQueries => true;

    public override bool SupportsSelectManyResultSelectors => true;

    public override bool SupportsOrderingGroupsBeforeTheSelect => true;

    public override bool SupportsCountPredicatesInHaving => true;

    public override bool SupportsAggregatesOverJoins => true;

    public override bool SupportsChainedJoins => true;

    /// <summary>
    /// The in-memory store's terminators: LINQ to Objects, synchronously, over the store's queryable.
    /// </summary>
    private sealed class InMemoryLinqTerminators : ComplianceLinqTerminators
    {
        public override Task<T> FirstAsync<T>(IQueryable<T> queryable, CancellationToken token)
            => Task.FromResult(queryable.First());

        public override Task<T> SingleAsync<T>(IQueryable<T> queryable, CancellationToken token)
            => Task.FromResult(queryable.Single());

        public override Task<T?> SingleOrDefaultAsync<T>(IQueryable<T> queryable, CancellationToken token)
            where T : default
            => Task.FromResult<T?>(queryable.SingleOrDefault());

        public override Task<long> LongCountAsync<T>(IQueryable<T> queryable, CancellationToken token)
            => Task.FromResult(queryable.LongCount());

        public override Task<TResult> SumAsync<T, TResult>(IQueryable<T> queryable,
            Expression<Func<T, TResult>> selector, CancellationToken token)
        {
            // Queryable.Sum has one overload per numeric type, so dispatch on the selected values in memory.
            var values = queryable.Select(selector).ToList();
            object sum = typeof(TResult) switch
            {
                var t when t == typeof(int) => values.Cast<int>().Sum(),
                var t when t == typeof(long) => values.Cast<long>().Sum(),
                var t when t == typeof(decimal) => values.Cast<decimal>().Sum(),
                var t when t == typeof(double) => values.Cast<double>().Sum(),
                var t when t == typeof(float) => values.Cast<float>().Sum(),
                var t when t == typeof(int?) => values.Cast<int?>().Sum() ?? 0,
                var t when t == typeof(decimal?) => values.Cast<decimal?>().Sum() ?? 0m,
                _ => throw new NotSupportedException($"No in-memory Sum over {typeof(TResult)}")
            };

            return Task.FromResult((TResult)sum);
        }

        public override Task<TResult> MinAsync<T, TResult>(IQueryable<T> queryable,
            Expression<Func<T, TResult>> selector, CancellationToken token)
            => Task.FromResult(queryable.Select(selector).Min()!);

        public override Task<TResult> MaxAsync<T, TResult>(IQueryable<T> queryable,
            Expression<Func<T, TResult>> selector, CancellationToken token)
            => Task.FromResult(queryable.Select(selector).Max()!);

        public override Task<double> AverageAsync<T, TMember>(IQueryable<T> queryable,
            Expression<Func<T, TMember>> selector, CancellationToken token)
            => Task.FromResult(queryable.Select(selector).ToList().Select(x => Convert.ToDouble(x)).Average());

        public override Task<T> LastAsync<T>(IQueryable<T> queryable, CancellationToken token)
            => Task.FromResult(queryable.Last());

        public override Task<T?> LastOrDefaultAsync<T>(IQueryable<T> queryable, CancellationToken token)
            where T : default
            => Task.FromResult<T?>(queryable.LastOrDefault());
    }

    /// <inheritdoc />
    /// <remarks>
    /// The session argument is ignored, and legitimately so: the escape's whole meaning is that it
    /// steps outside the session's tenant scope. A real store still routes through the session,
    /// because that is where its connection and its query provider live.
    /// </remarks>
    public override Task<IReadOnlyList<T>> QueryAllTenantsAsync<T>(
        IDocumentReadOperations session, CancellationToken token)
        => Task.FromResult(_store.SnapshotAcrossTenants<T>());

    /// <inheritdoc cref="QueryAllTenantsAsync{T}" />
    public override Task<IReadOnlyList<T>> QueryTenantsAsync<T>(
        IDocumentReadOperations session, string[] tenantIds, CancellationToken token)
        => Task.FromResult(_store.SnapshotForTenants<T>(tenantIds));
}

public class in_memory_document_session_compliance
    : DocumentSessionCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_document_load_and_store_compliance
    : DocumentLoadAndStoreCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_document_delete_compliance
    : DocumentDeleteCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_soft_delete_compliance
    : SoftDeleteCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_document_metadata_compliance
    : DocumentMetadataCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_dateonly_id_compliance
    : DateOnlyIdDocumentCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_binary_document_compliance
    : BinaryDocumentCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_document_query_compliance
    : DocumentQueryCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_document_commit_listener_compliance
    : DocumentCommitListenerCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_document_write_contract_compliance
    : DocumentWriteContractCompliance<InMemoryDocumentComplianceFixture>;

/// <summary>
/// Enrolled so the search suite is COMPILED against a real fixture, not so it runs here.
/// </summary>
/// <remarks>
/// <see cref="InMemoryDocumentComplianceFixture.SupportsVectorSearch" /> is the inherited
/// <c>false</c>, so every fact skips: an in-memory store has no vector index and no full-text index,
/// and faking one would assert the fake. What the enrollment buys is that the suite cannot rot —
/// a signature change in <see cref="JasperFx.Events.Vectors.IDocumentSearchOperations" /> breaks this
/// build rather than three stores' builds a release later.
/// </remarks>
public class in_memory_document_search_compliance
    : DocumentSearchCompliance<InMemoryDocumentComplianceFixture>;

/// <summary>
/// Conjoined document tenancy (jasperfx#898), enrolled so the suite is <em>run</em> here rather than
/// shipping unexecuted to three stores.
/// </summary>
/// <remarks>
/// Twelve of its thirteen facts run. The numeric-revision fact skips, because this store does not
/// implement numeric revisions and inventing them to exercise the tenant axis over would be asserting
/// the fake — the same call <see cref="in_memory_document_search_compliance" /> makes about vector
/// indexes. What the twelve buy is the thing worth buying: the shared source is known to
/// compile and to be satisfiable before Marten, Polecat and Fisher are held to it.
/// </remarks>
public class in_memory_document_conjoined_tenancy_compliance
    : DocumentConjoinedTenancyCompliance<InMemoryDocumentComplianceFixture>;

/// <summary>
/// Guid optimistic concurrency, enrolled because of jasperfx#903.
/// </summary>
/// <remarks>
/// <para>
/// Unlike the search suite, this one is enrolled to <em>run</em>, and implementing the guard in a test
/// double is a deliberate departure from "faking one would assert the fake". The guard is not a storage
/// engine feature here — it is a version comparison and a write-back, both fully specified by the five
/// facts of this suite — so there is nothing to fake.
/// </para>
/// <para>
/// What it buys is the thing jasperfx#903 cost. While <c>SupportsOptimisticConcurrency</c> was false,
/// <c>DocumentConjoinedTenancyCompliance</c>'s concurrency fact skipped here and reached three real
/// stores asserting a refusal that no store honouring
/// <see cref="a_successful_write_moves_the_instances_own_version_on" /> can produce. That
/// contradiction is between a fact in THIS suite and a fact in that one, so only a store enrolled in
/// both can catch it — which is now this one, before the next wave ships.
/// </para>
/// </remarks>
public class in_memory_guid_optimistic_concurrency_compliance
    : GuidOptimisticConcurrencyCompliance<InMemoryDocumentComplianceFixture>;

/// <summary>
/// The document diagnostics surface and its write-side sibling (jasperfx#870), enrolled to <em>run</em>.
/// </summary>
/// <remarks>
/// Every fact runs, the criteria facts included: the in-memory store applies
/// <see cref="JasperFx.Documents.DocumentQueryOptions.Where" /> / <c>OrderBy</c> through the jasperfx#869
/// helper with LINQ to objects as its provider, so it is the reference implementation of §1.
/// </remarks>
public class in_memory_document_store_diagnostics_compliance
    : DocumentStoreDiagnosticsCompliance<InMemoryDocumentComplianceFixture>;

// jasperfx#964: the event half of the prototyping store, at the document tier.
public class in_memory_document_session_events_compliance
    : DocumentSessionEventsCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_pending_stream_actions_compliance
    : PendingStreamActionsCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_linq_where_compliance
    : LinqWhereCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_linq_string_compliance
    : LinqStringCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_linq_date_compliance
    : LinqDateCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_linq_ordering_and_paging_compliance
    : LinqOrderingAndPagingCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_linq_select_compliance
    : LinqSelectCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_linq_aggregate_compliance
    : LinqAggregateCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_linq_child_collection_compliance
    : LinqChildCollectionCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_linq_group_by_compliance
    : LinqGroupByCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_linq_join_compliance
    : LinqJoinCompliance<InMemoryDocumentComplianceFixture>;

/// <summary>
/// jasperfx#1474 / jasperfx#1471: enrolled so the suites are COMPILED against a real fixture. Every fact skips: the
/// in-memory store has no patching and no int, long or string strong-typed identities, and inventing them here would
/// assert the fake — the same call <see cref="in_memory_document_search_compliance" /> makes.
/// </summary>
/// <remarks>
/// <c>DocumentHierarchyCompliance</c> and <c>DocumentIdentityAssignmentCompliance</c> are not enrolled: this store
/// keys a document's bucket on the type it was stored as and assigns no identities, so both would fail on the test
/// double rather than on anything a product does.
/// </remarks>
public class in_memory_patching_compliance
    : PatchingCompliance<InMemoryDocumentComplianceFixture>;

public class in_memory_strong_typed_document_id_compliance
    : StrongTypedDocumentIdCompliance<InMemoryDocumentComplianceFixture>;
