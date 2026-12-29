using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Rebuild by tag fixtures

/// <summary>A second tag type that names a tally, for a projection that takes its identities from either.</summary>
public readonly record struct TallyAliasTag(Guid Value);

/// <summary>What the tag-identified projections of the rebuild suite recorded, by tally.</summary>
public static class RebuiltTallies
{
    /// <summary>Every (tally, sequence) that was applied, in order.</summary>
    public static readonly ConcurrentQueue<(Guid Tally, long Sequence)> Applied = new();

    /// <summary>The sequences <c>RaiseSideEffects</c> saw for each tally.</summary>
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<long>> SideEffects = new();

    /// <summary>
    /// The tally an event is for, from its tag. The document can't say: one that is folded from nothing gets its id
    /// after the fold. Only for an event with one <see cref="TallyTag" />.
    /// </summary>
    public static Guid TallyOf(IEvent @event)
        => ((TallyTag)@event.Tags!.First(x => x.TagType == typeof(TallyTag)).Value).Value;
}

/// <summary>
/// A tally for each value of <see cref="TallyTag" />: <c>IdentityFromTag</c>, over the events and the poison switch of
/// <see cref="ParkingTagTallyProjection" />.
/// </summary>
public partial class RebuildByTagTallyProjection : ComplianceBalanceProjectionBase
{
    public const string ProjectionName = "RebuildByTagTally";

    public RebuildByTagTallyProjection()
    {
        Name = ProjectionName;
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;

        // Small, so a handful of tallies already takes several pages
        Options.RebuildByIdentityPageSize = 2;

        IdentityFromTag<TallyTag>();
        IncludeType<TallyTicked>();
        IncludeType<TallyPoisoned>();
    }

    public void Apply(IEvent<TallyTicked> e, ComplianceBalance tally)
    {
        RebuiltTallies.Applied.Enqueue((RebuiltTallies.TallyOf(e), e.Sequence));
        tally.Amount++;
    }

    public void Apply(IEvent<TallyPoisoned> e, ComplianceBalance tally)
    {
        TallyPoison.ThrowIfPoisoned(RebuiltTallies.TallyOf(e));
        RebuiltTallies.Applied.Enqueue((RebuiltTallies.TallyOf(e), e.Sequence));
        tally.Amount++;
    }

    public override ValueTask RaiseSideEffects(ComplianceOperations operations, IEventSlice<ComplianceBalance> slice)
    {
        if (slice.Snapshot is { } tally)
        {
            foreach (var @event in slice.Events())
            {
                RebuiltTallies.SideEffects.GetOrAdd(tally.Id, _ => new()).Enqueue(@event.Sequence);
            }
        }

        return new ValueTask();
    }
}

/// <summary>Two <c>IdentityFromTag</c> rules: a tally's events carry one tag or the other.</summary>
public partial class RebuildByEitherTagTallyProjection : ComplianceBalanceProjectionBase
{
    public const string ProjectionName = "RebuildByEitherTagTally";

    public RebuildByEitherTagTallyProjection()
    {
        Name = ProjectionName;
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        IdentityFromTag<TallyTag>();
        IdentityFromTag<TallyAliasTag>();
        IncludeType<TallyTicked>();
    }

    public void Apply(TallyTicked e, ComplianceBalance tally) => tally.Amount++;
}

/// <summary>Grouped by tag and by stream, which this version rebuilds by sequence.</summary>
public partial class RebuildByTagOrStreamTallyProjection : ComplianceBalanceProjectionBase
{
    public const string ProjectionName = "RebuildByTagOrStreamTally";

    public RebuildByTagOrStreamTallyProjection()
    {
        Name = ProjectionName;
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        IdentityFromTag<TallyTag>();
        IdentityFromStream<TallyPoisoned>();
        IncludeType<TallyTicked>();
    }

    public void Apply(TallyTicked e, ComplianceBalance tally) => tally.Amount++;

    public void Apply(TallyPoisoned e, ComplianceBalance tally) => tally.Amount++;
}

#endregion

