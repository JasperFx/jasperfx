using System;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1525: the seams for reading an aggregate again in the session that fetched it for writing. Kept in their own
// file so the workstreams adding suites in parallel do not edit one member list.
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// True in a store with an identity-map session (Marten's, Polecat's and Fisher's <c>IdentitySession()</c>) that
    /// implements <see cref="OpenIdentitySession" />. Gates the identity-session rows of the repeated-read facts of
    /// <see cref="FetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}" /> and
    /// <see cref="StrongTypedIdentityCompliance{TFixture,TOperations,TQuerySession}" /> (jasperfx#1525). Default false.
    /// </summary>
    /// <remarks>
    /// The rows exist because the bugs they hold were identity-map bugs: a snapshot <c>FetchForWriting</c> left in the
    /// session's identity map and the commit never refreshed (marten#6106, polecat#1094), and a fold onto the document
    /// the session tracks (polecat#1135).
    /// </remarks>
    public virtual bool SupportsIdentitySessions => false;

    /// <summary>
    /// Open a writable session that keeps an identity map: a document it has loaded is handed back as the same
    /// instance on the next load. Callers dispose it. Only called when <see cref="SupportsIdentitySessions" /> is true.
    /// </summary>
    public virtual TOperations OpenIdentitySession()
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement OpenIdentitySession; leave SupportsIdentitySessions false.");

    /// <summary>
    /// True in a store that honours <see cref="ComplianceStoreConfig.UseIdentityMapForAggregates" />: an aggregate
    /// <c>FetchForWriting</c> loaded is kept for the session and handed back to the session's next read
    /// (<c>UseIdentityMapForAggregates</c> in Marten and Polecat). Required by
    /// <see cref="UseIdentityMapForAggregatesAxis" />. Default false.
    /// </summary>
    public virtual bool SupportsIdentityMapForAggregates => false;

    /// <summary>
    /// True to run every suite over this fixture with <see cref="ComplianceStoreConfig.UseIdentityMapForAggregates" />
    /// on (jasperfx#1525), in a schema of its own. False by default. A fixture that turns it on must also declare
    /// <see cref="SupportsIdentityMapForAggregates" />, or the store refuses to build.
    /// </summary>
    /// <remarks>
    /// The fetch suites are the ones worth running under it: <see cref="FetchLatestComplianceBase{TFixture,TOperations,TQuerySession,TTab}" />,
    /// <see cref="FetchForWritingComplianceBase{TFixture,TOperations,TQuerySession,TAccount}" />,
    /// <see cref="AggregateWriteCacheCompliance{TFixture,TOperations,TQuerySession}" /> and
    /// <see cref="StrongTypedIdentityCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </remarks>
    public virtual bool UseIdentityMapForAggregatesAxis => false;

    private void applyIdentityMapAxis(ComplianceStoreConfig config)
    {
        if (!UseIdentityMapForAggregatesAxis || config.UseIdentityMapForAggregates)
        {
            return;
        }

        if (!SupportsIdentityMapForAggregates)
        {
            throw new InvalidOperationException(
                $"{GetType().FullName} asks for the identity map for aggregates axis but does not declare {nameof(SupportsIdentityMapForAggregates)}");
        }

        config.UseIdentityMapForAggregates = true;
        config.SchemaName = axisSchema(config.SchemaName, "idmap");
    }
}
