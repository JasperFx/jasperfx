using JasperFx.Core.Reflection;
using System.Globalization;
using JasperFx.Events.Tags;

namespace JasperFx.Events;

/// <summary>
/// Thrown when a Dynamic Consistency Boundary (DCB) check fails — new events matching the
/// tag query were appended after the boundary was established.
/// </summary>
/// <remarks>
/// <para>
/// Lifted from the conceptually-shared exception that lived in both Marten
/// (<c>Marten.Events.Dcb.DcbConcurrencyException : MartenException</c>) and Polecat
/// (<c>Polecat.Events.Dcb.DcbConcurrencyException : JasperFx.ConcurrencyException</c>).
/// Both carried the identical message, the same <c>(EventTagQuery, long)</c> ctor, and the
/// same <see cref="Query"/> / <see cref="LastSeenSequence"/> properties, and both already
/// depend on the shared <see cref="EventTagQuery"/>. Canonical home is JasperFx.Events,
/// based on <see cref="ConcurrencyException"/> (Polecat's shape). Part of the Critter Stack
/// 2026 dedupe pillar (<see href="https://github.com/JasperFx/jasperfx/issues/214">#214</see>).
/// </para>
/// <para>
/// <b>Where the boundary moved (jasperfx#1316).</b> A boundary is usually the OR of several tag values, and the
/// question on a failed command is which of them moved, and by what. A store that knows sets
/// <see cref="ConflictingSequence"/>, <see cref="ConflictingTags"/> and <see cref="ConflictingEventType"/>
/// through the longer constructor, and they are written into <see cref="Exception.Message"/> as well, because
/// a dead letter or a log line keeps the exception's type and message and nothing else. All three are
/// optional: a store that cannot cheaply tell which tag matched leaves <see cref="ConflictingTags"/> empty and
/// still sets <see cref="ConflictingSequence"/>.
/// </para>
/// </remarks>
public class DcbConcurrencyException : ConcurrencyException
{
    public DcbConcurrencyException(EventTagQuery query, long lastSeenSequence)
        : this(query, lastSeenSequence, null)
    {
    }

    /// <summary>
    /// A violation that says where the boundary moved (jasperfx#1316).
    /// </summary>
    /// <param name="query">The boundary's tag query.</param>
    /// <param name="lastSeenSequence">The sequence the boundary was read at.</param>
    /// <param name="conflictingSequence">
    /// The lowest sequence past <paramref name="lastSeenSequence"/> of an event that matches
    /// <paramref name="query"/>: the event that broke the boundary. Null when the store cannot say.
    /// </param>
    /// <param name="conflictingTags">
    /// The tag values of <paramref name="query"/> that the conflicting event(s) carry, so a reader can tell
    /// which part of the boundary moved. Null or empty when the store cannot say.
    /// </param>
    /// <param name="conflictingEventType">
    /// The store's event type name (its alias, as <see cref="IEvent.EventTypeName"/> carries it) of the event
    /// at <paramref name="conflictingSequence"/>. Null when the store cannot say.
    /// </param>
    public DcbConcurrencyException(EventTagQuery query, long lastSeenSequence, long? conflictingSequence,
        IReadOnlyList<EventTag>? conflictingTags = null, string? conflictingEventType = null)
        : base(BuildMessage(lastSeenSequence, conflictingSequence, conflictingTags, conflictingEventType))
    {
        Query = query;
        LastSeenSequence = lastSeenSequence;
        ConflictingSequence = conflictingSequence;
        ConflictingTags = conflictingTags ?? [];
        ConflictingEventType = conflictingEventType;
        HelpLink = ExceptionHelpLink.JasperFxErrorReference + "dcb-concurrency-exception";
    }

    public EventTagQuery Query { get; }
    public long LastSeenSequence { get; }

    /// <summary>
    /// jasperfx#1316: the lowest sequence past <see cref="LastSeenSequence"/> of an event matching
    /// <see cref="Query"/> — the event that broke the boundary. Null when the store did not say.
    /// </summary>
    public long? ConflictingSequence { get; }

    /// <summary>
    /// jasperfx#1316: the tag values of <see cref="Query"/> that the conflicting event(s) carry — "the course
    /// moved, the student did not". Each tag appears once, with its strong-typed value as
    /// <see cref="EventTag.Value"/>. Empty, never null, when the store did not say.
    /// </summary>
    public IReadOnlyList<EventTag> ConflictingTags { get; }

    /// <summary>
    /// jasperfx#1316: the store's event type name (alias) of the event at <see cref="ConflictingSequence"/>.
    /// Null when the store did not say.
    /// </summary>
    public string? ConflictingEventType { get; }

    /// <summary>
    /// The message, built from whatever the store could say. With nothing beyond the last-seen sequence it is the
    /// original message, unchanged, so a log search written against it keeps matching.
    /// </summary>
    internal static string BuildMessage(long lastSeenSequence, long? conflictingSequence,
        IReadOnlyList<EventTag>? conflictingTags, string? conflictingEventType)
    {
        var hasTags = conflictingTags is { Count: > 0 };
        if (conflictingSequence == null && !hasTags && conflictingEventType == null)
        {
            return
                $"DCB consistency violation: new events matching the tag query were appended after sequence {lastSeenSequence}";
        }

        var matching = hasTags
            ? string.Join(", ", conflictingTags!.Select(DescribeTag))
            : "the tag query";

        var details = new List<string>(2);
        if (conflictingEventType != null) details.Add(conflictingEventType);
        if (conflictingSequence != null)
        {
            details.Add("sequence " + conflictingSequence.Value.ToString(CultureInfo.InvariantCulture));
        }

        var detail = details.Count == 0 ? "" : $" ({string.Join(", ", details)})";

        return
            $"DCB consistency violation: an event matching {matching}{detail} was appended after sequence {lastSeenSequence.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// <c>StudentId=…</c> for a bare primitive value. A strong-typed identifier renders through its own
    /// <c>ToString()</c>, which for a record already names the type and the value. Nothing is reflected over, so
    /// this stays trimming- and AOT-safe.
    /// </summary>
    internal static string DescribeTag(EventTag tag)
    {
        return tag.Value switch
        {
            null => tag.TagType.Name,
            string or Guid or IFormattable => $"{tag.TagType.Name}={TagValueStringifier.Stringify(tag.Value)}",
            var value => describeWrapper(tag.TagType, value)
        };
    }

    private static string describeWrapper(Type tagType, object value)
    {
        // jasperfx#1453: a record's ToString() formats a DateOnly with the current culture, which under a culture with
        // another calendar (ar-SA, th-TH) can throw for a date outside that calendar's range. Name the day the way the
        // stores key it instead.
        if (TagValueCodec.TryResolveWrapper(tagType, out var info) && info.SimpleType == typeof(DateOnly))
        {
            return $"{tagType.Name}={TagValueCodec.Format(StrongTypedIdResolver.Unwrap(info, value))}";
        }

        try
        {
            return value.ToString() ?? tagType.Name;
        }
        catch (Exception)
        {
            // Describing the conflict must never hide it
            return tagType.Name;
        }
    }
}
