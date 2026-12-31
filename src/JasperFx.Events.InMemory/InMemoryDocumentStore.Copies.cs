using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Switchovers;

namespace JasperFx.Events.InMemory;

/// <summary>
/// jasperfx#1572: a second set of a projection's documents beside the live ones, and the switch to it. The reference
/// implementation of <see cref="IProjectionCopyStorage" />.
/// </summary>
/// <remarks>
/// The copy's agents run on a second <see cref="InMemoryDocumentStore" /> with its own documents of the types that the
/// projection writes, which shares everything else with this one: the documents of all other types, the events, the progression, the dead letters, the registrations and the commit gate. The
/// switch exchanges the documents of the projection's types between the two, inside one commit.
/// </remarks>
public partial class InMemoryDocumentStore
{
    // All guarded by the commit gate
    private readonly Dictionary<string, long> _generations = new();
    private readonly StrongBox<bool> _isProtected = new();
    private readonly Dictionary<(string Name, uint Version), CopyRow> _copies = new();

    // On the store that a copy's agents run on
    private readonly bool _isCopy;

    // The live store, on that of a copy
    private readonly InMemoryDocumentStore? _live;

    private sealed class CopyRow(ProjectionCopyRecord record, InMemoryDocumentStore documents)
    {
        public ProjectionCopyRecord Record { get; set; } = record;
        public InMemoryDocumentStore Documents { get; } = documents;
        public Dictionary<string, ProjectionCopyShard> Shards { get; } = new();
    }

    public InMemoryDocumentStore()
    {
    }

    private InMemoryDocumentStore(InMemoryDocumentStore live, IReadOnlySet<Type> ownRoots, bool isCopy = true)
    {
        _isCopy = isCopy;
        if (isCopy) _live = live;

        _documents = new(live._documents, x => ownRoots.Contains(x.Type));
        _metadata = new(live._metadata, x => ownRoots.Contains(x.Root));

        _gate = live._gate;
        _holdsGate = live._holdsGate;
        _streams = live._streams;
        _events = live._events;
        _progression = live._progression;
        _generations = live._generations;
        _isProtected = live._isProtected;
        _parked = live._parked;
        _deadLetters = live._deadLetters;
        _unreadable = live._unreadable;
        _rebuildPlans = live._rebuildPlans;
        _sliceIndex = live._sliceIndex;
        _openTelemetry = live._openTelemetry;
        _projections = live.Projections;
        _database = live.Database;
        _rollouts = live.ProjectionRollouts;

        Events = live.Events;
        Identity = live.Identity;
        ConjoinedTypes = live.ConjoinedTypes;
        OptimisticConcurrencyTypes = live.OptimisticConcurrencyTypes;
        MappedVersionMembers = live.MappedVersionMembers;
        DocumentTypes = live.DocumentTypes;
        SoftDeletedTypes = live.SoftDeletedTypes;
        SubClassRoots = live.SubClassRoots;
        ResiliencePipeline = live.ResiliencePipeline;
        DcbConflictsIgnoreEventTypes = live.DcbConflictsIgnoreEventTypes;
    }

    /// <summary>
    /// Can a projection be built a second time beside the live one and take over from it (jasperfx#1572)? Off by default,
    /// as on Marten. Set it before a daemon starts.
    /// </summary>
    public bool SupportsProjectionSwitchovers { get; set; }

    /// <summary>
    /// Where the messages that async projections publish go. Null, the default, refuses them: this store has no outbox of
    /// its own.
    /// </summary>
    public Documents.IMessageOutbox? MessageOutbox { get; set; }

    /// <inheritdoc />
    public IProjectionCopyStorage ProjectionCopyStorageFor(IEventDatabase database)
        => new InMemoryProjectionCopyStorage(this);

    /// <inheritdoc />
    public IEventStore<IInMemoryDocumentSession, IInMemoryQuerySession> StoreForCopy(IEventDatabase database,
        ProjectionCopyRecord copy)
    {
        using (EnterReadGate())
        {
            return _copies.TryGetValue((copy.ProjectionName, copy.Version), out var row) &&
                   row.Record.CopyId == copy.CopyId
                ? row.Documents
                : throw new InvalidOperationException($"There is no copy of '{copy.ProjectionName}' any more.");
        }
    }

