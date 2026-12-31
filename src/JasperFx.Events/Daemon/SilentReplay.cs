namespace JasperFx.Events.Daemon;

/// <summary>
/// marten#6551: the stored mark up to which a shard's start raises no side effects, for the agent that runs to it. The
/// first page the agent commits at or above the mark (above 0 for a mark of 0) clears it, once.
/// </summary>
internal class SilentReplay
{
    private readonly Func<Task> _clear;
    private int _cleared;

    public SilentReplay(long mark, Func<Task> clear)
    {
        Mark = mark;
        _clear = clear;
    }

    public long Mark { get; }

    public void MarkSuccess(long ceiling)
    {
        if (ceiling <= 0 || ceiling < Mark) return;
        if (Interlocked.Exchange(ref _cleared, 1) != 0) return;

        // Off the commit path. A mark that stays is cleared at the next start, which finds the shard past it.
        _ = Task.Run(_clear);
    }
}
