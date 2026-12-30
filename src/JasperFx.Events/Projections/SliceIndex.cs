using JasperFx.Events.Daemon;

namespace JasperFx.Events.Projections;

/// <summary>
/// marten#6003: how long a projection's slice index keeps its rows. See <see cref="AsyncOptions.UseSliceIndex()" />.
/// </summary>
public sealed record SliceIndexRetention
{
    private SliceIndexRetention(TimeSpan? window)
    {
        Window = window;
    }

    /// <summary>
    /// The default: keep the rows of the last <c>window</c> of events, plus every row a parked identity still needs.
    /// Enough to replay or discard a parked identity, not enough to rebuild any identity from the start.
    /// </summary>
    public static SliceIndexRetention ForParking(TimeSpan window)
    {
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window), "The retention window has to be positive.");
        }

        return new SliceIndexRetention(window);
    }

    /// <summary>
    /// Keep every row. Needed to rebuild one identity from the start
    /// (<see cref="IProjectionDaemon.RebuildIdentityAsync(string, string?, object, CancellationToken)" />) and to step
    /// through an identity's whole history.
    /// </summary>
    public static SliceIndexRetention Full { get; } = new((TimeSpan?)null);

    /// <summary>The window <see cref="ForParking" /> keeps, or null for <see cref="Full" />.</summary>
    public TimeSpan? Window { get; }

    /// <summary>Is this <see cref="Full" />?</summary>
    public bool IsFull => Window == null;

    public override string ToString() => IsFull ? "Full" : $"ForParking({Window})";
}

/// <summary>
/// marten#6003: how a replay or per-identity rebuild of a projection with a slice index treats a custom grouping
/// (a lookup grouper or a custom slicer), whose answer can depend on data that changed since the event was applied.
/// </summary>
public enum SliceIndexGroupingReplay
{
    /// <summary>
    /// The default: the index is the grouping. The identity gets exactly the events the index says it got when the
    /// daemon applied them, and the custom grouping does not run again. Fan-out rules that run after grouping still run.
    /// </summary>
    AsRecorded,

    /// <summary>
    /// The opt-out: run the custom grouping again over the indexed events, and keep the events it gives the identity
    /// now. Use it when the grouping is a pure function of the events, or when you want today's answer.
    /// </summary>
    RerunGrouping
}

/// <summary>
/// marten#6003: a projection's slice index: for every event the daemon applies, which identities it went to. It makes
/// one identity's events findable for any multi-stream projection, so a failing identity can be parked and replayed.
/// Turn it on per projection with <see cref="AsyncOptions.UseSliceIndex()" />.
/// </summary>
public sealed class SliceIndexOptions
{
    /// <summary>How long rows are kept. Defaults to <see cref="SliceIndexRetention.ForParking" /> 7 days.</summary>
    public SliceIndexRetention Retention { get; set; } = SliceIndexRetention.ForParking(TimeSpan.FromDays(7));

    /// <summary>
    /// How a replay treats a custom grouping. Defaults to <see cref="SliceIndexGroupingReplay.AsRecorded" />. A
    /// projection without a custom grouping is sliced again either way, which gives the same answer.
    /// </summary>
    public SliceIndexGroupingReplay CustomGroupingReplay { get; set; } = SliceIndexGroupingReplay.AsRecorded;

    /// <summary>
    /// How often the daemon deletes rows that fell out of a <see cref="SliceIndexRetention.ForParking" /> window.
    /// Defaults to one hour. The delete runs on the shard's heartbeat on the node that runs the shard.
    /// </summary>
    public TimeSpan PruneInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// jasperfx#1571: take the previous version's slice index along. See <see cref="CarryOverFromPreviousVersion" />.
    /// Defaults to false.
    /// </summary>
    public bool CarriesOverFromPreviousVersion { get; set; }

