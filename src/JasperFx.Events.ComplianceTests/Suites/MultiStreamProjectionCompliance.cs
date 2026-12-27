using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Multi-stream projection events and aggregate

public record EmployeeHired(string Department, string Name);

public record EmployeeDeparted(string Department, string Name);

/// <summary>
/// Carries several identities in one event, for <c>Identities&lt;T&gt;</c>.
/// </summary>
public record DepartmentsAudited(string[] Departments);

/// <summary>
/// The child item a <c>TeamOnboarded</c> fans out into. It carries no identity of its own on
/// purpose: a fanned-out child is applied within the slice its parent was grouped into.
/// </summary>
public record TeamMemberOnboarded(string Name);

public record TeamOnboarded(string Department, TeamMemberOnboarded[] Members);

public class ComplianceDepartment
{
    public string Id { get; set; } = string.Empty;
    public int HeadCount { get; set; }
    public List<string> Names { get; set; } = new();
    public int AuditCount { get; set; }
}

/// <summary>
/// The multi-stream projection under compliance. Every grouping construct it uses —
/// <c>Identity</c>, <c>Identities</c>, <c>FanOut</c> — is declared on JasperFx's shared
/// <c>JasperFxMultiStreamProjectionBase</c>; only the concrete base class name is per-product, and
/// that arrives through the <c>ComplianceMultiStreamProjectionBase</c> global alias.
/// </summary>
public partial class ComplianceDepartmentProjection: ComplianceMultiStreamProjectionBase
{
    public ComplianceDepartmentProjection()
    {
        Identity<EmployeeHired>(x => x.Department);
        Identity<EmployeeDeparted>(x => x.Department);
        Identities<DepartmentsAudited>(x => x.Departments);

        // One event explodes into a child per member. Grouping comes from the parent -- the child is
        // applied inside whatever slice TeamOnboarded landed in -- so the child needs no identity.
        Identity<TeamOnboarded>(x => x.Department);
        FanOut<TeamOnboarded, TeamMemberOnboarded>(x => x.Members);
    }

    public void Apply(EmployeeHired e, ComplianceDepartment doc)
    {
        doc.HeadCount++;
        doc.Names.Add(e.Name);
    }

    public void Apply(EmployeeDeparted e, ComplianceDepartment doc)
    {
        doc.HeadCount--;
        doc.Names.Remove(e.Name);
    }

    public void Apply(DepartmentsAudited e, ComplianceDepartment doc) => doc.AuditCount++;

    public void Apply(TeamMemberOnboarded e, ComplianceDepartment doc)
    {
        doc.HeadCount++;
        doc.Names.Add(e.Name);
    }
}

/// <summary>
/// jasperfx#1472: every hire and departure, from every stream, onto one document, recording the order it folded
/// them in. Marten's <c>global_document_projection</c> and the <c>OneIdentityRulePerEventType</c> projection of
/// <c>inline_and_async_multi_stream_projections_fold_one_save_in_the_same_order</c>.
/// </summary>
public partial class ComplianceDepartmentLedgerProjection: ComplianceMultiStreamProjectionBase
{
    /// <summary>
    /// Every department named <c>{run}/{name}</c> folds into the ledger of its run, so each fact gets a ledger of
    /// its own while still folding many departments and streams into one document.
    /// </summary>
    public static string RunOf(string department) => department.Split('/')[0];

    public static string LedgerFor(string run) => "ledger-" + run;

    public ComplianceDepartmentLedgerProjection()
    {
        Identity<EmployeeHired>(e => LedgerFor(RunOf(e.Department)));
        Identity<EmployeeDeparted>(e => LedgerFor(RunOf(e.Department)));
    }

    public void Apply(EmployeeHired e, ComplianceDepartment doc)
    {
        doc.HeadCount++;
        doc.Names.Add("+" + e.Name);
    }

    public void Apply(EmployeeDeparted e, ComplianceDepartment doc)
    {
        doc.HeadCount--;
        doc.Names.Add("-" + e.Name);
    }
}

