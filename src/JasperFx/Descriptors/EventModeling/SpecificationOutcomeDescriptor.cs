namespace JasperFx.Events.EventModeling;

/// <summary>
/// What kind of thing a specification body expects after the act (jasperfx#1300). One member per Bobcat
/// outcome record (<c>EventEmitted</c>, <c>ReadModelOutcome</c>, <c>Refusal</c>, <c>MessageCaused</c>,
/// <c>BoundaryExpectation</c>, <c>NothingEmitted</c>).
/// </summary>
/// <remarks>
/// Goes over the wire as an integer under the STJ defaults, so append new members; never renumber.
/// </remarks>
public enum SpecificationOutcomeKind
{
    /// <summary>An event appended.</summary>
    EventEmitted = 0,

    /// <summary>The read model after the act: one document, part of one, rows, or none.</summary>
    ReadModel = 1,

    /// <summary>The act was refused.</summary>
    Refusal = 2,

    /// <summary>A message the act caused, sent now or scheduled.</summary>
    MessageCaused = 3,

    /// <summary>For a DCB slice: the boundary query the act reads, and what would or would not conflict with it.</summary>
    BoundaryExpectation = 4,

    /// <summary>The act appended nothing.</summary>
    NothingEmitted = 5,
}

/// <summary>What shape a read-model outcome takes (jasperfx#1300). Mirrors Bobcat's <c>ReadModelShape</c>.</summary>
/// <remarks>Goes over the wire as an integer under the STJ defaults, so append new members; never renumber.</remarks>
public enum SpecificationReadModelShape
{
    /// <summary>The one document exists; nothing about its values.</summary>
    Single = 0,

    /// <summary>The one document, with the members the example names.</summary>
    Partial = 1,

    /// <summary>A list, with the rows the example names.</summary>
    Rows = 2,

    /// <summary>No document, or an empty list.</summary>
    None = 3,
}

/// <summary>How rows or members are matched (jasperfx#1300): exactly (the whole answer) or as a subset (these among others). Mirrors Bobcat's <c>MatchMode</c>.</summary>
/// <remarks>Goes over the wire as an integer under the STJ defaults, so append new members; never renumber.</remarks>
public enum SpecificationMatchMode
{
    /// <summary>The named rows or members are the whole answer.</summary>
    Exact = 0,

    /// <summary>The named rows or members are among the answer.</summary>
    Subset = 1,
}

/// <summary>Why a refusal was refused, as far as the source says (jasperfx#1300). Mirrors Bobcat's <c>RefusalKind</c>.</summary>
/// <remarks>Goes over the wire as an integer under the STJ defaults, so append new members; never renumber.</remarks>
public enum SpecificationRefusalKind
{
    /// <summary>Input the business refuses outright.</summary>
    Validation = 0,

    /// <summary>A rule or state refusal.</summary>
    Refused = 1,

    /// <summary>An HTTP refusal answered as problem details.</summary>
    ProblemDetails = 2,

    /// <summary>The stream or document does not exist.</summary>
    NotFound = 3,
}

