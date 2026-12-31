using JasperFx.Events.Daemon;

namespace JasperFx.Events.Projections.Switchovers;

/// <summary>
///     One live shard, with its tenant, and the shard of the copy that belongs to it.
/// </summary>
public sealed record ProjectionCopyShardStatus
{
    /// <summary>The identity of the live shard.</summary>
    public required string Shard { get; init; }

    public string? Tenant { get; init; }

    /// <summary>The position in the live shard's progression row.</summary>
    public long LivePosition { get; init; }

    /// <summary>The position in the copy's progression row.</summary>
    public long CopyPosition { get; init; }

    /// <summary>How many events the copy still has to process to be where the live shard is.</summary>
    public long Gap => Math.Max(0, LivePosition - CopyPosition);

    /// <summary>
    ///     How far the live shard itself is behind the last event. While that is much, the copy has no time to catch up.
    ///     Null when it isn't known.
    /// </summary>
    public long? LiveGap { get; init; }

    /// <summary>
    ///     The <see cref="Gap" /> at <see cref="EarlierGapAt" />, some minutes ago. Null until the copy has been too far
    ///     behind for a switch for that long.
    /// </summary>
    public long? EarlierGap { get; init; }

    public DateTimeOffset? EarlierGapAt { get; init; }

    /// <summary>
    ///     Is the copy less far behind than at <see cref="EarlierGapAt" />? Worked out from what the node that runs it
    ///     saw, then and now. Null when there is no <see cref="EarlierGap" />.
    /// </summary>
    public bool? IsCatchingUp { get; init; }

    /// <summary>Null when no node takes part in the copy for this shard, or not any more.</summary>
    public ProjectionCopyStage? Stage { get; init; }

    public string? Node { get; init; }
    public DateTimeOffset? ReportedAt { get; init; }

    /// <summary>Identities of the live shard that are parked. The switch waits for them to be replayed or discarded.</summary>
    public int ParkedCount { get; init; }

    /// <summary>Events of this shard that the live side skipped, as dead letters.</summary>
    public long SkippedByLive { get; init; }

    /// <summary>Events of this shard that the copy skipped, as dead letters.</summary>
    public long SkippedByCopy { get; init; }

    /// <summary>What went wrong with the copy's agent last.</summary>
    public ProjectionCopyProblem? Problem { get; init; }

    public DateTimeOffset? NextTry { get; init; }

    /// <summary>What is wrong with the live shard.</summary>
    public string? LiveProblem { get; init; }

    /// <summary>
    ///     How many identities are done, while the copy is built by identity. <see cref="CopyPosition" /> is 0 until then.
    /// </summary>
    public long? IdentitiesDone { get; init; }

    /// <summary>How many there are to do, while the copy is built by identity.</summary>
    public long? IdentitiesTotal { get; init; }
}

/// <summary>
///     The switchover of one projection version in one database (jasperfx#1572), read from the database, so any process gets
///     the same answer.
/// </summary>
public sealed record ProjectionSwitchoverStatus
{
    public required string ProjectionName { get; init; }
    public required uint Version { get; init; }

    /// <summary>The <see cref="IEventStore.Subject" /> of the event store.</summary>
    public Uri? Store { get; init; }

    public required string Database { get; init; }
    public required ProjectionCopyState State { get; init; }
    public required ProjectionCopyDirection Direction { get; init; }
    public required ProjectionSwitchMode SwitchMode { get; init; }

    /// <summary>Would a switch begin now? <see cref="NotReady" /> says why not.</summary>
    public bool Ready { get; init; }

    /// <summary>Every reason against a switch. Empty when <see cref="Ready" />.</summary>
    public IReadOnlyList<ProjectionCopyProblem> NotReady { get; init; } = [];

    public IReadOnlyList<ProjectionCopyProblem> Notices { get; init; } = [];

    /// <summary>Since when it has been ready. Every event is processed twice until the switch.</summary>
    public DateTimeOffset? ReadySince { get; init; }

    /// <summary>How long that is.</summary>
    public TimeSpan? ReadyFor { get; init; }

    public DateTimeOffset StartedAt { get; init; }
    public string? StartedBy { get; init; }
    public DateTimeOffset? SwitchedAt { get; init; }

