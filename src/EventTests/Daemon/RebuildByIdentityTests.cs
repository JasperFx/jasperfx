using System.Collections.Concurrent;
using System.Diagnostics;
using EventTests.Projections;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using RebuildHarness = EventTests.Daemon.CrossProductRebuildCapTests.RebuildHarness;

namespace EventTests.Daemon;

public record Counted(string Counter);

public class RebuiltCount
{
    public Guid Id { get; set; }
    public List<long> Sequences { get; set; } = [];
}

public class RebuiltCountProjection : SingleStreamProjection<RebuiltCount, Guid>
{
    public const string ProjectionName = "RebuiltCount";

    public RebuiltCountProjection()
    {
        Name = ProjectionName;
        IncludeType<Counted>();
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        Options.RebuildByIdentityPageSize = 2;
    }

    public override RebuiltCount? Evolve(RebuiltCount? snapshot, Guid id, IEvent e)
    {
        if (e.Data is Counted { Counter: "poison" }) throw new InvalidOperationException("This event can't be applied");

        snapshot ??= new RebuiltCount { Id = id };
        snapshot.Sequences.Add(e.Sequence);
        return snapshot;
    }
}

public class NamedCount
{
    public string Id { get; set; } = "";
    public List<long> Sequences { get; set; } = [];
}

// Its identities are in the events and not their streams, which only a scan can list
public class NamedCountProjection : JasperFxMultiStreamProjectionBase<NamedCount, string, FakeOperations, FakeSession>
{
    public NamedCountProjection()
    {
        Name = "NamedCount";
        Identity<Counted>(x => x.Counter);
    }

    public override NamedCount? Evolve(NamedCount? snapshot, string id, IEvent e)
    {
        snapshot ??= new NamedCount { Id = id };
        snapshot.Sequences.Add(e.Sequence);
        return snapshot;
    }
}

/// <summary>
/// jasperfx#1321: the parts of a rebuild by identity the in-memory store can't show, because it has one tenant and one
/// kind of source: a plan per tenant shard, the shared rebuild budget, interrupted seeding and abandoning, and
/// identities that are not streams. The real daemon runs over a substituted store and an in-memory plan and queue.
/// </summary>
public class RebuildByIdentityTests
{
    private const string Projection = RebuiltCountProjection.ProjectionName;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static ShardName shardOf(string? tenantId) => new ShardName(Projection).ForTenant(tenantId);

