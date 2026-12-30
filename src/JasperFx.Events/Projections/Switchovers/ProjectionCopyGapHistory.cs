namespace JasperFx.Events.Projections.Switchovers;

/// <summary>
///     How far one shard of a copy was behind some minutes ago, so that its status can say whether it is catching up. Kept
///     by the node that runs it, and only while it is too far behind for a switch.
/// </summary>
internal sealed class ProjectionCopyGapHistory
{
    /// <summary>An earlier gap is at least this old. Before that the gap says nothing about where it is going.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);

    private readonly Queue<(DateTimeOffset At, long Gap)> _gaps = new();
    private DateTimeOffset _lastAt;

    /// <summary>The gap about five minutes ago, or null when it hasn't been too far behind for that long.</summary>
    public (DateTimeOffset At, long Gap)? Earlier { get; private set; }

    public void Add(DateTimeOffset now, long gap, long maxGap)
    {
        if (gap <= maxGap)
        {
            Clear();
            return;
        }

        if (_gaps.Count == 0 || now - _lastAt >= Every)
        {
            _gaps.Enqueue((now, gap));
            _lastAt = now;
        }

        while (_gaps.TryPeek(out var first) && now - first.At >= Window)
        {
            Earlier = _gaps.Dequeue();
        }
    }

    public void Clear()
    {
        _gaps.Clear();
        Earlier = null;
    }
}
