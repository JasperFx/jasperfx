using JasperFx.Events.ComplianceTests;
using JasperFx.Events.InMemory;

namespace InMemoryEventStoreTests;

/*
 * jasperfx#964: the in-memory prototyping store's enrolment in the cross-store event sourcing compliance
 * suites. Each class is empty on purpose -- the behaviour lives once in JasperFx.Events.ComplianceTests
 * and is closed here over the store's session pair through InMemoryComplianceFixture, as Marten, Polecat
 * and Fisher enrol.
 *
 * Only the suites for what the store is meant to do are enrolled: events, live and inline aggregation,
 * and inline projections. Not enrolled, and out of scope for a prototyping store: the async daemon,
 * subscriptions, the explorer, archiving and compaction, masking, upcasting, flat tables. The DCB tag suites
 * are enrolled since jasperfx#1343, so the store-neutral DCB code has a reference store in this repository.
 * StringStreamIdentityCompliance is held back for an archiving fact, and StreamStateQueryCompliance
 * because it reads through Fixture.EventStore.
 */

public class fetch_for_writing_compliance
    : FetchForWritingCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class fetch_latest_compliance
    : FetchLatestCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1466: the live cells of the fetch matrix. The async cells need a daemon, which this store has
// not got (SupportsAsyncDaemon is false), and it has no batched queries, so its batched rows skip.
public class live_fetch_for_writing_compliance
    : LiveFetchForWritingCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class live_fetch_latest_compliance
    : LiveFetchLatestCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// The string-keyed cells, live and inline (the store has no daemon).
public class string_keyed_fetch_for_writing_compliance
    : StringKeyedFetchForWritingCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class string_keyed_live_fetch_for_writing_compliance
    : StringKeyedLiveFetchForWritingCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class string_keyed_fetch_latest_compliance
    : StringKeyedFetchLatestCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class string_keyed_live_fetch_latest_compliance
    : StringKeyedLiveFetchLatestCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class live_aggregation_compliance
    : LiveAggregationCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class stream_read_compliance
    : StreamReadCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class event_metadata_compliance
    : EventMetadataCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class activity_correlation_compliance
    : ActivityCorrelationCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class always_enforce_consistency_compliance
    : AlwaysEnforceConsistencyCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class self_aggregating_evolve_compliance
    : SelfAggregatingEvolveCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class auto_discovered_aggregate_compliance
    : AutoDiscoveredAggregateCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class snapshot_lifecycle_compliance
    : SnapshotLifecycleCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class string_identity_single_stream_compliance
    : StringIdentitySingleStreamCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class event_projection_registration_compliance
    : EventProjectionRegistrationCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class event_projection_enrichment_compliance
    : EventProjectionEnrichmentCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class multi_stream_projection_compliance
    : MultiStreamProjectionCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class strong_typed_identity_compliance
    : StrongTypedIdentityCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class projection_floor_compliance
    : ProjectionFloorCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class projection_rollout_compliance
    : ProjectionRolloutCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class pending_event_age_compliance
    : PendingEventAgeCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class event_range_count_compliance
    : EventRangeCountCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1359: the reference store for the shared projection-lag health check
public class projection_lag_health_check_compliance
    : ProjectionLagHealthCheckCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1317: the store keeps the tags events were appended with, so it can list a tag's values without
// answering tag queries
public class tag_value_listing_compliance
    : TagValueListingCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class aggregate_stream_stats_compliance
    : AggregateStreamStatsCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class event_data_query_compliance
    : EventDataQueryCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1201: the store runs JasperFx's daemon for async projections so the per-identity rebuild has a reference
// store in this repository
public class identity_rebuild_compliance
    : IdentityRebuildCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1321: the reference store for the plan, the queue and the stream source of a rebuild by identity
public class rebuild_by_identity_compliance
    : RebuildByIdentityCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1570: the same with DCB tag values for identities
public class rebuild_by_identity_from_tag_compliance
    : RebuildByIdentityFromTagCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1571: the same where the slice index is the list of identities
