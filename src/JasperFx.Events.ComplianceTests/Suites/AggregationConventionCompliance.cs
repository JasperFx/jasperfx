using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region Aggregation convention events and aggregates

public record ConventionIncremented;

public record ConventionUnrelated;

/// <summary>Marten's Bug_2528 <c>CounterWithCreate</c>: a static Create for the first event, Apply for the rest.</summary>
public partial record ConventionCounterWithCreate(Guid Id, int CreateCounter, int ApplyCounter)
{
    public static ConventionCounterWithCreate Create(ConventionIncremented @event, IEvent metadata)
        => new(metadata.StreamId, 1, 0);

    public ConventionCounterWithCreate Apply(ConventionIncremented @event, ConventionCounterWithCreate current)
        => current with { ApplyCounter = current.ApplyCounter + 1 };
}

/// <summary>Marten's Bug_2528 <c>CounterWithDefaultCtor</c>: no Create, so every event goes through Apply.</summary>
public partial record ConventionCounterWithDefaultCtor
{
    public ConventionCounterWithDefaultCtor()
    {
        Id = Guid.Empty;
        CreateCounter = 0;
        ApplyCounter = 0;
    }

    public ConventionCounterWithDefaultCtor Apply(ConventionIncremented @event, ConventionCounterWithDefaultCtor current)
        => current with { ApplyCounter = current.ApplyCounter + 1 };

    public Guid Id { get; init; }
    public int CreateCounter { get; init; }
    public int ApplyCounter { get; init; }
}

/// <summary>Marten's Bug_2528 <c>CounterWithCreateAndDefaultCtor</c>: both, so Create wins on the event it takes.</summary>
public partial record ConventionCounterWithCreateAndDefaultCtor(Guid Id, int CreateCounter, int ApplyCounter)
{
    public ConventionCounterWithCreateAndDefaultCtor(): this(Guid.Empty, 0, 0)
    {
    }

    public static ConventionCounterWithCreateAndDefaultCtor Create(ConventionIncremented @event, IEvent metadata)
        => new(metadata.StreamId, 1, 0);

    public ConventionCounterWithCreateAndDefaultCtor Apply(ConventionIncremented @event,
        ConventionCounterWithCreateAndDefaultCtor current)
        => current with { ApplyCounter = current.ApplyCounter + 1 };
}

public record ConventionThingCreated(Guid Id, string Name);

public record ConventionTagAdded(Guid Id, string Tag);

public record ConventionThingDeleted(Guid Id);

/// <summary>
/// Marten's <c>Bug_jasperfx_733</c> <c>TaggedThing</c>: the Create handler is an event-shaped constructor, beside a
/// <c>ShouldDelete</c>.
/// </summary>
public partial class ConventionTaggedThing
{
    public ConventionTaggedThing(ConventionThingCreated @event)
    {
        Id = @event.Id;
        Name = @event.Name;
    }

    // Deliberately private, as in the original: the generator only emits `new T()` for a PUBLIC parameterless
    // constructor, so a skipped event constructor shows up as a null Tags rather than being papered over.
    [JsonConstructor]
    private ConventionTaggedThing()
    {
    }

    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public List<string> Tags { get; set; } = new();

    public void Apply(ConventionTagAdded @event) => Tags.Add(@event.Tag);

    public bool ShouldDelete(ConventionThingDeleted @event) => true;
}

/// <summary>Marten's <c>aggregation_with_event_type_hierarchy</c> event interface.</summary>
public interface IConventionSomethingEvent
{
    Guid SomethingId { get; }
}

public class ConventionSomethingEvent: IConventionSomethingEvent
{
    public Guid SomethingId { get; set; }
}

public class ConventionSomethingUnmappedEvent: IConventionSomethingEvent
{
    public Guid SomethingId { get; set; }
}

public class ConventionSomethingAdded: ConventionSomethingEvent;

public class ConventionSomethingCreated: ConventionSomethingAdded;

public class ConventionSomethingUpdated: ConventionSomethingEvent
{
    public const string DefaultValue = "updated";
    public string Value { get; set; } = DefaultValue;
}

public class ConventionSomethingManuallySynched: ConventionSomethingUpdated
{
    public new const string DefaultValue = "manual-sync";

    public ConventionSomethingManuallySynched() => Value = DefaultValue;
}

public class ConventionSomethingAutoSynched: ConventionSomethingUpdated
{
    public new const string DefaultValue = "auto-sync";

    public ConventionSomethingAutoSynched() => Value = DefaultValue;
}

