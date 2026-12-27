using System;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1526: the tag value-type facts of DcbTagLifecycleCompliance. The check itself is EventRegistry's since 3.39;
// the facts run it on the store's own registry type, so a store that narrows or widens the set is held to it.
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// True in a store whose fixture implements <see cref="CreateUnconfiguredEventRegistry" /> and whose registry refuses
    /// a tag type wrapping a value it can't store where the tag type is registered (jasperfx#1526, marten#6331). Gates
    /// the tag value-type facts of <see cref="DcbTagLifecycleCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    /// <remarks>
    /// Defaults to <strong>false</strong>: <see cref="CreateUnconfiguredEventRegistry" /> ships with a throwing default.
    /// A store on JasperFx.Events 3.39 or later gets the refusal from <see cref="EventRegistry" /> itself, so it
    /// implements that one member and flips this.
    /// </remarks>
    public virtual bool SupportsTagValueTypeValidation => false;

    /// <summary>
    /// A new event registry of this store's own kind, as a freshly constructed store's options would hold it, attached
    /// to no store (jasperfx#1526). Marten, Polecat and Fisher: <c>new StoreOptions().EventGraph</c>. The facts register
    /// tag types on it directly, so the store the suite configured is never changed.
    /// </summary>
    /// <remarks>
    /// Carries a throwing default; only facts gated by <see cref="SupportsTagValueTypeValidation" /> call it.
    /// </remarks>
    public virtual EventRegistry CreateUnconfiguredEventRegistry()
        => throw new NotSupportedException(
            $"{GetType().FullName} does not implement CreateUnconfiguredEventRegistry, so it cannot run the tag value-type facts (jasperfx#1526).");
}
