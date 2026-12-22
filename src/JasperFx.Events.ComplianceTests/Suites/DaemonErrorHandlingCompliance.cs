using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Daemon error handling fixtures

public record PolicyTicked;

public record PolicyPoisoned;

/// <summary>Counts its ticks, and throws on a <see cref="PolicyPoisoned" /> every time it meets one.</summary>
public partial class PolicyTally
{
    public Guid Id { get; set; }
    public int Ticks { get; set; }

    public void Apply(PolicyTicked e) => Ticks++;

    public void Apply(PolicyPoisoned e) => throw new InvalidOperationException("This event cannot be applied.");
}

#endregion

/// <summary>
/// jasperfx#1482: what the async daemon does with a failing event under the <c>Pause</c> and <c>Skip</c> error
/// policies, observed through the shared surface: the shard's published <see cref="ShardState" /> and its
/// <see cref="ShardFailure" />, the committed progression and the dead letters.
/// </summary>
/// <remarks>
/// <para>
/// Ported from the copies the stores keep:
/// </para>
/// <list type="bullet">
/// <item>the paused apply error from Fisher's <c>extended_progression_tracking.a_paused_shard_records_its_status_reason_and_failure</c>
/// and Marten's <c>Bug_5048_shard_failure_progression_columns.persists_the_classified_failure_on_a_paused_shard</c>
/// (and Polecat's same-named copy): the failure names its category and the failing event, and the committed
/// progress stays where the last good batch left it. The stores read their own progression columns for this; the
/// suite reads the same facts off the published state;</item>
/// <item>the paused unreadable event from Marten's <c>Bug_5048...a_projection_paused_by_a_corrupted_event_body_reports_the_serialization_failure</c>,
/// Polecat's <c>event_loader_resiliency_tests.serialization_errors_throw_when_not_skipped</c> and Fisher's
/// <c>daemon_event_loading.a_bad_body_refuses_by_name_when_the_policy_is_off</c>;</item>
/// <item>the skipped unreadable event from Polecat's <c>skip_serialization_errors_skips_corrupted_json</c> and Fisher's
/// <c>a_bad_body_is_quarantined_and_the_page_carries_on</c>: dead-lettered, and the shard carries on.</item>
/// </list>
/// <para>
/// Polecat and Fisher test the serialization facts on their event loaders directly, which have no shared surface; the
/// suite runs them through the daemon, which is what the loader is for. The <c>Park</c> policy is
/// <see cref="ParkedIdentityCompliance{TFixture,TOperations,TQuerySession}" />'s, and an apply error under <c>Skip</c>
/// is <see cref="DeadLetterCompliance{TFixture,TOperations,TQuerySession}" />'s.
/// </para>
/// </remarks>
public abstract class DaemonErrorHandlingCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_daemon_errors";
        config.AddEventType<PolicyTicked>();
        config.AddEventType<PolicyPoisoned>();
        config.Snapshot<PolicyTally>(SnapshotLifecycle.Async);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");
    }

    private void SkipUnlessUnreadableEventsSupported()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsUnreadableEvents,
            "This event store's fixture cannot make a stored event unreadable");
    }

    private ShardName theShard => EventStore.RegisteredShardNames().Single();

    private void policies(ProjectionErrorAction apply, ProjectionErrorAction serialization)
    {
        Store.ContinuousErrors.ApplyErrors = apply;
        Store.ContinuousErrors.SerializationErrors = serialization;
    }

    private async Task<Guid> startAsync(params object[] events)
    {
        var id = Guid.NewGuid();

        await using var session = OpenSession();
        EventsFor(session).StartStream<PolicyTally>(id, events);
        await SaveChangesAsync(session);

        return id;
    }

    private async Task appendAsync(Guid id, params object[] events)
    {
        await using var session = OpenSession();
        EventsFor(session).Append(id, events);
        await SaveChangesAsync(session);
    }

    private async Task<IReadOnlyList<IEvent>> streamAsync(Guid id)
    {
        await using var session = OpenSession();
        return await EventsFor(session).FetchStreamAsync(id, token: Cancellation);
    }

    private async Task<PolicyTally?> tallyAsync(Guid id)
    {
        await using var session = OpenSession();
        return await LoadDocumentAsync<PolicyTally>(session, id);
    }

    private async Task<long> committedAsync()
    {
        long committed = 0;
        foreach (var database in await EventStore.AllDatabases())
        {
            var row = (await database.AllProjectionProgress(Cancellation))
                .FirstOrDefault(x => x.ShardName == theShard.Identity);
            if (row != null) committed = Math.Max(committed, row.Sequence);
        }

        return committed;
    }

    private async Task<IReadOnlyList<DeadLetterEvent>> deadLettersAsync()
    {
        var all = new List<DeadLetterEvent>();
        foreach (var database in await EventStore.AllDatabases())
        {
            all.AddRange(await database.QueryDeadLetterEventsAsync(theShard, null, 0, 100, Cancellation));
        }

        return all;
    }

    private static bool isPaused(ShardState state) => state.Action == ShardAction.Paused && state.Failure != null;

    /// <summary>
    /// Under the <c>Pause</c> policy an event the projection cannot apply pauses the shard. The published failure
    /// says why (<see cref="ShardFailureCategory.ApplyEvent" />, not transient) and names the failing event, nothing
    /// is dead-lettered, and the committed progress stays where the last good batch left it.
    /// </summary>
    [Fact]
    public async Task an_apply_error_under_the_pause_policy_pauses_the_shard_naming_the_failing_event()
    {
        SkipUnlessSupported();
        policies(ProjectionErrorAction.Pause, ProjectionErrorAction.Pause);

        var id = await startAsync(new PolicyTicked());

        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        var committedBefore = await committedAsync();
        committedBefore.ShouldBeGreaterThan(0);

        await appendAsync(id, new PolicyPoisoned());
        var poisoned = (await streamAsync(id)).Last().Sequence;

        var state = await daemon.Tracker.WaitForShardCondition(isPaused, "a shard paused with a failure", _timeout);

        var failure = state.Failure.ShouldNotBeNull();
        failure.Category.ShouldBe(ShardFailureCategory.ApplyEvent);
        failure.IsTransient.ShouldBeFalse();
        var failing = failure.Event.ShouldNotBeNull();
        failing.Sequence.ShouldBe(poisoned);
        failing.EventTypeName.ShouldBe(EventTypeNameFor<PolicyPoisoned>());

        // The failing event moved nothing
        (await committedAsync()).ShouldBe(committedBefore);
        (await tallyAsync(id)).ShouldNotBeNull().Ticks.ShouldBe(1);
        (await deadLettersAsync()).ShouldBeEmpty();
    }

    /// <summary>
    /// Under the <c>Pause</c> policy for serialization errors, an event whose stored body cannot be read pauses the
    /// shard as <see cref="ShardFailureCategory.EventSerialization" />, naming the event, and is not dead-lettered:
    /// the shard will meet it again.
    /// </summary>
    [Fact]
    public async Task an_unreadable_event_under_the_pause_policy_pauses_the_shard_as_a_serialization_failure()
    {
        SkipUnlessUnreadableEventsSupported();
        policies(ProjectionErrorAction.Pause, ProjectionErrorAction.Pause);

        var id = await startAsync(new PolicyTicked(), new PolicyTicked());
        var unreadable = (await streamAsync(id)).Last().Sequence;
        await theFixture.MakeEventUnreadableAsync(unreadable);

        var daemon = await StartDaemonAsync();
        var state = await daemon.Tracker.WaitForShardCondition(isPaused, "a shard paused with a failure", _timeout);

        var failure = state.Failure.ShouldNotBeNull();
        failure.Category.ShouldBe(ShardFailureCategory.EventSerialization);
        var failing = failure.Event.ShouldNotBeNull();
        failing.Sequence.ShouldBe(unreadable);
        failing.EventTypeName.ShouldBe(EventTypeNameFor<PolicyTicked>());

        (await committedAsync()).ShouldBeLessThan(unreadable);
        (await deadLettersAsync()).ShouldBeEmpty();
    }

    /// <summary>
    /// Under the <c>Skip</c> policy for serialization errors, an event whose stored body cannot be read is
    /// dead-lettered as the store's deserialization failure, and the shard carries on past it: the events either side
    /// of it are applied and nothing pauses.
    /// </summary>
    [Fact]
    public async Task an_unreadable_event_under_the_skip_policy_is_dead_lettered_and_the_shard_carries_on()
    {
        SkipUnlessUnreadableEventsSupported();
        policies(ProjectionErrorAction.Pause, ProjectionErrorAction.Skip);

        var id = await startAsync(new PolicyTicked(), new PolicyTicked(), new PolicyTicked());
        var unreadable = (await streamAsync(id))[1].Sequence;
        await theFixture.MakeEventUnreadableAsync(unreadable);

        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        (await tallyAsync(id)).ShouldNotBeNull().Ticks.ShouldBe(2);
        daemon.Tracker.CurrentStates().Where(x => x.Action == ShardAction.Paused).ShouldBeEmpty();

        var letter = (await deadLettersAsync()).ShouldHaveSingleItem();
        letter.EventSequence.ShouldBe(unreadable);
        letter.ExceptionType.ShouldContain(theFixture.ExceptionTypeFor(ComplianceExceptionKind.EventDeserializationFailure).Name);
    }
}
