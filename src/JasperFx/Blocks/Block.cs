using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using JasperFx.Core;

namespace JasperFx.Blocks;

public class Block<T> : BlockBase<T>
{
    /// <summary>
    /// The default bounded capacity for a Block's underlying channel. Writers that outrun the readers
    /// are throttled (back pressure) rather than dropped once this many items are buffered.
    /// </summary>
    public const int DefaultBoundedCapacity = 10000;

    /// <summary>
    /// Pass as the boundedCapacity to build a Block backed by an unbounded channel. Use this for blocks
    /// that may legitimately re-enqueue onto themselves from within their own processing action (which
    /// would deadlock against back pressure) or where callers must never block when posting.
    /// </summary>
    public const int Unbounded = -1;

    private readonly Func<T, CancellationToken, Task> _action;
    private readonly Channel<T> _channel;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task[] _tasks;
    private bool _latched;
    private uint _count = 0;
    private Exception? _failure;

    // jasperfx#1539: 1 once WaitForCompletionAsync has started. A reader that sees the latch while it is set keeps going
    // until nothing is left, where Complete() alone stops it at the latch. _drain is the one drain every caller awaits.
    private int _draining;
    private Task? _drain;
    private readonly object _drainLock = new();

    // An unbounded block with several readers hands items over through a queue of its own instead of the channel
    // (wolverine#6183); null otherwise. See WorkQueue for why.
    private readonly WorkQueue? _queue;

    // How long the searching reader of a WorkQueue keeps looking before it parks: 20 microseconds. Measured on
    // wolverine#6183 against no spin (a single publisher lost up to 40% on send-local) and 50 microseconds (no better)
    private static readonly long SpinTicks = Stopwatch.Frequency / 50_000;

    public Block(Func<T, CancellationToken, Task> action) : this(1, action)
    {

    }

    public Block(Action<T> action) : this(1, (item, _) =>
    {
        action(item);
        return Task.CompletedTask;
    }){}

    /// <summary>
    /// A CancellationToken for the overarching process
    /// </summary>
    public CancellationToken Cancellation { get; set;  } = CancellationToken.None;

    public Block(int parallelCount, Func<T, CancellationToken, Task> action)
        : this(parallelCount, DefaultBoundedCapacity, action)
    {
    }

    /// <param name="parallelCount">The number of parallel readers processing the channel</param>
    /// <param name="boundedCapacity">
    /// The maximum number of buffered items before writers are throttled with back pressure. Pass
    /// <see cref="Unbounded"/> for an unbounded channel that never blocks or drops on write.
    /// </param>
    /// <param name="action">The processing action applied to each item</param>
    public Block(int parallelCount, int boundedCapacity, Func<T, CancellationToken, Task> action)
    {
        _action = action;

        // A bounded channel using BoundedChannelFullMode.Wait gives us back pressure: writers wait for
        // capacity rather than silently dropping items (GH-3287). Post() honors this by blocking-waiting
        // for room when TryWrite fails. Unbounded channels never block or drop, but grow with memory.
        // AllowSynchronousContinuations MUST stay false (wolverine#4167). With it on, a reader parked in
        // WaitToReadAsync is resumed by TryWrite *on the publisher's thread*, so Post() runs the action
        // inline instead of enqueuing it. Measured on a 5-worker unbounded block: after the workers went
        // idle, 20 posted items all executed inline and serialized on the caller, and a Post() carrying a
        // 750ms synchronous action took 751ms to return. A parallel block silently collapses into a
        // synchronous call on whatever thread published -- which also stalls that thread's real work
        // (e.g. a broker listener loop) for the duration of the action.
        //
        // This is NOT purely a .NET 10 regression. UnboundedChannel has always run these continuations
        // inline; only BoundedChannel used to force them async, by ORing cancellationToken.CanBeCanceled
        // into the waiter (a workaround for dotnet/runtime#33858 that dotnet/runtime#116021 removed in
        // .NET 10 once the cancellation path no longer completed waiters under the channel lock). So
        // unbounded blocks were always affected and bounded blocks regressed on net10.
        _channel = boundedCapacity == Unbounded
            ? Channel.CreateUnbounded<T>(new UnboundedChannelOptions
            {
                SingleReader = parallelCount == 1,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            })
            : Channel.CreateBounded<T>(new BoundedChannelOptions(boundedCapacity)
            {
                SingleReader = parallelCount == 1,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
                FullMode = BoundedChannelFullMode.Wait
            });

        if (boundedCapacity == Unbounded && parallelCount > 1)
        {
            _queue = new WorkQueue(parallelCount);
        }

        _tasks = new Task[parallelCount];
        for (int i = 0; i < parallelCount; i++)
        {
            _tasks[i] = _queue == null
                ? Task.Run(processAsync, _cancellation.Token)
                : Task.Run(processQueueAsync, _cancellation.Token);
        }
    }

