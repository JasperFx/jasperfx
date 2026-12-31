using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using JasperFx;
using JasperFx.Core.Reflection;
using JasperFx.Events.Daemon;
using JasperFx.Events.Documents;
using JasperFx.Metadata;
using JasperFx.MultiTenancy;

namespace JasperFx.Events.InMemory;

/// <summary>
/// An in-memory implementation of the jasperfx#647 document contract — the document half of the
/// prototyping store in <c>JasperFx.Events.InMemory</c> (jasperfx#963).
/// </summary>
/// <remarks>
/// <para>
/// <b>For prototyping, not production.</b> It exists so a stub-first application can run its handlers
/// and specifications before choosing Marten, Polecat or Fisher, and it is meant to be swapped out
/// early. Nothing is persisted, there is no LINQ translation (queries are LINQ-to-objects over
/// snapshots), and there is no search.
/// </para>
/// <para>
/// It began as the reference implementation that runs the shared document compliance suites in this
/// repository, and it still does: a compliance suite nobody has ever run can encode an assertion no
/// correct store could satisfy. It is also the smallest proof that the contract is implementable
/// without reaching past it — dictionaries, <c>AsQueryable()</c> and one query-provider wrapper.
/// </para>
/// <para>
/// <b>Commits are all-or-nothing</b> (jasperfx#963): a unit of work is applied under one store-wide
/// lock, and if any part of it fails — a refused optimistic concurrency check, say — every change it
/// made is rolled back, including the version written back onto the caller's instances.
/// </para>
/// </remarks>
public partial class InMemoryDocumentStore : IDocumentSessionFactory<InMemoryDocumentSession, InMemoryDocumentSession>
{
    private readonly InMemoryRows<(Type Type, string Tenant), ConcurrentDictionary<object, object>> _documents = new();

    /// <summary>
    /// The post-commit listeners this store raises — the reference implementation of jasperfx#679.
    /// </summary>
    /// <remarks>
    /// A plain list, matching the <c>StoreOptions.Listeners</c> that all three products already
    /// expose. The point being demonstrated is that nothing about the contract requires a store to
    /// invent registration machinery: a collection of <see cref="IDocumentCommitListener" /> and a
    /// loop after the commit is the whole of it.
    /// </remarks>
    public List<IDocumentCommitListener> Listeners { get; } = new();

    /// <summary>
    /// The document types this store slices by tenant — the reference replay of
    /// <c>DocumentComplianceConfig.ConjoinedDocuments</c> (jasperfx#898).
    /// </summary>
    /// <remarks>
    /// A per-type set rather than a store-wide switch, because that is the shape the config carries
    /// and the shape all three products spell (<c>Schema.For&lt;T&gt;().MultiTenanted()</c>). A type
    /// that is not in here keeps living in the default tenant's bucket however the session was opened,
    /// which is what lets the other document suites go on using <c>ComplianceWidget</c>
    /// untenanted.
    /// </remarks>
    public HashSet<Type> ConjoinedTypes { get; } = new();

    /// <summary>
    /// Document types declared for <see cref="IVersioned" /> Guid optimistic concurrency — the replay
    /// of <c>DocumentComplianceConfig.OptimisticConcurrencyTypes</c>.
    /// </summary>
    /// <remarks>
    /// Declared rather than inferred from the marker alone, deliberately: the stores disagree about
    /// whether <c>IVersioned</c> is itself the opt-in or merely supplies the member to guard on, and
    /// the config exists so a suite tests the behaviour instead of that disagreement. Honouring the
    /// declaration is what makes this reference store a fair witness.
    /// </remarks>
    public HashSet<Type> OptimisticConcurrencyTypes { get; } = new();

    /// <summary>
    /// Document members declared as the concurrency version through the store's own metadata mapping
    /// rather than through <see cref="IVersioned" /> — the replay of
    /// <c>DocumentComplianceConfig.MappedVersionMembers</c> (polecat#720).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Implemented here rather than left for the products for the jasperfx#903 reason, which that
    /// issue paid for the hard way: a fact that skips everywhere it could be run is a fact nobody has
    /// checked. The mapped route is where this exact field has now been found broken four times
    /// (fisher#245, marten#5372, polecat#592, polecat#720) — including twice after a shared suite
    /// existed for the marker-interface half — so a reference store that cannot exercise it leaves
    /// the new facts in precisely the state that produced those four.
    /// </para>
    /// <para>
    /// A <see cref="MemberInfo" /> per type: the member's own CLR type is what names the mode, which
    /// is the rule Polecat adopted and the one the suite's documentation states.
    /// </para>
    /// </remarks>
    public Dictionary<Type, MemberInfo> MappedVersionMembers { get; } = new();

    public InMemoryDocumentSession LightweightSession() => new(this, StorageConstants.DefaultTenantId);

    public InMemoryDocumentSession QuerySession() => new(this, StorageConstants.DefaultTenantId);

    public InMemoryDocumentSession LightweightSession(string tenantId) => new(this, tenantId);

    public InMemoryDocumentSession QuerySession(string tenantId) => new(this, tenantId);

    IDocumentSessionOperations IDocumentSessionFactory.LightweightSession() => LightweightSession();

    IDocumentReadOperations IDocumentSessionFactory.QuerySession() => QuerySession();

    // ⚠️ The explicit forwarders are not boilerplate. C# interface implementation is not return-type
    // covariant, so the four product-typed members above satisfy only the GENERIC interface; without
    // these the non-generic contract members stay bound to their throwing defaults, and the
    // compliance suites -- which hold the non-generic contract -- fail on a store whose tenancy is
    // perfectly correct. See the remarks on IDocumentSessionFactory.LightweightSession(string).
    IDocumentSessionOperations IDocumentSessionFactory.LightweightSession(string tenantId)
        => LightweightSession(tenantId);

