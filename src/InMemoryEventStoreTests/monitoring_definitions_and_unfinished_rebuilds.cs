using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace InMemoryEventStoreTests;

/// <summary>
/// jasperfx#1569: what a monitoring tool reads through <see cref="IEventStore" /> alone: the recorded definitions with
/// their mixed state and what became of a composite's members, and the rebuilds by identity that did not finish.
/// </summary>
public class monitoring_definitions_and_unfinished_rebuilds
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static InMemoryComposite shop(uint version, bool ledgerChanged, bool keepUnchanged)
    {
        var composite = new InMemoryComposite("Shop") { Version = version, KeepUnchangedMembers = keepUnchanged };
        composite.With(new SingleStreamProjection<DefinedTally, Guid> { Name = "tally" });
        composite.With(ledgerChanged
            ? new SingleStreamProjection<MonitoredLedger, Guid> { Name = "ledger" }
            : new SingleStreamProjection<DefinedLedger, Guid> { Name = "ledger" });
        return composite;
    }

    private static (InMemoryDocumentStore Store, IEventStore Events, string Database) aStoreWith(InMemoryComposite composite)
    {
        var store = new InMemoryDocumentStore();
        store.Projections.Add(composite, ProjectionLifecycle.Async);
        store.Projections.AssertValidity(store);
        IEventStore events = store;
        return (store, events, events.AllDatabases().GetAwaiter().GetResult().Single().Identifier);
    }

    private static void record(InMemoryDocumentStore store, string database, ProjectionDefinition clean,
        ProjectionDefinition current)
    {
        var at = DateTimeOffset.UtcNow;
        store.RecordProjectionDefinition(new RecordedProjectionDefinition(database, current.Name, current.Version,
            new StoredProjectionDefinition(clean, current), "Shop.dll 1.0", at, at, at));
    }

    [Fact]
    public async Task a_store_that_records_nothing_says_so_before_it_is_asked()
    {
        var (_, events, _) = aStoreWith(shop(1, false, false));

        events.TracksProjectionDefinitions.ShouldBeFalse();
        await Should.ThrowAsync<NotSupportedException>(() => events.FetchRecordedProjectionDefinitionsAsync(null, Cancellation));
    }

    [Theory]
    [InlineData(true, MemberDocuments.Kept)]
    [InlineData(false, MemberDocuments.Rebuilt)]
    public async Task a_new_version_of_a_composite_says_which_members_kept_their_documents(bool keepUnchanged,
        MemberDocuments tally)
    {
        var now = shop(2, ledgerChanged: true, keepUnchanged);
        var (store, events, database) = aStoreWith(now);
        var earlier = ProjectionDefinition.For(shop(1, ledgerChanged: false, keepUnchanged));
        var current = ProjectionDefinition.For(now);
        record(store, database, earlier, earlier);
        record(store, database, current, current);

        #region sample_fetch_recorded_projection_definitions

        if (events.TracksProjectionDefinitions)
        {
            foreach (var recorded in await events.FetchRecordedProjectionDefinitionsAsync(null, Cancellation))
            {
                foreach (var definition in recorded.Definitions)
                {
                    Console.WriteLine($"{recorded.DatabaseIdentifier} {definition.Name} v{definition.Version}: " +
                                      (definition.IsMixed ? definition.Change!.AnswerLabel : "unchanged"));

                    foreach (var member in definition.Members)
                    {
                        Console.WriteLine($"  {member.Name}: {member.Documents}");
                    }
                }

                // Registered here, and not started in that database since it began to record definitions
                foreach (var key in recorded.NotRecorded) Console.WriteLine($"  not recorded: {key.Name} v{key.Version}");
            }
        }

        #endregion

        var found = (await events.FetchRecordedProjectionDefinitionsAsync(database, Cancellation)).Single();
        found.NotRecorded.ShouldBeEmpty();

        var second = found.Definitions.Single(x => x.Version == 2);
        second.IsMixed.ShouldBeFalse();
        second.Change.ShouldBeNull();
        second.Members.Select(x => (x.Name, x.Documents))
            .ShouldBe([("tally", tally), ("ledger", MemberDocuments.Rebuilt)], ignoreOrder: true);

        // Nothing before the first version
        found.Definitions.Single(x => x.Version == 1).Members.ShouldAllBe(x => x.Documents == MemberDocuments.New);
    }

    [Fact]
    public async Task a_mixed_definition_says_what_changed_and_what_it_needs()
    {
        var now = shop(1, ledgerChanged: true, keepUnchanged: false);
        var (store, events, database) = aStoreWith(now);
        record(store, database, ProjectionDefinition.For(shop(1, ledgerChanged: false, keepUnchanged: false)),
            ProjectionDefinition.For(now));

        var definition = (await events.FetchRecordedProjectionDefinitionsAsync(null, Cancellation)).Single()
            .Definitions.Single();

        definition.IsMixed.ShouldBeTrue();
        definition.Members.Single(x => x.Name == "ledger").IsMixed.ShouldBeTrue();
        definition.Members.Single(x => x.Name == "tally").IsMixed.ShouldBeFalse();

        // Structured, so that nobody parses text
        var change = definition.Change.ShouldNotBeNull();
        change.Answer.ShouldNotBe(ProjectionChangeAnswer.Nothing);
        change.AnswerLabel.ShouldBe(ProjectionDefinitionComparison.Label(change.Answer));
        var ledger = change.Members.Single(x => x.Name == "ledger").Change;
        ledger.Changes.ShouldNotBeEmpty();
        ledger.Changes.ShouldAllBe(x => x.Key.Length > 0);
        ledger.Caveat.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task an_unknown_database_is_refused_with_the_names_of_the_others()
    {
        var (store, events, database) = aStoreWith(shop(1, false, false));
        var definition = ProjectionDefinition.For(shop(1, false, false));
        record(store, database, definition, definition);

        var refused = await Should.ThrowAsync<ArgumentException>(() =>
            events.FetchRecordedProjectionDefinitionsAsync("nowhere", Cancellation));
        refused.Message.ShouldContain(database);
    }

    [Fact]
    public async Task an_unfinished_rebuild_by_identity_is_listed_until_it_finishes()
    {
        var services = new ServiceCollection();
        services.AddInMemoryStoreForPrototyping(store =>
        {
            store.ConfigureEvents(e => e.AddEventType(typeof(Flaky)));
            store.ConfigureProjections(g => g.Snapshot<FlakyTally>(SnapshotLifecycle.Async));
        });
        var theStore = services.BuildServiceProvider().GetRequiredService<InMemoryDocumentStore>();
        IEventStore events = theStore;
        var database = (await events.AllDatabases()).Single();
        var shard = theStore.AllShards().Single().Name;

        events.SupportsRebuildByIdentity.ShouldBeTrue();
        (await events.FetchUnfinishedRebuildsByIdentityAsync(null, Cancellation)).ShouldBeEmpty();

        await using (var session = theStore.LightweightSession())
        {
            session.Events.Append(Guid.NewGuid(), new Flaky());
            session.Events.Append(Guid.NewGuid(), new Flaky());
            await session.SaveChangesAsync(Cancellation);
        }

        var source = theStore.RebuildByIdentitySourceFor(database);
        await source.PrepareAsync(
            new RebuildByIdentityRequest(shard, 2, IdentityAccess.SingleStream) { IdentityType = typeof(Guid) },
            Cancellation);

        #region sample_fetch_unfinished_rebuilds_by_identity

        if (events.SupportsRebuildByIdentity)
        {
            foreach (var rebuild in await events.FetchUnfinishedRebuildsByIdentityAsync(null, Cancellation))
            {
                Console.WriteLine($"{rebuild.DatabaseIdentifier} {rebuild.ProjectionName} v{rebuild.Version} " +
                                  $"({rebuild.IdentitySource}): {rebuild.Status.State}, " +
                                  $"{rebuild.Status.Completed} of {rebuild.Status.Total} done, {rebuild.Status.Failed} failed");
            }
        }

        #endregion

        var unfinished = (await events.FetchUnfinishedRebuildsByIdentityAsync(database.Identifier, Cancellation)).Single();
        unfinished.ProjectionName.ShouldBe(shard.Name);
        unfinished.Version.ShouldBe(shard.Version);
        unfinished.CompositeName.ShouldBeNull();
        unfinished.IdentitySource.ShouldBe(IdentityAccessClass.SingleStream);
        unfinished.Status.State.ShouldBe(RebuildByIdentityState.Rebuilding);
        unfinished.Status.Total.ShouldBe(2);

        // An abandoned one stops the shard as well
        await source.BeginAbandonAsync(shard, Cancellation);
        (await events.FetchUnfinishedRebuildsByIdentityAsync(null, Cancellation)).Single().Status.State
            .ShouldBe(RebuildByIdentityState.Abandoned);
    }
}

public class MonitoredLedger
{
    public Guid Id { get; set; }
    public long Total { get; set; }

    public void Apply(DefinedCounted e) => Total += 2;
}
