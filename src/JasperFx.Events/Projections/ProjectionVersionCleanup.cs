using System.Buffers;
using System.Text;
using System.Text.Json;
using JasperFx.Core;

namespace JasperFx.Events.Projections;

/// <summary>
///     Removes the tables, progression, dead letters and parked identities of a projection version that is not used any
///     more (marten#6420). Nothing calls this by itself: not a deployment, and not a daemon.
/// </summary>
/// <remarks>
///     <para>
///     Ask for a plan with <see cref="PlanAsync" />, look at it, and give it to <see cref="ExecuteAsync" />. A version
///     that is served, that is being built, or that a running application still has, is refused, and that is checked
///     again right before anything is removed from a database.
///     </para>
///     <para>
///     Databases are done one at a time. A run that stops, or a database that can't be reached, leaves the other
///     databases as they are, and the next run does what is left.
///     </para>
/// </remarks>
public sealed class ProjectionVersionCleanup
{
    private const string ContentsScope = "contents";
    private const string ContentsState = "Recorded";
    private const int MaximumConcurrentLookups = 4;

    private readonly IEventStore _store;
    private readonly IProjectionRolloutStorage _storage;
    private readonly IProjectionVersionCleaner _cleaner;

    private ProjectionVersionCleanup(IEventStore store, IProjectionRolloutStorage storage, IProjectionVersionCleaner cleaner)
    {
        _store = store;
        _storage = storage;
        _cleaner = cleaner;
    }

    /// <summary>
    ///     Null for a store that has no projection versions side by side, or that can't remove one.
    /// </summary>
    public static ProjectionVersionCleanup? For(IEventStore store) => For(store, TimeSpan.FromMinutes(5));

    /// <param name="store"></param>
    /// <param name="quietPeriod">See <see cref="QuietPeriod" />. Five minutes when it is left out.</param>
    public static ProjectionVersionCleanup? For(IEventStore store, TimeSpan quietPeriod)
    {
        ArgumentNullException.ThrowIfNull(store);

        return store is IProjectionVersionCleaner cleaner && store.ProjectionRollouts?.Storage is { } storage
            ? new ProjectionVersionCleanup(store, storage, cleaner) { QuietPeriod = quietPeriod }
            : null;
    }

    /// <summary>
    ///     How long nothing may have happened for a version before it counts as unused: no progress in a database, and
    ///     no sign of life of an application that registers it.
    /// </summary>
    public TimeSpan QuietPeriod { get; private init; }

    /// <summary>
    ///     For the store, when it starts: record what the versions it runs side by side consist of. Writes only what is
    ///     not recorded yet.
    /// </summary>
    public async Task RecordContentsAsync(CancellationToken token = default)
    {
        var described = _cleaner.DescribeKeptVersions();
        if (described.Count == 0) return;

        var stored = await _storage.FetchAsync(token).ConfigureAwait(false);
        var changed = new List<ProjectionRolloutRecord>();
        foreach (var contents in described)
        {
            var before = contentsIn(stored, contents.ProjectionName, contents.Version);
            // An earlier release that ran this version may have known a member that this one left out
            var after = before == null ? contents : before.Including(contents);
            if (before != null && after.MemberNames.Count == before.MemberNames.Count &&
                after.Tables.Count == before.Tables.Count)
            {
                continue;
            }

            changed.Add(new ProjectionRolloutRecord(after.ProjectionName, after.Version, ContentsScope, ContentsState)
            {
                Detail = write(after)
            });
        }

        if (changed.Count > 0) await _storage.WriteAsync(changed, token).ConfigureAwait(false);
    }

    /// <summary>
    ///     Find out what would be removed, and whether that is allowed. Changes nothing.
    /// </summary>
    /// <param name="projectionName">The projection, without its version. For a composite, the name of the composite.</param>
    /// <param name="version">The version to remove. Has to be named, so that it can't be another one by accident.</param>
    /// <param name="databaseIdentifier">Only this database. Every database when it is left out.</param>
    /// <param name="token"></param>
    /// <exception cref="ArgumentException">
    ///     This application does not register an asynchronous projection by that name, or has no such database.
    /// </exception>
    public async Task<ProjectionCleanupPlan> PlanAsync(string projectionName, uint version,
        string? databaseIdentifier = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);

        var stored = await _storage.FetchAsync(token).ConfigureAwait(false);
        var registered = registeredVersions(projectionName, out var name);
        var contents = _cleaner.DescribeVersion(name, version);
        if (contentsIn(stored, name, version) is { } recorded) contents = recorded.Including(contents);

        var objections = findObjections(stored, name, version, registered);
        var databases = await databasesAsync(databaseIdentifier).ConfigureAwait(false);
        var found = new DatabaseCleanupPlan[databases.Count];

        await Parallel.ForEachAsync(Enumerable.Range(0, databases.Count),
            new ParallelOptions { MaxDegreeOfParallelism = MaximumConcurrentLookups, CancellationToken = token },
            async (i, cancellation) => found[i] =
                await planAsync(databases[i], contents, registered, cancellation).ConfigureAwait(false)).ConfigureAwait(false);

