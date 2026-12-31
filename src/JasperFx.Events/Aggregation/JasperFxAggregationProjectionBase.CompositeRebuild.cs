using System.CodeDom.Compiler;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.Core.Reflection;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Definitions;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Aggregation;

// jasperfx#1573: this projection as a member of a composite that is rebuilt by identity
[UnconditionalSuppressMessage("Trimming", "IL2070:DynamicallyAccessedMembers",
    Justification = "Reads the signatures of the projection's and the aggregate's own handler methods, which registration preserves. A method that was trimmed can't be called either.")]
[UnconditionalSuppressMessage("Trimming", "IL2075:DynamicallyAccessedMembers",
    Justification = "Reads the signatures of the projection's and the aggregate's own handler methods, which registration preserves. A method that was trimmed can't be called either.")]
public abstract partial class JasperFxAggregationProjectionBase<TDoc, TId, TOperations, TQuerySession>
    : ICompositeMember<TOperations, TQuerySession>
{
    private static readonly HashSet<string> _handlerNames = new(StringComparer.Ordinal)
        { "Apply", "Create", "ShouldDelete", "Evolve", "EvolveAsync", "DetermineAction", "DetermineActionAsync" };

    Type ICompositeMember.DocumentType => typeof(TDoc);

    IReadOnlyList<Type> ICompositeMember.OutputTypes { get; } =
        [typeof(Updated<TDoc>), typeof(ProjectionDeleted<TDoc, TId>)];

    CompositeMemberSources ICompositeMember.SourcesInComposite => sourcesInComposite;

    internal virtual CompositeMemberSources sourcesInComposite => CompositeMemberSources.Stored(IdentitySources);

    string? ICompositeMember.TakesOutputOf(ICompositeMember other)
        => other.OutputTypes.Select(describeOutputUse).FirstOrDefault(x => x != null);

    Type ICompositeMember.DeletionType => typeof(ProjectionDeleted<TDoc, TId>);

    bool ICompositeMember.TakesDocumentsOf(ICompositeMember other)
        => other.OutputTypes.Any(x => x != other.DeletionType && describeOutputUse(x) != null);

    bool ICompositeMember.TakesDeletionsOf(ICompositeMember other) => describeOutputUse(other.DeletionType) != null;

    bool ICompositeMember.GroupsByItself => describeCustomGrouping() != null;

    string? ICompositeMember.CanLoadDocuments()
    {
        if (describeCustomGrouping() is { } grouping) return grouping;

        foreach (var name in (string[])[nameof(EnrichEventsAsync), nameof(EvolveAsync), nameof(DetermineActionAsync)])
        {
            if (isWrittenByHand(name)) return $"it overrides {name}()";
        }

        foreach (var type in (Type[])[GetType(), typeof(TDoc)])
        {
            var handler = type
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
                            BindingFlags.FlattenHierarchy)
                .FirstOrDefault(x => _handlerNames.Contains(x.Name) && x.DeclaringType != null &&
                                     !ProjectionDefinition.IsFrameworkAssembly(x.DeclaringType.Assembly) &&
                                     !x.IsDefined(typeof(GeneratedCodeAttribute), false) &&
                                     x.GetParameters().Any(p => givesDocuments(p.ParameterType)));
            if (handler != null) return $"its {handler.Name}() is given a session";
        }

        // Whatever it was given may well open a session of its own
        if (GetType().GetConstructors().Any(x => x.GetParameters().Any(p => !isPlainValue(p.ParameterType))))
        {
            return "its constructor takes services";
        }

        return null;
    }

    // What takes one of the documents a composite hands on, by the types of the grouping rules. A single-stream
    // projection only ever groups by stream, and those events are in none.
    internal virtual string? describeOutputUse(Type output) => null;

    // Code that is given a session to group with
    internal virtual string? describeCustomGrouping() => null;

    // The source generator writes EvolveAsync() and DetermineActionAsync() for conventional handlers, whose own
    // parameters say what they are given
    private bool isWrittenByHand(string name)
        => GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Any(x => x.Name == name && x.DeclaringType != null &&
                      !ProjectionDefinition.IsFrameworkAssembly(x.DeclaringType.Assembly) &&
                      !x.IsDefined(typeof(GeneratedCodeAttribute), false));

    // A setting, such as a number or a name
    private static bool isPlainValue(Type parameter)
        => parameter == typeof(string) || parameter.IsEnum ||
           parameter.IsValueType && parameter.Assembly == typeof(object).Assembly;

    private static bool givesDocuments(Type parameter)
        => parameter == typeof(TQuerySession) || parameter == typeof(TOperations) ||
           parameter != typeof(object) && parameter.IsAssignableFrom(typeof(TOperations)) &&
           !parameter.IsAssignableFrom(typeof(TDoc));

    ICompositeMemberRebuild<TOperations, TQuerySession> ICompositeMember<TOperations, TQuerySession>.BuildRebuild(
        IEventStore<TOperations, TQuerySession> store, IEventDatabase database, ILogger logger)
        => new RebuildByIdentityReplayExecutor<TDoc, TId, TOperations, TQuerySession>(store, database, this)
        {
            Logger = logger
        };

    /// <summary>
    /// The stored event types that can make a document of this projection, or none for all of them.
    /// </summary>
    internal IReadOnlyList<Type> OwnStoredEventTypes()
    {
        var types = AllEventTypes.Where(x => !UpstreamTypes.Is(x)).ToArray();

        // An event is stored under its own type, not under a base class or an interface of it
        return types.Any(x => x.IsAbstract || x.IsInterface) ? [] : types;
    }

    IReadOnlyList<Type> ICompositeMember.OwnEventTypes => OwnStoredEventTypes();

    internal void SetVersion(TDoc aggregate, IEvent @event) => _versioning.TrySetVersion(aggregate, @event);

    /// <summary>
    /// jasperfx#1573: where a document came to be and went, as a running shard with pages of one event would have it.
    /// </summary>
    /// <param name="ExistsSince">Null when it doesn't exist after the last event</param>
    /// <param name="DeletedAt">Where it was deleted last, or null when it never was</param>
    internal readonly record struct DocumentLife(long? ExistsSince, long? DeletedAt)
    {
        /// <summary>What the walk ended with. It has no identity, no version and no metadata yet.</summary>
        public TDoc? Document { get; init; }
    }

    // The snapshot and the data of the events are changed by this, so nothing else may use them.
    //
    // A document of an earlier stage that was deleted had been handed over before, in a state that nobody knows any more.
    // So a document that this projection makes from it existed as well, although nothing here created it.
    internal Task<DocumentLife> FindLifeAsync(TQuerySession session, TId id,
        IIdentitySetter<TDoc, TId> identitySetter, TDoc? snapshot, long position,
        IEnumerable<(IEvent Event, long Position)> events, IReadOnlySet<Type> deletionsOfItsDocuments,
        CancellationToken token)
        => FindLifeAsync(this, session, id, identitySetter, snapshot, position, events,
            x => deletionsOfItsDocuments.Contains(x.EventType), token);

    internal static async Task<DocumentLife> FindLifeAsync(
        IAggregationProjection<TDoc, TId, TOperations, TQuerySession> projection, TQuerySession session, TId id,
        IIdentitySetter<TDoc, TId> identitySetter, TDoc? snapshot, long position,
        IEnumerable<(IEvent Event, long Position)> events, Func<IEvent, bool> deletesItsDocument,
        CancellationToken token)
    {
        var life = new DocumentLife(snapshot == null ? null : position, null);
        var went = false;

        // One event may stand for several here: those that a fan-out made of it, and the documents of earlier stages that
        // it changed. All of them were in one page, and a document that went and came back within a page never went.
        foreach (var page in events.GroupBy(x => x.Position))
        {
            var at = page.Key;
            foreach (var (@event, _) in page)
            {
                // An enrichment puts its references behind the events. The document they were for is gone.
                if (went && snapshot == null && @event.Data is ISyntheticEvent and not IUpdatedEntity and not ProjectionDeleted)
                {
                    continue;
                }

                var existed = snapshot != null;
                ActionType action;
                if (projection.MatchesAnyDeleteType([@event]))
                {
                    action = ActionType.Delete;
                }
                else
                {
                    (snapshot, action) = await projection.DetermineActionAsync(session, snapshot, id, identitySetter,
                        [@event], token).ConfigureAwait(false);
                }

                if (action is ActionType.Delete or ActionType.HardDelete) snapshot = default;
                went = snapshot == null && (went || existed);
            }

            if (snapshot == null)
            {
                if (life.ExistsSince != null || page.Any(x => deletesItsDocument(x.Event)))
                {
                    life = new DocumentLife(null, at);
                }
            }
            else if (life.ExistsSince == null)
            {
                life = life with { ExistsSince = at };
            }
        }

        return life with { Document = snapshot };
    }
}
