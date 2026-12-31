using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Switchovers;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// What a store's <see cref="IProjectionCopyStorage" /> has to do (jasperfx#1572), called directly, without a daemon. The
/// facts write the progression rows and the documents themselves, so they can put a switch into any position.
/// </summary>
/// <remarks>
/// <see cref="ProjectionSwitchoverCompliance{TFixture,TOperations,TQuerySession}" /> is the other half, with the daemon. Under
/// tenant-partitioned events the rows are those of one tenant.
/// </remarks>
[RequiresCapability("SupportsProjectionSwitchovers")]
public abstract class ProjectionCopyStorageCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(10);

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_copy_storage";
        config.ProjectionSwitchovers = true;
        config.AddEventType<ParkStarted>();
        config.AddEventType<ParkTicked>();
        config.AddEventType<ParkPoisoned>();
        config.AddEventType<ParkSideEffectRecorded>();
        config.AddProjection(new CopiedWatchtowerProjection(), ProjectionLifecycle.Async);
    };

    private static readonly Action<ComplianceStoreConfig> _none = config => config.SchemaName = "compliance_copy_storage";

    // A store without support refuses the configuration, before a fact could be skipped
    protected override Action<ComplianceStoreConfig> Configuration
        => theFixture.SupportsProjectionSwitchovers ? _configuration : _none;

    private IEventDatabase theDatabase = null!;
    private IProjectionCopyStorage theStorage = null!;
    private ShardName theShard = null!;

    private IEventStore<TOperations, TQuerySession> Store => (IEventStore<TOperations, TQuerySession>)EventStore;

    // In every fact, because the base class starts from a clean store before a fact can be skipped
    private async Task startAsync()
    {
        Assert.SkipUnless(theFixture.SupportsProjectionSwitchovers,
            "This event store does not build a projection a second time beside its live tables (jasperfx#1572)");

        EventStore.SupportsProjectionSwitchovers.ShouldBeTrue("The fixture has to turn the feature on for ProjectionSwitchovers");
        theDatabase = (await EventStore.AllDatabases()).First();
        theStorage = EventStore.ProjectionCopyStorageFor(theDatabase);

        var registered = EventStore.RegisteredShardNames().Single(x => x.Name == CopiedWatchtowerProjection.ProjectionName);
        theShard = EventStore.DistributesAgentsPerTenant
            ? new ShardName(registered.Name, registered.ShardKey, registered.Version, "red")
            : registered;
    }

    private static ProjectionCopyRecord aRecord() => new()
    {
        ProjectionName = CopiedWatchtowerProjection.ProjectionName,
        Version = 1,
        CopyId = Guid.NewGuid(),
        State = ProjectionCopyState.Building,
        SwitchMode = ProjectionSwitchMode.WhenReady,
        MaxGap = 7,
        SwitchTimeout = TimeSpan.FromSeconds(11),
        StartedAt = DateTimeOffset.UtcNow,
        StartedBy = "compliance"
    };

    private async Task<ProjectionCopyRecord> createAsync()
    {
        var check = await theStorage.CreateAsync(aRecord(), Cancellation);
        check.Ok.ShouldBeTrue(string.Join("; ", check.Problems));
        return await recordAsync();
    }

    private async Task<ProjectionCopyRecord> recordAsync()
        => (await theStorage.FetchAsync(Cancellation)).Find(CopiedWatchtowerProjection.ProjectionName, 1)
            .ShouldNotBeNull();

    private async Task<ProjectionCopyRecord> changeAsync(ProjectionCopyRecord changed)
    {
        (await theStorage.TryUpdateAsync(changed, Cancellation)).ShouldBeTrue();
        return await recordAsync();
    }

    private async Task<ProjectionCopyRecord> askForSwitchAsync(ProjectionCopyRecord record)
        => await changeAsync(record with
        {
            State = ProjectionCopyState.Switching,
            SwitchId = Guid.NewGuid(),
            SwitchRequestedAt = DateTimeOffset.UtcNow,
            SwitchRequestedBy = "compliance"
        });

    private Task putAtAsync(ShardName shard, long position)
        => Store.RewindSubscriptionProgressAsync(theDatabase, shard.Identity, Cancellation, position);

    private async Task<ProjectionSwitchResult> switchAsync(ProjectionCopyRecord record, long expected)
        => await theStorage.SwitchAsync(new ProjectionSwitchRequest(record,
            record with
            {
                State = ProjectionCopyState.Switched, SwitchId = null, SwitchRequestedAt = null, SwitchRequestedBy = null,
                SwitchedAt = DateTimeOffset.UtcNow
            }, [new ProjectionPosition(theShard, expected)], _limit), Cancellation);

    private async Task writeLiveAsync<T>(T document) where T : notnull
    {
        await using var session = OpenSession();
        StoreDocument(session, document);
        await SaveChangesAsync(session);
    }

    private async Task writeToCopyAsync<T>(ProjectionCopyRecord record, T document) where T : notnull
    {
        await using var session = Store.StoreForCopy(theDatabase, record).OpenSession(theDatabase);
        StoreDocument(session, document);
        await SaveChangesAsync(session);
    }

    private async Task<string?> nameOfAsync(Guid id)
    {
        await using var session = OpenSession();
        return (await LoadDocumentAsync<ComplianceWatchtower>(session, id))?.Name;
    }

    private async Task<string?> nameInCopyAsync(ProjectionCopyRecord record, Guid id)
    {
        await using var session = Store.StoreForCopy(theDatabase, record).OpenSession(theDatabase);
        return (await LoadDocumentAsync<ComplianceWatchtower>(session, id))?.Name;
    }

    [Fact]
    public async Task a_database_without_a_copy()
    {
        await startAsync();

        var snapshot = await theStorage.FetchAsync(Cancellation);
        snapshot.Records.ShouldBeEmpty();
        snapshot.Shards.ShouldBeEmpty();
        snapshot.Now.ShouldNotBe(default);

        (await theStorage.ReadGenerationAsync(theShard, Cancellation)).ShouldBe(0);
        (await theStorage.TryUpdateAsync(aRecord(), Cancellation)).ShouldBeFalse();
        (await theStorage.CheckAsync(CopiedWatchtowerProjection.ProjectionName, 1, Cancellation)).Problems.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_projection_that_does_not_exist_has_no_copy()
    {
        await startAsync();

        (await theStorage.CheckAsync("NoSuchProjection", 1, Cancellation)).Ok.ShouldBeFalse();
        (await theStorage.CreateAsync(aRecord() with { ProjectionName = "NoSuchProjection" }, Cancellation)).Ok.ShouldBeFalse();
        (await theStorage.FetchAsync(Cancellation)).Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task the_record_is_stored_with_everything_in_it()
    {
        await startAsync();
        var record = aRecord();
        (await theStorage.CreateAsync(record, Cancellation)).Ok.ShouldBeTrue();

        var stored = await recordAsync();
        (stored with { Revision = 0 }).ToJson().ShouldBe((record with { Revision = 0 }).ToJson());
    }

    [Fact]
    public async Task a_second_copy_is_refused_and_changes_nothing()
    {
        await startAsync();
        var first = await createAsync();

        var check = await theStorage.CreateAsync(aRecord(), Cancellation);

        check.Problems.ShouldContain(x => x.Code == ProjectionCopyCodes.CopyExists);
        (await recordAsync()).CopyId.ShouldBe(first.CopyId);
    }

    [Fact]
    public async Task only_the_first_of_two_changes_from_one_revision_is_stored()
    {
        await startAsync();
        var read = await createAsync();

        (await theStorage.TryUpdateAsync(read with { MaxGap = 1 }, Cancellation)).ShouldBeTrue();
        (await theStorage.TryUpdateAsync(read with { MaxGap = 2 }, Cancellation)).ShouldBeFalse();

        var stored = await recordAsync();
        stored.MaxGap.ShouldBe(1);
        stored.Revision.ShouldBe(read.Revision + 1);
    }

    [Fact]
    public async Task of_many_changes_at_the_same_time_one_is_stored()
    {
        await startAsync();
        var read = await createAsync();

        var stored = await Task.WhenAll(Enumerable.Range(1, 10)
            .Select(i => theStorage.TryUpdateAsync(read with { MaxGap = i }, Cancellation)));

        stored.Count(x => x).ShouldBe(1);
        (await recordAsync()).Revision.ShouldBe(read.Revision + 1);
    }

    [Fact]
    public async Task a_report_is_written_over_the_last_one_with_the_time_of_the_database()
    {
        await startAsync();
        var record = await createAsync();
        var report = new ProjectionCopyShard
        {
            ProjectionName = record.ProjectionName, Version = 1, CopyId = record.CopyId, ShardIdentity = theShard.Identity,
            Stage = ProjectionCopyStage.Waiting, Node = "one", LivePosition = 5, CopyPosition = 3,

            // The store has its own
            ReportedAt = DateTimeOffset.UtcNow.AddDays(-1),
            Problem = new ProjectionCopyProblem("some-code", "Some text") { Count = 4, Tenant = "red" }
        };

        await theStorage.ReportShardAsync(report, Cancellation);
        await theStorage.ReportShardAsync(report with { Stage = ProjectionCopyStage.Following, CopyPosition = 4 }, Cancellation);

        var snapshot = await theStorage.FetchAsync(Cancellation);
        var stored = snapshot.Shards.ShouldHaveSingleItem();
        stored.Stage.ShouldBe(ProjectionCopyStage.Following);
        stored.CopyPosition.ShouldBe(4);
        stored.LivePosition.ShouldBe(5);
        stored.CopyId.ShouldBe(record.CopyId);
        stored.Node.ShouldBe("one");
        stored.Problem.ShouldBe(report.Problem);
        (snapshot.Now - stored.ReportedAt!.Value).Duration().ShouldBeLessThan(TimeSpan.FromMinutes(1));

        // A report doesn't get in the way of a change of the record
        (await recordAsync()).Revision.ShouldBe(record.Revision);
    }

    [Fact]
    public async Task a_report_without_a_record_is_dropped()
    {
        await startAsync();

        await theStorage.ReportShardAsync(new ProjectionCopyShard
        {
            ProjectionName = CopiedWatchtowerProjection.ProjectionName, Version = 1, CopyId = Guid.NewGuid(),
            ShardIdentity = theShard.Identity
        }, Cancellation);

        (await theStorage.FetchAsync(Cancellation)).Shards.ShouldBeEmpty();
    }

    [Fact]
    public async Task what_is_written_through_the_copys_store_is_not_live()
    {
        await startAsync();
        var record = await createAsync();
        var id = Guid.NewGuid();
        await writeLiveAsync(new ComplianceWatchtower { Id = id, Name = "live" });

        // The copy starts empty
        (await nameInCopyAsync(record, id)).ShouldBeNull();

        await writeToCopyAsync(record, new ComplianceWatchtower { Id = id, Name = "copy" });

        (await nameOfAsync(id)).ShouldBe("live");
        (await nameInCopyAsync(record, id)).ShouldBe("copy");
    }

    [Fact]
    public async Task documents_of_other_types_are_the_live_ones_for_a_copy_too()
    {
        await startAsync();
        var record = await createAsync();
        var id = Guid.NewGuid();
        await writeLiveAsync(new ParkedGuidCounter { Id = id, Ticks = 3 });

        await using var session = Store.StoreForCopy(theDatabase, record).OpenSession(theDatabase);
        (await LoadDocumentAsync<ParkedGuidCounter>(session, id)).ShouldNotBeNull().Ticks.ShouldBe(3);
    }

    [Fact]
    public async Task the_copys_rows_are_only_read_by_their_own_name()
    {
        await startAsync();
        await createAsync();
        await putAtAsync(theShard, 9);
        await putAtAsync(theShard.ForCopy(), 5);

        (await theDatabase.AllProjectionProgress(Cancellation)).ShouldAllBe(x => !x.ShardName.Contains(ShardName.CopySuffix));
        (await theDatabase.FetchProjectionPositionsAsync(theShard.Name, Cancellation)).Where(x => x.Sequence > 0)
            .ShouldBe([new ProjectionPosition(theShard, 9)]);
        (await theDatabase.FetchProjectionPositionsAsync(theShard.ForCopy().Name, Cancellation))
            .ShouldBe([new ProjectionPosition(theShard.ForCopy(), 5)]);
        (await theDatabase.ProjectionProgressFor(theShard.ForCopy(), Cancellation)).ShouldBe(5);
    }

    [Fact]
    public async Task a_switch_and_the_way_back()
    {
        await startAsync();
        var record = await createAsync();
        var id = Guid.NewGuid();
        await writeLiveAsync(new ComplianceWatchtower { Id = id, Name = "old" });
        await writeToCopyAsync(record, new ComplianceWatchtower { Id = id, Name = "new" });
        await putAtAsync(theShard, 9);
        await putAtAsync(theShard.ForCopy(), 9);

        record = await askForSwitchAsync(record);
        var result = await switchAsync(record, 9);

        result.Outcome.ShouldBe(ProjectionSwitchOutcome.Switched, string.Join("; ", result.Problems));
        var switched = await recordAsync();
        switched.State.ShouldBe(ProjectionCopyState.Switched);
        switched.Revision.ShouldBe(record.Revision + 1);
        (await nameOfAsync(id)).ShouldBe("new");
        (await theDatabase.ProjectionProgressFor(theShard, Cancellation)).ShouldBe(9);
        (await theDatabase.ProjectionProgressFor(theShard.ForCopy(), Cancellation)).ShouldBe(9);
        (await theStorage.ReadGenerationAsync(theShard, Cancellation)).ShouldBe(1);

        // Back: the retired tables are the ones that are not live now
        var back = await changeAsync(switched with
        {
            State = ProjectionCopyState.Building, Direction = ProjectionCopyDirection.Back
        });
        (await nameInCopyAsync(back, id)).ShouldBe("old");
        await writeToCopyAsync(back, new ComplianceWatchtower { Id = id, Name = "old, caught up" });
        await putAtAsync(theShard, 12);
        await putAtAsync(theShard.ForCopy(), 12);

        result = await switchAsync(await askForSwitchAsync(back), 12);

        result.Outcome.ShouldBe(ProjectionSwitchOutcome.Switched, string.Join("; ", result.Problems));
        (await nameOfAsync(id)).ShouldBe("old, caught up");
        (await theDatabase.ProjectionProgressFor(theShard, Cancellation)).ShouldBe(12);
        (await theStorage.ReadGenerationAsync(theShard, Cancellation)).ShouldBe(2);
    }

    [Theory]
    [InlineData(9, 8, 9)]
    [InlineData(9, 0, 9)]
    [InlineData(9, 9, 8)]
    [InlineData(10, 9, 9)]
    [InlineData(9, 10, 9)]
    public async Task a_switch_anywhere_else_is_refused_and_changes_nothing(long live, long copy, long expected)
    {
        await startAsync();
        var record = await createAsync();
        var id = Guid.NewGuid();
        await writeLiveAsync(new ComplianceWatchtower { Id = id, Name = "old" });
        await writeToCopyAsync(record, new ComplianceWatchtower { Id = id, Name = "new" });
        await putAtAsync(theShard, live);
        if (copy > 0) await putAtAsync(theShard.ForCopy(), copy);
        record = await askForSwitchAsync(record);

        var result = await switchAsync(record, expected);

        result.Outcome.ShouldBe(ProjectionSwitchOutcome.Refused);
        result.Problems.ShouldContain(x => x.Code == ProjectionCopyCodes.NotSamePosition && x.Shard == theShard.Identity);
        (await recordAsync()).ToJson().ShouldBe(record.ToJson());
        (await recordAsync()).Revision.ShouldBe(record.Revision);
        (await nameOfAsync(id)).ShouldBe("old");
        (await nameInCopyAsync(record, id)).ShouldBe("new");
        (await theStorage.ReadGenerationAsync(theShard, Cancellation)).ShouldBe(0);
        (await theDatabase.ProjectionProgressFor(theShard, Cancellation)).ShouldBe(live);
    }

    /// <summary>
    ///     A person changes the mode while the record is <see cref="ProjectionCopyState.Switching" />. The node's request
    ///     is from the revision before, so nothing changes, and the node asks again with the record as it is now. The
    ///     change is kept, and the switch isn't stopped.
    /// </summary>
    [Fact]
    public async Task a_switch_from_an_older_revision_does_nothing_and_the_next_one_keeps_the_change()
    {
        await startAsync();
        var record = await createAsync();
        await putAtAsync(theShard, 9);
        await putAtAsync(theShard.ForCopy(), 9);
        var switching = await askForSwitchAsync(record);
        var changed = await changeAsync(switching with
        {
            SwitchMode = ProjectionSwitchMode.WhenReady, SwitchModeSetBy = "compliance"
        });

        (await switchAsync(switching, 9)).Outcome.ShouldBe(ProjectionSwitchOutcome.NotSwitching);
        (await recordAsync()).Revision.ShouldBe(changed.Revision);
        (await theStorage.ReadGenerationAsync(theShard, Cancellation)).ShouldBe(0);

        (await switchAsync(changed, 9)).Outcome.ShouldBe(ProjectionSwitchOutcome.Switched);
        var switched = await recordAsync();
        switched.State.ShouldBe(ProjectionCopyState.Switched);
        switched.SwitchMode.ShouldBe(ProjectionSwitchMode.WhenReady);
        switched.SwitchModeSetBy.ShouldBe("compliance");
    }

    [Fact]
    public async Task a_switch_that_was_given_up_meanwhile_does_nothing()
    {
        await startAsync();
        var record = await createAsync();
        await putAtAsync(theShard, 9);
        await putAtAsync(theShard.ForCopy(), 9);
        var switching = await askForSwitchAsync(record);
        var given = await changeAsync(switching with { State = ProjectionCopyState.Building, SwitchId = null });

        (await switchAsync(switching, 9)).Outcome.ShouldBe(ProjectionSwitchOutcome.NotSwitching);

        (await recordAsync()).Revision.ShouldBe(given.Revision);
        (await theStorage.ReadGenerationAsync(theShard, Cancellation)).ShouldBe(0);
    }

    [Fact]
    public async Task of_two_nodes_that_switch_at_the_same_time_one_does()
    {
        await startAsync();
        var record = await createAsync();
        var id = Guid.NewGuid();
        await writeLiveAsync(new ComplianceWatchtower { Id = id, Name = "old" });
        await writeToCopyAsync(record, new ComplianceWatchtower { Id = id, Name = "new" });
        await putAtAsync(theShard, 9);
        await putAtAsync(theShard.ForCopy(), 9);
        record = await askForSwitchAsync(record);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => switchAsync(record, 9))));

        results.Count(x => x.Outcome == ProjectionSwitchOutcome.Switched).ShouldBe(1);
        results.Where(x => x.Outcome != ProjectionSwitchOutcome.Switched)
            .ShouldAllBe(x => x.Outcome == ProjectionSwitchOutcome.Busy || x.Outcome == ProjectionSwitchOutcome.NotSwitching);
        (await nameOfAsync(id)).ShouldBe("new");
        (await theStorage.ReadGenerationAsync(theShard, Cancellation)).ShouldBe(1);
    }

    [Fact]
    public async Task documents_that_only_one_side_has_are_notices()
    {
        await startAsync();
        var record = await createAsync();
        var both = Guid.NewGuid();
        await writeLiveAsync(new ComplianceWatchtower { Id = both, Name = "old" });
        await writeToCopyAsync(record, new ComplianceWatchtower { Id = both, Name = "new" });

        (await theStorage.CompareDocumentsAsync(record, Cancellation)).Notices.ShouldBeEmpty();

        await writeToCopyAsync(record, new ComplianceWatchtower { Id = Guid.NewGuid(), Name = "deleted by the application" });
        await writeToCopyAsync(record, new ComplianceWatchtower { Id = Guid.NewGuid(), Name = "deleted by the application" });
        await writeLiveAsync(new ComplianceWatchtower { Id = Guid.NewGuid(), Name = "stored by the application" });

        var check = await theStorage.CompareDocumentsAsync(record, Cancellation);
        check.Problems.ShouldBeEmpty();
        var onlyInCopy = check.Notices.Single(x => x.Code == ProjectionCopyCodes.DocumentsOnlyInCopy);
        onlyInCopy.Count.ShouldBe(2);
        onlyInCopy.NeedsPerson.ShouldBeTrue();
        var onlyInLive = check.Notices.Single(x => x.Code == ProjectionCopyCodes.DocumentsOnlyInLive);
        onlyInLive.Count.ShouldBe(1);
        onlyInLive.NeedsPerson.ShouldBeFalse();
    }

    [Fact]
    public async Task removing_a_copy_leaves_the_live_tables_and_nothing_else()
    {
        await startAsync();
        var record = await createAsync();
        var id = Guid.NewGuid();
        await writeLiveAsync(new ComplianceWatchtower { Id = id, Name = "old" });
        await writeToCopyAsync(record, new ComplianceWatchtower { Id = id, Name = "new" });
        await putAtAsync(theShard, 9);
        await putAtAsync(theShard.ForCopy(), 5);
        await theStorage.ReportShardAsync(new ProjectionCopyShard
        {
            ProjectionName = record.ProjectionName, Version = 1, CopyId = record.CopyId, ShardIdentity = theShard.Identity
        }, Cancellation);
        record = await changeAsync(record with { State = ProjectionCopyState.Removing });

        await theStorage.RemoveAsync(record, Cancellation);

        // Again, as after a crash
        await theStorage.RemoveAsync(record, Cancellation);

        var snapshot = await theStorage.FetchAsync(Cancellation);
        snapshot.Records.ShouldBeEmpty();
        snapshot.Shards.ShouldBeEmpty();
        (await theDatabase.FetchProjectionPositionsAsync(theShard.ForCopy().Name, Cancellation)).ShouldBeEmpty();
        (await theDatabase.ProjectionProgressFor(theShard, Cancellation)).ShouldBe(9);
        (await nameOfAsync(id)).ShouldBe("old");

        // The next one starts from nothing
        (await nameInCopyAsync(await createAsync(), id)).ShouldBeNull();
    }

    [Fact]
    public async Task removing_after_a_switch_drops_the_tables_that_were_live_before()
    {
        await startAsync();
        var record = await createAsync();
        var id = Guid.NewGuid();
        await writeLiveAsync(new ComplianceWatchtower { Id = id, Name = "old" });
        await writeToCopyAsync(record, new ComplianceWatchtower { Id = id, Name = "new" });
        await putAtAsync(theShard, 9);
        await putAtAsync(theShard.ForCopy(), 9);
        (await switchAsync(await askForSwitchAsync(record), 9)).Outcome.ShouldBe(ProjectionSwitchOutcome.Switched);

        await theStorage.RemoveAsync(await changeAsync(await recordAsync() with { State = ProjectionCopyState.Removing }),
            Cancellation);

        (await nameOfAsync(id)).ShouldBe("new");
        (await theStorage.FetchAsync(Cancellation)).Records.ShouldBeEmpty();
        (await theDatabase.FetchProjectionPositionsAsync(theShard.ForCopy().Name, Cancellation)).ShouldBeEmpty();

        // An agent from before the switch must stay refused
        (await theStorage.ReadGenerationAsync(theShard, Cancellation)).ShouldBe(1);
    }

    [Fact]
    public async Task the_protection_from_older_nodes_goes_on_with_a_switch_and_off_when_asked()
    {
        await startAsync();
        if (await isProtectedAsync() == null) Assert.Skip("This event store has no protection from nodes that don't know of switchovers");
        (await isProtectedAsync()).ShouldBe(false);

        // While there is a record of any kind it is refused, and nothing changes
        var record = await createAsync();
        (await isProtectedAsync()).ShouldBe(false);
        await removalIsRefusedAsync();
        await putAtAsync(theShard, 9);
        await putAtAsync(theShard.ForCopy(), 9);
        (await switchAsync(await askForSwitchAsync(record), 9)).Outcome.ShouldBe(ProjectionSwitchOutcome.Switched);
        (await isProtectedAsync()).ShouldBe(true);
        await removalIsRefusedAsync();
        (await isProtectedAsync()).ShouldBe(true);
        record = await changeAsync(await recordAsync() with { State = ProjectionCopyState.Removing });
        await removalIsRefusedAsync();

        // Dropping the old tables doesn't end it
        await theStorage.RemoveAsync(record, Cancellation);
        (await isProtectedAsync()).ShouldBe(true);

        // Again changes nothing
        (await theStorage.RemoveProtectionAsync(Cancellation)).Ok.ShouldBeTrue();
        (await isProtectedAsync()).ShouldBe(false);
        (await theStorage.RemoveProtectionAsync(Cancellation)).Ok.ShouldBeTrue();
        (await isProtectedAsync()).ShouldBe(false);
        (await theStorage.ReadGenerationAsync(theShard, Cancellation)).ShouldBe(1);

        // Only the next switch brings it back, because an older node may still run the projection while a copy is built
        record = await createAsync();
        (await isProtectedAsync()).ShouldBe(false);
        await putAtAsync(theShard.ForCopy(), 9);
        (await switchAsync(await askForSwitchAsync(record), 9)).Outcome.ShouldBe(ProjectionSwitchOutcome.Switched);
        (await isProtectedAsync()).ShouldBe(true);
        (await theStorage.ReadGenerationAsync(theShard, Cancellation)).ShouldBe(2);
    }

    private async Task<bool?> isProtectedAsync() => (await theStorage.FetchAsync(Cancellation)).IsProtected;

    private async Task removalIsRefusedAsync()
    {
        var problem = (await theStorage.RemoveProtectionAsync(Cancellation)).Problems.Single();
        problem.Code.ShouldBe(ProjectionCopyCodes.CopyExists);
        problem.Projection.ShouldBe(CopiedWatchtowerProjection.ProjectionName);
    }
}
