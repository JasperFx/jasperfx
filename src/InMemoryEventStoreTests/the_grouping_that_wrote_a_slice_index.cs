using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.InMemory;
using JasperFx.Events.InMemory.Projections;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace InMemoryEventStoreTests;

public record Rated(Guid Film, Guid Critic);

public class Rating
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

public partial class RatingProjection : MultiStreamProjection<Rating, Guid>
{
    public RatingProjection(bool indexed = true, bool byCritic = false)
    {
        Name = "Rating";
        if (byCritic)
        {
            Identities<Rated>(x => [x.Film, x.Critic]);
        }
        else
        {
            Identity<Rated>(x => x.Film);
        }

        if (indexed) Options.UseSliceIndex(SliceIndexRetention.Full);
    }

    public void Apply(Rated e, Rating rating) => rating.Count++;
}

public class RatingGrouper : IJasperFxAggregateGrouper<Guid, IInMemoryQuerySession>
{
    public Task Group(IInMemoryQuerySession session, IReadOnlyList<IEvent> events, IEventGrouping<Guid> grouping)
    {
        grouping.AddEvents<Rated>(x => x.Film, events);
        return Task.CompletedTask;
    }
}

public partial class RatingWithoutRulesProjection : MultiStreamProjection<Rating, Guid>
{
    public RatingWithoutRulesProjection()
    {
        Name = "RatingWithoutRules";
        Options.UseSliceIndex(SliceIndexRetention.Full);
    }

    public void Apply(Rated e, Rating rating) => rating.Count++;
}

/// <summary>
/// jasperfx#1571: a slice index is what a grouping answered. It is only as good as the grouping of today while nothing
/// that decides who gets an event changed, so the index carries a hash of that.
/// </summary>
public class the_grouping_that_wrote_a_slice_index : IAsyncLifetime
{
    private readonly InMemoryDocumentStore theStore = new();
    private InMemoryEventDatabase theDatabase = null!;
    private long theCommitted;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        theStore.Events.AddEventType(typeof(Rated));
        theDatabase = (InMemoryEventDatabase)(await theStore.AllDatabases()).Single();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static long hashOf(IHasIdentitySources projection)
    {
        projection.TryGetGroupingCode(out var hash, out var reason).ShouldBeTrue(reason);
        hash.ShouldBeGreaterThan(0);
        return hash;
    }

    private static T valid<T>(T projection) where T : ProjectionBase
    {
        projection.AssembleAndAssertValidity();
        return projection;
    }

    private Task<long?> startAsync() => markAsync(SliceIndexMarks.KeyFor("Rating", 1));

    private Task<long?> writtenByAsync() => markAsync(SliceIndexMarks.GroupingKeyFor("Rating", 1));

    private async Task<long?> markAsync(string key)
        => await ((IEventDatabase)theDatabase).FetchEventRangeMarkAsync(key, null, Cancellation);

    private Task setMarkAsync(string key, long mark)
        => ((IEventDatabase)theDatabase).SetEventRangeMarkAsync(key, null, mark, Cancellation);

