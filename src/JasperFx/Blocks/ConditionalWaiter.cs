namespace JasperFx.Blocks;

public sealed class ConditionalWaiter<TObservedEvent, TSpecificEvent> : IObserver<TObservedEvent>
    where TSpecificEvent : TObservedEvent
{
    // Stands in for the subscription once the wait has ended, so a subscription that arrives after that is disposed
    private static readonly IDisposable Ended = new EndedSubscription();

    private readonly TaskCompletionSource<TSpecificEvent> _completion;
    private readonly Func<TSpecificEvent, bool> _match;
    private readonly CancellationTokenSource _timeout;
    private IDisposable? _subscription;

    // 1 once a match, an error or the timeout has claimed the outcome
    private int _ended;

    public ConditionalWaiter(Func<TSpecificEvent, bool> match, IObservable<TObservedEvent> parent, TimeSpan timeout)
    {
        _match = match;
        _completion = new TaskCompletionSource<TSpecificEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        _timeout = new CancellationTokenSource(timeout);
        _timeout.Token.Register(static state => ((ConditionalWaiter<TObservedEvent, TSpecificEvent>)state!).timedOut(),
            this);

        // jasperfx#1541: the observable can publish before Subscribe returns, from another thread, and the wait may
        // already be over by then
        var subscription = parent.Subscribe(this);
        if (Interlocked.CompareExchange(ref _subscription, subscription, null) != null)
        {
            subscription.Dispose();
        }
    }

    public Task<TSpecificEvent> Completion => _completion.Task;

    public void OnCompleted()
    {
        // nothing
    }

    // Each outcome claims the wait, lets go of the subscription and only then completes the task. Completing first let
    // a caller awaiting Completion run, on another thread, while the waiter was still subscribed.

    public void OnError(Exception error)
    {
        if (tryEnd())
        {
            try { end(); }
            finally { _completion.SetException(error); }
        }
    }

    public void OnNext(TObservedEvent value)
    {
        // jasperfx#1541: an event can still arrive after the wait timed out
        if (value is TSpecificEvent e && Volatile.Read(ref _ended) == 0 && _match(e) && tryEnd())
        {
            try { end(); }
            finally { _completion.SetResult(e); }
        }
    }

    private void timedOut()
    {
        // jasperfx#1541: a waiter whose time was up stayed subscribed for the life of the observable. Not end(): this
        // runs inside the token source's own callback, and its timer is spent already
        if (tryEnd())
        {
            try { unsubscribe(); }
            finally { _completion.SetException(new TimeoutException("Did not reach the expected state or message in time")); }
        }
    }

    private bool tryEnd() => Interlocked.Exchange(ref _ended, 1) == 0;

    private void end()
    {
        unsubscribe();
        _timeout.Dispose();
    }

    private void unsubscribe()
    {
        var subscription = Interlocked.Exchange(ref _subscription, Ended);
        if (subscription != null && !ReferenceEquals(subscription, Ended))
        {
            subscription.Dispose();
        }
    }

    private sealed class EndedSubscription : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
