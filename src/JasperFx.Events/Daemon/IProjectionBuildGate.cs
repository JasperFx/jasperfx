using JasperFx.Events.Projections;

namespace JasperFx.Events.Daemon;

/// <summary>
///     Admits the shards that catch up with a prior version of their projection, a bounded number at a time
///     (marten#6420). See <see cref="IDaemonRuntime.BuildGateFor" />.
/// </summary>
public interface IProjectionBuildGate
{
    /// <summary>Take a slot when there is one, without waiting</summary>
    bool TryEnter();

    /// <summary>Wait for a slot</summary>
    Task WaitAsync(CancellationToken token);

    /// <summary>Give the slot back</summary>
    void Release();

    /// <summary>
    ///     Give the slot back when the limit was lowered below what is in use. True when the caller lost its slot and has
    ///     to wait for one again. A shard asks this between two pages of events.
    /// </summary>
    bool ReleaseWhenOverLimit();
}

// What a runtime with only the older SideEffectGateWarmupThrottle hands out
internal sealed class SemaphoreBuildGate(SemaphoreSlim semaphore) : IProjectionBuildGate
{
    public bool TryEnter() => semaphore.Wait(0);
    public Task WaitAsync(CancellationToken token) => semaphore.WaitAsync(token);
    public void Release() => semaphore.SafeRelease();
    public bool ReleaseWhenOverLimit() => false;
}
