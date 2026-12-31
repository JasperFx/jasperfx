#nullable enable
using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;
using JasperFx.Events.Projections;

namespace JasperFx.Events;


public interface IEventSlice
{
    string TenantId { get; }
    IReadOnlyList<IEvent> Events();
}

public interface IEventSlice<T>: IEventSlice
{
    void AppendEvent<TEvent>(Guid streamId, TEvent @event) where TEvent : notnull;
    void AppendEvent<TEvent>(string streamKey, TEvent @event) where TEvent : notnull;
    void AppendEvent<TEvent>(TEvent @event) where TEvent : notnull;

    /// <summary>
    ///     Publish a side-effect message. It carries the correlation id that every event in this slice
    ///     agrees on. Where they don't agree there is no telling which event the message came from and
    ///     it carries none, so attribute each message yourself with
    ///     <see cref="PublishMessage(object, MessageMetadata)"/> and
    ///     <see cref="MessageMetadata.From(IEvent)"/>.
    /// </summary>
    void PublishMessage(object message);

    /// <summary>
    ///     Publish a side-effect message with per-message metadata. Metadata flows
    ///     through to the configured <see cref="IMessageSink"/> so downstream
    ///     integrations (e.g. Wolverine) can stamp the outgoing envelope with the
    ///     supplied correlation id, causation id, headers, and user name. The
    ///     default implementation drops the metadata and forwards to
    ///     <see cref="PublishMessage(object)"/> so implementations that don't
    ///     track metadata stay binary-compatible.
    /// </summary>
    void PublishMessage(object message, MessageMetadata metadata) => PublishMessage(message);

    /// <summary>
    /// The current snapshot of this projected aggregate
    /// </summary>
    T? Snapshot { get; }

    IEnumerable<IEvent> RaisedEvents();
    IEnumerable<object> PublishedMessages();

    /// <summary>
    ///     Messages enqueued via <see cref="PublishMessage(object, MessageMetadata)"/>,
    ///     paired with their metadata. Defaults to an empty sequence for
    ///     implementations that only support the metadata-less overload.
    /// </summary>
    IEnumerable<(object Message, MessageMetadata Metadata)> PublishedMessagesWithMetadata()
        => [];
}

/// <summary>
///     A grouping of events that will be applied to an aggregate of type TDoc
///     with the identity TId
/// </summary>
/// <typeparam name="TDoc"></typeparam>
/// <typeparam name="TId"></typeparam>
[UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
    Justification = "Class-level: static ctor uses ValueTypeInfo.ForType / UnWrapper to discover strong-typed-id shape on TId. The strong-typed-id type is preserved at the registration boundary (Schema.For<T>() / projection registration on the caller side).")]
[UnconditionalSuppressMessage("Trimming", "IL2087:DynamicallyAccessedMembers",
    Justification = "Class-level: generic type-argument TId flows into ValueTypeInfo.ForType(typeof(TId)). TId preserved by registration.")]
public class EventSlice<TDoc, TId>: IComparer<IEvent>, IEventSlice<TDoc>
{
    private List<IEvent> _events = new();

    private static readonly Action<IEvent, TId> _identitySetter;
    
    static EventSlice()
    {
        if (typeof(TId) == typeof(Guid))
        {
            _identitySetter = (e, id) => e.StreamId = id!.As<Guid>();
        }
        else if (typeof(TId) == typeof(string))
        {
            _identitySetter = (e, id) => e.StreamKey = id!.As<string>();
        }
        else if (typeof(TId).IsSimple() || typeof(TId) == typeof(DateOnly))
        {
            // DateOnly is a raw identity (DocumentIdentity.ValidIdTypes, jasperfx#1453), not a strong-typed
            // wrapper, so it must not reach ValueTypeInfo below (jasperfx#1458)
            // Can't do anything, can't use this for a single stream projection
            _identitySetter = (_, _) => { };
        }
        else
        {
            // ValueTypeInfo
            var valueType = ValueTypeInfo.ForType(typeof(TId));
            if (valueType.SimpleType == typeof(Guid))
            {
                var unwrapper = valueType.UnWrapper<TId, Guid>();
                _identitySetter = (e, id) => e.StreamId = unwrapper(id);
            }
            else if (valueType.SimpleType == typeof(string))
            {
                var unwrapper = valueType.UnWrapper<TId, string>();
                _identitySetter = (e, id) => e.StreamKey = unwrapper(id);
            }
            else
            {
                // Can't do anything, can't use this for a single stream projection
                _identitySetter = (_, _) => { };
            }
        }
    }

