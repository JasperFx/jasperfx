using JasperFx.Events.Documents;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1502: what one session shows through its ForTenant() views before it commits. No new hook: the scope
// IDocumentWriteOperations.ForTenant returns is already read-capable, because IDocumentWriteOperations derives from
// IDocumentReadOperations, and the identity-map facts reuse SupportsIdentityMapSessions / IdentitySession() from
// jasperfx#1522.
public abstract partial class DocumentStorageComplianceFixture
{
    /// <summary>
    /// Do reads through a <see cref="IDocumentWriteOperations.ForTenant" /> scope answer that tenant's
    /// documents, with versions tracked per tenant within the one session? Gates the tenant-view facts of
    /// <see cref="DocumentConjoinedTenancyCompliance{TFixture}" /> (jasperfx#1502). Default <b>false</b>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Needs <see cref="SupportsConjoinedDocuments" /> and <see cref="SupportsTenantScopedWrites" /> as well. Kept
    /// apart from the second because a store can route a tenant scope's writes correctly and still share one
    /// session-wide cache between its views, which is the Marten bug these facts come from (marten#4801 and marten#4956):
    /// tenant B's load overwrote tenant A's tracked version for the same id, and an identity map keyed by id alone
    /// leaked one tenant's pending write into another tenant's view.
    /// </para>
    /// <para>
    /// The identity-map facts additionally need <see cref="SupportsIdentityMapSessions" />: each tenant view keeps
    /// its own identity map, a view whose tenant matches the session's shares the session's, and a pending
    /// <c>Store</c> is visible only through the view that enlisted it.
    /// </para>
    /// </remarks>
    public virtual bool SupportsTenantScopedReads => false;
}