    /// <summary>See <see cref="ProjectionCopyRecord.SwitchedBy" />.</summary>
    public string? SwitchedBy { get; init; }

    /// <summary>Who set <see cref="SwitchMode" /> last.</summary>
    public string? SwitchModeSetBy { get; init; }

    public DateTimeOffset? SwitchModeSetAt { get; init; }

    /// <summary>See <see cref="ProjectionCopyRecord.WhenReadyUntil" />.</summary>
    public DateTimeOffset? WhenReadyUntil { get; init; }

    public ProjectionSwitchAttempt? LastAttempt { get; init; }

    /// <summary>How the documents of the copy differed from the live ones, the last time they were compared.</summary>
    public ProjectionCopyComparison? LastComparison { get; init; }

    public IReadOnlyList<ProjectionCopyShardStatus> Shards { get; init; } = [];

    /// <summary>See <see cref="ProjectionSwitchoverProtection.IsProtected" />. It is about the whole database.</summary>
    public bool? IsProtected { get; init; }
}

/// <summary>
///     Whether one database refuses the writes of nodes that don't know of switchovers.
/// </summary>
public sealed record ProjectionSwitchoverProtection
{
    /// <summary>The <see cref="IEventStore.Subject" /> of the event store.</summary>
    public Uri? Store { get; init; }

    public required string Database { get; init; }

    /// <summary>
    ///     True from the first switch on: a node on an older version, or with the feature off, can't write to a projection
    ///     that was switched. Null when the store has no such protection.
    /// </summary>
    public required bool? IsProtected { get; init; }

    /// <summary>
    ///     Why the protection was not removed, with the name of each projection that is in the way. Empty when it was, and
    ///     when it was only read.
    /// </summary>
    public IReadOnlyList<ProjectionCopyProblem> Problems { get; init; } = [];
}

/// <summary>
///     What one call of <see cref="ProjectionSwitchovers" /> did in one database.
/// </summary>
public sealed record ProjectionSwitchoverResult
{
    /// <summary>The <see cref="IEventStore.Subject" /> of the event store.</summary>
    public Uri? Store { get; init; }

    public required string Database { get; init; }
    public required string ProjectionName { get; init; }

    /// <summary>Did it do what was asked?</summary>
    public required bool Succeeded { get; init; }

    /// <summary>Why it didn't.</summary>
    public IReadOnlyList<ProjectionCopyProblem> Problems { get; init; } = [];

    public IReadOnlyList<ProjectionCopyProblem> Notices { get; init; } = [];

    /// <summary>The state afterwards, or null when there is no switchover any more.</summary>
    public ProjectionCopyState? State { get; init; }
}

/// <summary>
///     Is a copy ready for the switch? The daemons and <see cref="ProjectionSwitchovers" /> ask the same question here.
/// </summary>
internal static class ProjectionCopyReadiness
{
    /// <param name="live">Every progression row of the live projection, of any version.</param>
    /// <param name="copy">Every progression row of the copy.</param>
    public static IReadOnlyList<ProjectionCopyShardStatus> Shards(ProjectionCopyRecord record,
        ProjectionCopySnapshot snapshot, IReadOnlyList<ProjectionPosition> live,
        IReadOnlyList<ProjectionPosition> copy)
    {
        var reports = snapshot.Shards.Where(x => x.IsFor(record)).ToDictionary(x => x.ShardIdentity);
        var positions = LivePositions(record, live).ToDictionary(x => x.Name.Identity, x => x);
        var copies = new Dictionary<string, long>();
        foreach (var x in copy) copies[x.Name.ForLive().Identity] = x.Sequence;

        var statuses = new List<ProjectionCopyShardStatus>();
        foreach (var identity in positions.Keys.Union(reports.Keys).OrderBy(x => x, StringComparer.Ordinal))
        {
            var isReported = reports.TryGetValue(identity, out var report) && report!.IsValidAt(snapshot.Now);
            ShardName.TryParse(identity, out var name);
            var livePosition = positions.GetValueOrDefault(identity)?.Sequence ?? 0;
            var copyPosition = copies.GetValueOrDefault(identity);

            // A report from before the copy caught up can still say how far behind it was
            var isBehind = livePosition - copyPosition > record.MaxGap;

            statuses.Add(new ProjectionCopyShardStatus
            {
                Shard = identity,
                Tenant = name?.TenantId,
                LivePosition = livePosition,
                CopyPosition = copyPosition,
                Stage = isReported ? report!.Stage : null,
                Node = report?.Node,
                ReportedAt = report?.ReportedAt,
                ParkedCount = report?.ParkedCount ?? 0,
                Problem = report?.Problem,
                NextTry = report?.NextTry,
                LiveProblem = report?.LiveProblem,
                LiveGap = isReported ? report!.LiveGap : null,
                EarlierGap = isReported && isBehind ? report!.EarlierGap : null,
                EarlierGapAt = isReported && isBehind ? report!.EarlierGapAt : null,
                IsCatchingUp = isReported && isBehind && report!.EarlierGap is { } earlier
                    ? report.LivePosition - report.CopyPosition < earlier
                    : null,
                IdentitiesDone = report?.IdentitiesDone,
                IdentitiesTotal = report?.IdentitiesTotal
            });
        }

        return statuses;
    }

