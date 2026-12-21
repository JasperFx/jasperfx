using System.Collections.Generic;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// Every tenant id the event suites open a session for, so that a store which has to register a tenant before its
/// first append (tenant-partitioned events, jasperfx#1468) can register them all up front.
/// </summary>
/// <remarks>
/// <para>
/// The default tenant is in the list, because most facts open a tenant-less session, and under conjoined tenancy that
/// session appends as <see cref="StorageConstants.DefaultTenantId" />. A store that keeps the default tenant's partition
/// under another name (Marten's reserved <c>__default__</c> suffix) maps it in its own
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.RegisterTenantsAsync" />.
/// </para>
/// <para>
/// ⚠️ A suite that starts using a new tenant id adds it here. Under a partitioned fixture a missing id is not a skip:
/// the first append for that tenant fails, which is the honest result, since a partitioned store refuses it too.
/// <see cref="TenantPartitionedEventsCompliance{TFixture,TOperations,TQuerySession}" /> registers its own tenants per
/// fact and does not need to be listed.
/// </para>
/// </remarks>
public static class ComplianceTenants
{
    public static IReadOnlyList<string> All { get; } =
    [
        StorageConstants.DefaultTenantId,
        "acme",
        "globex",
        "initech",
        "red",
        "blue",
        "archiving_a",
        "archiving_b",
        "backfill-tenant-a",
        "backfill-tenant-b",
        "rewrite-tenant-a",
        "rewrite-tenant-b",
        "rewrite-tenant-c",
        "tombstone_a",
        "tombstone_b"
    ];
}