    private static (RebuildHarness Harness, FakeRebuildSource Source) aStore(string[] tenants,
        Action<DaemonSettings>? configure = null, Action<RebuiltCountProjection>? alter = null,
        ILogger? logger = null)
    {
        var projection = new RebuiltCountProjection { Lifecycle = ProjectionLifecycle.Async };
        alter?.Invoke(projection);
        var harness = new RebuildHarness(tenants, [], configure, gated: false, projection: projection,
            logger: logger);
        return (harness, new FakeRebuildSource(harness));
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception)));

        public IReadOnlyList<string> Messages(LogLevel level, string containing)
            => _entries.Where(x => x.Level == level && x.Message.Contains(containing)).Select(x => x.Message).ToList();

        public int Count(LogLevel level, string containing) => Messages(level, containing).Count;
    }

    // The agent of an executor that is run by itself
    private static ISubscriptionAgent anAgentFor(string projectionName, AsyncOptions options)
    {
        var agent = Substitute.For<ISubscriptionAgent>();
        agent.Name.Returns(new ShardName(projectionName));
        agent.Options.Returns(options);
        agent.Metrics.Returns(Substitute.For<ISubscriptionMetrics>());
        agent.TenantLoadGovernor.Returns((TenantLoadGovernor?)null);
        agent.TenantBatchQueue.Returns((TenantBatchQueue?)null);
        agent.BatchWriteThrottle.Returns((SemaphoreSlim?)null);
        return agent;
    }

    private static SubscriptionExecutionRequest aRebuildUpTo(long? ceiling, ErrorHandlingOptions? errors = null)
        => new(0, ShardExecutionMode.Rebuild, errors ?? new ErrorHandlingOptions(), Substitute.For<IDaemonRuntime>())
        {
            StartingHighWater = ceiling
        };

    [Fact]
    public async Task every_tenant_has_a_plan_of_its_own_up_to_its_own_mark()
    {
        var (harness, source) = aStore(["t1", "t2"]);
        await using var _ = harness;
        harness.Detector.SetTenantMark("t1", 10);
        harness.Detector.SetTenantMark("t2", 20);
        var one = source.Add("t1", 3);
        var two = source.Add("t2", 5);

        await harness.Daemon.RebuildProjectionAsync(Projection, Timeout, Cancellation);

        source.Plans[shardOf("t1").Identity].Ceiling.ShouldBe(10);
        source.Plans[shardOf("t2").Identity].Ceiling.ShouldBe(20);
        source.Plans.Values.ShouldAllBe(x => x.State == RebuildByIdentityState.Completed);
        source.Plans.Count.ShouldBe(2);
        source.DocumentsOf("t1").ShouldBe(one, ignoreOrder: true);
        source.DocumentsOf("t2").ShouldBe(two, ignoreOrder: true);

        // One batch per page, and never the progression
        source.Ranges.Count.ShouldBe(5);
        source.Ranges.ShouldAllBe(x => !x.WritesProgression);
    }

    [Fact]
    public async Task tenants_count_against_the_shared_rebuild_budget()
    {
        var tenants = new[] { "t1", "t2", "t3", "t4", "t5" };
        var (harness, source) = aStore(tenants, x => x.MaxConcurrentRebuildsPerDatabase = 2);
        await using var _ = harness;
        foreach (var tenant in tenants) source.Add(tenant, 4);

        // Two have to be loading at once, or the peak would prove nothing
        source.HoldLoadsUntil = 2;
        await harness.Daemon.RebuildProjectionAsync(Projection, Timeout, Cancellation);

        source.PeakLoads.ShouldBe(2);
        source.Plans.Count.ShouldBe(5);
    }

    [Fact]
    public async Task resuming_without_a_tenant_resumes_those_that_are_unfinished()
    {
        var (harness, source) = aStore(["t1", "t2", "t3"], x => x.MaxConcurrentRebuildsPerDatabase = 2);
        await using var _ = harness;
        foreach (var tenant in new[] { "t1", "t2", "t3" }) source.Add(tenant, 3);

        source.Seed(shardOf("t1"), 7, RebuildByIdentityState.Rebuilding, done: 1);
        source.Seed(shardOf("t2"), 8, RebuildByIdentityState.Completed, done: 3);
        source.Seed(shardOf("t3"), 9, RebuildByIdentityState.Rebuilding, done: 2);

        await harness.Daemon.ResumeRebuildAsync(Projection, null, Timeout, Cancellation);

        source.Plans[shardOf("t1").Identity].ShouldSatisfyAllConditions(
            x => x.State.ShouldBe(RebuildByIdentityState.Completed), x => x.Ceiling.ShouldBe(7),
            x => x.Completed.ShouldBe(3));
        source.DocumentsOf("t1").Count.ShouldBe(2);
        source.DocumentsOf("t2").ShouldBeEmpty();
        source.DocumentsOf("t3").Count.ShouldBe(1);

        // Resuming never tears down
        await harness.Store.DidNotReceiveWithAnyArgs().DeleteProjectionProgressAsync(default!, default!, default(string)!, default);
        await harness.Store.DidNotReceiveWithAnyArgs().TeardownExistingProjectionStateAsync(default!, default!, default);
    }

    [Fact]
    public async Task an_interrupted_seeding_is_seeded_again_when_resumed()
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 3);
        source.Seed(shardOf("t1"), 7, RebuildByIdentityState.Seeding, done: 0);

        await harness.Daemon.ResumeRebuildAsync(Projection, "t1", Timeout, Cancellation);

        source.Plans[shardOf("t1").Identity].State.ShouldBe(RebuildByIdentityState.Completed);
        source.Plans[shardOf("t1").Identity].Ceiling.ShouldBe(42);
        source.DocumentsOf("t1").Count.ShouldBe(3);
    }

    // An abandoned rebuild left the projection empty at 0. Its shard would read every event as new, side effects
    // included, and under a coordinator it would do so within seconds of the abandon.
    [Fact]
    public async Task an_abandoned_rebuild_keeps_its_shard_stopped_until_the_projection_is_rebuilt()
    {
        var (harness, source) = aStore(["t1", "t2"]);
        await using var _ = harness;
        source.Add("t1", 3);
        source.Seed(shardOf("t1"), 7, RebuildByIdentityState.Rebuilding, done: 1);

        await harness.Daemon.AbandonRebuildAsync(Projection, null, Cancellation);

        // The documents are gone and the plan stays, abandoned
        source.Calls.ShouldBe(["begin-abandon", "teardown"]);
        source.Plans[shardOf("t1").Identity].State.ShouldBe(RebuildByIdentityState.Abandoned);
        await harness.Store.Received(1).DeleteProjectionProgressAsync(harness.Database, Projection, "t1",
            Arg.Any<CancellationToken>());

        var refused = await Should.ThrowAsync<ShardStartException>(() =>
            harness.Daemon.StartAgentAsync(shardOf("t1"), Cancellation));
        refused.Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);
        refused.IsTransient.ShouldBeFalse();
        refused.Message.ShouldContain("was abandoned");
        refused.Message.ShouldContain("RebuildProjectionAsync()");
        refused.Message.ShouldNotContain("ResumeRebuildAsync");
        harness.Daemon.CurrentAgents().ShouldBeEmpty();

        (await Should.ThrowAsync<InvalidOperationException>(() =>
                harness.Daemon.ResumeRebuildAsync(Projection, "t1", Timeout, Cancellation)))
            .Message.ShouldContain("RebuildProjectionAsync()");

        // Abandoning again changes nothing
        await harness.Daemon.AbandonRebuildAsync(Projection, null, Cancellation);
        source.Plans[shardOf("t1").Identity].State.ShouldBe(RebuildByIdentityState.Abandoned);
        source.Calls.ShouldNotContain("abandon");

        // A rebuild is the way on
        await harness.Daemon.RebuildProjectionAsync(Projection, "t1", Timeout, Cancellation);
        source.Plans[shardOf("t1").Identity].State.ShouldBe(RebuildByIdentityState.Completed);
        source.DocumentsOf("t1").Count.ShouldBe(3);
    }

    // A coordinator asks the daemon for every shard that has no agent on every pass, and a rebuild can stay unfinished
    // for days
    [Fact]
    public async Task a_refused_shard_is_warned_about_once_for_each_state_of_its_plan()
    {
        var logger = new RecordingLogger();
        var (harness, source) = aStore(["t1"], logger: logger);
        await using var _ = harness;
        source.Add("t1", 3);
        source.Seed(shardOf("t1"), 7, RebuildByIdentityState.Rebuilding, done: 1);

        // The start that doesn't throw, which is the one a coordinator makes
        for (var i = 0; i < 3; i++) await harness.Daemon.StartAgentAsync(shardOf("t1").Identity, Cancellation);

        logger.Count(LogLevel.Warning, "is not started").ShouldBe(1);
        logger.Count(LogLevel.Debug, "is not started").ShouldBe(2);
        logger.Messages(LogLevel.Warning, "is not started").Single().ShouldContain("ResumeRebuildAsync()");

        // The plan is read each time: another node may have finished the rebuild since
        await harness.Database.Received(3)
            .ReadRebuildByIdentityStatusAsync(shardOf("t1"), Arg.Any<CancellationToken>());

        // Another state is news
        await harness.Daemon.AbandonRebuildAsync(Projection, "t1", Cancellation);
        for (var i = 0; i < 2; i++) await harness.Daemon.StartAgentAsync(shardOf("t1").Identity, Cancellation);

        logger.Count(LogLevel.Warning, "is not started").ShouldBe(2);
        logger.Messages(LogLevel.Warning, "is not started").Last().ShouldContain("was abandoned");
        harness.Daemon.CurrentAgents().ShouldBeEmpty();
    }

    // Were the plan still open while the documents go, a crash in between would leave a queue to resume whose finished
    // identities have no document
    [Fact]
    public async Task a_rebuild_closes_the_old_plan_before_it_removes_the_documents()
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 1);
        source.Seed(shardOf("t1"), 7, RebuildByIdentityState.Rebuilding, done: 0);

        await harness.Daemon.RebuildProjectionAsync(Projection, "t1", Timeout, Cancellation);

        source.Calls.ShouldBe(["begin-abandon", "teardown", "prepare", "complete"]);
    }

    [Fact]
    public async Task falling_back_drops_an_old_plan_and_reports_why()
    {
        var (harness, source) = aStore(["t1"], alter: x => x.Options.RebuildStrategy = RebuildStrategy.BySequence);
        await using var _ = harness;
        source.Seed(shardOf("t1"), 7, RebuildByIdentityState.Rebuilding, done: 0);

        await Should.ThrowAsync<InvalidOperationException>(() =>
            harness.Daemon.ResumeRebuildAsync(Projection, "t1", Timeout, Cancellation));

        await harness.Daemon.RebuildProjectionAsync(Projection, "t1", Timeout, Cancellation);

        source.Plans.ShouldBeEmpty();
        source.Calls.ShouldBe(["begin-abandon", "teardown", "abandon"]);
    }

    [Fact]
    public async Task a_status_that_cannot_be_read_leaves_the_shard_stopped()
    {
        var (harness, _) = aStore(["t1"]);
        await using var __ = harness;
        harness.Database.ReadRebuildByIdentityStatusAsync(Arg.Any<ShardName>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<RebuildByIdentityStatus?>(new TimeoutException("the database is away")));

        await Should.ThrowAsync<Exception>(() => harness.Daemon.StartAgentAsync(shardOf("t1"), Cancellation));
        harness.Daemon.CurrentAgents().ShouldBeEmpty();
    }

    [Fact]
    public async Task cancelling_keeps_the_queue()
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 6);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        source.AfterCommit = () => cancellation.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            harness.Daemon.RebuildProjectionAsync(Projection, "t1", Timeout, cancellation.Token));

        var plan = source.Plans[shardOf("t1").Identity];
        plan.State.ShouldBe(RebuildByIdentityState.Rebuilding);
        plan.Completed.ShouldBe(2);
        source.Failures.ShouldBeEmpty();
        source.Calls.ShouldNotContain("complete");

        source.AfterCommit = null;
        await harness.Daemon.ResumeRebuildAsync(Projection, "t1", Timeout, Cancellation);
        source.DocumentsOf("t1").Count.ShouldBe(6);
    }

    // The source seeks to a page by the queue's key instead of passing over every finished identity for each page
    [Fact]
    public async Task each_page_is_asked_for_after_the_last_ticket_of_the_page_before()
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 5);

        await harness.Daemon.RebuildProjectionAsync(Projection, "t1", Timeout, Cancellation);

        // Pages of two from the start of the queue, and one more question to find the end
        source.Afters.ShouldBe([null, 2, 4, 5]);
        source.DocumentsOf("t1").Count.ShouldBe(5);
    }

    [Fact]
    public async Task a_resumed_run_begins_at_the_start_of_the_queue()
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 5);
        source.Seed(shardOf("t1"), 7, RebuildByIdentityState.Rebuilding, done: 2);

        await harness.Daemon.ResumeRebuildAsync(Projection, "t1", Timeout, Cancellation);

        source.Afters.ShouldBe([null, 4, 5]);
        source.DocumentsOf("t1").Count.ShouldBe(3);
    }

    // A source may load only the first identities of a page, to bound the memory of long streams
    [Fact]
    public async Task what_a_source_did_not_load_of_a_page_is_asked_for_again()
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 3);
        source.LoadsAtMost = 1;

        await harness.Daemon.RebuildProjectionAsync(Projection, "t1", Timeout, Cancellation);

        source.Afters.ShouldBe([null, 1, 2, 3]);
        source.Ranges.Count.ShouldBe(3);
        source.DocumentsOf("t1").Count.ShouldBe(3);
        source.Plans[shardOf("t1").Identity].ShouldSatisfyAllConditions(
            x => x.State.ShouldBe(RebuildByIdentityState.Completed), x => x.Completed.ShouldBe(3));
    }

    // Without the check the loop would write the same page for ever
    [Fact]
    public async Task a_source_that_hands_out_a_finished_page_again_stops_the_rebuild()
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 3);
        source.LeavesThemQueued = true;
        source.IgnoresTheCursor = true;

        var failure = await Should.ThrowAsync<InvalidOperationException>(() =>
            harness.Daemon.RebuildProjectionAsync(Projection, "t1", Timeout, Cancellation));

        failure.Message.ShouldContain("again after its page was committed");
        source.Ranges.Count.ShouldBe(1);
        source.Calls.ShouldNotContain("complete");
    }

    [Fact]
    public async Task progress_and_strategy_are_published_with_each_page()
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 5);

        var states = new ConcurrentQueue<ShardState>();
        harness.Database.Tracker.Subscribe(new Observer(states));

        await harness.Daemon.RebuildProjectionAsync(Projection, "t1", Timeout, Cancellation);
        await harness.Database.Tracker.Complete();

        var published = states.Where(x => x.RebuildProgress != null).ToList();
        published.Select(x => x.RebuildProgress!.Completed).Distinct().ShouldBe([0, 2, 4, 5]);
        published.ShouldAllBe(x => x.RebuildStrategy!.Effective == RebuildStrategy.ByIdentity);
        published.ShouldAllBe(x => x.ShardName == shardOf("t1").Identity);
    }

    private static async Task<List<RebuildByIdentityStatus>> publishedProgressAsync(RebuildHarness harness,
        Func<Task> rebuild)
    {
        var states = new ConcurrentQueue<ShardState>();
        harness.Database.Tracker.Subscribe(new Observer(states));

        await rebuild();
        await harness.Database.Tracker.Complete();

        return states.Where(x => x.RebuildProgress != null).Select(x => x.RebuildProgress!).ToList();
    }

    // A store without a column for the count stores null. The rebuild still knows what it applied itself.
    [Fact]
    public async Task events_are_counted_from_the_start_of_a_new_plan_on_a_store_that_keeps_no_count()
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 5);

        var published = await publishedProgressAsync(harness,
            () => harness.Daemon.RebuildProjectionAsync(Projection, "t1", Timeout, Cancellation));

        source.Plans[shardOf("t1").Identity].EventsApplied.ShouldBeNull();
        published.Select(x => x.EventsApplied).Distinct().ShouldBe([0, 2, 4, 5]);
    }

    [Fact]
    public async Task what_a_resumed_plan_applied_before_is_not_known_on_such_a_store()
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 5);
        source.Seed(shardOf("t1"), 7, RebuildByIdentityState.Rebuilding, done: 2);

        var published = await publishedProgressAsync(harness,
            () => harness.Daemon.ResumeRebuildAsync(Projection, "t1", Timeout, Cancellation));

        published.ShouldNotBeEmpty();
        published.ShouldAllBe(x => x.EventsApplied == null);
    }

    // The highest sequence in the store is not the mark: events below it may be in flight, and under tenant
    // partitioning it is another tenant's number
    [Fact]
    public async Task the_executor_does_not_guess_a_ceiling()
    {
        await using var harness = new RebuildHarness([], [], gated: false);
        var source = new FakeRebuildSource(harness);
        var projection = new RebuiltCountProjection();
        projection.AssembleAndAssertValidity();
        source.Add("*DEFAULT*", 1);

        var executor = new RebuildByIdentityReplayExecutor<RebuiltCount, Guid, FakeOperations, FakeSession>(
            harness.Store, harness.Database, projection);

        var failure = await Should.ThrowAsync<InvalidOperationException>(() => executor.StartAsync(
            aRebuildUpTo(null), anAgentFor(RebuiltCountProjection.ProjectionName, projection.Options), Cancellation));

        failure.Message.ShouldContain(nameof(SubscriptionExecutionRequest.StartingHighWater));
        await harness.Database.DidNotReceiveWithAnyArgs().FetchHighestEventSequenceNumber(default);
        source.Calls.ShouldBeEmpty();
    }

    // The rebuild returns normally with identities parked, as decided. They have no document, so it is not just
    // another line at Information.
    [Fact]
    public async Task a_rebuild_that_parked_identities_ends_with_a_warning()
    {
        await using var harness = new RebuildHarness([], [], gated: false);
        var source = new FakeRebuildSource(harness);
        harness.Store.SupportsParkedIdentities.Returns(true);
        var projection = new RebuiltCountProjection();
        projection.AssembleAndAssertValidity();

        var poisoned = Guid.NewGuid();
        source.AddIdentity("*DEFAULT*", poisoned.ToString("D"),
            [new Event<Counted>(new Counted("poison")) { StreamId = poisoned, Sequence = 9, TenantId = "*DEFAULT*" }]);
        source.Add("*DEFAULT*", 2);

        var logger = new RecordingLogger();
        var executor = new RebuildByIdentityReplayExecutor<RebuiltCount, Guid, FakeOperations, FakeSession>(
            harness.Store, harness.Database, projection) { Logger = logger };
        var agent = anAgentFor(RebuiltCountProjection.ProjectionName, projection.Options);

        await executor.StartAsync(
            aRebuildUpTo(10, new ErrorHandlingOptions { ApplyErrors = ProjectionErrorAction.Park }), agent,
            Cancellation);

        await agent.DidNotReceiveWithAnyArgs().ReportCriticalFailureAsync(default!);
        await agent.Received(1).MarkSuccessAsync(10);
        source.Documents.Count.ShouldBe(2);

        logger.Messages(LogLevel.Warning, "Finished the rebuild").ShouldHaveSingleItem()
            .ShouldContain("1 identities parked");
        logger.Count(LogLevel.Information, "Finished the rebuild").ShouldBe(0);
    }

    [Fact]
    public async Task a_rebuild_that_parked_nothing_ends_at_information()
    {
        var logger = new RecordingLogger();
        var (harness, source) = aStore(["t1"], logger: logger);
        await using var _ = harness;
        source.Add("t1", 3);

        await harness.Daemon.RebuildProjectionAsync(Projection, "t1", Timeout, Cancellation);

        logger.Count(LogLevel.Information, "Finished the rebuild").ShouldBe(1);
        logger.Count(LogLevel.Warning, "Finished the rebuild").ShouldBe(0);
    }

    #region the timeout

    // A rebuild by identity is as long as the store is large. What can be bounded is how long it may make no progress.
    [Fact]
    public async Task the_timeout_is_for_a_page_and_not_for_the_whole_rebuild()
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 10);
        source.LoadDelay = TimeSpan.FromMilliseconds(400);

        // Five pages of 400 ms each, under a timeout of 1500 ms
        var watch = Stopwatch.StartNew();
        await harness.Daemon.RebuildProjectionAsync(Projection, "t1", TimeSpan.FromMilliseconds(1500), Cancellation);

        watch.Elapsed.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(1500));
        source.DocumentsOf("t1").Count.ShouldBe(10);
        source.Plans[shardOf("t1").Identity].State.ShouldBe(RebuildByIdentityState.Completed);
    }

    [Fact]
    public async Task a_page_that_makes_no_progress_times_out_and_the_rebuild_can_be_resumed()
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 4);
        source.HangsOnLoad = 2;

        var failure = await Should.ThrowAsync<TimeoutException>(() =>
            harness.Daemon.RebuildProjectionAsync(Projection, "t1", TimeSpan.FromMilliseconds(300), Cancellation));

        // The caller is told what happened and what to do, not that somebody cancelled
        failure.Message.ShouldContain("ResumeRebuildAsync()");
        var plan = source.Plans[shardOf("t1").Identity];
        plan.State.ShouldBe(RebuildByIdentityState.Rebuilding);
        plan.Completed.ShouldBe(2);
        source.Failures.ShouldBeEmpty();

        source.HangsOnLoad = 0;
        await harness.Daemon.ResumeRebuildAsync(Projection, "t1", Timeout, Cancellation);
        source.DocumentsOf("t1").Count.ShouldBe(4);
    }

    // A seeding that was cut short is seeded again from the start, so a timeout there would come back on every resume
    [Fact]
    public async Task filling_the_queue_is_not_under_the_timeout()
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 2);
        source.PrepareDelay = TimeSpan.FromMilliseconds(900);

        await harness.Daemon.RebuildProjectionAsync(Projection, "t1", TimeSpan.FromMilliseconds(300), Cancellation);

        source.Plans[shardOf("t1").Identity].State.ShouldBe(RebuildByIdentityState.Completed);
    }

    #endregion

    private sealed class Observer(ConcurrentQueue<ShardState> states) : IObserver<ShardState>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(ShardState value) => states.Enqueue(value);
    }

    // jasperfx#1570 brings sources for tags, the slice index and declared identities. The executor must need nothing
    // of theirs to be a stream.
    [Fact]
    public async Task the_executor_does_not_care_what_an_identity_is()
    {
        await using var harness = new RebuildHarness([], [], gated: false);
        var source = new FakeRebuildSource(harness);
        var projection = new NamedCountProjection();
        projection.AssembleAndAssertValidity();

        // One stream feeds two identities, and each identity is fed by two streams
        Guid[] streams = [Guid.NewGuid(), Guid.NewGuid()];
        IEvent[] events =
        [
            counted(streams[0], "red", 1), counted(streams[0], "blue", 2),
            counted(streams[1], "red", 3), counted(streams[1], "blue", 4)
        ];
        source.AddIdentity("*DEFAULT*", "red", [events[0], events[2]]);
        source.AddIdentity("*DEFAULT*", "blue", events);

        var agent = Substitute.For<ISubscriptionAgent>();
        agent.Name.Returns(new ShardName("NamedCount"));
        agent.Options.Returns(projection.Options);
        agent.Metrics.Returns(Substitute.For<ISubscriptionMetrics>());
        agent.TenantLoadGovernor.Returns((TenantLoadGovernor?)null);
        agent.TenantBatchQueue.Returns((TenantBatchQueue?)null);
        agent.BatchWriteThrottle.Returns((SemaphoreSlim?)null);

        var executor = new RebuildByIdentityReplayExecutor<NamedCount, string, FakeOperations, FakeSession>(
            harness.Store, harness.Database, projection);
        var request = new SubscriptionExecutionRequest(0, ShardExecutionMode.Rebuild, new ErrorHandlingOptions(),
            Substitute.For<IDaemonRuntime>()) { StartingHighWater = 4 };
        await executor.StartAsync(request, agent, Cancellation);

        await agent.DidNotReceiveWithAnyArgs().ReportCriticalFailureAsync(default!);
        await agent.Received(1).MarkSuccessAsync(4);

        // The projection's own grouping has the last word on what the source loaded
        source.Documents.Count.ShouldBe(2);
        ((NamedCount)source.Documents[("*DEFAULT*", "red")]).Sequences.ShouldBe([1, 3]);
        ((NamedCount)source.Documents[("*DEFAULT*", "blue")]).Sequences.ShouldBe([2, 4]);
    }

    private static Event<Counted> counted(Guid stream, string counter, long sequence)
        => new(new Counted(counter)) { StreamId = stream, Sequence = sequence, TenantId = "*DEFAULT*" };

    /// <summary>A plan and a queue per shard, and documents that are written when their batch commits.</summary>
    private sealed class FakeRebuildSource : IRebuildByIdentitySource
    {
        private readonly object _lock = new();
        private readonly List<(string TenantId, string Identity, IReadOnlyList<IEvent> Events)> _identities = [];
        private readonly Dictionary<string, List<RebuildIdentityTicket>> _pending = new();
        private readonly Dictionary<IProjectionBatch, List<Action>> _staged = new();
        private readonly TaskCompletionSource _enoughLoads = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _loads;

        public FakeRebuildSource(RebuildHarness harness)
        {
            var store = harness.Store;
            store.ActivitySource.Returns(new ActivitySource("tests"));
            store.SupportsRebuildByIdentity.Returns(true);
            store.RebuildByIdentitySourceFor(harness.Database).Returns(this);
            store.ErrorHandlingOptions(Arg.Any<ShardExecutionMode>()).Returns(new ErrorHandlingOptions());
            store.StartProjectionBatchAsync(Arg.Any<EventRange>(), Arg.Any<IEventDatabase>(),
                    Arg.Any<ShardExecutionMode>(), Arg.Any<AsyncOptions>(), Arg.Any<CancellationToken>())
                .Returns(x => new ValueTask<IProjectionBatch<FakeOperations, FakeSession>>(startBatch(x.Arg<EventRange>())));
            store.When(x => x.DeleteProjectionProgressAsync(Arg.Any<IEventDatabase>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>())).Do(_ => call("teardown"));

            harness.Database.ReadRebuildByIdentityStatusAsync(Arg.Any<ShardName>(), Arg.Any<CancellationToken>())
                .Returns(x =>
                {
                    lock (_lock) return Task.FromResult(Plans.GetValueOrDefault(x.Arg<ShardName>().Identity));
                });
        }

        public Dictionary<string, RebuildByIdentityStatus> Plans { get; } = new();
        public Dictionary<(string TenantId, object Id), object> Documents { get; } = new();
        public List<EventRange> Ranges { get; } = [];
        public List<string> Calls { get; } = [];
        public List<Exception> Failures { get; } = [];
        public int HoldLoadsUntil { get; set; }
        public int PeakLoads { get; private set; }
        public Action? AfterCommit { get; set; }

        /// <summary>The ordinal each page was asked for after, null for the start of the queue.</summary>
        public List<long?> Afters { get; } = [];

        /// <summary>A source may load only the first tickets of the page it was given.</summary>
        public int LoadsAtMost { get; set; } = int.MaxValue;

        /// <summary>Two faults a source can have that would keep a rebuild on one page for ever.</summary>
        public bool LeavesThemQueued { get; set; }
        public bool IgnoresTheCursor { get; set; }

        /// <summary>How long every load of a page takes, and filling the queue.</summary>
        public TimeSpan LoadDelay { get; set; }
        public TimeSpan PrepareDelay { get; set; }

        /// <summary>The load, counted from 1, that never comes back until it is cancelled.</summary>
        public int HangsOnLoad { get; set; }
        private int _loaded;

        public IReadOnlyList<string> DocumentsOf(string tenantId)
            => Documents.Keys.Where(x => x.TenantId == tenantId).Select(x => x.Id.ToString()!).ToList();

        public IReadOnlyList<string> Add(string tenantId, int count)
        {
            var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();
            foreach (var id in ids)
            {
                AddIdentity(tenantId, id.ToString("D"),
                    [new Event<Counted>(new Counted("x")) { StreamId = id, Sequence = 1, TenantId = tenantId }]);
            }

            return ids.Select(x => x.ToString()).ToList();
        }

        public void AddIdentity(string tenantId, string identity, IReadOnlyList<IEvent> events)
            => _identities.Add((tenantId, identity, events));

        public void Seed(ShardName shard, long ceiling, RebuildByIdentityState state, int done)
        {
            var all = ticketsFor(shard);
            _pending[shard.Identity] = all.Skip(done).ToList();
            Plans[shard.Identity] = new RebuildByIdentityStatus(shard, state, ceiling, all.Count, done, 0,
                DateTimeOffset.UtcNow);
        }

        private List<RebuildIdentityTicket> ticketsFor(ShardName shard)
            => _identities.Where(x => shard.TenantId == null || x.TenantId == shard.TenantId)
                .Select((x, i) => new RebuildIdentityTicket(x.TenantId, x.Identity, i + 1)).ToList();

        private void call(string name)
        {
            lock (_lock) Calls.Add(name);
        }

        private IProjectionBatch<FakeOperations, FakeSession> startBatch(EventRange range)
        {
            var batch = Substitute.For<IProjectionBatch<FakeOperations, FakeSession>>();
            var staged = new List<Action>();
            lock (_lock)
            {
                Ranges.Add(range);
                _staged[batch] = staged;
            }

            batch.SessionForTenant(Arg.Any<string>()).Returns(x => new FakeOperations
            {
                ProjectionStorage = range.ShardName.Name == "NamedCount"
                    ? storage<NamedCount, string>(x.Arg<string>(), staged, d => d.Id)
                    : storage<RebuiltCount, Guid>(x.Arg<string>(), staged, d => d.Id)
            });
            batch.ExecuteAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                lock (_lock) foreach (var action in staged) action();
                AfterCommit?.Invoke();
                return Task.CompletedTask;
            });
            return batch;
        }

        private IProjectionStorage<TDoc, TId> storage<TDoc, TId>(string tenantId, List<Action> staged,
            Func<TDoc, TId> id) where TDoc : notnull where TId : notnull
        {
            var storage = Substitute.For<IProjectionStorage<TDoc, TId>>();
            storage.TenantId.Returns(tenantId);
            storage.When(x => x.StoreProjection(Arg.Any<TDoc>(), Arg.Any<IEvent?>(), Arg.Any<AggregationScope>()))
                .Do(x =>
                {
                    var document = x.Arg<TDoc>();
                    staged.Add(() => Documents[(tenantId, id(document))] = document);
                });
            return storage;
        }

        public async Task<RebuildByIdentityPlan> PrepareAsync(RebuildByIdentityRequest request,
            CancellationToken token)
        {
            if (PrepareDelay > TimeSpan.Zero) await Task.Delay(PrepareDelay, token);
            return prepare(request);
        }

        private RebuildByIdentityPlan prepare(RebuildByIdentityRequest request)
        {
            lock (_lock)
            {
                Calls.Add("prepare");
                var resumed = Plans.TryGetValue(request.Shard.Identity, out var plan) &&
                              plan.State == RebuildByIdentityState.Rebuilding;
                if (!resumed) Seed(request.Shard, request.Ceiling, RebuildByIdentityState.Rebuilding, 0);
                return new RebuildByIdentityPlan(request, Plans[request.Shard.Identity], resumed);
            }
        }

        public Task<IReadOnlyList<RebuildIdentityTicket>> NextIdentitiesAsync(RebuildByIdentityPlan plan,
            RebuildIdentityTicket? after, int count, CancellationToken token)
        {
            lock (_lock)
            {
                Afters.Add(after?.Ordinal);

                var pending = _pending[plan.Shard.Identity].AsEnumerable();
                if (!IgnoresTheCursor) pending = pending.Where(x => after == null || x.Ordinal > after.Ordinal);
                return Task.FromResult<IReadOnlyList<RebuildIdentityTicket>>(pending.Take(count).ToList());
            }
        }

        public async Task<IReadOnlyList<RebuildIdentityEvents>> LoadEventsAsync(RebuildByIdentityPlan plan,
            IReadOnlyList<RebuildIdentityTicket> page, CancellationToken token)
        {
            lock (_lock)
            {
                PeakLoads = Math.Max(PeakLoads, ++_loads);
                if (_loads >= HoldLoadsUntil) _enoughLoads.TrySetResult();
            }

            await _enoughLoads.Task.WaitAsync(Timeout, token);

            // Room for one more to come in, were there one
            if (HoldLoadsUntil > 0) await Task.Delay(20, token);

            if (LoadDelay > TimeSpan.Zero) await Task.Delay(LoadDelay, token);
            if (Interlocked.Increment(ref _loaded) == HangsOnLoad)
            {
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
            }

            lock (_lock)
            {
                _loads--;
                return page.Take(LoadsAtMost).Select(t => new RebuildIdentityEvents(t,
                        _identities.Single(x => x.TenantId == t.TenantId && x.Identity == t.Identity).Events))
                    .ToList();
            }
        }

        public void EnlistCompletion(IProjectionBatch batch, RebuildByIdentityPlan plan,
            IReadOnlyList<RebuildIdentityOutcome> outcomes)
            => _staged[batch].Add(() =>
            {
                var key = plan.Shard.Identity;
                if (!LeavesThemQueued)
                {
                    foreach (var outcome in outcomes) _pending[key].RemoveAll(x => x.Ordinal == outcome.Ticket.Ordinal);
                }

                Plans[key] = Plans[key] with { Completed = Plans[key].Completed + outcomes.Count };
            });

        public Task FailAsync(RebuildByIdentityPlan plan, RebuildIdentityTicket ticket, Exception exception,
            CancellationToken token)
        {
            lock (_lock) Failures.Add(exception);
            return Task.CompletedTask;
        }

        public Task CompleteAsync(RebuildByIdentityPlan plan, CancellationToken token)
            => change(plan.Shard, "complete", RebuildByIdentityState.Completed);

        public Task BeginAbandonAsync(ShardName shard, CancellationToken token)
            => change(shard, "begin-abandon", RebuildByIdentityState.Abandoned);

        public Task AbandonAsync(ShardName shard, CancellationToken token)
        {
            lock (_lock)
            {
                Calls.Add("abandon");
                Plans.Remove(shard.Identity);
            }

            return Task.CompletedTask;
        }

        private Task change(ShardName shard, string name, RebuildByIdentityState state)
        {
            lock (_lock)
            {
                Calls.Add(name);
                if (Plans.TryGetValue(shard.Identity, out var plan)) Plans[shard.Identity] = plan with { State = state };
            }

            return Task.CompletedTask;
        }
    }
}
