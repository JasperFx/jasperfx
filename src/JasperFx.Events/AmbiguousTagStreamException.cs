using JasperFx.Core.Reflection;
using JasperFx.Events.Tags;

namespace JasperFx.Events;

/// <summary>
/// jasperfx#1419: an event appended through a DCB boundary carries more than one stream-identity tag value, and no
/// single one of them is marked primary, so there is no one stream it belongs to.
/// </summary>
/// <remarks>
/// An event belongs to exactly one stream. Picking one of several stream identities by tag order would put the event
/// in a stream that depends on how the tags happened to be written, so the boundary refuses it instead. Mark the tag
/// type that should win with <c>AsStreamIdentity(primary: true)</c>, or drop the stream-identity declaration from the
/// tags that are only there to be queried by.
/// </remarks>
public class AmbiguousTagStreamException : InvalidOperationException
{
    public AmbiguousTagStreamException(Type eventType, IReadOnlyList<EventTag> candidates)
        : base(messageFor(eventType, candidates))
    {
        EventType = eventType;
        Candidates = candidates;
    }

    /// <summary>The type of the event that was refused.</summary>
    public Type EventType { get; }

    /// <summary>The stream-identity tags the event carried that could each have named its stream.</summary>
    public IReadOnlyList<EventTag> Candidates { get; }

    private static string messageFor(Type eventType, IReadOnlyList<EventTag> candidates)
    {
        var tags = string.Join(", ", candidates.Select(x => $"{x.TagType.NameInCode()} {x.Value}"));
        return $"Cannot append '{eventType.NameInCode()}' through a DCB boundary: it carries several stream-identity tags "
               + $"({tags}), and no single one of them is marked primary, so there is no one stream it belongs to. Mark "
               + "the tag type that should name the stream with AsStreamIdentity(primary: true), or remove "
               + "AsStreamIdentity() from the tag types that are only queried by.";
    }
}
