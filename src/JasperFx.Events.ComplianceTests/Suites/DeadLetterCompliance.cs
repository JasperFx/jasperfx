using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Dead letter events and aggregate

public record ReactorStarted(string Name);

public record ReactorPulsed(int Output);

/// <summary>
/// Applying this event always throws. It is the whole mechanism of this suite: a poison event in an
/// otherwise ordinary stream, so the error path can be exercised without any store-specific hook.
/// </summary>
public record ReactorFaulted(string Reason);

public partial class ComplianceReactor
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Output { get; set; }

    public static ComplianceReactor Create(ReactorStarted e) => new() { Name = e.Name };

    public void Apply(ReactorPulsed e) => Output += e.Output;

    public void Apply(ReactorFaulted e)
        => throw new InvalidOperationException($"Reactor fault: {e.Reason}");
}

/// <summary>
/// jasperfx#1579: counts what it applied, and raises one event for every page of a stream it folded, so an event that
/// was applied twice or a side effect that happened twice shows as a wrong number.
/// </summary>
/// <remarks>
/// Built on the <c>ComplianceWatchtowerProjectionBase</c> alias every consumer already declares, over the events of
/// <see cref="IdentityRebuildCounterProjection" />.
/// </remarks>
public partial class SkippingCounterProjection : ComplianceWatchtowerProjectionBase
{
    public const string ProjectionName = "SkippingCounter";

    public SkippingCounterProjection()
    {
        Name = ProjectionName;
    }

    public void Apply(IEvent<CounterTicked> @event, ComplianceWatchtower tower)
    {
        tower.Ticks++;
        tower.TickSequences.Add(@event.Sequence);
    }

    public void Apply(CounterPoisoned _, ComplianceWatchtower tower)
        => throw new InvalidOperationException("This event cannot be applied.");

    public override ValueTask RaiseSideEffects(ComplianceOperations operations,
        IEventSlice<ComplianceWatchtower> slice)
    {
        if (slice.Snapshot != null && slice.Events().Any(x => x.Data is CounterTicked))
        {
            slice.AppendEvent(new CounterNoted("ticked"));
        }

        return new ValueTask();
    }
}

#endregion