    /// <summary>
    ///     Everything there is to know about the shards of a copy: the live progression rows, those of the copy, the
    ///     reports of the nodes, and what is parked and skipped now.
    /// </summary>
    public static async Task<IReadOnlyList<ProjectionCopyShardStatus>> ReadShardsAsync(IEventDatabase database,
        ProjectionCopyRecord record, ProjectionCopySnapshot snapshot, CancellationToken token)
    {
        // The copy first: the live side only moves on, so it is never behind the copy in what this reads
        var copy = await database.FetchProjectionPositionsAsync(record.ProjectionName + ShardName.CopySuffix, token)
            .ConfigureAwait(false);
        var live = await database.FetchProjectionPositionsAsync(record.ProjectionName, token).ConfigureAwait(false);
        var isRegistered = await registeredTenantsAsync(database, record, token).ConfigureAwait(false);
        var parked = await ParkedCountsAsync(database, record, token).ConfigureAwait(false);
        var skipped = await database.FetchDeadLetterCountsAsync(token).ConfigureAwait(false);
        var names = record.WithMembers().Select(x => x.Name).ToHashSet();
        var copyNames = names.Select(x => x + ShardName.CopySuffix).ToHashSet();

        return Shards(record, snapshot, live, copy).Where(x => isRegistered(x.Tenant)).Select(status =>
            ShardName.TryParse(status.Shard, out var name)
                ? status with
                {
                    ParkedCount = ParkedOf(parked, name!),
                    SkippedByLive = skippedOf(skipped, names, name!),
                    SkippedByCopy = skippedOf(skipped, copyNames, name!)
                }
                : status).ToArray();
    }

    /// <summary>
    ///     What the live side has to be at for the switch, and which tenants count. The rows of a tenant that was removed
    ///     can stay behind, and nobody runs them.
    /// </summary>
    public static async Task<(IReadOnlyList<ProjectionPosition> Positions, Func<string?, bool> IsRegistered)>
        ReadExpectedAsync(IEventDatabase database, ProjectionCopyRecord record, CancellationToken token)
    {
        var isRegistered = await registeredTenantsAsync(database, record, token).ConfigureAwait(false);
        var positions = await database.FetchProjectionPositionsAsync(record.ProjectionName, token).ConfigureAwait(false);
        return (LivePositions(record, positions).Where(x => isRegistered(x.Name.TenantId)).ToArray(), isRegistered);
    }

    private static async Task<Func<string?, bool>> registeredTenantsAsync(IEventDatabase database,
        ProjectionCopyRecord record, CancellationToken token)
    {
        // Only a store that gives each tenant shards of its own puts a tenant into their names
        if (database is not ICrossTenantRebuildSource source) return _ => true;

        var tenants = await source.FindRebuildTenantsAsync(record.ProjectionName, token).ConfigureAwait(false);
        var known = tenants.ToHashSet();
        return tenant => tenant == null || known.Contains(tenant);
    }

