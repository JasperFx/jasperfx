using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace JasperFx.Events.Aggregation;

public abstract partial class JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession> where TOperations : TQuerySession, IStorageOperations where TDoc : notnull where TId : notnull
{
    private Func<TDoc?, TId, TQuerySession, IReadOnlyList<IEvent>, CancellationToken, ValueTask<TDoc?>> _evolve;
    private Func<TQuerySession, TDoc?, TId, IIdentitySetter<TDoc, TId>, IReadOnlyList<IEvent>, CancellationToken,
        ValueTask<(TDoc?, ActionType)>> _buildAction;
    
    private async ValueTask<TDoc?> evolveDefaultAsync(TDoc? snapshot, TId id, TQuerySession session,
        IReadOnlyList<IEvent> events, CancellationToken cancellation)
    {
        foreach (var @event in events)
        {
            try
            {
                snapshot = await EvolveAsync(snapshot, id, session, @event, cancellation);
            }
            catch (Exception e)
            {
                // Should the exception be passed up for potential
                // retries?
                if (ProjectionExceptions.IsExceptionTransient(e))
                {
                    throw;
                }

                throw new ApplyEventException(@event, e, typeof(TDoc));
            }
        }

        return snapshot;
    }
    
    private ValueTask<TDoc?> evolveDefault(TDoc? snapshot, TId id, TQuerySession session,
        IReadOnlyList<IEvent> events, CancellationToken cancellation)
    {
        foreach (var @event in events)
        {
            try
            {
                snapshot = Evolve(snapshot, id, @event);
            }
            catch (Exception e)
            {
                // Should the exception be passed up for potential
                // retries?
                if (ProjectionExceptions.IsExceptionTransient(e))
                {
                    throw;
                }

                throw new ApplyEventException(@event, e, typeof(TDoc));
            }
        }
        
        return new ValueTask<TDoc?>(snapshot);
    }

    /// <summary>
    /// Override this method to apply workflow mechanics to your aggregate with
    /// a purely synchronous method that does not require any additional data
    /// lookup.
    ///
    /// It is valid to override this method or ApplyAsync, but not both!
    /// </summary>
    /// <param name="snapshot"></param>
    /// <param name="identity"></param>
    /// <param name="events"></param>
    /// <returns></returns>
    [JasperFxIgnore]
    public virtual (TDoc?, ActionType) DetermineAction(TDoc? snapshot, TId identity, IReadOnlyList<IEvent> events)
    {
        throw new NotImplementedException("Did you forget to implement this?");
    }
    
    /// <summary>
    /// Override this method if your projection requires complex workflow like deleting or "un-deleting" projected documents
    /// *and* you require asynchronous data access code as part of the workflow. 
    /// </summary>
    /// <param name="session"></param>
    /// <param name="snapshot"></param>
    /// <param name="identity"></param>
    /// <param name="identitySetter"></param>
    /// <param name="events"></param>
    /// <param name="cancellation"></param>
    /// <returns></returns>
    [JasperFxIgnore]
    public virtual ValueTask<(TDoc?, ActionType)> DetermineActionAsync(TQuerySession session,
        TDoc? snapshot,
        TId identity,
        IIdentitySetter<TDoc, TId> identitySetter,
        IReadOnlyList<IEvent> events,
        CancellationToken cancellation)
    {
        return _buildAction(session, snapshot, identity, identitySetter, events, cancellation);
    }

    private async ValueTask<(TDoc?, ActionType)> buildActionAsync(TQuerySession session, TDoc? snapshot, TId identity, IIdentitySetter<TDoc, TId> identitySetter,
        IReadOnlyList<IEvent> events, CancellationToken cancellation)
    {
        // Does the aggregate already exist before the events are applied?
        var exists = snapshot != null;

        // jasperfx#1536: a DeleteEvent<T>() event drops the document AT THAT EVENT, and whatever follows it in
        // the batch folds from nothing — exactly the generated DetermineAction's semantics, where the delete arm
        // nulls the snapshot and the fold goes on. This used to check the whole batch for a delete type up front
        // and return Delete, ignoring any later event that created the document again, so the explicit
        // Evolve / EvolveAsync form gave a different answer depending on where a batch happened to end.
        var lastDelete = indexOfLastDeleteEvent(events);
        if (lastDelete >= 0)
        {
            // Nothing ahead of the last delete can change the outcome, so it is not folded, and the delete
            // event itself is never handed to Evolve: both exactly as before.
            var recreating = eventsThatCanRecreate(events, lastDelete);
            if (recreating != null)
            {
                var recreated = await _evolve(default, identity, session, recreating, cancellation);
                if (recreated != null) return (recreated, ActionType.Store);
            }

            // The delete stands. Unchanged from before #1536, including handing back the snapshot the batch
            // started from, which is what an inline side effect sees for the deleted document.
            return exists ? (snapshot, ActionType.Delete) : (snapshot, ActionType.Nothing);
        }

        snapshot = await _evolve(snapshot, identity, session, events, cancellation);

        if (snapshot == null)
        {
            return exists ? (snapshot, ActionType.Delete) : (snapshot, ActionType.Nothing);
        }

        return (snapshot, ActionType.Store);
    }