    public EventSlice(TId id, string tenantId, IEnumerable<IEvent>? events = null)
    {
        Id = id;
        TenantId = tenantId;
        if (events != null)
        {
            _events.AddRange(events);
        }
    }

    public EventSlice(TId id, IMetadataContext querySession, IEnumerable<IEvent>? events = null): this(id,
        querySession.TenantId, events)
    {
    }

    /// <summary>
    ///     Start the slice from its last <see cref="Compacted{T}" /> marker, if it has one: the marker's snapshot
    ///     becomes <see cref="Snapshot" /> and only the events after the marker are kept.
    /// </summary>
    /// <returns>
    ///     The marker the slice was fast-forwarded to, or null when it has none. jasperfx#1214: a slice that ends
    ///     with its marker has no event left after it, so the caller uses the marker as the last event it hands
    ///     to <c>IProjectionStorage.StoreProjection</c>.
    /// </returns>
    internal IEvent? FastForwardForCompacting()
    {
        var index = _events.FindLastIndex(e => e.Data is Compacted<TDoc>);
        if (index < 0) return null;

        // The same fast-forward as Compacted<T>.MaybeFastForward, which the step-through path uses
        var marker = _events[index];
        Snapshot = ((Compacted<TDoc>)marker.Data).Snapshot;
        _events = _events.GetRange(index + 1, _events.Count - index - 1);

        return marker;
    }

    private readonly StreamActionType? _actionType;

    /// <summary>
    ///     Is this action the start of a new stream or appending
    ///     to an existing stream?
    /// </summary>
    /// <remarks>
    ///     Default's to determining from the version of the first event on
    ///     stream, but can be overridden so that the value works with
    ///     QuickAppend
    /// </remarks>
    public StreamActionType ActionType
    {
        get => _actionType ?? (_events[0].Version == 1 ? StreamActionType.Start : StreamActionType.Append);
        init => _actionType = value;
    }

    /// <summary>
    ///     The aggregate identity
    /// </summary>
    public TId Id { get; }

    public List<IEvent>? RaisedEvents { get; private set; }
    public List<object>? PublishedMessages { get; private set; }

    /// <summary>
    ///     Messages published with metadata via
    ///     <see cref="IEventSlice{T}.PublishMessage(object, MessageMetadata)"/>.
    ///     Kept on a separate list from <see cref="PublishedMessages"/> so the
    ///     existing metadata-less path is undisturbed. Null until the first
    ///     metadata-carrying call.
    /// </summary>
    public List<(object Message, MessageMetadata Metadata)>? PublishedMessagesWithMetadata { get; private set; }

    void IEventSlice<TDoc>.AppendEvent<TEvent>(Guid streamId, TEvent @event)
    {
        RaisedEvents ??= new();
        var e = raisedEvent(@event);
        e.StreamId = streamId;
        RaisedEvents.Add(e);
    }

    void IEventSlice<TDoc>.AppendEvent<TEvent>(string streamKey, TEvent @event)
    {
        RaisedEvents ??= new();
        var e = raisedEvent(@event);
        e.StreamKey = streamKey;
        RaisedEvents.Add(e);
    }

    void IEventSlice<TDoc>.AppendEvent<TEvent>(TEvent @event)
    {
        RaisedEvents ??= new();
        var e = raisedEvent(@event);
        _identitySetter(e, Id);

        RaisedEvents.Add(e);
    }