    /// <summary>What a person should know before the switch, from the last comparison and the skipped events.</summary>
    public static async Task<IReadOnlyList<ProjectionCopyProblem>> FindNoticesAsync(IEventDatabase database,
        ProjectionCopyRecord record, CancellationToken token)
    {
        var skipped = await database.FetchDeadLetterCountsAsync(token).ConfigureAwait(false);
        var notices = new List<ProjectionCopyProblem>(record.LastComparison?.Notices ?? []);

        // Those from before belong to the tables that are live now
        var isNew = skippedBy(skipped, record.WithMembers().Select(x => x.Name)) > record.SkippedBefore;

        foreach (var member in record.WithMembers())
        {
            foreach (var count in skipped.Where(x =>
                         x.ProjectionName == member.Name + ShardName.CopySuffix && x.Count > 0))
            {
                notices.Add(new ProjectionCopyProblem(ProjectionCopyCodes.SkippedEvents,
                    $"The copy of '{member.Name}' skipped {count.Count} events. They are dead letters under '{count.ProjectionName}'.")
                {
                    Shard = ShardName.Compose(record.ProjectionName, count.ShardKey, count.TenantId, record.Version)
                        .Identity,
                    Tenant = count.TenantId,
                    Member = member.Name == record.ProjectionName ? null : member.Name,
                    Count = count.Count,
                    NeedsPerson = isNew
                });
            }
        }

        return notices;
    }

    public static async Task<IReadOnlyList<ProjectionCopyProblem>> FindForPersonAsync(IEventDatabase database,
        ProjectionCopyRecord record, CancellationToken token)
        => (await FindNoticesAsync(database, record, token).ConfigureAwait(false)).Where(x => x.NeedsPerson).ToArray();

    public static async Task<long> CountSkippedByCopyAsync(IEventDatabase database, IEnumerable<string> names,
        CancellationToken token)
        => skippedBy(await database.FetchDeadLetterCountsAsync(token).ConfigureAwait(false), names);

    private static long skippedBy(IReadOnlyList<DeadLetterShardCount> counts, IEnumerable<string> names)
    {
        var copies = names.Select(x => x + ShardName.CopySuffix).ToHashSet();
        return counts.Where(x => copies.Contains(x.ProjectionName)).Sum(x => x.Count);
    }

    /// <summary>The parked identities of the projection, and of the members of a composite.</summary>
    public static async Task<IReadOnlyList<ParkedShardCount>> ParkedCountsAsync(IEventDatabase database,
        ProjectionCopyRecord record, CancellationToken token)
    {
        var members = record.WithMembers().Select(x => (x.Name, ProjectionCopyRecord.RowVersion(x.Version))).ToHashSet();
        return (await database.FetchParkedCountsAsync(null, token).ConfigureAwait(false))
            .Where(x => members.Contains((x.ProjectionName, ProjectionCopyRecord.RowVersion(x.ProjectionVersion)))).ToArray();
    }

    public static ProjectionCopyProblem Parked(ShardName shard, int count)
        => new ProjectionCopyProblem(ProjectionCopyCodes.ParkedIdentities,
            $"{count} identities of this shard are parked. Replay or discard them first.") { Count = count }.On(shard);

    // A shard without a tenant slot has the parked identities of every tenant
    public static int ParkedOf(IReadOnlyList<ParkedShardCount> counts, ShardName live)
        => (int)counts.Where(x => x.ShardKey == live.ShardKey && (live.TenantId == null || x.TenantId == live.TenantId))
            .Sum(x => (long)x.Count);

    private static long skippedOf(IReadOnlyList<DeadLetterShardCount> counts, HashSet<string> names, ShardName shard)
        => counts.Where(x => names.Contains(x.ProjectionName) && x.ShardKey == shard.ShardKey &&
                             (shard.TenantId == null || x.TenantId == shard.TenantId))
            .Sum(x => x.Count);

    /// <summary>The live rows that have to be switched: those with progress, without the fence of a split projection.</summary>
    public static IEnumerable<ProjectionPosition> LivePositions(ProjectionCopyRecord record,
        IEnumerable<ProjectionPosition> positions)
        => positions.Where(x => x.Sequence > 0 && !ShardLayout.IsFence(x.Sequence) &&
                                ProjectionCopyRecord.IsSameVersion(x.Name.Version, record.Version) &&
                                x.Name.Name == record.ProjectionName);

