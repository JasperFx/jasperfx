using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using NSubstitute;
using Shouldly;

namespace EventTests.Daemon;

public class AsyncOptionsTests
{
    private readonly IEventDatabase theDatabase = Substitute.For<IEventDatabase>();
    private readonly ShardName theName = new ShardName("Fake");
    private readonly CancellationToken theToken = CancellationToken.None;

    [Fact]
    public void cache_limit_per_tenant_is_disabled_by_default()
    {
        // marten#4730: the aggregate cache is OFF by default (reverted from the #422 default of
        // 1000). With the cache enabled, a batch that failed and was retried/skipped could
        // re-apply events on top of an already-mutated cached aggregate (double-apply). Caching is
        // now opt-in, and when enabled it only populates after a successful commit.
        new AsyncOptions().CacheLimitPerTenant.ShouldBe(0);
    }

    [Fact]
    public void hopper_defaults_to_two_pages()
    {
        // jasperfx#1076: a flat 5,000 made memory follow behind shards x 5,000 however small BatchSize was.
        new AsyncOptions().MaximumHopperSize.ShouldBe(1000);
    }

    [Fact]
    public void hopper_default_follows_a_batch_size_set_later()
    {
        var options = new AsyncOptions { BatchSize = 100 };

        options.MaximumHopperSize.ShouldBe(200);

        options.BatchSize = 250;
        options.MaximumHopperSize.ShouldBe(500);
    }

    [Fact]
    public void explicit_hopper_wins_over_the_derived_default()
    {
        var options = new AsyncOptions { MaximumHopperSize = 5000, BatchSize = 100 };

        options.MaximumHopperSize.ShouldBe(5000);
    }

    [Fact]
    public void start_when_released_belongs_to_the_shard()
    {
        // marten#6420: so on a composite's member it has no effect, and the composite warns about it
        var options = new AsyncOptions();
        options.WaitsForRelease.ShouldBeFalse();

        options.StartWhenReleased().ShouldBeSameAs(options);

        options.WaitsForRelease.ShouldBeTrue();
        options.ChangedShardSettings().ShouldBe([nameof(AsyncOptions.StartWhenReleased)]);
    }