    // A raised union event is stored as its active case, the same as one appended through BuildEvent.
    [UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
        Justification = "Event<T> is only closed over a runtime type when the raised event is a C# union; its case types are registered event types.")]
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Event<T> is only closed over a runtime type when the raised event is a C# union; its case types are registered event types.")]
    private static IEvent raisedEvent<TEvent>(TEvent @event) where TEvent : notnull
    {
        object boxed = @event;
        var data = UnionTypes.Unwrap(boxed);
        if (ReferenceEquals(data, boxed)) return new Event<TEvent>(@event);

        return typeof(Event<>).CloseAndBuildAs<IEvent>(data, data.GetType());
    }

    void IEventSlice<TDoc>.PublishMessage(object message)
    {
        PublishedMessages ??= new();
        PublishedMessages.Add(message);
    }

    void IEventSlice<TDoc>.PublishMessage(object message, MessageMetadata metadata)
    {
        PublishedMessagesWithMetadata ??= new();
        PublishedMessagesWithMetadata.Add((message, metadata));
    }

    IEnumerable<(object Message, MessageMetadata Metadata)> IEventSlice<TDoc>.PublishedMessagesWithMetadata()
        => PublishedMessagesWithMetadata ?? [];

    /// <summary>
    ///     Publish <see cref="PublishedMessages"/> through the daemon's batch. Every side effect path
    ///     goes through this or its <see cref="IMessageSink"/> twin so that they cannot disagree about
    ///     what a message without metadata of its own carries.
    /// </summary>
    internal async Task PublishMessagesAsync(IProjectionBatch batch)
    {
        var metadata = metadataFromEvents();

        foreach (var message in PublishedMessages ?? [])
        {
            if (metadata is { } agreed)
            {
                await batch.PublishMessageAsync(message, agreed).ConfigureAwait(false);
            }
            else
            {
                await batch.PublishMessageAsync(message, TenantId).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     Publish <see cref="PublishedMessages"/> through an inline projection's message sink.
    /// </summary>
    internal async Task PublishMessagesAsync(IMessageSink sink)
    {
        var metadata = metadataFromEvents();

        foreach (var message in PublishedMessages ?? [])
        {
            if (metadata is { } agreed)
            {
                await sink.PublishAsync(message, agreed).ConfigureAwait(false);
            }
            else
            {
                await sink.PublishAsync(message, TenantId).ConfigureAwait(false);
            }
        }
    }

    // #1101: PublishMessage(message) doesn't say which event the message came from, so the slice can only
    // vouch for what all of its events agree on. Taking the last event's value would be a guess, because a
    // slice can span several flows. Null means there is nothing to say and the caller publishes with the
    // tenant alone, which leaves the id to the bus: under the daemon, that is one id for the whole page.
    // Correlation only, because a causation header would overwrite the handler's own envelope id on the
    // events it appends.
    private MessageMetadata? metadataFromEvents()
    {
        var correlationId = agreedCorrelationId();

        return correlationId == null ? null : new MessageMetadata(TenantId) { CorrelationId = correlationId };
    }

    private string? agreedCorrelationId()
    {
        string? agreed = null;

        foreach (var @event in _events)
        {
            // Null on an appended event is a flow we can't name. A synthetic event was never appended, so
            // its null says nothing about which flow this slice belongs to
            if (@event.Data is ISyntheticEvent) continue;

            var correlationId = @event.CorrelationId;
            if (correlationId == null || (agreed != null && correlationId != agreed)) return null;

            agreed = correlationId;
        }

        return agreed;
    }

    /// <summary>
    ///     The related aggregate document
    /// </summary>
    public TDoc? Snapshot { get; set; }

    public string TenantId { get; }

    IEnumerable<IEvent> IEventSlice<TDoc>.RaisedEvents()
    {
        if (RaisedEvents == null) yield break;

        foreach (var @event in RaisedEvents)
        {
            yield return @event;
        }
    }

    IEnumerable<object> IEventSlice<TDoc>.PublishedMessages()
    {
        return PublishedMessages ?? [];
    }

    public int Count => _events.Count;

    int IComparer<IEvent>.Compare(IEvent? x, IEvent? y)
    {
        return x!.Sequence.CompareTo(y!.Sequence);
    }

    /// <summary>
    ///     All the events in this slice
    /// </summary>
    public IReadOnlyList<IEvent> Events()
    {
        return _events;
    }

    /// <summary>
    ///     Add a single event to this slice
    /// </summary>
    /// <param name="e"></param>
    public void AddEvent(IEvent e)
    {
        _events.Add(e);
    }

    /// <summary>
    ///     Add a grouping of events to this slice
    /// </summary>
    /// <param name="events"></param>
    public void AddEvents(IEnumerable<IEvent> events)
    {
        _events.AddRange(events);
    }

    // marten#6550: a grouping puts events without a sequence first
    internal void PlaceDeletions(IReadOnlyDictionary<Guid, long> places)
    {
        var deletions = new List<(IEvent Event, long Position)>();
        foreach (var @event in _events)
        {
            // marten#6552: and the update of a document that came back, which goes behind its deletion
            if (@event.Data is ProjectionDeleted or IUpdatedEntity && places.TryGetValue(@event.Id, out var position))
                deletions.Add((@event, position));
        }

        if (deletions.Count == 0) return;

        var moved = deletions.Select(x => x.Event).ToHashSet(ReferenceEqualityComparer.Instance);
        _events.RemoveAll(moved.Contains);

        PlaceUpstreamEvents(deletions);
    }

    // marten#6544: in front of the event at its position, the place it would have in a page of that event alone
    internal void PlaceUpstreamEvents(IEnumerable<(IEvent Event, long Position)> placed)
    {
        var all = placed.ToArray();
        _upstreamEventsAtTheEnd += EventRange.Place(_events, all, _placedAt);

        // marten#6552: where those stand, so that what is placed later goes in front of or behind them
        _placedAt ??= new Dictionary<IEvent, long>(ReferenceEqualityComparer.Instance);
        foreach (var (@event, position) in all) _placedAt[@event] = position;
    }

    private Dictionary<IEvent, long>? _placedAt;

    private int _upstreamEventsAtTheEnd;

    // A document's revision and version come from the last event, and a stand-in event has none. What it was inserted
    // behind goes last here.
    internal IReadOnlyList<IEvent> EventsForMetadata()
    {
        if (_upstreamEventsAtTheEnd == 0) return _events;

        var last = _events.FindLastIndex(x => x.Sequence > 0);
        return last < 0 ? _events : [.. _events[..last], .. _events[(last + 1)..], _events[last]];
    }

    /// <summary>
    ///     Iterate through just the event data
    /// </summary>
    /// <returns></returns>
    public IEnumerable<object> AllData()
    {
        foreach (var @event in _events) yield return @event.Data;
    }

    public void FanOut<TSource, TChild>(Func<TSource, IEnumerable<TChild>> fanOutFunc) where TSource : notnull where TChild : notnull
    {
        reorderEvents();
        _events.FanOut(fanOutFunc);
    }

    public void ApplyFanOutRules(IEnumerable<IFanOutRule> rules)
    {
        // Need to do this first before applying the fanout rules
        reorderEvents();

        foreach (var rule in rules) rule.Apply(_events);
    }

    private void reorderEvents()
    {
        // jasperfx#1399: under a Quick append an inline pass runs before the store assigns sequences, so every
        // Sequence is 0 and sorting on it alone leaves the slice in grouping order. Among those, the position the
        // event had in the inline pass breaks the tie, and an event without one (synthetic, added by a custom
        // grouping) sorts first, as it does in the daemon. Once a Sequence is known the tiebreak is a constant,
        // so the stable sort keeps today's insertion order between equal sequences.
        //
        // jasperfx#1521: the de-dup is by reference. It is there so one event routed to this identity twice (two
        // rules, or Identities returning the id twice) folds once, and that is always the same IEvent object. Event<T>
        // equality compares Id, and every fan-out child carries its parent's Id, so de-duping on it dropped all but
        // the first child of each type as soon as a later fan-out reordered the slice.
        var events = _events.Distinct(ReferenceEqualityComparer.Instance).Cast<IEvent>()
            .OrderBy(x => x.Sequence).ThenBy(inlineOrder).ToArray();
        _events.Clear();
        _events.AddRange(events);
    }

    private static long inlineOrder(IEvent e)
    {
        if (e.Sequence != 0) return 0;

        return e is IInlineOrdinal { InlineOrdinal: { } ordinal } ? ordinal : -1;
    }

    public void BuildOperations(
        IEventRegistry eventGraph,
        IProjectionBatch storage, 
        AggregationScope aggregationScope)
    {
        if (RaisedEvents == null) return;

        foreach (var e in RaisedEvents)
        {
            var mapping = eventGraph.EventMappingFor(e.EventType);
            e.DotNetTypeName = mapping.DotNetTypeName;
            e.EventTypeName = mapping.EventTypeName;
            e.TenantId = TenantId;
            e.Timestamp = eventGraph.TimeProvider.GetUtcNow();
            // Dont assign e.Id so StreamAction.Append can auto assign a CombGuid
        }

        if (eventGraph.StreamIdentity == StreamIdentity.AsGuid)
        {
            var groups = RaisedEvents
                .GroupBy(x => x.StreamId);

            foreach (var group in groups)
            {
                var action = StreamAction.Append(group.Key, group.ToArray());
                appendRaisedEvents(action, storage, aggregationScope,
                    group.Key == _events.FirstOrDefault()?.StreamId);
            }
        }
        else
        {
            var groups = RaisedEvents
                .GroupBy(x => x.StreamKey);

            foreach (var group in groups)
            {
                var action = StreamAction.Append(group.Key, group.ToArray());
                appendRaisedEvents(action, storage, aggregationScope,
                    group.Key == _events.FirstOrDefault()?.StreamKey);
            }
        }
    }

    private void appendRaisedEvents(StreamAction action, IProjectionBatch storage,
        AggregationScope aggregationScope, bool isOwnStream)
    {
        action.TenantId = TenantId;

        // A slice that starts a stream holds that stream from its first event, so _events.Count is that
        // stream's version. It says nothing about any other stream a projection raises events to, and
        // those are left to the store to number
        if (isOwnStream && aggregationScope == AggregationScope.SingleStream && ActionType == StreamActionType.Start)
        {
            var version = _events.Count;
            action.ExpectedVersionOnServer = version;

            foreach (var @event in action.Events)
            {
                @event.Version = ++version;
                storage.QuickAppendEventWithVersion(action, @event);
            }

            action.Version = version;

            storage.UpdateStreamVersion(action);
        }
        else
        {
            storage.QuickAppendEvents(action);
        }
    }

    /// <summary>
    /// Replace the supplied event within the slice with the new event data
    /// but with a copy of the original event's metadata. This is meant for
    /// event enrichment within the execution of projections 
    /// </summary>
    /// <param name="event"></param>
    /// <param name="data"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public IEvent ReplaceEvent<T>(IEvent @event, T data)
    {
        var index = _events.IndexOf(@event);
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(@event), "Cannot find this event within the slice");

        var copy = @event.CloneEventWithNewData(data);
        _events[index] = copy;

        return copy;
    }
    
    /// <summary>
    /// Replace the supplied event within the slice with the new event data
    /// but with a copy of the original event's metadata. This is meant for
    /// event enrichment within the execution of projections 
    /// </summary>
    /// <param name="event"></param>
    /// <param name="data"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public IEvent ReplaceEvent<T>(int index, T data)
    {
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));

        var @event = _events[index];

        var copy = @event.CloneEventWithNewData(data);
        _events[index] = copy;

        return copy;
    }

    /// <summary>
    /// Add a reference to the entity of type T to this EventSlice
    /// </summary>
    /// <param name="entity"></param>
    /// <typeparam name="T"></typeparam>
    public void Reference<T>(T entity)
    {
        _events.Insert(placeForReference(), Event.For(new References<T>(entity)));
    }

    // The event that is being enriched at the moment, when that is known
    internal IEvent? EnrichedEvent { get; set; }

    // References go last, so that the projection has a document to put them in. In a composite, the deletion of a
    // document of an earlier stage can stand among the events of the slice (marten#6544), and what was made before it may
    // be gone after it. There a reference belongs to what comes before the deletion that follows its event.
    private int placeForReference()
    {
        var firstStored = _events.FindIndex(x => x.Sequence > 0);
        if (firstStored < 0) return _events.Count;

        // Deletions in front of all stored events are those of a whole page, and nothing was made before them
        var source = EnrichedEvent == null ? -1 : _events.IndexOf(EnrichedEvent);
        if (source >= 0)
        {
            var next = _events.FindIndex(source + 1, x => x.Data is ProjectionDeleted);
            return next > firstStored ? next : _events.Count;
        }

        var index = _events.Count;
        while (index > firstStored + 1 && _events[index - 1].Data is ProjectionDeleted) index--;
        return index;
    }

    public ActionType ResultingAction { get; private set; } = Daemon.ActionType.Nothing;

    public void RecordAction(ActionType action)
    {
        ResultingAction = action;
    }
}