    IDocumentReadOperations IDocumentSessionFactory.QuerySession(string tenantId) => QuerySession(tenantId);

    public void Clear()
    {
        using var _ = EnterReadGate();

        _documents.Clear();
        _metadata.Clear();
        _streams.Clear();
        _events.Clear();
        _progression.Clear();

        // jasperfx#1572
        _generations.Clear();
        _copies.Clear();

        // marten#6003
        _parked.Clear();
        _deadLetters.Clear();
        _unreadable.Clear();
        _rebuildPlans.Clear();
        _rebuildOutputs.Clear();
        _rebuildInputs.Clear();
        _sliceIndex.Clear();
    }

    // jasperfx#963. One commit at a time, so two sessions' units of work never interleave, and a
    // failed one is rolled back before anyone else commits on top of it. A semaphore rather than a
    // lock since jasperfx#964 phase 3: inline projections run inside the commit, and they are async.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Set on the async flow that holds the gate, so a read made from inside the commit -- an inline
    // projection loading its snapshot, or aggregating a stream -- does not wait on itself. A semaphore is
    // not re-entrant, and an AsyncLocal flows into everything the commit awaits but never back out.
    private readonly AsyncLocal<bool> _holdsGate = new();

    /// <summary>
    /// Take the commit gate for a read, so a reader never sees half a commit. A no-op on the flow that is
    /// committing.
    /// </summary>
    internal GateRelease EnterReadGate()
    {
        if (_holdsGate.Value) return default;

        _gate.Wait();
        return new GateRelease(_gate);
    }

    internal readonly struct GateRelease(SemaphoreSlim? gate) : IDisposable
    {
        public void Dispose() => gate?.Release();
    }

