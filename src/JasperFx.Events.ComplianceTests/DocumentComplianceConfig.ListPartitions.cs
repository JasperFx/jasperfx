using System.Collections.Generic;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1562: list-partitioned conjoined documents, set by DocumentStorageComplianceFixture.ListPartitionedConjoinedDocumentsAxis
public sealed partial class DocumentComplianceConfig
{
    /// <summary>
    /// True to keep every <see cref="ConjoinedDocuments" /> type's table list-partitioned by tenant id: Marten's
    /// <c>Policies.AllDocumentsAreMultiTenantedWithPartitioning(x =&gt; x.ByList()...)</c>, or its per-type
    /// <c>Schema.For&lt;T&gt;().MultiTenantedWithPartitioning(...)</c>. Each tenant in
    /// <see cref="ListPartitionTenants" /> gets a partition of its own, and every other tenant, the default tenant
    /// included, lands in the store's default partition (jasperfx#1562).
    /// </summary>
    /// <remarks>
    /// Normally set by <see cref="DocumentStorageComplianceFixture.ListPartitionedConjoinedDocumentsAxis" />, never by a
    /// suite. A store that replays it declares
    /// <see cref="DocumentStorageComplianceFixture.SupportsListPartitionedConjoinedDocuments" />.
    /// </remarks>
    public bool ListPartitionConjoinedDocuments { get; set; }

    /// <summary>
    /// The tenants that get a list partition of their own when <see cref="ListPartitionConjoinedDocuments" /> is on.
    /// Declared by the suite, since only the suite knows which tenants its facts use; read by the store only when the
    /// flag is on.
    /// </summary>
    public List<string> ListPartitionTenants { get; } = new();

    /// <inheritdoc cref="ListPartitionTenants" />
    public DocumentComplianceConfig PartitionTenantsByList(params string[] tenantIds)
    {
        ListPartitionTenants.AddRange(tenantIds);
        return this;
    }
}
