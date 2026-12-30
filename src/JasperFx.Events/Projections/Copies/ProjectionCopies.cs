using JasperFx.Core;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections.Definitions;

namespace JasperFx.Events.Projections.Copies;

public static class ProjectionCopiesExtensions
{
    /// <summary>
    ///     jasperfx#1572: build a second set of a projection's tables beside the live ones, and switch to it.
    /// </summary>
    /// <exception cref="NotSupportedException">The store can't, or it is not turned on.</exception>
    public static ProjectionCopies ProjectionCopies(this IEventStore store) => new(store);
}

/// <summary>
///     Builds a second set of a projection's tables beside the live ones and switches to it (jasperfx#1572). Everything
///     here only writes a request into the database and reads what became of it: the nodes that run the projection do
///     the work, so this can be called from any process that has the store, and it doesn't matter if that process ends.
/// </summary>
/// <remarks>
///     Every method takes the <see cref="IEventDatabase.Identifier" /> of a database. Without one it works on every
///     database of the store, one after the other, and answers with one result for each.
/// </remarks>
public sealed class ProjectionCopies
{
    private static readonly TimeSpan PollingInterval = TimeSpan.FromMilliseconds(250);

    // For the clock of a node that is behind the database's, and a store that is inside its commit
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);

    private readonly IEventStore _store;

    internal ProjectionCopies(IEventStore store)
    {
        if (!store.SupportsProjectionCopies)
        {
            throw new NotSupportedException(
                $"The event store {store.Subject} does not build copies of a projection's tables, or that is not turned on (jasperfx#1572).");
        }

        _store = store;
    }

    /// <summary>
    ///     Start building a copy. The nodes that run the projection fill it from the first event, without side effects,
    ///     and it follows the live tables until the switch. Deploy the projection's new code to every node first.
    /// </summary>
    public Task<IReadOnlyList<ProjectionCopyResult>> StartAsync(string projectionName,
        ProjectionCopyOptions? options = null, uint? version = null, string? databaseIdentifier = null,
        CancellationToken token = default)
    {
        options ??= _store.DefaultProjectionCopyOptions;
        options.AssertValid();
        var target = findProjection(projectionName, version);

        return forEachDatabaseAsync(target, databaseIdentifier, async (_, storage) =>
        {
            if (unsupportedReason(target) is { } unsupported) return failed(unsupported);

            var snapshot = await storage.FetchAsync(token).ConfigureAwait(false);
            var record = new ProjectionCopyRecord
            {
                ProjectionName = target.Name,
                Version = target.Version,
                CopyId = Guid.NewGuid(),
                State = ProjectionCopyState.Building,
                Direction = ProjectionCopyDirection.Forward,
                SwitchMode = options.SwitchMode,
                MaxGap = options.MaxGap,
                CatchUpTimeout = options.CatchUpTimeout,
                SwitchTimeout = options.SwitchTimeout,
                CompareDocumentsAge = options.CompareDocumentsAge,
                CompareDocumentsTimeout = options.CompareDocumentsTimeout,
                StartedAt = snapshot.Now,
                StartedBy = Caller,
                Definition = target.Definition?.ToJson(),
                Members = target.Members
            };

            var check = await storage.CreateAsync(record, token).ConfigureAwait(false);
            return new Outcome(check.Ok, check.Problems, [..check.Notices, ..target.Notices]);
        }, token);
    }

    /// <summary>
    ///     Where every copy is, or those of one projection. Reads the database, and changes nothing.
    /// </summary>
    public async Task<IReadOnlyList<ProjectionCopyStatus>> ReadStatusAsync(string? projectionName = null,
        string? databaseIdentifier = null, CancellationToken token = default)
    {
        var statuses = new List<ProjectionCopyStatus>();
        foreach (var database in await databasesAsync(databaseIdentifier).ConfigureAwait(false))
        {
            var snapshot = await _store.ProjectionCopyStorageFor(database).FetchAsync(token).ConfigureAwait(false);
            foreach (var record in snapshot.Records
                         .Where(x => projectionName == null || x.ProjectionName.EqualsIgnoreCase(projectionName))
                         .OrderBy(x => x.ProjectionName, StringComparer.Ordinal).ThenBy(x => x.Version))
            {
                statuses.Add(await readStatusAsync(database, snapshot, record, token).ConfigureAwait(false));
            }
        }

        return statuses;
    }

    /// <summary>
    ///     Switch to the copy, and wait for the outcome. The nodes hold the projection's live shards for the time it
    ///     takes, let the copy catch up to exactly where they stopped, and exchange the tables. When anything is not
    ///     right the live shards go on as if nothing had happened, and the result has every reason.
    /// </summary>
    public Task<IReadOnlyList<ProjectionCopyResult>> SwitchAsync(string projectionName, uint? version = null,
        string? databaseIdentifier = null, CancellationToken token = default)
    {
        var target = findProjection(projectionName, version);
        return forEachDatabaseAsync(target, databaseIdentifier,
            (database, storage) => switchAsync(target, database, storage, token), token);
    }

    /// <summary>
    ///     Who starts the switch from now on.
    /// </summary>
    public Task<IReadOnlyList<ProjectionCopyResult>> SetSwitchModeAsync(string projectionName,
        ProjectionSwitchMode mode, uint? version = null, string? databaseIdentifier = null,
        CancellationToken token = default)
        => changeAsync(projectionName, version, databaseIdentifier,
            (record, _, _) => record.State is ProjectionCopyState.Building or ProjectionCopyState.Switching
                ? record with { SwitchMode = mode }
                : null, token);

    /// <summary>
    ///     Go back to the tables that a switch retired. They catch up first, with the code that is deployed now and
    ///     without side effects, and then the nodes switch by themselves. Waits for that, which can take long when the
    ///     switch was long ago. The nodes go on when the wait is cancelled.
    /// </summary>
    public Task<IReadOnlyList<ProjectionCopyResult>> SwitchBackAsync(string projectionName, uint? version = null,
        string? databaseIdentifier = null, CancellationToken token = default)
    {
        var target = findProjection(projectionName, version);
        return forEachDatabaseAsync(target, databaseIdentifier, async (database, storage) =>
        {
            var notices = new List<ProjectionCopyProblem>(target.Notices);
            var begun = await updateAsync(target, storage, (record, snapshot, _) =>
            {
                if (isGoingBack(record)) return record with { SwitchMode = ProjectionSwitchMode.WhenReady };
                if (record is not { State: ProjectionCopyState.Switched, Direction: ProjectionCopyDirection.Forward })
                {
                    return null;
                }

                if (describeDifference(record.RetiredDefinition, target.Definition) is { } difference)
                {
                    notices.Add(new ProjectionCopyProblem(ProjectionCopyCodes.DefinitionDiffers,
                        $"The code that runs now is not the code that wrote the retired tables last. {difference}"));
                }

                return record with
                {
                    State = ProjectionCopyState.Building,
                    Direction = ProjectionCopyDirection.Back,
                    SwitchMode = ProjectionSwitchMode.WhenReady,
                    StartedAt = snapshot.Now,
                    StartedBy = Caller,
                    ReadySince = null,
                    LastAttempt = null,
                    Definition = target.Definition?.ToJson()
                };
            }, token).ConfigureAwait(false);

            if (!begun.Succeeded) return begun;

            while (true)
            {
                var snapshot = await storage.FetchAsync(token).ConfigureAwait(false);
                var record = snapshot.Find(target.Name, target.Version);
                if (record == null) return failed(noCopy(target));

                if (record.State == ProjectionCopyState.Switched)
                {
                    return new Outcome(record.Direction == ProjectionCopyDirection.Back,
                        record.Direction == ProjectionCopyDirection.Back ? [] : [wrongState(record)], notices);
                }

                if (record is { State: ProjectionCopyState.Building, LastAttempt: { Switched: false } attempt })
                {
                    return new Outcome(false, attempt.Problems, [..notices, ..attempt.Notices]);
                }

                await Task.Delay(PollingInterval, token).ConfigureAwait(false);
            }
        }, token);
    }

    /// <summary>
    ///     Give up a copy and drop its tables. The live tables and shards are not touched. While the retired tables catch
    ///     up to go back, this stops that instead and keeps them.
    /// </summary>
    public Task<IReadOnlyList<ProjectionCopyResult>> AbandonAsync(string projectionName, uint? version = null,
        string? databaseIdentifier = null, CancellationToken token = default)
        => removeAsync(projectionName, version, databaseIdentifier, record => record switch
        {
            { State: ProjectionCopyState.Building, Direction: ProjectionCopyDirection.Back } => record with
            {
                State = ProjectionCopyState.Switched, Direction = ProjectionCopyDirection.Forward, ReadySince = null
            },
            { State: ProjectionCopyState.Building } => record with { State = ProjectionCopyState.Removing },
            _ => null
        }, token);

    /// <summary>
    ///     Drop the tables that a switch left behind. There is no going back after this.
    /// </summary>
    public Task<IReadOnlyList<ProjectionCopyResult>> DropRetiredAsync(string projectionName, uint? version = null,
        string? databaseIdentifier = null, CancellationToken token = default)
        => removeAsync(projectionName, version, databaseIdentifier,
            record => record.State == ProjectionCopyState.Switched
                ? record with { State = ProjectionCopyState.Removing }
                : null, token);

    /// <summary>
    ///     Take the definition of the projection in this process as the one every node has to have. For an edit that
    ///     changes the definition and not the documents, while a copy waits. It is the caller's word that both make the
    ///     same documents.
    /// </summary>
    public Task<IReadOnlyList<ProjectionCopyResult>> AcceptDefinitionAsync(string projectionName, uint? version = null,
        string? databaseIdentifier = null, CancellationToken token = default)
    {
        var target = findProjection(projectionName, version);
        return forEachDatabaseAsync(target, databaseIdentifier, async (_, storage) =>
        {
            var otherMembers = false;
            var outcome = await updateAsync(target, storage, (record, _, _) =>
            {
                otherMembers = !record.Members.ToHashSet().SetEquals(target.Members);
                return record.State == ProjectionCopyState.Switching || otherMembers
                    ? null
                    : record with { Definition = target.Definition?.ToJson(), ReadySince = null };
            }, token).ConfigureAwait(false);

            return otherMembers
                ? failed(new ProjectionCopyProblem(ProjectionCopyCodes.DefinitionDiffers,
                    $"The members of '{target.Name}' or their versions are not those the copy was started with, so it doesn't have their tables. Abandon the copy and start a new one."))
                : outcome;
        }, token);
    }

    /// <summary>
    ///     Compare the ids of the copy's documents with the live ones now, and keep the result with the copy. A node does
    ///     this by itself once, when the copy becomes ready. It reads the whole tables.
    /// </summary>
    public Task<IReadOnlyList<ProjectionCopyResult>> CompareDocumentsAsync(string projectionName, uint? version = null,
        string? databaseIdentifier = null, CancellationToken token = default)
    {
        var target = findProjection(projectionName, version);
        return forEachDatabaseAsync(target, databaseIdentifier, async (_, storage) =>
        {
            var record = (await storage.FetchAsync(token).ConfigureAwait(false)).Find(target.Name, target.Version);
            if (record == null) return failed(noCopy(target));
            if (record.State is not (ProjectionCopyState.Building or ProjectionCopyState.Switched))
            {
                return failed(wrongState(record));
            }

            var comparison = await CompareAsync(storage, record, token).ConfigureAwait(false);
            return new Outcome(true, [], comparison?.Notices ?? []);
        }, token);
    }

    /// <summary>
    ///     Compare, and write the result into the record. Null when the copy changed too much in the meantime.
    /// </summary>
    internal static async Task<ProjectionCopyComparison?> CompareAsync(IProjectionCopyStorage storage,
        ProjectionCopyRecord record, CancellationToken token)
    {
        IReadOnlyList<ProjectionCopyProblem> notices;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            limit.CancelAfter(record.CompareDocumentsTimeout);
            try
            {
                notices = (await storage.CompareDocumentsAsync(record, limit.Token).ConfigureAwait(false)).Notices;
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                notices =
                [
                    new ProjectionCopyProblem(ProjectionCopyCodes.DocumentsNotCompared,
                        limit.IsCancellationRequested
                            ? $"Comparing the documents of the copy with the live ones was not done after {record.CompareDocumentsTimeout}, so nobody knows whether the switch brings deleted documents back."
                            : $"Comparing the documents of the copy with the live ones failed, so nobody knows whether the switch brings deleted documents back. {e.Message}")
                ];
            }
        }

        while (true)
        {
            var snapshot = await storage.FetchAsync(token).ConfigureAwait(false);
            var current = snapshot.Find(record.ProjectionName, record.Version);
            if (current?.CopyId != record.CopyId || current.State != record.State || current.Direction != record.Direction)
            {
                return null;
            }

            var comparison = new ProjectionCopyComparison { ComparedAt = snapshot.Now, Notices = notices };
            if (await storage.TryUpdateAsync(current with { LastComparison = comparison }, token).ConfigureAwait(false))
            {
                return comparison;
            }

            await Task.Delay(PollingInterval, token).ConfigureAwait(false);
        }
    }

    private static string Caller => $"{System.Environment.MachineName}/{System.Environment.ProcessId}";

    private async Task<Outcome> switchAsync(Target target, IEventDatabase database, IProjectionCopyStorage storage,
        CancellationToken token)
    {
        // Everything that can be known before the live shards are held
        var snapshot = await storage.FetchAsync(token).ConfigureAwait(false);
        var record = snapshot.Find(target.Name, target.Version);
        if (record == null) return failed(noCopy(target));

        var status = await readStatusAsync(database, snapshot, record, token).ConfigureAwait(false);
        if (!status.Ready) return new Outcome(false, status.NotReady, status.Notices);

        var check = await storage.CheckAsync(target.Name, target.Version, token).ConfigureAwait(false);
        ProjectionCopyProblem[] notices = [..status.Notices, ..check.Notices];
        if (!check.Ok) return new Outcome(false, check.Problems, notices);

        var switching = record.Begin(snapshot.Now, Caller);
        if (!await storage.TryUpdateAsync(switching, token).ConfigureAwait(false))
        {
            // Often only ReadySince. Whoever changed it, the next look is a fresh one.
            var now = (await storage.FetchAsync(token).ConfigureAwait(false)).Find(target.Name, target.Version);
            if (now is not { State: ProjectionCopyState.Building } || now.CopyId != record.CopyId)
            {
                return failed(now == null ? noCopy(target) : wrongState(now));
            }

            return await switchAsync(target, database, storage, token).ConfigureAwait(false);
        }

        while (true)
        {
            await Task.Delay(PollingInterval, token).ConfigureAwait(false);

            snapshot = await storage.FetchAsync(token).ConfigureAwait(false);
            var current = snapshot.Find(target.Name, target.Version);
            if (current == null) return failed(noCopy(target));

            if (current.State != ProjectionCopyState.Switching || current.SwitchId != switching.SwitchId)
            {
                return current.LastAttempt is { } attempt && attempt.SwitchId == switching.SwitchId
                    ? new Outcome(attempt.Switched, attempt.Problems, [..notices, ..attempt.Notices])
                    : failed(wrongState(current));
            }

            // Every node gives up at the deadline by itself. This is for when none is left to do it.
            if (snapshot.Now <= current.SwitchDeadline + Grace) continue;

            await storage.TryUpdateAsync(current.GiveUp(snapshot.Now,
            [
                new ProjectionCopyProblem(ProjectionCopyCodes.TimedOut,
                    "No node finished the switch or gave it up in time. Does any node run this projection?")
            ]), token).ConfigureAwait(false);
        }
    }

    private Task<IReadOnlyList<ProjectionCopyResult>> removeAsync(string projectionName, uint? version,
        string? databaseIdentifier, Func<ProjectionCopyRecord, ProjectionCopyRecord?> change, CancellationToken token)
    {
        var target = findProjection(projectionName, version, mayBeUnregistered: true);
        return forEachDatabaseAsync(target, databaseIdentifier, async (_, storage) =>
        {
            // Removing already: a former call was interrupted, and this one finishes it
            var changed = await updateAsync(target, storage,
                    (record, _, _) => record.State == ProjectionCopyState.Removing ? record : change(record), token)
                .ConfigureAwait(false);
            if (!changed.Succeeded) return changed;

            while (true)
            {
                var snapshot = await storage.FetchAsync(token).ConfigureAwait(false);
                var record = snapshot.Find(target.Name, target.Version);
                if (record is not { State: ProjectionCopyState.Removing }) return new Outcome(true, [], []);

                if (ProjectionSwitch.CanRemove(record, snapshot))
                {
                    await storage.RemoveAsync(record, token).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(PollingInterval, token).ConfigureAwait(false);
                }
            }
        }, token);
    }

    private Task<IReadOnlyList<ProjectionCopyResult>> changeAsync(string projectionName, uint? version,
        string? databaseIdentifier,
        Func<ProjectionCopyRecord, ProjectionCopySnapshot, Target, ProjectionCopyRecord?> change,
        CancellationToken token)
    {
        var target = findProjection(projectionName, version);
        return forEachDatabaseAsync(target, databaseIdentifier,
            (_, storage) => updateAsync(target, storage, change, token), token);
    }

    // The change is worked out again whenever somebody else changed the record in between
    private static async Task<Outcome> updateAsync(Target target, IProjectionCopyStorage storage,
        Func<ProjectionCopyRecord, ProjectionCopySnapshot, Target, ProjectionCopyRecord?> change,
        CancellationToken token)
    {
        while (true)
        {
            var snapshot = await storage.FetchAsync(token).ConfigureAwait(false);
            var record = snapshot.Find(target.Name, target.Version);
            if (record == null) return failed(noCopy(target));

            var changed = change(record, snapshot, target);
            if (changed == null) return failed(wrongState(record));
            if (ReferenceEquals(changed, record) || changed == record) return new Outcome(true, [], []);
            if (await storage.TryUpdateAsync(changed, token).ConfigureAwait(false)) return new Outcome(true, [], []);

            await Task.Delay(PollingInterval, token).ConfigureAwait(false);
        }
    }

    private async Task<ProjectionCopyStatus> readStatusAsync(IEventDatabase database, ProjectionCopySnapshot snapshot,
        ProjectionCopyRecord record, CancellationToken token)
    {
        var live = await database.FetchProjectionPositionsAsync(record.ProjectionName, token).ConfigureAwait(false);
        var copy = await database.FetchProjectionPositionsAsync(record.ProjectionName + ShardName.CopySuffix, token)
            .ConfigureAwait(false);

        var shards = await ProjectionCopyReadiness.WithCountsAsync(database, record,
            ProjectionCopyReadiness.Shards(record, snapshot, live, copy), token).ConfigureAwait(false);
        var notReady = ProjectionCopyReadiness.NotReady(record, shards);

        var notices = shards.Where(x => x.SkippedByCopy > 0).Select(x =>
            new ProjectionCopyProblem(ProjectionCopyCodes.SkippedEvents,
                    $"The copy skipped {x.SkippedByCopy} events of this shard, and the live side {x.SkippedByLive}.")
                { Shard = x.Shard, Tenant = x.Tenant, Count = x.SkippedByCopy }).ToList();

        return new ProjectionCopyStatus
        {
            ProjectionName = record.ProjectionName,
            Version = record.Version,
            Database = database.Identifier,
            State = record.State,
            Direction = record.Direction,
            SwitchMode = record.SwitchMode,
            Ready = notReady.Count == 0,
            NotReady = notReady,
            Notices = notices,
            ReadySince = record.ReadySince,
            ReadyFor = record.ReadySince == null ? null : snapshot.Now - record.ReadySince,
            StartedAt = record.StartedAt,
            StartedBy = record.StartedBy,
            SwitchedAt = record.SwitchedAt,
            LastAttempt = record.LastAttempt,
            Shards = shards
        };
    }

    private async Task<IReadOnlyList<ProjectionCopyResult>> forEachDatabaseAsync(Target target,
        string? databaseIdentifier, Func<IEventDatabase, IProjectionCopyStorage, Task<Outcome>> action,
        CancellationToken token)
    {
        var results = new List<ProjectionCopyResult>();
        foreach (var database in await databasesAsync(databaseIdentifier).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();

            var storage = _store.ProjectionCopyStorageFor(database);
            var outcome = await action(database, storage).ConfigureAwait(false);
            var after = (await storage.FetchAsync(token).ConfigureAwait(false)).Find(target.Name, target.Version);
            results.Add(new ProjectionCopyResult
            {
                Database = database.Identifier,
                ProjectionName = target.Name,
                Succeeded = outcome.Succeeded,
                Problems = outcome.Problems,
                Notices = outcome.Notices,
                State = after?.State
            });
        }

        return results;
    }

    private async Task<IReadOnlyList<IEventDatabase>> databasesAsync(string? identifier)
    {
        var databases = await _store.AllDatabases().ConfigureAwait(false);
        if (identifier == null) return databases;

        var matching = databases.Where(x => x.Identifier.EqualsIgnoreCase(identifier)).ToArray();
        return matching.Length > 0
            ? matching
            : throw new ArgumentOutOfRangeException(nameof(identifier), identifier,
                $"The store has no database '{identifier}'. It has {databases.Select(x => x.Identifier).Join(", ")}");
    }

    private Target findProjection(string projectionName, uint? version, bool mayBeUnregistered = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        var registered = _store.RegisteredShardNames(includeCompositeMembers: false)
            .Where(x => x.Name.EqualsIgnoreCase(projectionName) && (version == null || x.Version == version))
            .Select(x => (x.Name, x.Version)).Distinct().ToArray();

        if (registered.Length == 0 && mayBeUnregistered) return new Target(projectionName, version ?? 1, null);
        if (registered.Length == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(projectionName), projectionName,
                $"'{projectionName}' is not a registered asynchronous projection{(version == null ? "" : $" with version {version}")}.");
        }

        if (registered.Length > 1)
        {
            throw new ArgumentException(
                $"'{projectionName}' is registered with the versions {registered.Select(x => x.Version.ToString()).Join(", ")}. Say which one.",
                nameof(version));
        }

        var (name, only) = registered[0];
        return new Target(name, only, definitionOf(_store, name, only));
    }

    internal static ProjectionDefinition? definitionOf(IEventStore store, string name, uint version)
    {
        try
        {
            return store.ProjectionDefinitions().FirstOrDefault(x => x.Name == name && x.Version == version);
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>What differs, for a person, or null when both are the same as far as can be seen.</summary>
    internal static string? describeDifference(string? recorded, ProjectionDefinition? running)
    {
        if (recorded == null || running == null) return null;

        var comparison = ProjectionDefinitionComparison.Compare(ProjectionDefinition.FromJson(recorded), running);
        return comparison.IsSame
            ? null
            : comparison.Changes.Count == 0
                ? "Their definitions differ."
                : $"What differs: {comparison.Changes.Take(5).Select(x => x.ToString()).Join("; ")}{(comparison.Changes.Count > 5 ? $", and {comparison.Changes.Count - 5} more" : "")}.";
    }

    private static ProjectionCopyProblem? unsupportedReason(Target target)
        => target.Definition switch
        {
            null => new ProjectionCopyProblem(ProjectionCopyCodes.UnsupportedProjection,
                $"'{target.Name}' is not an asynchronous projection with documents of its own."),
            { } definition when definition.Members.FirstOrDefault(x => x.Members.Count > 0) is { } nested =>
                new ProjectionCopyProblem(ProjectionCopyCodes.UnsupportedProjection,
                    $"'{nested.Name}' is a composite projection inside the composite '{target.Name}'. That can't have a copy.")
                {
                    Member = nested.Name
                },
            _ => null
        };

    private static bool isGoingBack(ProjectionCopyRecord record)
        => record is { State: ProjectionCopyState.Building, Direction: ProjectionCopyDirection.Back };

    private static ProjectionCopyProblem noCopy(Target target)
        => new(ProjectionCopyCodes.NoCopy, $"There is no copy of '{target.Name}'.");

    private static ProjectionCopyProblem wrongState(ProjectionCopyRecord record)
        => new(ProjectionCopyCodes.WrongState,
            $"That is not possible while the copy of '{record.ProjectionName}' is {record.State}, {record.Direction}.");

    private static Outcome failed(params ProjectionCopyProblem[] problems) => new(false, problems, []);

    private sealed record Outcome(
        bool Succeeded,
        IReadOnlyList<ProjectionCopyProblem> Problems,
        IReadOnlyList<ProjectionCopyProblem> Notices);

    private sealed record Target(string Name, uint Version, ProjectionDefinition? Definition)
    {
        public IReadOnlyList<ProjectionCopyMember> Members { get; } =
            Definition?.Members.Select(x => new ProjectionCopyMember(x.Name, x.Version)).ToArray() ?? [];

        public IReadOnlyList<ProjectionCopyProblem> Notices
            => Definition == null
                ? []
                : Definition.Members.Prepend(Definition)
                    .Where(x => x.Code != ProjectionCodeVisibility.Visible)
                    .Select(x => new ProjectionCopyProblem(ProjectionCopyCodes.DefinitionNotVisible,
                        $"Not all of the code of '{x.Name}' can be compared between nodes, so make sure yourself that every node runs the same. {x.CodeNotes.Join("; ")}")
                    {
                        Member = ReferenceEquals(x, Definition) ? null : x.Name
                    })
                    .ToArray();
    }
}