    /// <summary>
    /// Apply <paramref name="apply"/> as one all-or-nothing unit of work. On any exception the documents,
    /// row metadata, streams and events are restored to what they were before, the undo actions the unit
    /// registered run (in reverse), and the exception propagates.
    /// </summary>
    internal async Task CommitAtomicallyAsync(Func<InMemoryChangeSet, Task> apply, InMemoryChangeSet changes,
        CancellationToken token)
    {
        if (_holdsGate.Value)
        {
            // An inline projection that saved a second session from inside the commit would wait on the
            // gate its own commit holds, forever. Refuse it instead of hanging.
            throw new InvalidOperationException(
                "A unit of work cannot be committed from inside another commit on the in-memory prototyping store.");
        }

        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await commitAsync(apply, changes).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // A separate async method so the AsyncLocal set here is scoped to this flow and is gone again once it
    // returns: an async method's changes to an AsyncLocal never leak back into its caller.
    private async Task commitAsync(Func<InMemoryChangeSet, Task> apply, InMemoryChangeSet changes)
    {
        _holdsGate.Value = true;

        // RowMetadata is an immutable record replaced with `with`, and stored documents are
        // replaced rather than mutated, so a shallow copy of each bucket is a full snapshot.
        var documents = _documents.ToDictionary(x => x.Key, x => x.Value.ToArray());
        var metadata = _metadata.ToArray();

        // jasperfx#964: the event half of the same unit. StreamRow is immutable and events are only
        // ever appended, so the rows plus the event count are a full snapshot.
        var streams = _streams.ToArray();
        var eventCount = _events.Count;

        try
        {
            await apply(changes).ConfigureAwait(false);
        }
        catch
        {
            _documents.Clear();
            foreach (var (key, rows) in documents)
            {
                _documents[key] = new ConcurrentDictionary<object, object>(rows);
            }

            _metadata.Clear();
            foreach (var (key, row) in metadata) _metadata[key] = row;

            _streams.Clear();
            foreach (var (key, row) in streams) _streams[key] = row;
            _events.RemoveRange(eventCount, _events.Count - eventCount);

            changes.Undo();
            throw;
        }
    }

    /// <summary>
    /// The bucket a document type's rows live in for one session's tenant. A type that was never
    /// declared conjoined resolves to the default tenant's bucket whatever the session asked for, and a
    /// declared sub-class resolves to its root's bucket — one table per hierarchy.
    /// </summary>
    internal ConcurrentDictionary<object, object> StorageFor(Type documentType, string tenantId)
    {
        var root = RootOf(documentType);
        return _documents.GetOrAdd((root, ScopeFor(root, tenantId)),
            _ => new ConcurrentDictionary<object, object>());
    }

    internal string ScopeFor(Type documentType, string tenantId)
        => ConjoinedTypes.Contains(RootOf(documentType)) ? tenantId : StorageConstants.DefaultTenantId;

    /// <summary>
    /// Every live row a session reading <typeparamref name="T" /> may see: soft-deleted rows hidden, and
    /// in a hierarchy only the rows that are a <typeparamref name="T" />.
    /// </summary>
    internal IReadOnlyList<T> SnapshotOf<T>(string tenantId)
    {
        var scope = ScopeFor(typeof(T), tenantId);
        return StorageFor(typeof(T), tenantId)
            .Where(pair => pair.Value is T && !IsDeleted(typeof(T), scope, pair.Key))
            .Select(pair => Hydrate(Copy<T>(pair.Value), typeof(T), scope, pair.Key))
            .ToList();
    }

    /// <summary>
    /// Every row of a soft-deleted type, deleted or not, that <paramref name="keep" /> admits — the
    /// in-memory reading of the soft-delete operators (jasperfx#785). Refused for a type that hard-deletes:
    /// there is no deletion state to answer from, and an empty or complete answer would both look real.
    /// </summary>
    internal IReadOnlyList<T> SnapshotIncludingDeleted<T>(string tenantId, Func<bool, DateTimeOffset?, bool> keep)
    {
        var root = RootOf(typeof(T));
        if (!SoftDeletedTypes.Contains(root))
        {
            throw new NotSupportedException(
                $"{typeof(T).FullNameInCode()} is not soft-deleted, so a soft-delete operator cannot be applied to it.");
        }

        var scope = ScopeFor(typeof(T), tenantId);
        return StorageFor(typeof(T), tenantId)
            .Where(pair => pair.Value is T)
            .Where(pair =>
            {
                _metadata.TryGetValue((root, scope, pair.Key), out var row);
                return keep(row?.IsDeleted ?? false, row?.DeletedAt);
            })
            .Select(pair => Hydrate(Copy<T>(pair.Value), typeof(T), scope, pair.Key))
            .ToList();
    }

    /// <summary>
    /// Copies the row's deletion state onto an <see cref="ISoftDeleted" /> document as it is read, the way
    /// every real store maps the columns onto the marker's members.
    /// </summary>
    internal T Hydrate<T>(T document, Type documentType, string scope, object id)
    {
        if (document is ISoftDeleted softDeleted)
        {
            _metadata.TryGetValue((RootOf(documentType), scope, id), out var row);
            softDeleted.Deleted = row?.IsDeleted ?? false;
            softDeleted.DeletedAt = row?.IsDeleted == true ? row.DeletedAt : null;
        }

        return document;
    }

    /// <summary>
    /// A fresh instance of a stored document, standing in for the serialize-in / deserialize-out round
    /// trip every real document store performs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Found while implementing the Guid concurrency guard for jasperfx#903, and it was a real defect
    /// in this double rather than a detail. Handing back the <em>stored reference</em> made two
    /// independent loads the same object, so any fact about two callers reading one row separately was
    /// meaningless here — mutating one mutated the other, and they could never disagree about a
    /// version. <c>a_stale_instance_is_refused_and_the_winner_stands</c> is unsatisfiable against a
    /// store that does this, however correct its guard.
    /// </para>
    /// <para>
    /// Applied on write as well as read, for the mirror-image reason: a real store serializes at
    /// commit, so a caller mutating its instance afterwards must not silently rewrite stored state.
    /// The version write-back still lands on the caller's own instance, before the copy is taken —
    /// which is the contract
    /// <c>GuidOptimisticConcurrencyCompliance.a_successful_write_moves_the_instances_own_version_on</c>
    /// pins.
    /// </para>
    /// <para>
    /// JSON is the mechanism because it is what the products actually do, and because it keeps the
    /// double honest about what survives a round trip.
    /// </para>
    /// <para>
    /// Round-tripped as the document's <em>runtime</em> type rather than <typeparamref name="T" />, so a
    /// sub-class stored or read through its root keeps its sub-class members (jasperfx#870).
    /// </para>
    /// </remarks>
    internal static T Copy<T>(object document)
        => (T)JsonSerializer.Deserialize(JsonSerializer.Serialize(document, document.GetType()), document.GetType())!;

    /// <summary>
    /// Every row of a type across every tenant — what the fixture's <c>AnyTenant</c> seam forwards to.
    /// </summary>
    internal IReadOnlyList<T> SnapshotAcrossTenants<T>()
        => _documents.Where(pair => pair.Key.Type == typeof(T))
            .SelectMany(pair => pair.Value.Values)
            .OfType<T>()
            .ToList();

    /// <summary>
    /// Every row of a type belonging to any of the named tenants — the <c>TenantIsOneOf</c> seam.
    /// </summary>
    internal IReadOnlyList<T> SnapshotForTenants<T>(IEnumerable<string> tenantIds)
    {
        var scopes = tenantIds.Select(x => ScopeFor(typeof(T), x)).ToHashSet();

        return _documents.Where(pair => pair.Key.Type == typeof(T) && scopes.Contains(pair.Key.Tenant))
            .SelectMany(pair => pair.Value.Values)
            .Select(Copy<T>)
            .ToList();
    }

    /// <summary>
    /// Resolve a document's identity from a conventional <c>Id</c> member. The document contract does
    /// not abstract identity configuration, so the simplest convention both products already honor is
    /// enough here.
    /// </summary>
    internal static object IdentityOf<T>(T document)
    {
        var property = typeof(T).GetProperty("Id", BindingFlags.Public | BindingFlags.Instance)
                       ?? throw new InvalidOperationException(
                           $"{typeof(T).FullName} has no public Id property.");

        return property.GetValue(document)
               ?? throw new InvalidOperationException($"{typeof(T).FullName} has a null Id.");
    }
}

/// <summary>
/// A session over <see cref="InMemoryDocumentStore" />. One type serves as both the writable and the
/// read-only session, which is legal — the contract's tiers are about what a caller may do, not about
/// how many classes a store needs.
/// </summary>
public partial class InMemoryDocumentSession : IInMemoryDocumentSession, IMetadataContext, IEventTenancySource
{
    private readonly InMemoryDocumentStore _store;
    private readonly string _tenantId;
    private readonly List<Action<InMemoryChangeSet>> _pending;

    // No participants ever reach these: a store with no connection has nothing to hand one, so
    // AddTransactionParticipant stays on the contract's refusal rather than pretending.
    private readonly DocumentSessionHooks _hooks = new();

