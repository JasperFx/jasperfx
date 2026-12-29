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

        // One batch per page, never the progression, and always with the page's events
        source.Ranges.Count.ShouldBe(5);
        source.Ranges.ShouldAllBe(x => !x.WritesProgression && x.Events != null);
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

        // The start by name, which is the one a coordinator makes
        for (var i = 0; i < 3; i++) await refusedAsync();

        logger.Count(LogLevel.Warning, "is not started").ShouldBe(1);
        logger.Count(LogLevel.Debug, "is not started").ShouldBe(2);
        logger.Messages(LogLevel.Warning, "is not started").Single().ShouldContain("ResumeRebuildAsync()");

        // The plan is read each time: another node may have finished the rebuild since
        await harness.Database.Received(3)
            .ReadRebuildByIdentityStatusAsync(shardOf("t1"), Arg.Any<CancellationToken>());

        // Another state is news
        await harness.Daemon.AbandonRebuildAsync(Projection, "t1", Cancellation);
        for (var i = 0; i < 2; i++) await refusedAsync();

        logger.Count(LogLevel.Warning, "is not started").ShouldBe(2);
        logger.Messages(LogLevel.Warning, "is not started").Last().ShouldContain("was abandoned");
        harness.Daemon.CurrentAgents().ShouldBeEmpty();

        Task refusedAsync() => Should.ThrowAsync<ShardStartException>(() =>
            harness.Daemon.StartAgentAsync(shardOf("t1").Identity, Cancellation));
    }

    // marten#6518: the start by text returned as if it had started the shard, where the one by ShardName threw
    [Theory]
    [InlineData(RebuildByIdentityState.Rebuilding, "ResumeRebuildAsync()")]
    [InlineData(RebuildByIdentityState.Abandoned, "was abandoned")]
    public async Task both_ways_to_start_a_shard_refuse_an_unfinished_rebuild_alike(RebuildByIdentityState state,
        string expected)
    {
        var (harness, source) = aStore(["t1"]);
        await using var _ = harness;
        source.Add("t1", 3);
        source.Seed(shardOf("t1"), 7, state, done: 1);
        source.Seed(shardOf(null), 7, state, done: 1);

        foreach (var shard in new[] { shardOf("t1"), shardOf(null) })
        {
            var byName = await Should.ThrowAsync<ShardStartException>(() =>
                harness.Daemon.StartAgentAsync(shard, Cancellation));
            var byText = await Should.ThrowAsync<ShardStartException>(() =>
                harness.Daemon.StartAgentAsync(shard.Identity, Cancellation));

            byText.Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);
            byText.Message.ShouldContain(expected);
            (byText.Reason, byText.Message).ShouldBe((byName.Reason, byName.Message));
        }

        // By the projection's name alone too
        (await Should.ThrowAsync<ShardStartException>(() => harness.Daemon.StartAgentAsync(Projection, Cancellation)))
            .Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);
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

    #region one plan for each tenant

    // Under conjoined tenancy one shard reads every tenant's events, and its rebuild is a plan for each tenant. The
    // executor is run by itself here, over a shard without a tenant.
    private static (RebuildHarness Harness, FakeRebuildSource Source,
        RebuildByIdentityReplayExecutor<RebuiltCount, Guid, FakeOperations, FakeSession> Executor, ISubscriptionAgent
        Agent, List<RebuildByIdentityStatus> Published) aConjoinedShard()
    {
        var harness = new RebuildHarness([], [], gated: false);
        var source = new FakeRebuildSource(harness);
        var projection = new RebuiltCountProjection();
        projection.AssembleAndAssertValidity();

        var agent = anAgentFor(Projection, projection.Options);
        var published = new List<RebuildByIdentityStatus>();
        agent.MarkRebuildProgressAsync(Arg.Do<RebuildByIdentityStatus>(published.Add));

        var executor = new RebuildByIdentityReplayExecutor<RebuiltCount, Guid, FakeOperations, FakeSession>(
            harness.Store, harness.Database, projection);
        return (harness, source, executor, agent, published);
    }

    [Fact]
    public async Task every_tenant_of_a_conjoined_shard_has_its_own_plan_and_they_run_one_after_the_other()
    {
        var (harness, source, executor, agent, published) = aConjoinedShard();
        await using var _ = harness;
        var red = source.Add("red", 3);
        var blue = source.Add("blue", 2);
        var shard = new ShardName(Projection);

        await executor.StartAsync(aRebuildUpTo(9), agent, Cancellation);

        await agent.DidNotReceiveWithAnyArgs().ReportCriticalFailureAsync(default!);
        source.DocumentsOf("red").ShouldBe(red, ignoreOrder: true);
        source.DocumentsOf("blue").ShouldBe(blue, ignoreOrder: true);

        // A plan each, with its own queue numbered from 1, and one rebuild between them
        var redPlan = source.PlanOf(shard, "red");
        var bluePlan = source.PlanOf(shard, "blue");
        (redPlan.Total, redPlan.Completed, redPlan.State).ShouldBe((3, 3, RebuildByIdentityState.Completed));
        (bluePlan.Total, bluePlan.Completed, bluePlan.State).ShouldBe((2, 2, RebuildByIdentityState.Completed));
        (redPlan.Ceiling, bluePlan.Ceiling).ShouldBe((9, 9));
        redPlan.StartedAt.ShouldBe(bluePlan.StartedAt);

        // One tenant after the other, in the order the source gave them, and no page with two tenants in it
        source.Pages.ShouldBe([("blue", null), ("blue", 2), ("red", null), ("red", 2), ("red", 3)]);
        source.Loads.ShouldAllBe(x => x.Length == 1);
        source.Loads.Select(x => x[0]).ShouldBe(["blue", "red", "red"]);

        // The progression moves once, when every tenant is done
        source.Completions.ShouldHaveSingleItem().ShouldBe(["blue", "red"]);
        await agent.Received(1).MarkSuccessAsync(9);

        // What is published is the shard's rebuild, not a tenant's
        published.ShouldAllBe(x => x.Plans == 2 && x.TenantId == null && x.Total == 5);
        published.Select(x => x.Completed).Distinct().ShouldBe([0, 2, 4, 5]);
        published[^1].State.ShouldBe(RebuildByIdentityState.Completed);
    }

    [Fact]
    public async Task a_resumed_rebuild_passes_over_the_tenants_that_are_done()
    {
        var (harness, source, executor, agent, published) = aConjoinedShard();
        await using var _ = harness;
        source.Add("red", 3);
        source.Add("blue", 2);
        source.Add("green", 2);
        var shard = new ShardName(Projection);
        source.Seed(shard, 7, RebuildByIdentityState.Rebuilding, done: 0,
            doneOf: new Dictionary<string, int> { ["blue"] = 2, ["green"] = 1 });

        await executor.StartAsync(aRebuildUpTo(100), agent, Cancellation);

        // Nothing is asked of a plan with nothing left, however many tenants there are
        source.Pages.Select(x => x.Tenant).Distinct().ShouldBe(["green", "red"]);
        source.DocumentsOf("blue").ShouldBeEmpty();
        source.DocumentsOf("green").Count.ShouldBe(1);
        source.DocumentsOf("red").Count.ShouldBe(3);

        // Up to the ceiling the rebuild started with, and completed with every plan, the finished one too
        await agent.Received(1).MarkSuccessAsync(7);
        source.Completions.ShouldHaveSingleItem().ShouldBe(["blue", "green", "red"]);
        published[0].Completed.ShouldBe(3);
        published[^1].Completed.ShouldBe(7);
    }

    // The shard has one progression. A tenant whose plan is done has its documents, and still no shard that keeps
    // them up to date.
    [Fact]
    public async Task nothing_is_completed_while_another_tenant_has_identities_left()
    {
        var (harness, source, executor, agent, _) = aConjoinedShard();
        await using var __ = harness;
        source.Add("blue", 2);
        var poisoned = Guid.NewGuid();
        source.AddIdentity("red", poisoned.ToString("D"),
            [new Event<Counted>(new Counted("poison")) { StreamId = poisoned, Sequence = 5, TenantId = "red" }]);
        var shard = new ShardName(Projection);

        await executor.StartAsync(aRebuildUpTo(9), agent, Cancellation);

        await agent.Received(1).ReportCriticalFailureAsync(Arg.Any<ApplyEventException>());
        await agent.DidNotReceiveWithAnyArgs().MarkSuccessAsync(default);
        source.Completions.ShouldBeEmpty();
        source.Failures.ShouldHaveSingleItem();

        var bluePlan = source.PlanOf(shard, "blue");
        (bluePlan.State, bluePlan.Remaining).ShouldBe((RebuildByIdentityState.Rebuilding, 0));
        source.PlanOf(shard, "red").Remaining.ShouldBe(1);

        // Which is what keeps the shard from starting
        var status = (await harness.Database.ReadRebuildByIdentityStatusAsync(shard, Cancellation)).ShouldNotBeNull();
        status.IsUnfinished.ShouldBeTrue();
        (status.Plans, status.Total, status.Completed).ShouldBe((2, 3, 2));
    }

    // The fold takes a ticket's tenant for the tenant of its document
    [Fact]
    public async Task a_plan_that_hands_out_another_tenants_identities_stops_the_rebuild()
    {
        var (harness, source, executor, agent, _) = aConjoinedShard();
        await using var __ = harness;
        source.Add("red", 1);
        source.Add("blue", 1);
        source.HandsOutTheIdentitiesOf = "red";

        await executor.StartAsync(aRebuildUpTo(9), agent, Cancellation);

        await agent.Received(1).ReportCriticalFailureAsync(Arg.Is<Exception>(e =>
            e is InvalidOperationException && e.Message.Contains("A plan queues one tenant's identities")));
        source.Documents.ShouldBeEmpty();
        source.Completions.ShouldBeEmpty();
    }

    [Fact]
    public async Task plans_that_are_not_one_rebuild_are_refused()
    {
        var (harness, source, executor, agent, _) = aConjoinedShard();
        await using var __ = harness;
        source.Add("red", 1);
        source.Add("blue", 1);
        source.CeilingOf["red"] = 12;

        await executor.StartAsync(aRebuildUpTo(9), agent, Cancellation);

        await agent.Received(1).ReportCriticalFailureAsync(Arg.Is<Exception>(e =>
            e is InvalidOperationException && e.Message.Contains("not one rebuild")));
        source.Documents.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_shard_with_nothing_to_rebuild_has_one_empty_plan_and_goes_straight_to_the_ceiling()
    {
        var (harness, source, executor, agent, published) = aConjoinedShard();
        await using var _ = harness;

        await executor.StartAsync(aRebuildUpTo(9), agent, Cancellation);

        await agent.Received(1).MarkSuccessAsync(9);
        source.Pages.ShouldBeEmpty();
        source.Completions.ShouldHaveSingleItem().ShouldBe(["*DEFAULT*"]);
        published[^1].ShouldSatisfyAllConditions(x => x.State.ShouldBe(RebuildByIdentityState.Completed),
            x => x.Total.ShouldBe(0), x => x.Plans.ShouldBe(1));
    }

    private static RebuildByIdentityStatus aPlan(string tenant, RebuildByIdentityState state, long total,
        long completed, long failed = 0, long? applied = null, DateTimeOffset? lastPageAt = null)
        => new(new ShardName(Projection), state, 9, total, completed, failed, new DateTimeOffset(2026, 1, 2, 3, 4, 5,
            TimeSpan.Zero), lastPageAt, applied) { TenantId = tenant };

    [Fact]
    public void the_plans_of_a_shard_are_reported_as_one_status()
    {
        var shard = new ShardName(Projection);
        var early = new DateTimeOffset(2026, 1, 2, 4, 0, 0, TimeSpan.Zero);

        RebuildByIdentityStatus.RollUp(shard, []).ShouldBeNull();

        // A single plan is the rebuild
        var only = aPlan("red", RebuildByIdentityState.Rebuilding, 4, 1);
        RebuildByIdentityStatus.RollUp(shard, [only]).ShouldBeSameAs(only);

        var status = RebuildByIdentityStatus.RollUp(shard,
        [
            aPlan("red", RebuildByIdentityState.Rebuilding, 4, 1, 1, 7, early),
            aPlan("blue", RebuildByIdentityState.Rebuilding, 2, 2, 0, 3, early.AddMinutes(5)),
            aPlan("green", RebuildByIdentityState.Rebuilding, 3, 0, 0, 0)
        ]).ShouldNotBeNull();

        status.ShouldSatisfyAllConditions(
            x => x.Shard.ShouldBe(shard), x => x.TenantId.ShouldBeNull(), x => x.Plans.ShouldBe(3),
            x => x.State.ShouldBe(RebuildByIdentityState.Rebuilding), x => x.Ceiling.ShouldBe(9),
            x => x.Total.ShouldBe(9), x => x.Completed.ShouldBe(3), x => x.Failed.ShouldBe(1),
            x => x.Remaining.ShouldBe(5), x => x.EventsApplied.ShouldBe(10),
            x => x.LastPageAt.ShouldBe(early.AddMinutes(5)), x => x.IsUnfinished.ShouldBeTrue());

        // One plan without a count, and the sum isn't known
        RebuildByIdentityStatus.RollUp(shard,
        [
            aPlan("red", RebuildByIdentityState.Rebuilding, 4, 1, applied: 7),
            aPlan("blue", RebuildByIdentityState.Rebuilding, 2, 2)
        ])!.EventsApplied.ShouldBeNull();
    }

    // The shard runs only when every tenant's plan is completed
    [Theory]
    [InlineData(RebuildByIdentityState.Completed, RebuildByIdentityState.Completed, RebuildByIdentityState.Completed)]
    [InlineData(RebuildByIdentityState.Completed, RebuildByIdentityState.Rebuilding, RebuildByIdentityState.Rebuilding)]
    [InlineData(RebuildByIdentityState.Rebuilding, RebuildByIdentityState.Abandoned, RebuildByIdentityState.Abandoned)]
    [InlineData(RebuildByIdentityState.Abandoned, RebuildByIdentityState.Seeding, RebuildByIdentityState.Seeding)]
    [InlineData(RebuildByIdentityState.Completed, RebuildByIdentityState.Seeding, RebuildByIdentityState.Seeding)]
    public void a_shards_rebuild_is_as_far_as_its_plan_that_is_least_far(RebuildByIdentityState one,
        RebuildByIdentityState other, RebuildByIdentityState expected)
    {
        var status = RebuildByIdentityStatus.RollUp(new ShardName(Projection),
            [aPlan("red", one, 1, 1), aPlan("blue", other, 1, 1)]).ShouldNotBeNull();

        status.State.ShouldBe(expected);
        status.IsUnfinished.ShouldBe(expected != RebuildByIdentityState.Completed);
    }

    #endregion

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

    // marten#6518: a store had to find the projection by its name to know whether to read the tags
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task the_request_says_whether_the_projection_reads_the_tags(bool readsTags)
    {
        var (harness, source) = aStore(["t1"], alter: x => x.IncludeEventTags = readsTags);
        await using var _ = harness;
        source.Add("t1", 1);

        await harness.Daemon.RebuildProjectionAsync(Projection, "t1", Timeout, Cancellation);

        source.Requests.ShouldHaveSingleItem().IncludeEventTags.ShouldBe(readsTags);
    }

    private static Event<Counted> counted(Guid stream, string counter, long sequence)
        => new(new Counted(counter)) { StreamId = stream, Sequence = sequence, TenantId = "*DEFAULT*" };

    /// <summary>
    /// The plans of each shard, one for every tenant among its identities, a queue per plan, and documents that are
    /// written when their batch commits. A shard with a tenant has that tenant's identities only, as under
    /// tenant-partitioned events. A shard without one has everybody's, as under conjoined tenancy.
    /// </summary>
    private sealed class FakeRebuildSource : IRebuildByIdentitySource
    {
        private readonly object _lock = new();
        private readonly List<(string TenantId, string Identity, IReadOnlyList<IEvent> Events)> _identities = [];
        private readonly Dictionary<(string Shard, string Tenant), RebuildByIdentityStatus> _plans = new();
        private readonly Dictionary<(string Shard, string Tenant), List<RebuildIdentityTicket>> _pending = new();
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

        /// <summary>Each shard's rebuild as the store reports it: its plans taken together.</summary>
        public IReadOnlyDictionary<string, RebuildByIdentityStatus> Plans
        {
            get
            {
                lock (_lock)
                {
                    return _plans.GroupBy(x => x.Key.Shard).ToDictionary(x => x.Key,
                        x => RebuildByIdentityStatus.RollUp(x.First().Value.Shard, x.Select(p => p.Value).ToArray())!);
                }
            }
        }

        /// <summary>One tenant's plan of a shard.</summary>
        public RebuildByIdentityStatus PlanOf(ShardName shard, string tenantId)
        {
            lock (_lock) return _plans[(shard.Identity, tenantId)];
        }

        public Dictionary<(string TenantId, object Id), object> Documents { get; } = new();
        public List<EventRange> Ranges { get; } = [];
        public List<string> Calls { get; } = [];
        public List<RebuildByIdentityRequest> Requests { get; } = [];
        public List<Exception> Failures { get; } = [];
        public int HoldLoadsUntil { get; set; }
        public int PeakLoads { get; private set; }
        public Action? AfterCommit { get; set; }

        /// <summary>The ordinal each page was asked for after, null for the start of a queue.</summary>
        public List<long?> Afters => Pages.Select(x => x.After).ToList();

        /// <summary>The same, with the tenant whose plan was asked.</summary>
        public List<(string Tenant, long? After)> Pages { get; } = [];

        /// <summary>The tenants of the tickets of every page that was loaded.</summary>
        public List<string[]> Loads { get; } = [];

        /// <summary>A fault: every plan hands out this tenant's identities.</summary>
        public string? HandsOutTheIdentitiesOf { get; set; }

        /// <summary>Another fault: a tenant's plan with a ceiling of its own.</summary>
        public Dictionary<string, long> CeilingOf { get; } = new();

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

        /// <summary>
        /// Store the plans of a shard as a rebuild left them: <paramref name="done" /> identities of every tenant's
        /// plan finished, or what <paramref name="doneOf" /> says for a tenant.
        /// </summary>
        public void Seed(ShardName shard, long ceiling, RebuildByIdentityState state, int done,
            Dictionary<string, int>? doneOf = null)
        {
            lock (_lock)
            {
                foreach (var key in _plans.Keys.Where(x => x.Shard == shard.Identity).ToArray())
                {
                    _plans.Remove(key);
                    _pending.Remove(key);
                }

                var queues = _identities.Where(x => shard.TenantId == null || x.TenantId == shard.TenantId)
                    .GroupBy(x => x.TenantId)
                    .ToDictionary(x => x.Key,
                        x => x.Select((y, i) => new RebuildIdentityTicket(y.TenantId, y.Identity, i + 1)).ToList());

                // Nothing to rebuild is one empty plan
                if (queues.Count == 0) queues[shard.TenantId ?? "*DEFAULT*"] = [];

                var startedAt = DateTimeOffset.UtcNow;
                foreach (var (tenant, all) in queues)
                {
                    var finished = Math.Min(doneOf?.GetValueOrDefault(tenant, done) ?? done, all.Count);
                    _pending[(shard.Identity, tenant)] = all.Skip(finished).ToList();
                    _plans[(shard.Identity, tenant)] = new RebuildByIdentityStatus(shard, state,
                        CeilingOf.GetValueOrDefault(tenant, ceiling), all.Count, finished, 0, startedAt)
                    {
                        TenantId = tenant
                    };
                }
            }
        }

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

        public async Task<IReadOnlyList<RebuildByIdentityPlan>> PrepareAsync(RebuildByIdentityRequest request,
            CancellationToken token)
        {
            if (PrepareDelay > TimeSpan.Zero) await Task.Delay(PrepareDelay, token);
            return prepare(request);
        }

        private IReadOnlyList<RebuildByIdentityPlan> prepare(RebuildByIdentityRequest request)
        {
            lock (_lock)
            {
                Calls.Add("prepare");
                Requests.Add(request);
                var resumed = plansOf(request.Shard).Count > 0 &&
                              plansOf(request.Shard).All(x => x.State == RebuildByIdentityState.Rebuilding);
                if (!resumed) Seed(request.Shard, request.Ceiling, RebuildByIdentityState.Rebuilding, 0);

                return plansOf(request.Shard).Select(x => new RebuildByIdentityPlan(request, x, resumed)).ToList();
            }
        }

        // In tenant order, which is the order they are run in
        private List<RebuildByIdentityStatus> plansOf(ShardName shard)
            => _plans.Where(x => x.Key.Shard == shard.Identity).OrderBy(x => x.Key.Tenant, StringComparer.Ordinal)
                .Select(x => x.Value).ToList();

        public Task<IReadOnlyList<RebuildIdentityTicket>> NextIdentitiesAsync(RebuildByIdentityPlan plan,
            RebuildIdentityTicket? after, int count, CancellationToken token)
        {
            lock (_lock)
            {
                Pages.Add((plan.TenantId, after?.Ordinal));

                var pending = _pending[(plan.Shard.Identity, HandsOutTheIdentitiesOf ?? plan.TenantId)]
                    .AsEnumerable();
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
                Loads.Add(page.Select(x => x.TenantId).Distinct().ToArray());
                return page.Take(LoadsAtMost).Select(t => new RebuildIdentityEvents(t,
                        _identities.Single(x => x.TenantId == t.TenantId && x.Identity == t.Identity).Events))
                    .ToList();
            }
        }

        public void EnlistCompletion(IProjectionBatch batch, RebuildByIdentityPlan plan,
            IReadOnlyList<RebuildIdentityOutcome> outcomes)
            => _staged[batch].Add(() =>
            {
                var key = (plan.Shard.Identity, plan.TenantId);
                if (!LeavesThemQueued)
                {
                    foreach (var outcome in outcomes) _pending[key].RemoveAll(x => x.Ordinal == outcome.Ticket.Ordinal);
                }

                _plans[key] = _plans[key] with
                {
                    Completed = _plans[key].Completed + outcomes.Count(x => !x.Parked),
                    Failed = _plans[key].Failed + outcomes.Count(x => x.Parked)
                };
            });

        public Task FailAsync(RebuildByIdentityPlan plan, RebuildIdentityTicket ticket, Exception exception,
            CancellationToken token)
        {
            lock (_lock) Failures.Add(exception);
            return Task.CompletedTask;
        }

        public Task CompleteAsync(IReadOnlyList<RebuildByIdentityPlan> plans, CancellationToken token)
        {
            var shard = plans[0].Shard;
            lock (_lock)
            {
                // As a store refuses it: the shard's progression moves for every tenant at once
                if (_pending.Any(x => x.Key.Shard == shard.Identity && x.Value.Count > 0))
                {
                    throw new InvalidOperationException($"The rebuild of '{shard.Identity}' is not at its end.");
                }

                Completions.Add(plans.Select(x => x.TenantId).ToArray());
            }

            return change(shard, "complete", RebuildByIdentityState.Completed);
        }

        /// <summary>The tenants of the plans each completion was given.</summary>
        public List<string[]> Completions { get; } = [];

        public Task BeginAbandonAsync(ShardName shard, CancellationToken token)
            => change(shard, "begin-abandon", RebuildByIdentityState.Abandoned);

        public Task AbandonAsync(ShardName shard, CancellationToken token)
        {
            lock (_lock)
            {
                Calls.Add("abandon");
                foreach (var key in _plans.Keys.Where(x => x.Shard == shard.Identity).ToArray()) _plans.Remove(key);
            }

            return Task.CompletedTask;
        }

        private Task change(ShardName shard, string name, RebuildByIdentityState state)
        {
            lock (_lock)
            {
                Calls.Add(name);
                foreach (var key in _plans.Keys.Where(x => x.Shard == shard.Identity).ToArray())
                {
                    _plans[key] = _plans[key] with { State = state };
                }
            }

            return Task.CompletedTask;
        }
    }
}
