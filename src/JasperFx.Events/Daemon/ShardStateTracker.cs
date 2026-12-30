using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using ImTools;
using JasperFx.Blocks;
using JasperFx.Core;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

/// <summary>
///     Observable for progress and action updates for all running asynchronous projection shards
/// </summary>
public class ShardStateTracker: IObservable<ShardState>, IObserver<ShardState>, IDisposable
{
    private readonly Block<ShardState> _block;
    private readonly ILogger _logger;

    // jasperfx#572: _listeners and _states are mutated from arbitrary publisher threads, from watcher
    // threads subscribing, and from the block's consumer thread. One lock over both of them is what makes
    // "subscribe, then read the snapshot" atomic with respect to "record the state, then hand it to the
    // listeners that existed at that moment" -- see the comment on SubscribeAndCaptureCurrentStates.
    // They were also both read-modify-write on plain fields before, so two concurrent Subscribe calls
    // could silently lose one of the subscribers outright.
    private readonly Lock _lock = new();
    private ImmutableList<IObserver<ShardState>> _listeners = ImmutableList<IObserver<ShardState>>.Empty;
    private ImHashMap<string, ShardState> _states = ImHashMap<string, ShardState>.Empty;
    private long _highWaterMark;

    /// <summary>
    /// jasperfx#1572: somebody in this process changed a copy in this database, so the daemon has a look at once
    /// </summary>
    internal event Action? CopiesChanged;

    internal void MarkCopiesChanged() => CopiesChanged?.Invoke();

    public ShardStateTracker(ILogger logger)
    {
        _logger = logger;
        _block = new Block<ShardState>(publish);
        _block.OnError = (state, ex) =>
            _logger.LogError(ex, "Failure while publishing shard state {State}", state);
    }

    /// <summary>
    ///     Currently known "high water mark" denoting the highest complete sequence
    ///     of the event storage
    /// </summary>
    public long HighWaterMark
    {
        get => Volatile.Read(ref _highWaterMark);
        private set => Volatile.Write(ref _highWaterMark, value);
    }

    /// <summary>
    ///     <see cref="IEventDatabase.Identifier" /> of the database this tracker belongs to. Stamped onto every
    ///     published <see cref="ShardState" /> that doesn't already carry one, so a consumer of a multi-database
    ///     store (database-per-tenant, sharded tenancy) can tell one database's <c>Trip:All</c> from another's.
    ///     Set by <see cref="JasperFxAsyncDaemon{TOperations,TQuerySession,TProjection}" /> at construction. See
    ///     JasperFx/CritterWatch#678.
    /// </summary>
    public string? DatabaseIdentifier { get; set; }

    /// <summary>
    ///     Node number this database's daemon is running on. Stamped onto every published
    ///     <see cref="ShardState" /> that doesn't already carry one, so the
    ///     <see cref="ExtendedProgressionWriter" /> can persist <see cref="ShardState.RunningOnNode" />.
    ///     A distribution layer that owns the node assignment (e.g. Wolverine-managed subscription
    ///     distribution) sets this when this node takes ownership of the daemon — the daemon only runs the
    ///     agents assigned to its node, so the local node number is the assigned node for every state it
    ///     publishes. Zero (the default) means unset, and nothing is stamped. See JasperFx/marten#5001.
    /// </summary>
    public int AssignedNodeNumber { get; set; }

    void IDisposable.Dispose()
    {
        _completed = true;
        _block.Complete();
    }

    /// <summary>
    ///     Register a new observer of projection shard events. The return disposable
    ///     can be used to unsubscribe the observer from the tracker
    /// </summary>
    /// <param name="observer"></param>
    /// <returns></returns>
    public IDisposable Subscribe(IObserver<ShardState> observer)
    {
        lock (_lock)
        {
            addListener(observer);
        }

        return new Unsubscriber(this, observer);
    }

    /// <summary>
    ///     jasperfx#572: subscribe an observer AND read the current state snapshot as one atomic step with
    ///     respect to publication. A watcher has two ways to learn that its shard reached a sequence — an
    ///     <see cref="IObserver{T}.OnNext" /> from the publication walk, or the snapshot it reads right
    ///     after subscribing — and it must never fall between them. Doing the two separately left exactly
    ///     that hole: the walk could capture the listener list (missing the watcher) and the watcher could
    ///     then read the snapshot before that state was recorded, so neither path saw it. If nothing
    ///     further was ever published for that shard — a high water agent that has reached the head has
    ///     nothing left to detect — the wait could only end in a timeout, however generous.
    ///     Taking the same lock <see cref="PublishAsync" /> uses to record the state and <see cref="publish" />
    ///     uses to capture its listener list totally orders the two sides: either this call wins the lock,
    ///     and the walk that follows sees the new listener, or the publication wins and the state is in the
    ///     snapshot returned here.
    /// </summary>
    internal IDisposable SubscribeAndCaptureCurrentStates(IObserver<ShardState> observer,
        out IReadOnlyList<ShardState> currentStates)
    {
        lock (_lock)
        {
            addListener(observer);
            currentStates = snapshot();
        }

        return new Unsubscriber(this, observer);
    }

