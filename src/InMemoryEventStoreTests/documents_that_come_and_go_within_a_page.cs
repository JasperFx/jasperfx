using System.Collections.Concurrent;
using System.Text.Json;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace InMemoryEventStoreTests;

#region a parcel, and what is made from it

public record BdRegistered(string Address);

public record BdScanned(string Depot);

public record BdVoided;

public record BdNoted(Guid Parcel);

public record BdPoisoned;

public class BdParcel
{
    public Guid Id { get; set; }
    public string Address { get; set; } = "";
}

public partial class BdParcelProjection : SingleStreamProjection<BdParcel, Guid>
{
    public BdParcelProjection()
    {
        Name = "BdParcel";
        DeleteEvent<BdVoided>();
    }

    public static BdParcel Create(BdRegistered e) => new() { Address = e.Address };
}

/// <summary>The same with a method that decides.</summary>
public partial class BdParcelByMethodProjection : SingleStreamProjection<BdParcel, Guid>
{
    public BdParcelByMethodProjection() => Name = "BdParcel";

    public static BdParcel Create(BdRegistered e) => new() { Address = e.Address };

    public bool ShouldDelete(BdVoided _) => true;
}

public class BdDetails
{
    public Guid Id { get; set; }
    public string Address { get; set; } = "";
    public string Depot { get; set; } = "";
}

/// <summary>Stage 2: events of its own, and goes with its parcel.</summary>
public partial class BdDetailsProjection : MultiStreamProjection<BdDetails, Guid>
{
    public BdDetailsProjection()
    {
        Name = "BdDetails";
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Options.UpstreamStateIsEnough = true;
        Options.HasOneUpstreamDocument = true;
        Identity<IEvent<BdScanned>>(x => x.StreamId);
        Identity<IEvent<BdPoisoned>>(x => x.StreamId);
        Identity<Updated<BdParcel>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<BdParcel, Guid>>(x => x.Identity);
    }

    public ConcurrentQueue<Guid> Told { get; } = new();

    public override BdDetails? Evolve(BdDetails? snapshot, Guid id, IEvent e)
    {
        switch (e.Data)
        {
            case BdScanned scanned:
                snapshot ??= new BdDetails { Id = id };
                snapshot.Depot = scanned.Depot;
                break;
            case Updated<BdParcel> updated:
                snapshot ??= new BdDetails { Id = id };
                snapshot.Address = updated.Entity.Address;
                break;
            case BdPoisoned:
                throw new InvalidOperationException("poison");
            case ProjectionDeleted<BdParcel>:
                Told.Enqueue(id);
                return null;
        }

        return snapshot;
    }
}

public class BdNote
{
    public Guid Id { get; set; }
    public int Notes { get; set; }
}

/// <summary>Stage 3: goes with the details, whether those came from events or only from the parcel.</summary>
public partial class BdNoteProjection : MultiStreamProjection<BdNote, Guid>
{
    public BdNoteProjection()
    {
        Name = "BdNote";
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Options.UpstreamStateIsEnough = true;
        Options.HasOneUpstreamDocument = true;
        Identity<BdNoted>(x => x.Parcel);
        Identity<ProjectionDeleted<BdDetails, Guid>>(x => x.Identity);
        DeleteEvent<ProjectionDeleted<BdDetails, Guid>>();
    }

    public void Apply(BdNoted _, BdNote note) => note.Notes++;
}

public class BdTombstone
{
    public Guid Id { get; set; }
    public int Deletions { get; set; }
}

/// <summary>jasperfx#886: counts the deletions, in a document for each deleted parcel.</summary>
public partial class BdTombstoneProjection : MultiStreamProjection<BdTombstone, Guid>
{
    public BdTombstoneProjection()
    {
        Name = "BdTombstone";
        Identity<ProjectionDeleted<BdParcel, Guid>>(x => x.Identity);
    }

    public void Apply(ProjectionDeleted<BdParcel, Guid> _, BdTombstone tombstone) => tombstone.Deletions++;
}

public class BdDepot
{
    public string Id { get; set; } = "";
    public string City { get; set; } = "";
}

public class BdRoute
{
    public Guid Id { get; set; }
    public string Depot { get; set; } = "";
    public string City { get; set; } = "";
}

/// <summary>Enriches its events, and counts on a document being there when a reference comes, as our samples do.</summary>
public partial class BdRouteProjection : MultiStreamProjection<BdRoute, Guid>
{
    private readonly bool _byHand;

    public BdRouteProjection() : this(false)
    {
    }

    /// <param name="byHand">Calls Reference() itself, so nobody knows which event the reference is for.</param>
    public BdRouteProjection(bool byHand)
    {
        _byHand = byHand;
        Name = "BdRoute";
        Options.ReadsNoOtherMember();
        Options.UseSliceIndex(SliceIndexRetention.Full);
        Options.UpstreamStateIsEnough = true;
        Options.HasOneUpstreamDocument = true;
        Identity<IEvent<BdScanned>>(x => x.StreamId);
        Identity<BdNoted>(x => x.Parcel);
        Identity<ProjectionDeleted<BdParcel, Guid>>(x => x.Identity);
    }