/// <summary>
/// One expected outcome of a specification body (jasperfx#1300): its <see cref="Kind"/> and the payload that
/// kind carries. One flat record rather than a type per kind, for the same wire reason as
/// <see cref="SpecificationActDescriptor"/>.
/// </summary>
/// <remarks>
/// Which members a kind fills, against Bobcat's records:
/// <list type="table">
///   <item><term><see cref="SpecificationOutcomeKind.EventEmitted"/></term>
///     <description><see cref="Subject"/> is the event (<c>Event</c>), <see cref="Values"/>, <see cref="Stream"/>, <see cref="Tags"/>, <see cref="IgnoredMembers"/>.</description></item>
///   <item><term><see cref="SpecificationOutcomeKind.ReadModel"/></term>
///     <description><see cref="Subject"/> is the read model (<c>ReadModel</c>), <see cref="Shape"/>, <see cref="Match"/>, <see cref="Values"/>, <see cref="Rows"/>, <see cref="Id"/>.</description></item>
///   <item><term><see cref="SpecificationOutcomeKind.Refusal"/></term>
///     <description><see cref="Reason"/>, <see cref="RefusalKind"/> (<c>Kind</c>), <see cref="Mentioned"/>.</description></item>
///   <item><term><see cref="SpecificationOutcomeKind.MessageCaused"/></term>
///     <description><see cref="Subject"/> is the message (<c>Message</c>), <see cref="Values"/>, <see cref="Scheduled"/>.</description></item>
///   <item><term><see cref="SpecificationOutcomeKind.BoundaryExpectation"/></term>
///     <description><see cref="Query"/>, <see cref="Conflicting"/>, <see cref="NotConflicting"/>.</description></item>
///   <item><term><see cref="SpecificationOutcomeKind.NothingEmitted"/></term>
///     <description>Nothing else.</description></item>
/// </list>
/// </remarks>
/// <param name="Kind">What kind of outcome this is.</param>
public sealed record SpecificationOutcomeDescriptor(SpecificationOutcomeKind Kind)
{
    private IReadOnlyDictionary<string, string> _values = SpecificationBody.NoValues;
    private IReadOnlyDictionary<string, string> _tags = SpecificationBody.NoValues;
    private IReadOnlyList<string> _ignoredMembers = [];
    private IReadOnlyList<IReadOnlyDictionary<string, string>> _rows = [];
    private IReadOnlyList<string> _mentioned = [];
    private IReadOnlyList<string> _conflicting = [];
    private IReadOnlyList<string> _notConflicting = [];

    /// <summary>The event emitted, the read model asserted on, or the message caused, by name. Null for a refusal, a boundary expectation and nothing emitted.</summary>
    public string? Subject { get; init; }

    /// <summary>The values the outcome names, as text: an event's or message's fields, or a document's members. Never null.</summary>
    public IReadOnlyDictionary<string, string> Values
    {
        get => _values;
        init => _values = value ?? SpecificationBody.NoValues;
    }

    // ---- EventEmitted -------------------------------------------------------------------------

    /// <summary>The aggregate whose stream the event is appended to, when the model says. Null otherwise.</summary>
    public string? Stream { get; init; }

    /// <summary>Tag name → value, for an emitted event's consistency tags. Never null.</summary>
    public IReadOnlyDictionary<string, string> Tags
    {
        get => _tags;
        init => _tags = value ?? SpecificationBody.NoValues;
    }

    /// <summary>The members a comparison leaves out (the model's <c>generated</c> fields). Never null.</summary>
    public IReadOnlyList<string> IgnoredMembers
    {
        get => _ignoredMembers;
        init => _ignoredMembers = value ?? [];
    }

    // ---- ReadModel ----------------------------------------------------------------------------

    /// <summary>The shape of a read-model outcome. Null for every other kind.</summary>
    public SpecificationReadModelShape? Shape { get; init; }

    /// <summary>How a read-model outcome's rows or members are matched. Null for every other kind.</summary>
    public SpecificationMatchMode? Match { get; init; }

    /// <summary>The rows, for a <see cref="SpecificationReadModelShape.Rows"/> outcome. Never null.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>> Rows
    {
        get => _rows;
        init => _rows = value ?? [];
    }

    /// <summary>The document's id, when the example names one apart from its values. Null otherwise.</summary>
    public string? Id { get; init; }

    // ---- Refusal ------------------------------------------------------------------------------

    /// <summary>Why the act was refused, in the source's words. Null for every other kind.</summary>
    public string? Reason { get; init; }

    /// <summary>What kind of refusal. Null for every other kind.</summary>
    public SpecificationRefusalKind? RefusalKind { get; init; }

    /// <summary>The values the refusal's reason mentions. Never null.</summary>
    public IReadOnlyList<string> Mentioned
    {
        get => _mentioned;
        init => _mentioned = value ?? [];
    }

    // ---- MessageCaused ------------------------------------------------------------------------