    // The position of the last event whose type was registered with DeleteEvent<T>(), or -1. Matches on the
    // exact event type, as MatchesAnyDeleteType always has.
    private int indexOfLastDeleteEvent(IReadOnlyList<IEvent> events)
    {
        if (DeleteEvents.Count == 0) return -1;

        for (var i = events.Count - 1; i >= 0; i--)
        {
            if (DeleteEvents.Contains(events[i].EventType)) return i;
        }

        return -1;
    }

    // The events after the last delete, or null when none of them could bring the document back. An Archived
    // marker on its own cannot: "delete, then archive the stream" in one save is idiomatic, a conventional
    // projection has no arm for Archived, and an explicit Evolve written as `snapshot ??= new ...` would
    // otherwise recreate an empty document from the marker where it used to delete.
    private static IReadOnlyList<IEvent>? eventsThatCanRecreate(IReadOnlyList<IEvent> events, int lastDelete)
    {
        var anythingButArchived = false;
        for (var i = lastDelete + 1; i < events.Count; i++)
        {
            if (events[i] is IEvent<Archived>) continue;

            anythingButArchived = true;
            break;
        }

        if (!anythingButArchived) return null;

        var remaining = new IEvent[events.Count - lastDelete - 1];
        for (var i = 0; i < remaining.Length; i++)
        {
            remaining[i] = events[lastDelete + 1 + i];
        }

        return remaining;
    }

    /// <summary>
    /// Override this method to write explicit logic for this aggregation to evolve or create a snapshot
    /// based on a single event at a time.  
    /// Returning <c>null</c> when the document previously existed will cause the document to be deleted.
    /// </summary>
    /// <param name="snapshot">The current snapshot, if it exists</param>
    /// <param name="id">The aggregate identifier</param>
    /// <param name="session">The current query session</param>
    /// <param name="e">The event to apply</param>
    /// <param name="cancellation">Cancellation token</param>
    /// <returns>
    ///     The evolved snapshot, a new snapshot, or <c>null</c>.  
    ///     Returning <c>null</c> when the document previously existed deletes the document,  
    ///     returning <c>null</c> when no document existed does nothing.
    /// </returns>
    [JasperFxIgnore]
    public virtual ValueTask<TDoc?> EvolveAsync(TDoc? snapshot, TId id, TQuerySession session, IEvent e,
        CancellationToken cancellation)
    {
        // Backstop: AssembleAndAssertValidity should have either accepted a user override of
        // EvolveAsync / DetermineAction* / Evolve, found a source-generated dispatcher on a
        // partial projection class, or thrown at registration. If we reach this base body,
        // the fail-fast was bypassed (e.g. the projection was constructed and used outside
        // the registration flow).
        // One message, composed in one place (jasperfx#887): this used to carry its own copy of the
        // paragraph, so the marker-aware half would have had to be written twice and drift once.
        throw new InvalidOperationException(MissingDispatcherMessage());
    }

    /// <summary>
    ///     Override this method to write explicit logic for this aggregation to evolve or create a snapshot
    ///     based on a single event at a time using only synchronous code.  
    ///     Returning <c>null</c> when the document previously existed will cause the document to be deleted.
    /// </summary>
    /// <param name="snapshot">The current snapshot, if it exists</param>
    /// <param name="id">The aggregate identifier</param>
    /// <param name="e">The event to apply</param>
    /// <returns>
    ///     The evolved snapshot, a new snapshot, or <c>null</c>.  
    ///     Returning <c>null</c> when the document previously existed deletes the document,  
    ///     returning <c>null</c> when no document existed does nothing.
    /// </returns>
    [JasperFxIgnore]
    public virtual TDoc? Evolve(TDoc? snapshot, TId id, IEvent e)
    {
        throw new NotImplementedException("Did you forget to implement this?");
    }
}