    // Somebody who reads only how far it is behind would wait, possibly for ever
    private static string describeGap(ProjectionCopyShardStatus shard, long maxGap, DateTimeOffset now)
    {
        var message = $"The copy is {shard.Gap} events behind, and {maxGap} is the most for a switch.";
        var isCatchingUp = true;

        if (shard is { EarlierGap: { } earlier, EarlierGapAt: { } at })
        {
            isCatchingUp = shard.IsCatchingUp ?? shard.Gap < earlier;
            message += $" It was {earlier} events behind {(int)Math.Round((now - at).TotalMinutes)} minutes ago";
            message += isCatchingUp ? "." : ", so it isn't catching up.";
        }

        // One that stands still because of an error doesn't take the copy's time
        if (shard.LiveProblem == null && shard.LiveGap > maxGap)
        {
            message += $" The live shard itself is {shard.LiveGap} events behind the last one";
            message += isCatchingUp
                ? "."
                : ", so there is no time to spare for the copy. It catches up when fewer events are appended.";
        }

        return message;
    }

    public static IReadOnlyList<ProjectionCopyProblem> NotReady(ProjectionCopyRecord record,
        IReadOnlyList<ProjectionCopyShardStatus> shards, DateTimeOffset now)
    {
        var problems = new List<ProjectionCopyProblem>();
        if (record.State != ProjectionCopyState.Building)
        {
            problems.Add(new ProjectionCopyProblem(ProjectionCopyCodes.WrongState,
                record.State == ProjectionCopyState.Switching
                    ? "A switch is under way."
                    : $"The copy is not being built, it is {record.State}."));
            return problems;
        }

        if (shards.Count == 0)
        {
            problems.Add(new ProjectionCopyProblem(ProjectionCopyCodes.NotReported,
                "No node that runs this projection has reported on the copy yet. A node looks for copies every 30 seconds by default, and it has to run the projection's shards."));
        }

        foreach (var shard in shards)
        {
            void add(string code, string message, long? count = null)
                => problems.Add(new ProjectionCopyProblem(code, message)
                    { Shard = shard.Shard, Tenant = shard.Tenant, Count = count });

            if (shard.Stage == null)
            {
                add(ProjectionCopyCodes.NotReported,
                    "No node that takes part in the copy runs this shard. Start the shard, finish the deployment if a node runs an older version, or delete the progression row if the shard or its tenant is gone.");
                continue;
            }

            if (shard.Problem != null)
            {
                problems.Add(shard.Problem with { Shard = shard.Shard, Tenant = shard.Tenant });
            }
            else if (shard.Stage == ProjectionCopyStage.BuildingByIdentity)
            {
                add(ProjectionCopyCodes.Behind, shard.IdentitiesTotal == null
                        ? "The copy is built by identity, and the queue of its identities is being filled."
                        : $"The copy is built by identity, and {shard.IdentitiesDone} of {shard.IdentitiesTotal} are done.",
                    shard.IdentitiesTotal - shard.IdentitiesDone);
                continue;
            }
            else if (shard.Stage != ProjectionCopyStage.Following)
            {
                add(ProjectionCopyCodes.CopyNotRunning, "The copy's agent for this shard is not running yet.");
            }

            if (shard.Gap > record.MaxGap)
            {
                add(ProjectionCopyCodes.Behind, describeGap(shard, record.MaxGap, now), shard.Gap);
            }

            if (shard.ParkedCount > 0)
            {
                add(ProjectionCopyCodes.ParkedIdentities,
                    $"{shard.ParkedCount} identities of this shard are parked. Replay or discard them first.",
                    shard.ParkedCount);
            }

            if (shard.CopyPosition > shard.LivePosition)
            {
                add(ProjectionCopyCodes.NotSamePosition,
                    $"The copy is at {shard.CopyPosition}, ahead of the live shard at {shard.LivePosition}, so the live shard was set back, for example by a rebuild on a node that doesn't know of the switchover. It is ready again when the live shard has caught up.");
            }
        }

        return problems;
    }
}