    internal InMemoryDocumentSession(InMemoryDocumentStore store, string tenantId)
    {
        _store = store;
        _tenantId = tenantId;
        _pending = new();

        // jasperfx#1349: before this session builds an event, which is where an unregistered tag is refused
        store.Projections.DiscoverTagTypes();

        Events = new InMemoryEventOperations(this);

        // Tracing context reaches the events this session appends, as on Marten, Polecat and Fisher. A
        // value the caller sets afterwards wins.
        CorrelationId = Activity.Current?.RootId;
        CausationId = Activity.Current?.ParentId;
    }

    // jasperfx#1202: a tenant scope over the parent's unit of work. It enlists into the parent's pending
    // list, so the parent's SaveChangesAsync commits it, and stamps the parent's metadata as it stands now.
    private InMemoryDocumentSession(InMemoryDocumentSession parent, string tenantId)
    {
        _store = parent._store;
        _tenantId = tenantId;
        _pending = parent._pending;
        Events = new InMemoryEventOperations(this);

        CorrelationId = parent.CorrelationId;
        CausationId = parent.CausationId;
        CurrentUserName = parent.CurrentUserName;
    }

    /// <summary>
    /// Document writes in another tenant's scope, committed by this session (jasperfx#1202).
    /// </summary>
    /// <remarks>
    /// Documents only. Events on the prototyping store are single-tenanted, so the scope's event operations
    /// are not part of this session's commit.
    /// </remarks>
    public IDocumentWriteOperations ForTenant(string tenantId)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        return new InMemoryDocumentSession(this, tenantId);
    }

    internal InMemoryDocumentStore OwningStore => _store;

    // jasperfx#1201: set on the sessions an async projection batch opens. Their projection storage queues its
    // writes here, from the daemon's concurrent slices, and the batch drains them into its commit.
    internal bool QueuesProjectionWrites { get; init; }

    // jasperfx#1573: asked before this session reads documents, on the sessions of a page of a composite's rebuild
    internal Action<Type>? ReadGuard { get; init; }

    private readonly object _projectionWriteLock = new();

    /// <summary>A change applied inside this session's next commit (jasperfx#1343: <c>AssignTagWhere</c>).</summary>
    internal void Enqueue(Action<InMemoryChangeSet> change) => _pending.Add(change);

    internal void EnqueueProjectionWrite(Action<InMemoryChangeSet> write)
    {
        lock (_projectionWriteLock)
        {
            _pending.Add(write);
        }
    }

    internal Action<InMemoryChangeSet>[] DrainProjectionWrites()
    {
        lock (_projectionWriteLock)
        {
            var writes = _pending.ToArray();
            _pending.Clear();
            return writes;
        }
    }

    /// <summary>The tenant this session reads and writes as.</summary>
    public string TenantId => _tenantId;

    /// <summary>
    /// The event store API on this session (jasperfx#964): appends ride this session's unit of work and
    /// commit with its documents, all or nothing.
    /// </summary>
    public InMemoryEventOperations Events { get; }

    // Both forwarders are required: interface implementation is not covariant, so the public property
    // above satisfies neither contract member on its own, and the contract defaults throw.
    IQueryEventStore IDocumentReadOperations.Events => Events;

    IEventStoreOperations IDocumentSessionOperations.Events => Events;

    /// <inheritdoc />
    public IReadOnlyList<StreamAction> PendingStreams => Events.PendingStreams;

    /// <inheritdoc />
    public void AddSaveListener(IDocumentSaveListener listener) => _hooks.AddListener(listener);

    // ---- IMetadataContext: what Rich append metadata copies onto each event ----

    /// <inheritdoc />
    public string? CausationId { get; set; }

    /// <inheritdoc />
    public string? CorrelationId { get; set; }

    /// <inheritdoc />
    public string? CurrentUserName { get; set; }

    /// <inheritdoc />
    public Dictionary<string, object>? Headers { get; } = new();

    bool IMetadataContext.CausationIdEnabled => _store.Events.CausationIdEnabled;

    bool IMetadataContext.CorrelationIdEnabled => _store.Events.CorrelationIdEnabled;

    bool IMetadataContext.HeadersEnabled => _store.Events.HeadersEnabled;

    bool IMetadataContext.UserNameEnabled => _store.Events.UserNameEnabled;

    /// <summary>Events are single-tenanted on the prototyping store; documents keep conjoined tenancy.</summary>
    public TenancyStyle EventTenancyStyle => TenancyStyle.Single;

    // ---- IStorageOperations: the seams the shared projection runtime uses ----

    // The change set of the commit in flight, so inline projections record what they write into the same
    // unit the listeners are told about. Null outside SaveChangesAsync.
    private InMemoryChangeSet? _committing;

    /// <summary>
    /// The storage an inline projection writes its documents through (jasperfx#964). Only meaningful
    /// inside this session's commit, which is the only place the shared projection runtime asks for it.
    /// </summary>
    public Task<IProjectionStorage<TDoc, TId>> FetchProjectionStorageAsync<TDoc, TId>(string tenantId,
        CancellationToken cancellationToken)
    {
        // jasperfx#1201: an async projection batch's session queues the writes for the batch's own commit
        if (QueuesProjectionWrites)
        {
            return Task.FromResult<IProjectionStorage<TDoc, TId>>(
                new Daemon.InMemoryQueuedProjectionStorage<TDoc, TId>(_store, this, tenantId));
        }

        var changes = _committing ?? throw new InvalidOperationException(
            "Projection storage on the in-memory prototyping store is only available to inline projections, " +
            "while the session is committing.");

        return Task.FromResult<IProjectionStorage<TDoc, TId>>(
            new Projections.InMemoryProjectionStorage<TDoc, TId>(_store, changes, tenantId));
    }