    private void addListener(IObserver<ShardState> observer)
    {
        if (_listeners.Contains(observer)) return;

        if (observer is IExclusiveTrackerObserver exclusive)
        {
            warnIfDuplicate(exclusive);
        }

        _listeners = _listeners.Add(observer);
    }

    /// <summary>
    /// marten#5167: this tracker is shared by every daemon on its database, and building a daemon does
    /// not go through a cache, so a lifecycle bug can leave two STARTED daemons on one database — each
    /// arming its own <see cref="ExtendedProgressionWriter"/> against these same rows. That used to
    /// announce itself as lock contention; per-row ordered writes made it harmless and therefore
    /// silent, so it is announced deliberately instead. Not an error and not refused — the duplicate
    /// observer is the symptom, not the bug.
    /// </summary>
    private void warnIfDuplicate(IExclusiveTrackerObserver arriving)
    {
        // Called under _lock, so the listener list cannot move underneath this
        var existing = _listeners.OfType<IExclusiveTrackerObserver>().Count(x => x.Role == arriving.Role);
        if (existing == 0) return;

        _logger.LogWarning(
            "{Count} {Role}s are now attached to the shard state tracker for database {Database}. The tracker is shared per database, so they will each persist the same rows on their own connection — duplicated work, and a sign that more than one projection daemon has been started for this database. A daemon built only to READ state does not arm one.",
            existing + 1, arriving.Role, DatabaseIdentifier ?? "(unidentified)");
    }

    /// <summary>
    /// How many <see cref="IExclusiveTrackerObserver"/>s of <paramref name="role"/> are attached. More
    /// than one is the condition <see cref="warnIfDuplicate"/> reports on.
    /// </summary>
    internal int CountExclusiveObservers(string role)
    {
        lock (_lock)
        {
            return _listeners.OfType<IExclusiveTrackerObserver>().Count(x => x.Role == role);
        }
    }

    private IReadOnlyList<ShardState> snapshot()
        => _states.Enumerate().Select(x => x.Value).ToList();

    void IObserver<ShardState>.OnCompleted()
    {
    }

    void IObserver<ShardState>.OnError(Exception error)
    {
    }

    /// <summary>
    ///     Only reachable by wiring this tracker up as an observer of some other observable. The tracker no
    ///     longer subscribes to itself to maintain its own state map — <see cref="PublishAsync" /> records
    ///     the state synchronously instead, so the map is never behind a publication the caller has already
    ///     made (jasperfx#572).
    /// </summary>
    void IObserver<ShardState>.OnNext(ShardState value)
    {
        recordState(value);
    }

    private void recordState(ShardState state)
    {
        lock (_lock)
        {
            _states = _states.AddOrUpdate(state.ShardName, state);
        }
    }

    public ValueTask PublishAsync(ShardState state)
    {
        if (state.ShardName == ShardState.HighWaterMark)
        {
            HighWaterMark = state.Sequence;
        }

        // One stamp point for every state this database's daemon publishes — the subscription agents'
        // progress and the high water agent's marks alike. A state that already names a database (a
        // republish, or a publisher that knows better) keeps its own.
        state.DatabaseIdentifier ??= DatabaseIdentifier;

        // Same idea for the assigned node (marten#5001): stamp the running node so ExtendedProgressionWriter
        // can carry it into running_on_node. A state that already carries a node (a republish) keeps its own.
        if (AssignedNodeNumber != 0 && state.AssignedNodeNumber == 0)
        {
            state.AssignedNodeNumber = AssignedNodeNumber;
        }

        // jasperfx#572: record the state BEFORE handing it to the block. Delivery to the listeners stays
        // asynchronous, but "what the tracker knows" is now synchronous with the caller, so a snapshot read
        // can never lag a publication that has already happened. This used to be done by the tracker's own
        // OnNext on the consumer thread, which put the map update *after* the point at which a watcher
        // could subscribe too late for the walk.
        recordState(state);

        return _block.PostAsync(state);
    }

    public ValueTask MarkHighWaterAsync(long sequence)
    {
        return MarkHighWaterAsync(sequence, null);
    }