    // Deliberately NOT Debug.WriteLine: that call is compiled away in release builds, which made
    // any exception escaping a block action completely invisible in production (jasperfx#506).
    // This is a last-resort sink -- anything hosting a Block should assign OnError to real logging.
    private Action<T, Exception> _onError = (item, ex) =>
    {
        Console.Error.WriteLine($"JasperFx Block<{typeof(T).Name}>: error processing item {item}");
        Console.Error.WriteLine(ex.ToString());
        Trace.WriteLine(ex.ToString());
    };

    public override Action<T, Exception> OnError
    {
        get => _onError;
        set => _onError = value ?? throw new ArgumentNullException(nameof(OnError));
    }

    /// <summary>
    /// The terminal exception that faulted this block, if any. A faulted block has permanently
    /// stopped processing and throws from <see cref="Post"/>/<see cref="PostAsync"/> so that a
    /// dead consumer is observable by its producers instead of silently accumulating items
    /// (jasperfx#506)
    /// </summary>
    public Exception? Failure => Volatile.Read(ref _failure);

    public override Task WaitForCompletionAsync()
    {
        // jasperfx#1539: every caller awaits the one drain. Each caller used to run a drain loop of its own, so a second
        // caller ran items beside the first, two at once and out of order on a one-worker block.
        lock (_drainLock)
        {
            return _drain ??= drainAsync();
        }
    }

    private async Task drainAsync()
    {
        // jasperfx#1539: the readers do the draining, as many as the block has. They used to stop at the latch and leave
        // the rest to a loop here that ran it one item at a time, however many workers the block had. Set before the
        // latch, with a full fence, so a reader that sees the latch from here sees this too
        Interlocked.Exchange(ref _draining, 1);
        Complete();

        if (_count == 0) return;

        await Task.WhenAll(_tasks);

        // A faulted block must not try to drain -- its action already proved terminally broken.
        // Producers learn about the fault from Post/PostAsync; teardown paths calling this method
        // should still complete quietly.
        if (_failure != null) return;

        // Readers that a Complete() before this call stopped at the latch left the rest behind (the daemon's
        // StopAndDrainAsync calls Complete() first). Start as many as the block has again to finish it.
        if (_count == 0 || Cancellation.IsCancellationRequested) return;

        var drainers = new Task[_tasks.Length];
        for (var i = 0; i < drainers.Length; i++)
        {
            drainers[i] = _queue == null ? Task.Run(processAsync) : Task.Run(processQueueAsync);
        }

        await Task.WhenAll(drainers);
    }

    /// <summary>
    /// Whether a reader stops now that the block is latched. Complete() alone stops it at the latch. While
    /// WaitForCompletionAsync drains the block it keeps going until nothing is left, unless the block faulted or the
    /// process is cancelled (jasperfx#1539)
    /// </summary>
    private bool stopsAtLatch()
        => Volatile.Read(ref _latched)
           && (Volatile.Read(ref _draining) == 0 || Volatile.Read(ref _failure) != null
                                                 || Cancellation.IsCancellationRequested);

    /// <summary>
    /// Drop whatever <see cref="Activity" /> is ambient on this worker, so an item's action starts a
    /// trace root rather than a child of something unrelated (jasperfx#900).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The workers are started with <c>Task.Run</c> in the constructor, and <c>Task.Run</c> flows the
    /// <see cref="ExecutionContext" /> — so a worker captured whatever <see cref="Activity.Current" />
    /// was set when the block was built and kept it for the block's whole lifetime, long after that
    /// activity had ended. A block is a long-lived worker pool, so a construction-time ambient value is
    /// never the right parent for work posted later: the reported case was a Marten daemon whose agents
    /// were rebuilt inside an HTTP handler, after which every projection page span landed under that one
    /// request — 3,943 spans in ten minutes, on a trace already reported as finished.
    /// </para>
    /// <para>
    /// Called <b>per item</b> rather than once before the loop, because an action that starts an
    /// activity and does not dispose it leaves it current on this worker — so clearing only at the top
    /// would let the first item's leak become the second item's parent. Per item, every posted item is a
    /// root regardless of what the item before it left behind.
    /// </para>
    /// <para>
    /// Deliberately NOT <c>ExecutionContext.SuppressFlow()</c> around the <c>Task.Run</c> calls, which
    /// would also fix the reported symptom. That stops <em>every</em> <see cref="AsyncLocal{T}" /> from
    /// reaching the workers — logging scopes and the current culture included — and a caller relying on
    /// those would lose them silently. Clearing one ambient value changes nothing else a worker
    /// inherits, and nothing at all for the caller: an <see cref="AsyncLocal{T}" /> write after a
    /// <c>Task.Run</c> boundary does not propagate back.
    /// </para>
    /// <para>
    /// Guarded rather than assigned unconditionally: setting <see cref="Activity.Current" /> mutates the
    /// execution context, and the overwhelmingly common case is that it is already null.
    /// </para>
    /// </remarks>
    private static void detachAmbientActivity()
    {
        if (Activity.Current != null)
        {
            Activity.Current = null;
        }
    }

