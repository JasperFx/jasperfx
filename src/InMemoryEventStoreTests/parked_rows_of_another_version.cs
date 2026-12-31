using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using Shouldly;

namespace InMemoryEventStoreTests;

public record PvPosted;

public class PvLedger
{
    public Guid Id { get; set; }
    public int Postings { get; set; }
}

public partial class PvLedgerProjection : SingleStreamProjection<PvLedger, Guid>
{
    public PvLedgerProjection() => Name = "PvLedger";

    public void Apply(PvPosted _, PvLedger ledger) => ledger.Postings++;
}

/// <summary>
/// Two versions of a projection run side by side, each with parked identities of its own. A rebuild of one clears its own
/// and leaves the other's alone.
/// </summary>
public class parked_rows_of_another_version
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(2u, new uint[] { 1, 3 })]
    [InlineData(1u, new uint[] { 2, 3 })]
    // The same version as 1
    [InlineData(0u, new uint[] { 2, 3 })]
    public async Task stay_parked_in_a_rebuild(uint rebuilt, uint[] left)
    {
        var store = new InMemoryDocumentStore();
        store.Events.AddEventType(typeof(PvPosted));
        store.Projections.Add(new PvLedgerProjection { Version = rebuilt }, ProjectionLifecycle.Async);
        var ledger = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(ledger, new PvPosted());
            await session.SaveChangesAsync(Cancellation);
        }

        foreach (var version in new uint[] { 1, 2, 3 })
        {
            store.WriteParked(new ParkedIdentity
            {
                ProjectionName = "PvLedger", ProjectionVersion = version, ShardKey = ShardName.All,
                TenantId = StorageConstants.DefaultTenantId, Identity = ledger, IdentityText = ledger.ToString("D"),
                IdentityType = "guid", FirstFailingSequence = 1
            }, new InMemoryChangeSet());
        }

        using var daemon = await store.BuildProjectionDaemonAsync();
        await daemon.RebuildProjectionAsync("PvLedger", Cancellation);

        IEventDatabase database = (await store.AllDatabases()).Single();
        (await database.FetchParkedIdentitiesAsync(new ParkedIdentityQuery(), Cancellation))
            .Select(x => x.ProjectionVersion).Order().ShouldBe(left);
    }
}
