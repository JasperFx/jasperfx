using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Tags;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// Base class for every shared compliance suite. Owns the fixture lifecycle and forwards the seam
/// members so the [Fact] bodies read like ordinary event store tests.
/// </summary>
/// <typeparam name="TFixture">The store's concrete fixture.</typeparam>
/// <typeparam name="TOperations">The store's writable session type.</typeparam>
/// <typeparam name="TQuerySession">The store's read-only session type.</typeparam>
/// <remarks>
/// A consuming store enrolls a suite with a single empty subclass closing the three generics.
/// </remarks>
public abstract class EventStoreComplianceSuite<TFixture, TOperations, TQuerySession> : IAsyncLifetime
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    protected readonly TFixture theFixture = new();

    /// <summary>
    /// The suite's standard store configuration. Implementations MUST return the same delegate
    /// instance every time (hold it in a static field) so the fixture can skip redundant rebuilds.
    /// </summary>
    protected abstract Action<ComplianceStoreConfig> Configuration { get; }

    public virtual async ValueTask InitializeAsync()
    {
        await theFixture.InitializeAsync().ConfigureAwait(false);
        await theFixture.ConfigureAsync(Configuration).ConfigureAwait(false);
        await theFixture.CleanEventDataAsync().ConfigureAwait(false);
    }

    public virtual async ValueTask DisposeAsync()
    {
        // ⚠️ Before the fixture, and this ordering is the fix for jasperfx#790. xUnit builds a new
        // test-class instance per fact, so this runs at the END OF EVERY FACT -- but the STORE the
        // daemon runs against is cached across facts (keyed on the configuration delegate's
        // identity, which is why implementations must return the same instance). A daemon left
        // running therefore outlives the fact that started it and goes on delivering into the next
        // one, against the single subscription instance the suite shares.
        await StopDaemonAsync().ConfigureAwait(false);

        await theFixture.DisposeAsync().ConfigureAwait(false);
    }

    protected CancellationToken Cancellation => theFixture.Cancellation;

    protected TOperations OpenSession() => theFixture.OpenSession();

    protected IEventStoreOperations EventsFor(TOperations session) => theFixture.EventsFor(session);

    protected string? CorrelationIdFor(TOperations session) => theFixture.CorrelationIdFor(session);

    protected string? CausationIdFor(TOperations session) => theFixture.CausationIdFor(session);

    protected void SetCorrelationId(TOperations session, string? correlationId)
        => theFixture.SetCorrelationId(session, correlationId);

    protected void SetUserName(TOperations session, string? userName)
        => theFixture.SetUserName(session, userName);

    protected Task SaveChangesAsync(TOperations session) => theFixture.SaveChangesAsync(session, Cancellation);

    protected Task<T?> LoadDocumentAsync<T>(TQuerySession session, object id) where T : class
        => theFixture.LoadDocumentAsync<T>(session, id, Cancellation);

    protected void StoreDocument<T>(TOperations session, T document) where T : notnull
        => theFixture.StoreDocument(session, document);

    protected IEventStore EventStore => theFixture.EventStore;

    protected IComplianceBatch CreateBatch(TQuerySession session) => theFixture.CreateBatch(session);

    /// <summary>
    /// Skip a <see cref="FetchStyle.Batched" /> row on a store whose batch adapter has no aggregate fetches.
    /// </summary>
    protected void SkipUnlessSupported(FetchStyle style)
        => Assert.SkipUnless(style == FetchStyle.Direct || theFixture.SupportsBatchedAggregateFetching,
            "This event store's compliance batch does not implement the batched aggregate fetches.");

    /// <summary>
    /// <c>FetchForWriting</c>, directly or as the only item of a batch on the same session, so a fact pins
    /// both paths (jasperfx#1466).
    /// </summary>
    /// <param name="id">The stream's <see cref="Guid"/> id, or its <see cref="string"/> key on a string-keyed store.</param>
    protected async Task<IEventStream<T>> FetchForWritingAsync<T>(TOperations session, object id, FetchStyle style,
        long? expectedVersion = null) where T : class
    {
        if (style == FetchStyle.Direct)
        {
            return expectedVersion.HasValue
                ? await ComplianceStreams.FetchForWriting<T>(EventsFor(session), id, expectedVersion.Value, Cancellation)
                    .ConfigureAwait(false)
                : await ComplianceStreams.FetchForWriting<T>(EventsFor(session), id, Cancellation).ConfigureAwait(false);
        }

        var batch = CreateBatch(session);
        var pending = (id, expectedVersion) switch
        {
            (Guid g, long v) => batch.FetchForWriting<T>(g, v),
            (Guid g, null) => batch.FetchForWriting<T>(g),
            (string k, long v) => batch.FetchForWriting<T>(k, v),
            (string k, null) => batch.FetchForWriting<T>(k),
            _ => throw new ArgumentException($"A stream identity is a Guid or a string, not {id.GetType().FullName}.", nameof(id))
        };
        await batch.Execute(Cancellation).ConfigureAwait(false);

        return await pending.ConfigureAwait(false);
    }

    /// <inheritdoc cref="FetchForWritingAsync{T}" />
    protected async Task<IEventStream<T>> FetchForExclusiveWritingAsync<T>(TOperations session, object id,
        FetchStyle style) where T : class
    {
        if (style == FetchStyle.Direct)
        {
            return await ComplianceStreams.FetchForExclusiveWriting<T>(EventsFor(session), id, Cancellation)
                .ConfigureAwait(false);
        }

        var batch = CreateBatch(session);
        var pending = id is string key ? batch.FetchForExclusiveWriting<T>(key) : batch.FetchForExclusiveWriting<T>((Guid)id);
        await batch.Execute(Cancellation).ConfigureAwait(false);

        return await pending.ConfigureAwait(false);
    }

    /// <summary>
    /// <c>FetchLatest</c>, directly or as the only item of a batch on the same session.
    /// </summary>
    protected async Task<T?> FetchLatestAsync<T>(TOperations session, object id, FetchStyle style) where T : class
    {
        if (style == FetchStyle.Direct)
        {
            return await ComplianceStreams.FetchLatest<T>(EventsFor(session), id, Cancellation).ConfigureAwait(false);
        }

        var batch = CreateBatch(session);
        var pending = id is string key ? batch.FetchLatest<T>(key) : batch.FetchLatest<T>((Guid)id);
        await batch.Execute(Cancellation).ConfigureAwait(false);

        return await pending.ConfigureAwait(false);
    }

    /// <summary>
    /// The event type name the store persists for <typeparamref name="T"/>, resolved through the
    /// shared registry surface (never a store-internal generic).
    /// </summary>
    protected string EventTypeNameFor<T>() => theFixture.Registry.EventMappingFor(typeof(T)).EventTypeName;

    private IProjectionDaemon? _daemon;

    /// <summary>
    /// Start the async daemon for this fact, stopping whatever the previous fact started.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠️ <b>Stopping the previous one is the point, not tidiness</b> (jasperfx#790). Facts used to
    /// start daemons and walk away, leaving the fixture to dispose them at CLASS teardown — so a
    /// daemon from an earlier fact went on delivering and committing while a later fact ran, against
    /// the one subscription instance the whole suite shares.
    /// </para>
    /// <para>
    /// That produced a failure that looked like a store bug and was not:
    /// <c>SubscriptionCompliance.the_listener_returned_by_the_subscription_runs_after_the_commit</c>
    /// failing with <c>VisibleAtCommit should be True but was null</c>, roughly one run in a
    /// thousand tests and never in isolation. A stale daemon's commit both consumed the
    /// first-call-only probe slot and satisfied the fact's wait, so the fact asserted without its own
    /// probe ever running. <c>NaturalKeyCompliance</c> has the same hazard by construction — three
    /// facts start a daemon and immediately rebuild the very projection whose shard is running.
    /// </para>
    /// <para>
    /// A store whose <c>StopAllAsync</c> throws during teardown is swallowed deliberately: this is
    /// test hygiene between facts, and a failure here would mask the assertion the fact was making.
    /// </para>
    /// </remarks>
    protected async Task<IProjectionDaemon> StartDaemonAsync()
    {
        await StopDaemonAsync().ConfigureAwait(false);

        _daemon = await theFixture.StartDaemonAsync().ConfigureAwait(false);
        return _daemon;
    }

    /// <summary>
    /// Stop the daemon this suite started, if any. Safe to call when none was started.
    /// </summary>
    protected async Task StopDaemonAsync()
    {
        var running = _daemon;
        _daemon = null;

        if (running is null) return;

        try
        {
            await running.StopAllAsync().ConfigureAwait(false);
        }
        catch
        {
            // See the remarks on StartDaemonAsync: teardown noise must not mask a fact's assertion.
        }
    }

    /// <summary>
    /// Build and start an application host with the store registered the documented way plus its
    /// documented async daemon registration, for the projection coordinator suite. See
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.StartCoordinatorHostAsync(bool)"/>.
    /// </summary>
    protected Task<IComplianceCoordinatorHost<TOperations>> StartCoordinatorHostAsync(
        bool includeAncillaryStore = false)
        => theFixture.StartCoordinatorHostAsync(includeAncillaryStore);

    /// <summary>
    /// jasperfx#1493: start the coordinator host with <paramref name="options" />. See
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.StartCoordinatorHostAsync(ComplianceCoordinatorHostOptions)"/>.
    /// </summary>
    protected Task<IComplianceCoordinatorHost<TOperations>> StartCoordinatorHostAsync(
        ComplianceCoordinatorHostOptions options)
        => theFixture.StartCoordinatorHostAsync(options);

    protected Task WaitForNonStaleProjectionDataAsync(TimeSpan timeout)
        => theFixture.WaitForNonStaleProjectionDataAsync(timeout);

    /// <summary>
    /// jasperfx#1499: wait for the projections to catch up as <see cref="WaitForNonStaleProjectionDataAsync" /> does, and
    /// then for every running shard of <paramref name="daemon" /> to have taken in the batches that got them there.
    /// </summary>
    /// <remarks>
    /// <see cref="WaitForNonStaleProjectionDataAsync" /> reads the progression the store committed. A shard commits a
    /// batch's progression first and only then publishes what the batch changed in its own process -- the parked set,
    /// the aggregate cache -- and moves its <see cref="ISubscriptionAgent.Position" />. A fact that asks the daemon about
    /// that in-process state right after the store says it caught up, such as
    /// <see cref="IProjectionDaemon.IsIdentityParked" />, raced that window, and lost it about one run in seventy on the
    /// in-memory store. The position moves after the batch's in-process state is published, so a shard at its own stored
    /// progression has published all of it.
    /// <para>
    /// Each shard is held against its own progression and not against the highest sequence of the database. With
    /// tenant-partitioned events every tenant numbers its own events, so a tenant with fewer of them than another never
    /// gets to that sequence, and one without any stays at 0 (marten#6518).
    /// </para>
    /// </remarks>
    protected async Task WaitForTheDaemonToCatchUpAsync(IProjectionDaemon daemon, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        await WaitForNonStaleProjectionDataAsync(timeout).ConfigureAwait(false);

        // Read once for each shard: the store has caught up, so this is where the shard has to get to
        var databases = await EventStore.AllDatabases().ConfigureAwait(false);
        var stored = new Dictionary<string, long>();

        while (true)
        {
            var behind = new List<string>();
            foreach (var agent in daemon.CurrentAgents().Where(x => x.Status == AgentStatus.Running))
            {
                if (!stored.TryGetValue(agent.Name.Identity, out var target))
                {
                    // A daemon doesn't say which database it runs on, so with several this is the least it can be
                    target = long.MaxValue;
                    foreach (var database in databases)
                    {
                        target = Math.Min(target,
                            await database.ProjectionProgressFor(agent.Name, Cancellation).ConfigureAwait(false));
                    }

                    stored[agent.Name.Identity] = target;
                }

                var position = agent.Position;
                if (position < target) behind.Add($"{agent.Name.Identity} at {position} of {target}");
            }

            if (behind.Count == 0) return;

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException(
                    $"The daemon's shards did not take in what the store has committed within {timeout}: " +
                    string.Join(", ", behind));
            }

            await Task.Delay(10, Cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Every row of a flat-table projection's table. See
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.QueryTableAsync"/> for why
    /// this is deliberately predicate-free.
    /// </summary>
    protected Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryTableAsync(string tableName)
        => theFixture.QueryTableAsync(tableName, Cancellation);

    /// <summary>
    /// Assert that an operation fails with <typeparamref name="TException"/>, whether the store
    /// throws it directly or wrapped in an <see cref="AggregateException"/>.
    /// </summary>
    /// <remarks>
    /// A real cross-store divergence rather than test convenience: Marten surfaces
    /// DcbConcurrencyException straight out of SaveChangesAsync, while Polecat runs its unit of work
    /// in parallel and aggregates. The failure semantics are identical, so the suites assert the
    /// semantics and let the exception shape vary.
    /// </remarks>
    protected static Task ShouldFailWithAsync<TException>(Func<Task> action) where TException : Exception
        => ShouldFailWithAsync(typeof(TException), action);

    /// <summary>
    /// Assert that an operation fails with the exception type this store nominates for
    /// <paramref name="kind"/>, whether thrown directly or wrapped in an
    /// <see cref="AggregateException"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Used where the failure <em>category</em> is shared across every store but the exception
    /// <em>type</em> is not. The event store exceptions lifted into <c>JasperFx.Events</c> are
    /// the default answer, so a store that adopted them names nothing; a store that owns its own
    /// hierarchy overrides
    /// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.ExceptionTypeFor"/>.
    /// </para>
    /// <para>
    /// Marten is the concrete reason this is variable: its
    /// <c>all_exceptions_should_derive_from_MartenException</c> convention test forces every Marten
    /// exception onto <c>MartenException</c>, and single inheritance means a Marten type cannot
    /// also derive from the lifted JasperFx type. Owning your exception hierarchy is a legitimate
    /// store decision, so the suite asserts the behaviour and lets the store name the type.
    /// </para>
    /// <para>
    /// This is not a weakening. An exception of the nominated type is still required — "something
    /// threw" would not pass. Do not replace a <see cref="ComplianceExceptionKind"/> assertion with
    /// a hard type; that re-imposes a shared hierarchy on stores that have declined it.
    /// </para>
    /// </remarks>
    protected Task ShouldFailWithAsync(ComplianceExceptionKind kind, Func<Task> action)
        => ShouldFailWithAsync(theFixture.ExceptionTypeFor(kind), action);

    private static async Task ShouldFailWithAsync(Type expectedType, Func<Task> action)
    {
        var exception = await Should.ThrowAsync<Exception>(action).ConfigureAwait(false);

        if (expectedType.IsInstanceOfType(exception))
        {
            return;
        }

        if (exception is AggregateException aggregate &&
            aggregate.Flatten().InnerExceptions.Any(expectedType.IsInstanceOfType))
        {
            return;
        }

        throw new ShouldAssertException(
            $"Expected {expectedType.Name}, directly or aggregated, but got {exception.GetType().FullName}: {exception.Message}");
    }

    /// <summary>
    /// Convenience for the DCB suites: build an event envelope, stamp tags on it, append it and save.
    /// </summary>
    protected async Task AppendTaggedEventAsync(TOperations session, Guid streamId, object eventData,
        params object[] tags)
    {
        var events = EventsFor(session);
        var wrapped = events.BuildEvent(eventData);
        wrapped.WithTag(tags);
        events.Append(streamId, wrapped);
        await SaveChangesAsync(session).ConfigureAwait(false);
    }
}