    /// <summary>Inline projections on the prototyping store never publish side effects.</summary>
    public bool EnableSideEffectsOnInlineProjections => false;

    /// <inheritdoc />
    public ValueTask<IMessageSink> GetOrStartMessageSink()
        => throw InMemoryEventRegistry.NotSupported("Publishing messages from projections");

    public Task<T?> LoadAsync<T>(Guid id, CancellationToken token = default) where T : notnull
        => Task.FromResult(load<T>(id));

    public Task<T?> LoadAsync<T>(string id, CancellationToken token = default) where T : notnull
        => Task.FromResult(load<T>(id));

    /// <summary>
    /// The strong-typed-identity overload (jasperfx#665). Overriding the contract's default
    /// implementation rather than inheriting it, which is the case worth demonstrating: the default
    /// forwards a boxed <see cref="Guid" /> or <see cref="string" /> and throws on anything else, so
    /// a store only gains the strong-typed half by writing this.
    /// </summary>
    /// <remarks>
    /// It costs nothing here because the storage is already keyed on the boxed identity
    /// <see cref="InMemoryDocumentStore.IdentityOf" /> pulls off the document. A real store has to
    /// route the value through its own value-type registration; the shared assertion is only that a
    /// boxed identity of any shape resolves the same document the typed overloads would.
    /// </remarks>
    public Task<T?> LoadAsync<T>(object id, CancellationToken token = default) where T : notnull
        => Task.FromResult(load<T>(id));

    private T? load<T>(object id) where T : notnull
    {
        ReadGuard?.Invoke(typeof(T));

        return _store.StorageFor(typeof(T), _tenantId).TryGetValue(id, out var found)
               && found is T
               && !_store.IsDeleted(typeof(T), _store.ScopeFor(typeof(T), _tenantId), id)
            ? _store.Hydrate(InMemoryDocumentStore.Copy<T>(found), typeof(T), _store.ScopeFor(typeof(T), _tenantId), id)
            : default;
    }

    public IQueryable<T> Query<T>() where T : notnull
    {
        ReadGuard?.Invoke(typeof(T));
        return InMemoryDocumentQueryable<T>.Wrap(_store.SnapshotOf<T>(_tenantId).AsQueryable());
    }

    public void Store<T>(params T[] entities) where T : notnull
    {
        foreach (var entity in entities)
        {
            enlistWrite(entity, requireNew: false, requireExisting: false);
        }
    }

    /// <inheritdoc />
    public void Insert<T>(T document) where T : notnull
        => enlistWrite(document, requireNew: true, requireExisting: false);

    /// <inheritdoc />
    public void Update<T>(T document) where T : notnull
        => enlistWrite(document, requireNew: false, requireExisting: true);

