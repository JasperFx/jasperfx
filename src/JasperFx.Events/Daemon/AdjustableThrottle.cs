namespace JasperFx.Events.Daemon;

/// <summary>
///     A bound on concurrent work that can be changed while the work is going on. Replacing a
///     <see cref="SemaphoreSlim" /> by another one only reaches whoever asks for a slot afterward: what runs keeps its
///     slot on the old one, and what waits there keeps waiting (marten#6420).
/// </summary>
internal sealed class AdjustableThrottle
{
    private readonly LinkedList<TaskCompletionSource> _waiters = new();
    private readonly object _lock = new();
    private int? _limit;

    public AdjustableThrottle(int? limit)
    {
        _limit = limit;
    }

    /// <summary>
    ///     How many slots there are. Null is unbounded, zero admits nobody.
    /// </summary>
    public int? Limit
    {
        get { lock (_lock) return _limit; }
        set
        {
            lock (_lock)
            {
                _limit = value;
                admit();
            }
        }
    }

    public int InUse { get; private set; }

    public int Waiting
    {
        get { lock (_lock) return _waiters.Count; }
    }

    /// <summary>Take a slot when there is one, without waiting</summary>
    public bool TryEnter()
    {
        lock (_lock)
        {
            if (!hasRoom || _waiters.Count > 0) return false;

            InUse++;
            return true;
        }
    }

    /// <summary>Wait for a slot, first come first served</summary>
    public async Task WaitAsync(CancellationToken token)
    {
        LinkedListNode<TaskCompletionSource> waiter;
        lock (_lock)
        {
            token.ThrowIfCancellationRequested();
            waiter = _waiters.AddLast(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            admit();
        }

        await using var registration = token.Register(() =>
        {
            lock (_lock)
            {
                // Admitted already, and then the slot is the caller's to give back
                if (waiter.List == null) return;

                _waiters.Remove(waiter);
            }

            waiter.Value.TrySetCanceled(token);
        }).ConfigureAwait(false);

        await waiter.Value.Task.ConfigureAwait(false);
    }

    public void Release()
    {
        lock (_lock)
        {
            InUse--;
            admit();
        }
    }

    /// <summary>
    ///     Give a slot back when more are in use than there are now, which is how a lower limit reaches work that is
    ///     already going on. False when the caller can keep it.
    /// </summary>
    public bool ReleaseWhenOverLimit()
    {
        lock (_lock)
        {
            if (_limit is not { } limit || InUse <= limit) return false;

            InUse--;
            return true;
        }
    }

    private bool hasRoom => _limit is not { } limit || InUse < limit;

    private void admit()
    {
        while (_waiters.First is { } next && hasRoom)
        {
            _waiters.RemoveFirst();
            InUse++;
            next.Value.TrySetResult();
        }
    }
}
