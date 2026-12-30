using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using Shouldly;

namespace InMemoryEventStoreTests;

/// <summary>The in-memory store has no composite of its own, and needs none: the base class runs on any store.</summary>
public class InMemoryComposite(string name) : CompositeProjection<IInMemoryDocumentSession, IInMemoryQuerySession>(name)
{
    public InMemoryComposite With(ProjectionBase member, int stage = 1)
    {
        member.Lifecycle = ProjectionLifecycle.Async;
        member.AssembleAndAssertValidity();
        StageFor(stage).Add((IProjectionSource<IInMemoryDocumentSession, IInMemoryQuerySession>)member);
        return this;
    }
}

public partial class FlakyTallyProjection : SingleStreamProjection<FlakyTally, Guid>
{
    public FlakyTallyProjection()
    {
        // What the documentation tells you to do for a member that a later stage reads
        Options.CacheLimitPerTenant = 100;
    }

    public override ValueTask RaiseSideEffects(IInMemoryDocumentSession operations, IEventSlice<FlakyTally> slice)
    {
        if (slice.Snapshot != null && slice.Events().Any(x => x.Data is Flaky))
        {
            slice.AppendEvent(new FlakyTallied(slice.Snapshot.Id));
        }

        return new ValueTask();
    }
}

public record FlakyTallied(Guid Id);

/// <summary>What a later stage was told about each <see cref="FlakyTally" />.</summary>
public class FlakyTallyCopy
{
    public Guid Id { get; set; }
    public int Updates { get; set; }
}

public partial class FlakyTallyCopyProjection : MultiStreamProjection<FlakyTallyCopy, Guid>
{
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> Poisoned = new();

    public FlakyTallyCopyProjection()
    {
        Name = "FlakyTallyCopy";
        Identity<Updated<FlakyTally>>(x => x.Entity.Id);
    }

    public void Apply(Updated<FlakyTally> e, FlakyTallyCopy copy)
    {
        if (Poisoned.ContainsKey(e.Entity.Id)) throw new InvalidOperationException("a bug in the projection");
        copy.Updates++;
    }
}