/// <summary>
/// The projection error path — what happens to an async projection when applying an event throws,
/// and what the store records about it.
/// </summary>
/// <remarks>
/// <para>
/// Two behaviours are worth pinning across stores and neither is obvious. First, that a skip policy
/// actually <em>skips</em>: the shard survives the poison event and keeps projecting the events
/// after it, rather than stopping or silently dropping the rest of the stream. Second, that the
/// skipped event is <em>recorded</em> rather than lost — a dead letter row a human or a monitoring
/// tool can find, carrying enough to identify the event and the failure.
/// </para>
/// <para>
/// The error policy is reached through <c>IEventStore&lt;TOperations, TQuerySession&gt;.ContinuousErrors</c>,
/// and the dead letters through <c>IEventStore.AllDatabases()</c> →
/// <c>IEventDatabase.QueryDeadLetterEventsAsync</c>. Both are already shared, so this suite needs no
/// seam addition — the reason it moved out of the "needs a seam" group (marten#5149). The cast from
/// the fixture's non-generic <see cref="IEventStore"/> to the closed generic is safe because this
/// suite is generic over the same pair the store closes over.
/// </para>
/// <para>
/// Deliberately not asserted: the stop-on-error policy. Whether a shard pauses, stops, or faults —
/// and how a caller observes that — is expressed differently enough between the products that
/// encoding one shape here would pin an implementation rather than a promise. The skip path is the
/// one both products document.
/// </para>
/// </remarks>
public abstract class DeadLetterCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_dead_letters";
        config.Snapshot<ComplianceReactor>(SnapshotLifecycle.Async);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private void SkipUnlessDaemonIsSupported()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");
    }

    /// <summary>
    /// Turn on skip-and-record for apply errors, through the shared error-handling options.
    /// </summary>
    private void skipApplyErrors()
    {
        var store = (IEventStore<TOperations, TQuerySession>)theFixture.EventStore;
        store.ContinuousErrors.SkipApplyErrors = true;
    }

    private async Task<Guid> aFaultingReactorAsync()
    {
        var streamId = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream<ComplianceReactor>(streamId,
            new ReactorStarted("Alpha"),
            new ReactorPulsed(10),
            new ReactorFaulted("coolant"),
            new ReactorPulsed(5));
        await SaveChangesAsync(session);

        return streamId;
    }

    private async Task<DeadLetterEvent[]> deadLettersAsync()
    {
        var databases = await theFixture.EventStore.AllDatabases();

        // Compose rather than a constructor: jasperfx#419 made it the single path for building a
        // shard identity, and the products only agree on the grammar it produces.
        var shard = ShardName.Compose(nameof(ComplianceReactor));

        var all = new System.Collections.Generic.List<DeadLetterEvent>();
        foreach (var database in databases)
        {
            var rows = await database
                .QueryDeadLetterEventsAsync(shard, null, 0, 100, Cancellation);
            all.AddRange(rows);
        }

        return all.ToArray();
    }

    [Fact]
    public async Task the_shard_survives_a_poison_event_and_keeps_going()
    {
        SkipUnlessDaemonIsSupported();

        skipApplyErrors();
        var streamId = await aFaultingReactorAsync();

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        await using var query = OpenSession();
        var reactor = await LoadDocumentAsync<ComplianceReactor>(query, streamId);

        reactor.ShouldNotBeNull();
        reactor.Name.ShouldBe("Alpha");

        // 10 before the fault and 5 after it: the poison event was skipped, not the rest of the
        // stream. A store that stopped at the fault would report 10.
        reactor.Output.ShouldBe(15);
    }

    [Fact]
    public async Task the_skipped_event_is_recorded_as_a_dead_letter()
    {
        SkipUnlessDaemonIsSupported();

        skipApplyErrors();
        await aFaultingReactorAsync();

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        var deadLetters = await deadLettersAsync();

        deadLetters.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task the_dead_letter_row_identifies_the_projection_and_the_failure()
    {
        SkipUnlessDaemonIsSupported();

        skipApplyErrors();
        await aFaultingReactorAsync();

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        var deadLetter = (await deadLettersAsync()).First();

        deadLetter.ProjectionName.ShouldBe(nameof(ComplianceReactor));

        // Enough to find the offending event again, and enough to say what went wrong.
        deadLetter.EventSequence.ShouldBeGreaterThan(0);
        deadLetter.ExceptionMessage.ShouldNotBeNullOrEmpty();

        // ExceptionType names the INNER exception -- the one the projection actually threw -- while
        // ExceptionMessage carries the wrapping ApplyEventException's own message, which is composed
        // by the daemon and is not the place to look for the original reason. Asserting the inner
        // type rather than searching the message is what the shared ctor actually promises
        // (DeadLetterEvent.cs: ExceptionType = ex.InnerException?.GetType().NameInCode()).
        deadLetter.ExceptionType.ShouldBe(nameof(InvalidOperationException));
    }

    [Fact]
    public async Task a_stream_with_no_faults_produces_no_dead_letters()
    {
        SkipUnlessDaemonIsSupported();

        skipApplyErrors();

        var streamId = Guid.NewGuid();
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceReactor>(streamId,
                new ReactorStarted("Beta"), new ReactorPulsed(7));
            await SaveChangesAsync(session);
        }

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        (await deadLettersAsync()).ShouldBeEmpty();

        await using var query = OpenSession();
        var reactor = await LoadDocumentAsync<ComplianceReactor>(query, streamId);
        reactor.ShouldNotBeNull();
        reactor.Output.ShouldBe(7);
    }

    [Fact]
    public async Task one_faulting_stream_does_not_stop_another_stream_from_projecting()
    {
        SkipUnlessDaemonIsSupported();

        skipApplyErrors();

        await aFaultingReactorAsync();

        var healthyId = Guid.NewGuid();
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ComplianceReactor>(healthyId,
                new ReactorStarted("Gamma"), new ReactorPulsed(42));
            await SaveChangesAsync(session);
        }

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        await using var query = OpenSession();
        var healthy = await LoadDocumentAsync<ComplianceReactor>(query, healthyId);

        healthy.ShouldNotBeNull();
        healthy.Output.ShouldBe(42);
    }

    private static void configureCounter(ComplianceStoreConfig config, string schemaName)
    {
        config.SchemaName = schemaName;
        config.AddEventType<CounterTicked>();
        config.AddEventType<CounterPoisoned>();
        config.AddEventType<CounterNoted>();
    }

    private static SkippingCounterProjection counter(int cacheLimit)
    {
        var projection = new SkippingCounterProjection();
        projection.Options.CacheLimitPerTenant = cacheLimit;
        return projection;
    }

    private static readonly Action<ComplianceStoreConfig> _cachedConfiguration = config =>
    {
        configureCounter(config, "compliance_dead_letters_cached");
        config.AddProjection(counter(1000), ProjectionLifecycle.Async);
    };

    private static readonly Action<ComplianceStoreConfig> _cachedMemberConfiguration = config =>
    {
        configureCounter(config, "compliance_dead_letters_member");
        config.AddCompositeProjection("SkippingComposite", composite => composite.Add(counter(1000), 1));
    };

    private static readonly Action<ComplianceStoreConfig> _uncachedMemberConfiguration = config =>
    {
        configureCounter(config, "compliance_dead_letters_uncached");
        config.AddCompositeProjection("SkippingComposite", composite => composite.Add(counter(0), 1));
    };

    /// <summary>
    /// jasperfx#1579: skipping a failing event builds its page again. The other streams of that page must come out of it
    /// with every event applied once and every side effect raised once, whatever the build that failed left behind in the
    /// projection's aggregate cache or in the batch.
    /// </summary>
    [Fact]
    public async Task skipping_an_event_applies_the_other_events_of_its_page_once()
    {
        SkipUnlessDaemonIsSupported();
        await theOtherStreamsAreAppliedOnceAsync(_cachedConfiguration);
    }

    /// <summary>
    /// The same for a member of a composite, which fills its cache while it builds, and whose batch is every member's.
    /// </summary>
    [Fact]
    public async Task skipping_an_event_in_a_composite_member_applies_the_other_events_of_its_page_once()
    {
        SkipUnlessDaemonIsSupported();
        skipUnlessCompositesTakeProjections();
        await theOtherStreamsAreAppliedOnceAsync(_cachedMemberConfiguration);
    }

    /// <summary>
    /// The same for a member that keeps no cache: its documents are loaded again, but the batch is still shared.
    /// </summary>
    [Fact]
    public async Task skipping_an_event_in_a_composite_member_without_a_cache_applies_the_other_events_once()
    {
        SkipUnlessDaemonIsSupported();
        skipUnlessCompositesTakeProjections();
        await theOtherStreamsAreAppliedOnceAsync(_uncachedMemberConfiguration);
    }

    private void skipUnlessCompositesTakeProjections()
    {
        Assert.SkipUnless(theFixture.SupportsAddingProjectionsToComposites,
            "This event store's compliance composite builder does not implement Add(ProjectionBase, int)");
    }

    private async Task theOtherStreamsAreAppliedOnceAsync(Action<ComplianceStoreConfig> configuration)
    {
        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
        skipApplyErrors();

        var streams = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        await using (var session = OpenSession())
        {
            foreach (var stream in streams)
            {
                EventsFor(session).StartStream<ComplianceWatchtower>(stream, new CounterTicked());
            }

            await SaveChangesAsync(session);
        }

        // A composite that starts with events already there replays them with its side effects off. The page that fails
        // comes after that, with a document for every stream and side effects on.
        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        var notedBefore = await notedAsync(streams);

        await using (var session = OpenSession())
        {
            EventsFor(session).Append(streams[0], new CounterPoisoned());
            EventsFor(session).Append(streams[1], new CounterTicked());
            EventsFor(session).Append(streams[2], new CounterTicked());
            await SaveChangesAsync(session);
        }

        await WaitForNonStaleProjectionDataAsync(_timeout);

        (await ticksAsync(streams)).ShouldBe([1, 2, 2]);
        var noted = await notedAsync(streams);
        noted.Zip(notedBefore, (after, before) => after - before).ShouldBe([0, 1, 1]);

        // And the next page doesn't go on from what the failed build left
        await using (var session = OpenSession())
        {
            foreach (var stream in streams) EventsFor(session).Append(stream, new CounterTicked());
            await SaveChangesAsync(session);
        }

        await WaitForNonStaleProjectionDataAsync(_timeout);
        (await ticksAsync(streams)).ShouldBe([2, 3, 3]);
    }

    private async Task<int[]> ticksAsync(Guid[] streams)
    {
        await using var query = OpenSession();

        var ticks = new int[streams.Length];
        for (var i = 0; i < streams.Length; i++)
        {
            var tower = await LoadDocumentAsync<ComplianceWatchtower>(query, streams[i]);
            ticks[i] = tower.ShouldNotBeNull().Ticks;
            tower.TickSequences.Distinct().Count().ShouldBe(ticks[i]);
        }

        return ticks;
    }

    private async Task<int[]> notedAsync(Guid[] streams)
    {
        await using var query = OpenSession();

        var noted = new int[streams.Length];
        for (var i = 0; i < streams.Length; i++)
        {
            var events = await EventsFor(query).FetchStreamAsync(streams[i], token: Cancellation);
            noted[i] = events.Count(x => x.Data is CounterNoted);
        }

        return noted;
    }

    [Fact]
    public async Task skip_apply_errors_is_readable_back_off_the_shared_options()
    {
        // Not a daemon test -- it pins that the error-handling options a caller sets are the same
        // live object the store consults, rather than a copy handed out per read. If this ever
        // returns a snapshot the two tests above would silently stop configuring anything.
        var store = (IEventStore<TOperations, TQuerySession>)theFixture.EventStore;

        store.ContinuousErrors.SkipApplyErrors = true;
        store.ContinuousErrors.SkipApplyErrors.ShouldBeTrue();

        store.ContinuousErrors.SkipApplyErrors = false;
        store.ContinuousErrors.SkipApplyErrors.ShouldBeFalse();
    }
}
