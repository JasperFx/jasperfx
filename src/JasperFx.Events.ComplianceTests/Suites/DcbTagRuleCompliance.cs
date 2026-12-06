using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Tags;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region sample_compliance_dcb_tag_rule_events

public interface IRuleInvoiceEvent
{
    Guid Invoice { get; }
}

public record RuleInvoiceId(Guid Value);

public record RuleLineId(Guid Value);

/// <summary>A tag type no tag rule suite ever registers.</summary>
public record RuleUnregisteredId(Guid Value);

public record RuleInvoiceRaised(Guid Invoice, decimal Amount) : IRuleInvoiceEvent;

public record RuleLineInvoiced(Guid Invoice, Guid Line) : IRuleInvoiceEvent;

public record RuleUnrelatedThingHappened(string Description);

#endregion

/// <summary>
/// The boundary aggregate the tag rule suite fetches for writing: no identity, defined by its tag query.
/// </summary>
[Aggregation.BoundaryAggregate]
public class RuleInvoiceTotal
{
    public decimal Total { get; set; }
    public int Lines { get; set; }

    public void Apply(RuleInvoiceRaised e) => Total += e.Amount;

    public void Apply(RuleLineInvoiced e) => Lines++;
}

/// <summary>
/// Tag rules (jasperfx#1343): <c>TagWith&lt;TEvent&gt;</c> and <c>TagEventsBy</c> derive DCB tags from an event's own
/// data wherever the event is built. Lifted from Marten's <c>declarative_event_tag_rules</c>, minus what is one
/// store's storage (bulk inserts, HStore).
/// </summary>
[RequiresCapability("SupportsTagRules")]
public abstract class DcbTagRuleCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static void baseConfiguration(ComplianceStoreConfig config)
    {
        config.SchemaName = "compliance_dcb_tag_rules";

        config.AddEventType<RuleInvoiceRaised>();
        config.AddEventType<RuleLineInvoiced>();
        config.AddEventType<RuleUnrelatedThingHappened>();

        config.RegisterTagType<RuleInvoiceId>("rule_invoice");
        config.RegisterTagType<RuleLineId>("rule_line");
    }

    #region sample_compliance_dcb_tag_rules

    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        baseConfiguration(config);

        // One rule per tag type. The first is declared on the interface, so it reaches every event that belongs to
        // an invoice without naming them one by one.
        config.TagWith<IRuleInvoiceEvent>(e => new RuleInvoiceId(e.Invoice));
        config.TagWith<RuleLineInvoiced>(e => new RuleLineId(e.Line));
    };

    #endregion

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private void SkipUnlessSupported()
        => Assert.SkipUnless(theFixture.SupportsTagRules,
            "This event store does not apply tag rules (TagWith / TagEventsBy, jasperfx#1343).");

    private async Task<IReadOnlyList<IEvent>> queryAsync<TTag>(TTag tag) where TTag : notnull
    {
        await using var session = OpenSession();
        return await EventsFor(session).QueryByTagsAsync(new EventTagQuery().Or(tag), Cancellation);
    }

    [Fact]
    public async Task a_rule_tags_an_ordinary_append()
    {
        SkipUnlessSupported();

        var invoice = Guid.NewGuid();
        var line = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new RuleInvoiceRaised(invoice, 12.5m));
            EventsFor(session).Append(Guid.NewGuid(), new RuleLineInvoiced(invoice, line));
            await SaveChangesAsync(session);
        }

        // The interface rule reaches both events, across the two streams they were appended to
        (await queryAsync(new RuleInvoiceId(invoice))).Count.ShouldBe(2);

        // The second rule contributes a different tag type to one of the same events
        var byLine = await queryAsync(new RuleLineId(line));
        byLine.Count.ShouldBe(1);
        byLine[0].Data.ShouldBeOfType<RuleLineInvoiced>().Line.ShouldBe(line);
    }

    [Fact]
    public async Task an_event_no_rule_matches_is_left_alone()
    {
        SkipUnlessSupported();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new RuleUnrelatedThingHappened("nothing to see"));
            await SaveChangesAsync(session);
        }

        (await queryAsync(new RuleInvoiceId(Guid.NewGuid()))).Count.ShouldBe(0);
    }

    [Fact]
    public async Task a_rule_that_returns_null_leaves_the_event_untagged()
    {
        SkipUnlessSupported();

        await theFixture.ConfigureAsync(config =>
        {
            baseConfiguration(config);
            config.TagWith<RuleInvoiceRaised>(e => e.Amount > 0 ? new RuleInvoiceId(e.Invoice) : null);
        });

        var free = Guid.NewGuid();
        var paid = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new RuleInvoiceRaised(free, 0m));
            EventsFor(session).StartStream(Guid.NewGuid(), new RuleInvoiceRaised(paid, 5m));
            await SaveChangesAsync(session);
        }

        (await queryAsync(new RuleInvoiceId(free))).Count.ShouldBe(0);
        (await queryAsync(new RuleInvoiceId(paid))).Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_typed_rule_tags_exactly_like_an_untyped_one()
    {
        SkipUnlessSupported();

        #region sample_compliance_dcb_typed_tag_rules

        await theFixture.ConfigureAsync(config =>
        {
            baseConfiguration(config);

            // jasperfx#1356: the same rules as the default configuration, declaring their tag types. The first is
            // still declared on the interface, and still returns null to leave an event untagged.
            config.TagWith<IRuleInvoiceEvent, RuleInvoiceId>(e =>
                e is RuleInvoiceRaised { Amount: 0 } ? null : new RuleInvoiceId(e.Invoice));
            config.TagWith<RuleLineInvoiced, RuleLineId>(e => new RuleLineId(e.Line));
        });

        #endregion

        var free = Guid.NewGuid();
        var paid = Guid.NewGuid();
        var line = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new RuleInvoiceRaised(free, 0m));
            EventsFor(session).StartStream(Guid.NewGuid(), new RuleInvoiceRaised(paid, 7m));
            EventsFor(session).Append(Guid.NewGuid(), new RuleLineInvoiced(paid, line));
            EventsFor(session).StartStream(Guid.NewGuid(), new RuleUnrelatedThingHappened("no tags here"));
            await SaveChangesAsync(session);
        }

        (await queryAsync(new RuleInvoiceId(free))).Count.ShouldBe(0);

        // The interface rule reaches both events of the paid invoice, across the two streams
        (await queryAsync(new RuleInvoiceId(paid))).Count.ShouldBe(2);

        var byLine = await queryAsync(new RuleLineId(line));
        byLine.Count.ShouldBe(1);
        byLine[0].Data.ShouldBeOfType<RuleLineInvoiced>().Line.ShouldBe(line);
    }

    [Fact]
    public async Task an_explicit_tag_wins_over_the_rule()
    {
        SkipUnlessSupported();

        var claimed = Guid.NewGuid();
        var overridden = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            // Tagged by hand before any BuildEvent, so the explicit tag is there when the rule runs
            var explicitly = new Event<RuleInvoiceRaised>(new RuleInvoiceRaised(claimed, 1m));
            explicitly.WithTag(new RuleInvoiceId(overridden));

            EventsFor(session).StartStream(Guid.NewGuid(), explicitly);
            await SaveChangesAsync(session);
        }

        (await queryAsync(new RuleInvoiceId(overridden))).Count.ShouldBe(1);

        // A tag type already on the event is left alone rather than added a second time
        (await queryAsync(new RuleInvoiceId(claimed))).Count.ShouldBe(0);
    }

    [Fact]
    public async Task a_rule_and_an_explicit_tag_of_another_type_both_land()
    {
        SkipUnlessSupported();

        var invoice = Guid.NewGuid();
        var line = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            var raised = EventsFor(session).BuildEvent(new RuleInvoiceRaised(invoice, 3m));
            raised.WithTag(new RuleLineId(line));
            EventsFor(session).StartStream(Guid.NewGuid(), raised);
            await SaveChangesAsync(session);
        }

        (await queryAsync(new RuleInvoiceId(invoice))).Count.ShouldBe(1);
        (await queryAsync(new RuleLineId(line))).Count.ShouldBe(1);
    }

    [Fact]
    public async Task one_store_wide_rule_can_carry_every_tag()
    {
        SkipUnlessSupported();

        #region sample_compliance_dcb_store_wide_tag_rule

        await theFixture.ConfigureAsync(config =>
        {
            baseConfiguration(config);

            config.TagEventsBy(data => data switch
            {
                RuleLineInvoiced e => [new RuleInvoiceId(e.Invoice), new RuleLineId(e.Line)],
                IRuleInvoiceEvent e => [new RuleInvoiceId(e.Invoice)],
                _ => Array.Empty<object>()
            });
        });

        #endregion

        var invoice = Guid.NewGuid();
        var line = Guid.NewGuid();

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new RuleInvoiceRaised(invoice, 4m));
            EventsFor(session).StartStream(Guid.NewGuid(), new RuleLineInvoiced(invoice, line));
            EventsFor(session).StartStream(Guid.NewGuid(), new RuleUnrelatedThingHappened("no tags here"));
            await SaveChangesAsync(session);
        }

        (await queryAsync(new RuleInvoiceId(invoice))).Count.ShouldBe(2);

        var byLine = await queryAsync(new RuleLineId(line));
        byLine.Count.ShouldBe(1);
        byLine[0].Data.ShouldBeOfType<RuleLineInvoiced>();
    }

    [Fact]
    public async Task a_rule_producing_an_unregistered_tag_type_says_so()
    {
        SkipUnlessSupported();

        await theFixture.ConfigureAsync(config =>
        {
            baseConfiguration(config);
            config.TagWith<RuleUnrelatedThingHappened>(_ => new RuleUnregisteredId(Guid.NewGuid()));
        });

        await using var session = OpenSession();

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new RuleUnrelatedThingHappened("boom"));
            await SaveChangesAsync(session);
        });

        ex.Message.ShouldContain("not a registered tag type");
        ex.Message.ShouldContain(nameof(RuleUnregisteredId));
    }

    [Fact]
    public async Task a_rule_tags_what_a_boundary_appends()
    {
        SkipUnlessSupported();

        var invoice = Guid.NewGuid();
        var query = new EventTagQuery().Or(new RuleInvoiceId(invoice));

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream(Guid.NewGuid(), new RuleInvoiceRaised(invoice, 10m));
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            var boundary = await EventsFor(session).FetchForWritingByTags<RuleInvoiceTotal>(query, Cancellation);
            boundary.Aggregate.ShouldNotBeNull().Total.ShouldBe(10m);

            // No WithTag: the rules tag it, and the boundary routes by those tags
            boundary.AppendOne(new RuleLineInvoiced(invoice, Guid.NewGuid()));
            await SaveChangesAsync(session);
        }

        await using var reader = OpenSession();
        var total = await EventsFor(reader).AggregateByTagsAsync<RuleInvoiceTotal>(query, Cancellation);
        total.ShouldNotBeNull();
        total.Total.ShouldBe(10m);
        total.Lines.ShouldBe(1);
    }

    [Fact]
    public async Task a_rule_derived_tag_is_part_of_the_consistency_boundary()
    {
        SkipUnlessSupported();

        var invoice = Guid.NewGuid();
        var query = new EventTagQuery().Or(new RuleInvoiceId(invoice));

        await using var session1 = OpenSession();
        var boundary = await EventsFor(session1).FetchForWritingByTags<RuleInvoiceTotal>(query, Cancellation);

        // Someone else raises the invoice, tagged only by the rule
        await using (var session2 = OpenSession())
        {
            EventsFor(session2).StartStream(Guid.NewGuid(), new RuleInvoiceRaised(invoice, 1m));
            await SaveChangesAsync(session2);
        }

        boundary.AppendOne(new RuleLineInvoiced(invoice, Guid.NewGuid()));

        var thrown = await Should.ThrowAsync<Exception>(() => SaveChangesAsync(session1));
        (thrown is DcbConcurrencyException
         || thrown is AggregateException aggregate
         && aggregate.Flatten().InnerExceptions.Any(x => x is DcbConcurrencyException))
            .ShouldBeTrue($"Expected a DcbConcurrencyException, but got {thrown.GetType().FullName}: {thrown.Message}");
    }
}
