using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using Polly.Retry;
using Shouldly;

namespace InMemoryEventStoreTests;

/// <summary>
/// jasperfx#1321: what the shared <c>RebuildByIdentityCompliance</c> leaves out because it needs this store's own hooks:
/// archived and unreadable events, transient failures and parking limits.
/// </summary>
public class rebuilding_by_identity : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly List<Guid> theStreams = new();
    private InMemoryDocumentStore theStore = null!;
    private IProjectionDaemon? theDaemon;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var stream in theStreams) FlakyFaults.Forget(stream);

        if (theDaemon != null)
        {
            await theDaemon.StopAllAsync();
            theDaemon.Dispose();
        }
    }

    private ShardName theShard => theStore.AllShards().Single().Name;

    private IEventDatabase theDatabase => theStore.AllDatabases().GetAwaiter().GetResult().Single();

    private async Task<Guid[]> aStoreAsync(int streams, Action<InMemoryProjectionGraph>? configure = null,
        Action<AsyncOptions>? options = null, SnapshotLifecycle lifecycle = SnapshotLifecycle.Async)
    {
        var services = new ServiceCollection();
        services.AddInMemoryStoreForPrototyping(store =>
        {
            store.ConfigureEvents(e => e.AddEventType(typeof(Flaky)));
            store.ConfigureProjections(g =>
            {
                g.DefaultRebuildStrategy = RebuildStrategy.ByIdentity;
                g.Snapshot<FlakyTally>(lifecycle);
                options?.Invoke(g.All.OfType<ProjectionBase>().Single().Options);
                configure?.Invoke(g);
            });
        });

        theStore = services.BuildServiceProvider().GetRequiredService<InMemoryDocumentStore>();

        var ids = Enumerable.Range(0, streams).Select(_ => Guid.NewGuid()).ToArray();
        theStreams.AddRange(ids);
        foreach (var id in ids) await appendAsync(id);

        theDaemon = await theStore.BuildProjectionDaemonAsync();
        return ids;
    }

    private async Task appendAsync(Guid id)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(id, new Flaky());
        await session.SaveChangesAsync(Cancellation);
    }

    private async Task<int?> appliedAsync(Guid id)
    {
        await using var query = theStore.QuerySession();
        return (await query.LoadAsync<FlakyTally>(id, Cancellation))?.Applied;
    }

    private Task rebuildAsync() => theDaemon!.RebuildProjectionAsync<FlakyTally>(Timeout, Cancellation);

    private async Task<RebuildByIdentityStatus> statusAsync()
        => (await theDatabase.ReadRebuildByIdentityStatusAsync(theShard, Cancellation)).ShouldNotBeNull();

    [Fact]
    public async Task the_stores_default_applies_and_archived_events_are_left_out()
    {
        var ids = await aStoreAsync(3);
        await using (var session = theStore.QuerySession())
        {
            // This store can't archive a stream, but it filters on the flag
            foreach (var @event in await session.Events.FetchStreamAsync(ids[1], token: Cancellation))
            {
                @event.IsArchived = true;
            }
        }

        await rebuildAsync();

        (await statusAsync()).Total.ShouldBe(2);
        (await appliedAsync(ids[0])).ShouldBe(1);
        (await appliedAsync(ids[1])).ShouldBeNull();
    }

    // An inline projection is written with the events. Nothing stops it during a rebuild by identity or while an
    // unfinished one waits, and nothing applies the events after the ceiling, so a resumed rebuild would write
    // documents that end at the ceiling over newer ones.
    [Fact]
    public async Task an_inline_projection_is_rebuilt_by_sequence()
    {
        var ids = await aStoreAsync(3, lifecycle: SnapshotLifecycle.Inline);

        await rebuildAsync();

        foreach (var id in ids) (await appliedAsync(id)).ShouldBe(1);

        // An inline projection is not among the store's shards
        var shard = new ShardName(nameof(FlakyTally));
        (await theDatabase.ReadRebuildByIdentityStatusAsync(shard, Cancellation)).ShouldBeNull();
        (await theDatabase.ProjectionProgressFor(shard, Cancellation)).ShouldBe(0);
    }

    // What a caller sees of a rebuild that ran out of time is the same either way: a timeout, not a cancellation
    // nobody asked for
    [Theory]
    [InlineData(RebuildStrategy.ByIdentity)]
    [InlineData(RebuildStrategy.BySequence)]
    public async Task a_rebuild_that_runs_out_of_time_throws_a_timeout(RebuildStrategy strategy)
    {
        var ids = await aStoreAsync(3, g =>
        {
            g.DefaultRebuildStrategy = strategy;
            g.RebuildErrors.ApplyErrors = ProjectionErrorAction.Skip;
        }, x =>
        {
            x.RebuildByIdentityPageSize = 1;
            x.BatchSize = 1;
        });

        // Every stream takes longer than the timeout to apply
        foreach (var id in ids)
        {
            FlakyFaults.Fail(id, 1, () =>
            {
                Thread.Sleep(700);
                return new InvalidOperationException("slow, then skipped");
            });
        }

        var failure = await Should.ThrowAsync<TimeoutException>(() =>
            theDaemon!.RebuildProjectionAsync<FlakyTally>(TimeSpan.FromMilliseconds(300), Cancellation));

        var status = await theDatabase.ReadRebuildByIdentityStatusAsync(theShard, Cancellation);
        if (strategy == RebuildStrategy.BySequence)
        {
            status.ShouldBeNull();
            return;
        }

        // By identity the queue is kept, and the caller is told how to go on
        failure.Message.ShouldContain("ResumeRebuildAsync()");
        status.ShouldNotBeNull().State.ShouldBe(RebuildByIdentityState.Rebuilding);

        await theDaemon!.ResumeRebuildAsync(theShard.Name, null, Timeout, Cancellation);
        (await statusAsync()).State.ShouldBe(RebuildByIdentityState.Completed);
    }

    [Fact]
    public async Task a_projection_from_a_floor_is_rebuilt_by_sequence()
    {
        var ids = await aStoreAsync(3, options: x => x.SubscribeFromSequence(2));

        await rebuildAsync();

        (await theDatabase.ReadRebuildByIdentityStatusAsync(theShard, Cancellation)).ShouldBeNull();
        (await appliedAsync(ids[0])).ShouldBeNull();
        (await appliedAsync(ids[2])).ShouldBe(1);
    }

    [Fact]
    public async Task a_page_whose_build_fails_transiently_is_built_again()
    {
        var ids = await aStoreAsync(3, g => g.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause);
        theStore.ResiliencePipeline = new ResiliencePipelineBuilder().AddRetry(new RetryStrategyOptions
        {
            ShouldHandle = new PredicateBuilder().Handle<TimeoutException>(),
            MaxRetryAttempts = 2,
            Delay = TimeSpan.Zero
        }).Build();

        FlakyFaults.Fail(ids[1], 1, () => new TimeoutException());
        await rebuildAsync();

        foreach (var id in ids) (await appliedAsync(id)).ShouldBe(1);
        (await statusAsync()).Completed.ShouldBe(3);
    }

    [Fact]
    public async Task an_unreadable_event_stops_the_rebuild_or_is_skipped()
    {
        var ids = await aStoreAsync(3, g => g.RebuildErrors.SerializationErrors = ProjectionErrorAction.Pause);
        theStore.MarkEventUnreadable(2);

        await Should.ThrowAsync<Exception>(rebuildAsync);
        (await statusAsync()).State.ShouldBe(RebuildByIdentityState.Rebuilding);

        theStore.RebuildErrors.SerializationErrors = ProjectionErrorAction.Skip;
        await theDaemon!.ResumeRebuildAsync(theShard.Name, null, Timeout, Cancellation);

        (await statusAsync()).State.ShouldBe(RebuildByIdentityState.Completed);
        (await appliedAsync(ids[0])).ShouldBe(1);
        (await appliedAsync(ids[1])).ShouldBeNull();
        (await deadLettersAsync(1)).Single().EventSequence.ShouldBe(2);
    }

    // The daemon writes dead letters in the background. Wait for as many as are expected, then a little longer for
    // one too many.
    private async Task<IReadOnlyList<DeadLetterEvent>> deadLettersAsync(int expected)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (theStore.DeadLetters(theShard, null).Count < expected && waited.Elapsed < Timeout)
        {
            await Task.Delay(20, Cancellation);
        }

        await Task.Delay(250, Cancellation);
        return theStore.DeadLetters(theShard, null);
    }

    // The source only reports what it left out. Were it to record the dead letter when it loads, a page that is
    // loaded again would record it again.
    [Fact]
    public async Task an_unreadable_event_is_dead_lettered_once_however_often_its_page_is_loaded()
    {
        var ids = await aStoreAsync(3, g =>
        {
            g.RebuildErrors.SerializationErrors = ProjectionErrorAction.Skip;
            g.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
            g.Errors.ApplyErrors = ProjectionErrorAction.Pause;
        });
        theStore.MarkEventUnreadable(2);

        // All three are one page. It is loaded, fails on another identity, and is loaded again by the resume.
        FlakyFaults.Fail(ids[0], 1, () => new InvalidOperationException("a bug in the projection"));
        await Should.ThrowAsync<ApplyEventException>(rebuildAsync);
        theStore.DeadLetters(theShard, null).ShouldBeEmpty();

        await theDaemon!.ResumeRebuildAsync(theShard.Name, null, Timeout, Cancellation);

        (await statusAsync()).State.ShouldBe(RebuildByIdentityState.Completed);
        var letter = (await deadLettersAsync(1)).ShouldHaveSingleItem();
        letter.EventSequence.ShouldBe(2);
        letter.ExceptionType.ShouldBe(typeof(EventDeserializationFailureException).FullName);
    }

    #region one plan for each tenant

    // This store has no conjoined tenancy to configure, but a session of another tenant writes that tenant's events,
    // and its one shard reads them all. That is what a conjoined store's shard does.
    private async Task<Guid> aStreamOfAsync(string tenantId)
    {
        var id = Guid.NewGuid();
        theStreams.Add(id);
        await using var session = theStore.LightweightSession(tenantId);
        session.Events.Append(id, new Flaky());
        await session.SaveChangesAsync(Cancellation);
        return id;
    }

    private async Task<int?> appliedOfAsync(string tenantId, Guid id)
    {
        await using var query = theStore.QuerySession(tenantId);
        return (await query.LoadAsync<FlakyTally>(id, Cancellation))?.Applied;
    }

    private Task<IReadOnlyList<RebuildByIdentityStatus>> plansAsync()
        => theDatabase.ReadRebuildByIdentityPlansAsync(theShard, Cancellation);

    [Fact]
    public async Task every_tenant_with_streams_has_a_plan_of_its_own()
    {
        await aStoreAsync(0, options: x => x.RebuildByIdentityPageSize = 2);
        var red = new[] { await aStreamOfAsync("red"), await aStreamOfAsync("red"), await aStreamOfAsync("red") };
        var blue = await aStreamOfAsync("blue");

        await rebuildAsync();

        var plans = await plansAsync();
        plans.Select(x => x.TenantId).ShouldBe(["blue", "red"]);
        plans.Select(x => (x.Total, x.Completed)).ShouldBe([(1, 1), (3, 3)]);
        plans.ShouldAllBe(x => x.State == RebuildByIdentityState.Completed && x.Ceiling == 4 && x.Plans == 1);
        plans[0].StartedAt.ShouldBe(plans[1].StartedAt);

        // The shard's status is its plans taken together
        var status = await statusAsync();
        status.ShouldBe(RebuildByIdentityStatus.RollUp(theShard, plans.ToArray()));
        (status.Total, status.Completed, status.Plans, status.TenantId).ShouldBe((4, 4, 2, null));
        (await theDatabase.ProjectionProgressFor(theShard, Cancellation)).ShouldBe(4);

        // This store doesn't keep one tenant's documents from another, so only that they are there
        foreach (var id in red) (await appliedOfAsync("red", id)).ShouldBe(1);
        (await appliedOfAsync("blue", blue)).ShouldBe(1);
    }

    // The shard has one progression, so it moves when the last tenant is done and not before
    [Fact]
    public async Task one_tenant_that_fails_keeps_the_shard_waiting_and_a_resume_finishes_every_tenant()
    {
        await aStoreAsync(0, g =>
        {
            g.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
            g.Errors.ApplyErrors = ProjectionErrorAction.Pause;
        });
        var blue = await aStreamOfAsync("blue");
        var red = new[] { await aStreamOfAsync("red"), await aStreamOfAsync("red") };

        FlakyFaults.Fail(red[0], 1, () => new InvalidOperationException("a bug in the projection"));
        await Should.ThrowAsync<ApplyEventException>(rebuildAsync);

        // Blue's plan has nothing left, and it is not completed while red's is not
        var plans = await plansAsync();
        plans.Select(x => (x.TenantId, x.State, x.Remaining)).ShouldBe([
            ("blue", RebuildByIdentityState.Rebuilding, 0L), ("red", RebuildByIdentityState.Rebuilding, 2L)
        ]);
        (await appliedOfAsync("blue", blue)).ShouldBe(1);
        (await theDatabase.ProjectionProgressFor(theShard, Cancellation)).ShouldBe(0);
        (await statusAsync()).IsUnfinished.ShouldBeTrue();
        (await Should.ThrowAsync<ShardStartException>(() => theDaemon!.StartAgentAsync(theShard, Cancellation)))
            .Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);

        await theDaemon!.ResumeRebuildAsync(theShard.Name, null, Timeout, Cancellation);

        (await plansAsync()).ShouldAllBe(x => x.State == RebuildByIdentityState.Completed && x.Remaining == 0);
        (await theDatabase.ProjectionProgressFor(theShard, Cancellation)).ShouldBe(3);
        foreach (var id in red) (await appliedOfAsync("red", id)).ShouldBe(1);
    }

    [Fact]
    public async Task a_plan_finishes_only_its_own_tenants_identities_and_the_shard_completes_as_a_whole()
    {
        await aStoreAsync(0);
        await aStreamOfAsync("blue");
        await aStreamOfAsync("red");
        var source = theStore.RebuildByIdentitySourceFor(theDatabase);
        var plans = await source.PrepareAsync(
            new RebuildByIdentityRequest(theShard, 2, IdentityAccess.SingleStream) { IdentityType = typeof(Guid) },
            Cancellation);
        var bluePlan = plans.Single(x => x.TenantId == "blue");
        var redPlan = plans.Single(x => x.TenantId == "red");
        var blueTicket = (await source.NextIdentitiesAsync(bluePlan, null, 5, Cancellation)).ShouldHaveSingleItem();
        var redTicket = (await source.NextIdentitiesAsync(redPlan, null, 5, Cancellation)).ShouldHaveSingleItem();

        // Each queue is numbered from 1, so the ordinal alone would pass for the other tenant's
        (blueTicket.Ordinal, redTicket.Ordinal).ShouldBe((1, 1));

        async Task commitAsync(RebuildByIdentityPlan plan, RebuildIdentityTicket ticket)
        {
            var range = new EventRange(theShard, 2) { WritesProgression = false, Events = [] };
            await using var batch = await theStore.StartProjectionBatchAsync(range, theDatabase,
                ShardExecutionMode.Rebuild, new AsyncOptions(), Cancellation);
            source.EnlistCompletion(batch, plan, [new RebuildIdentityOutcome(ticket, 1)]);
            await batch.ExecuteAsync(Cancellation);
        }

        await Should.ThrowAsync<InvalidOperationException>(() => commitAsync(bluePlan, redTicket));
        await commitAsync(bluePlan, blueTicket);

        await Should.ThrowAsync<InvalidOperationException>(() => source.CompleteAsync(plans, Cancellation));
        (await theDatabase.ProjectionProgressFor(theShard, Cancellation)).ShouldBe(0);

        await commitAsync(redPlan, redTicket);
        await source.CompleteAsync(plans, Cancellation);

        (await plansAsync()).ShouldAllBe(x => x.State == RebuildByIdentityState.Completed);
        (await theDatabase.ProjectionProgressFor(theShard, Cancellation)).ShouldBe(2);
    }

    // The shared suite checks this for one tenant here, and for several only on a store with conjoined tenancy
    [Fact]
    public async Task abandoning_empties_the_queue_of_every_tenants_plan()
    {
        await aStoreAsync(0);
        await aStreamOfAsync("blue");
        await aStreamOfAsync("red");
        await aStreamOfAsync("red");
        var source = theStore.RebuildByIdentitySourceFor(theDatabase);
        var plans = await source.PrepareAsync(
            new RebuildByIdentityRequest(theShard, 3, IdentityAccess.SingleStream) { IdentityType = typeof(Guid) },
            Cancellation);
        theStore.RebuildPlansFor(theShard).Select(x => x.Pending.Count).ShouldBe([1, 2]);

        await source.BeginAbandonAsync(theShard, Cancellation);

        var rows = theStore.RebuildPlansFor(theShard);
        rows.Count.ShouldBe(2);
        rows.ShouldAllBe(x => x.Pending.Count == 0 && x.Status.State == RebuildByIdentityState.Abandoned);
        foreach (var plan in plans)
        {
            (await source.NextIdentitiesAsync(plan, null, 10, Cancellation)).ShouldBeEmpty();
        }

        // The plans stay, and so does the refusal
        (await statusAsync()).State.ShouldBe(RebuildByIdentityState.Abandoned);
    }

    #endregion

    [Fact]
    public async Task the_source_reports_an_unreadable_event_it_skipped_and_records_nothing()
    {
        var ids = await aStoreAsync(2);
        theStore.MarkEventUnreadable(1);
        var source = theStore.RebuildByIdentitySourceFor(theDatabase);
        var plan = (await source.PrepareAsync(
            new RebuildByIdentityRequest(theShard, 2, IdentityAccess.SingleStream)
            {
                IdentityType = typeof(Guid),
                ErrorHandling = new ErrorHandlingOptions { SerializationErrors = ProjectionErrorAction.Skip }
            }, Cancellation)).ShouldHaveSingleItem();

        var tickets = await source.NextIdentitiesAsync(plan, null, 5, Cancellation);
        var loaded = await source.LoadEventsAsync(plan, tickets, Cancellation);

        // Newest first: the readable stream, then the one whose only event can't be read
        loaded[0].Events.Count.ShouldBe(1);
        loaded[0].Unreadable.ShouldBeEmpty();
        loaded[1].Ticket.Identity.ShouldBe(ids[0].ToString("D"));
        loaded[1].Events.ShouldBeEmpty();
        var unreadable = loaded[1].Unreadable.ShouldHaveSingleItem();
        unreadable.Sequence.ShouldBe(1);
        unreadable.StreamId.ShouldBe(ids[0]);
        unreadable.Exception.ShouldBeOfType<EventDeserializationFailureException>();

        theStore.DeadLetters(theShard, null).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_failure_is_counted_on_its_ticket()
    {
        var ids = await aStoreAsync(2);
        theStore.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
        theStore.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Pause;
        FlakyFaults.Fail(ids[0], int.MaxValue, () => new InvalidOperationException("a bug in the projection"));

        (await Should.ThrowAsync<ApplyEventException>(rebuildAsync)).InnerException!.Message
            .ShouldBe("a bug in the projection");
        await Should.ThrowAsync<ApplyEventException>(() =>
            theDaemon!.ResumeRebuildAsync(theShard.Name, null, Timeout, Cancellation));

        var row = theStore.RebuildPlanFor(theShard).ShouldNotBeNull();
        row.Pending.Values.Single(x => x.Identity == ids[0].ToString("D")).Attempts.ShouldBe(2);
        row.Errors.Values.Single().ShouldContain("a bug in the projection");
    }

    // A fault in the projection fails every identity. Parking them all would "finish" the rebuild with no documents.
    [Fact]
    public async Task a_page_that_mostly_fails_stops_the_rebuild_instead_of_parking()
    {
        var ids = await aStoreAsync(4, g =>
        {
            g.Errors.ApplyErrors = ProjectionErrorAction.Park;
            g.Errors.ParkedTripMinimum = 3;
            g.Errors.ParkedTripFraction = 0.5;
        });
        foreach (var id in ids) FlakyFaults.Fail(id, int.MaxValue, () => new InvalidOperationException("a bug"));

        await Should.ThrowAsync<ParkedLimitReachedException>(rebuildAsync);

        (await statusAsync()).ShouldSatisfyAllConditions(
            x => x.State.ShouldBe(RebuildByIdentityState.Rebuilding), x => x.Failed.ShouldBe(0));
        (await theDatabase.FetchParkedIdentitiesAsync(new ParkedIdentityQuery(), Cancellation)).ShouldBeEmpty();
    }

    [Fact]
    public async Task the_parking_limit_counts_what_earlier_pages_parked()
    {
        var ids = await aStoreAsync(4, g =>
        {
            g.Errors.ApplyErrors = ProjectionErrorAction.Park;
            g.Errors.MaxParkedIdentitiesPerShard = 1;
        }, x => x.RebuildByIdentityPageSize = 1);

        // The newest is parked, the next one is over the limit
        FlakyFaults.Fail(ids[3], int.MaxValue, () => new InvalidOperationException("a bug"));
        FlakyFaults.Fail(ids[2], int.MaxValue, () => new InvalidOperationException("a bug"));

        await Should.ThrowAsync<ParkedLimitReachedException>(rebuildAsync);

        var status = await statusAsync();
        status.Failed.ShouldBe(1);
        status.Remaining.ShouldBe(3);
    }
}
