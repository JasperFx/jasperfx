namespace JasperFx.Events.Tags;

/// <summary>
///     A rule that derives DCB tags from an event's own data. Registered with
///     <see cref="EventRegistry.TagWith{TEvent}" /> or <see cref="EventRegistry.TagEventsBy" />, and applied by
///     <see cref="EventRegistry.ApplyEventTags" /> whenever an event is built. Lifted from Marten (marten 9.30) into
///     JasperFx.Events so every store shares it (jasperfx#1343).
/// </summary>
public interface IEventTagRule
{
    /// <summary>What the rule applies to, for error messages.</summary>
    string Description { get; }

    /// <summary>The tags for this event. Empty when the rule does not apply to it.</summary>
    IEnumerable<object?> Resolve(object eventData);
}

internal sealed class EventTagRule<TEvent> : IEventTagRule
{
    private readonly Func<TEvent, object?> _rule;

    public EventTagRule(Func<TEvent, object?> rule)
    {
        _rule = rule;
    }

    public string Description => typeof(TEvent).FullName!;

    public IEnumerable<object?> Resolve(object eventData)
    {
        if (eventData is not TEvent typed) yield break;

        var tag = _rule(typed);
        if (tag != null) yield return tag;
    }
}

internal sealed class StoreWideEventTagRule : IEventTagRule
{
    private readonly Func<object, IEnumerable<object>?> _tagger;

    public StoreWideEventTagRule(Func<object, IEnumerable<object>?> tagger)
    {
        _tagger = tagger;
    }

    public string Description => "the store-wide rule registered with TagEventsBy()";

    public IEnumerable<object?> Resolve(object eventData) => _tagger(eventData) ?? Enumerable.Empty<object>();
}
