using System;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests
{
    #region Event type mapping events and aggregate

    public record MappingCrateCounted(int Crates);

    public record MappingCrateLost(int Crates);

    /// <summary>Folds the "new namespace" events, so a fact can aggregate what an older build wrote.</summary>
    public partial class MappingCargoTally
    {
        public Guid Id { get; set; }
        public string Ship { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;

        public void Apply(TypeMappingV2.CargoManifested e) => Ship = e.Ship;

        public void Apply(TypeMappingV2.CargoRelabelled e) => Label = e.Label;
    }

    #endregion

    /// <summary>
    /// The event type name, not the CLR type, is what a store persists and resolves on read (jasperfx#1472): events
    /// read back in a store that never saw their types registered, a type moved to another namespace reads back as the
    /// type registered under its name, an alias maps a renamed type onto the name its events were stored under, and the
    /// two read failures — an event type nothing resolves, and a payload that will not deserialize — fail the way the
    /// shared contract names.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ported from Marten's <c>no_prior_registration_of_the_event_types</c>,
    /// <c>SchemaChange/NamespaceChange.HavingEvents_WithSchemaChange_AggregationShouldWork</c> and
    /// <c>Bug_1019_event_type_not_found_bad_exception_message</c>. A "new build" of the application is a second store
    /// configuration over the same schema: the fixture builds a fresh store for it, which has never seen what the
    /// first one registered, the precedent <see cref="UpcastingCompliance{TFixture,TOperations,TQuerySession}" /> set.
    /// </para>
    /// <para>
    /// <see cref="ComplianceExceptionKind.UnknownEventType" /> and
    /// <see cref="ComplianceExceptionKind.EventDeserializationFailure" /> were declared and never asserted before this
    /// suite. Both facts need the store to damage a stored row, which no shared surface can do, so each is gated on a
    /// fixture seam: <c>SupportsUnknownEventTypes</c> / <c>MakeEventTypeUnknownAsync</c> (new here) and the existing
    /// <c>SupportsUnreadableEvents</c> / <c>MakeEventUnreadableAsync</c>. The alias facts are gated on
    /// <c>SupportsEventTypeAliases</c>, through the registrar's <see cref="IComplianceStoreRegistrar.MapEventType" />.
    /// The exception messages are product-owned and not asserted.
    /// </para>
    /// </remarks>
    public abstract class EventTypeMappingCompliance<TFixture, TOperations, TQuerySession>
        : EventStoreComplianceSuite<TFixture, TOperations, TQuerySession>
        where TFixture : EventStoreComplianceFixture<TOperations, TQuerySession>, new()
        where TOperations : TQuerySession, IStorageOperations
    {
        private const string Schema = "compliance_event_type_mapping";
        private const string StringSchema = "compliance_event_type_mapping_string";

        // Two delegates with the same content: the second is a new build of the application, and the fixture keys its
        // store on the delegate's identity, so asking for it builds a store that has never seen the first one's types.
        private static readonly Action<ComplianceStoreConfig> _configuration = config => config.SchemaName = Schema;

        private static readonly Action<ComplianceStoreConfig> _newBuild = config => config.SchemaName = Schema;

        private static readonly Action<ComplianceStoreConfig> _stringConfiguration = config =>
        {
            config.SchemaName = StringSchema;
            config.StreamIdentity = Events.StreamIdentity.AsString;
        };

        private static readonly Action<ComplianceStoreConfig> _stringNewBuild = config =>
        {
            config.SchemaName = StringSchema;
            config.StreamIdentity = Events.StreamIdentity.AsString;
        };

        private static readonly Action<ComplianceStoreConfig> _oldNamespace = config =>
        {
            config.SchemaName = Schema;
            config.AddEventType<TypeMappingV1.CargoManifested>();
        };

        private static readonly Action<ComplianceStoreConfig> _newNamespace = config =>
        {
            config.SchemaName = Schema;
            config.AddEventType<TypeMappingV2.CargoManifested>();
        };

        private static readonly Action<ComplianceStoreConfig> _beforeTheRename = config =>
        {
            config.SchemaName = Schema;
            config.AddEventType<TypeMappingV1.CargoManifested>();

            // Named explicitly rather than left to the name each store derives from the class, so the fact does not
            // pin a store's naming convention
            config.MapEventType<TypeMappingV1.CargoLabelled>(TypeMappingV2.CargoRelabelled.StoredName);
        };

        private static readonly Action<ComplianceStoreConfig> _afterTheRename = config =>
        {
            config.SchemaName = Schema;
            config.AddEventType<TypeMappingV2.CargoManifested>();
            config.MapEventType<TypeMappingV2.CargoRelabelled>(TypeMappingV2.CargoRelabelled.StoredName);
        };

        private static readonly Action<ComplianceStoreConfig> _aliased = config =>
        {
            config.SchemaName = Schema;
            config.MapEventType<TypeMappingV2.CargoRelabelled>(TypeMappingV2.CargoRelabelled.StoredName);
        };

        private static readonly Action<ComplianceStoreConfig> _registered = config =>
        {
            config.SchemaName = Schema;
            config.AddEventType<MappingCrateCounted>();
            config.AddEventType<MappingCrateLost>();
        };

        protected override Action<ComplianceStoreConfig> Configuration => _configuration;

        // Marten: no_prior_registration_of_the_event_types.can_fetch_async_with_guids
        [Fact]
        public async Task events_appended_without_registration_read_back_in_a_store_that_never_saw_them()
        {
            var streamId = Guid.NewGuid();

            await using (var session = OpenSession())
            {
                EventsFor(session).StartStream(streamId, new MappingCrateCounted(3), new MappingCrateLost(1));
                await SaveChangesAsync(session);
            }

            await theFixture.ConfigureAsync(_newBuild);

            await using var query = OpenSession();
            var events = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);

            events.Count.ShouldBe(2);
            events[0].Data.ShouldBe(new MappingCrateCounted(3));
            events[1].Data.ShouldBe(new MappingCrateLost(1));
        }

        // Marten: no_prior_registration_of_the_event_types.can_fetch_async_with_strings
        [Fact]
        public async Task string_keyed_events_appended_without_registration_read_back_in_a_store_that_never_saw_them()
        {
            await theFixture.ConfigureAsync(_stringConfiguration);
            await theFixture.CleanEventDataAsync();

            var key = "cargo-" + Guid.NewGuid().ToString("N");

            await using (var session = OpenSession())
            {
                EventsFor(session).StartStream(key, new MappingCrateCounted(3), new MappingCrateLost(1));
                await SaveChangesAsync(session);
            }

            await theFixture.ConfigureAsync(_stringNewBuild);

            await using var query = OpenSession();
            var events = await EventsFor(query).FetchStreamAsync(key, token: Cancellation);

            events.Count.ShouldBe(2);
            events[0].Data.ShouldBe(new MappingCrateCounted(3));
            events[1].Data.ShouldBe(new MappingCrateLost(1));
        }

        // Marten: SchemaChange/NamespaceChange.EventsNamespaceChange.HavingEvents_WithSchemaChange_AggregationShouldWork
        // (the half where only the namespace changed: "if type names won't change then the same type name will be
        // generated and we don't need additional config")
        [Fact]
        public async Task an_event_type_moved_to_another_namespace_reads_back_as_the_type_registered_under_its_name()
        {
            await theFixture.ConfigureAsync(_oldNamespace);

            var streamId = Guid.NewGuid();
            await using (var session = OpenSession())
            {
                EventsFor(session).StartStream(streamId, new TypeMappingV1.CargoManifested("Endurance"));
                await SaveChangesAsync(session);
            }

            await theFixture.ConfigureAsync(_newNamespace);

            await using var query = OpenSession();
            var events = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);
            events.Single().Data.ShouldBeOfType<TypeMappingV2.CargoManifested>().Ship.ShouldBe("Endurance");

            var tally = await EventsFor(query).AggregateStreamAsync<MappingCargoTally>(streamId, token: Cancellation);
            tally.ShouldNotBeNull().Ship.ShouldBe("Endurance");
        }

        // Marten: SchemaChange/NamespaceChange.EventsNamespaceChange.HavingEvents_WithSchemaChange_AggregationShouldWork
        // (the renamed type: "When type name has changed we need to define custom mapping")
        [Fact]
        public async Task a_renamed_event_type_reads_back_through_an_alias_for_the_name_it_was_stored_under()
        {
            Assert.SkipUnless(theFixture.SupportsEventTypeAliases,
                "This event store's compliance registrar does not implement MapEventType");

            await theFixture.ConfigureAsync(_beforeTheRename);

            var streamId = Guid.NewGuid();
            await using (var session = OpenSession())
            {
                EventsFor(session).StartStream(streamId, new TypeMappingV1.CargoManifested("Endurance"),
                    new TypeMappingV1.CargoLabelled("fragile"));
                await SaveChangesAsync(session);
            }

            await theFixture.ConfigureAsync(_afterTheRename);

            await using var query = OpenSession();
            var events = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);
            events[1].Data.ShouldBeOfType<TypeMappingV2.CargoRelabelled>().Label.ShouldBe("fragile");

            var tally = await EventsFor(query).AggregateStreamAsync<MappingCargoTally>(streamId, token: Cancellation);
            tally.ShouldNotBeNull();
            tally.Ship.ShouldBe("Endurance");
            tally.Label.ShouldBe("fragile");
        }

        // Marten: SchemaChange/NamespaceChange (EventMappingFor<T>().EventTypeName = ...) -- the name a mapped type is
        // stored and reported under is the alias, not the one derived from the CLR type
        [Fact]
        public async Task an_aliased_event_type_is_stored_and_reported_under_its_alias()
        {
            Assert.SkipUnless(theFixture.SupportsEventTypeAliases,
                "This event store's compliance registrar does not implement MapEventType");

            await theFixture.ConfigureAsync(_aliased);

            var streamId = Guid.NewGuid();
            await using (var session = OpenSession())
            {
                EventsFor(session).StartStream(streamId, new TypeMappingV2.CargoRelabelled("fragile"));
                await SaveChangesAsync(session);
            }

            EventTypeNameFor<TypeMappingV2.CargoRelabelled>().ShouldBe(TypeMappingV2.CargoRelabelled.StoredName);

            await using var query = OpenSession();
            var events = await EventsFor(query).FetchStreamAsync(streamId, token: Cancellation);
            events.Single().EventTypeName.ShouldBe(TypeMappingV2.CargoRelabelled.StoredName);
        }

        // Marten: Bugs/Bug_1019_event_type_not_found_bad_exception_message.unknown_type_should_report_type_name
        [Fact]
        public async Task reading_an_event_whose_type_is_unknown_fails_with_the_unknown_event_type_category()
        {
            Assert.SkipUnless(theFixture.SupportsUnknownEventTypes,
                "This event store's fixture cannot make a stored event's type unknown");

            await theFixture.ConfigureAsync(_registered);

            var streamId = Guid.NewGuid();
            await using (var session = OpenSession())
            {
                EventsFor(session).StartStream(streamId, new MappingCrateCounted(3));
                await SaveChangesAsync(session);
            }

            long sequence;
            await using (var session = OpenSession())
            {
                sequence = (await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation)).Single().Sequence;
            }

            await theFixture.MakeEventTypeUnknownAsync(sequence);

            await using var query = OpenSession();
            await ShouldFailWithAsync(ComplianceExceptionKind.UnknownEventType,
                () => EventsFor(query).FetchStreamAsync(streamId, token: Cancellation));
        }

        // jasperfx#1472 (the inventory's "undeserializable payload (EventDeserializationFailure, never asserted)"), over
        // the row damage marten#6003's parked-identity fact already uses
        [Fact]
        public async Task reading_an_event_whose_payload_cannot_be_deserialized_fails_with_the_deserialization_category()
        {
            Assert.SkipUnless(theFixture.SupportsUnreadableEvents,
                "This event store's fixture cannot make a stored event unreadable");

            await theFixture.ConfigureAsync(_registered);

            var streamId = Guid.NewGuid();
            await using (var session = OpenSession())
            {
                EventsFor(session).StartStream(streamId, new MappingCrateCounted(3), new MappingCrateLost(1));
                await SaveChangesAsync(session);
            }

            long sequence;
            await using (var session = OpenSession())
            {
                sequence = (await EventsFor(session).FetchStreamAsync(streamId, token: Cancellation)).Last().Sequence;
            }

            await theFixture.MakeEventUnreadableAsync(sequence);

            await using var query = OpenSession();
            await ShouldFailWithAsync(ComplianceExceptionKind.EventDeserializationFailure,
                () => EventsFor(query).FetchStreamAsync(streamId, token: Cancellation));
        }
    }
}

namespace JasperFx.Events.ComplianceTests.TypeMappingV1
{
    /// <summary>An event as an older build declared it.</summary>
    public record CargoManifested(string Ship);

    /// <summary>Renamed to <see cref="TypeMappingV2.CargoRelabelled" /> in the newer build.</summary>
    public record CargoLabelled(string Label);
}

namespace JasperFx.Events.ComplianceTests.TypeMappingV2
{
    /// <summary>The same event after a namespace move: same class name, so the same event type name.</summary>
    public record CargoManifested(string Ship);

    /// <summary>
    /// <see cref="TypeMappingV1.CargoLabelled" /> renamed. Its events were stored as <see cref="StoredName" />; the
    /// newer build maps the new type onto that name.
    /// </summary>
    public record CargoRelabelled(string Label)
    {
        public const string StoredName = "cargo_labelled";
    }
}
