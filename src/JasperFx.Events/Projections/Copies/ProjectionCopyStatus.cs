using JasperFx.Events.Daemon;

namespace JasperFx.Events.Projections.Copies;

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
}

/// <summary>
///     The copy of one projection version in one database (jasperfx#1572), read from the database, so any process gets
///     the same answer.
/// </summary>
public sealed record ProjectionCopyStatus
{
    public required string ProjectionName { get; init; }
    public required uint Version { get; init; }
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
    public ProjectionSwitchAttempt? LastAttempt { get; init; }
    public IReadOnlyList<ProjectionCopyShardStatus> Shards { get; init; } = [];
}

/// <summary>
///     What one call of <see cref="ProjectionCopies" /> did in one database.
/// </summary>
public sealed record ProjectionCopyResult
{
    public required string Database { get; init; }
    public required string ProjectionName { get; init; }

    /// <summary>Did it do what was asked?</summary>
    public required bool Succeeded { get; init; }

    /// <summary>Why it didn't.</summary>
    public IReadOnlyList<ProjectionCopyProblem> Problems { get; init; } = [];

    public IReadOnlyList<ProjectionCopyProblem> Notices { get; init; } = [];

    /// <summary>The state afterwards, or null when there is no copy any more.</summary>
    public ProjectionCopyState? State { get; init; }
}

/// <summary>
///     Is a copy ready for the switch? The daemons and <see cref="ProjectionCopies" /> ask the same question here.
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

            statuses.Add(new ProjectionCopyShardStatus
            {
                Shard = identity,
                Tenant = name?.TenantId,
                LivePosition = positions.GetValueOrDefault(identity)?.Sequence ?? 0,
                CopyPosition = copies.GetValueOrDefault(identity),
                Stage = isReported ? report!.Stage : null,
                Node = report?.Node,
                ReportedAt = report?.ReportedAt,
                ParkedCount = report?.ParkedCount ?? 0,
                Problem = report?.Problem,
                NextTry = report?.NextTry,
                LiveProblem = report?.LiveProblem
            });
        }

        return statuses;
    }

    /// <summary>The parked identities and skipped events of each shard, as the database has them now.</summary>
    public static async Task<IReadOnlyList<ProjectionCopyShardStatus>> WithCountsAsync(IEventDatabase database,
        ProjectionCopyRecord record, IReadOnlyList<ProjectionCopyShardStatus> shards, CancellationToken token)
    {
        var parked = await ParkedCountsAsync(database, record, token).ConfigureAwait(false);
        var skipped = await database.FetchDeadLetterCountsAsync(token).ConfigureAwait(false);

        return shards.Select(status =>
        {
            if (!ShardName.TryParse(status.Shard, out var live)) return status;

            return status with
            {
                ParkedCount = ParkedOf(parked, live!),
                SkippedByLive = skippedOf(skipped, live!),
                SkippedByCopy = skippedOf(skipped, live!.ForCopy())
            };
        }).ToArray();
    }

    public static async Task<IReadOnlyList<ParkedShardCount>> ParkedCountsAsync(IEventDatabase database,
        ProjectionCopyRecord record, CancellationToken token)
        => (await database.FetchParkedCountsAsync(null, token).ConfigureAwait(false))
            .Where(x => x.ProjectionName == record.ProjectionName && x.ProjectionVersion == record.Version).ToArray();

    // A shard without a tenant slot has the parked identities of every tenant
    public static int ParkedOf(IReadOnlyList<ParkedShardCount> counts, ShardName live)
        => (int)counts.Where(x => x.ShardKey == live.ShardKey && (live.TenantId == null || x.TenantId == live.TenantId))
            .Sum(x => (long)x.Count);

    private static long skippedOf(IReadOnlyList<DeadLetterShardCount> counts, ShardName shard)
        => counts.Where(x => x.ProjectionName == shard.Name && x.ShardKey == shard.ShardKey &&
                             (shard.TenantId == null || x.TenantId == shard.TenantId))
            .Sum(x => x.Count);

    /// <summary>The live rows that have to be switched: those with progress, without the fence of a split projection.</summary>
    public static IEnumerable<ProjectionPosition> LivePositions(ProjectionCopyRecord record,
        IEnumerable<ProjectionPosition> positions)
        => positions.Where(x => x.Sequence > 0 && !ShardLayout.IsFence(x.Sequence) && x.Name.Version == record.Version &&
                                x.Name.Name == record.ProjectionName);

    public static IReadOnlyList<ProjectionCopyProblem> NotReady(ProjectionCopyRecord record,
        IReadOnlyList<ProjectionCopyShardStatus> shards)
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
            else if (shard.Stage != ProjectionCopyStage.Following)
            {
                add(ProjectionCopyCodes.CopyNotRunning, "The copy's agent for this shard is not running yet.");
            }

            if (shard.Gap > record.MaxGap)
            {
                add(ProjectionCopyCodes.Behind,
                    $"The copy is {shard.Gap} events behind, and {record.MaxGap} is the most for a switch.", shard.Gap);
            }

            if (shard.ParkedCount > 0)
            {
                add(ProjectionCopyCodes.ParkedIdentities,
                    $"{shard.ParkedCount} identities of this shard are parked. Replay or discard them first.",
                    shard.ParkedCount);
            }
        }

        return problems;
    }
}
