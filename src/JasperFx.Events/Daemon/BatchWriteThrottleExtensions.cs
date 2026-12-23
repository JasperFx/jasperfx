namespace JasperFx.Events.Daemon;

internal static class BatchWriteThrottleExtensions
{
    /// <summary>
    /// Wait for a slot to write a projection batch with, and give it back by disposing what this returns. Null when writes
    /// are unbounded. A shard that builds next to the version that is served takes a slot of
    /// <see cref="ISubscriptionAgent.BuildWriteThrottle"/> first (marten#6420).
    /// </summary>
    public static async Task<IDisposable?> EnterBatchWriteAsync(this ISubscriptionAgent agent, CancellationToken token)
    {
        // Read once: the daemon may replace either while the batch is written
        if (agent.BatchWriteThrottle is not { } throttle) return null;
        var buildThrottle = agent.BuildWriteThrottle;

        if (buildThrottle != null) await buildThrottle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await throttle.WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            buildThrottle.SafeRelease();
            throw;
        }

        return new WriteSlot(throttle, buildThrottle);
    }

    private sealed class WriteSlot(SemaphoreSlim throttle, SemaphoreSlim? buildThrottle): IDisposable
    {
        public void Dispose()
        {
            throttle.SafeRelease();
            buildThrottle.SafeRelease();
        }
    }

    /// <summary>
    /// Release the shared batch-write throttle from a batch execution's <c>finally</c> without letting an
    /// <see cref="ObjectDisposedException"/> escape. The throttle is owned by the daemon
    /// (<c>JasperFxAsyncDaemon._batchWriteThrottle</c>) and disposed on shutdown; an in-flight batch can
    /// reach its release after that disposal and race it. A disposed throttle means the daemon is already
    /// gone, so the release is a no-op rather than a fault (jasperfx#557).
    /// </summary>
    public static void SafeRelease(this SemaphoreSlim? throttle)
    {
        try
        {
            throttle?.Release();
        }
        catch (ObjectDisposedException)
        {
            // The daemon disposed the shared throttle out from under this unwinding batch — nothing to release.
        }
    }
}