public class in_memory_rebuild_by_identity_from_slice_index_compliance
    : RebuildByIdentityFromSliceIndexCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1573: and a whole composite, stage by stage
public class in_memory_composite_rebuild_by_identity_compliance
    : CompositeRebuildByIdentityCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class in_memory_composite_identity_rebuild_compliance
    : CompositeIdentityRebuildCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// marten#6005: one projection as several shards
public class shard_count_compliance
    : ShardCountCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1572: the reference store for a projection's copy and the switch to it
public class projection_copy_storage_compliance
    : ProjectionCopyStorageCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class projection_switchover_compliance
    : ProjectionSwitchoverCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1215 / #1222: the reference store for the event-range marks, the stored-event rewrite and the backfill
public class event_range_mark_compliance
    : EventRangeMarkCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class event_rewrite_compliance
    : EventRewriteCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class backfill_compliance
    : BackfillCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1469: the failure categories, by kind. The non-existent stream and unreadable event facts run here
public class event_failure_category_compliance
    : EventFailureCategoryCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// marten#6003: the reference store for parking the failing slice
public class parked_identity_compliance
    : ParkedIdentityCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// marten#6003 phase 2: the reference store for parking a multi-stream identity -- by stream, by DCB tag, and through the
// slice index -- and for rebuilding one by scan
public class multi_stream_parked_identity_compliance
    : MultiStreamParkedIdentityCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class in_memory_composite_slice_index_compliance
    : CompositeSliceIndexCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1342 / #1343: the reference store for the store-neutral DCB surface -- tag queries, boundaries and their
// consistency check, AssignTagWhere, tag rules, [DcbTag] and IdentityFromTag grouping
public class dcb_tag_query_and_consistency_compliance
    : DcbTagQueryAndConsistencyCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class dcb_append_condition_compliance
    : DcbAppendConditionCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1472: the store has no tombstones or archiving, so the lifecycle facts it runs are the assignment,
// compaction and registration ones. It has no conjoined tenancy, so every conjoined fact skips.
public class dcb_tag_lifecycle_compliance
    : DcbTagLifecycleCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class dcb_conjoined_tenancy_compliance
    : DcbConjoinedTenancyCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// marten#6412: the TagValue DCB conflict scope axis, over the reference store's internal tag-value-only check
public class InMemoryTagValueScopeComplianceFixture : InMemoryComplianceFixture
{
    public override ComplianceDcbConflictScope? DcbConflictScopeAxis => ComplianceDcbConflictScope.TagValue;
}

public class tag_value_scope_dcb_append_condition_compliance
    : DcbAppendConditionCompliance<InMemoryTagValueScopeComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class tag_value_scope_dcb_tag_lifecycle_compliance
    : DcbTagLifecycleCompliance<InMemoryTagValueScopeComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class assign_tag_where_compliance
    : AssignTagWhereCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class dcb_tag_rule_compliance
    : DcbTagRuleCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class dcb_tag_attribute_compliance
    : DcbTagAttributeCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1453: the reference store for DateOnly tag values
public class dcb_dateonly_tag_compliance
    : DcbDateOnlyTagCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class dcb_identity_from_tag_compliance
    : DcbIdentityFromTagCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1419 / #1420: the reference store for stream-identity tags and single-tag projections
public class dcb_stream_identity_tag_compliance
    : DcbStreamIdentityTagCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class single_tag_projection_compliance
    : SingleTagProjectionCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

// jasperfx#1472: the new event suites a prototyping store can run. Not StreamIdentityGuardCompliance (it compacts,
// which this store does not do), EventTypeMappingCompliance (a "new build" is a new store, and this one keeps its
// events in the store instance, so they would be gone; SliceIndexCarryOverCompliance is one more of that kind, and
// a_new_version_takes_the_slice_index_along covers it here) or ProjectionValidationCompliance (this store never runs the
// projection graph's validation, so it refuses nothing at build time).
public class event_append_compliance
    : EventAppendCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;

public class aggregation_convention_compliance
    : AggregationConventionCompliance<InMemoryComplianceFixture, IInMemoryDocumentSession, IInMemoryQuerySession>;
