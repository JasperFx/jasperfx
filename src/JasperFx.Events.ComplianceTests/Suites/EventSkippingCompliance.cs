using System;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Event skipping events and aggregates

public record SkipA;

public record SkipB;

public record SkipC;

/// <summary>Marten's <c>SimpleAggregate</c>, as the skipping tests fold it.</summary>
public partial class SkippingAggregate
{
    public Guid Id { get; set; }
    public int ACount { get; set; }
    public int BCount { get; set; }
    public int CCount { get; set; }

    public void Apply(SkipA _) => ACount++;
    public void Apply(SkipB _) => BCount++;
    public void Apply(SkipC _) => CCount++;
}

/// <summary>Marten's <c>SimpleAggregateAsString</c>.</summary>
public partial class SkippingKeyedAggregate
{
    public string Id { get; set; } = string.Empty;
    public int ACount { get; set; }
    public int BCount { get; set; }
    public int CCount { get; set; }

    public void Apply(SkipA _) => ACount++;
    public void Apply(SkipB _) => BCount++;
    public void Apply(SkipC _) => CCount++;
}

#endregion

/// <summary>
/// Events marked as skipped are left out of every aggregate read (jasperfx#1472).
/// </summary>
/// <remarks>
/// <para>
/// Ported from Marten's <c>marking_events_as_skipped_as_Guid_identified</c> and
/// <c>marking_events_as_skipped_as_string_identified</c>: a stream of A, B, B, C, C, C folds three Cs, the Cs are
/// marked skipped, and the live fold, <c>FetchLatest</c> and <c>FetchForWriting</c> each fold none.
/// </para>
/// <para>
/// A declare-then-implement suite, like <see cref="UpcastingCompliance{TFixture,TOperations,TQuerySession}" />: no
/// shared surface marks an event skipped, so the fixture does it (<c>MarkEventsAsSkippedAsync</c>), and the store is
/// built with <see cref="ComplianceStoreConfig.EnableEventSkipping" />. Gated on <c>SupportsEventSkipping</c>, default
/// false. Left with Marten: the <c>is_skipped</c> column test (storage layout), the per-tenant marking overload and the
/// async-snapshot cases of Bug_6302 / Bug_6314, which want a seam for a daemon-side failure first.
/// </para>
/// </remarks>
[RequiresCapability("SupportsEventSkipping")]
public abstract class EventSkippingCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static void addEventTypes(ComplianceStoreConfig config)
    {
        config.EnableEventSkipping = true;
        config.AddEventType<SkipA>();
        config.AddEventType<SkipB>();
        config.AddEventType<SkipC>();
    }

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_event_skipping";
        addEventTypes(config);
    };

    private static readonly Action<ComplianceStoreConfig> _stringConfiguration = config =>
    {
        config.SchemaName = "compliance_event_skipping_string";
        config.StreamIdentity = Events.StreamIdentity.AsString;
        addEventTypes(config);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    // A store that cannot skip events must not be asked to build a store that enables it
    public override async ValueTask InitializeAsync()
    {
        if (theFixture.SupportsEventSkipping)
        {
            await base.InitializeAsync();
        }
        else
        {
            await theFixture.InitializeAsync();
        }
    }

    private void skipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsEventSkipping, "This event store cannot mark events as skipped");

    private static object[] story() => [new SkipA(), new SkipB(), new SkipB(), new SkipC(), new SkipC(), new SkipC()];

    // The InitializeAsync of Marten's marking_events_as_skipped_as_Guid_identified: three Cs before, then skip them
    private async Task<Guid> aStreamWithItsCsSkippedAsync()
    {
        var streamId = Guid.NewGuid();
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<SkippingAggregate>(streamId, story());
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            (await EventsFor(session).AggregateStreamAsync<SkippingAggregate>(streamId, token: Cancellation))
                .ShouldNotBeNull().CCount.ShouldBe(3);

            var events = await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation);
            await theFixture.MarkEventsAsSkippedAsync(events.Where(x => x.Data is SkipC).Select(x => x.Sequence)
                .ToArray());
        }

        return streamId;
    }

    private async Task<string> aKeyedStreamWithItsCsSkippedAsync()
    {
        await theFixture.ConfigureAsync(_stringConfiguration);
        await theFixture.CleanEventDataAsync();

        var key = "skipping-" + Guid.NewGuid().ToString("N");
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(key, story());
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            (await EventsFor(session).AggregateStreamAsync<SkippingKeyedAggregate>(key, token: Cancellation))
                .ShouldNotBeNull().CCount.ShouldBe(3);

            var events = await EventsFor(session).FetchStreamAsync(key, token: Cancellation);
            await theFixture.MarkEventsAsSkippedAsync(events.Where(x => x.Data is SkipC).Select(x => x.Sequence)
                .ToArray());
        }

        return key;
    }

    // Marten: marking_events_as_skipped_as_Guid_identified.use_skip_for_realsies_and_live_aggregation
    [Fact]
    public async Task a_live_fold_leaves_skipped_events_out()
    {
        skipUnlessSupported();
        var streamId = await aStreamWithItsCsSkippedAsync();

        await using var session = OpenSession();
        var aggregate = await EventsFor(session).AggregateStreamAsync<SkippingAggregate>(streamId, token: Cancellation);
        aggregate.ShouldNotBeNull();
        aggregate.CCount.ShouldBe(0);
        aggregate.BCount.ShouldBe(2);
    }

    // Marten: marking_events_as_skipped_as_Guid_identified.applies_to_fetch_latest_as_live
    [Fact]
    public async Task fetch_latest_leaves_skipped_events_out()
    {
        skipUnlessSupported();
        var streamId = await aStreamWithItsCsSkippedAsync();

        await using var session = OpenSession();
        (await EventsFor(session).FetchLatest<SkippingAggregate>(streamId, Cancellation))
            .ShouldNotBeNull().CCount.ShouldBe(0);
    }

    // Marten: marking_events_as_skipped_as_Guid_identified.applies_to_fetch_fetch_for_writing_as_live
    [Fact]
    public async Task fetch_for_writing_leaves_skipped_events_out()
    {
        skipUnlessSupported();
        var streamId = await aStreamWithItsCsSkippedAsync();

        await using var session = OpenSession();
        var stream = await EventsFor(session).FetchForWriting<SkippingAggregate>(streamId, Cancellation);
        stream.Aggregate.ShouldNotBeNull().CCount.ShouldBe(0);
    }

    // Marten: marking_events_as_skipped_as_string_identified.use_skip_for_realsies_and_live_aggregation
    [Fact]
    public async Task a_live_fold_of_a_string_keyed_stream_leaves_skipped_events_out()
    {
        skipUnlessSupported();
        var key = await aKeyedStreamWithItsCsSkippedAsync();

        await using var session = OpenSession();
        (await EventsFor(session).AggregateStreamAsync<SkippingKeyedAggregate>(key, token: Cancellation))
            .ShouldNotBeNull().CCount.ShouldBe(0);
    }

    // Marten: marking_events_as_skipped_as_string_identified.applies_to_fetch_latest_as_live
    [Fact]
    public async Task fetch_latest_of_a_string_keyed_stream_leaves_skipped_events_out()
    {
        skipUnlessSupported();
        var key = await aKeyedStreamWithItsCsSkippedAsync();

        await using var session = OpenSession();
        (await EventsFor(session).FetchLatest<SkippingKeyedAggregate>(key, Cancellation))
            .ShouldNotBeNull().CCount.ShouldBe(0);
    }

    // Marten: marking_events_as_skipped_as_string_identified.applies_to_fetch_fetch_for_writing_as_live
    [Fact]
    public async Task fetch_for_writing_a_string_keyed_stream_leaves_skipped_events_out()
    {
        skipUnlessSupported();
        var key = await aKeyedStreamWithItsCsSkippedAsync();

        await using var session = OpenSession();
        var stream = await EventsFor(session).FetchForWriting<SkippingKeyedAggregate>(key, Cancellation);
        stream.Aggregate.ShouldNotBeNull().CCount.ShouldBe(0);
    }
}