    /// <summary>
    /// Publish a new high water mark and stamp the moment that mark was observed so a daemon
    /// consumer / ShardState reader can compute "seconds since the high water mark last advanced"
    /// authoritatively, rather than falling back to a client-side heuristic that resets on reconnect.
    /// A null <paramref name="lastAdvanced" /> leaves <see cref="ShardState.LastAdvanced" /> unset
    /// (the pre-jasperfx#449 behavior). See jasperfx#449.
    /// </summary>
    public ValueTask MarkHighWaterAsync(long sequence, DateTimeOffset? lastAdvanced)
    {
        return PublishAsync(new ShardState(ShardState.HighWaterMark, sequence)
        {
            LastAdvanced = lastAdvanced
        });
    }

    public ValueTask MarkSkippingAsync(long lastKnownGoodHighWaterMark, long newHighWaterMark,
        DateTimeOffset? lastAdvanced = null)
    {
        var skipped = newHighWaterMark - lastKnownGoodHighWaterMark;
        return PublishAsync(new ShardState(ShardState.HighWaterMark, newHighWaterMark)
        {
            PreviousGoodMark = lastKnownGoodHighWaterMark,
            Action = ShardAction.Skipped,
            SkippedEventsCount = skipped > 0 ? skipped : null,
            LastAdvanced = lastAdvanced
        });
    }

    /// <summary>
    ///     jasperfx#565: the last state published for a single shard, or null if this tracker has never seen
    ///     it. The tracker has always kept this map to satisfy <see cref="WaitForShardState(ShardState,TimeSpan?)" />,
    ///     but it was private, so the only way to observe a shard was to subscribe BEFORE the interesting
    ///     transition happened, or to block in a wait. An external poller — a supervisor asking "is this
    ///     shard paused, and why?" on its own schedule — had no synchronous snapshot to read; this is it,
    ///     including <see cref="ShardState.Failure" /> on a paused or stopped shard.
    /// </summary>
    /// <param name="shardName">The raw <see cref="ShardName.Identity" />, or <see cref="ShardState.HighWaterMark" />.</param>
    public ShardState? CurrentState(string shardName)
    {
        lock (_lock)
        {
            return _states.TryFind(shardName, out var state) ? state : null;
        }
    }

    /// <summary>
    ///     <see cref="CurrentState(string)" /> for a strongly typed shard name.
    /// </summary>
    public ShardState? CurrentState(ShardName shardName) => CurrentState(shardName.Identity);

    /// <summary>
    ///     Try-get form of <see cref="CurrentState(string)" />.
    /// </summary>
    public bool TryGetCurrentState(string shardName, [NotNullWhen(true)] out ShardState? state)
    {
        state = CurrentState(shardName);
        return state != null;
    }

    /// <summary>
    ///     Snapshot of the last state published for every shard this tracker has seen, including the
    ///     <see cref="ShardState.HighWaterMark" /> pseudo-shard. Point in time and safe to enumerate — the
    ///     underlying map is immutable, so a concurrent publication can't disturb the returned list.
    /// </summary>
    public IReadOnlyList<ShardState> CurrentStates()
    {
        lock (_lock)
        {
            return snapshot();
        }
    }

    /// <summary>
    ///     Use to "wait" for an expected projection shard state. Safe to call after the state has already
    ///     been published — the returned task completes immediately from the current state snapshot rather
    ///     than waiting on the next publication. See jasperfx#568.
    /// </summary>
    /// <param name="expected"></param>
    /// <param name="timeout"></param>
    /// <returns></returns>
    public Task<ShardState> WaitForShardState(ShardState expected, TimeSpan? timeout = null)
    {
        var state = CurrentState(expected.ShardName);
        if (state != null && (state.Equals(expected) || state.Sequence >= expected.Sequence))
        {
            return Task.FromResult(state);
        }

        timeout ??= 1.Minutes();
        var listener = new ShardStatusWatcher(this, expected, timeout.Value);
        return listener.Task;
    }

    /// <summary>
    ///     Use to "wait" for an expected projection shard state
    /// </summary>
    /// <param name="shardName"></param>
    /// <param name="sequence"></param>
    /// <param name="timeout"></param>
    /// <returns></returns>
    public Task<ShardState> WaitForShardState(string shardName, long sequence, TimeSpan? timeout = null)
    {
        return WaitForShardState(new ShardState(shardName, sequence), timeout);
    }

    /// <summary>
    ///     Use to "wait" for an expected projection shard state
    /// </summary>
    /// <param name="name"></param>
    /// <param name="sequence"></param>
    /// <param name="timeout"></param>
    /// <returns></returns>
    public Task<ShardState> WaitForShardState(ShardName name, long sequence, TimeSpan? timeout = null)
    {
        var state = CurrentState(name.Identity);
        if (state != null && state.Sequence >= sequence)
        {
            return Task.FromResult(state);
        }

        return WaitForShardState(new ShardState(name.Identity, sequence), timeout);
    }