    // One run of a shard: a new runner over the same storage, from where the last one stopped
    private async Task<long> runAsync(RatingProjection projection)
    {
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new Rated(Guid.NewGuid(), Guid.NewGuid()));
            await session.SaveChangesAsync(Cancellation);
        }

        projection.Lifecycle = ProjectionLifecycle.Async;
        valid(projection);

        var shard = ((IProjectionSource<IInMemoryDocumentSession, IInMemoryQuerySession>)projection).Shards().Single();
        await using var execution = shard.Factory.BuildExecution(theStore, theDatabase, NullLogger.Instance, shard.Name);

        var agent = Substitute.For<ISubscriptionAgent>();
        agent.Name.Returns(shard.Name);
        agent.Metrics.Returns(Substitute.For<ISubscriptionMetrics>());

        var page = await theStore.BuildEventLoader(theDatabase, NullLogger.Instance, shard.Filters, shard.Options)
            .LoadAsync(new EventRequest
            {
                Floor = theCommitted,
                HighWater = theStore.HighestEventSequence(),
                BatchSize = 100,
                Name = shard.Name,
                ErrorOptions = theStore.Projections.Errors,
                Metrics = agent.Metrics
            }, Cancellation);

        await execution.ProcessRangeAsync(new EventRange(agent, page.Floor, page.Ceiling) { Events = page });
        theCommitted = page.Ceiling;
        return theCommitted;
    }

    [Fact]
    public void two_instances_of_a_projection_have_the_same_grouping()
        => hashOf(valid(new RatingProjection())).ShouldBe(hashOf(valid(new RatingProjection())));

    [Fact]
    public void a_different_rule_is_a_different_grouping()
        => hashOf(valid(new RatingProjection())).ShouldNotBe(hashOf(valid(new RatingProjection(byCritic: true))));

    [Fact]
    public void turning_the_index_on_does_not_change_the_grouping()
        => hashOf(valid(new RatingProjection())).ShouldBe(hashOf(valid(new RatingProjection(indexed: false))));

    [Fact]
    public void archived_events_that_join_in_change_the_grouping()
    {
        var archived = new RatingProjection { IncludeArchivedEvents = true };
        hashOf(valid(archived)).ShouldNotBe(hashOf(valid(new RatingProjection())));
    }

    private static ProjectionDefinition definition(string handler, string @class)
    {
        var builder = new ProjectionDefinitionBuilder("Rating", 1);
        builder.IdentityRule("App.Rated", "Identity");
        builder.Set(DefinitionKeys.Code + "App.RatingProjection:Apply(Rated,Rating)", handler);
        builder.Set(DefinitionKeys.Code + "App.RatingProjection:class", @class);
        return builder.Build();
    }

    [Fact]
    public void the_code_of_a_handler_is_not_part_of_the_grouping()
    {
        GroupingCode.HashOf(definition("a", "1")).ShouldBe(GroupingCode.HashOf(definition("b", "1")));
        GroupingCode.HashOf(definition("a", "1")).ShouldNotBe(GroupingCode.HashOf(definition("a", "2")));
    }

    [Fact]
    public void a_grouper_with_a_class_of_its_own_is_part_of_the_grouping()
    {
        ProjectionCodeHashes.For(typeof(RatingGrouper)).Single().Component.ShouldBe("class");

        var projection = new RatingWithoutRulesProjection();
        projection.CustomGrouping(new RatingGrouper());
        hashOf(valid(projection));
    }

    [Fact]
    public void a_rule_written_outside_the_projection_class_can_not_be_vouched_for()
    {
        var projection = new RatingWithoutRulesProjection();
        projection.Identity<Rated>(x => x.Critic);

        IHasIdentitySources grouped = valid(projection);
        grouped.TryGetGroupingCode(out _, out var reason).ShouldBeFalse();
        reason.ShouldContain(nameof(the_grouping_that_wrote_a_slice_index));
    }

    [Fact]
    public async Task a_new_index_says_who_wrote_it()
    {
        await runAsync(new RatingProjection());
        await runAsync(new RatingProjection());

        (await startAsync()).ShouldBe(0);
        (await writtenByAsync()).ShouldBe(hashOf(valid(new RatingProjection())));
    }

    [Fact]
    public async Task an_index_two_groupings_wrote_to_vouches_for_neither()
    {
        await runAsync(new RatingProjection());
        await runAsync(new RatingProjection(byCritic: true));
        (await writtenByAsync()).ShouldBe(0);

        // Back to the first grouping: the rows of the second are still in there
        await runAsync(new RatingProjection());
        (await writtenByAsync()).ShouldBe(0);
        (await startAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task an_index_from_before_this_was_recorded_vouches_for_nothing()
    {
        await setMarkAsync(SliceIndexMarks.KeyFor("Rating", 1), 0);
        theCommitted = 1;
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new Rated(Guid.NewGuid(), Guid.NewGuid()));
            await session.SaveChangesAsync(Cancellation);
        }

        await runAsync(new RatingProjection());

        (await writtenByAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task an_index_that_was_off_for_a_while_starts_where_it_is_turned_on_again()
    {
        await runAsync(new RatingProjection());
        var until = await runAsync(new RatingProjection(indexed: false));
        (await startAsync()).ShouldBe(SliceIndexMarks.Interrupted);

        await runAsync(new RatingProjection());
        (await startAsync()).ShouldBe(until);
        (await writtenByAsync()).ShouldBe(hashOf(valid(new RatingProjection())));
    }
}
