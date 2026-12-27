using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using Shouldly;

namespace InMemoryEventStoreTests;

/// <summary>
/// marten#6420: the parts of <see cref="AsyncOptions.StartWhenReleased" /> that need a real projection graph.
/// <c>ProjectionRolloutCompliance</c> covers the daemon.
/// </summary>
public class projection_versions_that_wait_for_a_release
{
    private readonly InMemoryDocumentStore theStore = new();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private void register(ProjectionLifecycle lifecycle)
    {
        var projection = new SingleStreamProjection<HeldTally, Guid> { Name = nameof(HeldTally) };
        projection.Options.StartWhenReleased();
        theStore.Projections.Add(projection, lifecycle);
    }

    [Fact]
    public void an_inline_projection_cannot_wait()
    {
        register(ProjectionLifecycle.Inline);

        Should.Throw<InvalidProjectionException>(() => theStore.Projections.AssertValidity(theStore))
            .Message.ShouldContain("Only an asynchronous projection");
    }

    [Fact]
    public void a_store_without_a_waiting_version_lists_every_shard()
    {
        theStore.Projections.Snapshot<HeldTally>(SnapshotLifecycle.Async);

        ((IEventStore)theStore).RegisteredShardNames().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task catching_up_leaves_a_held_version_alone()
    {
        register(ProjectionLifecycle.Async);

        var stream = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(stream, new HeldCounted());
            await session.SaveChangesAsync(Cancellation);
        }

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.CatchUpAsync(Cancellation);
        (await loadAsync(stream)).ShouldBeNull();

        await theStore.ProjectionRollouts.ReleaseAsync(nameof(HeldTally), token: Cancellation);
        await daemon.CatchUpAsync(Cancellation);
        (await loadAsync(stream)).ShouldNotBeNull().Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_held_version_can_be_waited_for_by_name()
    {
        register(ProjectionLifecycle.Async);

        await using var session = theStore.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), new HeldCounted());
        await session.SaveChangesAsync(Cancellation);

        // Not "no such projection": it is registered, and it is behind
        var result = await ((IEventStore)theStore).WaitForProjectionsAsync(new EventStorePosition(null, null, 1),
            [nameof(HeldTally)], 200.Milliseconds(), Cancellation);
        result.Status.ShouldBe(ProjectionWaitStatus.TimedOut);
    }

    private async Task<HeldTally?> loadAsync(Guid id)
    {
        await using var query = theStore.QuerySession();
        return await query.LoadAsync<HeldTally>(id, Cancellation);
    }
}

public record HeldCounted;

public partial class HeldTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(HeldCounted _) => Count++;
}
