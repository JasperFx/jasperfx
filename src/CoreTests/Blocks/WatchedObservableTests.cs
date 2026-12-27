using JasperFx.Blocks;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace CoreTests.Blocks;

// jasperfx#1541: Subscribe and unsubscribe were a read, a change and a write of the listener list with no lock, so of
// two at once one could be lost. A ConditionalWaiter whose time was up stayed subscribed for the observable's life.
public class WatchedObservableTests
{
    private sealed class CountingObserver : IObserver<int>
    {
        private int _received;
        public int Received => Volatile.Read(ref _received);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(int value) => Interlocked.Increment(ref _received);
    }

    [Fact]
    public async Task parallel_subscribes_keep_every_subscription()
    {
        for (var round = 0; round < 5; round++)
        {
            var observable = new WatchedObservable<int>(NullLogger.Instance);
            var observers = Enumerable.Range(0, 2000).Select(_ => new CountingObserver()).ToArray();

            Parallel.ForEach(observers, new ParallelOptions { MaxDegreeOfParallelism = 16 },
                observer => observable.Subscribe(observer));

            observable.Publish(1);
            await observable.DrainAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            observers.Count(x => x.Received == 1).ShouldBe(2000, $"round {round}");
        }
    }

    [Fact]
    public async Task parallel_unsubscribes_remove_every_subscription()
    {
        for (var round = 0; round < 5; round++)
        {
            var observable = new WatchedObservable<int>(NullLogger.Instance);
            var observers = Enumerable.Range(0, 2000).Select(_ => new CountingObserver()).ToArray();
            var subscriptions = observers.Select(observable.Subscribe).ToArray();

            Parallel.ForEach(subscriptions, new ParallelOptions { MaxDegreeOfParallelism = 16 }, x => x.Dispose());

            observable.Publish(1);
            await observable.DrainAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            observers.Count(x => x.Received > 0).ShouldBe(0, $"round {round}");
        }
    }
}

public class ConditionalWaiterTests
{
    private record Event(string Name);

    // Counts live subscriptions, and can publish to a new subscriber before Subscribe returns, as an observable that
    // publishes from another thread can
    private sealed class FakeObservable : IObservable<Event>
    {
        private int _subscribers;
        public int Subscribers => Volatile.Read(ref _subscribers);
        public Event? PublishDuringSubscribe { get; init; }

        // Holds up Dispose, as an observable that takes a lock to remove a subscriber can
        public TimeSpan DisposeDelay { get; init; }

        public IDisposable Subscribe(IObserver<Event> observer)
        {
            Interlocked.Increment(ref _subscribers);
            if (PublishDuringSubscribe != null) observer.OnNext(PublishDuringSubscribe);
            return new Subscription(this);
        }

        private sealed class Subscription(FakeObservable parent) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                if (parent.DisposeDelay > TimeSpan.Zero) Thread.Sleep(parent.DisposeDelay);
                Interlocked.Decrement(ref parent._subscribers);
            }
        }
    }

    [Fact]
    public async Task a_waiter_whose_time_is_up_unsubscribes()
    {
        var observable = new FakeObservable();
        var waiter = new ConditionalWaiter<Event, Event>(e => e.Name == "done", observable, TimeSpan.FromMilliseconds(50));

        await Should.ThrowAsync<TimeoutException>(waiter.Completion);

        observable.Subscribers.ShouldBe(0);
    }

    // The waiter completed its task first and unsubscribed afterward, so a caller awaiting Completion could run, on
    // another thread, while the waiter was still subscribed
    [Fact]
    public async Task a_waiter_whose_time_is_up_has_unsubscribed_by_the_time_it_reports_the_timeout()
    {
        var observable = new FakeObservable { DisposeDelay = TimeSpan.FromMilliseconds(250) };
        var waiter = new ConditionalWaiter<Event, Event>(e => e.Name == "done", observable, TimeSpan.FromMilliseconds(50));

        await Should.ThrowAsync<TimeoutException>(waiter.Completion);

        observable.Subscribers.ShouldBe(0);
    }

    [Fact]
    public async Task a_match_has_unsubscribed_by_the_time_it_reports_the_event()
    {
        var observable = new FakeObservable { DisposeDelay = TimeSpan.FromMilliseconds(250) };
        var waiter = new ConditionalWaiter<Event, Event>(e => e.Name == "done", observable, TimeSpan.FromSeconds(30));

        var match = Task.Run(() => waiter.OnNext(new Event("done")), TestContext.Current.CancellationToken);

        (await waiter.Completion.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Name
            .ShouldBe("done");
        observable.Subscribers.ShouldBe(0);

        await match;
    }

    [Fact]
    public async Task a_matching_event_after_the_timeout_does_not_throw()
    {
        var observable = new FakeObservable();
        var waiter = new ConditionalWaiter<Event, Event>(e => e.Name == "done", observable, TimeSpan.FromMilliseconds(50));

        await Should.ThrowAsync<TimeoutException>(waiter.Completion);

        // WatchedObservable logged "Failed to notify subscriber" for every one of these
        Should.NotThrow(() => waiter.OnNext(new Event("done")));
        Should.NotThrow(() => waiter.OnError(new Exception("late")));
    }

    [Fact]
    public async Task a_match_unsubscribes()
    {
        var observable = new FakeObservable();
        var waiter = new ConditionalWaiter<Event, Event>(e => e.Name == "done", observable, TimeSpan.FromSeconds(30));

        waiter.OnNext(new Event("other"));
        observable.Subscribers.ShouldBe(1);

        waiter.OnNext(new Event("done"));

        (await waiter.Completion).Name.ShouldBe("done");
        observable.Subscribers.ShouldBe(0);
    }

    [Fact]
    public async Task a_match_published_before_subscribe_returns_completes_and_unsubscribes()
    {
        var observable = new FakeObservable { PublishDuringSubscribe = new Event("done") };

        var waiter = new ConditionalWaiter<Event, Event>(e => e.Name == "done", observable, TimeSpan.FromSeconds(30));

        (await waiter.Completion.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Name
            .ShouldBe("done");
        observable.Subscribers.ShouldBe(0);
    }
}
