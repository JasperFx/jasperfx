using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// The fixture axes (jasperfx#1467, jasperfx#1468): a store configuration that every suite enrolled over the fixture
/// runs under, on top of whatever the suite itself configures.
/// </summary>
/// <remarks>
/// <para>
/// An axis is how the existing suites run again under a second store configuration without anyone writing a test.
/// A store subclasses its own fixture, overrides one axis member, and enrolls the suites that configuration should
/// pass with the subclass as <c>TFixture</c>:
/// </para>
/// <code>
/// public class MartenQuickAppendComplianceFixture : MartenComplianceFixture
/// {
///     public override EventAppendMode? AppendModeAxis => EventAppendMode.Quick;
/// }
///
/// public class quick_append_snapshot_lifecycle_compliance
///     : SnapshotLifecycleCompliance&lt;MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession&gt;;
/// </code>
/// <para>
/// <see cref="ConfigureAsync" /> applies the axis after the suite's own configuration, and only where the suite left
/// the setting alone, so a suite that pins a mode keeps it. It also moves the store into a schema of its own (the
/// suite's schema name plus a suffix per axis), so a cell never migrates the tables of the cell beside it.
/// </para>
/// <para>
/// A store with only one mode of something declares which through the capability flags below and never subclasses
/// for the other. An axis asked of a fixture that does not declare the mode refuses to build at all rather than skip:
/// a fixture that ignored the setting would run the same configuration twice and report it as two.
/// </para>
/// </remarks>
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// The append mode every suite over this fixture runs under (jasperfx#1467). Null, the default, leaves the
    /// store on its own default.
    /// </summary>
    public virtual EventAppendMode? AppendModeAxis => null;

    /// <summary>
    /// Where every suite over this fixture keeps DCB tags (jasperfx#1467). Null, the default, leaves the store on its
    /// own default.
    /// </summary>
    public virtual ComplianceTagStorage? TagStorageAxis => null;

    /// <summary>
    /// True to run every suite over this fixture against tenant-partitioned events (jasperfx#1468), which also turns
    /// on conjoined event tenancy. False by default.
    /// </summary>
    public virtual bool TenantPartitionedAxis => false;

    /// <summary>
    /// What a DCB boundary's save is checked against in every suite over this fixture (marten#6412). Null, the default,
    /// leaves the store on its own default. <see cref="ComplianceDcbConflictScope.TagValue" /> needs
    /// <see cref="SupportsTagValueConflictScope" />.
    /// </summary>
    /// <remarks>
    /// Meant for <see cref="DcbAppendConditionCompliance{TFixture,TOperations,TQuerySession}" /> and
    /// <see cref="DcbTagLifecycleCompliance{TFixture,TOperations,TQuerySession}" />, whose facts read
    /// <see cref="DcbConflictScopeInEffect" />: the facts that pin type-scoped precision skip under
    /// <see cref="ComplianceDcbConflictScope.TagValue" />, and facts that pin the conservative scope run in their place.
    /// Other DCB suites assume the type-scoped baseline and are not meant to be enrolled over it.
    /// </remarks>
    public virtual ComplianceDcbConflictScope? DcbConflictScopeAxis => null;

    /// <summary>
    /// True in a store that can check DCB boundaries by tag value alone,
    /// <see cref="ComplianceDcbConflictScope.TagValue" /> (Marten's and Polecat's <c>DcbConflictScope.TagValue</c>), and
    /// maps <see cref="ComplianceStoreConfig.DcbConflictScope" /> onto it. Gates
    /// <see cref="DcbConflictScopeAxis" /> = <see cref="ComplianceDcbConflictScope.TagValue" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>. Every store's baseline is
    /// <see cref="ComplianceDcbConflictScope.TagValueAndEventType" />, which needs no flag.
    /// </remarks>
    public virtual bool SupportsTagValueConflictScope => false;

    /// <summary>
    /// The DCB conflict scope the current store was built with: <see cref="ComplianceStoreConfig.DcbConflictScope" />
    /// after the suite's configuration and the axes, and <see cref="ComplianceDcbConflictScope.TagValueAndEventType" />
    /// when neither set one.
    /// </summary>
    public ComplianceDcbConflictScope DcbConflictScopeInEffect
        => CurrentConfig?.DcbConflictScope ?? ComplianceDcbConflictScope.TagValueAndEventType;

    /// <summary>
    /// True to run every suite over this fixture against a store that keeps archived streams in partitions of their own
    /// (marten#6412), through <see cref="ComplianceStoreConfig.UseArchivedStreamPartitioning" />. False by default.
    /// Needs <see cref="SupportsArchivedStreamPartitioning" />.
    /// </summary>
    /// <remarks>
    /// The suites worth enrolling over it are the ones that archive: <c>StreamArchivingCompliance</c>,
    /// <c>DcbTagLifecycleCompliance</c>, <c>DcbConjoinedTenancyCompliance</c>, <c>AggregateStreamStatsCompliance</c>,
    /// <c>EventRangeCountCompliance</c>, <c>PendingEventAgeCompliance</c>, <c>TagValueListingCompliance</c>,
    /// <c>StreamStateQueryCompliance</c> and <c>EventDataMaskingCompliance</c>.
    /// </remarks>
    public virtual bool ArchivedStreamPartitioningAxis => false;

    /// <summary>
    /// True in a store that can keep archived streams in partitions of their own (Marten's and Polecat's
    /// <c>Events.UseArchivedStreamPartitioning</c>) and maps <see cref="ComplianceStoreConfig.UseArchivedStreamPartitioning" />
    /// onto it. Gates <see cref="ArchivedStreamPartitioningAxis" /> and the partitioned facts of
    /// <see cref="StreamArchivingCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>Defaults to <strong>false</strong>. Fisher and the in-memory store have no partitions.</remarks>
    public virtual bool SupportsArchivedStreamPartitioning => false;

    /// <summary>
    /// True when the current store was built with <see cref="ComplianceStoreConfig.UseArchivedStreamPartitioning" />,
    /// by the suite or by <see cref="ArchivedStreamPartitioningAxis" />.
    /// </summary>
    public bool ArchivedStreamPartitioningInEffect => CurrentConfig?.UseArchivedStreamPartitioning == true;

    /// <summary>
    /// True in a store that can append with <see cref="EventAppendMode.Rich" />: every event's version, sequence and
    /// timestamp assigned before the inline projections see it. Marten's default; Polecat and Fisher default to quick.
    /// </summary>
    public virtual bool SupportsRichAppendMode => false;

    /// <summary>
    /// True in a store that can append with <see cref="EventAppendMode.Quick" /> or
    /// <see cref="EventAppendMode.QuickWithServerTimestamps" />. The default in Polecat and Fisher; opt-in in Marten.
    /// </summary>
    public virtual bool SupportsQuickAppendMode => false;

    /// <summary>
    /// True in a store that can keep DCB tags inline on the event row (<see cref="ComplianceTagStorage.HStore" />)
    /// as well as in tag tables. Marten only, today.
    /// </summary>
    public virtual bool SupportsHStoreTagStorage => false;

    /// <summary>
    /// True when one event can carry several values of one tag type (two <c>CabinNumber</c> tags, say). True by
    /// default, as every store's tag tables can. Marten's <see cref="ComplianceTagStorage.HStore" /> storage cannot: its
    /// hstore column keeps one value per tag type and refuses a second, so its HStore fixture turns this off and the
    /// facts that tag one event twice with one type skip there.
    /// </summary>
    public virtual bool SupportsSeveralValuesOfOneTagType => true;

    /// <summary>
    /// True in a store that implements tenant-partitioned events (<c>UseTenantPartitionedEvents</c> in Marten and
    /// Polecat) and <see cref="RegisterTenantsAsync" />. Gates
    /// <see cref="TenantPartitionedEventsCompliance{TFixture,TOperations,TQuerySession}" /> and the
    /// <see cref="TenantPartitionedAxis" />. Fisher is excused.
    /// </summary>
    public virtual bool SupportsTenantPartitionedEvents => false;

    /// <summary>
    /// Create whatever a tenant-partitioned store needs before a tenant's first append: its partitions and its
    /// sequence (Marten's <c>Advanced.AddMartenManagedTenantsAsync</c>). Must be idempotent, because the suites
    /// register the same tenants on every fact.
    /// </summary>
    /// <remarks>
    /// The list can include <see cref="StorageConstants.DefaultTenantId" />, whose sentinel value is not a legal
    /// identifier in most databases; a store maps it onto whatever name its default-tenant partition uses.
    /// </remarks>
    public virtual Task RegisterTenantsAsync(IReadOnlyList<string> tenantIds)
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement RegisterTenantsAsync; leave SupportsTenantPartitionedEvents false.");

    /// <summary>
    /// Register tenants a fact makes up on the fly (rather than one of <see cref="ComplianceTenants.All" />) when the
    /// current store is tenant-partitioned, and do nothing otherwise.
    /// </summary>
    public Task RegisterTenantsIfPartitionedAsync(IReadOnlyList<string> tenantIds)
        => CurrentConfig?.TenantPartitionedEvents == true ? RegisterTenantsAsync(tenantIds) : Task.CompletedTask;

    private void applyAxes(ComplianceStoreConfig config)
    {
        if (AppendModeAxis is { } mode && config.AppendMode == null)
        {
            var supported = mode == EventAppendMode.Rich ? SupportsRichAppendMode : SupportsQuickAppendMode;
            if (!supported)
            {
                throw new InvalidOperationException(
                    $"{GetType().FullName} asks for the {mode} append mode axis but does not declare "
                    + (mode == EventAppendMode.Rich ? nameof(SupportsRichAppendMode) : nameof(SupportsQuickAppendMode)));
            }

            config.AppendMode = mode;
            config.SchemaName = axisSchema(config.SchemaName, mode switch
            {
                EventAppendMode.Rich => "rich",
                EventAppendMode.Quick => "quick",
                _ => "quickts"
            });
        }

        if (TagStorageAxis is { } storage && config.TagStorage == null)
        {
            if (storage == ComplianceTagStorage.HStore && !SupportsHStoreTagStorage)
            {
                throw new InvalidOperationException(
                    $"{GetType().FullName} asks for the HStore tag storage axis but does not declare {nameof(SupportsHStoreTagStorage)}");
            }

            config.TagStorage = storage;
            config.SchemaName = axisSchema(config.SchemaName, storage == ComplianceTagStorage.HStore ? "hstore" : "tagtables");
        }

        if (TenantPartitionedAxis && !config.TenantPartitionedEvents)
        {
            if (!SupportsTenantPartitionedEvents)
            {
                throw new InvalidOperationException(
                    $"{GetType().FullName} asks for the tenant-partitioned axis but does not declare {nameof(SupportsTenantPartitionedEvents)}");
            }

            config.TenantPartitionedEvents = true;
            config.ConjoinedEventTenancy = true;
            config.SchemaName = axisSchema(config.SchemaName, "part");
        }

        if (DcbConflictScopeAxis is { } scope && config.DcbConflictScope == null)
        {
            if (scope == ComplianceDcbConflictScope.TagValue && !SupportsTagValueConflictScope)
            {
                throw new InvalidOperationException(
                    $"{GetType().FullName} asks for the TagValue DCB conflict scope axis but does not declare {nameof(SupportsTagValueConflictScope)}");
            }

            config.DcbConflictScope = scope;
            config.SchemaName = axisSchema(config.SchemaName,
                scope == ComplianceDcbConflictScope.TagValue ? "tvscope" : "tvetscope");
        }

        if (ArchivedStreamPartitioningAxis && !config.UseArchivedStreamPartitioning)
        {
            if (!SupportsArchivedStreamPartitioning)
            {
                throw new InvalidOperationException(
                    $"{GetType().FullName} asks for the archived stream partitioning axis but does not declare {nameof(SupportsArchivedStreamPartitioning)}");
            }

            config.UseArchivedStreamPartitioning = true;
            config.SchemaName = axisSchema(config.SchemaName, "archpart");
        }

        // jasperfx#1525, declared in EventStoreComplianceFixture.RepeatedReads.cs
        applyIdentityMapAxis(config);

        // jasperfx#1562, declared in EventStoreComplianceFixture.Issue1562B.cs
        applyMasterTableTenancyAxis(config);
    }

    private static string axisSchema(string? schemaName, string suffix) => $"{schemaName ?? "compliance"}_{suffix}";
}
