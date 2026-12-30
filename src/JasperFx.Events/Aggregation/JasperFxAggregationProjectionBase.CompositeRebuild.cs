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

    // jasperfx#1573: where a document came to be and went, one event at a time as a running shard with pages of one
    // event would have it. Null when the events never made a document: then no stage was ever told of it.
    internal async Task<long?> FindDeletionAsync(TQuerySession session, TId id, IIdentitySetter<TDoc, TId> identitySetter,
        IEnumerable<(IEvent Event, long Position)> events, CancellationToken token)
    {
        TDoc? snapshot = default;
        long? deletedAt = null;
        foreach (var (@event, position) in events)
        {
            var existed = snapshot != null;

            ActionType action;
            if (DeleteEvents.Contains(@event.EventType))
            {
                action = ActionType.Delete;
            }
            else
            {
                (snapshot, action) = await DetermineActionAsync(session, snapshot, id, identitySetter, [@event], token)
                    .ConfigureAwait(false);
            }

            if (action is ActionType.Delete or ActionType.HardDelete) snapshot = default;
            if (existed && snapshot == null) deletedAt = position;
        }

        return deletedAt;
    }
}
