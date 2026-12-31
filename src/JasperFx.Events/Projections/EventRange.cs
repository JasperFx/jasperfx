using System.Diagnostics;
using JasperFx.Events.Daemon;
using JasperFx.Events.Grouping;

namespace JasperFx.Events.Projections;

public enum BatchBehavior
{
    Composite,
    Individual
}

/// <summary>
///     Used to specify then track a range of events by sequence number
///     within the asynchronous projections
/// </summary>
public class EventRange
{
#pragma warning disable CS8618 // Non-nullable field must contain a non-null value when exiting constructor. Consider adding the 'required' modifier or declaring as nullable.
    public EventRange(ShardName name, long floor, long ceiling, ISubscriptionAgent agent)
    {
        ShardName = name;
        SequenceFloor = floor;
        SequenceCeiling = ceiling;
        Agent = agent;
    }
    
    public EventRange(ISubscriptionAgent agent, long floor, long ceiling)
    {
        ShardName = agent.Name;
        Agent = agent;
        SequenceFloor = floor;
        SequenceCeiling = ceiling;
    }

    public EventRange(ISubscriptionAgent agent, long ceiling)
    {
        ShardName = agent.Name;
        Agent = agent;
        SequenceCeiling = ceiling;
    }
    
    public EventRange(ShardName shardName, long ceiling)
    {
        ShardName = shardName;
        SequenceCeiling = ceiling;
    }
#pragma warning restore CS8618

    public BatchBehavior BatchBehavior { get; set; } = BatchBehavior.Individual;

    /// <summary>
    /// jasperfx#1321: does the batch built for this range move the shard's progression to
    /// <see cref="SequenceCeiling" />? True except for a page of a rebuild by identity, whose events are some
    /// identities' whole history rather than a stretch of the sequence. A store that answers
    /// <see cref="IEventStore.SupportsRebuildByIdentity" /> writes no progression for a range where this is false.
    /// </summary>
    /// <remarks>
    /// Such a range always has its <see cref="Events" />: those of the page's identities, each once, or an empty list
    /// when they have none. A store can read them without checking for null.
    /// </remarks>
    public bool WritesProgression { get; init; } = true;

    /// <summary>
    /// jasperfx#1573: set while a composite is rebuilt by identity, for a page of a member that may only read documents
    /// that are finished. A store calls it with the type of every document that the sessions of the batch built for this
    /// range load or query, before they do. It throws when the documents of that type aren't there yet.
    /// </summary>
    public Action<Type>? ReadGuard { get; init; }

    /// <summary>
    /// jasperfx#1572: the storage generation the shard's agent read when it started, 0 for a store without projection
    /// copies and for a shard of a copy. A store with <see cref="IEventStore.SupportsProjectionSwitchovers" /> commits the
    /// batch built for this range only when the shard's progression is still at <see cref="SequenceFloor" /> AND its
    /// generation is still this one. The floor is not enough: a switch happens at exactly the live position, so an
    /// agent that missed it finds the position it expects, and has aggregates in its cache that were folded before it.
    /// </summary>
    public long StorageGeneration => Agent?.StorageGeneration ?? 0;

    /// <summary>
    /// When running a projection as a composite, you need to create clean
    /// clones of the initial EventRange
    /// </summary>
    /// <param name="leafName">ShardName of the projection about to be executed with this range</param>
    /// <returns></returns>
    public EventRange CloneForExecutionLeaf(ShardName leafName)
    {
        return new EventRange(leafName, SequenceFloor, SequenceCeiling, Agent)
        {
            Events = Events,
            BatchBehavior = BatchBehavior,
            ActiveBatch = ActiveBatch,
            Upstream = Upstream,
            BriefDeletions = BriefDeletions,
            DeletionPlaces = DeletionPlaces,
            WritesProgression = WritesProgression,
            Repair = Repair
        };
    }
    
    /// <summary>
    ///     Identifies the projection shard consuming this event range
    /// </summary>
    public ShardName ShardName { get; }

    /// <summary>
    ///     The non-inclusive lower bound of the event sequence numbers
    ///     in this range
    /// </summary>
    public long SequenceFloor { get; }

    /// <summary>
    ///     The inclusive upper bound of the event sequence numbers in this range
    /// </summary>
    public long SequenceCeiling { get; }

    /// <summary>
    ///     The actual events fetched for this range and the base filters of the projection
    ///     shard
    /// </summary>
    public List<IEvent> Events { get; set; }

    /// <summary>
    ///     The actual number of events in this range
    /// </summary>
    public int Size => Events?.Count ?? (int)(SequenceCeiling - SequenceFloor);

    public ISubscriptionAgent Agent { get; }

    public IEventSlicer Slicer { get; private set; } = new NulloEventSlicer();
    
    /// <summary>
    /// For composite projections, this would be the active projection batch
    /// </summary>
    public IProjectionBatch? ActiveBatch { get; set; }

