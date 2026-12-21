namespace JasperFx.Events.ComplianceTests;

// jasperfx#1472, the DCB half: capability flags for DcbTagLifecycleCompliance, DcbConjoinedTenancyCompliance and the
// batched tag reads added to DcbTagQueryAndConsistencyCompliance. Every flag here defaults to false because the
// members it guards are seam members with throwing defaults: implement them, then flip the flag.
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// True in a store whose <see cref="CreateBatch" /> adapter implements the batched tag reads on
    /// <see cref="IComplianceBatch" />, <c>QueryByTags</c> and <c>AggregateByTags&lt;T&gt;</c> (jasperfx#1472). Gates the
    /// batched tag read facts of <see cref="DcbTagQueryAndConsistencyCompliance{TFixture,TOperations,TQuerySession}" />
    /// and <see cref="DcbConjoinedTenancyCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: both members are default interface members that throw. Each store's
    /// batched query already has them under the same names (Marten's <c>batch.Events.QueryByTags</c>), so the adapter
    /// forwards two calls.
    /// </remarks>
    public virtual bool SupportsBatchedTagQueries => false;

    /// <summary>
    /// True in a store whose registrar implements
    /// <see cref="IComplianceStoreRegistrar.RegisterTagType{TTag,TInner}" />, the trim and AOT safe registration with an
    /// explicit unwrapper (jasperfx#1472). Gates the explicit registration fact of
    /// <see cref="DcbTagLifecycleCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: the registrar member ships with a throwing default. It is one forward to the
    /// store's own <c>Events.RegisterTagType&lt;TTag, TInner&gt;(unwrapper, tableSuffix)</c>, which every store has
    /// because it is <see cref="EventRegistry.RegisterTagType{TTag,TInner}" />.
    /// </remarks>
    public virtual bool SupportsExplicitTagTypeRegistration => false;

    /// <summary>
    /// False in a store whose session does not implement <see cref="IEventStoreOperations.CompactStreamAsync{T}(System.Guid, System.Action{Protected.StreamCompactingRequest{T}})" />
    /// (it ships with a throwing default). Gates the compaction fact of
    /// <see cref="DcbTagLifecycleCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>true</strong>, like <see cref="SupportsStreamArchiving" />: compaction is part of the baseline
    /// contract every product implements, and <see cref="StreamCompactingCompliance{TFixture,TOperations,TQuerySession}" />
    /// is ungated. The in-memory reference store is the store that sets it false.
    /// </remarks>
    public virtual bool SupportsStreamCompacting => true;
}
