using System;
using System.Threading.Tasks;

namespace JasperFx.Events.ComplianceTests;

// jasperfx#1472: the capability flags and seams of the new event suites (EventAppendCompliance,
// StreamIdentityGuardCompliance, EventTypeMappingCompliance, AggregationConventionCompliance and
// ProjectionValidationCompliance). Kept in their own file so the workstreams adding suites in parallel do not edit
// one member list.
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// True in a store whose registrar implements <see cref="IComplianceStoreRegistrar.MapEventType" />, so an event
    /// type can be stored under a name other than the one derived from its CLR type (Marten's
    /// <c>Events.MapEventType&lt;T&gt;(name)</c>). Gates the alias facts of
    /// <see cref="EventTypeMappingCompliance{TFixture,TOperations,TQuerySession}" />.
    /// </summary>
    public virtual bool SupportsEventTypeAliases => false;

    /// <summary>
    /// True when <see cref="MakeEventTypeUnknownAsync" /> can rewrite a stored event so that no type the store knows
    /// matches it. Gates the unknown event type fact of
    /// <see cref="EventTypeMappingCompliance{TFixture,TOperations,TQuerySession}" />, which pins
    /// <see cref="ComplianceExceptionKind.UnknownEventType" />.
    /// </summary>
    public virtual bool SupportsUnknownEventTypes => false;

    /// <summary>
    /// Rewrite the stored event with this sequence so that its event type name and any stored CLR type name match
    /// nothing the store can resolve, as a deployment that removed an event class would leave it. Only called when
    /// <see cref="SupportsUnknownEventTypes" /> is true.
    /// </summary>
    public virtual Task MakeEventTypeUnknownAsync(long sequence)
        => throw new NotSupportedException($"{GetType().Name} cannot make a stored event's type unknown.");

    /// <summary>
    /// True in a store that can mark stored events as skipped, so its aggregate reads leave them out, and that
    /// implements <see cref="MarkEventsAsSkippedAsync" /> and honours <see cref="ComplianceStoreConfig.EnableEventSkipping" />.
    /// Gates <see cref="EventSkippingCompliance{TFixture,TOperations,TQuerySession}" />. Default false: a
    /// declare-then-implement capability, Marten's today (<c>IMartenDatabase.MarkEventsAsSkipped</c>).
    /// </summary>
    public virtual bool SupportsEventSkipping => false;

    /// <summary>
    /// Mark the stored events with these sequences as skipped, in the store's default database. Only called when
    /// <see cref="SupportsEventSkipping" /> is true.
    /// </summary>
    public virtual Task MarkEventsAsSkippedAsync(long[] sequences)
        => throw new NotSupportedException($"{GetType().Name} cannot mark stored events as skipped.");
}