    /// <summary>
    /// jasperfx#1571: a new version of the projection takes the slice index of the version before it along, so that its
    /// first rebuild can go by identity. Without it, that rebuild goes by sequence and writes the index from the first
    /// event. Off by default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The rows are copied at the start of the new version's first rebuild with <see cref="RebuildStrategy.ByIdentity" />,
    /// not when the application starts. The old version can go on running meanwhile. A copy that is interrupted carries on
    /// where it stopped.
    /// </para>
    /// <para>
    /// Nothing is copied when the old index isn't complete, or when anything that decides who gets an event is different
    /// in the new version, or when the projection class reads its own version. The rebuild then goes by sequence and says
    /// why. A grouping helper in a class of its own can't
    /// be seen: don't turn this on for a version that changed one.
    /// </para>
    /// </remarks>
    public SliceIndexOptions CarryOverFromPreviousVersion()
    {
        CarriesOverFromPreviousVersion = true;
        return this;
    }

    /// <summary>Keep every row (<see cref="SliceIndexRetention.Full" />).</summary>
    public SliceIndexOptions KeepEverything()
    {
        Retention = SliceIndexRetention.Full;
        return this;
    }

    /// <summary>
    /// The opt-out from replaying a custom grouping as recorded: run it again on replay. See
    /// <see cref="SliceIndexGroupingReplay.RerunGrouping" />.
    /// </summary>
    public SliceIndexOptions RerunCustomGroupingOnReplay()
    {
        CustomGroupingReplay = SliceIndexGroupingReplay.RerunGrouping;
        return this;
    }
}

/// <summary>
/// marten#6003: one row of a projection's slice index. The event with <see cref="Sequence" /> was applied to
/// <see cref="Identity" /> in <see cref="TenantId" />'s slice group.
/// </summary>
/// <param name="TenantId">The tenant of the slice group, never null.</param>
/// <param name="Identity">The identity, unwrapped to its simple value: a <see cref="Guid" />, <see cref="string" />,
/// <see cref="int" /> or <see cref="long" />.</param>
/// <param name="Sequence">The event's sequence.</param>
public sealed record SliceIndexEntry(string TenantId, object Identity, long Sequence);

/// <summary>
/// marten#6003: the slice index rows one projection batch writes, in the batch's transaction
/// (<see cref="IProjectionBatch.AppendSliceIndex" />). Rows are distinct; a store can insert them without a conflict
/// check, except that a rebuild flush may write a row a crashed earlier attempt left behind, so an upsert or "on
/// conflict do nothing" is the safe write.
/// </summary>
public sealed class SliceIndexRows
{
    public SliceIndexRows(string projectionName, uint projectionVersion, Type identityType,
        IReadOnlyList<SliceIndexEntry> entries)
    {
        ProjectionName = projectionName;
        ProjectionVersion = projectionVersion;
        IdentityType = identityType;
        Entries = entries;
    }

    /// <summary>The projection's name. One index per projection name and version.</summary>
    public string ProjectionName { get; }

    /// <summary>The projection's version: blue/green versions keep separate indexes.</summary>
    public uint ProjectionVersion { get; }

    /// <summary>The simple type of <see cref="SliceIndexEntry.Identity" />: Guid, string, int, long or DateOnly.</summary>
    public Type IdentityType { get; }

    public IReadOnlyList<SliceIndexEntry> Entries { get; }
}

/// <summary>
/// marten#6003: delete slice index rows that fell out of a <see cref="SliceIndexRetention.ForParking" /> window
/// (<see cref="IEventDatabase.PruneSliceIndexAsync" />).
/// </summary>
public sealed record SliceIndexPruneRequest
{
    public required string ProjectionName { get; init; }

    public uint ProjectionVersion { get; init; } = 1;

    /// <summary>
    /// The tenant of a tenant-partitioned shard, whose rows are the only ones to prune. Null prunes every tenant's
    /// rows of the projection version.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>Delete only rows at or below this sequence. Parked identities' rows are above it.</summary>
    public required long DeleteThrough { get; init; }

    /// <summary>Delete only rows whose event was appended before this time.</summary>
    public required DateTimeOffset OlderThan { get; init; }
}

