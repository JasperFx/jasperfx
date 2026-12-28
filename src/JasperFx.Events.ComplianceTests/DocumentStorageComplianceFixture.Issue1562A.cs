using System;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1562: the list-partitioned conjoined document axis. Kept in its own file so the workstreams adding fixture
// members in parallel do not edit one member list.
public abstract partial class DocumentStorageComplianceFixture
{
    /// <summary>
    /// True in a store that can keep a conjoined document table list-partitioned by tenant id, with a default partition
    /// for every tenant not listed, and that replays <see cref="DocumentComplianceConfig.ListPartitionConjoinedDocuments" />
    /// and <see cref="DocumentComplianceConfig.ListPartitionTenants" /> (Marten's
    /// <c>MultiTenantedWithPartitioning(x =&gt; x.ByList()...)</c>). Gates
    /// <see cref="ListPartitionedConjoinedDocumentsAxis" />. Default <b>false</b>.
    /// </summary>
    public virtual bool SupportsListPartitionedConjoinedDocuments => false;

    /// <summary>
    /// True to run every suite over this fixture with its conjoined document types list-partitioned by tenant
    /// (jasperfx#1562), in a schema of its own. False by default. Needs
    /// <see cref="SupportsListPartitionedConjoinedDocuments" />, or the store refuses to build.
    /// </summary>
    /// <remarks>
    /// Subclass the fixture, turn this on, and enroll <see cref="DocumentConjoinedTenancyCompliance{TFixture}" /> over
    /// the subclass, as for the event store's axes. A configuration with no conjoined document types is left alone, so
    /// enrolling other suites over the subclass changes nothing for them.
    /// </remarks>
    public virtual bool ListPartitionedConjoinedDocumentsAxis => false;

    private void applyListPartitionAxis(DocumentComplianceConfig config)
    {
        if (!ListPartitionedConjoinedDocumentsAxis || config.ConjoinedDocuments.Count == 0 ||
            config.ListPartitionConjoinedDocuments)
        {
            return;
        }

        if (!SupportsListPartitionedConjoinedDocuments)
        {
            throw new InvalidOperationException(
                $"{GetType().FullName} asks for the list-partitioned conjoined document axis but does not declare {nameof(SupportsListPartitionedConjoinedDocuments)}");
        }

        config.ListPartitionConjoinedDocuments = true;
        config.SchemaName = $"{config.SchemaName ?? "compliance"}_listpart";
    }
}
