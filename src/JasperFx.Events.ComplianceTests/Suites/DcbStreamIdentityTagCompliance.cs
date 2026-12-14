using System;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

/// <summary>A voyage's tag, declared a stream identity: its events live in the voyage's stream.</summary>
public record VoyageId(Guid Value);

/// <summary>A second stream-identity tag, for the ambiguity and primary facts.</summary>
public record PassengerId(Guid Value);

/// <summary>A tag routed the old way, with <c>ForAggregate</c> and no stream-identity declaration.</summary>
public record ShipId(Guid Value);

/// <summary>A plain int tag, which can't key a stream and never decides one.</summary>
public record DeckNumber(int Value);

/// <summary>A string tag: a stream identity on a string-identity store, refused on a Guid one.</summary>
public record BerthCode(string Value);

public record VoyageBooked(VoyageId Voyage, decimal Fare);

public record VoyageCharged(decimal Amount);

public record VoyageBoarded(VoyageId Voyage, PassengerId Passenger);

public record ShipInspected(string Inspector);

public record BerthAssigned(string Note);

/// <summary>What a DCB decision over one voyage's tag folds.</summary>
[BoundaryAggregate]
public class VoyageSpending
{
    public decimal Fare { get; set; }
    public decimal Charged { get; set; }

    public void Apply(VoyageBooked e) => Fare = e.Fare;

    public void Apply(VoyageCharged e) => Charged += e.Amount;
}

/// <summary>
/// A plain single-stream snapshot keyed by the voyage's stream, which sees every event a boundary appended for the
/// voyage only because the tag is a stream identity.
/// </summary>
public class VoyageLedger
{
    public Guid Id { get; set; }
    public decimal Total { get; set; }
    public int Boardings { get; set; }

    public static VoyageLedger Create(VoyageBooked e) => new() { Total = e.Fare };

    public void Apply(VoyageCharged e) => Total += e.Amount;

    public void Apply(VoyageBoarded e) => Boardings++;
}

/// <summary>The aggregate <see cref="ShipId" /> is associated with through <c>ForAggregate</c>.</summary>
public class ShipLog;