/// <summary>
/// A member of a composite that skips a failing event is built again without it. The build that failed must leave
/// nothing behind: not in the member's aggregate cache, which a member fills while it builds so that a later stage can
/// read it, and not in the batch it shares with the other members.
/// </summary>
public class skipping_a_failing_event_in_a_composite : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly InMemoryDocumentStore theStore = new();
    private readonly List<Guid> theStreams = new();
    private InMemoryEventDatabase theDatabase = null!;
    private IProjectionDaemon? theDaemon;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        theStore.Events.AddEventType(typeof(Flaky));
        theStore.Events.AddEventType(typeof(FlakyTallied));
        theStore.Projections.Errors.ApplyErrors = ProjectionErrorAction.Skip;
        theDatabase = (InMemoryEventDatabase)(await theStore.AllDatabases()).Single();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var stream in theStreams)
        {
            FlakyFaults.Forget(stream);
            FlakyTallyCopyProjection.Poisoned.TryRemove(stream, out _);
        }

        if (theDaemon != null)
        {
            await theDaemon.StopAllAsync();
            theDaemon.Dispose();
        }
    }

    private async Task<Guid[]> threeStreamsAsync()
    {
        var streams = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        theStreams.AddRange(streams);

        await using var session = theStore.LightweightSession();
        foreach (var stream in streams) session.Events.StartStream<FlakyTally>(stream, new Flaky());
        await session.SaveChangesAsync(Cancellation);
        return streams;
    }

    private async Task runAsync(InMemoryComposite composite)
    {
        theStore.Projections.Add(composite, ProjectionLifecycle.Async);
        theDaemon = await theStore.BuildProjectionDaemonAsync();
        await theDaemon.StartAllAsync();
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
    }

    [Fact]
    public async Task the_other_identities_get_their_events_once()
    {
        var streams = await threeStreamsAsync();
        FlakyFaults.Fail(streams[0], int.MaxValue, () => new InvalidOperationException("a bug in the projection"));

        await runAsync(new InMemoryComposite("Skipping").With(new FlakyTallyProjection()));

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<FlakyTally>(streams[0], Cancellation)).ShouldBeNull();
        (await query.LoadAsync<FlakyTally>(streams[1], Cancellation)).ShouldNotBeNull().Applied.ShouldBe(1);
        (await query.LoadAsync<FlakyTally>(streams[2], Cancellation)).ShouldNotBeNull().Applied.ShouldBe(1);
    }

    [Fact]
    public async Task the_next_batch_does_not_carry_on_from_the_failed_build()
    {
        var streams = await threeStreamsAsync();
        FlakyFaults.Fail(streams[0], int.MaxValue, () => new InvalidOperationException("a bug in the projection"));
        await runAsync(new InMemoryComposite("Skipping").With(new FlakyTallyProjection()));

        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(streams[1], new Flaky());
            await session.SaveChangesAsync(Cancellation);
        }

        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<FlakyTally>(streams[1], Cancellation)).ShouldNotBeNull().Applied.ShouldBe(2);
    }

    // A composite that starts at zero with events already in the store replays them first, and side effects are quiet in
    // that replay on purpose. So the event that fails here comes after it, when side effects are on.
    private async Task<Guid[]> failOneOfThreeWhileRunningAsync(FlakyTallyProjection member)
    {
        var streams = await threeStreamsAsync();
        await runAsync(new InMemoryComposite("Skipping").With(member));

        FlakyFaults.Fail(streams[0], int.MaxValue, () => new InvalidOperationException("a bug in the projection"));
        await using var session = theStore.LightweightSession();
        foreach (var stream in streams) session.Events.Append(stream, new Flaky());
        await session.SaveChangesAsync(Cancellation);

        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
        return streams;
    }

    private async Task theOthersWereDoneOnceAsync(Guid[] streams)
    {
        await using var query = theStore.QuerySession();
        (await query.LoadAsync<FlakyTally>(streams[0], Cancellation)).ShouldNotBeNull().Applied.ShouldBe(1);

        foreach (var stream in streams.Skip(1))
        {
            (await query.LoadAsync<FlakyTally>(stream, Cancellation)).ShouldNotBeNull().Applied.ShouldBe(2);
            (await query.Events.FetchStreamAsync(stream, token: Cancellation)).Count(x => x.Data is FlakyTallied)
                .ShouldBe(1);
        }
    }

    [Fact]
    public async Task side_effects_of_the_other_identities_happen_once()
        => await theOthersWereDoneOnceAsync(await failOneOfThreeWhileRunningAsync(new FlakyTallyProjection()));

    // Without a cache every build loads its documents, but the members of a composite still share one batch
    [Fact]
    public async Task a_member_without_a_cache_gets_its_events_and_side_effects_once_too()
    {
        var member = new FlakyTallyProjection();
        member.Options.CacheLimitPerTenant = 0;

        await theOthersWereDoneOnceAsync(await failOneOfThreeWhileRunningAsync(member));
    }

    // The same projection by itself, whose cache holds the very object the failed build folded onto
    [Fact]
    public async Task a_projection_by_itself_gets_its_events_once_too()
    {
        var streams = await threeStreamsAsync();
        theStore.Projections.Add(new FlakyTallyProjection(), ProjectionLifecycle.Async);
        theDaemon = await theStore.BuildProjectionDaemonAsync();
        await theDaemon.StartAllAsync();
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);

        FlakyFaults.Fail(streams[0], int.MaxValue, () => new InvalidOperationException("a bug in the projection"));
        await using (var session = theStore.LightweightSession())
        {
            foreach (var stream in streams) session.Events.Append(stream, new Flaky());
            await session.SaveChangesAsync(Cancellation);
        }

        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<FlakyTally>(streams[0], Cancellation)).ShouldNotBeNull().Applied.ShouldBe(1);
        (await query.LoadAsync<FlakyTally>(streams[1], Cancellation)).ShouldNotBeNull().Applied.ShouldBe(2);
        (await query.LoadAsync<FlakyTally>(streams[2], Cancellation)).ShouldNotBeNull().Applied.ShouldBe(2);
    }

    // A rebuild that writes late reads a document of an earlier page back from memory, the failed build's included
    [Fact]
    public async Task a_rebuild_with_deferred_writes_applies_events_once_too()
    {
        var streams = await threeStreamsAsync();
        var projection = new FlakyTallyProjection();
        projection.Options.RebuildFlushThreshold = 1000;
        theStore.Projections.Add(projection, ProjectionLifecycle.Async);
        theStore.Projections.RebuildErrors.ApplyErrors = ProjectionErrorAction.Skip;
        FlakyFaults.Fail(streams[0], int.MaxValue, () => new InvalidOperationException("a bug in the projection"));

        theDaemon = await theStore.BuildProjectionDaemonAsync();
        await theDaemon.RebuildProjectionAsync(projection.Name, Timeout, Cancellation);

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<FlakyTally>(streams[1], Cancellation)).ShouldNotBeNull().Applied.ShouldBe(1);
        (await query.LoadAsync<FlakyTally>(streams[2], Cancellation)).ShouldNotBeNull().Applied.ShouldBe(1);
    }

    // An update from an earlier stage has no sequence of its own, so the skip must not take the others out with it
    [Fact]
    public async Task skipping_one_update_from_an_earlier_stage_keeps_the_others()
    {
        var streams = await threeStreamsAsync();
        FlakyTallyCopyProjection.Poisoned[streams[0]] = true;

        await runAsync(new InMemoryComposite("Skipping").With(new FlakyTallyProjection())
            .With(new FlakyTallyCopyProjection(), 2));

        await using var query = theStore.QuerySession();
        (await query.LoadAsync<FlakyTallyCopy>(streams[0], Cancellation)).ShouldBeNull();
        (await query.LoadAsync<FlakyTallyCopy>(streams[1], Cancellation)).ShouldNotBeNull().Updates.ShouldBe(1);
        (await query.LoadAsync<FlakyTallyCopy>(streams[2], Cancellation)).ShouldNotBeNull().Updates.ShouldBe(1);
    }
}
