using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.ContainerScoped;
using JasperFx.Events.Projections.Switchovers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Shouldly;

namespace InMemoryEventStoreTests.Copies;

/// <summary>jasperfx#1572: what else reads the progression, or changes it, beside a copy or retired documents.</summary>
public class copies_and_the_rest_of_the_daemon : CopiedTrips
{
    private async Task switchedAsync()
    {
        await StartNodeAndMoveAsync(2);
        await SpoilTheLiveDocumentsAsync<CopiedTrip>();
        await StartCopyAsync();
        await WaitUntilReadyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await MoveAsync(20);
        await WaitForTheLiveSideAsync();
    }

    [Fact]
    public async Task a_retired_row_is_not_lagging()
    {
        await switchedAsync();

        var check = new ProjectionLagHealthCheck(theStore.Projections.All,
            _ => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([TheDatabase]), new ProjectionLagHealthCheckSettings(5));
        (await check.CheckHealthAsync(new HealthCheckContext())).Status.ShouldBe(HealthStatus.Healthy);
    }

    [Fact]
    public async Task the_other_health_checks_see_only_the_live_side()
    {
        await StartNodeAndMoveAsync(4);
        await SpoilTheLiveDocumentsAsync<CopiedTrip>();
        await StartCopyAsync();
        await WaitUntilReadyAsync();
        theProjection.Poisoned[theTrips[0]] = true;
        await AppendAsync(theTrips[0], new TripPoisoned());
        await WaitForAsync(async () => (await StatusAsync()).NotReady.Any(x => x.Code == ProjectionCopyCodes.ParkedIdentities),
            "the parked identity is in the status");

        // The copy failed at the same event, or is about to
        var parked = await new ParkedIdentityHealthCheck(
                _ => ValueTask.FromResult<IReadOnlyList<IEventDatabase>>([TheDatabase]),
                _ => ValueTask.FromResult<IReadOnlyList<IProjectionDaemon>>([Nodes.Single()]))
            .CheckHealthAsync(new HealthCheckContext());
        parked.Status.ShouldBe(HealthStatus.Degraded);
        parked.Description!.ShouldStartWith("1 projection identity is parked");
        parked.Description!.ShouldNotContain("~copy");

        (await HighWaterMarkHealthCheck.ObserveFromProgressionAsync(TheDatabase, default))
            .Single().ShardName.ShouldBe(ShardState.HighWaterMark);
    }

    [Fact]
    public async Task waiting_for_a_projection_by_name_waits_for_the_live_one()
    {
        await switchedAsync();

        var position = new EventStorePosition(null, null, theStore.HighestEventSequence());
        var waited = await ((IEventStore)theStore).WaitForProjectionsAsync(position, ["Trips"], 5.Seconds());

        waited.Reached.ShouldBeTrue(waited.ToString());
        waited.Shards.Single().Shard.IsCopy.ShouldBeFalse();
    }

    [Fact]
    public async Task a_rebuild_in_place_after_a_switch_is_an_ordinary_one()
    {
        await switchedAsync();
        var retired = (await TheDatabase.FetchProjectionPositionsAsync("Trips~copy")).Single();

        await Nodes.Single().RebuildProjectionAsync("Trips", 30.Seconds(), default);
        await Nodes.Single().StartAllAsync();

        await MoveAsync(2);
        await AssertEveryEventCountedOnceAsync();
        await AssertTheDocumentsAreAsync(old: false);
        (await TheDatabase.FetchProjectionPositionsAsync("Trips~copy")).Single().ShouldBe(retired);
    }

    [Fact]
    public async Task a_live_shard_that_stops_and_starts_keeps_its_copy()
    {
        await StartNodeAndMoveAsync(2);
        await StartCopyAsync();
        await WaitUntilReadyAsync();

        var node = Nodes.Single();
        await node.StopAgentAsync("Trips:All");
        await MoveAsync(4);

        // Nothing goes past the live shard
        await Task.Delay(300);
        var live = await TheDatabase.ProjectionProgressFor(new ShardName("Trips", ShardName.All, 1));
        (await TheDatabase.FetchProjectionPositionsAsync("Trips~copy")).Single().Sequence.ShouldBe(live);

        await node.StartAgentAsync("Trips:All", default);
        await WaitUntilReadyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await AssertEveryEventCountedOnceAsync();
    }

