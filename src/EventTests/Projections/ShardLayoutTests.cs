using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections;

// marten#6005: the ranges of slices the shards of a projection own, and which shards can't run beside each other
public class ShardLayoutTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(16)]
    [InlineData(256)]
    [InlineData(1024)]
    public void the_ranges_hold_every_slice_once(int shardCount)
    {
        var ranges = SliceRange.For(shardCount);

        ranges.Count.ShouldBe(shardCount);
        for (var slice = 0; slice < StreamSlices.Count; slice++) ranges.Count(x => x.Contains(slice)).ShouldBe(1);
        ranges.ShouldAllBe(x => x.ShardCount == shardCount);

        // The names sort like the ranges, and every one is read back
        ranges.Select(x => x.ShardKey).ShouldBe(ranges.Select(x => x.ShardKey).OrderBy(x => x, StringComparer.Ordinal));
        foreach (var range in ranges)
        {
            SliceRange.TryParse(range.ShardKey, out var parsed).ShouldBeTrue();
            parsed.ShouldBe(range);
        }
    }

    [Fact]
    public void the_shard_keys()
    {
        SliceRange.For(2).Select(x => x.ShardKey).ShouldBe(["0000-0511", "0512-1023"]);
        SliceRange.For(4).Select(x => x.ShardKey).ShouldBe(["0000-0255", "0256-0511", "0512-0767", "0768-1023"]);
        SliceRange.For(1024)[7].ShardKey.ShouldBe("0007-0007");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("All")]
    [InlineData("0-255")]
    [InlineData("0000-1023")] // every slice is written All
    [InlineData("0000-0254")] // not a power of two
    [InlineData("0128-0383")] // the right size, and not one of the four
    [InlineData("0768-1024")]
    [InlineData("0255-0000")]
    [InlineData("0000_0255")]
    [InlineData("+000-0255")]
    [InlineData(" 000-0255")]
    public void what_is_no_range(string? shardKey)
    {
        SliceRange.TryParse(shardKey, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-4)]
    [InlineData(3)]
    [InlineData(2048)]
    public void a_shard_count_is_a_power_of_two_up_to_1024(int shardCount)
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new AsyncOptions { ShardCount = shardCount })
            .Message.ShouldContain("power of two");
    }

    [Fact]
    public void one_shard_keeps_its_name()
    {
        new AsyncOptions().ShardCount.ShouldBe(1);
        ShardLayout.NamesFor("Trips", 1, 1).Single().Identity.ShouldBe("Trips:All");
        ShardLayout.NamesFor("Trips", 3, 1).Single().Identity.ShouldBe("Trips:V3:All");
        ShardLayout.NamesFor("Trips", 3, 2).Select(x => x.Identity)
            .ShouldBe(["Trips:V3:0000-0511", "Trips:V3:0512-1023"]);

        // And a range is read back from the name like any other shard key
        ShardName.TryParse("Trips:V3:0512-1023", out var parsed).ShouldBeTrue();
        parsed!.ShardKey.ShouldBe("0512-1023");
        ShardLayout.ShardCountOf(parsed).ShouldBe(2);
    }

    // ---- which layouts can't run beside each other ----

    private static ShardName? otherOf(string shard, params (string Name, long Sequence)[] stored)
        => ShardLayout.FindOtherWithProgress(parse(shard), stored.Select(x => new ProjectionPosition(parse(x.Name), x.Sequence)));

    private static ShardName parse(string identity)
    {
        ShardName.TryParse(identity, out var name).ShouldBeTrue();
        return name!;
    }

    [Theory]
    [InlineData("Trips:0000-0255", "Trips:All")]
    [InlineData("Trips:0000-0255", "Trips:0512-1023")]
    [InlineData("Trips:0000-0255", "Trips:0768-0895")]
    [InlineData("Trips:All", "Trips:0512-1023")]
    [InlineData("Trips:V2:All", "Trips:V2:0512-1023")]
    public void another_layout_with_progress(string shard, string other)
    {
        otherOf(shard, (other, 12)).ShouldNotBeNull().Identity.ShouldBe(other);

        // One without progress has written nothing
        otherOf(shard, (other, 0)).ShouldBeNull();
    }

    [Theory]
    [InlineData("Trips:0000-0255", "Trips:0000-0255")]
    [InlineData("Trips:0000-0255", "Trips:0768-1023")] // the same layout
    [InlineData("Trips:0000-0255", "Trips:V2:All")] // another version
    [InlineData("Trips:0000-0255", "TripsHistory:All")]
    [InlineData("Trips:All", "Trips:All")]
    [InlineData("Trips:All", "Trips:0512-1023:acme")] // a tenant's
    [InlineData("Trips:All", "Trips:custom")]
    [InlineData("Trips:custom", "Trips:All")]
    public void nothing_in_the_way(string shard, string other)
    {
        otherOf(shard, (other, 12)).ShouldBeNull();
    }

    [Fact]
    public void the_fence_stops_one_shard_and_not_the_ranges()
    {
        otherOf("Trips:0000-0255", ("Trips:All", ShardLayout.Fence)).ShouldBeNull();
        otherOf("Trips:All", ("Trips:All", ShardLayout.Fence)).ShouldNotBeNull().Identity.ShouldBe("Trips:All");

        // The ranges say more when they are there
        otherOf("Trips:All", ("Trips:All", ShardLayout.Fence), ("Trips:0512-1023", 4), ("Trips:0000-0511", 5))
            .ShouldNotBeNull().Identity.ShouldBe("Trips:0000-0511");

        // Another number of ranges is as wrong with the fence as without
        otherOf("Trips:0000-0255", ("Trips:All", ShardLayout.Fence), ("Trips:0512-1023", 4))
            .ShouldNotBeNull().Identity.ShouldBe("Trips:0512-1023");
    }

    [Fact]
    public void while_a_rebuild_is_under_way()
    {
        // The ranges have their own rows again, and the one shard is fenced off with the sign of a rebuild
        (string, long)[] intoRanges = [("Trips:All", ShardLayout.RebuildFence), ("Trips:0000-0511", 40)];
        unfinished("Trips:0000-0511", intoRanges).ShouldBeTrue();
        unfinished("Trips:0512-1023", intoRanges).ShouldBeTrue();
        unfinished("Trips:All", intoRanges).ShouldBeTrue();

        // Back into one shard: the ranges it had carry the sign
        (string, long)[] intoOne = [("Trips:All", 40), ("Trips:0000-0511", ShardLayout.RebuildFence)];
        unfinished("Trips:All", intoOne).ShouldBeTrue();

        // Not for another version, or for a custom shard, and not when it is done
        unfinished("Trips:V2:0000-0511", intoRanges).ShouldBeFalse();
        unfinished("Trips:custom", intoRanges).ShouldBeFalse();
        unfinished("Trips:0000-0511", ("Trips:All", ShardLayout.Fence), ("Trips:0000-0511", 40)).ShouldBeFalse();

        ShardLayout.IsFence(ShardLayout.Fence).ShouldBeTrue();
        ShardLayout.IsFence(ShardLayout.RebuildFence).ShouldBeTrue();
        ShardLayout.IsFence(ShardLayout.RebuildFence - 1).ShouldBeFalse();
    }

    private static bool unfinished(string shard, params (string Name, long Sequence)[] stored)
        => ShardLayout.HasUnfinishedRebuild(parse(shard),
            stored.Select(x => new ProjectionPosition(parse(x.Name), x.Sequence)));

    [Fact]
    public void the_refusal_says_what_to_do()
    {
        new ShardCountChangedException(parse("Trips:V2:0000-0255"), parse("Trips:V2:All")).Message.ShouldBe(
            "Projection 'Trips' (version 2) is registered with ShardCount = 4, but its documents were built with ShardCount = 1, and shard 'Trips:V2:All' has progress in this database. The number of shards of a projection that has data isn't changed in place, because events would be applied a second time. Give the projection a new version, rebuild it with this configuration on every node, or set ShardCount back.");

        // Only the fence is there
        new ShardCountChangedException(parse("Trips:All"), parse("Trips:All")).Message
            .ShouldStartWith("Projection 'Trips' (version 1) is registered with ShardCount = 1, but its documents were built with a larger ShardCount. ");
    }

    // ---- where the prior version was, when it had another number of shards ----

    private static Task<long?> priorOf(string shard, params (string Name, long Sequence)[] stored)
    {
        var database = Substitute.For<IEventDatabase>();
        database.AllProjectionProgress(Arg.Any<CancellationToken>())
            .Returns(stored.Select(x => new ShardState(x.Name, x.Sequence)).ToArray());
        return EventRangeMarks.FindPriorVersionProgressAsync(database, parse(shard), CancellationToken.None);
    }

    [Fact]
    public async Task ranges_after_one_shard_are_behind_its_position()
    {
        (await priorOf("Trips:V2:0256-0511", ("Trips:All", 900), ("Trips:V2:0256-0511", 5))).ShouldBe(900);
    }

    [Fact]
    public async Task one_shard_after_ranges_is_behind_the_lowest_of_them()
    {
        (await priorOf("Trips:V2:All", ("Trips:0000-0511", 900), ("Trips:0512-1023", 300), ("Trips:All", ShardLayout.Fence)))
            .ShouldBe(300);
        (await priorOf("Trips:V2:All", ("Trips:0512-1023", 300), ("Trips:0000-0511", 900))).ShouldBe(300);
    }

    [Fact]
    public async Task ranges_after_ranges_are_behind_the_ones_with_the_same_streams()
    {
        (string, long)[] stored = [("Trips:0000-0511", 900), ("Trips:0512-1023", 300)];
        (await priorOf("Trips:V2:0256-0511", stored)).ShouldBe(900);
        (await priorOf("Trips:V2:0768-1023", stored)).ShouldBe(300);

        // The highest prior version is the one that counts
        (await priorOf("Trips:V3:0000-0255", ("Trips:0000-0511", 100), ("Trips:V2:All", 700), ("Trips:0512-1023", 5)))
            .ShouldBe(700);
    }
}