/// <summary>
/// jasperfx#1472: a custom grouping that puts an event it made up itself into a slice, before or after the stored
/// events. Marten's <c>NewEventBeforeTheSave</c> and <c>NewEventAfterTheSave</c> projections
/// (<c>inline_and_async_multi_stream_projections_fold_one_save_in_the_same_order</c>, jasperfx#1399).
/// </summary>
public partial class ComplianceSyntheticAuditProjection: ComplianceMultiStreamProjectionBase
{
    public static string BeforeId(string run) => "audit-before-" + run;
    public static string AfterId(string run) => "audit-after-" + run;

    public ComplianceSyntheticAuditProjection()
    {
        CustomGrouping((_, events, grouping) =>
        {
            foreach (var run in events.Select(x => x.Data).OfType<EmployeeHired>()
                         .Select(x => ComplianceDepartmentLedgerProjection.RunOf(x.Department)).Distinct().ToList())
            {
                var mine = events.Where(x =>
                    x.Data is EmployeeHired h && ComplianceDepartmentLedgerProjection.RunOf(h.Department) == run).ToList();

                grouping.AddEvent(BeforeId(run), synthetic());
                foreach (var e in mine) grouping.AddEvent(BeforeId(run), e);

                foreach (var e in mine) grouping.AddEvent(AfterId(run), e);
                grouping.AddEvent(AfterId(run), synthetic());
            }

            return System.Threading.Tasks.Task.CompletedTask;
        });
    }

    private static IEvent synthetic() => new Event<DepartmentsAudited>(new DepartmentsAudited([])) { Id = Guid.NewGuid() };

    public void Apply(EmployeeHired e, ComplianceDepartment doc) => doc.Names.Add(e.Name);

    public void Apply(DepartmentsAudited e, ComplianceDepartment doc)
    {
        doc.AuditCount++;
        doc.Names.Add("audit");
    }
}

/// <summary>
/// jasperfx#1472: an identity taken from the event envelope (<c>IEvent&lt;T&gt;</c>) rather than the body. Marten's
/// <c>Bug_2883_ievent_not_working_as_identity_source</c>, which groups by the day of the event's timestamp.
/// </summary>
public partial class ComplianceHiresByDayProjection: ComplianceMultiStreamProjectionBase
{
    public static string DayOf(IEvent e, string department) => "day-" + e.Timestamp.UtcDateTime.ToString("yyyy-MM-dd",
        System.Globalization.CultureInfo.InvariantCulture) + "-" + ComplianceDepartmentLedgerProjection.RunOf(department);

    public ComplianceHiresByDayProjection()
    {
        Identity<IEvent<EmployeeHired>>(e => DayOf(e, e.Data.Department));
        Identity<IEvent<EmployeeDeparted>>(e => DayOf(e, e.Data.Department));
    }

    public void Apply(EmployeeHired e, ComplianceDepartment doc) => doc.HeadCount++;

    public void Apply(EmployeeDeparted e, ComplianceDepartment doc) => doc.HeadCount--;
}

/// <summary>
/// jasperfx#1536: registered with <c>DeleteEvent&lt;T&gt;()</c> on <see cref="ComplianceExplicitEvolveDepartmentProjection"/>.
/// </summary>
public record DepartmentDissolved(string Department);

/// <summary>
/// jasperfx#1536: the same department document, built by an explicit <c>Evolve</c> rather than conventional
/// methods, with <see cref="DepartmentDissolved"/> registered through <c>DeleteEvent&lt;T&gt;()</c>. Deliberately
/// not partial, so no generated dispatcher is involved: the explicit-dispatch path in JasperFx.Events decides
/// what a batch holding the delete event does.
/// </summary>
public class ComplianceExplicitEvolveDepartmentProjection: ComplianceMultiStreamProjectionBase
{
    /// <summary>
    /// Groups every event by its department, and registers <see cref="DepartmentDissolved"/> as a delete event.
    /// </summary>
    public ComplianceExplicitEvolveDepartmentProjection()
    {
        Identity<EmployeeHired>(x => x.Department);
        Identity<EmployeeDeparted>(x => x.Department);
        Identity<DepartmentDissolved>(x => x.Department);

        DeleteEvent<DepartmentDissolved>();
    }

    /// <summary>
    /// A hire creates the department when there is none; a departure only changes one that exists.
    /// </summary>
    public override ComplianceDepartment? Evolve(ComplianceDepartment? snapshot, string id, IEvent e)
    {
        switch (e.Data)
        {
            case EmployeeHired hired:
                snapshot ??= new ComplianceDepartment { Id = id };
                snapshot.HeadCount++;
                snapshot.Names.Add(hired.Name);
                break;

            case EmployeeDeparted departed when snapshot != null:
                snapshot.HeadCount--;
                snapshot.Names.Remove(departed.Name);
                break;
        }

        return snapshot;
    }
}