    [Fact]
    public async Task a_node_builds_copies_in_so_many_databases_at_once()
    {
        await StartNodeAndMoveAsync(4);
        var projections = theStore.Projections;
        projections.MaxDatabasesBuildingSwitchovers = 2;

        // Two others
        projections.TryBeginBuildingCopies().ShouldBeTrue();
        projections.TryBeginBuildingCopies().ShouldBeTrue();
        projections.TryBeginBuildingCopies().ShouldBeFalse();

        await StartCopyAsync(x => x.MaxGap = 5);
        await WaitForAsync(async () => (await StatusAsync()).NotReady
            .Any(x => x.Code == ProjectionCopyCodes.WaitingForOtherDatabases), "it waits");
        (await TheDatabase.FetchProjectionPositionsAsync("Trips~copy")).ShouldBeEmpty();

        projections.EndBuildingCopies();
        await WaitUntilReadyAsync();

        // Following takes no place
        await WaitForAsync(() =>
        {
            if (!projections.TryBeginBuildingCopies()) return Task.FromResult(false);
            projections.EndBuildingCopies();
            return Task.FromResult(true);
        }, "its place is free again");
    }
}

/// <summary>
/// jasperfx#480 beside jasperfx#1572: version 2 has side effects only for events that version 1 has not processed, and a
/// switch in the middle of that changes nothing about it.
/// </summary>
public class a_new_version_behind_the_prior_one : CopiedTrips
{
    protected override uint TheVersion => 2;