    /// <summary>
    ///     Use to "wait" for an expected projection shard condition. The condition is evaluated against
    ///     every state this tracker has already seen before waiting on new publications, so a condition
    ///     that is already satisfied completes immediately. See jasperfx#568.
    /// </summary>
    /// <param name="condition"></param>
    /// <param name="description"></param>
    /// <param name="timeout"></param>
    /// <returns></returns>
    public Task<ShardState> WaitForShardCondition(Func<ShardState, bool> condition, string description,
        TimeSpan? timeout = null)
    {
        timeout ??= 1.Minutes();
        var listener = new ShardStatusWatcher(description, condition, this, timeout.Value);
        return listener.Task;
    }

    /// <summary>
    ///     Wait for the high water mark to attain the given sequence number
    /// </summary>
    /// <param name="sequence"></param>
    /// <param name="timeout"></param>
    /// <returns></returns>
    public Task<ShardState> WaitForHighWaterMark(long sequence, TimeSpan? timeout = null)
    {
        return HighWaterMark >= sequence
            ? Task.FromResult(new ShardState(ShardState.HighWaterMark, HighWaterMark))
            : WaitForShardState(ShardState.HighWaterMark, sequence, timeout);
    }

    public Task Complete()
    {
        _completed = true;
        _block.Complete();
        return _block.WaitForCompletionAsync();
    }

    private volatile bool _completed;

    /// <summary>
    ///     jasperfx#1225: complete once every state published before this call has been handed to every
    ///     listener. <see cref="PublishAsync" /> only queues a state, so a caller that publishes and then
    ///     unsubscribes a listener (the daemon detaching its <see cref="ExtendedProgressionWriter" /> on a
    ///     stop) can unsubscribe it before the state reaches it. Awaiting this between the two closes that gap.
    /// </summary>
    /// <remarks>
    ///     Works by queueing a marker behind the published states on the same single-reader block, so it also
    ///     waits for any slow listener ahead of them. Returns straight away once the tracker is completed, and
    ///     gives up quietly when <paramref name="token" /> is cancelled.
    /// </remarks>
    internal async Task WaitForDeliveryAsync(CancellationToken token)
    {
        if (_completed) return;

        var barrier = new DeliveryBarrier();

        try
        {
            await _block.PostAsync(barrier).ConfigureAwait(false);
            await barrier.Delivered.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Bounded by the caller. Nothing to do but stop waiting.
        }
        catch (Exception e)
        {
            // A completed or faulted block never delivers the marker. Stopping must not fail over telemetry.
            _logger.LogDebug(e, "Gave up waiting for the shard state tracker to deliver queued states");
        }
    }

    private sealed class DeliveryBarrier() : ShardState("__jasperfx_delivery_barrier__", 0)
    {
        private readonly TaskCompletionSource _delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Delivered => _delivered.Task;

        public void MarkDelivered() => _delivered.TrySetResult();
    }

    private void publish(ShardState state)
    {
        // jasperfx#1225: everything queued ahead of the marker has been handed to the listeners by now
        if (state is DeliveryBarrier barrier)
        {
            barrier.MarkDelivered();
            return;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Received {ShardState}", state);
        }

        // The listener list is captured under the same lock that records state and that a subscribing
        // watcher takes, so this walk and "subscribe then read the snapshot" are totally ordered against
        // each other (jasperfx#572). Notification itself stays outside the lock -- an observer is arbitrary
        // user code and must never be able to deadlock the tracker by publishing or subscribing from OnNext.
        ImmutableList<IObserver<ShardState>> listeners;
        lock (_lock)
        {
            listeners = _listeners;
        }

        if (listeners.IsEmpty) return;

        foreach (var observer in listeners)
        {
            try
            {
                observer.OnNext(state);
            }
            catch (Exception e)
            {
                // log them, but never let it through
                _logger.LogError(e, "Failed to notify subscriber {Subscriber} of shard state {ShardState}", observer,
                    state);
            }
        }
    }

    public void Finish()
    {
        ImmutableList<IObserver<ShardState>> listeners;
        lock (_lock)
        {
            listeners = _listeners;
        }

        if (listeners.IsEmpty) return;

        foreach (var observer in listeners)
        {
            try
            {
                observer.OnCompleted();
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
            }
        }
    }

    public void MarkAsRestarted(ShardName name)
    {
        lock (_lock)
        {
            _states = _states.Without(name.Identity);
        }
    }

    private class Unsubscriber: IDisposable
    {
        private readonly IObserver<ShardState> _observer;
        private readonly ShardStateTracker _tracker;

        public Unsubscriber(ShardStateTracker tracker, IObserver<ShardState> observer)
        {
            _tracker = tracker;
            _observer = observer;
        }

        public void Dispose()
        {
            if (_observer != null)
            {
                lock (_tracker._lock)
                {
                    _tracker._listeners = _tracker._listeners.Remove(_observer);
                }
            }
        }
    }

}
