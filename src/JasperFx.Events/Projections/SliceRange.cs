using System.Globalization;
using System.Numerics;

namespace JasperFx.Events.Projections;

/// <summary>
/// marten#6005: the slices (<see cref="StreamSlices" />) that one shard of a projection with a
/// <see cref="AsyncOptions.ShardCount" /> owns, first and last included. Written as a <see cref="ShardName.ShardKey" />
/// with four digits each, <c>0000-0255</c>, so shard names sort in the order of their ranges.
/// </summary>
/// <remarks>
/// Only the ranges a shard count can give exist: <see cref="StreamSlices.Count" /> split into a power of two of equal
/// parts. Two of them never overlap in part, only when one holds the other. The range of all slices is not written as
/// a range: a projection with one shard has the shard key <see cref="ShardName.All" />.
/// </remarks>
public readonly record struct SliceRange
{
    private SliceRange(int first, int last)
    {
        First = first;
        Last = last;
    }

    /// <summary>The first slice of the range.</summary>
    public int First { get; }

    /// <summary>The last slice of the range, included.</summary>
    public int Last { get; }

    /// <summary>The number of shards of a projection that has this range.</summary>
    public int ShardCount => StreamSlices.Count / (Last - First + 1);

    /// <summary>The range as a <see cref="ShardName.ShardKey" />, for example <c>0256-0511</c>.</summary>
    public string ShardKey => string.Create(CultureInfo.InvariantCulture, $"{First:0000}-{Last:0000}");

    /// <summary>Does a shard with this range own the slice?</summary>
    public bool Contains(int slice) => slice >= First && slice <= Last;

    /// <summary>Is there a slice in both ranges?</summary>
    public bool Overlaps(SliceRange other) => First <= other.Last && other.First <= Last;

    /// <summary>
    /// Is this a number of shards a projection can have: a power of two, from 1 up to <see cref="StreamSlices.Count" />?
    /// </summary>
    public static bool IsValidShardCount(int shardCount)
        => shardCount is >= 1 and <= StreamSlices.Count && BitOperations.IsPow2(shardCount);

    /// <summary>The ranges of a projection with this many shards, in order. Together they hold every slice once.</summary>
    /// <param name="shardCount">A power of two from 2 up to <see cref="StreamSlices.Count" />.</param>
    public static IReadOnlyList<SliceRange> For(int shardCount)
    {
        if (shardCount == 1 || !IsValidShardCount(shardCount))
        {
            throw new ArgumentOutOfRangeException(nameof(shardCount), shardCount,
                $"Slice ranges are for a number of shards that is a power of two from 2 up to {StreamSlices.Count}.");
        }

        var size = StreamSlices.Count / shardCount;
        var ranges = new SliceRange[shardCount];
        for (var i = 0; i < shardCount; i++)
        {
            ranges[i] = new SliceRange(i * size, (i + 1) * size - 1);
        }

        return ranges;
    }

    /// <summary>
    /// Read a shard key back. False for anything but the ranges <see cref="For" /> gives, so for
    /// <see cref="ShardName.All" /> too.
    /// </summary>
    public static bool TryParse(string? shardKey, out SliceRange range)
    {
        range = default;
        if (shardKey is not { Length: 9 } || shardKey[4] != '-') return false;

        if (!int.TryParse(shardKey.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var first) ||
            !int.TryParse(shardKey.AsSpan(5, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var last))
        {
            return false;
        }

        var size = last - first + 1;
        if (last >= StreamSlices.Count || size is < 1 or >= StreamSlices.Count) return false;
        if (!BitOperations.IsPow2(size) || first % size != 0) return false;

        range = new SliceRange(first, last);
        return true;
    }

    public override string ToString() => ShardKey;
}