    [Fact]
    public async Task determine_starting_position_if_rebuild()
    {
        var options = new AsyncOptions();
        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Rebuild, theDatabase, theToken))
            .ShouldBe(new Position(0, true));

    }

    [Fact]
    public async Task determine_starting_position_if_continuous_and_no_other_constraints()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(111L);

        var options = new AsyncOptions();
        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(111L, false));
    }

    [Fact]
    public async Task subscribe_from_present()
    {
        var options = new AsyncOptions();
        options.SubscribeFromPresent();

        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(2000L, true));
    }

    [Fact]
    public async Task do_not_match_on_database_name()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(111L);
        theDatabase.Identifier.Returns("One");

        var options = new AsyncOptions();
        options.SubscribeFromPresent("Two");

        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(111L, false));
    }

    [Fact]
    public async Task do_match_on_database_name()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(111L);
        theDatabase.Identifier.Returns("One");

        var options = new AsyncOptions();
        options.SubscribeFromPresent("One");

        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(2000L, true));
    }

    [Fact]
    public async Task subscribe_from_time_hit_with_no_prior()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(0);
        theDatabase.Identifier.Returns("One");

        var subscriptionTime = (DateTimeOffset)DateTime.Today;

        theDatabase.FindEventStoreFloorAtTimeAsync(subscriptionTime, theToken).Returns(222L);

        var options = new AsyncOptions();
        options.SubscribeFromTime(subscriptionTime);

        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(222L, true));
    }

    [Fact]
    public async Task subscribe_from_time_miss_with_no_prior()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(0);
        theDatabase.Identifier.Returns("One");

        var subscriptionTime = (DateTimeOffset)DateTime.Today;

        theDatabase.FindEventStoreFloorAtTimeAsync(subscriptionTime, theToken).Returns((long?)null);

        var options = new AsyncOptions();
        options.SubscribeFromTime(subscriptionTime);

        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(0, false));
    }

    [Fact]
    public async Task subscribe_from_time_hit_with_prior_lower_than_threshold()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(200L);
        theDatabase.Identifier.Returns("One");

        var subscriptionTime = (DateTimeOffset)DateTime.Today;

        theDatabase.FindEventStoreFloorAtTimeAsync(subscriptionTime, theToken).Returns(222L);

        var options = new AsyncOptions();
        options.SubscribeFromTime(subscriptionTime);

        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(222L, true));
    }

    [Fact]
    public async Task subscribe_from_time_hit_with_prior_higher_than_threshold()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(500L);
        theDatabase.Identifier.Returns("One");

        var subscriptionTime = (DateTimeOffset)DateTime.Today;

        theDatabase.FindEventStoreFloorAtTimeAsync(subscriptionTime, theToken).Returns(222L);

        var options = new AsyncOptions();
        options.SubscribeFromTime(subscriptionTime);

        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(500L, false));
    }

    [Fact]
    public async Task subscribe_from_time_hit_with_prior_higher_than_threshold_and_rebuild()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(500L);
        theDatabase.Identifier.Returns("One");

        var subscriptionTime = (DateTimeOffset)DateTime.Today;

        theDatabase.FindEventStoreFloorAtTimeAsync(subscriptionTime, theToken).Returns(222L);

        var options = new AsyncOptions();
        options.SubscribeFromTime(subscriptionTime);

        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Rebuild, theDatabase, theToken))
            .ShouldBe(new Position(222L, true));
    }

    [Fact]
    public async Task subscribe_from_sequence_hit_with_no_prior()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(100);
        theDatabase.Identifier.Returns("One");

        var options = new AsyncOptions();
        options.SubscribeFromSequence(222L);

        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(222L, true));
    }

    [Fact]
    public async Task subscribe_from_sequence_miss_with_no_prior()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(0);
        theDatabase.Identifier.Returns("One");

        var options = new AsyncOptions();
        options.SubscribeFromSequence(222L);

        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(222L, true));
    }

    [Fact]
    public async Task subscribe_from_sequence_hit_with_prior_lower_than_threshold()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(200L);
        theDatabase.Identifier.Returns("One");

        var options = new AsyncOptions();
        options.SubscribeFromSequence(222L);

        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(222L, true));
    }

    [Fact]
    public async Task subscribe_from_sequence_hit_with_prior_higher_than_threshold()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(500L);
        theDatabase.Identifier.Returns("One");

        var options = new AsyncOptions();
        options.SubscribeFromSequence(222L);

        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(500L, false));
    }

    [Fact]
    public async Task subscribe_from_sequence_hit_with_prior_higher_than_threshold_and_rebuild()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(500L);
        theDatabase.Identifier.Returns("One");

        var options = new AsyncOptions();
        options.SubscribeFromSequence(222L);

        (await options.DetermineStartingPositionAsync(2000L, theName, ShardExecutionMode.Rebuild, theDatabase, theToken))
            .ShouldBe(new Position(222L, true));
    }

    [Fact]
    public async Task transition_from_inline_to_async_no_initial_progress()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(0);
        theDatabase.FetchHighestEventSequenceNumber(theToken).Returns(1234L);
        var options = new AsyncOptions();
        options.SubscribeAsInlineToAsync();

        (await options.DetermineStartingPositionAsync(1000L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(1234L, true));
    }

    [Fact]
    public async Task transition_from_inline_to_async_but_there_is_initial_progress()
    {
        theDatabase.ProjectionProgressFor(theName, theToken).Returns(1000L);
        theDatabase.FetchHighestEventSequenceNumber(theToken).Returns(2005L);
        var options = new AsyncOptions();
        options.SubscribeAsInlineToAsync();

        (await options.DetermineStartingPositionAsync(2003L, theName, ShardExecutionMode.Continuous, theDatabase, theToken))
            .ShouldBe(new Position(1000L, false));
    }




}