/// <summary>
/// jasperfx#1419: a tag type declared a stream identity, <c>RegisterTagType&lt;TTag&gt;().AsStreamIdentity()</c>. An
/// event a DCB boundary appends goes to the stream its stream-identity tag's value keys; several distinct values are
/// refused unless exactly one tag type is primary; a stream-identity tag routes before a <c>ForAggregate</c> one; and
/// the boundary's own DCB check is what guards the decision. Without the declaration nothing changes.
/// </summary>
/// <remarks>
/// A store building its boundary with the shared <c>EventBoundary&lt;T&gt;</c> and validating its configuration through
/// <c>ProjectionGraph.AssertValidity</c> passes this with the JasperFx bump alone.
/// </remarks>
[RequiresCapability("SupportsStreamIdentityTags")]
public abstract class DcbStreamIdentityTagCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static void addEvents(ComplianceStoreConfig config)
    {
        config.AddEventType<VoyageBooked>();
        config.AddEventType<VoyageCharged>();
        config.AddEventType<VoyageBoarded>();
        config.AddEventType<ShipInspected>();
        config.AddEventType<BerthAssigned>();
    }

    private static readonly Action<ComplianceStoreConfig> _routing = config =>
    {
        config.SchemaName = "compliance_stream_identity_tags";
        addEvents(config);

        #region sample_compliance_stream_identity_tag_registration

        // The voyage's own events go to the voyage's stream
        config.RegisterStreamIdentityTagType<VoyageId>("voyage");
        config.RegisterStreamIdentityTagType<PassengerId>("passenger");

        // Routed the way it always was
        config.RegisterTagType<ShipId>("ship", typeof(ShipLog));

        // An int can't key a stream: a plain tag
        config.RegisterTagType<DeckNumber>("deck");

        #endregion

        config.Snapshot<VoyageLedger>(SnapshotLifecycle.Inline);
    };

    private static readonly Action<ComplianceStoreConfig> _primary = config =>
    {
        config.SchemaName = "compliance_stream_identity_tags_primary";
        addEvents(config);
        config.RegisterStreamIdentityTagType<VoyageId>("voyage", primary: true);
        config.RegisterStreamIdentityTagType<PassengerId>("passenger");
    };

    private static readonly Action<ComplianceStoreConfig> _undeclared = config =>
    {
        config.SchemaName = "compliance_stream_identity_tags_undeclared";
        addEvents(config);
        config.RegisterTagType<VoyageId>("voyage");
    };

    private static readonly Action<ComplianceStoreConfig> _stringStore = config =>
    {
        config.SchemaName = "compliance_stream_identity_tags_string";
        config.StreamIdentity = Events.StreamIdentity.AsString;
        addEvents(config);
        config.RegisterStreamIdentityTagType<BerthCode>("berth");
    };

    private static readonly Action<ComplianceStoreConfig> _misfit = config =>
    {
        config.SchemaName = "compliance_stream_identity_tags_misfit";
        config.StreamIdentity = Events.StreamIdentity.AsGuid;
        addEvents(config);
        config.RegisterStreamIdentityTagType<BerthCode>("berth");
    };

    protected override Action<ComplianceStoreConfig> Configuration => _routing;

    private void SkipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsStreamIdentityTags,
            "This event store does not route DCB appends by stream-identity tags (jasperfx#1419).");

    private async Task reconfigureAsync(Action<ComplianceStoreConfig> configuration)
    {
        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
    }

    private static EventTagQuery voyageQuery(Guid voyage) => EventTagQuery.For(new VoyageId(voyage));

    private IEvent tagged(TOperations session, object body, params object[] tags)
        => EventsFor(session).BuildEvent(body).WithTag(tags);

    // One DCB decision over the voyage's tag
    private async Task decideAsync(Guid voyage, Func<TOperations, object[]> events)
    {
        await using var session = OpenSession();
        var boundary = await EventsFor(session).FetchForWritingByTags<VoyageSpending>(voyageQuery(voyage), Cancellation);
        boundary.AppendMany(events(session));
        await SaveChangesAsync(session);
    }

    private Task bookAsync(Guid voyage, decimal fare = 100m)
        => decideAsync(voyage, _ => [new VoyageBooked(new VoyageId(voyage), fare)]);

    private async Task<StreamState?> streamStateAsync(Guid id)
    {
        await using var session = OpenSession();
        return await EventsFor(session).FetchStreamStateAsync(id, Cancellation);
    }

    private async Task<System.Collections.Generic.IReadOnlyList<IEvent>> streamAsync(Guid id)
    {
        await using var session = OpenSession();
        return await EventsFor(session).FetchStreamAsync(id, token: Cancellation);
    }

    #region Routing

    [Fact]
    public async Task a_boundary_appends_a_voyages_events_to_the_voyages_stream()
    {
        SkipUnlessSupported();
        var voyage = Guid.NewGuid();
        (await streamStateAsync(voyage)).ShouldBeNull();

        // The tag inferred from the event's VoyageId property
        await bookAsync(voyage);

        // Tagged explicitly
        await decideAsync(voyage, s =>
        [
            tagged(s, new VoyageCharged(30m), new VoyageId(voyage)),
            tagged(s, new VoyageCharged(12m), new VoyageId(voyage))
        ]);

        var events = await streamAsync(voyage);
        events.Select(x => x.Data.GetType()).ShouldBe([typeof(VoyageBooked), typeof(VoyageCharged), typeof(VoyageCharged)]);
        events.Select(x => x.Version).ShouldBe([1L, 2L, 3L]);

        // The tag is still written, so the boundary and tag queries find them all
        await using var session = OpenSession();
        (await EventsFor(session).QueryByTagsAsync(voyageQuery(voyage), Cancellation)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task the_document_over_the_tag_can_be_a_plain_single_stream_snapshot()
    {
        SkipUnlessSupported();
        var voyage = Guid.NewGuid();

        await bookAsync(voyage, 100m);
        await decideAsync(voyage, s => [tagged(s, new VoyageCharged(30m), new VoyageId(voyage))]);

        await using var session = OpenSession();
        (await LoadDocumentAsync<VoyageLedger>(session, voyage)).ShouldNotBeNull().Total.ShouldBe(130m);
    }

    [Fact]
    public async Task a_plain_tag_beside_it_does_not_change_the_stream()
    {
        SkipUnlessSupported();
        var voyage = Guid.NewGuid();

        await decideAsync(voyage, s =>
            [tagged(s, new VoyageCharged(5m), new DeckNumber(4), new VoyageId(voyage))]);

        (await streamAsync(voyage)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_stream_identity_tag_routes_before_a_for_aggregate_tag_written_ahead_of_it()
    {
        SkipUnlessSupported();
        var voyage = Guid.NewGuid();
        var ship = Guid.NewGuid();

        await decideAsync(voyage, s =>
            [tagged(s, new ShipInspected("Ahab"), new ShipId(ship), new VoyageId(voyage))]);

        (await streamAsync(voyage)).ShouldHaveSingleItem();
        (await streamStateAsync(ship)).ShouldBeNull();
    }

    [Fact]
    public async Task an_event_with_no_stream_identity_tag_routes_by_for_aggregate_as_before()
    {
        SkipUnlessSupported();
        var voyage = Guid.NewGuid();
        var ship = Guid.NewGuid();

        await decideAsync(voyage, s => [tagged(s, new ShipInspected("Ahab"), new ShipId(ship))]);

        (await streamAsync(ship)).ShouldHaveSingleItem().Data.ShouldBeOfType<ShipInspected>();
        (await streamStateAsync(voyage)).ShouldBeNull();
    }

    [Fact]
    public async Task without_the_declaration_each_event_gets_a_stream_of_its_own()
    {
        SkipUnlessSupported();
        await reconfigureAsync(_undeclared);
        var voyage = Guid.NewGuid();

        await decideAsync(voyage, s =>
        [
            new VoyageBooked(new VoyageId(voyage), 100m),
            tagged(s, new VoyageCharged(5m), new VoyageId(voyage))
        ]);

        (await streamStateAsync(voyage)).ShouldBeNull();

        await using var session = OpenSession();
        var events = await EventsFor(session).QueryByTagsAsync(voyageQuery(voyage), Cancellation);
        events.Count.ShouldBe(2);
        events.Select(x => x.StreamId).Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task a_string_stream_identity_keys_a_string_stream()
    {
        SkipUnlessSupported();
        await reconfigureAsync(_stringStore);

        await using (var session = OpenSession())
        {
            var boundary = await EventsFor(session).FetchForWritingByTags<VoyageSpending>(
                EventTagQuery.For(new BerthCode("B-12")), Cancellation);

            boundary.AppendOne(tagged(session, new BerthAssigned("north quay"), new BerthCode("B-12")));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        (await EventsFor(reader).FetchStreamAsync("B-12", token: Cancellation)).ShouldHaveSingleItem()
            .Data.ShouldBeOfType<BerthAssigned>();
    }

    #endregion

    #region Several stream identities

    [Fact]
    public async Task two_stream_identity_values_and_no_primary_are_refused_and_nothing_is_written()
    {
        SkipUnlessSupported();
        var voyage = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            var boundary = await EventsFor(session).FetchForWritingByTags<VoyageSpending>(voyageQuery(voyage), Cancellation);

            var ex = Should.Throw<AmbiguousTagStreamException>(() =>
                boundary.AppendOne(new VoyageBoarded(new VoyageId(voyage), new PassengerId(Guid.NewGuid()))));

            ex.EventType.ShouldBe(typeof(VoyageBoarded));
            ex.Candidates.Count.ShouldBe(2);

            await SaveChangesAsync(session);
        }

        (await streamStateAsync(voyage)).ShouldBeNull();

        await using var reader = OpenSession();
        (await EventsFor(reader).QueryByTagsAsync(voyageQuery(voyage), Cancellation)).ShouldBeEmpty();
    }

    [Fact]
    public async Task the_same_value_tagged_twice_is_one_stream()
    {
        SkipUnlessSupported();
        var voyage = Guid.NewGuid();

        await decideAsync(voyage, s =>
            [tagged(s, new VoyageCharged(5m), new VoyageId(voyage), new VoyageId(voyage))]);

        (await streamAsync(voyage)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task the_primary_stream_identity_names_the_stream()
    {
        SkipUnlessSupported();
        await reconfigureAsync(_primary);
        var voyage = Guid.NewGuid();
        var passenger = Guid.NewGuid();

        await decideAsync(voyage, _ => [new VoyageBoarded(new VoyageId(voyage), new PassengerId(passenger))]);

        (await streamAsync(voyage)).ShouldHaveSingleItem();
        (await streamStateAsync(passenger)).ShouldBeNull();
    }

    #endregion

    #region Concurrency

    /// <summary>
    /// What guards a decision over the tag is the boundary's DCB check, as for any boundary: the second of two
    /// decisions made over the same reads is refused, and the voyage's stream holds only the first.
    /// </summary>
    [Fact]
    public async Task two_decisions_over_one_voyage_conflict_on_the_dcb_check()
    {
        SkipUnlessSupported();
        var voyage = Guid.NewGuid();
        await bookAsync(voyage);

        await using var first = OpenSession();
        await using var second = OpenSession();

        var a = await EventsFor(first).FetchForWritingByTags<VoyageSpending>(voyageQuery(voyage), Cancellation);
        var b = await EventsFor(second).FetchForWritingByTags<VoyageSpending>(voyageQuery(voyage), Cancellation);

        a.Aggregate.ShouldNotBeNull().Fare.ShouldBe(100m);
        b.Aggregate.ShouldNotBeNull().Fare.ShouldBe(100m);

        a.AppendOne(tagged(first, new VoyageCharged(80m), new VoyageId(voyage)));
        b.AppendOne(tagged(second, new VoyageCharged(70m), new VoyageId(voyage)));

        await SaveChangesAsync(first);
        await ShouldFailWithAsync<DcbConcurrencyException>(() => SaveChangesAsync(second));

        var events = await streamAsync(voyage);
        events.Count.ShouldBe(2);
        events[1].Data.ShouldBeOfType<VoyageCharged>().Amount.ShouldBe(80m);
        events[1].Version.ShouldBe(2);
    }

    /// <summary>
    /// The boundary's append names no expected version, so a writer holding the same stream through
    /// <c>FetchForWriting</c> keeps its own optimistic check, and its save fails against what the boundary appended.
    /// </summary>
    [Fact]
    public async Task a_writer_holding_the_stream_still_has_its_version_checked()
    {
        SkipUnlessSupported();
        var voyage = Guid.NewGuid();
        await bookAsync(voyage);

        await using var holder = OpenSession();
        var stream = await EventsFor(holder).FetchForWriting<VoyageLedger>(voyage, Cancellation);
        stream.CurrentVersion.ShouldBe(1);

        await decideAsync(voyage, s => [tagged(s, new VoyageCharged(30m), new VoyageId(voyage))]);

        stream.AppendOne(new VoyageCharged(1m));
        await ShouldFailWithAsync<ConcurrencyException>(() => SaveChangesAsync(holder));
    }

    #endregion

    #region What the store refuses at startup

    /// <summary>
    /// A string tag can't key a Guid-identity store's streams, so declaring one a stream identity is refused when the
    /// store validates its configuration: when it is built, or at the latest on its first save.
    /// </summary>
    [Fact]
    public async Task a_string_stream_identity_on_a_guid_store_is_refused()
    {
        SkipUnlessSupported();
        var ex = await Should.ThrowAsync<Exception>(async () =>
        {
            await reconfigureAsync(_misfit);

            await using var session = OpenSession();
            EventsFor(session).StartStream(Guid.NewGuid(), new BerthAssigned("north quay"));
            await SaveChangesAsync(session);
        });

        var messages = string.Join(global::System.Environment.NewLine, unwrap(ex).Select(x => x.Message));
        messages.ShouldContain(nameof(BerthCode));
    }

    private static System.Collections.Generic.IEnumerable<Exception> unwrap(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            yield return current;

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.Flatten().InnerExceptions.SelectMany(unwrap)) yield return inner;
            }
        }
    }

    #endregion
}
