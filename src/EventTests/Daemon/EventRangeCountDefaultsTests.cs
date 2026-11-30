using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace EventTests.Daemon;

/// <summary>
/// jasperfx#1312: CountEventsInRangesAsync ships as a default interface member so the out-of-tree
/// IEventDatabase implementors keep compiling. Zero means "caught up", so the default must throw rather than
/// answer.
/// </summary>
public class EventRangeCountDefaultsTests
{
    private class BareEventDatabase : IEventDatabase
    {
        public string Identifier => "bare";
        public Uri DatabaseUri => new("test://bare");
        public ShardStateTracker Tracker => throw new NotImplementedException();
        public string StorageIdentifier => "bare";

        public Task StoreDeadLetterEventAsync(object storage, DeadLetterEvent deadLetterEvent, CancellationToken token)
            => throw new NotImplementedException();

        public Task EnsureStorageExistsAsync(Type storageType, CancellationToken token)
            => throw new NotImplementedException();

        public Task WaitForNonStaleProjectionDataAsync(TimeSpan timeout) => throw new NotImplementedException();

        public Task<long> ProjectionProgressFor(ShardName name, CancellationToken token = default)
            => throw new NotImplementedException();

        public Task<long?> FindEventStoreFloorAtTimeAsync(DateTimeOffset timestamp, CancellationToken token)
            => throw new NotImplementedException();

        public Task<long> FetchHighestEventSequenceNumber(CancellationToken token)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<ShardState>> AllProjectionProgress(CancellationToken token = default)
            => throw new NotImplementedException();
    }

    [Fact]
    public async Task the_default_throws_rather_than_reporting_zero()
    {
        IEventDatabase database = new BareEventDatabase();

        var ex = await Should.ThrowAsync<NotSupportedException>(() =>
            database.CountEventsInRangesAsync([(null, 0, 100)], CancellationToken.None));

        ex.Message.ShouldContain("jasperfx#1312");
        ex.Message.ShouldContain(nameof(BareEventDatabase));
    }

    [Fact]
    public async Task the_default_throws_even_for_an_empty_list()
    {
        // An empty answer to an empty question would be correct, but it would also hide that the store cannot
        // answer a real one until the first shard falls behind
        IEventDatabase database = new BareEventDatabase();

        await Should.ThrowAsync<NotSupportedException>(() =>
            database.CountEventsInRangesAsync([], CancellationToken.None));
    }

    [Fact]
    public void a_range_count_echoes_the_range()
    {
        var count = new EventRangeCount("acme", 10, 20, 4);

        count.ShouldBe(new EventRangeCount("acme", 10, 20, 4));
        count.TenantId.ShouldBe("acme");
        count.After.ShouldBe(10);
        count.UpTo.ShouldBe(20);
        count.Count.ShouldBe(4);
    }
}