    protected override void Configure(InMemoryProjectionGraph projections)
    {
        theProjection.Version = 2;
        theProjection.Options.BatchSize = 5;
        base.Configure(projections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task its_side_effects_begin_where_the_prior_version_stopped(bool priorGoesOn)
    {
        await MoveAsync(4);

        // Version 1 processed the first half, or everything and more is still to come
        var mark = priorGoesOn ? 24L : 10L;
        await ((IEventStore<IInMemoryDocumentSession, IInMemoryQuerySession>)theStore)
            .RewindSubscriptionProgressAsync(TheDatabase, "Trips:All", default, mark);
        theOwed = x => x > mark;

        await StartNodeAsync();
        await WaitForTheLiveSideAsync();
        await StartCopyAsync();
        await WaitUntilReadyAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await WaitForTheLiveSideAsync();
        await MoveAsync(3);

        await AssertEveryEventCountedOnceAsync();
    }
}

public class CopiedReader : CopiedDocument
{
    /// <summary>Did it ever read a trip that only the live tables have?</summary>
    public bool SawAnOldTrip { get; set; }

    public int TripsSeen { get; set; }
}

/// <summary>Reads the document that another member wrote in the batches before.</summary>
public partial class CopiedReaderProjection : SingleStreamProjection<CopiedReader, Guid>
{
    public CopiedReaderProjection()
    {
        Name = "Readers";
        IncludeType<TripMoved>();
    }

    public override async Task EnrichEventsAsync(SliceGroup<CopiedReader, Guid> group, IInMemoryQuerySession querySession,
        CancellationToken cancellation)
    {
        foreach (var slice in group.Slices)
        {
            if (await querySession.LoadAsync<CopiedTrip>(slice.Id, cancellation) is { } trip) slice.Reference(trip);
        }
    }

    public void Apply(IEvent<TripMoved> e, CopiedReader reader) => reader.Sequences.Add(e.Sequence);

    public void Apply(References<CopiedTrip> trip, CopiedReader reader)
    {
        reader.TripsSeen++;
        reader.SawAnOldTrip |= trip.Entity.IsOld;
    }
}

/// <summary>What the members of a composite may do, and the copy has to do the same way.</summary>
public class members_of_a_composite : CopiedTrips
{
    protected override string TheName => "Everything";

    protected override void Configure(InMemoryProjectionGraph projections)
    {
        // As with AddProjectionWithServices() on Marten: a new instance for every batch
        var services = new ServiceCollection().AddScoped<CopiedTotalProjection>().BuildServiceProvider();
        var withServices = ScopedAggregationWrapper.Build(services, typeof(CopiedTotalProjection), typeof(CopiedTotal),
            typeof(Guid), typeof(IInMemoryDocumentSession), typeof(IInMemoryQuerySession));
        withServices.Lifecycle = ProjectionLifecycle.Async;

        var composite = new CompositeProjection<IInMemoryDocumentSession, IInMemoryQuerySession>("Everything");
        composite.Options.BatchSize = 5;
        theProjection.Lifecycle = ProjectionLifecycle.Async;
        composite.StageFor(1).Add(theProjection);
        composite.StageFor(2).Add(new CopiedReaderProjection { Lifecycle = ProjectionLifecycle.Async });
        composite.StageFor(2).Add((IProjectionSource<IInMemoryDocumentSession, IInMemoryQuerySession>)withServices);
        projections.Add(composite, ProjectionLifecycle.Async);
    }

    [Fact]
    public async Task each_one_reads_and_writes_the_copy()
    {
        await StartNodeAndMoveAsync(3);
        await SpoilTheLiveDocumentsAsync<CopiedTrip>();
        await MoveAsync();
        await WaitForTheLiveSideAsync();

        // So the live one does see them
        foreach (var trip in theTrips) (await LoadAsync<CopiedReader>(trip))!.SawAnOldTrip.ShouldBeTrue();

        await StartCopyAsync();
        await WaitUntilReadyAsync();
        await MoveAsync();
        await WaitForTheLiveSideAsync();
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await MoveAsync(2);

        await AssertEveryEventCountedOnceAsync();
        Reported("Totals").ShouldBe(Reported("Trips"));
        foreach (var trip in theTrips)
        {
            var reader = (await LoadAsync<CopiedReader>(trip))!;
            reader.SawAnOldTrip.ShouldBeFalse();
            reader.TripsSeen.ShouldBeGreaterThan(0);

            // Its filter and that of the projection with services hold in the copy too
            reader.Sequences.ShouldBe(SequencesOf(trip, typeof(TripMoved)));
            (await LoadAsync<CopiedTotal>(trip))!.Sequences.ShouldBe(SequencesOf(trip, typeof(TripMoved)));
        }
    }
}

public class composites_that_have_no_copy : CopiedTrips
{
    protected override string TheName => "Everything";

    private CompositeProjection<IInMemoryDocumentSession, IInMemoryQuerySession> theComposite = null!;

    protected override void Configure(InMemoryProjectionGraph projections)
    {
        theComposite = new CompositeProjection<IInMemoryDocumentSession, IInMemoryQuerySession>("Everything");
        theProjection.Lifecycle = ProjectionLifecycle.Async;
        theComposite.StageFor(1).Add(theProjection);
        projections.Add(theComposite, ProjectionLifecycle.Async);
    }

    [Fact]
    public async Task one_that_keeps_unchanged_members()
    {
        theComposite.KeepUnchangedMembers = true;
        await StartNodeAndMoveAsync(2);

        var result = (await TheCopies.StartAsync(TheName)).Single();

        result.Succeeded.ShouldBeFalse();
        result.Problems.Single().Code.ShouldBe(ProjectionCopyCodes.UnsupportedProjection);
        (await RecordAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task one_inside_another()
    {
        var inner = new CompositeProjection<IInMemoryDocumentSession, IInMemoryQuerySession>("Inner");
        inner.StageFor(1).Add(new CopiedTotalProjection { Lifecycle = ProjectionLifecycle.Async });
        theComposite.StageFor(2).Add(inner);

        var result = (await TheCopies.StartAsync(TheName)).Single();

        result.Succeeded.ShouldBeFalse();
        result.Problems.Single().Code.ShouldBe(ProjectionCopyCodes.UnsupportedProjection);
        result.Problems.Single().Member.ShouldBe("Inner");
        (await RecordAsync()).ShouldBeNull();
    }
}

/// <summary>
/// jasperfx#1579 in a copy: when one event of a page is skipped, the page is built again without it, and the other events
/// must not go twice into documents that are cached.
/// </summary>
public class a_copy_that_skips_an_event : CopiedTrips
{
    protected override void Configure(InMemoryProjectionGraph projections)
    {
        projections.Errors.ApplyErrors = ProjectionErrorAction.Skip;
        projections.RebuildErrors.ApplyErrors = ProjectionErrorAction.Skip;
        theProjection.Options.CacheLimitPerTenant = 100;
        theProjection.Options.BatchSize = 12;
        base.Configure(projections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task the_other_events_are_applied_once(bool whileItFollows)
    {
        await StartNodeAndMoveAsync(3);
        theProjection.Poisoned[theTrips[1]] = true;
        if (whileItFollows)
        {
            await StartCopyAsync();
            await WaitUntilReadyAsync();
        }

        // The live side skips it as well
        await AppendAsync(theTrips[1], new TripPoisoned());
        await MoveAsync(3);
        await WaitForTheLiveSideAsync();

        if (!whileItFollows) await StartCopyAsync();
        await WaitUntilReadyAsync();
        await WaitForAsync(async () => (await StatusAsync()).Shards.Single().SkippedByCopy == 1, "the copy skipped it");
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await MoveAsync(2);
        await WaitForTheLiveSideAsync();

        foreach (var trip in theTrips)
        {
            (await LoadAsync<CopiedTrip>(trip))!.Sequences
                .ShouldBe(SequencesOf(trip, typeof(TripMoved), typeof(TripNoted)));
        }
    }
}

/// <summary>The same in a composite, where the batch of all members is thrown away and built again.</summary>
public class a_copy_of_a_composite_that_skips_an_event : CopiedTrips
{
    protected override string TheName => "Everything";

    protected override void Configure(InMemoryProjectionGraph projections)
    {
        projections.Errors.ApplyErrors = ProjectionErrorAction.Skip;
        theProjection.Options.CacheLimitPerTenant = 100;
        theProjection.Lifecycle = ProjectionLifecycle.Async;

        var composite = new CompositeProjection<IInMemoryDocumentSession, IInMemoryQuerySession>("Everything");
        composite.Options.BatchSize = 12;
        composite.StageFor(1).Add(theProjection);
        composite.StageFor(2).Add(new CopiedTotalProjection { Lifecycle = ProjectionLifecycle.Async });
        projections.Add(composite, ProjectionLifecycle.Async);
    }

    [Fact]
    public async Task the_other_events_are_applied_once_in_every_member()
    {
        await StartNodeAndMoveAsync(3);
        theProjection.Poisoned[theTrips[1]] = true;
        await StartCopyAsync();
        await WaitUntilReadyAsync();

        await AppendAsync(theTrips[1], new TripPoisoned());
        await MoveAsync(3);
        await WaitForTheLiveSideAsync();
        await WaitUntilReadyAsync();
        await WaitForAsync(async () => (await StatusAsync()).Shards.Single().SkippedByCopy == 1, "the copy skipped it");
        (await StatusAsync()).Notices.Single(x => x.Code == ProjectionCopyCodes.SkippedEvents).Member.ShouldBe("Trips");
        (await SwitchAsync()).Succeeded.ShouldBeTrue();
        await MoveAsync(2);
        await WaitForTheLiveSideAsync();

        foreach (var trip in theTrips)
        {
            (await LoadAsync<CopiedTrip>(trip))!.Sequences
                .ShouldBe(SequencesOf(trip, typeof(TripMoved), typeof(TripNoted)));
            (await LoadAsync<CopiedTotal>(trip))!.Sequences.ShouldBe(SequencesOf(trip, typeof(TripMoved)));
        }

        Reported("Trips").ShouldBe(Reported("Totals"));
    }
}
