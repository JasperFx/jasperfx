using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Shouldly;
using Xunit;

namespace EventTests.Tags;

/// <summary>
/// jasperfx#1317: FetchTagValuesAsync ships as a default interface member so out-of-tree IEventDatabase
/// implementors keep compiling. An empty page would read as "no event carries this tag", so the default throws.
/// </summary>
public class TagValueListingDefaultsTests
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
    public async Task the_default_throws_rather_than_answering_an_empty_page()
    {
        IEventDatabase database = new BareEventDatabase();

        var ex = await Should.ThrowAsync<NotSupportedException>(() =>
            database.FetchTagValuesAsync(new TagValueQuery("StudentId"), CancellationToken.None));

        ex.Message.ShouldContain("jasperfx#1317");
        ex.Message.ShouldContain(nameof(BareEventDatabase));
    }

    [Fact]
    public void a_query_starts_at_the_first_value_with_the_default_page_size()
    {
        var query = new TagValueQuery("StudentId");

        query.TagName.ShouldBe("StudentId");
        query.TenantId.ShouldBeNull();
        query.After.ShouldBeNull();
        query.Prefix.ShouldBeNull();
        query.PageSize.ShouldBe(TagValueQuery.DefaultPageSize);
        TagValueQuery.DefaultPageSize.ShouldBe(100);

        query.AssertIsWellFormed();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void a_page_size_below_one_is_refused(int pageSize)
        => Should.Throw<ArgumentOutOfRangeException>(() =>
            new TagValueQuery("StudentId") { PageSize = pageSize }.AssertIsWellFormed());

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void a_blank_tag_name_is_refused(string tagName)
        => Should.Throw<ArgumentException>(() => new TagValueQuery(tagName).AssertIsWellFormed());

    [Fact]
    public void the_empty_page_has_nothing_after_it()
    {
        TagValuePage.Empty.Values.ShouldBeEmpty();
        TagValuePage.Empty.NextAfter.ShouldBeNull();
    }

    [Fact]
    public void a_summary_carries_its_counts()
    {
        var summary = new TagValueSummary("c-12", 4, 10, 48);

        summary.ShouldBe(new TagValueSummary("c-12", 4, 10, 48));
        summary.EventCount.ShouldBe(4);
        summary.FirstSequence.ShouldBe(10);
        summary.LastSequence.ShouldBe(48);
    }
}
