namespace JasperFx.Events.ComplianceTests;

// jasperfx#1529: the gate of the union event facts in EventAppendCompliance. Declared on every target framework; the
// facts compile only on .NET 11, where C# unions exist.
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// True in a store that appends a C# union as its active case and folds an <c>Apply</c> over the union, live and
    /// inline (jasperfx#1529). Gates the union facts of
    /// <see cref="EventAppendCompliance{TFixture,TOperations,TQuerySession}" />. Default false.
    /// </summary>
    /// <remarks>
    /// The facts exist only on .NET 11 (<c>NET11_0_OR_GREATER</c>). The shared <see cref="EventRegistry.BuildEvent" />
    /// unwraps a union and <see cref="EventRegistry.AddEventType" /> registers its cases, so a store whose
    /// <c>BuildEvent</c> ends in the base gets this for free; one that overrides <c>BuildEvent</c> has to unwrap with
    /// <see cref="UnionTypes.Unwrap" /> itself.
    /// </remarks>
    public virtual bool SupportsUnionTypes => false;
}