#endregion

/// <summary>
/// Multi-stream projections — the grouping half of the projection model, where a projection decides
/// which aggregate each event belongs to rather than inheriting that from the stream.
/// </summary>
/// <remarks>
/// <para>
/// The most valuable projection surface to pin cross-store, because slicing is where two
/// implementations have the most freedom to disagree: which shard sees which event, whether one
/// event can reach several aggregates, and whether a fanned-out child is routed by its own identity
/// or its parent's. Single-stream aggregation has none of those degrees of freedom.
/// </para>
/// <para>
/// Everything here runs through <c>JasperFxMultiStreamProjectionBase</c>, so the only per-consumer
/// cost is the <c>ComplianceMultiStreamProjectionBase</c> alias — the same mechanism the string
/// identity suite already uses, and unlike the flat-table suite no constructor shim is needed
/// because both products' multi-stream bases are parameterless.
/// </para>
/// <para>
/// Grouping is asserted through the *persisted* document, never by re-folding, so a projection that
/// sliced correctly but never wrote fails.
/// </para>
/// </remarks>
public abstract class MultiStreamProjectionCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly Action<ComplianceStoreConfig> _configuration = config =>
    {
        config.SchemaName = "compliance_multi_stream";

        config.AddEventType<EmployeeHired>();
        config.AddEventType<EmployeeDeparted>();
        config.AddEventType<DepartmentsAudited>();
        config.AddEventType<TeamOnboarded>();

        config.AddProjection(new ComplianceDepartmentProjection(), ProjectionLifecycle.Inline);
    };

    /// <summary>
    /// The same projection registered <see cref="ProjectionLifecycle.Async"/>, in the same schema.
    /// </summary>
    private static readonly Action<ComplianceStoreConfig> _asyncConfiguration = config =>
    {
        config.SchemaName = "compliance_multi_stream";

        config.AddEventType<EmployeeHired>();
        config.AddEventType<EmployeeDeparted>();
        config.AddEventType<DepartmentsAudited>();
        config.AddEventType<TeamOnboarded>();

        config.AddProjection(new ComplianceDepartmentProjection(), ProjectionLifecycle.Async);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _configuration;

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Departments are suffixed per test so sibling tests sharing the schema cannot collide.
    /// </summary>
    private static string department(string name) => $"{name}-{Guid.NewGuid():N}";

    private async Task appendAsync(params object[] events)
    {
        await using var session = OpenSession();
        EventsFor(session).StartStream(Guid.NewGuid(), events);
        await SaveChangesAsync(session);
    }

    private async Task<ComplianceDepartment?> departmentAsync(string id)
    {
        await using var query = OpenSession();
        return await LoadDocumentAsync<ComplianceDepartment>(query, id);
    }

    [Fact]
    public async Task events_from_separate_streams_land_on_one_aggregate()
    {
        var dept = department("engineering");

        // Three separate streams, one aggregate -- the whole point of a multi-stream projection.
        await appendAsync(new EmployeeHired(dept, "Ada"));
        await appendAsync(new EmployeeHired(dept, "Grace"));
        await appendAsync(new EmployeeHired(dept, "Edsger"));

        var doc = await departmentAsync(dept);

        doc.ShouldNotBeNull();
        doc.Id.ShouldBe(dept);
        doc.HeadCount.ShouldBe(3);
        doc.Names.OrderBy(x => x).ToArray().ShouldBe(new[] { "Ada", "Edsger", "Grace" });
    }

    [Fact]
    public async Task events_within_one_stream_are_grouped_by_their_identity()
    {
        var left = department("sales");
        var right = department("support");

        // A single stream carrying events for two different aggregates.
        await appendAsync(
            new EmployeeHired(left, "Ada"),
            new EmployeeHired(right, "Grace"),
            new EmployeeHired(left, "Edsger"));

        (await departmentAsync(left))!.HeadCount.ShouldBe(2);
        (await departmentAsync(right))!.HeadCount.ShouldBe(1);
    }

    [Fact]
    public async Task separate_identities_stay_independent()
    {
        var left = department("alpha");
        var right = department("beta");

        await appendAsync(new EmployeeHired(left, "Ada"), new EmployeeHired(right, "Grace"));
        await appendAsync(new EmployeeDeparted(left, "Ada"));

        (await departmentAsync(left))!.HeadCount.ShouldBe(0);

        var other = await departmentAsync(right);
        other!.HeadCount.ShouldBe(1);
        other.Names.ShouldBe(new[] { "Grace" });
    }

    [Fact]
    public async Task an_event_can_update_an_aggregate_built_by_an_earlier_commit()
    {
        var dept = department("platform");

        await appendAsync(new EmployeeHired(dept, "Ada"), new EmployeeHired(dept, "Grace"));
        await appendAsync(new EmployeeDeparted(dept, "Ada"));

        var doc = await departmentAsync(dept);

        doc!.HeadCount.ShouldBe(1);
        doc.Names.ShouldBe(new[] { "Grace" });
    }

    [Fact]
    public async Task one_event_reaches_every_identity_it_names()
    {
        var left = department("finance");
        var right = department("legal");

        await appendAsync(new EmployeeHired(left, "Ada"), new EmployeeHired(right, "Grace"));

        // Identities<T> -- a single event applied to two different aggregates.
        await appendAsync(new DepartmentsAudited([left, right]));

        (await departmentAsync(left))!.AuditCount.ShouldBe(1);
        (await departmentAsync(right))!.AuditCount.ShouldBe(1);
    }

    [Fact]
    public async Task a_fanned_out_event_applies_each_child_inside_its_parents_identity()
    {
        var left = department("research");
        var right = department("design");

        // One event per department, each exploding into a child per member. Each child is applied
        // as if it were its own event, but inside the slice its parent was grouped into.
        await appendAsync(
            new TeamOnboarded(left, [new TeamMemberOnboarded("Ada"), new TeamMemberOnboarded("Grace")]),
            new TeamOnboarded(right, [new TeamMemberOnboarded("Edsger")]));

        var first = await departmentAsync(left);
        first.ShouldNotBeNull();
        first.HeadCount.ShouldBe(2);
        first.Names.OrderBy(x => x).ToArray().ShouldBe(new[] { "Ada", "Grace" });

        var second = await departmentAsync(right);
        second.ShouldNotBeNull();
        second.HeadCount.ShouldBe(1);
        second.Names.ShouldBe(new[] { "Edsger" });
    }

    [Fact]
    public async Task a_fanned_out_child_composes_with_ordinary_events_on_the_same_aggregate()
    {
        var dept = department("mixed");

        await appendAsync(new EmployeeHired(dept, "Ada"));
        await appendAsync(new TeamOnboarded(dept, [new TeamMemberOnboarded("Grace")]));
        await appendAsync(new EmployeeDeparted(dept, "Ada"));

        var doc = await departmentAsync(dept);

        doc.ShouldNotBeNull();
        doc.HeadCount.ShouldBe(1);
        doc.Names.ShouldBe(new[] { "Grace" });
    }

    [Fact]
    public async Task an_identity_that_no_event_names_has_no_aggregate()
    {
        await appendAsync(new EmployeeHired(department("ops"), "Ada"));

        (await departmentAsync(department("never-referenced"))).ShouldBeNull();
    }

    [Fact]
    public async Task the_async_lifecycle_produces_the_same_aggregate_as_inline()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");

        await theFixture.ConfigureAsync(_asyncConfiguration);

        var dept = department("async-eng");

        await appendAsync(new EmployeeHired(dept, "Ada"));
        await appendAsync(new EmployeeHired(dept, "Grace"), new EmployeeDeparted(dept, "Ada"));

        await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        var doc = await departmentAsync(dept);

        doc.ShouldNotBeNull();
        doc.HeadCount.ShouldBe(1);
        doc.Names.ShouldBe(new[] { "Grace" });
    }

    [Fact]
    public async Task a_rebuild_reproduces_the_grouping()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");

        await theFixture.ConfigureAsync(_asyncConfiguration);

        var left = department("rebuild-a");
        var right = department("rebuild-b");

        await appendAsync(new EmployeeHired(left, "Ada"), new EmployeeHired(right, "Grace"));
        await appendAsync(new TeamOnboarded(left, [new TeamMemberOnboarded("Edsger")]));

        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        (await departmentAsync(left))!.HeadCount.ShouldBe(2);

        await daemon.RebuildProjectionAsync<ComplianceDepartment>(Cancellation);

        // Exactly once, not twice -- a rebuild that replayed onto the surviving document rather than
        // starting from empty would double every count here.
        var rebuilt = await departmentAsync(left);
        rebuilt.ShouldNotBeNull();
        rebuilt.HeadCount.ShouldBe(2);
        rebuilt.Names.OrderBy(x => x).ToArray().ShouldBe(new[] { "Ada", "Edsger" });

        (await departmentAsync(right))!.HeadCount.ShouldBe(1);
    }

    #region One document from many streams, and fold order (jasperfx#1472)

    private static Action<ComplianceStoreConfig> singleProjection(string schema, Func<ProjectionBase> projection) =>
        config =>
        {
            config.SchemaName = schema;

            config.AddEventType<EmployeeHired>();
            config.AddEventType<EmployeeDeparted>();
            config.AddEventType<DepartmentsAudited>();

            config.AddProjection(projection(), ProjectionLifecycle.Inline);
        };

    private static readonly Action<ComplianceStoreConfig> _ledgerConfiguration =
        singleProjection("compliance_multi_stream_ledger", () => new ComplianceDepartmentLedgerProjection());

    private static readonly Action<ComplianceStoreConfig> _syntheticConfiguration =
        singleProjection("compliance_multi_stream_synthetic", () => new ComplianceSyntheticAuditProjection());

    private static readonly Action<ComplianceStoreConfig> _byDayConfiguration =
        singleProjection("compliance_multi_stream_by_day", () => new ComplianceHiresByDayProjection());

    /// <summary>
    /// Marten's <c>global_document_projection</c>: events from many streams and many saves fold into one document.
    /// </summary>
    [Fact]
    public async Task events_from_every_stream_fold_into_one_global_document()
    {
        await theFixture.ConfigureAsync(_ledgerConfiguration);

        var run = Guid.NewGuid().ToString("N");
        await appendAsync(new EmployeeHired(run + "/eng", "Ada"));
        await appendAsync(new EmployeeHired(run + "/ops", "Grace"), new EmployeeHired(run + "/eng", "Edsger"));
        await appendAsync(new EmployeeDeparted(run + "/eng", "Ada"));

        var ledger = await departmentAsync(ComplianceDepartmentLedgerProjection.LedgerFor(run));
        ledger.ShouldNotBeNull();
        ledger.HeadCount.ShouldBe(2);
        ledger.Names.ToArray().ShouldBe(new[] { "+Ada", "+Grace", "+Edsger", "-Ada" });
    }

    /// <summary>
    /// Marten's <c>inline_and_async_multi_stream_projections_fold_one_save_in_the_same_order.the_events_of_one_save</c>:
    /// interleaved events of two types in one save fold in stream order, inline and on a rebuild alike.
    /// </summary>
    [Fact]
    public async Task the_events_of_one_save_fold_in_order_inline_and_on_a_rebuild()
    {
        await theFixture.ConfigureAsync(_ledgerConfiguration);

        var run = Guid.NewGuid().ToString("N");
        var dept = run + "/eng";
        await appendAsync(new EmployeeHired(dept, "a1"), new EmployeeDeparted(dept, "b1"),
            new EmployeeHired(dept, "a2"), new EmployeeDeparted(dept, "b2"), new EmployeeHired(dept, "a3"));

        var expected = new[] { "+a1", "-b1", "+a2", "-b2", "+a3" };
        (await departmentAsync(ComplianceDepartmentLedgerProjection.LedgerFor(run)))!.Names.ToArray().ShouldBe(expected);

        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");

        var daemon = await StartDaemonAsync();
        await daemon.RebuildProjectionAsync<ComplianceDepartment>(Cancellation);

        (await departmentAsync(ComplianceDepartmentLedgerProjection.LedgerFor(run)))!.Names.ToArray().ShouldBe(expected);
    }

    /// <summary>
    /// Marten's <c>a_new_event_added_before_the_save</c> and <c>a_new_event_added_after_the_save</c>
    /// (jasperfx#1399): an event a custom grouping made up has no sequence, so it folds before the stored events
    /// wherever the grouping put it, and inline agrees with the rebuild.
    /// </summary>
    [Fact]
    public async Task an_event_a_custom_grouping_made_up_folds_first_inline_and_on_a_rebuild()
    {
        await theFixture.ConfigureAsync(_syntheticConfiguration);

        var run = Guid.NewGuid().ToString("N");
        await appendAsync(new EmployeeHired(run + "/eng", "a"), new EmployeeHired(run + "/eng", "b"));

        (await departmentAsync(ComplianceSyntheticAuditProjection.BeforeId(run)))!.Names.ToArray()
            .ShouldBe(new[] { "audit", "a", "b" });
        (await departmentAsync(ComplianceSyntheticAuditProjection.AfterId(run)))!.Names.ToArray()
            .ShouldBe(new[] { "audit", "a", "b" });

        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");

        var daemon = await StartDaemonAsync();
        await daemon.RebuildProjectionAsync<ComplianceDepartment>(Cancellation);

        // Marten's own expectation for both cases: the made-up event has no sequence, so a replay folds it first.
        (await departmentAsync(ComplianceSyntheticAuditProjection.BeforeId(run)))!.Names.ToArray()
            .ShouldBe(new[] { "audit", "a", "b" });
        (await departmentAsync(ComplianceSyntheticAuditProjection.AfterId(run)))!.Names.ToArray()
            .ShouldBe(new[] { "audit", "a", "b" });
    }

    /// <summary>
    /// Marten's <c>Bug_2883_ievent_not_working_as_identity_source.CanUseIEventAsSourceForIdentity</c>: an identity
    /// read off the envelope (<c>IEvent&lt;T&gt;</c>) groups events from many streams.
    /// </summary>
    [Fact]
    public async Task an_identity_can_be_read_off_the_event_envelope()
    {
        await theFixture.ConfigureAsync(_byDayConfiguration);

        var run = Guid.NewGuid().ToString("N");
        var streams = new List<Guid>();
        for (var i = 0; i < 15; i++)
        {
            var streamId = Guid.NewGuid();
            streams.Add(streamId);

            await using var session = OpenSession();
            EventsFor(session).StartStream(streamId,
                i < 10 ? new EmployeeHired(run + "/eng", "hire-" + i) : new EmployeeDeparted(run + "/eng", "hire-" + i));
            await SaveChangesAsync(session);
        }

        // Whatever day the events were stamped with: read the keys back from the events themselves, so the fact
        // does not fail when it straddles midnight.
        await using var query = OpenSession();
        var all = new List<IEvent>();
        foreach (var streamId in streams)
        {
            all.AddRange(await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation));
        }

        var days = all.GroupBy(e => ComplianceHiresByDayProjection.DayOf(e, run + "/eng")).ToList();
        days.ShouldNotBeEmpty();

        foreach (var day in days)
        {
            var doc = await LoadDocumentAsync<ComplianceDepartment>(query, day.Key);
            doc.ShouldNotBeNull();
            doc.HeadCount.ShouldBe(day.Count(x => x.Data is EmployeeHired) - day.Count(x => x.Data is EmployeeDeparted));
        }

        days.Sum(d => d.Count(x => x.Data is EmployeeHired) - d.Count(x => x.Data is EmployeeDeparted)).ShouldBe(5);
    }

    #endregion

    #region DeleteEvent<T>() with an explicit Evolve (jasperfx#1536)

    private static readonly Action<ComplianceStoreConfig> _explicitEvolveConfiguration = config =>
    {
        config.SchemaName = "compliance_multi_stream_explicit_evolve";

        config.AddEventType<EmployeeHired>();
        config.AddEventType<EmployeeDeparted>();
        config.AddEventType<DepartmentDissolved>();

        config.AddProjection(new ComplianceExplicitEvolveDepartmentProjection(), ProjectionLifecycle.Inline);
    };

    private static readonly Action<ComplianceStoreConfig> _asyncExplicitEvolveConfiguration = config =>
    {
        config.SchemaName = "compliance_multi_stream_explicit_evolve";

        config.AddEventType<EmployeeHired>();
        config.AddEventType<EmployeeDeparted>();
        config.AddEventType<DepartmentDissolved>();

        config.AddProjection(new ComplianceExplicitEvolveDepartmentProjection(), ProjectionLifecycle.Async);
    };

    /// <summary>
    /// jasperfx#1536: with an explicit <c>Evolve</c>, a <c>DeleteEvent&lt;T&gt;()</c> event drops the document at
    /// that event, and a later event in the same save creates it again, exactly as conventional methods have it.
    /// The same events in two saves end with the same document. This used to delete the document when both events
    /// were in one save and keep it when they were in two.
    /// </summary>
    [Fact]
    public async Task an_explicit_evolve_creates_the_document_again_after_a_delete_event_in_one_save_or_two()
    {
        await theFixture.ConfigureAsync(_explicitEvolveConfiguration);

        var oneSave = department("dissolved-one-save");
        var twoSaves = department("dissolved-two-saves");

        await appendAsync(new EmployeeHired(oneSave, "Ada"), new EmployeeHired(twoSaves, "Ada"));

        await appendAsync(new DepartmentDissolved(oneSave), new EmployeeHired(oneSave, "Grace"));

        await appendAsync(new DepartmentDissolved(twoSaves));
        (await departmentAsync(twoSaves)).ShouldBeNull();
        await appendAsync(new EmployeeHired(twoSaves, "Grace"));

        foreach (var id in new[] { oneSave, twoSaves })
        {
            var doc = await departmentAsync(id);
            doc.ShouldNotBeNull($"department {id} should have been created again after it was dissolved");
            doc.HeadCount.ShouldBe(1);
            doc.Names.ShouldBe(new[] { "Grace" });
        }
    }

    /// <summary>
    /// jasperfx#1536, the other side: with an explicit <c>Evolve</c>, a <c>DeleteEvent&lt;T&gt;()</c> event that is
    /// the last event for the document in a save still deletes it, whatever came before it in that save.
    /// </summary>
    [Fact]
    public async Task an_explicit_evolve_still_deletes_when_the_delete_event_comes_last()
    {
        await theFixture.ConfigureAsync(_explicitEvolveConfiguration);

        var dept = department("dissolved-last");

        await appendAsync(new EmployeeHired(dept, "Ada"));
        (await departmentAsync(dept)).ShouldNotBeNull();

        await appendAsync(new DepartmentDissolved(dept), new EmployeeHired(dept, "Grace"), new DepartmentDissolved(dept));

        (await departmentAsync(dept)).ShouldBeNull();
    }

    /// <summary>
    /// jasperfx#1536, the async half: the daemon used to delete a document whenever its slice held a
    /// <c>DeleteEvent&lt;T&gt;()</c> event, before the projection saw the events after it. A delete and a later event
    /// that creates the document again, appended in one save and so normally in one page, must end with the
    /// document, as inline does and as two pages do; and a rebuild must reproduce it.
    /// </summary>
    [Fact]
    public async Task the_async_daemon_creates_the_document_again_after_a_delete_event_in_the_same_page()
    {
        Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
            "This event store does not support the async projection daemon under test");

        await theFixture.ConfigureAsync(_asyncExplicitEvolveConfiguration);

        var recreated = department("async-dissolved-recreated");
        var dissolved = department("async-dissolved-last");

        await appendAsync(new EmployeeHired(recreated, "Ada"), new EmployeeHired(dissolved, "Ada"));
        await appendAsync(new DepartmentDissolved(recreated), new EmployeeHired(recreated, "Grace"),
            new DepartmentDissolved(dissolved));

        var daemon = await StartDaemonAsync();
        await WaitForNonStaleProjectionDataAsync(_timeout);

        await theDepartmentWasCreatedAgainAsync(recreated);
        (await departmentAsync(dissolved)).ShouldBeNull();

        await daemon.RebuildProjectionAsync<ComplianceDepartment>(Cancellation);

        await theDepartmentWasCreatedAgainAsync(recreated);
        (await departmentAsync(dissolved)).ShouldBeNull();
    }

    private async Task theDepartmentWasCreatedAgainAsync(string id)
    {
        var doc = await departmentAsync(id);
        doc.ShouldNotBeNull($"department {id} should have been created again after it was dissolved");
        doc.HeadCount.ShouldBe(1);
        doc.Names.ShouldBe(new[] { "Grace" });
    }

    #endregion
}