/// <summary>
/// jasperfx#1571: copy slice index rows from one version of a projection to another, in the same database
/// (<see cref="IEventDatabase.CopySliceIndexAsync" />).
/// </summary>
public sealed record SliceIndexCopyRequest
{
    public required string ProjectionName { get; init; }

    /// <summary>The version whose rows are read.</summary>
    public required uint FromVersion { get; init; }

    /// <summary>The version that gets them.</summary>
    public required uint ToVersion { get; init; }

    /// <summary>The tenant of a tenant-partitioned shard, whose rows are the only ones to copy. Null for all.</summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// The mark under <see cref="SliceIndexMarks.GroupingKeyFor(string, uint)" /> of <see cref="FromVersion" /> that the
    /// rows are copied under.
    /// </summary>
    public required long Grouping { get; init; }

    /// <summary>Copy only rows above this sequence.</summary>
    public required long AfterSequence { get; init; }

    /// <summary>Copy only rows at or below this sequence.</summary>
    public required long Ceiling { get; init; }

    /// <summary>About how many rows to copy. An event's rows are never divided.</summary>
    public required int Limit { get; init; }
}

/// <summary>
/// marten#6003: where a projection's slice index starts. The index holds every row above its mark, which is an
/// event-range mark (<see cref="IEventDatabase.FetchEventRangeMarkAsync" />) under <see cref="KeyFor" />.
/// </summary>
public static class SliceIndexMarks
{
    /// <summary>The event-range mark key of one projection version's slice index.</summary>
    public static string KeyFor(string projectionName, uint version) => $"slice-index:{projectionName}:{version}";

    /// <summary>The event-range mark key of the slice index a shard writes.</summary>
    public static string KeyFor(ShardName shard) => KeyFor(shard.Name, shard.Version);

    /// <summary>
    /// jasperfx#1571: the event-range mark key of the grouping that wrote one projection version's slice index. Its mark
    /// is a hash and not a sequence, and 0 for an index whose rows are not all known to come from one grouping. A rebuild
    /// by identity only trusts an index that the projection's current grouping wrote.
    /// </summary>
    public static string GroupingKeyFor(string projectionName, uint version)
        => $"slice-index-grouping:{projectionName}:{version}";

    /// <summary>The event-range mark key of the grouping that wrote a shard's slice index.</summary>
    public static string GroupingKeyFor(ShardName shard) => GroupingKeyFor(shard.Name, shard.Version);

    /// <summary>
    /// jasperfx#1571: the start of an index that stopped being written, because the projection ran without
    /// <see cref="AsyncOptions.UseSliceIndex()" />. No row stands for anything any more.
    /// </summary>
    public const long Interrupted = long.MaxValue;

    /// <summary>
    /// jasperfx#1571: the event-range mark key of how far a version got with taking the index of the version before it
    /// along. Until the rebuild that uses it starts, the index itself counts as <see cref="Interrupted" />.
    /// </summary>
    public static string CarryOverKeyFor(string projectionName, uint version)
        => $"slice-index-carried:{projectionName}:{version}";

    internal static string CarryOverKeyFor(ShardName shard) => CarryOverKeyFor(shard.Name, shard.Version);

    /// <summary>
    /// The projection runs or is rebuilt without writing its slice index. If it had one before, there are events without
    /// rows from here on, whatever the index holds.
    /// </summary>
    internal static async Task InterruptAsync(IEventDatabase database, ShardName shard, CancellationToken token)
    {
        var key = KeyFor(shard);
        try
        {
            var start = await database.FetchEventRangeMarkAsync(key, shard.TenantId, token).ConfigureAwait(false);
            if (start is null or Interrupted) return;
        }
        catch (NotSupportedException)
        {
            // A store without event-range marks can't have started an index, and nobody asked for one
            return;
        }

        await database.SetEventRangeMarkAsync(key, shard.TenantId, Interrupted, token).ConfigureAwait(false);
    }
}