    // Static and generic over the runtime type, because a document's storage bucket, version guard and
    // write record all key on T: a document stored as object would land in a bucket nothing reads.
    private static readonly MethodInfo StoreRuntimeTyped =
        typeof(InMemoryDocumentSession).GetMethod(nameof(storeRuntimeTyped), BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <inheritdoc />
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Prototyping store; not AOT-compatible.")]
    public void StoreObjects(IEnumerable<object> documents)
    {
        foreach (var document in documents)
        {
            StoreRuntimeTyped.MakeGenericMethod(document.GetType()).Invoke(this, [document]);
        }
    }

    private void storeRuntimeTyped<T>(T document) where T : notnull => Store(document);

    private void enlistWrite<T>(T entity, bool requireNew, bool requireExisting) where T : notnull
    {
        var id = InMemoryDocumentStore.IdentityOf(entity);
        _pending.Add(changes =>
            {
                var storage = _store.StorageFor(typeof(T), _tenantId);

                // Insert vs update is decided at commit time against what is actually stored, which
                // is the only honest answer a store with no identity map can give. The contract
                // deliberately does not hold products to one determination here -- only to the
                // document landing in exactly one of the two collections.
                var existed = storage.ContainsKey(id);

                if (requireNew && existed)
                {
                    throw new DocumentAlreadyExistsException(typeof(T), id);
                }

                if (requireExisting && !existed)
                {
                    throw new InvalidOperationException($"Nonexistent document {typeof(T).FullName}: {id}");
                }

                guardVersion(entity, storage, id, existed, changes);

                // ITracked: the session's metadata is copied onto the document as it is saved, and wins
                // over whatever the document already carried (jasperfx#785)
                if (entity is ITracked tracked)
                {
                    tracked.CorrelationId = CorrelationId!;
                    tracked.CausationId = CausationId!;
                    tracked.LastModifiedBy = CurrentUserName!;
                }

                // A COPY, not the caller's instance: a real store serializes at commit, so a caller
                // mutating its object afterwards must not rewrite stored state behind the store's back.
                // Taken after guardVersion so the caller's own instance carries the landed version.
                if (changes.CapturingPreImages)
                {
                    changes.RecordPreImage(storage, id,
                        storage.TryGetValue(id, out var prior)
                        && !_store.IsDeleted(typeof(T), _store.ScopeFor(typeof(T), _tenantId), id)
                            ? prior
                            : null);
                }

                storage[id] = InMemoryDocumentStore.Copy<T>(entity)!;
                _store.RecordWrite(typeof(T), _store.ScopeFor(typeof(T), _tenantId), id, entity.GetType());

                if (existed)
                {
                    changes.RecordUpdated(entity);
                }
                else
                {
                    changes.RecordInserted(entity);
                }
            });
    }

    /// <summary>
    /// The <see cref="IVersioned" /> Guid optimistic concurrency guard (jasperfx#819), run at commit
    /// time against what is actually stored.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Here because of jasperfx#903, and the reason is worth recording rather than leaving as an
    /// implementation note. The reference store left <c>SupportsOptimisticConcurrency</c> false, so
    /// <c>DocumentConjoinedTenancyCompliance</c>'s Guid concurrency fact <em>skipped</em> in this
    /// repository — and it shipped in 2.75.0 asserting something no correct store could satisfy,
    /// because it re-stored the instance that had just performed the winning write. A fact that skips
    /// everywhere it could be run is a fact nobody has checked.
    /// </para>
    /// <para>
    /// The contradiction it hit is exactly what implementing this makes visible <em>here</em>: the
    /// landed version is written back onto the stored instance, which is mandated by
    /// <c>GuidOptimisticConcurrencyCompliance.a_successful_write_moves_the_instances_own_version_on</c>
    /// so that a long-lived instance stays usable. Only a store enrolled in BOTH suites can catch a
    /// fact in one contradicting a fact in the other.
    /// </para>
    /// <para>
    /// <see cref="Guid.Empty" /> is the "no expectation" sentinel, the same role revision <c>0</c>
    /// plays for numeric revisions: a brand-new instance carries it and is stamped rather than refused.
    /// The five facts of the Guid suite do not pin what an empty version means over an EXISTING row,
    /// so this admits it rather than inventing a refusal the contract does not state.
    /// </para>
    /// </remarks>
    private void guardVersion<T>(
        T entity, ConcurrentDictionary<object, object> storage, object id, bool existed, InMemoryChangeSet changes)
        where T : notnull
    {
        if (!_store.OptimisticConcurrencyTypes.Contains(typeof(T))) return;

        // polecat#720: the marker interface first, then a member the configuration named. Reading the
        // version through one accessor rather than two branches is the point -- the four independent
        // sightings of this bug are all a second code path that forgot to ask.
        var member = _store.MappedVersionMembers.GetValueOrDefault(typeof(T));
        if (entity is not IVersioned && member is null) return;

        var expected = VersionOf(entity, member);

        if (existed && storage[id] is { } raw)
        {
            // A non-empty version is a claim about what the caller believes is stored. If it is wrong,
            // the write is refused and the stored row stands untouched -- asserted by
            // a_stale_instance_is_refused_and_the_winner_stands.
            if (expected != Guid.Empty && expected != VersionOf(raw, member))
            {
                throw new ConcurrencyException(typeof(T), id);
            }
        }

        // The write-back. Mutating the caller's instance is the contract, not a convenience -- and an
        // all-or-nothing commit has to take it back if a later change in the same unit fails, or the
        // caller is left holding a version that was never stored (jasperfx#963).
        ApplyVersion(entity, member, Guid.NewGuid());
        changes.OnUndo(() => ApplyVersion(entity, member, expected));
    }

    private static Guid VersionOf(object entity, MemberInfo? member)
        => entity switch
        {
            IVersioned versioned => versioned.Version,
            _ => member switch
            {
                PropertyInfo property => (Guid)(property.GetValue(entity) ?? Guid.Empty),
                FieldInfo field => (Guid)(field.GetValue(entity) ?? Guid.Empty),
                _ => Guid.Empty
            }
        };

    private static void ApplyVersion(object entity, MemberInfo? member, Guid version)
    {
        if (entity is IVersioned versioned)
        {
            versioned.Version = version;
            return;
        }

        switch (member)
        {
            case PropertyInfo property:
                property.SetValue(entity, version);
                break;
            case FieldInfo field:
                field.SetValue(entity, version);
                break;
        }
    }

    public void Delete<T>(T entity) where T : notnull
        => deleteById<T>(InMemoryDocumentStore.IdentityOf(entity));

    public void Delete<T>(Guid id) where T : notnull => deleteById<T>(id);

    public void Delete<T>(string id) where T : notnull => deleteById<T>(id);

    private void deleteById<T>(object id) where T : notnull
        => _pending.Add(changes =>
        {
            _store.Remove(typeof(T), _tenantId, id);
            changes.RecordDeleted(typeof(T), id);
        });

    public void DeleteWhere<T>(Expression<Func<T, bool>> expression) where T : notnull
    {
        var matches = expression.Compile();
        _pending.Add(changes =>
        {
            var storage = _store.StorageFor(typeof(T), _tenantId);
            var scope = _store.ScopeFor(typeof(T), _tenantId);
            foreach (var pair in storage.ToArray())
            {
                if (pair.Value is T document && !_store.IsDeleted(typeof(T), scope, pair.Key) && matches(document))
                {
                    _store.Remove(typeof(T), _tenantId, pair.Key);
                    changes.RecordDeleted(typeof(T), pair.Key);
                }
            }
        });
    }

    /// <summary>
    /// Restore the soft-deleted rows <paramref name="expression" /> matches, at commit — Marten's
    /// <c>UndoDeleteWhere</c>, for the soft-delete compliance seam (jasperfx#785).
    /// </summary>
    internal void UndoDeleteWhere<T>(Expression<Func<T, bool>> expression) where T : notnull
    {
        var matches = expression.Compile();
        _pending.Add(_ =>
        {
            var storage = _store.StorageFor(typeof(T), _tenantId);
            var scope = _store.ScopeFor(typeof(T), _tenantId);
            foreach (var pair in storage.ToArray())
            {
                if (pair.Value is T document && _store.IsDeleted(typeof(T), scope, pair.Key) && matches(document))
                {
                    _store.Restore(typeof(T), _tenantId, pair.Key);
                }
            }
        });
    }

    /// <summary>
    /// Remove every row <paramref name="expression" /> matches, soft-deleted or not, at commit — Marten's
    /// <c>HardDeleteWhere</c>, for the soft-delete compliance seam (jasperfx#785).
    /// </summary>
    internal void HardDeleteWhere<T>(Expression<Func<T, bool>> expression) where T : notnull
    {
        var matches = expression.Compile();
        _pending.Add(changes =>
        {
            var storage = _store.StorageFor(typeof(T), _tenantId);
            foreach (var pair in storage.ToArray())
            {
                if (pair.Value is T document && matches(document))
                {
                    _store.HardRemove(typeof(T), _tenantId, pair.Key);
                    changes.RecordDeleted(typeof(T), pair.Key);
                }
            }
        });
    }

    public async Task SaveChangesAsync(CancellationToken token = default)
    {
        // Before anything is applied, so a cancelled commit leaves the store untouched AND raises no
        // listener. The contract's rule is that the callback happens if and only if the commit
        // succeeded, and a store that applied first would break the second half of that.
        token.ThrowIfCancellationRequested();

        if (_pending.Count == 0 && Events.PendingStreams.Count == 0)
        {
            // An empty unit of work raises nothing. The contract permits either answer here and the
            // compliance suite asserts neither; this side is chosen to match Fisher.
            return;
        }

        // jasperfx#1052: ahead of everything taken from the session below, so what a hook enlists joins
        // this commit, and outside the commit gate, so a hook can read through a second session.
        await _hooks.BeforeSaveAsync(this, token).ConfigureAwait(false);

        // jasperfx#1524: before anything is applied, so a refused commit leaves the store and this session's work as
        // they were
        Events.AssertVersionsPinnedForCommitAreUnchanged();

        var streams = Events.PendingStreams;
        var boundaries = Events.PendingBoundaries.ToArray();
        var changes = new InMemoryChangeSet();
        var pending = _pending.ToArray();
        var inline = _store.Projections.InlineProjections(_store);

        // All or nothing (jasperfx#963): a change that throws -- a refused concurrency check, a projection
        // that fails -- leaves the store exactly as it was, and this session's work stays pending.
        try
        {
            await _store.CommitAtomicallyAsync(async set =>
            {
                _committing = set;

                // Cleared up front, so what an inline projection queues through this session (an
                // EventProjection's Store) can be told apart from the caller's own work and drained.
                _pending.Clear();

                // marten#6513: the caller's own writes land first, but an inline projection reads what a document
                // the session stored held before this commit, folds onto that, and writes after. That is Marten's
                // order: its inline projection reads the database before the commit's operations run.
                set.CapturingPreImages = true;
                foreach (var change in pending)
                {
                    change(set);
                }

                set.CapturingPreImages = false;

                // jasperfx#1343: before this session's own events are appended, so only someone else's commit
                // can move a boundary this session read
                _store.AssertBoundariesHold(boundaries);

                // jasperfx#964: the event streams land in the same unit as the documents
                _store.AppendStreams(streams, this);

                // ...and so do the documents the inline projections derive from them
                foreach (var projection in inline)
                {
                    await projection.ApplyAsync(this, streams, token).ConfigureAwait(false);
                    drainQueuedByProjection(set);
                }
            }, changes, token).ConfigureAwait(false);
        }
        catch
        {
            _pending.Clear();
            _pending.AddRange(pending);
            throw;
        }
        finally
        {
            _committing = null;
        }

        _pending.Clear();
        Events.ClearPendingStreams();
        Events.ClearPendingBoundaries();

        // jasperfx#1052: past the catch above, so a commit that rolled back never reaches it
        await _hooks.AfterCommitAsync(this, changes, null).ConfigureAwait(false);

        foreach (var listener in _store.Listeners)
        {
            await listener.AfterCommitAsync(this, changes, token).ConfigureAwait(false);
        }
    }

    private void drainQueuedByProjection(InMemoryChangeSet changes)
    {
        // A queued change may itself queue nothing, but loop anyway rather than assume it
        while (_pending.Count > 0)
        {
            var queued = _pending.ToArray();
            _pending.Clear();

            foreach (var change in queued)
            {
                change(changes);
            }
        }
    }

    /// <summary>
    /// Forget every pending document change, event and tag boundary, so the next <see cref="SaveChangesAsync" /> writes
    /// only what is added after this (jasperfx#1524). Marten's, Polecat's and Fisher's <c>EjectAllPendingChanges</c>.
    /// </summary>
    public void EjectAllPendingChanges()
    {
        _pending.Clear();
        Events.ClearPendingStreams();
        Events.ClearPendingBoundaries();
    }

    public ValueTask DisposeAsync()
    {
        _pending.Clear();
        Events.ClearPendingStreams();
        Events.ClearPendingBoundaries();
        GC.SuppressFinalize(this);
        return default;
    }
}

/// <summary>
/// The reference <see cref="IDocumentChangeSet" /> — three materialized lists and nothing else.
/// </summary>
/// <remarks>
/// Materialized at commit time rather than wrapping the session's pending work, which is the whole
/// substance of the contract's snapshot rule. A store that handed out a live view would answer
/// correctly inside the callback and empty afterwards; building the lists here is what lets a
/// listener stash the change set and read it later, and what makes a counterpart to Marten's
/// <c>IChangeSet.Clone()</c> unnecessary.
/// </remarks>
internal class InMemoryChangeSet : IDocumentChangeSet
{
    private readonly List<object> _inserted = new();
    private readonly List<object> _updated = new();
    private readonly List<IDocumentDeletion> _deleted = new();