    /// <summary>Whether a caused message is scheduled rather than sent now.</summary>
    public bool Scheduled { get; init; }

    // ---- BoundaryExpectation ------------------------------------------------------------------

    /// <summary>The boundary query the act is expected to read, as the source states it. Null for every other kind.</summary>
    public string? Query { get; init; }

    /// <summary>Events that would conflict with the boundary query. Never null.</summary>
    public IReadOnlyList<string> Conflicting
    {
        get => _conflicting;
        init => _conflicting = value ?? [];
    }

    /// <summary>Events that would not conflict with the boundary query. Never null.</summary>
    public IReadOnlyList<string> NotConflicting
    {
        get => _notConflicting;
        init => _notConflicting = value ?? [];
    }

    // ---- factories, one per kind --------------------------------------------------------------

    /// <summary>An event appended.</summary>
    public static SpecificationOutcomeDescriptor EventEmitted(string @event, IReadOnlyDictionary<string, string>? values = null)
        => new(SpecificationOutcomeKind.EventEmitted) { Subject = @event, Values = values! };

    /// <summary>The read model after the act.</summary>
    public static SpecificationOutcomeDescriptor ReadModel(string readModel, SpecificationReadModelShape shape,
        SpecificationMatchMode match, IReadOnlyDictionary<string, string>? values = null)
        => new(SpecificationOutcomeKind.ReadModel) { Subject = readModel, Shape = shape, Match = match, Values = values! };

    /// <summary>The act was refused.</summary>
    public static SpecificationOutcomeDescriptor Refusal(string reason, SpecificationRefusalKind kind = SpecificationRefusalKind.Refused,
        IReadOnlyList<string>? mentioned = null)
        => new(SpecificationOutcomeKind.Refusal) { Reason = reason, RefusalKind = kind, Mentioned = mentioned! };

    /// <summary>A message the act caused, sent now or scheduled.</summary>
    public static SpecificationOutcomeDescriptor MessageCaused(string message, IReadOnlyDictionary<string, string>? values = null,
        bool scheduled = false)
        => new(SpecificationOutcomeKind.MessageCaused) { Subject = message, Values = values!, Scheduled = scheduled };

    /// <summary>The boundary query the act reads, and what would or would not conflict with it.</summary>
    public static SpecificationOutcomeDescriptor BoundaryExpectation(string query, IReadOnlyList<string>? conflicting = null,
        IReadOnlyList<string>? notConflicting = null)
        => new(SpecificationOutcomeKind.BoundaryExpectation) { Query = query, Conflicting = conflicting!, NotConflicting = notConflicting! };

    /// <summary>The act appended nothing.</summary>
    public static SpecificationOutcomeDescriptor NothingEmitted() => new(SpecificationOutcomeKind.NothingEmitted);

    /// <summary>Display form, one line: <c>StudentEnrolled { CourseId: c-1 } on CourseEnrolment</c>, <c>refused: Course is full</c>.</summary>
    public override string ToString() => Kind switch
    {
        SpecificationOutcomeKind.EventEmitted => $"{Subject}{SpecificationText.Values(Values)}{(Stream is null ? "" : $" on {Stream}")}",
        SpecificationOutcomeKind.ReadModel => Shape switch
        {
            SpecificationReadModelShape.None => $"no {Subject}",
            SpecificationReadModelShape.Rows => $"{Subject} {(Match == SpecificationMatchMode.Subset ? "containing" : "exactly")} {Rows.Count} rows",
            _ => $"{Subject}{SpecificationText.Values(Values)}",
        },
        SpecificationOutcomeKind.Refusal => $"refused: {Reason}",
        SpecificationOutcomeKind.MessageCaused => $"{Subject}{SpecificationText.Values(Values)} {(Scheduled ? "scheduled" : "sent")}",
        SpecificationOutcomeKind.BoundaryExpectation => $"boundary {Query}",
        SpecificationOutcomeKind.NothingEmitted => "nothing emitted",
        _ => Kind.ToString(),
    };
}