    /// <summary>
    /// Run the action for one item. False when the error callback itself failed and the block faulted, which
    /// ends the reader
    /// </summary>
    private async ValueTask<bool> executeAsync(T item)
    {
        detachAmbientActivity();

        try
        {
            await _action(item, _cancellation.Token);
        }
        catch (Exception e)
        {
            // The error callback itself must never be able to kill the consumer loop.
            // If it throws, error handling is terminally broken and the only honest
            // move is to fault the whole block (jasperfx#506)
            try
            {
                _onError(item, e);
            }
            catch (Exception handlerException)
            {
                Interlocked.Decrement(ref _count);
                fault(new AggregateException(e, handlerException));
                return false;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _count);
        }

        return true;
    }

    private async Task processAsync()
    {
        var reader = _channel.Reader;

        try
        {
            while (!_cancellation.IsCancellationRequested)
            {
                // ReadAsync, not WaitToReadAsync + TryRead (wolverine#6183). A write wakes EVERY reader parked in
                // WaitToReadAsync, so with several readers idle one item scheduled all of them on the thread pool,
                // one won it and the rest went back to the channel's lock to park again, against the writer's next
                // write. A reader parked in ReadAsync is handed the item by the write that wakes it: one item wakes
                // one reader. While items are waiting, ReadAsync takes one without the channel's lock.
                T item;
                try
                {
                    item = await reader.ReadAsync(_cancellation.Token);
                }
                catch (ChannelClosedException)
                {
                    // Completed (or faulted, which already recorded its failure) and drained
                    return;
                }

                if (!await executeAsync(item)) return;

                if (stopsAtLatch()) return;
            }
        }
        catch (OperationCanceledException)
        {
            // Normal block shutdown
        }
        catch (ObjectDisposedException)
        {
            // The block itself was disposed out from under the consumer loop
        }
        catch (Exception e)
        {
            // The consumer loop died on something other than shutdown. The old behavior was to
            // exit permanently while Post/PostAsync kept accepting items that would never be
            // processed (jasperfx#506) -- instead, fault the block so producers find out
            fault(e);
        }
    }

    private async Task processQueueAsync()
    {
        var queue = _queue!;

        // True while this reader is the one looking for work: it took the search slot, or a writer or another reader
        // woke it to look
        var searching = false;

        try
        {
            while (!_cancellation.IsCancellationRequested && !stopsAtLatch())
            {
                if (!queue.TryDequeue(out var item))
                {
                    searching = searching || queue.TryStartSearching();

                    if (!(searching && queue.TrySpinDequeue(SpinTicks, this, out item)))
                    {
                        if (searching)
                        {
                            queue.StopSearching();
                            searching = false;
                        }

                        // Latched and nothing left: stopped, or done draining
                        if (_latched) return;

                        // Register as parked BEFORE the last look, so a write that lands after the look sees this
                        // reader and wakes it, and a write that landed before it is found by the look
                        queue.Park();
                        if (queue.TryDequeue(out item))
                        {
                            queue.Unpark();
                        }
                        else
                        {
                            await queue.WaitAsync(_cancellation.Token);
                            searching = true;
                            continue;
                        }
                    }
                }

                if (searching)
                {
                    // Found work while searching: hand the search to a parked reader before running the item, as
                    // the thread pool does, so the next write finds someone looking instead of waking one itself
                    queue.HandOffSearch();
                    searching = false;
                }
                else
                {
                    // More waiting than this reader can take: get another reader going, from here rather than from
                    // the writer
                    queue.WakeIfBacklogged();
                }

                if (!await executeAsync(item)) return;
            }
        }
        catch (OperationCanceledException)
        {
            // Normal block shutdown
        }
        catch (ObjectDisposedException)
        {
            // The block itself was disposed out from under the consumer loop
        }
        catch (Exception e)
        {
            // The consumer loop died on something other than shutdown. The old behavior was to
            // exit permanently while Post/PostAsync kept accepting items that would never be
            // processed (jasperfx#506) -- instead, fault the block so producers find out
            fault(e);
        }
    }