/// <summary>Marten's <c>aggregation_with_event_type_hierarchy.Something</c>.</summary>
public partial record ConventionSomething(Guid Id)
{
    public int AddedCount { get; set; }
    public int InterfaceCount { get; set; }
    public string? Value { get; set; }

    public static ConventionSomething Create(ConventionSomethingCreated @event) => new(@event.SomethingId);

    public ConventionSomething Apply(IConventionSomethingEvent @event) => this with { InterfaceCount = InterfaceCount + 1 };

    public ConventionSomething Apply(ConventionSomethingEvent @event) => this;

    public ConventionSomething Apply(ConventionSomethingAdded @event) => this with { AddedCount = AddedCount + 1 };

    public ConventionSomething Apply(ConventionSomethingAutoSynched @event) => this with { Value = @event.Value };

    public ConventionSomething Apply(ConventionSomethingManuallySynched @event) => this with { Value = @event.Value };

    public ConventionSomething Apply(ConventionSomethingUpdated @event) => this with { Value = @event.Value };
}

public record ConventionLedgerStarted;

public record ConventionLedgerTicked;

/// <summary>Marten's <c>setting_version_number_on_aggregate.MyAggregate</c>: a <c>Version</c> member the store stamps.</summary>
public partial class ConventionVersioned
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public int Ticks { get; set; }

    public static ConventionVersioned Create(ConventionLedgerStarted _) => new();

    public void Apply(ConventionLedgerTicked _) => Ticks++;
}

public record ConventionQuestStarted(string Name);

public record ConventionMembersJoined(string[] Members);

public record ConventionRandomNotUsed;

/// <summary>Marten's <c>QuestParty</c> as <c>using_event_filtering_within_inline_aggregations</c> uses it.</summary>
public partial class ConventionQuestParty
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public List<string> Members { get; set; } = new();

    public void Apply(ConventionQuestStarted e) => Name = e.Name;

    public void Apply(ConventionMembersJoined e) => Members.AddRange(e.Members);
}

#endregion

