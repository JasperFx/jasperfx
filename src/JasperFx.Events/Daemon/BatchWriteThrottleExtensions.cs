namespace JasperFx.Events.Daemon;

internal static class BatchWriteThrottleExtensions
{
    /// <summary>
    /// Wait for a slot to write a projection batch with, and give it back by disposing what this returns. Null when writes
    /// are unbounded. A shard that builds next to the version that is served first takes one of
    /// <see cref="ISubscriptionAgent.BuildConnections"/> and a slot of <see cref="ISubscriptionAgent.BuildWriteThrottle"/>
    /// (marten#6420).
    /// </summary>
    public static Task<IDisposable?> EnterBatchWriteAsync(this ISubscriptionAgent agent, CancellationToken token)
        => EnterAsync(agent.BuildConnections, agent.BuildWriteThrottle, agent.BatchWriteThrottle, token);

    /// <summary>
    /// marten#6420: held while one projection builds its part of a batch, which reads the documents it is about to change.
    /// The members of a composite each take their own. Never ask for it while holding one: with a small connection pool
    /// there is only one.
    /// </summary>
    public static Task<IDisposable?> EnterBatchBuildAsync(this ISubscriptionAgent agent, CancellationToken token)
        => EnterAsync(agent.BuildConnections, null, null, token);

    /// <summary>
    /// Takes a slot of each throttle that isn't null, always in this order, so that shards can't wait for each other
    /// </summary>
    public static async Task<IDisposable?> EnterAsync(SemaphoreSlim? connections, SemaphoreSlim? builds,
        SemaphoreSlim? all, CancellationToken token)
    {
        // The daemon may replace a throttle while a slot of it is held, so what was entered is what is released
        if (connections == null && builds == null && all == null) return null;

        var slots = new Slots();
        try
        {
            await slots.EnterAsync(connections, token).ConfigureAwait(false);
            await slots.EnterAsync(builds, token).ConfigureAwait(false);
            await slots.EnterAsync(all, token).ConfigureAwait(false);
        }
        catch
        {
            slots.Dispose();
            throw;
        }

        return slots;
    }

    private sealed class Slots : IDisposable
    {
        private readonly Stack<SemaphoreSlim> _entered = new(3);

        public async Task EnterAsync(SemaphoreSlim? throttle, CancellationToken token)
        {
            if (throttle == null) return;
            await throttle.WaitAsync(token).ConfigureAwait(false);
            _entered.Push(throttle);
        }

        public void Dispose()
        {
            while (_entered.TryPop(out var throttle)) throttle.SafeRelease();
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