/// <summary>
/// Rebuilding a projection one identity at a time where an identity is a DCB tag value (jasperfx#1570): an
/// <c>IdentityFromTag&lt;TTag&gt;()</c> projection over the same plan and queue as
/// <see cref="RebuildByIdentityCompliance{TFixture,TOperations,TQuerySession}" />.
/// </summary>
/// <remarks>
/// <para>
/// A store enrolls by overriding <c>SupportsRebuildByIdentityFromTags</c> on its fixture and answering true for
/// <see cref="IdentityAccessClass.Tag" /> in <see cref="IEventStore.SupportsRebuildByIdentityFor" />. What differs from
/// streams is where the identities come from and how their events are read, so that is what these facts are about. The
/// rules of the plan, the queue and the page guards are the other suite's.
/// </para>
/// <para>
/// Every event goes into a stream of its own, so only the tag can bring a tally's events together.
/// </para>
/// </remarks>
[RequiresCapability("SupportsRebuildByIdentityFromTags")]
public abstract class RebuildByIdentityFromTagCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private const string Tally = RebuildByTagTallyProjection.ProjectionName;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private readonly List<Guid> _poisoned = [];

    private static Action<ComplianceStoreConfig> configure(string schema, Func<ProjectionBase> projection,
        bool conjoined = false)
        => config =>
        {
            config.SchemaName = schema;
            config.AddEventType<TallyTicked>();
            config.AddEventType<TallyPoisoned>();
            config.AddEventType<CounterNoted>();
            config.RegisterTagType<TallyTag>("tally");
            config.RegisterTagType<TallyAliasTag>("tally_alias");
            config.AddProjection(projection(), ProjectionLifecycle.Async);
            if (conjoined) config.ConjoinedEventTenancy = true;
        };

    private static readonly Action<ComplianceStoreConfig> _configuration =
        configure("compliance_rebuild_by_tag", () => new RebuildByTagTallyProjection());

    private static readonly Action<ComplianceStoreConfig> _eitherTagConfiguration =
        configure("compliance_rebuild_by_either_tag", () => new RebuildByEitherTagTallyProjection());

    private static readonly Action<ComplianceStoreConfig> _tagOrStreamConfiguration =
        configure("compliance_rebuild_by_tag_or_stream", () => new RebuildByTagOrStreamTallyProjection());

    private static readonly Action<ComplianceStoreConfig> _conjoinedConfiguration =
        configure("compliance_rebuild_by_tag_conjoined", () => new RebuildByTagTallyProjection(), true);

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    private void SkipUnlessSupported()
    {
        Assert.SkipUnless(theFixture.SupportsRebuildByIdentityFromTags,
            "This event store does not rebuild a tag-identified projection by identity (jasperfx#1570)");
        pauseOnErrors();
    }

    private void SkipUnlessSeveralValues()
        => Assert.SkipUnless(theFixture.SupportsSeveralValuesOfOneTagType,
            "This event store's tag storage keeps one value per tag type on an event");

    // Whatever the store's own defaults are, a fact that wants parking asks for it
    private void pauseOnErrors()
    {
        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Pause;
        Store.RebuildErrors.ApplyErrors = ProjectionErrorAction.Pause;
    }

    private async Task reconfigureAsync(Action<ComplianceStoreConfig> configuration)
    {
        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
        pauseOnErrors();
    }

    public override async ValueTask DisposeAsync()
    {
        foreach (var tally in _poisoned) TallyPoison.Off(tally);
        await base.DisposeAsync();
    }

    private void poison(Guid tally)
    {
        _poisoned.Add(tally);
        TallyPoison.On(tally);
    }

    private async Task<IEventDatabase> theDatabaseAsync() => (await EventStore.AllDatabases()).First();

    private ShardName shardFor(string projectionName)
        => EventStore.RegisteredShardNames().Single(x => x.Name == projectionName);

    private async Task<RebuildByIdentityStatus?> statusAsync(string projectionName = Tally)
        => await (await theDatabaseAsync()).ReadRebuildByIdentityStatusAsync(shardFor(projectionName), Cancellation);

    private async Task<long> progressAsync(string projectionName = Tally)
        => await (await theDatabaseAsync()).ProjectionProgressFor(shardFor(projectionName), Cancellation);

    // An event in a stream of its own, with these tags
    private async Task<Guid> appendAsync(object body, params object[] tags)
    {
        var stream = Guid.NewGuid();
        await using var session = OpenSession();
        var tagged = EventsFor(session).BuildEvent(body);

        // The array and not one by one: an object is taken for a tag of type object
        if (tags.Length > 0) tagged.WithTag(tags);
        EventsFor(session).StartStream(stream, tagged);
        await SaveChangesAsync(session);
        return stream;
    }

    private async Task tickAsync(Guid tally, int count = 1)
    {
        for (var i = 0; i < count; i++) await appendAsync(new TallyTicked([]), new TallyTag(tally));
    }

    // Tallies with 1, 2, 3, 1, 2 ... events, oldest first
    private async Task<Guid[]> talliesAsync(int count)
    {
        var tallies = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        for (var i = 0; i < count; i++) await tickAsync(tallies[i], i % 3 + 1);
        return tallies;
    }

    private async Task<int?> amountAsync(Guid tally)
    {
        await using var session = OpenSession();
        return (await LoadDocumentAsync<ComplianceBalance>(session, tally))?.Amount;
    }

    private async Task corruptAsync(params Guid[] tallies)
    {
        await using var session = OpenSession();
        foreach (var tally in tallies) StoreDocument(session, new ComplianceBalance { Id = tally, Amount = 999 });
        await SaveChangesAsync(session);
    }

    private async Task<IProjectionDaemon> aCaughtUpDaemonAsync()
    {
        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);
        return daemon;
    }

    private static List<Guid> talliesApplied()
        => RebuiltTallies.Applied.Select(x => x.Tally).Distinct().ToList();

    [Fact]
    public void the_store_says_that_it_can()
    {
        SkipUnlessSupported();
        EventStore.SupportsRebuildByIdentity.ShouldBeTrue();
        EventStore.SupportsRebuildByIdentityFor(IdentityAccessClass.Tag).ShouldBeTrue();
        EventStore.SupportsRebuildByIdentityFor(IdentityAccessClass.SingleStream).ShouldBeTrue();
        EventStore.SupportsRebuildByIdentityFor(IdentityAccessClass.Stream).ShouldBeTrue();
    }

    [Fact]
    public async Task every_tag_value_is_rebuilt_from_the_events_that_carry_it()
    {
        SkipUnlessSupported();

        var tallies = await talliesAsync(5);

        // Nobody's events: no tag, a tag of a type the projection doesn't group by, and a type it doesn't read
        await appendAsync(new TallyTicked([]));
        await appendAsync(new TallyTicked([]), new TallyAliasTag(Guid.NewGuid()));
        await appendAsync(new CounterNoted("not read by the projection"), new TallyTag(Guid.NewGuid()));

        var daemon = await aCaughtUpDaemonAsync();
        await corruptAsync(tallies);
        var ceiling = await progressAsync();

        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);

        for (var i = 0; i < tallies.Length; i++) (await amountAsync(tallies[i])).ShouldBe(i % 3 + 1);
        (await progressAsync()).ShouldBe(ceiling);

        var status = (await statusAsync()).ShouldNotBeNull("the projection was rebuilt by sequence");
        (status.State, status.Total, status.Completed, status.Failed)
            .ShouldBe((RebuildByIdentityState.Completed, 5, 5, 0));
        status.Ceiling.ShouldBe(ceiling);

        // The shard carries on from there, for a tally that was rebuilt and for a new one
        await daemon.StartAgentAsync(shardFor(Tally), Cancellation);
        var late = Guid.NewGuid();
        await tickAsync(tallies[0]);
        await tickAsync(late, 2);
        await WaitForNonStaleProjectionDataAsync(_timeout);
        (await amountAsync(tallies[0])).ShouldBe(2);
        (await amountAsync(late)).ShouldBe(2);
    }

    [Fact]
    public async Task the_most_recently_changed_tag_value_comes_first()
    {
        SkipUnlessSupported();

        var tallies = await talliesAsync(6);

        // The oldest becomes the most recently changed. An event the projection doesn't read is no change.
        await tickAsync(tallies[0]);
        await appendAsync(new CounterNoted("not read by the projection"), new TallyTag(tallies[1]));

        var daemon = await aCaughtUpDaemonAsync();
        RebuiltTallies.Applied.Clear();
        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);

        // The identities of one page may be folded at the same time, so the order is by page
        var order = talliesApplied();
        order.Take(2).ShouldBe([tallies[0], tallies[5]], ignoreOrder: true);
        order.Skip(2).Take(2).ShouldBe([tallies[4], tallies[3]], ignoreOrder: true);
        order.Skip(4).ShouldBe([tallies[2], tallies[1]], ignoreOrder: true);
    }

    // One event is in several identities, on one page and on different ones
    [Fact]
    public async Task an_event_with_several_values_goes_to_each_of_them()
    {
        SkipUnlessSupported();
        SkipUnlessSeveralValues();

        var tallies = await talliesAsync(3);
        await appendAsync(new TallyTicked([]), tallies.Select(x => (object)new TallyTag(x)).ToArray());

        var daemon = await aCaughtUpDaemonAsync();
        await corruptAsync(tallies);
        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);

        (await amountAsync(tallies[0])).ShouldBe(2);
        (await amountAsync(tallies[1])).ShouldBe(3);
        (await amountAsync(tallies[2])).ShouldBe(4);
        (await statusAsync()).ShouldNotBeNull().Total.ShouldBe(3);
    }

    // An identity is a value, whichever of the projection's tag types carries it
    [Fact]
    public async Task the_values_of_several_tag_types_are_one_set_of_identities()
    {
        SkipUnlessSupported();
        await reconfigureAsync(_eitherTagConfiguration);

        var both = Guid.NewGuid();
        var alias = Guid.NewGuid();
        await appendAsync(new TallyTicked([]), new TallyTag(both));
        await appendAsync(new TallyTicked([]), new TallyAliasTag(both));
        await appendAsync(new TallyTicked([]), new TallyAliasTag(alias));

        var daemon = await aCaughtUpDaemonAsync();
        await corruptAsync(both, alias);
        await daemon.RebuildProjectionAsync(RebuildByEitherTagTallyProjection.ProjectionName, _timeout, Cancellation);

        (await amountAsync(both)).ShouldBe(2);
        (await amountAsync(alias)).ShouldBe(1);
        (await statusAsync(RebuildByEitherTagTallyProjection.ProjectionName)).ShouldNotBeNull().Total.ShouldBe(2);
    }

    [Fact]
    public async Task a_projection_grouped_by_tag_and_by_stream_is_rebuilt_by_sequence()
    {
        SkipUnlessSupported();
        await reconfigureAsync(_tagOrStreamConfiguration);

        var tally = Guid.NewGuid();
        await tickAsync(tally);
        var stream = await appendAsync(new TallyPoisoned([]));

        var daemon = await aCaughtUpDaemonAsync();
        await daemon.RebuildProjectionAsync(RebuildByTagOrStreamTallyProjection.ProjectionName, _timeout,
            Cancellation);

        (await amountAsync(tally)).ShouldBe(1);
        (await amountAsync(stream)).ShouldBe(1);
        (await statusAsync(RebuildByTagOrStreamTallyProjection.ProjectionName)).ShouldBeNull();
    }

    [Fact]
    public async Task no_side_effects_until_the_shard_runs_again()
    {
        SkipUnlessSupported();

        var tally = Guid.NewGuid();
        await tickAsync(tally, 3);
        var daemon = await aCaughtUpDaemonAsync();

        // They do fire in normal running, or the assertion below would pass vacuously
        RebuiltTallies.SideEffects[tally].Count.ShouldBe(3);

        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);
        RebuiltTallies.SideEffects[tally].Count.ShouldBe(3);

        await daemon.StartAgentAsync(shardFor(Tally), Cancellation);
        await tickAsync(tally);
        await WaitForNonStaleProjectionDataAsync(_timeout);
        RebuiltTallies.SideEffects[tally].Count.ShouldBe(4);
    }

    // The queue is in terms of the tag, and so is what the shard has left to do after the ceiling
    [Fact]
    public async Task an_interrupted_rebuild_resumes_and_leaves_what_came_after_the_ceiling_to_the_shard()
    {
        SkipUnlessSupported();

        var oldest = Guid.NewGuid();
        await tickAsync(oldest, 2);
        var failing = Guid.NewGuid();
        await tickAsync(failing);
        await appendAsync(new TallyPoisoned([]), new TallyTag(failing));
        var newer = Guid.NewGuid();
        await tickAsync(newer, 3);
        var newest = Guid.NewGuid();
        await tickAsync(newest);

        var daemon = await aCaughtUpDaemonAsync();
        var ceiling = await progressAsync();

        poison(failing);
        await Should.ThrowAsync<Exception>(() => daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation));
        TallyPoison.Off(failing);

        var status = (await statusAsync()).ShouldNotBeNull();
        (status.State, status.Total, status.Completed).ShouldBe((RebuildByIdentityState.Rebuilding, 4, 2));
        (await amountAsync(newest)).ShouldBe(1);
        (await amountAsync(newer)).ShouldBe(3);
        (await amountAsync(failing)).ShouldBeNull();
        (await amountAsync(oldest)).ShouldBeNull();
        (await Should.ThrowAsync<ShardStartException>(() => daemon.StartAgentAsync(shardFor(Tally), Cancellation)))
            .Reason.ShouldBe(ShardStartFailureReason.RebuildIncomplete);

        // To one that is done, to one still queued, and to one the queue never heard of
        var late = Guid.NewGuid();
        await tickAsync(newest);
        await tickAsync(oldest);
        await tickAsync(late);

        RebuiltTallies.Applied.Clear();
        await daemon.ResumeRebuildAsync(Tally, null, _timeout, Cancellation);

        talliesApplied().ShouldBe([failing, oldest], ignoreOrder: true);
        (await progressAsync()).ShouldBe(ceiling);
        (await amountAsync(oldest)).ShouldBe(2);
        (await amountAsync(failing)).ShouldBe(2);
        (await amountAsync(newest)).ShouldBe(1);
        (await amountAsync(late)).ShouldBeNull();

        await daemon.StartAgentAsync(shardFor(Tally), Cancellation);
        await WaitForNonStaleProjectionDataAsync(_timeout);
        (await amountAsync(oldest)).ShouldBe(3);
        (await amountAsync(newest)).ShouldBe(2);
        (await amountAsync(late)).ShouldBe(1);
    }

    [Fact]
    public async Task a_failing_tag_value_is_parked_when_the_projection_parks()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsParkedIdentities,
            "This event store does not implement the parked-identity seams (marten#6003)");
        Assert.SkipUnless(Store.SupportsIdentityEventSource(IdentityEventSource.Tag),
            "This event store can't read one identity's events from the Tag source");

        var tallies = await talliesAsync(4);
        var failing = Guid.NewGuid();
        await tickAsync(failing);
        await appendAsync(new TallyPoisoned([]), new TallyTag(failing));
        var daemon = await aCaughtUpDaemonAsync();

        Store.ContinuousErrors.ApplyErrors = ProjectionErrorAction.Park;
        poison(failing);
        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);

        var status = (await statusAsync()).ShouldNotBeNull();
        (status.State, status.Completed, status.Failed).ShouldBe((RebuildByIdentityState.Completed, 4, 1));
        for (var i = 0; i < tallies.Length; i++) (await amountAsync(tallies[i])).ShouldBe(i % 3 + 1);
        (await amountAsync(failing)).ShouldBeNull();
        (await (await theDatabaseAsync()).FetchParkedIdentitiesAsync(
                new ParkedIdentityQuery { ProjectionName = Tally }, Cancellation))
            .ShouldHaveSingleItem().IdentityText.ShouldBe(ParkedIdentityText.Format(failing));

        // Replayed from its first event, although the rebuild left it no document
        TallyPoison.Off(failing);
        await daemon.StartAgentAsync(shardFor(Tally), Cancellation);
        await WaitForNonStaleProjectionDataAsync(_timeout);
        await daemon.ReplayParkedIdentityAsync(Tally, null, failing, Cancellation);
        (await amountAsync(failing)).ShouldBe(2);
    }

    // What a store's source has to give for tags, without the daemon
    [Fact]
    public async Task the_source_queues_tag_values_and_loads_their_events_with_the_tags()
    {
        SkipUnlessSupported();

        var tallies = await talliesAsync(3);
        await aCaughtUpDaemonAsync();
        await StopDaemonAsync();

        var ceiling = await progressAsync();
        var source = EventStore.RebuildByIdentitySourceFor(await theDatabaseAsync());
        var request = new RebuildByIdentityRequest(shardFor(Tally), ceiling,
            new IdentityAccess(IdentityAccessClass.Tag, "Every identity is a tag value"))
        {
            IdentityType = typeof(Guid),
            TagTypes = [typeof(TallyTag)],
            IncludeEventTags = true,
            EventTypes = [typeof(TallyTicked), typeof(TallyPoisoned)]
        };

        var plan = (await source.PrepareAsync(request, Cancellation)).ShouldHaveSingleItem();
        plan.Status.Total.ShouldBe(3);

        // The text of the value inside the tag
        var tickets = await source.NextIdentitiesAsync(plan, null, 10, Cancellation);
        tickets.Select(x => x.Identity).ShouldBe(tallies.Reverse().Select(x => x.ToString("D")));

        // Not what came after the ceiling
        await tickAsync(tallies[2]);

        var loaded = await source.LoadEventsAsync(plan, tickets, Cancellation);
        loaded.Select(x => x.Ticket).ShouldBe(tickets);
        loaded.Select(x => x.Events.Count).ShouldBe([3, 2, 1]);
        foreach (var (ticket, events) in loaded)
        {
            events.Select(x => x.Sequence).ShouldBeInOrder();
            events.ShouldAllBe(x => x.Sequence <= ceiling);

            // The projection slices by them, so events without their tags would belong to nobody
            events.ShouldAllBe(x => x.Tags != null && x.Tags.Any(t =>
                t.TagType == typeof(TallyTag) && ParkedIdentityText.Format(t.Value) == ticket.Identity));
        }

        await source.AbandonAsync(request.Shard, Cancellation);
    }

    [Fact]
    public async Task archived_events_are_left_out()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsArchivingStreams, "This event store can't archive a stream");

        var kept = Guid.NewGuid();
        await tickAsync(kept, 2);
        var gone = Guid.NewGuid();
        Guid[] archived =
        [
            await appendAsync(new TallyTicked([]), new TallyTag(kept)),
            await appendAsync(new TallyTicked([]), new TallyTag(gone))
        ];
        var daemon = await aCaughtUpDaemonAsync();

        await using (var session = OpenSession())
        {
            foreach (var stream in archived) EventsFor(session).ArchiveStream(stream);
            await SaveChangesAsync(session);
        }

        await WaitForNonStaleProjectionDataAsync(_timeout);
        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);

        (await amountAsync(kept)).ShouldBe(2);
        (await amountAsync(gone)).ShouldBeNull();
        (await statusAsync()).ShouldNotBeNull().Total.ShouldBe(1);
    }

    private async Task tickForAsync(string tenantId, Guid tally, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await using var session = Store.OpenSession(await theDatabaseAsync(), tenantId);
            var tagged = EventsFor(session).BuildEvent(new TallyTicked([]));
            tagged.WithTag(new TallyTag(tally));
            EventsFor(session).StartStream(Guid.NewGuid(), tagged);
            await SaveChangesAsync(session);
        }
    }

    private async Task<int?> amountForAsync(string tenantId, Guid tally)
    {
        await using var session = Store.OpenSession(await theDatabaseAsync(), tenantId);
        return (await LoadDocumentAsync<ComplianceBalance>(session, tally))?.Amount;
    }

    [Fact]
    public async Task one_value_in_two_tenants_is_two_identities()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsConjoinedEventTenancy, "This event store has no conjoined event tenancy");
        await reconfigureAsync(_conjoinedConfiguration);

        var shared = Guid.NewGuid();
        var red = Guid.NewGuid();
        await tickForAsync("red", shared, 3);
        await tickForAsync("blue", shared, 2);
        await tickForAsync("red", red, 1);

        var daemon = await aCaughtUpDaemonAsync();
        await daemon.RebuildProjectionAsync(Tally, _timeout, Cancellation);

        (await amountForAsync("red", shared)).ShouldBe(3);
        (await amountForAsync("blue", shared)).ShouldBe(2);
        (await amountForAsync("red", red)).ShouldBe(1);
        (await amountForAsync("blue", red)).ShouldBeNull();

        var plans = await (await theDatabaseAsync()).ReadRebuildByIdentityPlansAsync(shardFor(Tally), Cancellation);
        plans.Select(x => (x.TenantId, x.Total)).ShouldBe([("blue", 1L), ("red", 2L)], ignoreOrder: true);
        plans.ShouldAllBe(x => x.State == RebuildByIdentityState.Completed);
    }
}