    /// <summary>For tests: a session on the documents of a projection that are not live, or null without a copy.</summary>
    internal InMemoryDocumentSession? QuerySessionForCopy(string projectionName, uint version = 1)
    {
        using (EnterReadGate())
        {
            return _copies.TryGetValue((projectionName, version), out var row) ? row.Documents.QuerySession() : null;
        }
    }

    /// <summary>
    /// For tests: awaited inside the switch, before anything is changed and again before it commits. An exception from
    /// either one rolls the switch back, as a node that crashes there does on a real store.
    /// </summary>
    internal Func<ProjectionSwitchRequest, bool, Task>? DuringProjectionSwitch { get; set; }

    /// <summary>
    /// For tests: the same data, for a process on a version that knows nothing of switchovers. It doesn't read their
    /// record, and its batches carry no generation.
    /// </summary>
    internal InMemoryDocumentStore ForOlderVersion()
        => new(this, new HashSet<Type>(), false) { MessageOutbox = MessageOutbox };

    /// <summary>
    /// For tests: awaited when a switch begins, before the store looks at anything and outside its lock, so the hook can
    /// change the record as another caller would.
    /// </summary>
    internal Func<ProjectionSwitchRequest, Task>? BeforeProjectionSwitch { get; set; }

    /// <summary>
    /// For tests, on the live store: awaited after a batch of a copy's agent committed, outside the store's lock. A hook
    /// that waits holds the copy where it is, while the live shards go on.
    /// </summary>
    internal Func<Task>? CopyBatchCommitted { get; set; }

    internal Func<Task>? CopyBatchCommittedHook => _live?.CopyBatchCommitted;

    /// <summary>For tests: awaited after the switch committed, before the caller hears of it.</summary>
    internal Func<ProjectionSwitchRequest, Task>? AfterProjectionSwitch { get; set; }

    /// <summary>What a switch finds out after its commit, for a test.</summary>
    internal IReadOnlyList<ProjectionCopyProblem> NoticesAfterProjectionSwitch { get; set; } = [];

    // Inside a projection batch's commit. A batch that carries an older generation is from an agent that missed a switch.
    internal void AssertGeneration(ShardName shard, long generation)
    {
        if (_isProtected.Value && !shard.IsCopy && generation < _generations.GetValueOrDefault(shard.Identity))
        {
            throw new ProgressionProgressOutOfOrderException(shard);
        }
    }

    // With members: a composite has one generation for all of its rows
    private long generationOf(ShardName shard)
    {
        var names = tryFindVersion(shard.Name, shard.Version, out var source) && membersOf(source!) is { Length: > 0 } members
            ? members.Select(x => ShardName.Compose(x.Name, shard.ShardKey, shard.TenantId, x.Version)).Prepend(shard)
            : [shard];
        return names.Max(x => _generations.GetValueOrDefault(x.Identity));
    }

    // A composite has version 0 by default, and its rows are read back with version 1
    private static bool isSameVersion(uint one, uint other) => Math.Max(1, one) == Math.Max(1, other);

    private bool tryFindVersion(string name, uint version,
        out IProjectionSource<IInMemoryDocumentSession, IInMemoryQuerySession>? source)
    {
        source = Projections.All.FirstOrDefault(x => x.Name == name && isSameVersion(x.Version, version));
        return source != null;
    }

    private static ProjectionCopyMember[] membersOf(
        IProjectionSource<IInMemoryDocumentSession, IInMemoryQuerySession> source)
        => source is CompositeProjection<IInMemoryDocumentSession, IInMemoryQuerySession> composite
            ? composite.AllProjections().Select(x => new ProjectionCopyMember(x.Name, x.Version)).ToArray()
            : [];

    // A composite's copy that starts at a later event starts there with its members. A live composite is rewound with its
    // own row only.
    private IEnumerable<string> withMembers(string shardIdentity)
    {
        yield return shardIdentity;

        if (!ShardName.TryParse(shardIdentity, out var shard) || !shard!.IsCopy ||
            !tryFindVersion(shard.ForLive().Name, shard.Version, out var source) ||
            source is not CompositeProjection<IInMemoryDocumentSession, IInMemoryQuerySession> { KeepsUnchangedMembers: false })
        {
            yield break;
        }

        foreach (var member in membersOf(source))
        {
            yield return memberShard(shard, member).ForCopy().Identity;
        }
    }