    public override async Task EnrichEventsAsync(SliceGroup<BdRoute, Guid> group, IInMemoryQuerySession querySession,
        CancellationToken cancellation)
    {
        if (!_byHand)
        {
            await group.EnrichWith<BdDepot>().ForEvent<BdScanned>().ForEntityId(x => x.Depot).AddReferences();
            return;
        }

        foreach (var slice in group.Slices)
        {
            foreach (var scanned in slice.Events().Select(x => x.Data).OfType<BdScanned>().ToArray())
            {
                slice.Reference(new BdDepot { Id = scanned.Depot, City = $"{scanned.Depot}, Texas" });
            }
        }
    }

    public override BdRoute? Evolve(BdRoute? snapshot, Guid id, IEvent e)
    {
        switch (e.Data)
        {
            case BdScanned scanned:
                snapshot ??= new BdRoute { Id = id };
                snapshot.Depot = scanned.Depot;
                break;
            case References<BdDepot> depot:
                snapshot!.City = depot.Entity.City;
                break;
            case ProjectionDeleted<BdParcel>:
                return null;
        }

        return snapshot;
    }
}

public class BdStatus
{
    public Guid Id { get; set; }
    public string State { get; set; } = "";
}

/// <summary>Keeps a document for a parcel that is gone.</summary>
public partial class BdStatusProjection : MultiStreamProjection<BdStatus, Guid>
{
    public BdStatusProjection()
    {
        Name = "BdStatus";
        Options.UpstreamStateIsEnough = true;
        Identity<Updated<BdParcel>>(x => x.Entity.Id);
        Identity<ProjectionDeleted<BdParcel, Guid>>(x => x.Identity);
    }

    public void Apply(Updated<BdParcel> _, BdStatus status) => status.State = "there";
    public void Apply(ProjectionDeleted<BdParcel, Guid> _, BdStatus status) => status.State = "gone";
}

public class BdTotals
{
    public string Id { get; set; } = "";
    public long Version { get; set; }
    public int Scans { get; set; }
    public int Deletions { get; set; }
}

/// <summary>One document for everything.</summary>
public partial class BdTotalsProjection : MultiStreamProjection<BdTotals, string>
{
    public BdTotalsProjection()
    {
        Name = "BdTotals";
        Identity<BdScanned>(_ => "all");
        Identity<ProjectionDeleted<BdParcel, Guid>>(_ => "all");
    }

    public void Apply(BdScanned _, BdTotals totals) => totals.Scans++;
    public void Apply(ProjectionDeleted<BdParcel, Guid> _, BdTotals totals) => totals.Deletions++;
}

/// <summary>Not an aggregation: it is handed what the stages hand over, one by one.</summary>
public partial class BdListener : EventProjection
{
    public BdListener()
    {
        Name = "BdListener";
        IncludeType<BdRegistered>();
    }

    public ConcurrentQueue<Type> Heard { get; } = new();

    public override ValueTask ApplyAsync(IInMemoryDocumentSession operations, IEvent e, CancellationToken cancellation)
    {
        Heard.Enqueue(e.EventType);
        return ValueTask.CompletedTask;
    }
}

public class BdDiary
{
    public string Id { get; set; } = "";
    public List<string> Told { get; set; } = [];
}

/// <summary>What a later stage is told, in its order.</summary>
public partial class BdDiaryProjection : MultiStreamProjection<BdDiary, string>
{
    public BdDiaryProjection()
    {
        Name = "BdDiary";
        Identity<BdScanned>(_ => "all");
        Identity<Updated<BdParcel>>(_ => "all");
        Identity<ProjectionDeleted<BdParcel, Guid>>(_ => "all");
    }

    public void Apply(BdScanned e, BdDiary diary) => diary.Told.Add($"scanned in {e.Depot}");
    public void Apply(Updated<BdParcel> e, BdDiary diary) => diary.Told.Add($"parcel to {e.Entity.Address}");
    public void Apply(ProjectionDeleted<BdParcel, Guid> _, BdDiary diary) => diary.Told.Add("parcel gone");
}

#endregion