    private void fault(Exception failure)
    {
        if (Interlocked.CompareExchange(ref _failure, failure, null) != null) return;

        _latched = true;

        // Completing the channel with the failure releases any producer currently block-waiting
        // for capacity in Post/PostAsync with a ChannelClosedException instead of hanging forever
        // against a consumer that will never drain the channel
        _channel.Writer.TryComplete(failure);
        _queue?.WakeAll();

        try
        {
            _onError(default!, failure);
        }
        catch (Exception)
        {
            // The error callback already proved unreliable; there is nothing else to do with this
        }
    }

    private void assertNotFaulted()
    {
        if (_failure != null)
        {
            throw new InvalidOperationException(
                $"This Block<{typeof(T).Name}> has faulted and can no longer accept items. See the inner exception for the terminal failure.",
                _failure);
        }
    }

    public override void Post(T item) => TryPost(item);

    /// <summary>
    /// True once <see cref="WaitForCompletionAsync"/> has started draining this block (jasperfx#1540)
    /// </summary>
    internal bool IsDraining => Volatile.Read(ref _draining) == 1;

    /// <summary>
    /// <see cref="Post"/>, saying whether the block took the item. False when the block was completed, and the
    /// item dropped as <see cref="Post"/> drops it quietly (jasperfx#1540)
    /// </summary>
    internal bool TryPost(T item)
    {
        assertNotFaulted();

        if (_latched) return false;

        Interlocked.Increment(ref _count);

        if (_queue != null)
        {
            _queue.Enqueue(item);
            return true;
        }

        if (_channel.Writer.TryWrite(item))
        {
            return true;
        }

        // The channel is bounded and currently full. Rather than silently dropping the item (the old
        // behavior that lost messages once >10k were queued, GH-3287), block-wait for capacity. This is
        // safe as long as Post() is not called from within this same Block's own processing action on a
        // saturated channel -- blocks that re-enqueue onto themselves must use the Unbounded capacity.
        try
        {
            _channel.Writer.WriteAsync(item, _cancellation.Token).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch (Exception e)
        {
            Interlocked.Decrement(ref _count);

            // A producer released from the blocking write by a fault must observe the fault, not a
            // swallowed error callback (jasperfx#506)
            assertNotFaulted();

            // jasperfx#1231: Complete() landed after the _latched check above. Same as posting after Complete()
            if (completedWhileWriting(e)) return false;

            try
            {
                _onError(item, e);
            }
            catch (Exception)
            {
                Trace.WriteLine($"Was not able to write {item} to the queue synchronously!");
            }

            return false;
        }
    }

    public override async ValueTask PostAsync(T item)
    {
        assertNotFaulted();

        if (_latched) return;

        Interlocked.Increment(ref _count);

        if (_queue != null)
        {
            _queue.Enqueue(item);
            return;
        }

        try
        {
            await _channel.Writer.WriteAsync(item, _cancellation.Token);
        }
        catch (Exception e)
        {
            // A failed write (closed/faulted channel, shutdown cancellation) never enqueued the item,
            // so it must not be counted — a leaked increment permanently inflates Count, which
            // consumers read as "work still pending" (e.g. a back-pressured listener deciding whether
            // it may resume). The sync Post() has always decremented on failure; this is its async twin.
            Interlocked.Decrement(ref _count);

            // jasperfx#1231: Complete() landed after the _latched check above, while this write was in flight or
            // waiting for room. A post after Complete() is dropped quietly, so a post that only lost the race to it
            // is too. It used to throw "The channel has been closed" at a producer that was shutting down anyway.
            if (completedWhileWriting(e)) return;

            throw;
        }
    }

    // Completed by Complete(), not faulted: a fault completes the channel too, but sets _failure first
    private bool completedWhileWriting(Exception e)
        => e is ChannelClosedException && Volatile.Read(ref _latched) && Volatile.Read(ref _failure) == null;

    /// <summary>
    /// The number of items posted to this block whose processing has not yet finished — both the ones
    /// still buffered in the channel AND the ones currently in flight inside the action. The increment
    /// happens in Post/PostAsync before the write and the decrement in the consumer loop's finally,
    /// after the action returns, so a caller that observes this from within the action (or from a
    /// continuation the action itself scheduled) still sees that item counted. That is the point:
    /// consumers read this as "work not yet finished", and dropping the in-flight item would let
    /// <see cref="WaitForCompletionAsync"/> report a block as drained while an action was still running.
    /// </summary>
    public override uint Count => _count;

    public override ValueTask DisposeAsync()
    {
        _cancellation.SafeDispose();

        foreach (var task in _tasks)
        {
            task.SafeDispose();   
        }

        return new ValueTask();
    }

    public override void Complete()
    {
        if (_latched) return;
        
        _latched = true;

        _channel.Writer.TryComplete();

        // Parked readers wake, see the latch and stop, as readers of a completed channel do -- or, while
        // WaitForCompletionAsync drains the block, take what is left (jasperfx#1539)
        _queue?.WakeAll();
    }

    /// <summary>
    /// How an unbounded block with several readers hands items to them (wolverine#6183). A channel hands every write
    /// to a parked reader when there is one, so a fast publisher feeding fast readers woke a reader through the
    /// thread pool on every item, on its own thread. Here, as in the thread pool's own dispatch, at most one reader at
    /// a time is "searching": spinning briefly on the queue before it parks, or woken and on its way. A write wakes a
    /// parked reader only when nobody is searching, and a reader that takes an item while more are waiting wakes the
    /// next, so a burst from one publisher costs the publisher at most one wake and the readers pass the rest along.
    /// </summary>
    private sealed class WorkQueue
    {
        private readonly ConcurrentQueue<T> _items = new();
        private readonly SemaphoreSlim _signal = new(0);
        private readonly int _readers;

        // Readers registered as parked that no wake has claimed yet
        private int _parked;

        // 1 while a reader is looking for work, or a wake is on its way to one
        private int _searching;

        public WorkQueue(int readers)
        {
            _readers = readers;
        }

        public bool TryDequeue(out T item) => _items.TryDequeue(out item!);

        public void Enqueue(T item)
        {
            _items.Enqueue(item);
            wakeOne();
        }

        public void WakeIfBacklogged()
        {
            if (!_items.IsEmpty)
            {
                wakeOne();
            }
        }

        public bool TryStartSearching()
            => Volatile.Read(ref _searching) == 0 && Interlocked.CompareExchange(ref _searching, 1, 0) == 0;

        public void StopSearching() => Interlocked.Exchange(ref _searching, 0);

        public void HandOffSearch()
        {
            if (tryClaimParked())
            {
                // The woken reader inherits the search
                _signal.Release();
                return;
            }

            Interlocked.Exchange(ref _searching, 0);
            WakeIfBacklogged();
        }

        public bool TrySpinDequeue(long spinTicks, Block<T> block, out T item)
        {
            item = default!;
            if (spinTicks <= 0) return false;

            var until = Stopwatch.GetTimestamp() + spinTicks;
            do
            {
                Thread.SpinWait(16);
                if (_items.TryDequeue(out item!)) return true;
                if (Volatile.Read(ref block._latched) || block._cancellation.IsCancellationRequested) return false;
            } while (Stopwatch.GetTimestamp() < until);

            return false;
        }

        public void Park() => Interlocked.Increment(ref _parked);

        // A parked reader that found an item on its last look takes its registration back. When a wake already
        // claimed it, the wake's release is left for the next reader to park, which takes it at once and searches
        public void Unpark() => tryClaimParked();

        public Task WaitAsync(CancellationToken token) => _signal.WaitAsync(token);

        public void WakeAll() => _signal.Release(_readers);

        private void wakeOne()
        {
            while (true)
            {
                // Someone is looking already, or a wake is on its way: they take the item and pass the rest along
                if (Volatile.Read(ref _searching) != 0) return;

                // Every reader is busy and comes back to the queue when it finishes
                if (Volatile.Read(ref _parked) == 0) return;

                if (Interlocked.CompareExchange(ref _searching, 1, 0) != 0) return;

                if (tryClaimParked())
                {
                    // The woken reader inherits the search
                    _signal.Release();
                    return;
                }

                // The parked readers took work on their last look before parking. Let go of the search, and look
                // again: a write that saw the search held in the meantime did not wake anyone
                Interlocked.Exchange(ref _searching, 0);
                if (_items.IsEmpty) return;
            }
        }

        private bool tryClaimParked()
        {
            var parked = Volatile.Read(ref _parked);
            while (parked > 0)
            {
                var seen = Interlocked.CompareExchange(ref _parked, parked - 1, parked);
                if (seen == parked) return true;
                parked = seen;
            }

            return false;
        }
    }
}