    private static ShardName memberShard(ShardName composite, ProjectionCopyMember member)
        => ShardName.Compose(member.Name, composite.ShardKey, composite.TenantId, member.Version);

    // The rows of one projection version, without the fence of its shard count, by the name the live shard has
    private Dictionary<string, (ShardName Name, long Position)> rowsOf(string projectionName, uint version)
    {
        var rows = new Dictionary<string, (ShardName, long)>();
        foreach (var (key, row) in _progression)
        {
            if (!ShardName.TryParse(key, out var name) || name!.Name != projectionName || !isSameVersion(name.Version, version)) continue;
            if (row.Sequence == 0 || ShardLayout.IsFence(row.Sequence)) continue;
            rows[name.ForLive().Identity] = (name.ForLive(), row.Sequence);
        }

        return rows;
    }

    private void removeCopyProgressionRows(ProjectionCopyRecord record)
    {
        foreach (var member in record.Members.Prepend(new ProjectionCopyMember(record.ProjectionName, record.Version)))
        {
            var copy = member.Name + ShardName.CopySuffix;
            foreach (var key in _progression.Keys
                         .Where(x => ShardName.TryParse(x, out var name) && name!.Name == copy &&
                                     isSameVersion(name.Version, member.Version)).ToArray())
            {
                _progression.Remove(key);
            }

            _deadLetters.RemoveAll(x => x.ProjectionName == copy);

            // Of a copy that was built by identity. One that is left would tell the next copy that identities are done.
            foreach (var key in _rebuildPlans.Keys.Where(x => ShardName.TryParse(x, out var name) && name!.Name == copy &&
                                                              isSameVersion(name.Version, member.Version)).ToArray())
            {
                _rebuildPlans.Remove(key);
            }
        }
    }

    // Everything of one document type that is live here changes places with what the other store has of it
    private void exchangeDocuments(Type documentType, InMemoryDocumentStore other)
    {
        var root = RootOf(documentType);
        exchange(_documents, other._documents, x => x.Type == root);
        exchange(_metadata, other._metadata, x => x.Root == root);
    }

    private static void exchange<TKey, TValue>(InMemoryRows<TKey, TValue> one, InMemoryRows<TKey, TValue> other,
        Func<TKey, bool> isMoved) where TKey : notnull
    {
        var fromOne = one.Where(x => isMoved(x.Key)).ToArray();
        var fromOther = other.Where(x => isMoved(x.Key)).ToArray();
        foreach (var (key, _) in fromOne) one.TryRemove(key, out _);
        foreach (var (key, _) in fromOther) other.TryRemove(key, out _);
        foreach (var (key, value) in fromOne) other[key] = value;
        foreach (var (key, value) in fromOther) one[key] = value;
    }

    private sealed class InMemoryProjectionCopyStorage(InMemoryDocumentStore store) : IProjectionCopyStorage
    {
        private DateTimeOffset now() => store.Events.TimeProvider.GetUtcNow();

        public Task<ProjectionCopySnapshot> FetchAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using (store.EnterReadGate())
            {
                return Task.FromResult(new ProjectionCopySnapshot(now(),
                    store._copies.Values.Select(x => x.Record).ToArray(),
                    store._copies.Values.SelectMany(x => x.Shards.Values).ToArray()) { IsProtected = store._isProtected.Value });
            }
        }

        public Task<ProjectionCopyCheck> CheckAsync(string projectionName, uint version, CancellationToken token)
            => Task.FromResult(new ProjectionCopyCheck(check(projectionName, version).ToArray(), []));

