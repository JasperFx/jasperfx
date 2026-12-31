using JasperFx.Core;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections.Definitions;

namespace JasperFx.Events.Projections.Switchovers;

public static class ProjectionSwitchoversExtensions
{
    /// <summary>
    ///     jasperfx#1572: build a second set of a projection's tables beside the live ones, and switch to it.
    /// </summary>
    /// <exception cref="NotSupportedException">The store can't, or it is not turned on.</exception>
    public static ProjectionSwitchovers ProjectionSwitchovers(this IEventStore store) => new(store);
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
public sealed class ProjectionSwitchovers
{
    private static readonly TimeSpan PollingInterval = TimeSpan.FromMilliseconds(250);

    // For the clock of a node that is behind the database's, and a store that is inside its commit
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(10);

    private readonly IEventStore _store;

    internal ProjectionSwitchovers(IEventStore store)
    {
        if (!store.SupportsProjectionSwitchovers)
        {
            throw new NotSupportedException(
                $"The event store {store.Subject} has no projection switchovers, or they are not turned on (jasperfx#1572).");
        }

        _store = store;
    }

    /// <summary>
    ///     Start building a copy. The nodes that run the projection fill it from the first event, without side effects,
    ///     and it follows the live tables until the switch. Deploy the projection's new code to every node first.
    /// </summary>
    public Task<IReadOnlyList<ProjectionSwitchoverResult>> StartAsync(string projectionName,
        SwitchoverOptions? options = null, uint? version = null, string? databaseIdentifier = null,
        CancellationToken token = default)
    {
        options ??= _store.DefaultSwitchoverOptions;
        options.AssertValid();
        var target = findProjection(projectionName, version);

        return forEachDatabaseAsync(target, databaseIdentifier, async (_, storage) =>
        {
            if (unsupportedReason(target) is { } unsupported) return failed(unsupported);

            var snapshot = await storage.FetchAsync(token).ConfigureAwait(false);
            if (options.WhenReadyUntil <= snapshot.Now) return failed(deadlinePassed(options.WhenReadyUntil.Value, snapshot.Now));

            var record = new ProjectionCopyRecord
            {
                ProjectionName = target.Name,
                Version = target.Version,
                CopyId = Guid.NewGuid(),
                State = ProjectionCopyState.Building,
                Direction = ProjectionCopyDirection.Forward,
                SwitchMode = options.SwitchMode,
                WhenReadyUntil = options.WhenReadyUntil,
                MaxGap = options.MaxGap,
                CatchUpTimeout = options.CatchUpTimeout,
                SwitchTimeout = options.SwitchTimeout,
                CompareDocumentsAge = options.CompareDocumentsAge,
                CompareDocumentsTimeout = options.CompareDocumentsTimeout,
                StartedAt = snapshot.Now,
                StartedBy = by(options.Caller),
                SwitchModeSetBy = by(options.Caller),
                SwitchModeSetAt = snapshot.Now,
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
    public async Task<IReadOnlyList<ProjectionSwitchoverStatus>> ReadStatusAsync(string? projectionName = null,
        string? databaseIdentifier = null, CancellationToken token = default)
    {
        var statuses = new List<ProjectionSwitchoverStatus>();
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
    ///     Whether each database refuses the writes of nodes that don't know of switchovers.
    /// </summary>
    public async Task<IReadOnlyList<ProjectionSwitchoverProtection>> ReadProtectionAsync(string? databaseIdentifier = null,
        CancellationToken token = default)
    {
        var answers = new List<ProjectionSwitchoverProtection>();
        foreach (var database in await databasesAsync(databaseIdentifier).ConfigureAwait(false))
        {
            var snapshot = await _store.ProjectionCopyStorageFor(database).FetchAsync(token).ConfigureAwait(false);
            answers.Add(protectionOf(database, snapshot, []));
        }

        return answers;
    }

    /// <summary>
    ///     Let nodes that don't know of switchovers write to every projection again. Call it before you go back to an older
    ///     version of the event store or turn the feature off, from a process that still has it on. Refused for a database
    ///     in which any projection has a switchover or keeps its old tables. The next switch turns the protection on again.
    /// </summary>
    public async Task<IReadOnlyList<ProjectionSwitchoverProtection>> RemoveProtectionAsync(
        string? databaseIdentifier = null, CancellationToken token = default)
    {
        var answers = new List<ProjectionSwitchoverProtection>();
        foreach (var database in await databasesAsync(databaseIdentifier).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();

            var storage = _store.ProjectionCopyStorageFor(database);
            var snapshot = await storage.FetchAsync(token).ConfigureAwait(false);
            IReadOnlyList<ProjectionCopyProblem> problems = [];
            if (snapshot.IsProtected != null)
            {
                problems = (await storage.RemoveProtectionAsync(token).ConfigureAwait(false)).Problems;
                snapshot = await storage.FetchAsync(token).ConfigureAwait(false);
            }

            answers.Add(protectionOf(database, snapshot, problems));
        }

        return answers;
    }

    private ProjectionSwitchoverProtection protectionOf(IEventDatabase database, ProjectionCopySnapshot snapshot,
        IReadOnlyList<ProjectionCopyProblem> problems)
        => new()
        {
            Store = _store.Subject,
            Database = database.Identifier,
            IsProtected = snapshot.IsProtected,
            Problems = problems
        };

    /// <summary>
    ///     Switch to the copy, and wait for the outcome. The nodes hold the projection's live shards for the time it
    ///     takes, let the copy catch up to exactly where they stopped, and exchange the tables. When anything is not
    ///     right the live shards go on as if nothing had happened, and the result has every reason.
    /// </summary>
    /// <param name="caller">Who asks, for the status. The machine and process when null.</param>
    public Task<IReadOnlyList<ProjectionSwitchoverResult>> SwitchAsync(string projectionName, uint? version = null,
        string? databaseIdentifier = null, string? caller = null, CancellationToken token = default)
    {
        var target = findProjection(projectionName, version);
        return forEachDatabaseAsync(target, databaseIdentifier,
            (database, storage) => switchAsync(target, database, storage, by(caller), token), token);
    }

    /// <summary>
    ///     Who starts the switch from now on. A switch that is under way goes on either way.
    /// </summary>
    /// <param name="until">
    ///     Only with <see cref="ProjectionSwitchMode.WhenReady" />: the nodes begin a switch by themselves only before this
    ///     time, by the database's clock, and after it the mode is <see cref="ProjectionSwitchMode.Held" /> again. Null
    ///     for no limit.
    /// </param>
    /// <param name="caller">Who asks, for the status. The machine and process when null.</param>
    public Task<IReadOnlyList<ProjectionSwitchoverResult>> SetSwitchModeAsync(string projectionName,
        ProjectionSwitchMode mode, uint? version = null, string? databaseIdentifier = null,
        DateTimeOffset? until = null, string? caller = null, CancellationToken token = default)
    {
        if (until != null && mode != ProjectionSwitchMode.WhenReady)
        {
            throw new ArgumentException($"Only {nameof(ProjectionSwitchMode.WhenReady)} can have a time limit.",
                nameof(until));
        }

        var target = findProjection(projectionName, version);
        return forEachDatabaseAsync(target, databaseIdentifier, async (_, storage) =>
        {
            DateTimeOffset? passedAt = null;
            var changed = await updateAsync(target, storage, (record, snapshot, _) =>
            {
                if (record.State is not (ProjectionCopyState.Building or ProjectionCopyState.Switching)) return null;
                if (until <= snapshot.Now)
                {
                    passedAt = snapshot.Now;
                    return record;
                }

                passedAt = null;
                return record with
                {
                    SwitchMode = mode,
                    WhenReadyUntil = until,
                    SwitchModeSetBy = by(caller),
                    SwitchModeSetAt = snapshot.Now
                };
            }, token).ConfigureAwait(false);

            return passedAt is { } now ? failed(deadlinePassed(until!.Value, now)) : changed;
        }, token);
    }

    /// <summary>
    ///     Go back to the tables that a switch retired. They catch up first, with the code that is deployed now and
    ///     without side effects, and then the nodes switch by themselves. Waits for that, which can take long when the
    ///     switch was long ago. The nodes go on when the wait is cancelled.
    /// </summary>
    /// <param name="caller">Who asks, for the status. The machine and process when null.</param>
    public Task<IReadOnlyList<ProjectionSwitchoverResult>> SwitchBackAsync(string projectionName, uint? version = null,
        string? databaseIdentifier = null, string? caller = null, CancellationToken token = default)
    {
        var target = findProjection(projectionName, version);
        return forEachDatabaseAsync(target, databaseIdentifier, async (database, storage) =>
        {
            var notices = new List<ProjectionCopyProblem>(target.Notices);
            var skippedBefore = await ProjectionCopyReadiness.CountSkippedByCopyAsync(database,
                target.WithMembers().Select(x => x.Name), token).ConfigureAwait(false);
            var begun = await updateAsync(target, storage, (record, snapshot, _) =>
            {
                if (isGoingBack(record))
                {
                    return record with
                    {
                        SwitchMode = ProjectionSwitchMode.WhenReady,
                        WhenReadyUntil = null,
                        SwitchModeSetBy = by(caller),
                        SwitchModeSetAt = snapshot.Now
                    };
                }

                if (record is not { State: ProjectionCopyState.Switched, Direction: ProjectionCopyDirection.Forward })
                {
                    return null;
                }

                if (DescribeDifference(record.RetiredDefinition, target.Definition) is { } difference)
                {
                    notices.Add(new ProjectionCopyProblem(ProjectionCopyCodes.DefinitionDiffers,
                        $"The code that runs now is not the code that wrote the retired tables last. {difference}"));
                }

                return record with
                {
                    State = ProjectionCopyState.Building,
                    Direction = ProjectionCopyDirection.Back,
                    SwitchMode = ProjectionSwitchMode.WhenReady,
                    WhenReadyUntil = null,
                    SwitchModeSetBy = by(caller),
                    SwitchModeSetAt = snapshot.Now,
                    StartedAt = snapshot.Now,
                    StartedBy = by(caller),
                    ReadySince = null,
                    LastAttempt = null,
                    LastComparison = null,
                    SkippedBefore = skippedBefore,
                    Definition = target.Definition?.ToJson()
                };
            }, token).ConfigureAwait(false);

            if (!begun.Succeeded) return begun;
            database.Tracker.MarkCopiesChanged();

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

                if (record is { State: ProjectionCopyState.Building, ReadySince: not null, LastComparison: not null } &&
                    await ProjectionCopyReadiness.FindForPersonAsync(database, record, token).ConfigureAwait(false) is
                        { Count: > 0 } forPerson)
                {
                    return new Outcome(false, forPerson,
                    [
                        ..notices,
                        new ProjectionCopyProblem(ProjectionCopyCodes.NeedsPerson,
                            $"The old tables of '{target.Name}' have caught up. Look at the reasons, and then either switch with {nameof(SwitchAsync)}() or `projections switchover {target.Name} --switch`, or give up going back with {nameof(AbandonAsync)}() or `projections switchover {target.Name} --abandon`.")
                    ]);
                }

                await Task.Delay(PollingInterval, token).ConfigureAwait(false);
            }
        }, token);
    }

    /// <summary>
    ///     Give up a copy and drop its tables. The live tables and shards are not touched. While the retired tables catch
    ///     up to go back, this stops that instead and keeps them.
    /// </summary>
    public Task<IReadOnlyList<ProjectionSwitchoverResult>> AbandonAsync(string projectionName, uint? version = null,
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
    public Task<IReadOnlyList<ProjectionSwitchoverResult>> DropRetiredAsync(string projectionName, uint? version = null,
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
    public Task<IReadOnlyList<ProjectionSwitchoverResult>> AcceptDefinitionAsync(string projectionName, uint? version = null,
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
                    $"The members of '{target.Name}' or their versions are not those the copy was started with, so its copy doesn't have their tables. Abandon the switchover and start a new one."))
                : outcome;
        }, token);
    }

    /// <summary>
    ///     Compare the ids of the copy's documents with the live ones now, and keep the result with the copy. A node does
    ///     this by itself once, when the copy becomes ready. It reads the whole tables.
    /// </summary>
    public Task<IReadOnlyList<ProjectionSwitchoverResult>> CompareDocumentsAsync(string projectionName, uint? version = null,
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

    private static ProjectionCopyProblem deadlinePassed(DateTimeOffset until, DateTimeOffset now)
        => new(ProjectionCopyCodes.DeadlinePassed,
            $"{until:u} has passed already: it is {now:u} by the database's clock. Nothing was changed.");

    private static string by(string? caller) => string.IsNullOrWhiteSpace(caller) ? Caller : caller.Trim();

    private async Task<Outcome> switchAsync(Target target, IEventDatabase database, IProjectionCopyStorage storage,
        string caller, CancellationToken token)
    {
        // Everything that can be known before the live shards are held
        var snapshot = await storage.FetchAsync(token).ConfigureAwait(false);
        var record = snapshot.Find(target.Name, target.Version);
        if (record == null) return failed(noCopy(target));

        var status = await readStatusAsync(database, snapshot, record, token).ConfigureAwait(false);
        if (!status.Ready) return new Outcome(false, status.NotReady, status.Notices);

        var check = await storage.CheckAsync(target.Name, target.Version, token).ConfigureAwait(false);
        ProjectionCopyProblem[] notices = [..target.Notices, ..status.Notices, ..check.Notices];
        if (!check.Ok) return new Outcome(false, check.Problems, notices);

        if (record.NeedsComparison(snapshot.Now))
        {
            // It can take minutes, so everything above is looked at again after it
            await CompareAsync(storage, record, token).ConfigureAwait(false);
            snapshot = await storage.FetchAsync(token).ConfigureAwait(false);
            if (snapshot.Find(target.Name, target.Version) is not { LastComparison: { } } compared ||
                compared.NeedsComparison(snapshot.Now))
            {
                return failed(wrongState(snapshot.Find(target.Name, target.Version) ?? record));
            }

            return await switchAsync(target, database, storage, caller, token).ConfigureAwait(false);
        }

        var switching = record.Begin(snapshot.Now, caller);
        if (!await storage.TryUpdateAsync(switching, token).ConfigureAwait(false))
        {
            // Often only ReadySince. Whoever changed it, the next look is a fresh one.
            var now = (await storage.FetchAsync(token).ConfigureAwait(false)).Find(target.Name, target.Version);
            if (now is not { State: ProjectionCopyState.Building } || now.CopyId != record.CopyId)
            {
                return failed(now == null ? noCopy(target) : wrongState(now));
            }

            return await switchAsync(target, database, storage, caller, token).ConfigureAwait(false);
        }

        database.Tracker.MarkCopiesChanged();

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

    private Task<IReadOnlyList<ProjectionSwitchoverResult>> removeAsync(string projectionName, uint? version,
        string? databaseIdentifier, Func<ProjectionCopyRecord, ProjectionCopyRecord?> change, CancellationToken token)
    {
        var target = findProjection(projectionName, version, mayBeUnregistered: true);
        return forEachDatabaseAsync(target, databaseIdentifier, async (database, storage) =>
        {
            // Removing already: a former call was interrupted, and this one finishes it
            var changed = await updateAsync(target, storage,
                    (record, _, _) => record.State == ProjectionCopyState.Removing ? record : change(record), token)
                .ConfigureAwait(false);
            if (!changed.Succeeded) return changed;
            database.Tracker.MarkCopiesChanged();

            while (true)
            {
                var snapshot = await storage.FetchAsync(token).ConfigureAwait(false);
                var record = snapshot.Find(target.Name, target.Version);
                if (record is not { State: ProjectionCopyState.Removing }) return new Outcome(true, [], []);

                // The nodes do it once they have stopped their agents. This is for when no node is there.
                if (!snapshot.Shards.Any(x => x.IsFor(record) && x.IsValidAt(snapshot.Now)))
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

    private async Task<ProjectionSwitchoverStatus> readStatusAsync(IEventDatabase database, ProjectionCopySnapshot snapshot,
        ProjectionCopyRecord record, CancellationToken token)
    {
        var shards = await ProjectionCopyReadiness.ReadShardsAsync(database, record, snapshot, token)
            .ConfigureAwait(false);
        var notReady = ProjectionCopyReadiness.NotReady(record, shards, snapshot.Now);
        var notices = await ProjectionCopyReadiness.FindNoticesAsync(database, record, token).ConfigureAwait(false);

        return new ProjectionSwitchoverStatus
        {
            ProjectionName = record.ProjectionName,
            Version = record.Version,
            Store = _store.Subject,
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
            SwitchedBy = record.SwitchedBy,
            SwitchModeSetBy = record.SwitchModeSetBy,
            SwitchModeSetAt = record.SwitchModeSetAt,
            WhenReadyUntil = record.WhenReadyUntil,
            LastAttempt = record.LastAttempt,
            LastComparison = record.LastComparison,
            Shards = shards,
            IsProtected = snapshot.IsProtected
        };
    }

    private async Task<IReadOnlyList<ProjectionSwitchoverResult>> forEachDatabaseAsync(Target target,
        string? databaseIdentifier, Func<IEventDatabase, IProjectionCopyStorage, Task<Outcome>> action,
        CancellationToken token)
    {
        var results = new List<ProjectionSwitchoverResult>();
        foreach (var database in await databasesAsync(databaseIdentifier).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();

            var storage = _store.ProjectionCopyStorageFor(database);
            var outcome = await action(database, storage).ConfigureAwait(false);
            database.Tracker.MarkCopiesChanged();
            var after = (await storage.FetchAsync(token).ConfigureAwait(false)).Find(target.Name, target.Version);
            results.Add(new ProjectionSwitchoverResult
            {
                Store = _store.Subject,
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
            .Where(x => x.Name.EqualsIgnoreCase(projectionName) && (version == null || ProjectionCopyRecord.IsSameVersion(x.Version, version.Value)))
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
        return new Target(name, only, DefinitionOf(_store, name, only));
    }

    internal static ProjectionDefinition? DefinitionOf(IEventStore store, string name, uint version)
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
    internal static string? DescribeDifference(string? recorded, ProjectionDefinition? running)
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
                    $"'{nested.Name}' is a composite projection inside the composite '{target.Name}', which a switchover doesn't support. Rebuild '{target.Name}' the normal way, or add the projections of '{nested.Name}' directly to '{target.Name}', which takes one normal rebuild.")
                {
                    Member = nested.Name
                },
            _ => null
        };

    private static bool isGoingBack(ProjectionCopyRecord record)
        => record is { State: ProjectionCopyState.Building, Direction: ProjectionCopyDirection.Back };

    private static ProjectionCopyProblem noCopy(Target target)
        => new(ProjectionCopyCodes.NoCopy, $"There is no switchover of '{target.Name}'.");

    private static ProjectionCopyProblem wrongState(ProjectionCopyRecord record)
        => new(ProjectionCopyCodes.WrongState,
            $"That is not possible while the switchover of '{record.ProjectionName}' is {record.State}, {record.Direction}.");

    private static Outcome failed(params ProjectionCopyProblem[] problems) => new(false, problems, []);

    private sealed record Outcome(
        bool Succeeded,
        IReadOnlyList<ProjectionCopyProblem> Problems,
        IReadOnlyList<ProjectionCopyProblem> Notices);

    private sealed record Target(string Name, uint Version, ProjectionDefinition? Definition)
    {
        public IReadOnlyList<ProjectionCopyMember> Members { get; } =
            Definition?.Members.Select(x => new ProjectionCopyMember(x.Name, x.Version)).ToArray() ?? [];

        public IEnumerable<ProjectionCopyMember> WithMembers()
            => Members.Prepend(new ProjectionCopyMember(Name, Version));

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