    public IReadOnlyList<object> Inserted => _inserted;

    public IReadOnlyList<object> Updated => _updated;

    public IReadOnlyList<IDocumentDeletion> Deleted => _deleted;

    internal void RecordInserted(object document) => _inserted.Add(document);

    internal void RecordUpdated(object document) => _updated.Add(document);

    private readonly List<Action> _undo = new();

    /// <summary>Register something to take back if the unit of work is rolled back.</summary>
    internal void OnUndo(Action undo) => _undo.Add(undo);

    /// <summary>Run every registered undo action, most recent first.</summary>
    internal void Undo()
    {
        for (var i = _undo.Count - 1; i >= 0; i--) _undo[i]();
        _undo.Clear();
    }

    internal void RecordDeleted(Type documentType, object? id)
        => _deleted.Add(new InMemoryDeletion(documentType, id));

    // marten#6513: what a document the session itself stored held before this commit, keyed by the storage bucket's
    // instance and the id. An inline projection reads that, not the session's write, as Marten's inline projection
    // reads the database before the commit's own writes run.
    private Dictionary<(object Bucket, object Id), object?>? _preImages;

    /// <summary>True while the session's own pending changes are applied, so their pre-images are recorded.</summary>
    internal bool CapturingPreImages { get; set; }

    /// <summary>Record what <paramref name="bucket" /> held under <paramref name="id" /> before the session's write.
    /// The first write in the commit wins.</summary>
    internal void RecordPreImage(object bucket, object id, object? before)
    {
        _preImages ??= new Dictionary<(object, object), object?>();
        _preImages.TryAdd((bucket, id), before);
    }