        private IEnumerable<ProjectionCopyProblem> check(string projectionName, uint version)
        {
            if (!store.tryFindVersion(projectionName, version, out var source) ||
                source!.Lifecycle != ProjectionLifecycle.Async)
            {
                yield return new ProjectionCopyProblem(ProjectionCopyCodes.UnknownProjection,
                    $"There is no async projection '{projectionName}' with version {version}.");
                yield break;
            }

            if (source is not CompositeProjection<IInMemoryDocumentSession, IInMemoryQuerySession> composite) yield break;

            if (composite.KeepsUnchangedMembers)
            {
                yield return new ProjectionCopyProblem(ProjectionCopyCodes.UnsupportedProjection,
                    $"'{projectionName}' keeps the documents of unchanged members ({nameof(composite.KeepUnchangedMembers)}), and a copy builds all of them. Turn the option off for this deployment, start the switchover again, and turn it on again after the switch.");
            }

            foreach (var member in composite.AllProjections()
                         .OfType<CompositeProjection<IInMemoryDocumentSession, IInMemoryQuerySession>>())
            {
                yield return new ProjectionCopyProblem(ProjectionCopyCodes.UnsupportedProjection,
                    $"The member '{member.Name}' is a composite itself.") { Member = member.Name };
            }
        }

        public Task<ProjectionCopyCheck> CompareDocumentsAsync(ProjectionCopyRecord record, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using (store.EnterReadGate())
            {
                if (!store._copies.TryGetValue((record.ProjectionName, record.Version), out var row) ||
                    !store.tryFindVersion(record.ProjectionName, record.Version, out var source))
                {
                    return Task.FromResult(ProjectionCopyCheck.Clean);
                }

                var notices = new List<ProjectionCopyProblem>();
                foreach (var type in source!.PublishedTypes())
                {
                    var live = idsOf(store, type);
                    var copy = idsOf(row.Documents, type);

                    add(ProjectionCopyCodes.DocumentsOnlyInCopy, copy.Except(live).Count(), type,
                        "exist only in the copy. The application deleted them, and they come back with the switch.", true);
                    add(ProjectionCopyCodes.DocumentsOnlyInLive, live.Except(copy).Count(), type,
                        "exist only in the live tables, and are gone after the switch.", false);
                }

                return Task.FromResult(new ProjectionCopyCheck([], notices));

                void add(string code, int count, Type type, string text, bool needsPerson)
                {
                    if (count == 0) return;
                    notices.Add(new ProjectionCopyProblem(code, $"{count} documents of {type.Name} {text}")
                    {
                        Count = count, NeedsPerson = needsPerson
                    });
                }
            }
        }

        private static HashSet<(string, object)> idsOf(InMemoryDocumentStore store, Type documentType)
        {
            var root = store.RootOf(documentType);
            return store._documents.Where(x => x.Key.Type == root)
                .SelectMany(x => x.Value.Keys.Where(id => !store.IsDeleted(root, x.Key.Tenant, id))
                    .Select(id => (x.Key.Tenant, id))).ToHashSet();
        }

        public async Task<ProjectionCopyCheck> CreateAsync(ProjectionCopyRecord record, CancellationToken token)
        {
            var result = await CheckAsync(record.ProjectionName, record.Version, token).ConfigureAwait(false);
            if (!result.Ok) return result;

            await store.CommitAtomicallyAsync(_ =>
            {
                var key = (record.ProjectionName, record.Version);
                if (store._copies.ContainsKey(key))
                {
                    result = new ProjectionCopyCheck([
                        new ProjectionCopyProblem(ProjectionCopyCodes.CopyExists,
                            $"'{record.ProjectionName}' has a copy already.")
                    ], []);
                    return Task.CompletedTask;
                }

                store.removeCopyProgressionRows(record);
                store._copies[key] = new CopyRow(record with { Revision = 0 }, new InMemoryDocumentStore(store, rootsOf(record)));
                return Task.CompletedTask;
            }, new InMemoryChangeSet(), token).ConfigureAwait(false);

            return result;
        }

        private HashSet<Type> rootsOf(ProjectionCopyRecord record)
        {
            store.tryFindVersion(record.ProjectionName, record.Version, out var source);
            return source!.PublishedTypes().Select(store.RootOf).ToHashSet();
        }

        public async Task<bool> TryUpdateAsync(ProjectionCopyRecord record, CancellationToken token)
        {
            var updated = false;
            await store.CommitAtomicallyAsync(_ =>
            {
                if (tryFind(record, out var row))
                {
                    // Through its text, as a store with a database does it
                    row!.Record = ProjectionCopyRecord.FromJson(record.ToJson()) with { Revision = record.Revision + 1 };
                    updated = true;
                }

                return Task.CompletedTask;
            }, new InMemoryChangeSet(), token).ConfigureAwait(false);

            return updated;
        }

