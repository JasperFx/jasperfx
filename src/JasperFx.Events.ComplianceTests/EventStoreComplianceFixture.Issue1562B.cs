using System;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1562 (items 4 and 5): the seams for MultiDatabaseTenancyCompliance under master-table tenancy and for the live
// natural key facts. Kept in their own file so the workstreams adding seams in parallel do not edit one member list.
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// True in a store that can find a tenant's database through a master tenant table (Marten's
    /// <c>MultiTenantedDatabasesWithMasterDatabaseTable</c>) and replays
    /// <see cref="ComplianceStoreConfig.TenantDatabasesThroughAMasterTable" /> onto it. Gates
    /// <see cref="MasterTableTenancyAxis" />. Default false.
    /// </summary>
    public virtual bool SupportsMasterTableTenancy => false;

    /// <summary>
    /// True to build every multi-database store over this fixture with master-table tenancy (jasperfx#1562), in a schema
    /// of its own. False by default. Needs <see cref="SupportsMasterTableTenancy" />, or the store refuses to build.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The suite worth enrolling over it is
    /// <see cref="MultiDatabaseTenancyCompliance{TFixture,TOperations,TQuerySession}" />: its facts, the read-your-writes
    /// positions among them (Marten's <c>read_your_writes_per_database</c>), then run against a store that learns the
    /// tenant-to-database map from its master table instead of from static configuration.
    /// </para>
    /// <para>
    /// The axis leaves a suite that assigns no tenant to a database alone, since there is no master table to fill.
    /// </para>
    /// </remarks>
    public virtual bool MasterTableTenancyAxis => false;

    /// <summary>
    /// True when the current store was built with <see cref="ComplianceStoreConfig.TenantDatabasesThroughAMasterTable" />.
    /// </summary>
    public bool MasterTableTenancyInEffect => CurrentConfig?.TenantDatabasesThroughAMasterTable == true;

    /// <summary>
    /// True in a store that keeps a natural key lookup for an aggregate registered only as a live aggregation
    /// (<see cref="ComplianceStoreConfig.LiveAggregation{TDoc}" />, Marten's <c>LiveStreamAggregation&lt;T&gt;()</c>), so
    /// <c>FetchForWriting</c> and <c>FetchLatest</c> by natural key resolve with no snapshot stored. Gates the live facts of
    /// <see cref="NaturalKeyCompliance{TFixture,TOperations,TQuerySession}" /> (jasperfx#1562). Default false; only
    /// consulted when <see cref="SupportsNaturalKeys" /> is also true.
    /// </summary>
    public virtual bool SupportsLiveNaturalKeys => false;

    private void applyMasterTableTenancyAxis(ComplianceStoreConfig config)
    {
        if (!MasterTableTenancyAxis || config.TenantDatabases.Count == 0 || config.TenantDatabasesThroughAMasterTable)
        {
            return;
        }

        if (!SupportsMasterTableTenancy)
        {
            throw new InvalidOperationException(
                $"{GetType().FullName} asks for the master-table tenancy axis but does not declare {nameof(SupportsMasterTableTenancy)}");
        }

        config.TenantDatabasesThroughAMasterTable = true;
        config.SchemaName = axisSchema(config.SchemaName, "mastertable");
    }
}