/// <summary>
/// marten#6544: a document of an earlier stage is created and deleted within one page, so it is never stored. The later
/// stages end up with the same documents as when the deletion comes in a page of its own.
/// </summary>
public class documents_that_come_and_go_within_a_page : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private readonly InMemoryDocumentStore theStore = new();
    private readonly ISubscriptionAgent theAgent = Substitute.For<ISubscriptionAgent>();
    private readonly Guid theParcel = Guid.NewGuid();
    private readonly BdDetailsProjection theDetails = new();
    private readonly InMemoryComposite theComposite = new("Parcels");
    private InMemoryEventDatabase theDatabase = null!;
    private AsyncShard<IInMemoryDocumentSession, IInMemoryQuerySession> theShard = null!;
    private ISubscriptionExecution? theExecution;
    private IEventLoader theLoader = null!;
    private long theCommitted;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        foreach (var type in (Type[])
                 [typeof(BdRegistered), typeof(BdScanned), typeof(BdVoided), typeof(BdNoted), typeof(BdPoisoned)])
        {
            theStore.Events.AddEventType(type);
        }

        theStore.Projections.Errors.ApplyErrors = ProjectionErrorAction.Skip;
        theDatabase = (InMemoryEventDatabase)(await theStore.AllDatabases()).Single();
    }

    public async ValueTask DisposeAsync()
    {
        if (theExecution != null) await theExecution.DisposeAsync();
    }

    private void use(params (ProjectionBase Member, int Stage)[] members)
    {
        foreach (var (member, stage) in members) theComposite.With(member, stage);
        theStore.Projections.Add(theComposite, ProjectionLifecycle.Async);
    }

    private void useParcels(params (ProjectionBase Member, int Stage)[] others)
        => use([(new BdParcelProjection(), 1), (theDetails, 2), .. others]);

    private Guid? theStream;

    private async Task appendAsync(params object[] events) => await appendToAsync(theStream ?? theParcel, events);

    private async Task appendToAsync(Guid stream, params object[] events)
    {
        await using var session = theStore.LightweightSession();
        session.Events.Append(stream, events);
        await session.SaveChangesAsync(Cancellation);
    }

    // Everything there is as one page of the running shard
    private async Task pageAsync()
    {
        if (theExecution == null)
        {
            theShard = theStore.AllShards().Single();
            theAgent.Name.Returns(theShard.Name);
            theAgent.Metrics.Returns(Substitute.For<ISubscriptionMetrics>());
            theExecution = theShard.Factory.BuildExecution(theStore, theDatabase, NullLogger.Instance, theShard.Name);
            theLoader = theStore.BuildEventLoader(theDatabase, NullLogger.Instance, theShard.Filters, theShard.Options);
        }

        var page = await theLoader.LoadAsync(new EventRequest
        {
            Floor = theCommitted,
            HighWater = theStore.HighestEventSequence(),
            BatchSize = 100,
            Name = theShard.Name,
            ErrorOptions = new ErrorHandlingOptions(),
            Metrics = theAgent.Metrics
        }, Cancellation);
        await theExecution.ProcessRangeAsync(new EventRange(theAgent, page.Floor, page.Ceiling) { Events = page });
        (await theDatabase.ProjectionProgressFor(theShard.Name, Cancellation)).ShouldBe(page.Ceiling);
        theCommitted = page.Ceiling;
    }

    private async Task pageAsync(params object[] events)
    {
        await appendAsync(events);
        await pageAsync();
    }

    private async Task<T?> loadAsync<T>(object? id = null) where T : class
    {
        await using var query = theStore.QuerySession();
        return id is string key
            ? await query.LoadAsync<T>(key, Cancellation)
            : await query.LoadAsync<T>((Guid)(id ?? theParcel), Cancellation);
    }

    private async Task nothingShouldBeLeftAsync()
    {
        (await loadAsync<BdParcel>()).ShouldBeNull();
        (await loadAsync<BdDetails>()).ShouldBeNull();
        (await loadAsync<BdNote>()).ShouldBeNull();
    }

    public enum Pages
    {
        OnePerEvent,
        DeletedInASecondPage,
        One,
        RebuiltBySequence,
        RebuiltByIdentity
    }

    public static TheoryData<Pages> AllPages => [.. Enum.GetValues<Pages>()];

    public static TheoryData<Pages, bool> AllPagesAndDeletions
        => [.. Enum.GetValues<Pages>().SelectMany(x => new (Pages, bool)[] { (x, false), (x, true) })];

    // The same events of one or more parcels, in pages that end somewhere else
    private async Task runAsync(Pages pages, params object[] events)
    {
        if (pages is Pages.OnePerEvent or Pages.DeletedInASecondPage)
        {
            foreach (var chunk in pages == Pages.OnePerEvent ? events.Chunk(1) : [events[..^1], events[^1..]])
            {
                await pageAsync(chunk);
            }

            return;
        }

        if (pages == Pages.One)
        {
            await pageAsync(events);
            return;
        }

        theComposite.Options.RebuildStrategy = pages == Pages.RebuiltByIdentity
            ? RebuildStrategy.ByIdentity
            : RebuildStrategy.BySequence;
        if (pages == Pages.RebuiltByIdentity)
        {
            var decision = RebuildStrategyDecision.For(theComposite.Options, theComposite, theStore);
            decision.Effective.ShouldBe(RebuildStrategy.ByIdentity, decision.Reason);

            // Where the slice index starts. Without that the rebuild goes by sequence
            await appendToAsync(Guid.NewGuid(), new BdScanned("Boston"));
        }

        using var daemon = await theStore.BuildProjectionDaemonAsync();
        await daemon.StartAllAsync();
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
        await appendAsync(events);
        await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
        await daemon.StopAllAsync();
        await daemon.RebuildProjectionAsync("Parcels", Timeout, Cancellation);
    }

    [Theory]
    [MemberData(nameof(AllPagesAndDeletions))]
    public async Task nothing_is_left_wherever_the_pages_end(Pages pages, bool byMethod)
    {
        use((byMethod ? new BdParcelByMethodProjection() : new BdParcelProjection(), 1), (theDetails, 2),
            (new BdNoteProjection(), 3));

        await runAsync(pages, new BdRegistered("Main Street 1"), new BdScanned("Austin"), new BdNoted(theParcel),
            new BdVoided());

        await nothingShouldBeLeftAsync();
    }

    // Nothing in the page makes any details, so stage 3 can only infer that there would have been some
    [Theory]
    [MemberData(nameof(AllPages))]
    public async Task the_deletion_goes_on_to_the_stage_after_the_next(Pages pages)
    {
        useParcels((new BdNoteProjection(), 3));

        await runAsync(pages, new BdRegistered("Main Street 1"), new BdNoted(theParcel), new BdVoided());

        await nothingShouldBeLeftAsync();
    }

    private async Task useRoutesAsync(bool byHand, params (ProjectionBase Member, int Stage)[] others)
    {
        useParcels([(new BdRouteProjection(byHand), 2), .. others]);
        await using var session = theStore.LightweightSession();
        foreach (var depot in (string[])["Austin", "Boston", "Dallas"])
        {
            session.Store(new BdDepot { Id = depot, City = $"{depot}, Texas" });
        }

        await session.SaveChangesAsync(Cancellation);
    }

    // References are added behind the events of the slice. Behind the deletion there would be no document to put them in
    [Theory]
    [MemberData(nameof(AllPagesAndDeletions))]
    public async Task what_the_events_were_enriched_with_comes_before_the_deletion(Pages pages, bool byHand)
    {
        await useRoutesAsync(byHand);

        await runAsync(pages, new BdRegistered("Main Street 1"), new BdScanned("Austin"), new BdVoided());

        await nothingShouldBeLeftAsync();
        (await loadAsync<BdRoute>()).ShouldBeNull();
    }

    // In the middle of a slice the document that is made again gets its own references
    [Theory]
    [MemberData(nameof(AllPagesAndDeletions))]
    public async Task a_document_that_is_made_again_gets_its_references(Pages pages, bool byHand)
    {
        await useRoutesAsync(byHand);

        await runAsync(pages, new BdRegistered("Main Street 1"), new BdScanned("Austin"), new BdVoided(),
            new BdScanned("Dallas"));

        var route = (await loadAsync<BdRoute>()).ShouldNotBeNull();
        (route.Depot, route.City).ShouldBe(("Dallas", "Dallas, Texas"));
    }

    // The scan's reference has nowhere to go when it comes last: the note after the deletion makes no document
    [Theory]
    [MemberData(nameof(AllPages))]
    public async Task an_event_after_the_deletion_that_makes_no_document(Pages pages)
    {
        await useRoutesAsync(false);

        await runAsync(pages, new BdRegistered("Main Street 1"), new BdScanned("Austin"), new BdVoided(),
            new BdNoted(theParcel));

        await nothingShouldBeLeftAsync();
        (await loadAsync<BdRoute>()).ShouldBeNull();
    }

    [Theory]
    [MemberData(nameof(AllPages))]
    public async Task events_after_the_deletion_count(Pages pages)
    {
        useParcels();

        await runAsync(pages, new BdRegistered("Main Street 1"), new BdScanned("Austin"), new BdVoided(),
            new BdScanned("Boston"));

        (await loadAsync<BdParcel>()).ShouldBeNull();
        var details = (await loadAsync<BdDetails>()).ShouldNotBeNull();
        (details.Address, details.Depot).ShouldBe(("", "Boston"));
    }

    [Theory]
    [MemberData(nameof(AllPages))]
    public async Task a_document_that_never_was_there_takes_nothing_with_it(Pages pages)
    {
        useParcels();

        await runAsync(pages, new BdScanned("Austin"), new BdVoided());

        (await loadAsync<BdDetails>()).ShouldNotBeNull().Depot.ShouldBe("Austin");

        // A rebuild by identity tries the projections on made-up documents first
        if (pages != Pages.RebuiltByIdentity) theDetails.Told.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_document_that_was_stored_before_hears_of_it()
    {
        useParcels();

        await pageAsync(new BdScanned("Austin"));
        (await loadAsync<BdDetails>()).ShouldNotBeNull();

        await pageAsync(new BdRegistered("Main Street 1"), new BdVoided());
        await nothingShouldBeLeftAsync();
        theDetails.Told.ShouldBe([theParcel]);
    }

    [Fact]
    public async Task there_is_one_deletion_however_often_it_came_and_went()
    {
        useParcels((new BdTotalsProjection(), 2));

        await pageAsync(new BdRegistered("1"), new BdScanned("Austin"), new BdVoided(), new BdRegistered("2"),
            new BdVoided(), new BdRegistered("3"), new BdVoided());

        await nothingShouldBeLeftAsync();
        theDetails.Told.Distinct().ShouldBe([theParcel]);
        (await loadAsync<BdTotals>("all")).ShouldNotBeNull().Deletions.ShouldBe(1);
    }

    // marten#6552: it exists after the page, but it went in between. The later stages hear of it as they would if a page had
    // ended between the deletion and the new registration.
    [Fact]
    public async Task a_document_that_exists_after_the_page_but_went_in_between_is_deleted_and_updated()
    {
        useParcels((new BdTotalsProjection(), 2));

        await pageAsync(new BdRegistered("1"), new BdScanned("Austin"), new BdVoided(), new BdRegistered("2"));

        (await loadAsync<BdParcel>()).ShouldNotBeNull();
        var details = (await loadAsync<BdDetails>()).ShouldNotBeNull();
        (details.Address, details.Depot).ShouldBe(("2", ""));
        theDetails.Told.ShouldBe([theParcel]);
        (await loadAsync<BdTotals>("all")).ShouldNotBeNull().Deletions.ShouldBe(1);
    }

    // jasperfx#886
    [Fact]
    public async Task a_deletion_alone_never_makes_a_document()
    {
        useParcels((new BdTombstoneProjection(), 2), (new BdTotalsProjection(), 2));

        await pageAsync(new BdRegistered("Main Street 1"), new BdVoided());

        await nothingShouldBeLeftAsync();
        (await loadAsync<BdTombstone>()).ShouldBeNull();
        (await loadAsync<BdTotals>("all")).ShouldBeNull();
        theDetails.Told.ShouldBeEmpty();
    }

    // On purpose: history doesn't say where the pages ended, so a rebuild by identity can't tell a parcel that was stored
    // for a while from one that never was. A member that declares UpstreamStateIsEnough is told of the deletion of both.
    // Without it, the "gone" of every parcel that did exist would be lost.
    [Theory]
    [InlineData(Pages.OnePerEvent, "gone")]
    [InlineData(Pages.DeletedInASecondPage, "gone")]
    [InlineData(Pages.One, null)]
    [InlineData(Pages.RebuiltBySequence, null)]
    [InlineData(Pages.RebuiltByIdentity, "gone")]
    public async Task a_rebuild_by_identity_tells_of_every_deletion(Pages pages, string? state)
    {
        useParcels((new BdStatusProjection(), 2));

        await runAsync(pages, new BdRegistered("Main Street 1"), new BdVoided());

        (await loadAsync<BdStatus>())?.State.ShouldBe(state);
        (await loadAsync<BdStatus>() == null).ShouldBe(state == null);
    }

    [Fact]
    public async Task the_deletion_of_a_stored_document_makes_one_as_before()
    {
        useParcels((new BdTombstoneProjection(), 2));

        await pageAsync(new BdRegistered("Main Street 1"));
        await pageAsync(new BdVoided());

        (await loadAsync<BdTombstone>()).ShouldNotBeNull().Deletions.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task an_event_projection_hears_of_stored_documents_only(bool stored)
    {
        var listener = new BdListener();
        useParcels((listener, 2));

        await runAsync(stored ? Pages.DeletedInASecondPage : Pages.One, new BdRegistered("Main Street 1"),
            new BdScanned("Austin"), new BdVoided());

        listener.Heard.Contains(typeof(ProjectionDeleted<BdParcel, Guid>)).ShouldBe(stored);
    }

    // The known gap: the total can't know that it never saw the parcel
    [Fact]
    public async Task a_document_that_takes_many_others_counts_the_deletion()
    {
        useParcels((new BdTotalsProjection(), 2));

        await pageAsync(new BdScanned("Austin"));
        await pageAsync(new BdRegistered("Main Street 1"), new BdVoided());

        var totals = (await loadAsync<BdTotals>("all")).ShouldNotBeNull();
        (totals.Scans, totals.Deletions).ShouldBe((1, 1));
    }

    // The deletion stands behind the last event of the document, and has no sequence of its own
    [Fact]
    public async Task the_version_is_still_that_of_the_last_event()
    {
        useParcels((new BdTotalsProjection(), 2));

        await appendAsync(new BdRegistered("Main Street 1"), new BdScanned("Austin"));
        var scanned = theStore.HighestEventSequence();
        await appendAsync(new BdVoided());
        await pageAsync();

        var totals = (await loadAsync<BdTotals>("all")).ShouldNotBeNull();
        (totals.Scans, totals.Deletions, totals.Version).ShouldBe((1, 1, scanned));
    }

    // The first build of the page went with the failure of another document's event
    [Fact]
    public async Task a_page_that_is_built_again_hands_it_on_once()
    {
        useParcels((new BdTotalsProjection(), 2), (new BdNoteProjection(), 3));

        await appendToAsync(Guid.NewGuid(), new BdScanned("Boston"), new BdPoisoned());
        await pageAsync(new BdRegistered("Main Street 1"), new BdScanned("Austin"), new BdNoted(theParcel),
            new BdVoided());

        await theAgent.Received().RecordDeadLetterEventAsync(Arg.Any<DeadLetterEvent>());
        await nothingShouldBeLeftAsync();
        var totals = (await loadAsync<BdTotals>("all")).ShouldNotBeNull();
        (totals.Scans, totals.Deletions).ShouldBe((2, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_composite_inside_the_composite_hears_of_it_too(bool together)
    {
        use((new BdParcelProjection(), 1), (new InMemoryComposite("Inner").With(theDetails), 2));

        await runAsync(together ? Pages.One : Pages.DeletedInASecondPage, new BdRegistered("Main Street 1"),
            new BdScanned("Austin"), new BdVoided());

        await nothingShouldBeLeftAsync();
    }

    private async Task rebuildTheParcelAsync()
    {
        theExecution!.TryGetIdentityRebuilder(out var rebuilder).ShouldBeTrue();
        var ticket = new IdentityRebuildTicket("BdParcel",
            new IdentityRebuildRequest(StorageConstants.DefaultTenantId, theParcel) { Member = "BdParcel" });
        var ready = new TaskCompletionSource();
        rebuilder!.Submit(ticket, theCommitted, () =>
        {
            ready.TrySetResult();
            return Task.CompletedTask;
        });
        await Task.WhenAny(ready.Task, ticket.Task).WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        await pageAsync();
        await ticket.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task rebuilding_the_document_removes_what_was_left(bool inTheSameBatch)
    {
        await useRoutesAsync(false, (new BdNoteProjection(), 3));

        // Where the slice index starts
        await appendToAsync(Guid.NewGuid(), new BdScanned("Boston"));
        using (var daemon = await theStore.BuildProjectionDaemonAsync())
        {
            await daemon.StartAllAsync();
            await theDatabase.WaitForNonStaleProjectionDataAsync(Timeout);
            await daemon.StopAllAsync();
        }

        theCommitted = theStore.HighestEventSequence();
        await appendAsync(new BdRegistered("Main Street 1"), new BdScanned("Austin"), new BdNoted(theParcel),
            new BdVoided());
        await pageAsync();

        if (inTheSameBatch) await appendAsync(new BdRegistered("Main Street 2"), new BdScanned("Boston"), new BdVoided());
        await using (var session = theStore.LightweightSession())
        {
            session.Store(new BdDetails { Id = theParcel, Depot = "left over" });
            session.Store(new BdRoute { Id = theParcel, Depot = "left over" });
            session.Store(new BdNote { Id = theParcel, Notes = 1 });
            await session.SaveChangesAsync(Cancellation);
        }

        await rebuildTheParcelAsync();
        await nothingShouldBeLeftAsync();
        (await loadAsync<BdRoute>()).ShouldBeNull();
    }

    // marten#6550 from here on: the document was stored by an earlier page

    // In front of the stories, which use it
    private static readonly Guid Parcel = Guid.NewGuid();

    private static readonly Dictionary<string, (object[] Events, string? Address, string? Depot, string? City, int? Notes)>
        Stories = new()
        {
            ["cancelled last"] = ([
                new BdRegistered("1"), new BdScanned("Austin"), new BdNoted(Parcel), new BdScanned("Boston"), new BdVoided()
            ], null, null, null, null),
            ["scanned after it was cancelled"] = ([
                new BdRegistered("1"), new BdScanned("Austin"), new BdNoted(Parcel), new BdVoided(), new BdScanned("Boston")
            ], null, "Boston", "Boston, Texas", null),
            ["noted after it was cancelled"] = ([
                new BdRegistered("1"), new BdScanned("Austin"), new BdVoided(), new BdScanned("Boston"), new BdNoted(Parcel)
            ], null, "Boston", "Boston, Texas", 1),
            ["registered and cancelled twice"] = ([
                new BdRegistered("1"), new BdScanned("Austin"), new BdVoided(), new BdRegistered("2"), new BdNoted(Parcel),
                new BdVoided(), new BdScanned("Dallas")
            ], null, "Dallas", "Dallas, Texas", null)
        };

    // Every way to cut the story into pages: a bit for each event, set when a page ends behind it
    public static TheoryData<string, int> EveryCut
        => [.. Stories.SelectMany(x => Enumerable.Range(0, 1 << (x.Value.Events.Length - 1)).Select(cut => (x.Key, cut)))];

    [Theory]
    [MemberData(nameof(EveryCut))]
    public async Task the_documents_are_the_same_wherever_the_pages_end(string story, int cut)
    {
        await useRoutesAsync(false, (new BdNoteProjection(), 3));

        var events = Stories[story].Events;
        for (var i = 0; i < events.Length; i++)
        {
            await appendToAsync(Parcel, events[i]);
            if (i == events.Length - 1 || (cut & (1 << i)) != 0) await pageAsync();
        }

        var gone = Array.FindLastIndex(events, x => x is BdVoided);
        await shouldEndAsItDoesAsync(story, gone == events.Length - 1 || (cut & (1 << gone)) != 0);
    }

    [Theory]
    [InlineData("cancelled last", Pages.RebuiltByIdentity)]
    [InlineData("cancelled last", Pages.RebuiltBySequence)]
    [InlineData("scanned after it was cancelled", Pages.RebuiltByIdentity)]
    [InlineData("scanned after it was cancelled", Pages.RebuiltBySequence)]
    [InlineData("noted after it was cancelled", Pages.RebuiltByIdentity)]
    [InlineData("noted after it was cancelled", Pages.RebuiltBySequence)]
    [InlineData("registered and cancelled twice", Pages.RebuiltByIdentity)]
    [InlineData("registered and cancelled twice", Pages.RebuiltBySequence)]
    public async Task and_the_same_after_a_rebuild(string story, Pages rebuild)
    {
        await useRoutesAsync(false, (new BdNoteProjection(), 3));
        theStream = Parcel;

        await runAsync(rebuild, Stories[story].Events);

        await shouldEndAsItDoesAsync(story, story == "cancelled last" || rebuild == Pages.RebuiltByIdentity);
    }

    // marten#6552: details that go and come back in one page are deleted too, so the notes hear of it wherever the pages end.
    // Before, the notes from before the deletion stayed then.
    private async Task shouldEndAsItDoesAsync(string story, bool _)
    {
        var (events, address, depot, city, notes) = Stories[story];
        (await loadAsync<BdParcel>(Parcel))?.Address.ShouldBe(address);
        (await loadAsync<BdParcel>(Parcel) == null).ShouldBe(address == null);
        (await loadAsync<BdDetails>(Parcel))?.Address.ShouldBe("");
        (await loadAsync<BdDetails>(Parcel))?.Depot.ShouldBe(depot);
        (await loadAsync<BdDetails>(Parcel) == null).ShouldBe(depot == null);
        (await loadAsync<BdRoute>(Parcel))?.Depot.ShouldBe(depot);
        (await loadAsync<BdRoute>(Parcel))?.City.ShouldBe(city);
        (await loadAsync<BdRoute>(Parcel) == null).ShouldBe(depot == null);
        (await loadAsync<BdNote>(Parcel))?.Notes.ShouldBe(notes ?? -1);
        (await loadAsync<BdNote>(Parcel) == null).ShouldBe(notes == null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task updates_come_first_and_a_deletion_where_its_event_stands(bool byMethod)
    {
        use((byMethod ? new BdParcelByMethodProjection() : new BdParcelProjection(), 1), (new BdDiaryProjection(), 2));
        await pageAsync(new BdRegistered("Main Street 1"));

        await appendAsync(new BdScanned("Austin"), new BdVoided(), new BdScanned("Boston"));
        await appendToAsync(Guid.NewGuid(), new BdRegistered("Elm Street 2"));
        await pageAsync();

        (await loadAsync<BdDiary>("all")).ShouldNotBeNull().Told.ShouldBe([
            "parcel to Main Street 1", "parcel to Elm Street 2", "scanned in Austin", "parcel gone", "scanned in Boston"
        ]);
    }

    // marten#6552: the deletion where its event stands, and the update with the final state behind it. Before, a page that
    // held both gave only the update, and the details kept what they had from before the deletion.
    [Fact]
    public async Task a_stored_document_that_goes_and_comes_back_in_a_page_is_deleted_and_updated()
    {
        useParcels((new BdDiaryProjection(), 2));
        await pageAsync(new BdRegistered("Main Street 1"));

        await pageAsync(new BdScanned("Austin"), new BdVoided(), new BdRegistered("Elm Street 2"));

        (await loadAsync<BdDiary>("all")).ShouldNotBeNull().Told.ShouldBe([
            "parcel to Main Street 1", "scanned in Austin", "parcel gone", "parcel to Elm Street 2"
        ]);
        var details = (await loadAsync<BdDetails>()).ShouldNotBeNull();
        (details.Address, details.Depot).ShouldBe(("Elm Street 2", ""));
        theDetails.Told.ShouldBe([theParcel]);
    }

    // Every way to cut a story of a parcel that is cancelled and registered again into pages, with or without a page that
    // stored the parcel before. A bit for each event, set when a page ends behind it.
    public static TheoryData<int> EveryCutOfAComeBack => [.. Enumerable.Range(0, 1 << 4)];

    [Theory]
    [MemberData(nameof(EveryCutOfAComeBack))]
    public async Task a_document_that_comes_back_ends_the_same_wherever_the_pages_end(int cut)
    {
        useParcels((new BdTombstoneProjection(), 2), (new BdNoteProjection(), 3));

        object[] events =
            [new BdRegistered("Main Street 1"), new BdScanned("Austin"), new BdNoted(theParcel), new BdVoided(), new BdRegistered("Elm Street 2")];
        for (var i = 0; i < events.Length; i++)
        {
            await appendAsync(events[i]);
            if (i == events.Length - 1 || (cut & (1 << i)) != 0) await pageAsync();
        }

        (await loadAsync<BdParcel>()).ShouldNotBeNull().Address.ShouldBe("Elm Street 2");
        var details = (await loadAsync<BdDetails>()).ShouldNotBeNull();
        (details.Address, details.Depot).ShouldBe(("Elm Street 2", ""));
        (await loadAsync<BdNote>()).ShouldBeNull();

        // As marten#6544 decided: a parcel that was never stored makes no tombstone, the deletion alone never makes a
        // document. Stored, it is a deletion like any other.
        var stored = (cut & 0b111) != 0;
        (await loadAsync<BdTombstone>())?.Deletions.ShouldBe(1);
        (await loadAsync<BdTombstone>() != null).ShouldBe(stored);
    }

    [Theory]
    [InlineData(Pages.RebuiltBySequence)]
    [InlineData(Pages.RebuiltByIdentity)]
    public async Task and_a_rebuild_gives_the_same(Pages rebuild)
    {
        // A tombstone can't say what it needs in a rebuild by identity, so it isn't in here
        useParcels((new BdNoteProjection(), 3));

        await runAsync(rebuild, new BdRegistered("Main Street 1"), new BdScanned("Austin"), new BdNoted(theParcel),
            new BdVoided(), new BdRegistered("Elm Street 2"));

        (await loadAsync<BdParcel>()).ShouldNotBeNull().Address.ShouldBe("Elm Street 2");
        var details = (await loadAsync<BdDetails>()).ShouldNotBeNull();
        (details.Address, details.Depot).ShouldBe(("Elm Street 2", ""));
        (await loadAsync<BdNote>()).ShouldBeNull();
    }

    [Fact]
    public async Task several_documents_deleted_at_different_places()
    {
        useParcels((new BdDiaryProjection(), 2));
        var other = Guid.NewGuid();
        await appendToAsync(other, new BdRegistered("Elm Street 2"));
        await pageAsync(new BdRegistered("Main Street 1"));

        await appendAsync(new BdScanned("Austin"));
        await appendToAsync(other, new BdScanned("Boston"), new BdVoided());
        await appendAsync(new BdScanned("Dallas"), new BdVoided());
        await pageAsync();

        (await loadAsync<BdDiary>("all")).ShouldNotBeNull().Told.Skip(2).ShouldBe([
            "scanned in Austin", "scanned in Boston", "parcel gone", "scanned in Dallas", "parcel gone"
        ]);
        await nothingShouldBeLeftAsync();
        (await loadAsync<BdDetails>(other)).ShouldBeNull();
    }

    [Fact]
    public async Task an_event_projection_hears_of_it_at_the_same_place()
    {
        var listener = new BdListener();
        useParcels((listener, 2));
        await pageAsync(new BdRegistered("Main Street 1"));

        await pageAsync(new BdScanned("Austin"), new BdVoided(), new BdScanned("Boston"));

        listener.Heard.Where(x => x == typeof(BdScanned) || x == typeof(ProjectionDeleted<BdParcel, Guid>))
            .ShouldBe([typeof(BdScanned), typeof(ProjectionDeleted<BdParcel, Guid>), typeof(BdScanned)]);
    }

    [Fact]
    public async Task a_page_with_the_deletion_of_a_stored_document_that_is_built_again()
    {
        useParcels((new BdTotalsProjection(), 2), (new BdNoteProjection(), 3));
        await pageAsync(new BdRegistered("Main Street 1"), new BdScanned("Austin"), new BdNoted(theParcel));

        await appendToAsync(Guid.NewGuid(), new BdScanned("Boston"), new BdPoisoned());
        await pageAsync(new BdScanned("Dallas"), new BdNoted(theParcel), new BdVoided());

        await theAgent.Received().RecordDeadLetterEventAsync(Arg.Any<DeadLetterEvent>());
        await nothingShouldBeLeftAsync();
        var totals = (await loadAsync<BdTotals>("all")).ShouldNotBeNull();
        (totals.Scans, totals.Deletions).ShouldBe((3, 1));
    }
}
