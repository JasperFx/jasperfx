namespace JasperFx.Events.Projections.Switchovers;

/// <summary>
///     Every record and report of one database, and the time by that database's clock.
/// </summary>
public sealed record ProjectionCopySnapshot(
    DateTimeOffset Now,
    IReadOnlyList<ProjectionCopyRecord> Records,
    IReadOnlyList<ProjectionCopyShard> Shards)
{
    /// <summary>
    ///     Does this database refuse the writes of a node that doesn't know of switchovers, to a projection that was
    ///     switched? False before the first switch, and after <see cref="IProjectionCopyStorage.RemoveProtectionAsync" />
    ///     until the next one. Null when the store has no such protection.
    /// </summary>
    public bool? IsProtected { get; init; }

    /// <summary>The record of a projection version. Versions 0, which a composite has by default, and 1 are the same.</summary>
    public ProjectionCopyRecord? Find(string projectionName, uint version)
        => Records.FirstOrDefault(x => x.ProjectionName == projectionName &&
                                       ProjectionCopyRecord.IsSameVersion(x.Version, version));
}

/// <summary>
///     What a store found when it looked at whether a projection can have a copy, or can be switched.
/// </summary>
/// <param name="Problems">Each one is a reason not to go on.</param>
/// <param name="Notices">Things a person should know, that don't stop anything.</param>
public sealed record ProjectionCopyCheck(
    IReadOnlyList<ProjectionCopyProblem> Problems,
    IReadOnlyList<ProjectionCopyProblem> Notices)
{
    public static ProjectionCopyCheck Clean { get; } = new([], []);

    public bool Ok => Problems.Count == 0;
}

/// <summary>
///     What a store needs to switch.
/// </summary>
/// <param name="Record">The record as it was read, in state <see cref="ProjectionCopyState.Switching" />.</param>
/// <param name="Completed">What to store in its place when the switch commits.</param>
/// <param name="Expected">
///     The name and position of every live shard and tenant that has progress. Live and copy have to be exactly there.
/// </param>
/// <param name="TimeLimit">For the whole call, with everything it waits for.</param>
public sealed record ProjectionSwitchRequest(
    ProjectionCopyRecord Record,
    ProjectionCopyRecord Completed,
    IReadOnlyList<ProjectionPosition> Expected,
    TimeSpan TimeLimit)
{
    /// <summary>
    ///     <see cref="Completed" /> with what the store found out before the commit and a person should know. Written in
    ///     the switch's transaction, it is there for whoever waits for the switch. What a store finds out after the commit
    ///     it only returns in <see cref="ProjectionSwitchResult.Notices" />, and the daemon adds it to the record.
    /// </summary>
    public ProjectionCopyRecord CompletedWith(IReadOnlyList<ProjectionCopyProblem> notices)
        => notices.Count == 0 || Completed.LastAttempt is not { } attempt
            ? Completed
            : Completed with { LastAttempt = attempt with { Notices = [..attempt.Notices, ..notices] } };
}

public enum ProjectionSwitchOutcome
{
    /// <summary>The switch committed.</summary>
    Switched,

    /// <summary>Nothing changed. The problems say why.</summary>
    Refused,

    /// <summary>Another node is switching right now. Nothing changed here.</summary>
    Busy,

    /// <summary>The record is not the one the request was made from. Nothing changed.</summary>
    NotSwitching
}

public sealed record ProjectionSwitchResult(
    ProjectionSwitchOutcome Outcome,
    IReadOnlyList<ProjectionCopyProblem> Problems,
    IReadOnlyList<ProjectionCopyProblem> Notices)
{
    public static ProjectionSwitchResult Refused(params ProjectionCopyProblem[] problems)
        => new(ProjectionSwitchOutcome.Refused, problems, []);
}

/// <summary>
///     One database's part of building a projection's tables a second time and switching to them (jasperfx#1572). A
///     store implements it. JasperFx decides when each of these is called; the store owns the tables, and makes the
///     switch one transaction.
/// </summary>
public interface IProjectionCopyStorage
{
    /// <summary>
    ///     Every record and report. Every node calls this on a timer, so it should be one cheap query.
    /// </summary>
    Task<ProjectionCopySnapshot> FetchAsync(CancellationToken token);