/// <summary>
/// The conventions a self-aggregating type is folded by (jasperfx#1472) — <c>Create</c> versus <c>Apply</c> versus a
/// default constructor, an event-shaped constructor beside <c>ShouldDelete</c>, <c>Apply</c> on a base event type or
/// an interface, the stamped <c>Version</c> member, and events the aggregate does not handle — each the same whether
/// the aggregate is folded live, persisted inline or written by the daemon.
/// </summary>
/// <remarks>
/// <para>
/// Ported from Marten's <c>Bug_2528_projections_should_handle_each_event_once</c> and its async twin
/// <c>Bug_2666_create_or_apply_but_not_both_should_apply</c>, <c>Bug_jasperfx_733_event_constructor_create_with_should_delete</c>,
/// <c>aggregation_with_event_type_hierarchy</c>, <c>setting_version_number_on_aggregate</c> and
/// <c>using_event_filtering_within_inline_aggregations</c>. Marten ran most of these for one lifecycle; here every fact
/// is a theory over all three, because each lifecycle is a separate fold path in every store (the generated evolver
/// for live and inline, the daemon's slice for async) and Bug_2666 existed only because the async one disagreed.
/// </para>
/// <para>
/// Every type here folds itself, so the shapes are pinned through what the source generator emits for the consuming
/// store. Cases that are only CLR shape — private constructors, non-public setters, static <c>Apply</c>, a projection
/// class's own <c>Evolve</c> — stay with each product, as do the method-signature validations
/// (<c>aggregation_projection_validation_rules</c>), which are JasperFx's own unit tests.
/// </para>
/// </remarks>
public abstract class AggregationConventionCompliance<TFixture, TOperations, TQuerySession>
    : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
    where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
    where TOperations : TQuerySession, IStorageOperations
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private static void addEventTypes(ComplianceStoreConfig config)
    {
        config.AddEventType<ConventionIncremented>();
        config.AddEventType<ConventionUnrelated>();
        config.AddEventType<ConventionThingCreated>();
        config.AddEventType<ConventionTagAdded>();
        config.AddEventType<ConventionThingDeleted>();
        config.AddEventType<ConventionSomethingEvent>();
        config.AddEventType<ConventionSomethingUnmappedEvent>();
        config.AddEventType<ConventionSomethingAdded>();
        config.AddEventType<ConventionSomethingCreated>();
        config.AddEventType<ConventionSomethingUpdated>();
        config.AddEventType<ConventionSomethingManuallySynched>();
        config.AddEventType<ConventionSomethingAutoSynched>();
        config.AddEventType<ConventionLedgerStarted>();
        config.AddEventType<ConventionLedgerTicked>();
        config.AddEventType<ConventionQuestStarted>();
        config.AddEventType<ConventionMembersJoined>();
        config.AddEventType<ConventionRandomNotUsed>();
    }

    private static void snapshots(ComplianceStoreConfig config, SnapshotLifecycle lifecycle)
    {
        config.Snapshot<ConventionCounterWithCreate>(lifecycle);
        config.Snapshot<ConventionCounterWithDefaultCtor>(lifecycle);
        config.Snapshot<ConventionCounterWithCreateAndDefaultCtor>(lifecycle);
        config.Snapshot<ConventionTaggedThing>(lifecycle);
        config.Snapshot<ConventionSomething>(lifecycle);
        config.Snapshot<ConventionVersioned>(lifecycle);
        config.Snapshot<ConventionQuestParty>(lifecycle);
    }

    private static readonly Action<ComplianceStoreConfig> _liveConfiguration = config =>
    {
        config.SchemaName = "compliance_aggregation_conventions_live";
        addEventTypes(config);
    };

    private static readonly Action<ComplianceStoreConfig> _inlineConfiguration = config =>
    {
        config.SchemaName = "compliance_aggregation_conventions";
        addEventTypes(config);
        snapshots(config, SnapshotLifecycle.Inline);
    };

    private static readonly Action<ComplianceStoreConfig> _asyncConfiguration = config =>
    {
        config.SchemaName = "compliance_aggregation_conventions_async";
        addEventTypes(config);
        snapshots(config, SnapshotLifecycle.Async);
    };

    protected override Action<ComplianceStoreConfig> Configuration => _liveConfiguration;

    private async Task useAsync(ProjectionLifecycle lifecycle)
    {
        if (lifecycle == ProjectionLifecycle.Async)
        {
            Assert.SkipUnless(theFixture.SupportsAsyncDaemon,
                "This event store does not support the async projection daemon under test");
        }

        var configuration = lifecycle switch
        {
            ProjectionLifecycle.Live => _liveConfiguration,
            ProjectionLifecycle.Inline => _inlineConfiguration,
            ProjectionLifecycle.Async => _asyncConfiguration,
            _ => throw new ArgumentOutOfRangeException(nameof(lifecycle))
        };

        await theFixture.ConfigureAsync(configuration);
        await theFixture.CleanEventDataAsync();
    }

    private async Task<Guid> appendAsync(params object[] events)
    {
        var streamId = Guid.NewGuid();
        await using var session = OpenSession();
        EventsFor(session).Append(streamId, events);
        await SaveChangesAsync(session);
        return streamId;
    }

    private async Task appendToAsync(Guid streamId, params object[] events)
    {
        await using var session = OpenSession();
        EventsFor(session).Append(streamId, events);
        await SaveChangesAsync(session);
    }

    /// <summary>
    /// The aggregate as this lifecycle produces it: folded on read, loaded as persisted inline, or loaded once the
    /// daemon has caught up.
    /// </summary>
    private async Task<T?> aggregateAsync<T>(ProjectionLifecycle lifecycle, Guid streamId) where T : class
    {
        if (lifecycle == ProjectionLifecycle.Async)
        {
            await StartDaemonAsync();
            await WaitForNonStaleProjectionDataAsync(_timeout);
        }

        await using var session = OpenSession();
        return lifecycle == ProjectionLifecycle.Live
            ? await EventsFor(session).AggregateStreamAsync<T>(streamId, token: Cancellation)
            : await LoadDocumentAsync<T>(session, streamId);
    }

    // Marten: Bug_2528_projections_should_handle_each_event_once.projection_with_create_method_should_use_create_not_apply
    //   and Bug_2666_create_or_apply_but_not_both_should_apply (async) of the same name
    [Theory]
    [InlineData(ProjectionLifecycle.Live)]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task create_handles_the_first_event_and_apply_only_the_rest(ProjectionLifecycle lifecycle)
    {
        await useAsync(lifecycle);
        var streamId = await appendAsync(new ConventionIncremented(), new ConventionIncremented(),
            new ConventionIncremented());

        var aggregate = await aggregateAsync<ConventionCounterWithCreate>(lifecycle, streamId);

        aggregate.ShouldNotBeNull();
        aggregate.Id.ShouldBe(streamId);
        aggregate.CreateCounter.ShouldBe(1);
        aggregate.ApplyCounter.ShouldBe(2);
    }

    // Marten: Bug_2528 / Bug_2666 .projection_with_default_ctor_should_use_apply
    [Theory]
    [InlineData(ProjectionLifecycle.Live)]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task without_create_the_default_constructor_starts_and_apply_handles_every_event(
        ProjectionLifecycle lifecycle)
    {
        await useAsync(lifecycle);
        var streamId = await appendAsync(new ConventionIncremented(), new ConventionIncremented(),
            new ConventionIncremented());

        var aggregate = await aggregateAsync<ConventionCounterWithDefaultCtor>(lifecycle, streamId);

        aggregate.ShouldNotBeNull();
        aggregate.Id.ShouldBe(streamId);
        aggregate.CreateCounter.ShouldBe(0);
        aggregate.ApplyCounter.ShouldBe(3);
    }

    // Marten: Bug_2528 / Bug_2666 .projection_with_create_and_ctor_should_use_create_on_event_match
    [Theory]
    [InlineData(ProjectionLifecycle.Live)]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task create_wins_over_the_default_constructor_on_its_own_event(ProjectionLifecycle lifecycle)
    {
        await useAsync(lifecycle);
        var streamId = await appendAsync(new ConventionIncremented(), new ConventionIncremented(),
            new ConventionIncremented());

        var aggregate = await aggregateAsync<ConventionCounterWithCreateAndDefaultCtor>(lifecycle, streamId);

        aggregate.ShouldNotBeNull();
        aggregate.Id.ShouldBe(streamId);
        aggregate.CreateCounter.ShouldBe(1);
        aggregate.ApplyCounter.ShouldBe(2);
    }

    // Marten: Bug_2528 / Bug_2666 .projection_with_create_and_ctor_should_use_default_ctor_on_no_event_match
    [Theory]
    [InlineData(ProjectionLifecycle.Live)]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task an_unhandled_first_event_leaves_create_for_the_event_it_takes(ProjectionLifecycle lifecycle)
    {
        await useAsync(lifecycle);
        var streamId = await appendAsync(new ConventionUnrelated(), new ConventionIncremented(),
            new ConventionIncremented(), new ConventionIncremented());

        var aggregate = await aggregateAsync<ConventionCounterWithCreateAndDefaultCtor>(lifecycle, streamId);

        aggregate.ShouldNotBeNull();
        aggregate.Id.ShouldBe(streamId);
        aggregate.CreateCounter.ShouldBe(1);
        aggregate.ApplyCounter.ShouldBe(2);
    }

    // Marten: Bug_jasperfx_733_event_constructor_create_with_should_delete
    //   .inline_constructor_create_runs_when_should_delete_is_present,
    //   .async_constructor_create_runs_when_should_delete_is_present and .live_aggregation_uses_the_event_constructor
    [Theory]
    [InlineData(ProjectionLifecycle.Live)]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task an_event_constructor_creates_the_aggregate_beside_should_delete(ProjectionLifecycle lifecycle)
    {
        await useAsync(lifecycle);

        var streamId = Guid.NewGuid();
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ConventionTaggedThing>(streamId,
                new ConventionThingCreated(streamId, "widget"),
                new ConventionTagAdded(streamId, "red"),
                new ConventionTagAdded(streamId, "large"));
            await SaveChangesAsync(session);
        }

        var thing = await aggregateAsync<ConventionTaggedThing>(lifecycle, streamId);

        // Before jasperfx#733 the constructor never ran, so nothing assigned Name and the Tags initializer never
        // executed either.
        thing.ShouldNotBeNull();
        thing.Name.ShouldBe("widget");
        thing.Tags.ShouldBe(new List<string> { "red", "large" });
    }

    // Marten: Bug_jasperfx_733_event_constructor_create_with_should_delete.should_delete_still_deletes_the_snapshot
    [Theory]
    [InlineData(ProjectionLifecycle.Live)]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task should_delete_still_deletes_beside_an_event_constructor(ProjectionLifecycle lifecycle)
    {
        await useAsync(lifecycle);

        var streamId = Guid.NewGuid();
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ConventionTaggedThing>(streamId,
                new ConventionThingCreated(streamId, "widget"),
                new ConventionTagAdded(streamId, "red"));
            await SaveChangesAsync(session);
        }

        (await aggregateAsync<ConventionTaggedThing>(lifecycle, streamId)).ShouldNotBeNull();

        await appendToAsync(streamId, new ConventionThingDeleted(streamId));

        (await aggregateAsync<ConventionTaggedThing>(lifecycle, streamId)).ShouldBeNull();
    }

    // Marten: aggregation_with_event_type_hierarchy.inline_snapshot_can_project_with_base_types
    [Theory]
    [InlineData(ProjectionLifecycle.Live)]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task apply_methods_resolve_events_through_their_base_types(ProjectionLifecycle lifecycle)
    {
        await useAsync(lifecycle);

        var id = Guid.NewGuid();
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ConventionSomething>(id,
                new ConventionSomethingCreated { SomethingId = id },
                new ConventionSomethingAdded { SomethingId = id },
                new ConventionSomethingUpdated { SomethingId = id });
            await SaveChangesAsync(session);
        }

        var something = await aggregateAsync<ConventionSomething>(lifecycle, id);
        something.ShouldNotBeNull();
        something.Id.ShouldBe(id);
        something.Value.ShouldBe(ConventionSomethingUpdated.DefaultValue);
        something.AddedCount.ShouldBe(1);

        await appendToAsync(id, new ConventionSomethingManuallySynched { SomethingId = id });
        something = await aggregateAsync<ConventionSomething>(lifecycle, id);
        something.ShouldNotBeNull().Value.ShouldBe(ConventionSomethingManuallySynched.DefaultValue);

        await appendToAsync(id, new ConventionSomethingAutoSynched { SomethingId = id });
        something = await aggregateAsync<ConventionSomething>(lifecycle, id);
        something.ShouldNotBeNull().Value.ShouldBe(ConventionSomethingAutoSynched.DefaultValue);
    }

    // Marten: aggregation_with_event_type_hierarchy.inline_snapshot_can_project_with_interface
    [Theory]
    [InlineData(ProjectionLifecycle.Live)]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task an_apply_on_an_interface_handles_events_no_closer_apply_takes(ProjectionLifecycle lifecycle)
    {
        await useAsync(lifecycle);

        var id = Guid.NewGuid();
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ConventionSomething>(id,
                new ConventionSomethingCreated { SomethingId = id },
                new ConventionSomethingUpdated { SomethingId = id },
                new ConventionSomethingEvent { SomethingId = id },
                new ConventionSomethingUnmappedEvent { SomethingId = id });
            await SaveChangesAsync(session);
        }

        var something = await aggregateAsync<ConventionSomething>(lifecycle, id);

        something.ShouldNotBeNull();
        something.Id.ShouldBe(id);
        something.Value.ShouldBe(ConventionSomethingUpdated.DefaultValue);
        something.AddedCount.ShouldBe(0);
        something.InterfaceCount.ShouldBe(1);
    }

    // Marten: setting_version_number_on_aggregate.set_on_live_aggregation, set_on_inline_single_stream_aggregation and
    //   set_on_async_single_stream_aggregation
    [Theory]
    [InlineData(ProjectionLifecycle.Live)]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task the_version_member_is_stamped_with_the_stream_version(ProjectionLifecycle lifecycle)
    {
        await useAsync(lifecycle);

        var streamId = Guid.NewGuid();
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ConventionVersioned>(streamId, new ConventionLedgerStarted(),
                new ConventionLedgerTicked(), new ConventionLedgerTicked());
            await SaveChangesAsync(session);
        }

        var aggregate = await aggregateAsync<ConventionVersioned>(lifecycle, streamId);
        aggregate.ShouldNotBeNull();
        aggregate.Version.ShouldBe(3);
        aggregate.Ticks.ShouldBe(2);
    }

    // Marten: using_event_filtering_within_inline_aggregations.completely_ignore_event_that_does_not_apply_with_conventional_apply
    [Theory]
    [InlineData(ProjectionLifecycle.Live)]
    [InlineData(ProjectionLifecycle.Inline)]
    [InlineData(ProjectionLifecycle.Async)]
    public async Task events_the_aggregate_does_not_handle_are_ignored_wherever_they_fall(ProjectionLifecycle lifecycle)
    {
        await useAsync(lifecycle);

        var trailing = Guid.NewGuid();
        var leading = Guid.NewGuid();
        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ConventionQuestParty>(trailing, new ConventionQuestStarted("Destroy the Ring"),
                new ConventionMembersJoined(["Frodo", "Sam"]), new ConventionRandomNotUsed());
            await SaveChangesAsync(session);
        }

        await using (var session = OpenSession())
        {
            EventsFor(session).StartStream<ConventionQuestParty>(leading, new ConventionRandomNotUsed(),
                new ConventionQuestStarted("Destroy the Ring"), new ConventionMembersJoined(["Frodo", "Sam"]));
            await SaveChangesAsync(session);
        }

        var first = await aggregateAsync<ConventionQuestParty>(lifecycle, trailing);
        first.ShouldNotBeNull().Members.ShouldBe(new List<string> { "Frodo", "Sam" });

        var second = await aggregateAsync<ConventionQuestParty>(lifecycle, leading);
        second.ShouldNotBeNull().Members.ShouldBe(new List<string> { "Frodo", "Sam" });
    }
}