        private bool tryFind(ProjectionCopyRecord record, out CopyRow? row)
            => store._copies.TryGetValue((record.ProjectionName, record.Version), out row) &&
               row.Record.Revision == record.Revision && row.Record.CopyId == record.CopyId;

        public Task ReportShardAsync(ProjectionCopyShard shard, CancellationToken token)
            => store.CommitAtomicallyAsync(_ =>
            {
                if (store._copies.TryGetValue((shard.ProjectionName, shard.Version), out var row))
                {
                    row.Shards[shard.ShardIdentity] = ProjectionCopyShard.FromJson(shard.ToJson()) with { ReportedAt = now() };
                }

                return Task.CompletedTask;
            }, new InMemoryChangeSet(), token);

        public Task<long> ReadGenerationAsync(ShardName shard, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using (store.EnterReadGate())
            {
                return Task.FromResult(store.generationOf(shard));
            }
        }

        public async Task<ProjectionSwitchResult> SwitchAsync(ProjectionSwitchRequest request, CancellationToken token)
        {
            if (store.BeforeProjectionSwitch is { } first) await first(request).ConfigureAwait(false);

            var problems = check(request.Record.ProjectionName, request.Record.Version).ToList();
            if (problems.Count > 0) return ProjectionSwitchResult.Refused(problems.ToArray());

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(request.TimeLimit);

            var notices = new List<ProjectionCopyProblem>();
            var membersBehind = new Dictionary<string, long>();
            var outcome = ProjectionSwitchOutcome.Refused;
            await store.CommitAtomicallyAsync(async _ =>
            {
                if (!tryFind(request.Record, out var row) || row!.Record.State != ProjectionCopyState.Switching)
                {
                    outcome = ProjectionSwitchOutcome.NotSwitching;
                    return;
                }

                if (store.DuringProjectionSwitch is { } before)
                {
                    await before(request, false).WaitAsync(limit.Token).ConfigureAwait(false);
                }

                comparePositions(request, problems, notices, membersBehind);
                findParked(request.Record, problems);
                if (problems.Count > 0) return;

                if (store.DuringProjectionSwitch is { } last)
                {
                    await last(request, true).WaitAsync(limit.Token).ConfigureAwait(false);
                }

                // Nothing below can fail, so nothing has to be undone
                store.tryFindVersion(request.Record.ProjectionName, request.Record.Version, out var source);
                foreach (var type in source!.PublishedTypes().Select(store.RootOf).Distinct())
                {
                    store.exchangeDocuments(type, row.Documents);
                }

                foreach (var expected in request.Expected)
                {
                    var generation = store.generationOf(expected.Name) + 1;
                    store._generations[expected.Name.Identity] = generation;
                    foreach (var member in request.Record.Members)
                    {
                        store._generations[memberShard(expected.Name, member).Identity] = generation;
                    }
                }

                foreach (var (identity, position) in membersBehind)
                {
                    store._progression[identity] = (position, store.Events.TimeProvider.GetUtcNow());
                }

                store._isProtected.Value = true;
                row.Record = ProjectionCopyRecord.FromJson(request.CompletedWith(notices).ToJson()) with
                {
                    Revision = request.Record.Revision + 1
                };
                outcome = ProjectionSwitchOutcome.Switched;
            }, new InMemoryChangeSet(), limit.Token).ConfigureAwait(false);

            if (outcome == ProjectionSwitchOutcome.Switched && store.AfterProjectionSwitch is { } after)
            {
                await after(request).ConfigureAwait(false);
            }

            return new ProjectionSwitchResult(outcome, problems, 
                outcome == ProjectionSwitchOutcome.Switched ? [..notices, ..store.NoticesAfterProjectionSwitch] : []);
        }