    /// <summary>What an inline projection reads for a document the session itself stored in this commit.</summary>
    internal bool TryFindPreImage(object bucket, object id, out object? before)
    {
        before = null;
        return _preImages != null && _preImages.TryGetValue((bucket, id), out before);
    }

    /// <summary>Once a projection writes the document, its later reads see that write.</summary>
    internal void ForgetPreImage(object bucket, object id) => _preImages?.Remove((bucket, id));
}

/// <summary>
/// The reference <see cref="IDocumentDeletion" /> — type and identity, no document instance.
/// </summary>
internal record InMemoryDeletion(Type DocumentType, object? Id) : IDocumentDeletion;

/// <summary>
/// Wraps an <see cref="IQueryable{T}" /> so that every LINQ operator applied to it keeps returning a
/// queryable whose provider implements <see cref="IDocumentQueryExecutor" />.
/// </summary>
/// <remarks>
/// <para>
/// This is the whole of what a store owes the async terminators, and the reason the hook hangs off
/// the provider: <see cref="IQueryable.Provider" /> is what <c>System.Linq.Queryable</c> threads
/// through <c>Where</c> / <c>Select</c> / <c>OrderBy</c>, so wrapping it once at
/// <c>Query&lt;T&gt;()</c> survives an arbitrarily long chain.
/// </para>
/// <para>
/// It implements <see cref="IOrderedQueryable{T}" />, not merely <see cref="IQueryable{T}" />,
/// because <c>Queryable.OrderBy</c> hard-casts its provider's <c>CreateQuery&lt;T&gt;</c> result to
/// <see cref="IOrderedQueryable{T}" /> — a queryable wrapper that only implements
/// <see cref="IQueryable{T}" /> throws <see cref="InvalidCastException" /> on the first
/// <c>OrderBy</c>. This is a constraint of <c>System.Linq</c> rather than of the document contract,
/// but any store wrapping its queryable has to satisfy it, so it is called out here.
/// </para>
/// </remarks>
internal class InMemoryDocumentQueryable<T> : IOrderedQueryable<T>
{
    private readonly IQueryable<T> _inner;

    internal InMemoryDocumentQueryable(InMemoryDocumentQueryProvider provider, IQueryable<T> inner)
    {
        Provider = provider;
        _inner = inner;
    }

    internal static IQueryable<T> Wrap(IQueryable<T> inner)
        => new InMemoryDocumentQueryable<T>(new InMemoryDocumentQueryProvider(inner.Provider), inner);

    public Type ElementType => _inner.ElementType;

    public Expression Expression => _inner.Expression;

    public IQueryProvider Provider { get; }

    public IEnumerator<T> GetEnumerator() => _inner.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal class InMemoryDocumentQueryProvider : IQueryProvider, IDocumentQueryExecutor
{
    private readonly IQueryProvider _inner;

    internal InMemoryDocumentQueryProvider(IQueryProvider inner) => _inner = inner;

    public IQueryable CreateQuery(Expression expression) => _inner.CreateQuery(expression);

    public IQueryable<TElement> CreateQuery<TElement>(Expression expression)
        => new InMemoryDocumentQueryable<TElement>(this, _inner.CreateQuery<TElement>(expression));

    public object? Execute(Expression expression) => _inner.Execute(expression);

    public TResult Execute<TResult>(Expression expression) => _inner.Execute<TResult>(expression);

    public Task<IReadOnlyList<TDoc>> ExecuteToListAsync<TDoc>(IQueryable<TDoc> queryable, CancellationToken token)
        => Task.FromResult<IReadOnlyList<TDoc>>(queryable.ToList());

    public Task<TDoc?> ExecuteFirstOrDefaultAsync<TDoc>(IQueryable<TDoc> queryable, CancellationToken token)
        => Task.FromResult<TDoc?>(queryable.FirstOrDefault());

    public Task<int> ExecuteCountAsync<TDoc>(IQueryable<TDoc> queryable, CancellationToken token)
        => Task.FromResult(queryable.Count());

    public Task<bool> ExecuteAnyAsync<TDoc>(IQueryable<TDoc> queryable, CancellationToken token)
        => Task.FromResult(queryable.Any());
}
