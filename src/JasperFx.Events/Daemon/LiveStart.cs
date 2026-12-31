namespace JasperFx.Events.Daemon;

/// <summary>
/// marten#6538: a continuous shard that started at 0 while the store had no events. Until it finishes a page, every event
/// in the store arrived while the shard was meant to run, so another start at 0 is not a start beside old events. The
/// daemon keeps this rather than the agent, which it disposes when the shard pauses or stops.
/// </summary>
internal class LiveStart
{
    private volatile bool _finishedAPage;

    public bool FinishedAPage => _finishedAPage;

    public void MarkSuccess(long ceiling)
    {
        if (ceiling > 0) _finishedAPage = true;
    }
}