    public async ValueTask SliceAsync(IEventSlicer slicer)
    {
        var groups = await slicer.SliceAsync(this);
        _groups.Clear();
        _groups.AddRange(groups);
        Slicer = slicer;
    }

    private readonly List<object> _groups = new();


    public IReadOnlyList<object> Groups => _groups;

    protected bool Equals(EventRange other)
    {
        return Equals(ShardName, other.ShardName) && SequenceFloor == other.SequenceFloor &&
               SequenceCeiling == other.SequenceCeiling;
    }

    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(null, obj))
        {
            return false;
        }

        if (ReferenceEquals(this, obj))
        {
            return true;
        }

        if (obj.GetType() != GetType())
        {
            return false;
        }

        return Equals((EventRange)obj);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            var hashCode = ShardName != null ? ShardName.GetHashCode() : 0;
            hashCode = (hashCode * 397) ^ SequenceFloor.GetHashCode();
            hashCode = (hashCode * 397) ^ SequenceCeiling.GetHashCode();
            return hashCode;
        }
    }

    public override string ToString()
    {
        return $"Event range of '{ShardName}', {SequenceFloor} to {SequenceCeiling}";
    }

    public async ValueTask SkipEventSequence(long eventSequence)
    {
        var events = Events.ToList();
        events.RemoveAll(e => e.Sequence == eventSequence);
        Events = events;
        
        Agent.MarkSkipped(eventSequence);

        await SliceAsync(Slicer);
    }

    private readonly List<ICanWrapEvent> _updates = new();

    // The identity of the document behind each of the recorded actions, in the same order
    internal List<object> RecordedIdentities { get; } = new();

    public IReadOnlyList<IUpdatedEntity> Updates => _updates.OfType<IUpdatedEntity>().ToList();

    public IReadOnlyList<ICanWrapEvent> AllRecordedActions() => _updates;

    public void MarkSliceAction<TDoc, TId>(string tenantId, EventSlice<TDoc, TId> slice)
    {
        if (slice.Snapshot != null)
        {
            _updates.Add(new Updated<TDoc>(tenantId, slice.Snapshot, slice.ResultingAction));
            RecordedIdentities.Add(slice.Id!);
        }
        else if (slice.ResultingAction == ActionType.Delete || slice.ResultingAction == ActionType.HardDelete)
        {
            _updates.Add(new ProjectionDeleted<TDoc, TId>(slice.Id, tenantId));
            RecordedIdentities.Add(slice.Id!);
        }
        else
        {
            Debug.WriteLine("What?");
        }
        
        
    }

    internal List<ISubscriptionExecution> Upstream { get; set; } = [];

    // marten#6544: the deletions of documents that came and went within this page, of the stages before
    internal IReadOnlyList<Composite.BriefDeletion> BriefDeletions { get; set; } = [];

    // marten#6544: the documents of this member that came and went, when a later stage takes their deletions
    internal List<Composite.BriefDocument> BriefDocuments { get; } = [];
    internal bool TellsOfBriefDocuments { get; set; }

    // marten#6550: where the event stands that deleted a stored document, for the deletions that earlier stages handed on,
    // by the id of the event that tells of it. One that isn't in here stays in front of the page.
    internal IReadOnlyDictionary<Guid, long> DeletionPlaces { get; set; } = new Dictionary<Guid, long>();

    // marten#6550: the same for the documents that this member deleted
    internal Dictionary<(string TenantId, object Identity), long> DeletedAt { get; } = new();

    // marten#6552: the documents of this member that were deleted and made again within this page, with the deletion and
    // where it stands. The later stages get it there, and the document's update behind it.
    internal List<Composite.DocumentThatCameBack> CameBack { get; } = [];

    // Each one goes in front of the first event at or behind its position. One pass, since a page can hold thousands of them.
    // Returns how many ended up behind every event.
    // An event without a sequence that was placed before stands where it was placed (marten#6552).
    internal static int Place(List<IEvent> events, IEnumerable<(IEvent Event, long Position)> placed,
        IReadOnlyDictionary<IEvent, long>? placedBefore = null)
    {
        var waiting = new Queue<(IEvent Event, long Position)>(placed.OrderBy(x => x.Position));
        var all = new List<IEvent>(events.Count + waiting.Count);
        foreach (var @event in events)
        {
            var at = @event.Sequence == 0 && placedBefore != null && placedBefore.TryGetValue(@event, out var place)
                ? place
                : @event.Sequence;
            while (waiting.TryPeek(out var next) && next.Position <= at) all.Add(waiting.Dequeue().Event);
            all.Add(@event);
        }

        all.AddRange(waiting.Select(x => x.Event));
        events.Clear();
        events.AddRange(all);
        return waiting.Count;
    }

    internal void AddGroup(object group) => _groups.Add(group);

    // On the range of a composite, not on its members' clones
    internal Composite.CompositeBuild? CompositeBuild { get; set; }

    // jasperfx#1573: the rebuild of one document that a composite's batch carries, for all of its members
    internal Composite.CompositeRepair? Repair { get; set; }
}