        return new ProjectionCleanupPlan(contents, objections, found) { DatabaseIdentifier = databaseIdentifier };
    }

    /// <summary>
    ///     Remove what <see cref="PlanAsync" /> found.
    /// </summary>
    /// <param name="plan"></param>
    /// <param name="progress">Called after each database</param>
    /// <param name="token"></param>
    /// <returns>What happened in each database. A database with a problem was not, or not completely, cleaned.</returns>
    /// <exception cref="InvalidOperationException">The version can't be removed. Nothing was changed.</exception>
    public async Task<IReadOnlyList<DatabaseCleanupPlan>> ExecuteAsync(ProjectionCleanupPlan plan,
        Action<DatabaseCleanupPlan>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var name = plan.Contents.ProjectionName;
        var version = plan.Contents.Version;
        var databases = await databasesAsync(plan.DatabaseIdentifier).ConfigureAwait(false);
        var results = new List<DatabaseCleanupPlan>();

        foreach (var database in databases)
        {
            token.ThrowIfCancellationRequested();

            // An application can have started since the plan was made, or since the database before this one
            var registered = registeredVersions(name, out _);
            var objections = findObjections(await _storage.FetchAsync(token).ConfigureAwait(false), name, version, registered);
            if (objections.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Version {version} of '{name}' can't be removed. {objections.Join(" ")}");
            }

            var result = await planAsync(database, plan.Contents, registered, token).ConfigureAwait(false);
            if (result.Problem == null)
            {
                try
                {
                    await _cleaner.RemoveAsync(database, plan.Contents, token).ConfigureAwait(false);
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    result = result with { Problem = e.Message };
                }
            }

            results.Add(result);
            progress?.Invoke(result);
        }

        // What is recorded about the version is needed for as long as there is a database to do
        if (plan.DatabaseIdentifier == null && results.All(x => x.Problem == null))
        {
            var stored = await _storage.FetchAsync(token).ConfigureAwait(false);
            await _storage.DeleteAsync(stored.Records
                .Where(x => x.Version == version && x.ProjectionName.EqualsIgnoreCase(name)).ToArray(), token)
                .ConfigureAwait(false);
        }

        return results;
    }

    private async Task<DatabaseCleanupPlan> planAsync(IEventDatabase database, ProjectionVersionContents contents,
        RegisteredVersions registered, CancellationToken token)
    {
        try
        {
            var remains = await _cleaner.FindRemainsAsync(database, contents, token).ConfigureAwait(false);
            return new DatabaseCleanupPlan(remains)
            {
                Problem = remains.Items.Count == 0
                    ? null
                    : await findObjectionAsync(database, contents, remains, registered, token).ConfigureAwait(false)
            };
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            return new DatabaseCleanupPlan(new ProjectionVersionRemains(database.Identifier, [])) { Problem = e.Message };
        }
    }

    // What the store knows can be incomplete: a release from before it kept track of anything can still be running
    private async Task<string?> findObjectionAsync(IEventDatabase database, ProjectionVersionContents contents,
        ProjectionVersionRemains remains, RegisteredVersions registered, CancellationToken token)
    {
        if (remains.SilentFor is { } silent && silent < QuietPeriod)
        {
            return $"Version {contents.Version} made progress {(int)silent.TotalSeconds} seconds ago, so something is still running it. Try again {QuietPeriod.TotalMinutes:0.#} minutes after it stopped.";
        }

        // Readers of this release use the prior version it keeps, and that is not this one
        if (registered.Prior.HasValue) return null;

        var positions = await database.FetchProjectionPositionsAsync(contents.ProjectionName, token).ConfigureAwait(false);
        var current = positions.Where(x => x.Name.Version == registered.Current)
            .ToDictionary(x => (x.Name.ShardKey, x.Name.TenantId), x => x.Sequence);

        var behind = remains.Positions
            .Where(x => x.Name.Name.EqualsIgnoreCase(contents.ProjectionName))
            .Where(x => current.GetValueOrDefault((x.Name.ShardKey, x.Name.TenantId)) < x.Sequence)
            // One for the whole store is from before the events were partitioned by tenant
            .Where(x => x.Name.TenantId != null || current.Keys.All(key => key.TenantId == null))
            .ToArray();

        return behind.Length == 0
            ? null
            : $"Version {registered.Current} has not caught up with version {contents.Version} yet, for {behind[0].Name.Identity}{(behind.Length == 1 ? "" : $" and {behind.Length - 1} more")}.";
    }

    private List<string> findObjections(ProjectionRolloutSnapshot stored, string name, uint version,
        RegisteredVersions registered)
    {
        var objections = new List<string>();
        if (version == registered.Prior)
        {
            objections.Add($"Version {version} is the version that is served, because this application keeps it with KeepPriorVersion({version}).");
        }
        else if (version == registered.Current)
        {
            objections.Add($"Version {version} is the current version in this application.");
        }
        else if (version > registered.Current)
        {
            objections.Add($"Version {version} is newer than version {registered.Current} in this application. Remove it with a release that knows a later version.");
        }

        var records = stored.Records.Where(x => x.ProjectionName.EqualsIgnoreCase(name)).ToArray();
        foreach (var successor in records.Where(x => x.IsStore && x.PriorVersion == version))
        {
            var state = ProjectionRollout.ParseState(successor.State);
            if (state != ProjectionRolloutState.Retired)
            {
                objections.Add($"Version {successor.Version} takes over from version {version}, and it is {state}. Version {version} is not needed any more once that is {ProjectionRolloutState.Retired}.");
            }
        }

        // It may be paused: no application runs it, and it goes on with what is there as soon as one does
        var own = records.FirstOrDefault(x => x.IsStore && x.Version == version);
        if (own != null && ProjectionRollout.ParseState(own.State) is ProjectionRolloutState.Building or ProjectionRolloutState.CaughtUp)
        {
            objections.Add($"Version {version} is still being built. Give it up first, with 'projections abandon {name} --version {version}'.");
        }

        var nodes = records.Count(x => x.IsNode && x.Version == version && stored.Now - x.LastUpdated < QuietPeriod);
        if (nodes > 0)
        {
            objections.Add($"{nodes} running application(s) still register version {version}.");
        }

        return objections;
    }

    private readonly record struct RegisteredVersions(uint Current, uint? Prior);

    private RegisteredVersions registeredVersions(string projectionName, out string name)
    {
        // Including a version that is held, and without the members of a composite
        var shards = _store.RegisteredShardNames(includeCompositeMembers: true)
            .Where(x => x.CompositeParentName == null).ToArray();
        var named = shards.Where(x => x.Name.EqualsIgnoreCase(projectionName)).ToArray();
        if (named.Length == 0)
        {
            throw new ArgumentException(
                $"'{projectionName}' is not a registered asynchronous projection. Registered: [{shards.Select(x => x.Name).Distinct().Join(", ")}]",
                nameof(projectionName));
        }

        name = named[0].Name;
        var current = named.Max(x => x.Version);
        return new RegisteredVersions(current,
            named.Where(x => x.Version < current).Select(x => (uint?)x.Version).FirstOrDefault());
    }

    private async Task<IReadOnlyList<IEventDatabase>> databasesAsync(string? identifier)
    {
        var databases = await _store.AllDatabases().ConfigureAwait(false);
        if (identifier.IsEmpty()) return databases.OrderBy(x => x.Identifier, StringComparer.Ordinal).ToArray();

        var selected = databases.Where(x => x.Identifier.EqualsIgnoreCase(identifier)).ToArray();
        return selected.Length > 0
            ? selected
            : throw new ArgumentException($"There is no database '{identifier}'", nameof(identifier));
    }

    private static ProjectionVersionContents? contentsIn(ProjectionRolloutSnapshot stored, string name, uint version)
        => stored.Records
            .Where(x => x.Scope == ContentsScope && x.Version == version && x.ProjectionName.EqualsIgnoreCase(name))
            .Select(x => read(x)).FirstOrDefault();

    private static string write(ProjectionVersionContents contents)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            writeAll("members", contents.MemberNames);
            writeAll("tables", contents.Tables);
            json.WriteEndObject();

            void writeAll(string property, IReadOnlyList<string> values)
            {
                json.WriteStartArray(property);
                foreach (var value in values) json.WriteStringValue(value);
                json.WriteEndArray();
            }
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static ProjectionVersionContents read(ProjectionRolloutRecord record)
    {
        using var json = JsonDocument.Parse(record.Detail ?? "{}");
        return new ProjectionVersionContents(record.ProjectionName, record.Version)
        {
            MemberNames = readAll("members"), Tables = readAll("tables")
        };

        string[] readAll(string property) => json.RootElement.TryGetProperty(property, out var values)
            ? values.EnumerateArray().Select(x => x.GetString()!).ToArray()
            : [];
    }
}

/// <summary>
///     What <see cref="ProjectionVersionCleanup" /> would remove (marten#6420).
/// </summary>
/// <param name="Contents">The version, and what it consists of.</param>
/// <param name="Objections">Why this version can't be removed anywhere. Empty when it can.</param>
/// <param name="Databases">What there is to remove in each database.</param>
public sealed record ProjectionCleanupPlan(
    ProjectionVersionContents Contents,
    IReadOnlyList<string> Objections,
    IReadOnlyList<DatabaseCleanupPlan> Databases)
{
    /// <summary>
    ///     The one database this is about. Null for all of them.
    /// </summary>
    public string? DatabaseIdentifier { get; init; }
}

/// <param name="Remains">What is there to remove, or was there before it was removed.</param>
public sealed record DatabaseCleanupPlan(ProjectionVersionRemains Remains)
{
    /// <summary>
    ///     Why nothing, or not everything, can be removed from this database. Null when there is no reason.
    /// </summary>
    public string? Problem { get; init; }
}
