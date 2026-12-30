using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using Shouldly;

namespace InMemoryEventStoreTests;

public readonly record struct DeskGuidId(Guid Value);

public readonly record struct DeskCodeId(string Value);

public readonly record struct DeskNumberId(int Value);

public readonly record struct DeskSerialId(long Value);

/// <summary>Names its desk as text, so one event type serves every kind of identity.</summary>
public record DeskVisited(string Desk, bool Broken = false);

public class DeskVisits<TId> where TId : notnull
{
    public TId Id { get; set; } = default!;
    public int Count { get; set; }
}

public class DeskVisitsProjection<TId> : MultiStreamProjection<DeskVisits<TId>, TId> where TId : notnull
{
    public static bool IsBroken { get; set; }

    public DeskVisitsProjection()
    {
        Name = "DeskVisits";
        Identity<DeskVisited>(x => ParkedIdentityText.Parse<TId>(x.Desk));
        Options.UseSliceIndex(SliceIndexRetention.Full);
    }

    public override DeskVisits<TId>? Evolve(DeskVisits<TId>? snapshot, TId id, IEvent e)
    {
        if (e.Data is not DeskVisited visit) return snapshot;
        if (visit.Broken && IsBroken) throw new InvalidOperationException("nobody can read this entry");

        snapshot ??= new DeskVisits<TId> { Id = id };
        snapshot.Count++;
        return snapshot;
    }
}

/// <summary>
/// Marten and Polecat read a parked row back with the simple value inside a strong-typed identity, so whoever lists the
/// parked identities holds that value. Every call that takes a parked identity accepts it, and means the same identity
/// as the strong-typed one.
/// </summary>
public abstract class a_parked_identity_by_its_plain_value<TId> : IAsyncLifetime where TId : notnull
{
    private const string Projection = "DeskVisits";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly InMemoryDocumentStore theStore = new();
    private readonly TId theParked;
    private readonly TId theBystander;
    private InMemoryEventDatabase theDatabase = null!;
    private IProjectionDaemon theDaemon = null!;
    private ShardName theShard = null!;

    protected a_parked_identity_by_its_plain_value(TId parked, TId bystander)
    {
        theParked = parked;
        theBystander = bystander;
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private object thePlainValue => ParkedIdentityText.Unwrap(theParked);

    public async ValueTask InitializeAsync()
    {
        theStore.Events.AddEventType(typeof(DeskVisited));
        theStore.Projections.Add(new DeskVisitsProjection<TId>(), ProjectionLifecycle.Async);
        theStore.Projections.Errors.ApplyErrors = ProjectionErrorAction.Park;
        theShard = theStore.AllShards().Single().Name;
        theDatabase = (InMemoryEventDatabase)(await theStore.AllDatabases()).Single();

        DeskVisitsProjection<TId>.IsBroken = true;
        theDaemon = await theStore.BuildProjectionDaemonAsync();
        await theDaemon.StartAllAsync();

        await visitAsync(theParked);
        await visitAsync(theBystander);
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);

        await visitAsync(theParked, true);
        await visitAsync(theParked);
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);

