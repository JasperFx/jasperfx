using JasperFx.Events;
using JasperFx.Events.InMemory;
using JasperFx.Events.Tags;
using Shouldly;

namespace InMemoryEventStoreTests;

/// <summary>
/// jasperfx#1318 on the in-memory store. It refuses tag queries, so it is not enrolled in
/// <c>EventTagReadCompliance</c>; what it can do is read the tags its stored events were appended with back through
/// <see cref="EventQuery.IncludeTags" />, and refuse the <c>includeTags</c> overload of <c>QueryByTagsAsync</c>
/// rather than answer it without tags.
/// </summary>
public class reading_event_tags_back
{
    public record LockerId(Guid Value);

    public record AisleCode(string Value);

    public record LockerOpened(string By);

    public record LockerNoted(string Note);

    private readonly InMemoryDocumentStore theStore = new();

    public reading_event_tags_back()
    {
        theStore.Events.RegisterTagType<LockerId>("locker");
        theStore.Events.RegisterTagType<AisleCode>("aisle");
    }

    private async Task AppendAsync(object data, params object[] tags)
    {
        await using var session = theStore.LightweightSession();
        var wrapped = session.Events.BuildEvent(data);
        if (tags.Length > 0) wrapped.WithTag(tags);
        session.Events.Append(Guid.NewGuid(), wrapped);
        await session.SaveChangesAsync();
    }

    private async Task<PagedEvents> QueryAsync(EventQuery query)
    {
        await using var session = theStore.QuerySession();
        return await session.Events.QueryEventsAsync(query);
    }

    [Fact]
    public async Task including_tags_reads_every_tag_and_an_empty_list_for_none()
    {
        var locker = new LockerId(Guid.NewGuid());
        var aisle = new AisleCode("a01");

        await AppendAsync(new LockerOpened("ann"), locker, aisle);
        await AppendAsync(new LockerNoted("sticky"));

        var result = await QueryAsync(new EventQuery { IncludeTags = true });

        result.Events.Single(x => x.Data is LockerOpened).Tags
            .ShouldBe([new EventTag(typeof(LockerId), locker), new EventTag(typeof(AisleCode), aisle)], ignoreOrder: true);

        var noted = result.Events.Single(x => x.Data is LockerNoted);
        noted.Tags.ShouldNotBeNull();
        noted.Tags.ShouldBeEmpty();
    }

    [Fact]
    public async Task including_tags_changes_neither_the_events_nor_the_total()
    {
        await AppendAsync(new LockerOpened("ann"), new LockerId(Guid.NewGuid()));
        await AppendAsync(new LockerNoted("sticky"));
        await AppendAsync(new LockerOpened("bob"), new AisleCode("a02"));

        var without = await QueryAsync(new EventQuery { PageSize = 2 });
        var with = await QueryAsync(new EventQuery { PageSize = 2, IncludeTags = true });

        with.TotalCount.ShouldBe(without.TotalCount);
        with.Events.Select(x => x.Sequence).ShouldBe(without.Events.Select(x => x.Sequence).ToList());
    }

    [Fact]
    public async Task the_include_tags_overload_of_query_by_tags_is_refused_not_answered_without_tags()
    {
        await using var session = theStore.LightweightSession();
        IEventStoreOperations events = session.Events;

        var ex = await Should.ThrowAsync<NotSupportedException>(() =>
            events.QueryByTagsAsync(new EventTagQuery().Or(new LockerId(Guid.NewGuid())), true));

        ex.Message.ShouldContain("jasperfx#1318");
    }

    [Fact]
    public async Task the_overload_without_tags_answers_as_the_original_one_does()
    {
        await using var session = theStore.LightweightSession();
        IEventStoreOperations events = session.Events;
        var query = new EventTagQuery().Or(new LockerId(Guid.NewGuid()));

        // This store refuses tag queries either way; the overload passes the original one's answer through
        var original = await Should.ThrowAsync<NotSupportedException>(() => events.QueryByTagsAsync(query));
        var overload = await Should.ThrowAsync<NotSupportedException>(() => events.QueryByTagsAsync(query, false));

        overload.Message.ShouldBe(original.Message);
    }
}
