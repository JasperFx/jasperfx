using JasperFx.Events.Projections;

namespace JasperFx.Events.Daemon;

/// <summary>jasperfx#1571: what a slice index is good for.</summary>
public enum SliceIndexState
{
    /// <summary>It has the rows of every event, all from today's grouping. A rebuild can go by identity.</summary>
    Complete,

    /// <summary>It has the rows of the events after <see cref="SliceIndexStatus.StartsAfter" />.</summary>
    Partial,

    /// <summary>The projection hasn't run with the index yet.</summary>
    NotStarted,

    /// <summary>The projection ran without the index for a while, so there is a gap.</summary>
    Interrupted,

    /// <summary>Some or all rows are from another grouping, or nothing can tell whether they are.</summary>
    OtherGrouping
}

/// <summary>jasperfx#1571: one shard's slice index. See <see cref="IProjectionDaemon.ReadSliceIndexStatusAsync" />.</summary>
/// <param name="Shard">The shard that writes the index. For a composite, the member's own name.</param>
/// <param name="State">What the index is good for</param>
/// <param name="StartsAfter">Of a <see cref="SliceIndexState.Partial" /> index: the last sequence without rows</param>
/// <param name="Retention">How long its rows are kept</param>
public sealed record SliceIndexStatus(ShardName Shard, SliceIndexState State, long? StartsAfter,
    SliceIndexRetention Retention)
{
    /// <summary>
    /// Of an index that isn't started: the version before this one that has a complete index from the same grouping,
    /// which <see cref="SliceIndexOptions.CarryOverFromPreviousVersion" /> takes along. Null when there is none.
    /// </summary>
    public uint? PreviousVersion { get; init; }

    /// <summary>Is <see cref="SliceIndexOptions.CarryOverFromPreviousVersion" /> on?</summary>
    public bool CarriesOver { get; init; }
}
