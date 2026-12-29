using System.Diagnostics;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using Shouldly;

namespace InMemoryEventStoreTests;

public readonly record struct VisitDay(DateOnly Value);

public record VisitLogged(bool Unreadable = false);

/// <summary>Keyed by the raw date inside its tag.</summary>
public class DayOfVisits
{
    public DateOnly Id { get; set; }
    public int Visits { get; set; }
}

public partial class DayOfVisitsProjection : MultiStreamProjection<DayOfVisits, DateOnly>
{
    public DayOfVisitsProjection()
    {
        Options.RebuildStrategy = RebuildStrategy.ByIdentity;
        IdentityFromTag<VisitDay>();
    }

    public void Apply(VisitLogged e, DayOfVisits day)
    {
        if (e.Unreadable) throw new InvalidOperationException("nobody can read this entry");
        day.Visits++;
    }
}

/// <summary>
/// jasperfx#1570: what the shared <c>RebuildByIdentityFromTagCompliance</c> leaves out about tag identities, because it
/// needs this store's dead letters or a date for an identity.
/// </summary>
public class rebuilding_by_identity_from_tags : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly DateOnly Monday = new(2026, 12, 28);
    private static readonly DateOnly Tuesday = Monday.AddDays(1);

    private readonly InMemoryDocumentStore theStore = new();
    private IProjectionDaemon theDaemon = null!;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private ShardName theShard => theStore.AllShards().Single().Name;

    public async ValueTask InitializeAsync()
    {
        theStore.Events.AddEventType(typeof(VisitLogged));
        theStore.Events.RegisterTagType<VisitDay>("visit_day");
        theStore.Projections.Add(new DayOfVisitsProjection(), ProjectionLifecycle.Async);
        theDaemon = await theStore.BuildProjectionDaemonAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theDaemon.StopAllAsync();
        theDaemon.Dispose();
    }

    private async Task logAsync(VisitLogged visit, params DateOnly[] days)
    {
        await using var session = theStore.LightweightSession();
        var @event = session.Events.BuildEvent(visit);
        foreach (var day in days) @event.WithTag(new VisitDay(day));
        session.Events.StartStream(Guid.NewGuid(), @event);
        await session.SaveChangesAsync(Cancellation);
    }

    private async Task<int?> visitsOnAsync(DateOnly day)
    {
        await using var query = theStore.QuerySession();
        return (await query.LoadAsync<DayOfVisits>(day, Cancellation))?.Visits;
    }

    private async Task<RebuildByIdentityStatus> rebuildAsync()
    {
        await theDaemon.RebuildProjectionAsync(theShard.Name, Timeout, Cancellation);
        return (await (await theStore.AllDatabases()).Single().ReadRebuildByIdentityStatusAsync(theShard, Cancellation))
            .ShouldNotBeNull("the projection was rebuilt by sequence");
    }

    // A tag may hold a date, and a date is an identity, so the text of a ticket has to hold one too
    [Fact]
    public async Task an_identity_can_be_a_date()
    {
        await logAsync(new VisitLogged(), Monday);
        await logAsync(new VisitLogged(), Monday, Tuesday);

        var status = await rebuildAsync();

        (status.State, status.Total, status.Completed).ShouldBe((RebuildByIdentityState.Completed, 2, 2));
        (await visitsOnAsync(Monday)).ShouldBe(2);
        (await visitsOnAsync(Tuesday)).ShouldBe(1);
    }

    // As a rebuild by sequence records it: the event failed, however many identities it was for
    [Fact]
    public async Task an_event_that_fails_for_two_identities_has_one_dead_letter()
    {
        await logAsync(new VisitLogged(), Monday);
        await logAsync(new VisitLogged(), Tuesday);
        await logAsync(new VisitLogged(Unreadable: true), Monday, Tuesday);
        theStore.RebuildErrors.ApplyErrors = ProjectionErrorAction.Skip;

        (await rebuildAsync()).Completed.ShouldBe(2);

        (await visitsOnAsync(Monday)).ShouldBe(1);
        (await visitsOnAsync(Tuesday)).ShouldBe(1);

        // Written in the background: wait for the first, then a little longer for one too many
        var waited = Stopwatch.StartNew();
        while (theStore.DeadLetters(theShard, null).Count == 0 && waited.Elapsed < Timeout)
        {
            await Task.Delay(10, Cancellation);
        }

        await Task.Delay(100, Cancellation);
        theStore.DeadLetters(theShard, null).ShouldHaveSingleItem().EventSequence.ShouldBe(3);
    }
}