    /// <summary>
    ///     Can this projection have a copy, and could it be switched now? Changes nothing and doesn't wait, not for a
    ///     session with an older snapshot either: that is a problem to report.
    /// </summary>
    Task<ProjectionCopyCheck> CheckAsync(string projectionName, uint version, CancellationToken token);

    /// <summary>
    ///     Compare the ids of the documents in the copy with the live ones. Documents that application code deleted are
    ///     still in the copy, and come back with a switch: <see cref="ProjectionCopyCodes.DocumentsOnlyInCopy" />, with
    ///     <see cref="ProjectionCopyProblem.NeedsPerson" />. Returns notices only. It can take minutes, so it is never
    ///     called while live shards are held, and it is cancelled after
    ///     <see cref="SwitchoverOptions.CompareDocumentsTimeout" />.
    /// </summary>
    Task<ProjectionCopyCheck> CompareDocumentsAsync(ProjectionCopyRecord record, CancellationToken token)
        => Task.FromResult(ProjectionCopyCheck.Clean);

    /// <summary>
    ///     The same checks, and then the copy's empty tables and the record, all or nothing. Deletes progression rows a
    ///     former copy left behind. With problems in the result nothing was created. A record that is there already is
    ///     <see cref="ProjectionCopyCodes.CopyExists" />.
    /// </summary>
    Task<ProjectionCopyCheck> CreateAsync(ProjectionCopyRecord record, CancellationToken token);

    /// <summary>
    ///     Store the record with the next revision, if the stored one still has the revision of
    ///     <paramref name="record" />. False when it doesn't, when there is none, and when a running switch has the
    ///     record locked.
    /// </summary>
    Task<bool> TryUpdateAsync(ProjectionCopyRecord record, CancellationToken token);

    /// <summary>
    ///     Insert or overwrite the report of one shard, with the time of the database's clock. Nothing happens when
    ///     there is no record for it any more.
    /// </summary>
    Task ReportShardAsync(ProjectionCopyShard shard, CancellationToken token);

    /// <summary>
    ///     The storage generation of a live shard's progression row, 0 without one. A switch raises it. See
    ///     <see cref="EventRange.StorageGeneration" />.
    /// </summary>
    Task<long> ReadGenerationAsync(ShardName shard, CancellationToken token);

    /// <summary>
    ///     Switch, in one transaction: check that every live shard and tenant and its copy are exactly at the expected
    ///     position, exchange the tables, raise the generation of every live row, and store
    ///     <see cref="ProjectionSwitchRequest.Completed" />. Any other result than
    ///     <see cref="ProjectionSwitchOutcome.Switched" />, and any exception, means that nothing changed, except for a
    ///     connection that broke during the commit.
    /// </summary>
    /// <remarks>
    ///     A composite's members have rows of their own, and the store compares them with the position of the composite.
    ///     Those of the copy have to be exactly there, and a live one may not be ahead. A live one that is missing or
    ///     behind stayed there when only the composite's row was moved once. The switch sets it to the position of the
    ///     composite, with a <see cref="ProjectionCopyCodes.MemberPositionsSet" /> notice.
    /// </remarks>
    Task<ProjectionSwitchResult> SwitchAsync(ProjectionSwitchRequest request, CancellationToken token);

    /// <summary>
    ///     Drop the tables that are not live, with their progression rows, dead letters, reports and at last the
    ///     record, which is in state <see cref="ProjectionCopyState.Removing" />. Called again after a crash, so every
    ///     step has to be repeatable.
    /// </summary>
    Task RemoveAsync(ProjectionCopyRecord record, CancellationToken token);

    /// <summary>
    ///     Let nodes that don't know of switchovers write to every projection of this database again, before somebody
    ///     goes back to an older version or turns the feature off. While any projection has a record it is refused, with a
    ///     <see cref="ProjectionCopyCodes.CopyExists" /> for each that names it in
    ///     <see cref="ProjectionCopyProblem.Projection" />. The check and the change are one transaction, which
    ///     <see cref="CreateAsync" /> can't get in between. The generations stay, and the next switch turns the protection
    ///     on again. Not called when <see cref="ProjectionCopySnapshot.IsProtected" /> is null.
    /// </summary>
    Task<ProjectionCopyCheck> RemoveProtectionAsync(CancellationToken token) => Task.FromResult(ProjectionCopyCheck.Clean);
}