        private void comparePositions(ProjectionSwitchRequest request, List<ProjectionCopyProblem> problems,
            List<ProjectionCopyProblem> notices, Dictionary<string, long> membersBehind)
        {
            var expected = request.Expected.ToDictionary(x => x.Name.Identity, x => (x.Name, x.Sequence));
            compare(request.Record.ProjectionName, request.Record.Version, null, expected);

            foreach (var member in request.Record.Members)
            {
                compare(member.Name, member.Version, member.Name, request.Expected
                    .Select(x => (Name: memberShard(x.Name, member), x.Sequence))
                    .ToDictionary(x => x.Name.Identity, x => (x.Name, x.Sequence)));
            }

            void compare(string name, uint version, string? member, Dictionary<string, (ShardName Name, long Position)> wanted)
            {
                var live = store.rowsOf(name, version);
                var copy = store.rowsOf(name + ShardName.CopySuffix, version);

                foreach (var identity in wanted.Keys.Union(live.Keys).Union(copy.Keys).Order(StringComparer.Ordinal))
                {
                    var at = live.TryGetValue(identity, out var l) ? l.Position : 0;
                    var copyAt = copy.TryGetValue(identity, out var c) ? c.Position : 0;
                    var wantedAt = wanted.TryGetValue(identity, out var w) ? w.Position : 0;
                    if (at == wantedAt && copyAt == wantedAt) continue;

                    // A rewind or a later start that moved only the composite's own row left it there. The live tables
                    // are retired now, and from here on the row is about those of the copy, which are at this position.
                    if (member != null && at < wantedAt && copyAt == wantedAt)
                    {
                        membersBehind[identity] = wantedAt;
                        notices.Add(new ProjectionCopyProblem(ProjectionCopyCodes.MemberPositionsSet,
                            $"The progress of this member was still at {at}. The switch set it to {wantedAt}, where the composite is.")
                        {
                            Shard = identity, Tenant = w.Name.TenantId, Member = member
                        });
                        continue;
                    }

                    problems.Add(new ProjectionCopyProblem(ProjectionCopyCodes.NotSamePosition,
                        $"The live shard is at {at}, its copy at {copyAt}, and the switch was asked for at {wantedAt}.")
                    {
                        Shard = identity, Tenant = (l.Name ?? c.Name ?? w.Name).TenantId, Member = member
                    });
                }
            }
        }

        private void findParked(ProjectionCopyRecord record, List<ProjectionCopyProblem> problems)
        {
            var names = record.Members.Append(new ProjectionCopyMember(record.ProjectionName, record.Version)).ToArray();
            foreach (var parked in store._parked.Values
                         .Where(x => names.Any(n => n.Name == x.ProjectionName && isSameVersion(n.Version, x.ProjectionVersion)))
                         .GroupBy(x => ShardName.Compose(x.ProjectionName, x.ShardKey, version: x.ProjectionVersion).Identity))
            {
                problems.Add(new ProjectionCopyProblem(ProjectionCopyCodes.ParkedIdentities,
                    $"{parked.Count()} identities of this shard are parked. Replay or discard them first.")
                {
                    Shard = parked.Key, Count = parked.Count()
                });
            }
        }

        public async Task<ProjectionCopyCheck> RemoveProtectionAsync(CancellationToken token)
        {
            var problems = new List<ProjectionCopyProblem>();
            await store.CommitAtomicallyAsync(_ =>
            {
                problems.AddRange(store._copies.Values.Select(x => new ProjectionCopyProblem(ProjectionCopyCodes.CopyExists,
                    $"'{x.Record.ProjectionName}' has a switchover, or still has its old tables. Finish it, and drop them first.")
                {
                    Projection = x.Record.ProjectionName
                }));
                if (problems.Count == 0) store._isProtected.Value = false;
                return Task.CompletedTask;
            }, new InMemoryChangeSet(), token).ConfigureAwait(false);

            return new ProjectionCopyCheck(problems, []);
        }

        public Task RemoveAsync(ProjectionCopyRecord record, CancellationToken token)
            => store.CommitAtomicallyAsync(_ =>
            {
                if (store._copies.TryGetValue((record.ProjectionName, record.Version), out var row) &&
                    row.Record.CopyId == record.CopyId && row.Record.State == ProjectionCopyState.Removing)
                {
                    store._copies.Remove((record.ProjectionName, record.Version));
                    store.removeCopyProgressionRows(record);
                }

                return Task.CompletedTask;
            }, new InMemoryChangeSet(), token);
    }
}