        // The daemon's parked set follows the commit, so wait until it has the identity
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        timeout.CancelAfter(Timeout);
        while (!theDaemon.IsIdentityParked(Projection, null, theParked)) await Task.Delay(10, timeout.Token);
    }

    public async ValueTask DisposeAsync()
    {
        DeskVisitsProjection<TId>.IsBroken = false;
        await theDaemon.StopAllAsync();
        theDaemon.Dispose();
    }

    private async Task visitAsync(TId desk, bool broken = false)
    {
        await using var session = theStore.LightweightSession();
        session.Events.StartStream(Guid.NewGuid(), new DeskVisited(ParkedIdentityText.Format(desk), broken));
        await session.SaveChangesAsync(Cancellation);
    }

    private async Task<int> countAsync(TId desk)
    {
        await using var query = theStore.QuerySession();
        return (await query.LoadAsync<DeskVisits<TId>>(desk, Cancellation))?.Count ?? 0;
    }

    private Task<IReadOnlyList<ParkedIdentity>> rowsAsync()
        => theDatabase.FetchParkedIdentitiesAsync(new ParkedIdentityQuery { ProjectionName = Projection }, Cancellation);

    private async Task theIdentityIsLiveAgainAsync(int count)
    {
        (await rowsAsync()).ShouldBeEmpty();
        theDaemon.IsIdentityParked(Projection, null, thePlainValue).ShouldBeFalse();
        theDaemon.IsIdentityParked(Projection, null, theParked).ShouldBeFalse();
        (await countAsync(theParked)).ShouldBe(count);
        (await countAsync(theBystander)).ShouldBe(1);
    }

    [Fact]
    public void is_parked_in_every_form()
    {
        theDaemon.IsIdentityParked(Projection, null, theParked).ShouldBeTrue();
        theDaemon.IsIdentityParked(Projection, null, thePlainValue).ShouldBeTrue();
        theDaemon.IsIdentityParked(Projection, null, ParkedIdentityText.Format(theParked)).ShouldBeTrue();

        theDaemon.IsIdentityParked(Projection, null, theBystander).ShouldBeFalse();
        theDaemon.IsIdentityParked(Projection, null, ParkedIdentityText.Unwrap(theBystander)).ShouldBeFalse();
    }

    [Fact]
    public async Task replays()
    {
        DeskVisitsProjection<TId>.IsBroken = false;

        var result = await theDaemon.ReplayParkedIdentityAsync(Projection, null, thePlainValue, Cancellation);

        result.Outcome.ShouldBe(ParkedReplayOutcome.Replayed);
        await theIdentityIsLiveAgainAsync(3);
    }

    [Fact]
    public async Task discards()
    {
        var result = await theDaemon.DiscardParkedIdentityAsync(Projection, null, thePlainValue, Cancellation);

        result.Outcome.ShouldBe(ParkedReplayOutcome.Discarded);
        await theIdentityIsLiveAgainAsync(2);
    }

    [Fact]
    public async Task rebuilds()
    {
        DeskVisitsProjection<TId>.IsBroken = false;

        var result = await theDaemon.RebuildIdentityAsync(Projection, null, thePlainValue, Cancellation);

        result.Unparked.ShouldBeTrue();
        await theIdentityIsLiveAgainAsync(3);
    }

    [Fact]
    public async Task rebuilds_by_scan()
    {
        DeskVisitsProjection<TId>.IsBroken = false;

        var result = await theDaemon.RebuildIdentityByScanAsync(Projection, null, thePlainValue, null, Cancellation);

        result.Unparked.ShouldBeTrue();
        await theIdentityIsLiveAgainAsync(3);
    }

    [Fact]
    public async Task its_events_are_read()
    {
        IEventStore<IInMemoryDocumentSession, IInMemoryQuerySession> store = theStore;

        async Task<long[]> eventsOfAsync(object identity)
            => (await store.LoadIdentityEventsAsync(theDatabase,
                new IdentityEventsRequest { ProjectionName = Projection, Identity = identity }, Cancellation))
                .Events.Select(x => x.Sequence).ToArray();

        (await eventsOfAsync(theParked)).ShouldBe([1, 3, 4]);
        (await eventsOfAsync(thePlainValue)).ShouldBe([1, 3, 4]);
    }

    // What another node or the command line does: the request is stored by the row's text, and the node that starts the
    // shard finds it there
    [Fact]
    public async Task a_stored_request_replays_it_when_the_shard_starts()
    {
        await theDaemon.StopAgentAsync(theShard);
        DeskVisitsProjection<TId>.IsBroken = false;

        (await theDatabase.RequestParkedActionAsync(new ParkedActionRequest
        {
            ProjectionName = Projection,
            Action = ParkedAction.Replay,
            IdentityText = ParkedIdentityText.Format(thePlainValue)
        }, Cancellation)).ShouldBe(1);

        var unparked = theDaemon.Tracker.WaitForShardCondition(
            x => x.ShardName == theShard.Identity && x.Action == ShardAction.Unparked, "the shard unparks", Timeout);
        await theDaemon.StartAgentAsync(theShard.Identity, Cancellation);
        await unparked.WaitAsync(Timeout, Cancellation);

        await theIdentityIsLiveAgainAsync(3);
    }

    [Fact]
    public async Task a_value_of_another_type_is_not_that_identity()
    {
        object other = thePlainValue is Guid ? 7 : Guid.NewGuid();

        theDaemon.IsIdentityParked(Projection, null, other).ShouldBeFalse();
        (await theDaemon.ReplayParkedIdentityAsync(Projection, null, other, Cancellation)).Outcome
            .ShouldBe(ParkedReplayOutcome.NotParked);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            theDaemon.RebuildIdentityAsync(Projection, null, other, Cancellation));

        (await rowsAsync()).ShouldHaveSingleItem();
    }
}

public class a_parked_strong_typed_guid_by_its_plain_value()
    : a_parked_identity_by_its_plain_value<DeskGuidId>(new DeskGuidId(Guid.NewGuid()), new DeskGuidId(Guid.NewGuid()));

public class a_parked_strong_typed_string_by_its_plain_value()
    : a_parked_identity_by_its_plain_value<DeskCodeId>(new DeskCodeId("A-1"), new DeskCodeId("B-2"));

public class a_parked_strong_typed_int_by_its_plain_value()
    : a_parked_identity_by_its_plain_value<DeskNumberId>(new DeskNumberId(-7), new DeskNumberId(7));

public class a_parked_strong_typed_long_by_its_plain_value()
    : a_parked_identity_by_its_plain_value<DeskSerialId>(new DeskSerialId(long.MinValue), new DeskSerialId(long.MaxValue));

/// <summary>An identity that is plain already takes the same path, unchanged.</summary>
public class a_parked_plain_guid() : a_parked_identity_by_its_plain_value<Guid>(Guid.NewGuid(), Guid.NewGuid());

public class a_parked_plain_string() : a_parked_identity_by_its_plain_value<string>("A-1", "B-2");
