using JasperFx.Events.Daemon;

namespace JasperFx.Events.Projections.Composite;

/// <summary>
/// Thrown by a member of a composite that is configured to skip failing events, so that the composite takes the events
/// out and builds the whole batch again. A member can't do that by itself: its writes, and what they led to in later
/// stages, are in the batch that all members share.
/// </summary>
internal class CompositeMemberApplyException : Exception
{
    public CompositeMemberApplyException(ShardName member, IReadOnlyList<ApplyEventException> failures,
        Exception innerException) : base(innerException.Message, innerException)
    {
        Member = member;
        Failures = failures;
    }

    public ShardName Member { get; }
    public IReadOnlyList<ApplyEventException> Failures { get; }

    /// <summary>
    /// The failures of a member's build that skipping an event gets past, or null when it has to stop the composite
    /// (jasperfx#1029, jasperfx#1256).
    /// </summary>
    public static CompositeMemberApplyException? For(ShardName member, Exception exception)
    {
        switch (exception)
        {
            case AggregateException a when !a.InnerExceptions.Any(ProjectionExceptions.IsSystemicDatabaseFailure):
                var failures = a.InnerExceptions.OfType<ApplyEventException>().ToArray();
                return failures.Length > 0 ? new CompositeMemberApplyException(member, failures, exception) : null;
            case ApplyEventException e when !ProjectionExceptions.IsSystemicDatabaseFailure(e):
                return new CompositeMemberApplyException(member, [e], exception);
            default:
                return null;
        }
    }
}

/// <summary>
/// The state of building one range of a composite, over however many attempts it takes: what the stages added to the
/// range, and the events each member skips.
/// </summary>
internal class CompositeBuild(IReadOnlyList<ExecutionStage> stages, IReadOnlySet<string>? deletionsTaken = null)
{
    private readonly Dictionary<string, HashSet<EventKey>> _skipped = new();
    private readonly Dictionary<IEvent, EventKey> _upstream = new(ReferenceEqualityComparer.Instance);
    private bool _attempted;

    /// <summary>
    /// A stored event by its sequence, or an update from an earlier stage by the member and the document it is about.
    /// The latter has no sequence, and is another object in every attempt.
    /// </summary>
    private readonly record struct EventKey(long Sequence, string? Member, string? TenantId, object? Identity);

    /// <summary>
    /// Put the range and the members back to where they were before the last attempt. What a member folded in it is in
    /// its aggregate cache, which a member fills as it builds, and was never committed.
    /// </summary>
    public void StartAttempt(EventRange range)
    {
        if (_attempted)
        {
            range.Events.RemoveAll(_upstream.ContainsKey);
            range.BriefDeletions = range.BriefDeletions.Where(x => !_upstream.ContainsKey(x.Event)).ToArray();
            range.Upstream.Clear();

            foreach (var execution in stages.SelectMany(x => x.Executions))
            {
                execution.AbandonBuild();
            }
        }

        _upstream.Clear();
        _attempted = true;
    }

    /// <summary>The event that tells later stages what a member did with one document.</summary>
    public IEvent ForLaterStages(ShardName member, ICanWrapEvent action, object identity)
    {
        var @event = action.ToEvent();
        _upstream[@event] = new EventKey(0, member.Identity, @event.TenantId, identity);
        return @event;
    }

    /// <summary>Leave an event out for one member. False when it can't be told apart, or was left out already.</summary>
    public bool TrySkip(ShardName member, IEvent @event)
    {
        EventKey key;
        if (@event.Sequence > 0)
        {
            key = new EventKey(@event.Sequence, null, null, null);
        }
        else if (!_upstream.TryGetValue(@event, out key))
        {
            return false;
        }

        if (!_skipped.TryGetValue(member.Identity, out var skipped))
        {
            _skipped[member.Identity] = skipped = [];
        }

        return skipped.Add(key);
    }

    /// <summary>The range's events without those the member skips.</summary>
    public List<IEvent> EventsFor(ShardName member, List<IEvent> events)
    {
        if (!_skipped.TryGetValue(member.Identity, out var skipped)) return events;

        return events.Where(x => !skipped.Contains(keyOf(x))).ToList();
    }

    /// <summary>Does the member skip this event?</summary>
    public bool Skips(ShardName member, IEvent @event)
        => _skipped.TryGetValue(member.Identity, out var skipped) && skipped.Contains(keyOf(@event));

    private EventKey keyOf(IEvent @event) => _upstream.TryGetValue(@event, out var key)
        ? key
        : new EventKey(@event.Sequence, null, null, null);

    /// <summary>marten#6544: does a later stage take the deletions of this member's documents?</summary>
    public bool TakesDeletionsOf(ShardName member) => deletionsTaken?.Contains(member.Identity) == true;
}
